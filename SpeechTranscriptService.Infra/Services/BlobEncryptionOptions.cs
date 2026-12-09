namespace SpeechTranscriptService.Infra.Services;

public sealed class BlobEncryptionOptions
{
    public const string SectionName = "BlobEncryption";
    public const string PhiClientKey = "phi";

    /// <summary>
    /// Only honoured in Local. Outside Local, PHI blobs are always encrypted and this value is ignored.
    /// </summary>
    public bool Enabled { get; init; }
    public string KeyId { get; init; } = string.Empty;
}