using System.Security.Cryptography;
using System.Text;

namespace BdoKoreanPatcher.DataProvider;

public enum AcquisitionStageStatus
{
    NotAttempted,
    BlockedByPolicy,
    Succeeded,
    Failed
}

public enum PackageVerificationStatus
{
    Unverified,
    GitBlobSha1Verified,
    Failed
}

public enum DeploymentReadinessStatus
{
    NotReadyUnauthorized,
    NotReadyCompatibilityUnverified,
    NotReadyAcquisitionIncomplete
}

public sealed record LegacyAcquisitionItem(
    string RepositoryPath,
    string Category,
    string PinnedDownloadUrl,
    long ExpectedSizeBytes,
    string ExpectedGitBlobSha1);

public sealed class LegacyAcquisitionPlan
{
    public string ResolvedRepository { get; init; } = string.Empty;
    public string PinnedRevisionSha { get; init; } = string.Empty;
    public DataAgeState DataAge { get; init; }
    public PackageCompatibilityState Compatibility { get; init; }
    public AuthorizationState Authorization { get; init; }
    public IReadOnlyList<LegacyAcquisitionItem> Items { get; init; } = [];
    public IReadOnlyList<string> ExcludedReasons { get; init; } = [];
}

public sealed record AcquiredLegacyFile(
    string RepositoryPath,
    string CachedFilePath,
    long SizeBytes,
    string VerifiedGitBlobSha1,
    string ComputedRawSha256);

public sealed class LegacyAcquisitionResult
{
    public RepositoryAvailabilityState DiscoveryAvailability { get; init; }
    public AcquisitionStageStatus AcquisitionStatus { get; init; }
    public PackageVerificationStatus VerificationStatus { get; init; }
    public PackageCompatibilityState CompatibilityStatus { get; init; }
    public DeploymentReadinessStatus DeploymentReadiness { get; init; }
    public string? PinnedRevisionSha { get; init; }
    public IReadOnlyList<AcquiredLegacyFile> AcquiredFiles { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];

    public string FormatDiagnostics()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== Legacy Acquisition Pipeline Diagnostics ===");
        sb.AppendLine($"Source Availability : {DiscoveryAvailability}");
        sb.AppendLine($"Pinned Revision     : {PinnedRevisionSha ?? "<none>"}");
        sb.AppendLine($"Acquisition Status  : {AcquisitionStatus}");
        sb.AppendLine($"Verification Status : {VerificationStatus}");
        sb.AppendLine($"Compatibility Status: {CompatibilityStatus}");
        sb.AppendLine($"Deployment Readiness: {DeploymentReadiness}");
        sb.AppendLine($"Acquired Files      : {AcquiredFiles.Count}");
        foreach (var f in AcquiredFiles)
        {
            sb.AppendLine($"  {f.RepositoryPath} ({f.SizeBytes:N0} B) | git-blob-sha1={f.VerifiedGitBlobSha1} | raw-sha256={f.ComputedRawSha256}");
        }
        if (Errors.Count > 0)
        {
            sb.AppendLine("Errors:");
            foreach (string e in Errors) sb.AppendLine($"  - {e}");
        }
        return sb.ToString();
    }
}

/// <summary>
/// Integrates LegacyRepositoryCatalog with bounded, pinned-revision cache
/// acquisition and Git blob SHA-1 verification (distinct from raw SHA-256).
/// Never uses historical Original/ files as automatic restoration targets.
/// </summary>
public sealed class LegacyPackageAcquirer
{
    private readonly HttpClient _httpClient;
    private readonly GitHubProviderOptions _options;

    public LegacyPackageAcquirer(HttpClient httpClient, GitHubProviderOptions? options = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? new GitHubProviderOptions();
    }

