using System.Text.Json.Serialization;

namespace BdoKoreanPatcher.BackupRecovery;

public sealed record BackupFileEntry(
    string RelativePath,
    long SizeBytes,
    string Sha256,
    string BackupFileName,
    bool OriginallyAbsent = false);

public sealed class BackupManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string BackupId { get; set; } = string.Empty;
    public string InstallationIdentity { get; set; } = string.Empty;
    public string SourceVersion { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public List<BackupFileEntry> Entries { get; set; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TransactionState
{
    None,
    BackingUp,
    Applying,
    Restoring,
    Committed,
    RolledBack
}

public sealed class TransactionJournal
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string TransactionId { get; set; } = string.Empty;
    public string BackupId { get; set; } = string.Empty;
    public string InstallationIdentity { get; set; } = string.Empty;
    public string SourceVersion { get; set; } = string.Empty;
    public TransactionState State { get; set; } = TransactionState.None;
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public List<string> TargetRelativePaths { get; set; } = [];
    public Dictionary<string, string> ExpectedOriginalFileSha256 { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ExpectedOutputFileSha256 { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsInterrupted =>
        State is TransactionState.BackingUp or TransactionState.Applying or TransactionState.Restoring;
}

public sealed record VerificationResult(
    bool IsValid,
    IReadOnlyList<string> Errors);

public sealed record RestoreEligibilityResult(
    bool IsEligible,
    IReadOnlyList<string> Reasons);

public sealed record RecoveryResult(
    bool Recovered,
    bool HadInterruptedTransaction,
    IReadOnlyList<string> RestoredRelativePaths,
    IReadOnlyList<string> RemovedRelativePaths,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Errors);

public sealed class OperationLockedException : IOException
{
    public OperationLockedException(string message) : base(message) { }
}
