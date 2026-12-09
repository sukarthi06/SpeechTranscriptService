using SpeechTranscriptService.Application.Interfaces;
using SpeechTranscriptService.Domain.ValueObjects;
using SpeechTranscriptService.Infra.Interfaces;

namespace SpeechTranscriptService.Worker
{
    public class SpeechTranscriptWorker(
        IMessageConsumer messageConsumer,
        IServiceScopeFactory scopeFactory,
        ILogger<SpeechTranscriptWorker> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            messageConsumer.MessageReceived += async consumed =>
            {
                try
                {
                    var isProcessed = await ProcessChunkAsync(consumed, stoppingToken);
                    if (!isProcessed)
                    {
                        // The chunk could not be transcribed. Reject it (no requeue) instead of acking it silently.
                        logger.LogWarning("Chunk not transcribed, rejecting message. ChunkId: {ChunkId} delivery tag {DeliveryTag}",
                            consumed.Payload.ChunkId, consumed.DeliveryTag);
                        await messageConsumer.RejectAsync(consumed.DeliveryTag, stoppingToken);
                        return;
                    }

                    await messageConsumer.AcknowledgeAsync(consumed.DeliveryTag, stoppingToken);
                }
                catch (Exception ex)
                {
                    await messageConsumer.RejectAsync(consumed.DeliveryTag, stoppingToken);
                    logger.LogError(ex, "Failed to process message with ChunkId: {ChunkId} delivery tag {DeliveryTag}",
                        consumed.Payload.ChunkId, consumed.DeliveryTag);
                }
            };
            await messageConsumer.StartConsumingAsync(stoppingToken);
        }

        private async Task<bool> ProcessChunkAsync(ConsumedMessage consumedMessage, CancellationToken cancellationToken)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();

                var wavStorageReader = scope.ServiceProvider.GetRequiredService<IWavStorageReader>();
                var transcriptService = scope.ServiceProvider.GetRequiredService<ITranscriptService>();
                var transcriptStorage = scope.ServiceProvider.GetRequiredService<ITranscriptStorage>();

                var chunkId = ChunkId.Of(consumedMessage.Payload.ChunkId);
                var recordingId = RecordingId.Of(consumedMessage.Payload.RecordingId);
                var wavStream = await wavStorageReader.GetWavStreamAsync(chunkId, cancellationToken);
                if (wavStream is null || wavStream.Length == 0)
                {
                    logger.LogWarning("Can't process the Wav stream for ChunkId: {ChunkId}", chunkId);
                    return false;
                }
                var result = await transcriptService.TranscribeAsync(wavStream, chunkId, cancellationToken);
                if (result != null)
                {
                    var storagePath = await transcriptStorage.SaveAsync(result, recordingId, chunkId, cancellationToken);
                    if (!string.IsNullOrEmpty(storagePath))
                    {
                        var resUpdate = await transcriptStorage.UpdateTranscriptPathAsync(chunkId, storagePath, cancellationToken);
                        if (!resUpdate) throw new InvalidOperationException();
                    }
                    else
                    {
                        throw new InvalidOperationException();
                    }
                }
                else
                {
                    logger.LogError("Transcription failed for ChunkId: {ChunkId}", chunkId);
                    throw new InvalidOperationException();
                }
                return true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, $"Transcription failed for ChunkId: {consumedMessage.Payload.ChunkId}");
                return false;
            }
        }
    }
}