    public LegacyAcquisitionPlan BuildPlan(
        LegacyCatalogReport catalog,
        IReadOnlySet<string>? explicitRepositoryPaths = null)
    {
        if (catalog.Availability != RepositoryAvailabilityState.Accessible ||
            string.IsNullOrWhiteSpace(catalog.ResolvedRepository) ||
            string.IsNullOrWhiteSpace(catalog.RevisionSha))
        {
            throw new InvalidOperationException(
                "Cannot build acquisition plan: catalog is unavailable or missing a pinned revision SHA.");
        }

        var items = new List<LegacyAcquisitionItem>();
        var excluded = new List<string>();

        foreach (LegacyCatalogEntry entry in catalog.Entries)
        {
            // Never use historical Original/ files as automatic restoration targets.
            if (string.Equals(entry.Category, "Original", StringComparison.OrdinalIgnoreCase) ||
                entry.Path.StartsWith("Original/", StringComparison.OrdinalIgnoreCase))
            {
                excluded.Add($"Excluded '{entry.Path}': historical Original/ files are never used as automatic restoration targets.");
                continue;
            }

            if (explicitRepositoryPaths is not null && !explicitRepositoryPaths.Contains(entry.Path))
            {
                continue;
            }

            string pinnedUrl =
                $"https://raw.githubusercontent.com/{catalog.ResolvedRepository}/{catalog.RevisionSha}/{Uri.EscapeDataString(entry.Path).Replace("%2F", "/")}";

            items.Add(new LegacyAcquisitionItem(
                RepositoryPath: entry.Path,
                Category: entry.Category,
                PinnedDownloadUrl: pinnedUrl,
                ExpectedSizeBytes: entry.SizeBytes,
                ExpectedGitBlobSha1: entry.BlobSha));
        }

        return new LegacyAcquisitionPlan
        {
            ResolvedRepository = catalog.ResolvedRepository,
            PinnedRevisionSha = catalog.RevisionSha,
            DataAge = catalog.DataAge,
            Compatibility = catalog.Compatibility,
            Authorization = catalog.Authorization,
            Items = items,
            ExcludedReasons = excluded
        };
    }

