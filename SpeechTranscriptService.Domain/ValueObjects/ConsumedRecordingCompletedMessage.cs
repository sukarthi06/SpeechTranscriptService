namespace SpeechTranscriptService.Domain.ValueObjects;

/// <summary>A recording.completed message plus the tag needed to ack/reject it.</summary>
public record ConsumedRecordingCompletedMessage(RecordingCompletedMessage Payload, ulong DeliveryTag);