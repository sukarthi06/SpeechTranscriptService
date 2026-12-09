namespace SpeechTranscriptService.Domain.ValueObjects;

/// <summary>
/// Published by VoiceCaptureService to the "recording.completed" fanout exchange
/// when a recording stops. Property names must match the publisher (PascalCase JSON).
/// </summary>
public record RecordingCompletedMessage(
    Guid RecordingId,
    DateTimeOffset CompletedAt);