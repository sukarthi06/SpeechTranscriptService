using Azure.Identity;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RecordingGrpcService.Grpc.Protos;
using SpeechTranscriptService.Domain.Entities;
using SpeechTranscriptService.Infra.Grpc;
using SpeechTranscriptService.Infra.Interfaces;
using SpeechTranscriptService.Infra.Mappers;
using SpeechTranscriptService.Infra.Services;

namespace SpeechTranscriptService.Infra;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        #region RabbitMq

        services.AddSingleton<IMessageConsumer>(sp =>
            RabbitMqConsumer.CreateAsync(
                sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<ILogger<RabbitMqConsumer>>()
            ).GetAwaiter().GetResult());

        services.AddSingleton<IRecordingCompletedConsumer>(sp =>
            RabbitMqRecordingCompletedConsumer.CreateAsync(
                sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<ILogger<RabbitMqRecordingCompletedConsumer>>()
            ).GetAwaiter().GetResult());

        services.AddSingleton<IMessagePublisher>(sp =>
            RabbitMqPublisher.CreateAsync(
                sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<ILogger<RabbitMqPublisher>>()
            ).GetAwaiter().GetResult());

        #endregion

        #region "Grpc"

        services.AddGrpcClient<RecordingChunkService.RecordingChunkServiceClient>(o =>
        {
            o.Address = new Uri(configuration["RecordingGrpcService:Address"]!);
        });
        services.AddSingleton<RecordingChunkMapper>();        
        services.AddScoped<IRecordingChunkGrpcClient, RecordingChunkGrpcClient>();
        

        services.AddGrpcClient<RecordingService.RecordingServiceClient>(o =>
        {
            o.Address = new Uri(configuration["RecordingGrpcService:Address"]!);
        });
        services.AddSingleton<RecordingTranscriptPathMapper>();
        services.AddScoped<IRecordingGrpcClient, RecordingGrpcClient>();

        #endregion

        #region "Blob"

        services.Configure<AzureBlobStorageOptions>(
            configuration.GetSection(AzureBlobStorageOptions.SectionName));
        services.AddSingleton<BlobServiceClient>(sp =>
            new BlobServiceClient(configuration["Azure:StorageConnectionString"]));

        services.AddOptions<BlobEncryptionOptions>()
            .Bind(configuration.GetSection(BlobEncryptionOptions.SectionName))
            .Validate<IHostEnvironment>(
                (options, env) => !IsEncryptionOn(options, env) || !string.IsNullOrWhiteSpace(options.KeyId),
                "BlobEncryption:KeyId is required. Encryption is always on outside Local, and on in Local when BlobEncryption:Enabled is true.")
            .ValidateOnStart();

        // Blob client for PHI files (transcripts). Encrypts on upload and decrypts on download
        // (always outside Local; in Local only when BlobEncryption:Enabled is true). Plain blobs written earlier still read normally.
        services.AddKeyedSingleton<BlobServiceClient>(BlobEncryptionOptions.PhiClientKey, (sp, _) =>
        {
            var connectionString = configuration["Azure:StorageConnectionString"];
            var encryption = sp.GetRequiredService<IOptions<BlobEncryptionOptions>>().Value;
            var env = sp.GetRequiredService<IHostEnvironment>();

            if (!IsEncryptionOn(encryption, env))
                return new BlobServiceClient(connectionString); // Local with Enabled=false only

            var credential = new DefaultAzureCredential();

            return new BlobServiceClient(connectionString, new SpecializedBlobClientOptions
            {
                ClientSideEncryption = new ClientSideEncryptionOptions(ClientSideEncryptionVersion.V2_0)
                {
                    KeyEncryptionKey = new CryptographyClient(ResolveVersionedKeyId(encryption.KeyId, credential), credential),
                    KeyResolver = new KeyResolver(credential),
                    KeyWrapAlgorithm = KeyWrapAlgorithm.RsaOaep256.ToString()
                }
            });
        });

        services.AddSingleton<IAudioObjectStorage, AzureAudioObjectStorage>();

        services.Configure<TranscriptStorageOptions>(configuration.GetSection("Azure:TranscriptStorage"));
        services.AddSingleton<ITranscriptObjectStorage, AzureBlobTranscriptStorage>();

        #endregion

        return services;
    }

    // Local: follows BlobEncryption:Enabled (on/off for local testing).
    // Every other environment: always encrypts; BlobEncryption:Enabled is ignored even if present.
    private static bool IsEncryptionOn(BlobEncryptionOptions options, IHostEnvironment env)
        => env.IsEnvironment("Local") ? options.Enabled : true;


    // Resolves the key's current version once at startup, so every blob records the exact
    // versioned key id that wrapped its data key. Old blobs stay decryptable after rotation.
    private static Uri ResolveVersionedKeyId(string keyId, DefaultAzureCredential credential)
    {
        var keyIdentifier = new KeyVaultKeyIdentifier(new Uri(keyId));
        var keyClient = new KeyClient(keyIdentifier.VaultUri, credential);
        return keyClient.GetKey(keyIdentifier.Name, keyIdentifier.Version).Value.Id;
    }

    public static IServiceCollection AddObservability(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var otlpEndpoint = configuration["Otlp:Endpoint"] ?? "http://localhost:4317";
        var otlpProtocol = configuration["Otlp:Protocol"] ?? "grpc";
        var otlpHeaders = configuration["Otlp:Headers"];
        var serviceName = configuration["Serilog:Properties:Application"] ?? "SpeechTranscriptService";
        var exportProtocol = otlpProtocol.Equals("http/protobuf", StringComparison.OrdinalIgnoreCase)
            ? OtlpExportProtocol.HttpProtobuf
            : OtlpExportProtocol.Grpc;

        var tracesEndpoint = new Uri(configuration["Otlp:TracesEndpoint"] ?? otlpEndpoint);
        var metricsEndpoint = new Uri(configuration["Otlp:MetricsEndpoint"] ?? otlpEndpoint);

        void ConfigureTraceExporter(OtlpExporterOptions otlp)
        {
            otlp.Endpoint = tracesEndpoint;
            otlp.Protocol = exportProtocol;
            if (!string.IsNullOrEmpty(otlpHeaders))
                otlp.Headers = otlpHeaders;
        }

        void ConfigureMetricExporter(OtlpExporterOptions otlp)
        {
            otlp.Endpoint = metricsEndpoint;
            otlp.Protocol = exportProtocol;
            if (!string.IsNullOrEmpty(otlpHeaders))
                otlp.Headers = otlpHeaders;
        }

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName: serviceName))
            .WithTracing(tracing => tracing
                .AddHttpClientInstrumentation()
                .AddOtlpExporter(ConfigureTraceExporter))
            .WithMetrics(metrics => metrics
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddOtlpExporter(ConfigureMetricExporter));

        return services;
    }
}
