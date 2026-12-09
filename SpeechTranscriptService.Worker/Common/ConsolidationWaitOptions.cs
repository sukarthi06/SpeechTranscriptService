namespace SpeechTranscriptService.Worker.Common;

public sealed class ConsolidationWaitOptions
{
    public const string SectionName = "TranscriptConsolidation";

    /// <summary>How often to ask whether every chunk of the recording has its transcript.</summary>
    public int PollIntervalSeconds { get; init; } = 3;

    /// <summary>
    /// How long to wait for all chunks before giving up. Must stay well below RabbitMQ's
    /// 30-minute ack timeout, because the merge and upload still run after the wait.
    /// </summary>
    public int MaxWaitMinutes { get; init; } = 15;
}