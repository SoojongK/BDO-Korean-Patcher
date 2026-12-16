using System.Text.Json.Serialization;

namespace BdoKoreanPatcher.ClientInspector;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LocalizationRole
{
    Reference,
    CandidateDestination,
    Other
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SnapshotChangeKind
{
    NoChangesDetected,
    Inconclusive,
    InstallationIdentityChanged,
    RegionChanged,
    SteamBuildChanged,
    AdsVersionChanged,
    LocalizationVersionChanged,
    FileContentChanged,
    LanguageSettingChanged,
    FileAdded,
    FileRemoved,
    FileMissing
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SnapshotLoadStatus
{
    Ok,
    NotFound,
    CorruptedRecovered,
    UnsupportedSchema
}

public sealed record LocFileSnapshot(
    string LanguageCode,
    string Filename,
    LocalizationRole Role,
    int? Version,
    bool Exists,
    long? SizeBytes,
    string? Sha256);

public sealed class ClientSnapshot
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string? GameDirectory { get; set; }
    public string SteamBuildId { get; set; } = string.Empty;
    public int? AdsVersion { get; set; }
    public string? Region { get; set; }
    public string? CurrentLanguage { get; set; }
    public DateTimeOffset CapturedAtUtc { get; set; }
    public bool IsConsistent { get; set; } = true;
    public List<string> ConsistencyWarnings { get; set; } = [];
    public List<LocFileSnapshot> LocalizationFiles { get; set; } = [];

    public LocFileSnapshot? GetByLanguage(string langCode) =>
        LocalizationFiles.FirstOrDefault(f =>
            string.Equals(f.LanguageCode, langCode, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Persistent application state separating the last explicitly validated
/// baseline from the last ordinary observed snapshot.
/// </summary>
public sealed class SnapshotStateDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public ClientSnapshot? LastValidatedSnapshot { get; set; }
    public ClientSnapshot? LastObservedSnapshot { get; set; }
}

public sealed record SnapshotLoadResult<T>(
    SnapshotLoadStatus Status,
    T? Value,
    string? Message = null,
    string? QuarantinedPath = null);

public sealed record SnapshotChange(
    SnapshotChangeKind Kind,
    string Detail,
    string? LanguageCode = null,
    LocalizationRole? Role = null);

public sealed class SnapshotComparisonResult
{
    public bool IsInconclusive { get; set; }
    public bool HasChanges { get; set; }
    public bool ReferenceLocalizationChanged { get; set; }
    public List<string> ChangedCandidateDestinations { get; } = [];
    public List<SnapshotChange> Changes { get; } = [];
}
