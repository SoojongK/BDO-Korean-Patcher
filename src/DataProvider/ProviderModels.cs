namespace BdoKoreanPatcher.DataProvider;

public sealed record GitHubProviderOptions
{
    public string RepositoryOwner { get; init; } = "E2Slayer";
    public string RepositoryName { get; init; } = "BDOKRPatchData";
    public string Branch { get; init; } = "master";
    public string? PackageManifestUrl { get; init; }
    public string CacheDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BdoKoreanPatcher",
        "cache");
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxRetries { get; init; } = 3;
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMilliseconds(250);
    public long MaxPackageFileBytes { get; init; } = 128L * 1024 * 1024;
    public TimeSpan HistoricalStalenessThreshold { get; init; } = TimeSpan.FromDays(365);
}

public sealed record RepositoryMetadataReport(
    bool IsAccessible,
    string RequestedRepository,
    string? ResolvedFullName,
    string? DefaultBranch,
    string? LatestCommitSha,
    DateTimeOffset? LastPushedAtUtc,
    bool IsArchived,
    bool IsHistoricalOrStale,
    string? ErrorMessage = null);

public sealed record PatchPackageFile(
    string FileName,
    string DownloadUrl,
    long SizeBytes,
    string Sha256);

public sealed class PatchPackageManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string PackageId { get; set; } = string.Empty;
    public string TargetRegion { get; set; } = string.Empty;
    public int TargetAdsVersion { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public bool IsAuthorized { get; set; }
    public List<PatchPackageFile> Files { get; set; } = [];
}

public sealed record DownloadProgress(
    string FileName,
    long BytesReceived,
    long? TotalBytes);

public sealed record PackageCompatibilityResult(
    bool IsCompatible,
    IReadOnlyList<string> Reasons);

public sealed record PackageDownloadResult(
    bool Succeeded,
    string? CachedPackageDirectory,
    IReadOnlyList<string> DownloadedFiles,
    IReadOnlyList<string> Errors);

public enum RepositoryAvailabilityState
{
    Accessible,
    NotFound,
    Unavailable
}

public enum DataAgeState
{
    Unknown,
    Recent,
    Historical
}

public enum PackageCompatibilityState
{
    UnknownUnverified,
    Compatible,
    Incompatible
}

public enum AuthorizationState
{
    Unverified,
    AuthorizedByLocalPolicy,
    Unauthorized
}

public sealed record LegacyCatalogEntry(
    string Path,
    string Category,
    long SizeBytes,
    string BlobSha);

public sealed class LegacyCatalogReport
{
    public string RequestedRepository { get; init; } = string.Empty;
    public string? ResolvedRepository { get; init; }
    public string? Branch { get; init; }
    public string? RevisionSha { get; init; }
    public DateTimeOffset? LastCommitDateUtc { get; init; }
    public RepositoryAvailabilityState Availability { get; init; }
    public DataAgeState DataAge { get; init; }
    public PackageCompatibilityState Compatibility { get; init; }
    public AuthorizationState Authorization { get; init; }
    public IReadOnlyList<LegacyCatalogEntry> Entries { get; init; } = [];
    public string? ErrorMessage { get; init; }

    public string FormatDiagnostics()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== Legacy Repository Catalog Diagnostics ===");
        sb.AppendLine($"Requested Repo : {RequestedRepository}");
        sb.AppendLine($"Resolved Repo  : {ResolvedRepository ?? "<unresolved>"}");
        sb.AppendLine($"Branch / Rev   : {Branch ?? "<unknown>"} @ {RevisionSha ?? "<unknown>"}");
        sb.AppendLine($"Last Commit UTC: {LastCommitDateUtc?.ToString("O") ?? "<unknown>"}");
        sb.AppendLine($"Availability   : {Availability}");
        sb.AppendLine($"Data Age       : {DataAge}");
        sb.AppendLine($"Compatibility  : {Compatibility}");
        sb.AppendLine($"Authorization  : {Authorization}");
        sb.AppendLine($"Catalog Entries: {Entries.Count}");
        foreach (var e in Entries)
        {
            sb.AppendLine($"  [{e.Category,-10}] {e.Path,-42} {e.SizeBytes,12:N0} bytes");
        }
        if (!string.IsNullOrWhiteSpace(ErrorMessage))
        {
            sb.AppendLine($"Error          : {ErrorMessage}");
        }
        return sb.ToString();
    }
}
