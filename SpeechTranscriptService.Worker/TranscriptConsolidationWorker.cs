using Microsoft.Extensions.Options;
using SpeechTranscriptService.Application.Interfaces;
using SpeechTranscriptService.Domain.Entities;
using SpeechTranscriptService.Domain.ValueObjects;
using SpeechTranscriptService.Infra.Interfaces;
using SpeechTranscriptService.Worker.Common;

namespace SpeechTranscriptService.Worker;

public class TranscriptConsolidationWorker(
    IRecordingCompletedConsumer messageConsumer,
    IMessagePublisher messagePublisher,
    IServiceScopeFactory scopeFactory,
    IOptions<ConsolidationWaitOptions> waitOptions,
    ILogger<TranscriptConsolidationWorker> logger) : BackgroundService
{
    private readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(waitOptions.Value.PollIntervalSeconds);
    private readonly TimeSpan _maxWait = TimeSpan.FromMinutes(waitOptions.Value.MaxWaitMinutes); // < RabbitMQ's 30-min ack timeout

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        messageConsumer.MessageReceived += async consumed =>
        {
            try
            {
                var recordingId = RecordingId.Of(consumed.Payload.RecordingId);

                var isReady = await WaitUntilReadyAsync(recordingId, stoppingToken);
                if (!isReady)
                {
                    logger.LogWarning("Gave up waiting for transcripts of RecordingId: {RecordingId}", recordingId);
                    await messageConsumer.RejectAsync(consumed.DeliveryTag, stoppingToken);
                    return;
                }

                await ConsolidateTranscriptsAsync(recordingId, stoppingToken);
                logger.LogInformation("Consolidation is ready");

                await messageConsumer.AcknowledgeAsync(consumed.DeliveryTag, stoppingToken);
            }
            catch (Exception ex)
            {
                await messageConsumer.RejectAsync(consumed.DeliveryTag, stoppingToken);
                logger.LogError(ex, "Failed to process recording completed message with RecordingId: {RecordingId} delivery tag {DeliveryTag}",
                    consumed.Payload.RecordingId, consumed.DeliveryTag);
            }
        };
        await messageConsumer.StartConsumingAsync(stoppingToken);
    }

    private async Task<bool> IsRecordingReadyAsync(RecordingId recordingId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var recordingChunkServices = scope.ServiceProvider.GetRequiredService<IRecordingChunkServices>();

        return await recordingChunkServices.IsChunksReadyForConsolidationAsync(recordingId, cancellationToken);
    }

    /// <summary>Polls until the recording is completed AND every chunk has a transcript, or MaxWait passes.</summary>
    private async Task<bool> WaitUntilReadyAsync(RecordingId recordingId, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + _maxWait;
        var attempt = 0;

        while (true)
        {
            attempt++;
            if (await IsRecordingReadyAsync(recordingId, cancellationToken))
            {
                logger.LogInformation("RecordingId {RecordingId} ready for consolidation after {Attempts} check(s)",
                    recordingId, attempt);
                return true;
            }

            if (DateTime.UtcNow >= deadline)
                return false;

            logger.LogInformation("RecordingId {RecordingId} not ready yet (check {Attempt}); retrying in {Delay}s",
                recordingId, attempt, _pollInterval.TotalSeconds);
            await Task.Delay(_pollInterval, cancellationToken);
        }
    }

    private async Task ConsolidateTranscriptsAsync(RecordingId recordingId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();

        var transcriptConsolidator = scope.ServiceProvider.GetRequiredService<ITranscriptConsolidator>();
        var transcriptStorage = scope.ServiceProvider.GetRequiredService<ITranscriptStorage>();
        var recordingService = scope.ServiceProvider.GetRequiredService<IRecordingService>();

        var mergedTranscriptText = await transcriptConsolidator.ConsolidateTranscriptAsync(recordingId, cancellationToken);

        if (!string.IsNullOrEmpty(mergedTranscriptText))
        {
            var destinationPath = $"mergedtranscripts/{DateTime.UtcNow:yyyy-MM-dd}/{recordingId.Value}.json";
            var recordingTranscript = new RecordingTranscript { RecordingId = recordingId, Text = mergedTranscriptText };

            var uploadResponse = await transcriptStorage.UploadRecordingTranscriptAsync(recordingTranscript,
                destinationPath, cancellationToken);
            if (!uploadResponse)
            {
                logger.LogWarning("Recording transcripts not stored in the blob for RecordingId {RecordingId}", recordingId);
                throw new InvalidOperationException();
            }

            var response = await recordingService.UpdateTranscriptPathAsync(recordingId, destinationPath, cancellationToken);
            if (!response)
            {
                logger.LogWarning("Recording transcript path not updated in DB for RecordingId {RecordingId}", recordingId);
                throw new InvalidOperationException();
            }

            await messagePublisher.PublishAsync<TranscriptReadyMessage>(
                new TranscriptReadyMessage(RecordingId: recordingId.Value, CompletedAt: DateTimeOffset.UtcNow),
                cancellationToken);
        }
    }
}