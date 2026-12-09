using SpeechTranscriptService.Domain.ValueObjects;

namespace SpeechTranscriptService.Infra.Interfaces;

/// <summary>Consumes "recording.completed" (queue: recording.completed.speech-transcript-service).</summary>
public interface IRecordingCompletedConsumer
{
    event Func<ConsumedRecordingCompletedMessage, Task>? MessageReceived;
    Task StartConsumingAsync(CancellationToken ct);
    Task AcknowledgeAsync(ulong deliveryTag, CancellationToken ct);
    Task RejectAsync(ulong deliveryTag, CancellationToken ct);
}