    public async Task<LegacyAcquisitionResult> AcquireAsync(
        LegacyAcquisitionPlan plan,
        bool isPermittedByPolicy,
        CancellationToken cancellationToken = default)
    {
        if (!isPermittedByPolicy)
        {
            return new LegacyAcquisitionResult
            {
                DiscoveryAvailability = RepositoryAvailabilityState.Accessible,
                AcquisitionStatus = AcquisitionStageStatus.BlockedByPolicy,
                VerificationStatus = PackageVerificationStatus.Unverified,
                CompatibilityStatus = plan.Compatibility,
                DeploymentReadiness = DeploymentReadinessStatus.NotReadyUnauthorized,
                PinnedRevisionSha = plan.PinnedRevisionSha,
                Errors = ["Acquisition blocked: package download is not permitted by local policy."]
            };
        }

        string cacheRoot = Path.Combine(
            Path.GetFullPath(_options.CacheDirectory),
            "legacy",
            plan.PinnedRevisionSha);
        Directory.CreateDirectory(cacheRoot);

        var acquired = new List<AcquiredLegacyFile>();
        var errors = new List<string>();

        foreach (LegacyAcquisitionItem item in plan.Items)
        {
            if (item.ExpectedSizeBytes > _options.MaxPackageFileBytes)
            {
                errors.Add($"Item '{item.RepositoryPath}' exceeds max allowed size ({item.ExpectedSizeBytes:N0} bytes).");
                return BuildFailure(plan, acquired, errors, PackageVerificationStatus.Failed);
            }

            string safeFileName = item.RepositoryPath.Replace('/', '_').Replace('\\', '_');
            string finalPath = Path.Combine(cacheRoot, safeFileName);
            string tempPath = Path.Combine(cacheRoot, $".{safeFileName}.{Guid.NewGuid():N}.tmp");

            // Reuse already-cached file if size and Git blob SHA-1 match (avoids unnecessary downloads).
            if (File.Exists(finalPath) && new FileInfo(finalPath).Length == item.ExpectedSizeBytes)
            {
                byte[] existingBytes = await File.ReadAllBytesAsync(finalPath, cancellationToken);
                string existingBlobSha1 = ComputeGitBlobSha1(existingBytes);
                if (string.Equals(existingBlobSha1, item.ExpectedGitBlobSha1, StringComparison.OrdinalIgnoreCase))
                {
                    string existingRawSha256 = Convert.ToHexString(SHA256.HashData(existingBytes));
                    acquired.Add(new AcquiredLegacyFile(
                        item.RepositoryPath,
                        finalPath,
                        existingBytes.LongLength,
                        existingBlobSha1,
                        existingRawSha256));
                    continue;
                }
            }

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(_options.RequestTimeout);

                using var req = new HttpRequestMessage(HttpMethod.Get, item.PinnedDownloadUrl);
                req.Headers.UserAgent.ParseAdd("BdoKoreanPatcher/1.0");
                using HttpResponseMessage resp = await _httpClient.SendAsync(
                    req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

                if (!resp.IsSuccessStatusCode)
                {
                    errors.Add($"Download failed for '{item.RepositoryPath}': HTTP {(int)resp.StatusCode}.");
                    return BuildFailure(plan, acquired, errors, PackageVerificationStatus.Unverified);
                }

                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token);
                if (bytes.LongLength != item.ExpectedSizeBytes)
                {
                    errors.Add($"Size mismatch for '{item.RepositoryPath}': expected {item.ExpectedSizeBytes}, got {bytes.LongLength}.");
                    return BuildFailure(plan, acquired, errors, PackageVerificationStatus.Failed);
                }

                // Verify Git blob SHA-1: SHA1("blob <size>\0" + rawBytes) — NOT raw SHA-256!
                string actualGitBlobSha1 = ComputeGitBlobSha1(bytes);
                if (!string.Equals(actualGitBlobSha1, item.ExpectedGitBlobSha1, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(
                        $"Git blob SHA-1 mismatch for '{item.RepositoryPath}': expected {item.ExpectedGitBlobSha1}, got {actualGitBlobSha1}.");
                    return BuildFailure(plan, acquired, errors, PackageVerificationStatus.Failed);
                }

                string rawSha256 = Convert.ToHexString(SHA256.HashData(bytes));
                await File.WriteAllBytesAsync(tempPath, bytes, timeoutCts.Token);
                File.Move(tempPath, finalPath, overwrite: true);

                acquired.Add(new AcquiredLegacyFile(
                    item.RepositoryPath,
                    finalPath,
                    bytes.LongLength,
                    actualGitBlobSha1,
                    rawSha256));
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        return new LegacyAcquisitionResult
        {
            DiscoveryAvailability = RepositoryAvailabilityState.Accessible,
            AcquisitionStatus = AcquisitionStageStatus.Succeeded,
            VerificationStatus = PackageVerificationStatus.GitBlobSha1Verified,
            CompatibilityStatus = plan.Compatibility,
            DeploymentReadiness = DeploymentReadinessStatus.NotReadyCompatibilityUnverified,
            PinnedRevisionSha = plan.PinnedRevisionSha,
            AcquiredFiles = acquired
        };
    }

    public static string ComputeGitBlobSha1(byte[] content)
    {
        byte[] header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        byte[] combined = new byte[header.Length + content.Length];
        header.CopyTo(combined, 0);
        content.CopyTo(combined, header.Length);
        return Convert.ToHexStringLower(SHA1.HashData(combined));
    }

    private static LegacyAcquisitionResult BuildFailure(
        LegacyAcquisitionPlan plan,
        List<AcquiredLegacyFile> acquired,
        List<string> errors,
        PackageVerificationStatus verificationStatus) =>
        new()
        {
            DiscoveryAvailability = RepositoryAvailabilityState.Accessible,
            AcquisitionStatus = AcquisitionStageStatus.Failed,
            VerificationStatus = verificationStatus,
            CompatibilityStatus = plan.Compatibility,
            DeploymentReadiness = DeploymentReadinessStatus.NotReadyAcquisitionIncomplete,
            PinnedRevisionSha = plan.PinnedRevisionSha,
            AcquiredFiles = acquired,
            Errors = errors
        };
}
