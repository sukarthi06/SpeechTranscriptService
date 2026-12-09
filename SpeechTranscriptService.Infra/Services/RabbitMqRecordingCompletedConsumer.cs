using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using SpeechTranscriptService.Domain.ValueObjects;
using SpeechTranscriptService.Infra.Interfaces;
using System.Text;
using System.Text.Json;

namespace SpeechTranscriptService.Infra.Services;

/// <summary>
/// Consumes "recording.completed" (published by VoiceCaptureService when a recording stops).
/// Own connection + channel, so a long consolidation wait never blocks the chunk queue.
/// </summary>
public class RabbitMqRecordingCompletedConsumer(
        IConnection connection,
        IChannel channel,
        ILogger<RabbitMqRecordingCompletedConsumer> logger) : IRecordingCompletedConsumer, IAsyncDisposable
{
    // Shared fanout exchange owned by VoiceCaptureService - must match its declaration exactly.
    private const string ExchangeName = "recording.completed";

    // This service's own queue on that exchange.
    private const string QueueName = "recording.completed.speech-transcript-service";

    private string? _consumerTag;

    public event Func<ConsumedRecordingCompletedMessage, Task>? MessageReceived;

    public static async Task<RabbitMqRecordingCompletedConsumer> CreateAsync(
        IConfiguration config,
        ILogger<RabbitMqRecordingCompletedConsumer> logger)
    {
        var host = config["RabbitMQ:Host"] ?? throw new InvalidOperationException("Configuration value 'RabbitMQ:Host' is missing.");
        var port = int.Parse(config["RabbitMQ:Port"] ?? "5672");
        var virtualHost = config["RabbitMQ:VirtualHost"];
        virtualHost = string.IsNullOrWhiteSpace(virtualHost) ? "/" : virtualHost;
        var prefetchCount = ushort.Parse(config["RabbitMQ:Consolidation:PrefetchCount"] ?? "1");

        try
        {
            var factory = new ConnectionFactory
            {
                HostName = host,
                Port = port,
                VirtualHost = virtualHost,
                UserName = config["RabbitMQ:Username"]
                    ?? throw new InvalidOperationException("Configuration value 'RabbitMQ:Username' is missing."),
                Password = config["RabbitMQ:Password"]
                    ?? throw new InvalidOperationException("Configuration value 'RabbitMQ:Password' is missing."),
                ConsumerDispatchConcurrency = prefetchCount
            };

            // CloudAMQP/LavinMQ require TLS on the standard AMQPS port.
            if (port == 5671)
            {
                factory.Ssl = new SslOption { Enabled = true, ServerName = host };
            }

            var connection = await factory.CreateConnectionAsync();
            var channel = await connection.CreateChannelAsync();

            await channel.ExchangeDeclareAsync(
                exchange: ExchangeName,
                type: ExchangeType.Fanout,
                durable: true,
                autoDelete: false);

            await channel.QueueDeclareAsync(
                queue: QueueName,
                durable: true,
                exclusive: false,
                autoDelete: false);

            await channel.QueueBindAsync(
                queue: QueueName,
                exchange: ExchangeName,
                routingKey: string.Empty);

            // Recordings handled at the same time: each handler may wait minutes for its chunks to finish.
            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: prefetchCount, global: false);

            logger.LogInformation(
                "Connected to RabbitMQ at {Host}:{Port}, bound queue '{Queue}' to exchange '{Exchange}' (prefetch/concurrency: {Prefetch})",
                host, port, QueueName, ExchangeName, prefetchCount);

            return new RabbitMqRecordingCompletedConsumer(connection, channel, logger);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex,
                "Failed to connect to RabbitMQ at {Host}:{Port} for queue '{Queue}'",
                host, port, QueueName);
            throw;
        }
    }

    public Task StartConsumingAsync(CancellationToken ct)
    {
        var consumer = new AsyncEventingBasicConsumer(channel);

        consumer.ReceivedAsync += async (_, ea) =>
        {
            try
            {
                logger.LogInformation("Received message from queue '{Queue}', delivery tag {Tag}",
                    QueueName, ea.DeliveryTag);

                var json = Encoding.UTF8.GetString(ea.Body.Span);
                var payload = JsonSerializer.Deserialize<RecordingCompletedMessage>(json)
                    ?? throw new InvalidOperationException($"Deserialized {nameof(RecordingCompletedMessage)} was null.");

                if (MessageReceived is not null)
                {
                    await MessageReceived.Invoke(new ConsumedRecordingCompletedMessage(payload, ea.DeliveryTag));
                }
                else
                {
                    logger.LogWarning("No subscriber on queue '{Queue}' - message stays unacked.", QueueName);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Failed to receive message from queue '{Queue}', delivery tag {Tag}. Rejecting without requeue.",
                    QueueName, ea.DeliveryTag);

                await RejectAsync(ea.DeliveryTag, ct);
            }
        };

        return Task.Run(async () =>
        {
            _consumerTag = await channel.BasicConsumeAsync(
                queue: QueueName,
                autoAck: false,
                consumer: consumer,
                cancellationToken: ct);

            logger.LogInformation("Started consuming queue '{Queue}' with tag {Tag}", QueueName, _consumerTag);
        }, ct);
    }

    public async Task AcknowledgeAsync(ulong deliveryTag, CancellationToken ct)
    {
        await channel.BasicAckAsync(deliveryTag, multiple: false, cancellationToken: ct);
        logger.LogInformation("Acked delivery tag {Tag} on queue '{Queue}'", deliveryTag, QueueName);
    }

    public async Task RejectAsync(ulong deliveryTag, CancellationToken ct)
    {
        await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: false, cancellationToken: ct);
        logger.LogWarning("Nacked delivery tag {Tag} on queue '{Queue}' (no requeue)", deliveryTag, QueueName);
    }

    public async ValueTask DisposeAsync()
    {
        if (_consumerTag is not null)
        {
            await channel.BasicCancelAsync(_consumerTag);
        }

        await channel.CloseAsync();
        await connection.CloseAsync();
    }
}