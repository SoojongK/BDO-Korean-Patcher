using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace BdoKoreanPatcher.DataProvider;

/// <summary>
/// Configurable GitHub-based localization package provider supporting:
/// - Read-only repository metadata inspection (including historical BDOKRPatchData)
/// - Strict package manifest authorization & compatibility validation
/// - Bounded, atomic downloads into application-owned cache with SHA-256
///   verification, progress reporting, cancellation, timeout, and retry
/// </summary>
public sealed class GitHubPatchDataProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly GitHubProviderOptions _options;

    public GitHubPatchDataProvider(HttpClient httpClient, GitHubProviderOptions? options = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? new GitHubProviderOptions();
    }

    public async Task<RepositoryMetadataReport> InspectRepositoryAsync(CancellationToken cancellationToken = default)
    {
        string requested = $"{_options.RepositoryOwner}/{_options.RepositoryName}";
        string repoUrl = $"https://api.github.com/repos/{_options.RepositoryOwner}/{_options.RepositoryName}";

        try
        {
            using HttpResponseMessage repoResp = await SendWithRetryAsync(
                () => CreateGitHubGet(repoUrl), cancellationToken);

            if (!repoResp.IsSuccessStatusCode)
            {
                return new RepositoryMetadataReport(
                    false, requested, null, null, null, null, false, true,
                    $"GitHub API returned HTTP {(int)repoResp.StatusCode} ({repoResp.ReasonPhrase}).");
            }

            string repoJson = await repoResp.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument repoDoc = JsonDocument.Parse(repoJson);
            JsonElement root = repoDoc.RootElement;

            string? fullName = root.TryGetProperty("full_name", out var fn) ? fn.GetString() : requested;
            string? defaultBranch = root.TryGetProperty("default_branch", out var db) ? db.GetString() : _options.Branch;
            bool isArchived = root.TryGetProperty("archived", out var ar) && ar.GetBoolean();
            DateTimeOffset? pushedAt = root.TryGetProperty("pushed_at", out var pa) &&
                                       DateTimeOffset.TryParse(pa.GetString(), out var dt)
                ? dt
                : null;

            string? latestSha = null;
            string branchToCheck = string.IsNullOrWhiteSpace(defaultBranch) ? _options.Branch : defaultBranch;
            string branchUrl = $"https://api.github.com/repos/{fullName}/branches/{branchToCheck}";

            using HttpResponseMessage branchResp = await SendWithRetryAsync(
                () => CreateGitHubGet(branchUrl), cancellationToken);

            if (branchResp.IsSuccessStatusCode)
            {
                string branchJson = await branchResp.Content.ReadAsStringAsync(cancellationToken);
                using JsonDocument branchDoc = JsonDocument.Parse(branchJson);
                if (branchDoc.RootElement.TryGetProperty("commit", out var commit) &&
                    commit.TryGetProperty("sha", out var shaEl))
                {
                    latestSha = shaEl.GetString();
                }
            }

            bool isHistoricalOrStale =
                isArchived ||
                !pushedAt.HasValue ||
                (DateTimeOffset.UtcNow - pushedAt.Value) > _options.HistoricalStalenessThreshold;

            return new RepositoryMetadataReport(
                IsAccessible: true,
                RequestedRepository: requested,
                ResolvedFullName: fullName,
                DefaultBranch: defaultBranch,
                LatestCommitSha: latestSha,
                LastPushedAtUtc: pushedAt,
                IsArchived: isArchived,
                IsHistoricalOrStale: isHistoricalOrStale);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new RepositoryMetadataReport(
                false, requested, null, null, null, null, false, true, ex.Message);
        }
    }

    public async Task<PatchPackageManifest?> FetchManifestAsync(
        string manifestUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(manifestUrl))
        {
            throw new ArgumentException("Manifest URL must be specified.", nameof(manifestUrl));
        }

        using HttpResponseMessage resp = await SendWithRetryAsync(
            () => CreateGitHubGet(manifestUrl), cancellationToken);

        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<PatchPackageManifest>(json, JsonOptions);
    }

    public PackageCompatibilityResult EvaluatePackageCompatibility(
        PatchPackageManifest? manifest,
        string currentRegion,
        int currentAdsVersion,
        bool isLocallyAuthorizedSource = false)
    {
        var reasons = new List<string>();

        if (manifest is null)
        {
            reasons.Add("Package manifest is null or could not be parsed.");
            return new PackageCompatibilityResult(false, reasons);
        }

        if (manifest.SchemaVersion != PatchPackageManifest.CurrentSchemaVersion)
        {
            reasons.Add($"Unsupported package manifest schema version {manifest.SchemaVersion}.");
        }

        if (!isLocallyAuthorizedSource)
        {
            reasons.Add("Source is not authorized by local policy (untrusted manifest IsAuthorized flag is insufficient).");
        }

        if (!manifest.IsAuthorized)
        {
            reasons.Add("Package is not marked as authorized for distribution/use.");
        }

        if (string.IsNullOrWhiteSpace(manifest.PackageId))
        {
            reasons.Add("Package manifest is missing PackageId.");
        }

        if (!string.Equals(manifest.TargetRegion, currentRegion, StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add($"Region mismatch: package targets '{manifest.TargetRegion}', client is '{currentRegion}'.");
        }

        if (manifest.TargetAdsVersion != currentAdsVersion)
        {
            reasons.Add($"Stale or incompatible ADS version: package targets v{manifest.TargetAdsVersion}, client is v{currentAdsVersion}.");
        }

        if (manifest.Files is null || manifest.Files.Count == 0)
        {
            reasons.Add("Package manifest contains no files.");
        }
        else
        {
            foreach (var f in manifest.Files)
            {
                if (string.IsNullOrWhiteSpace(f.FileName) ||
                    string.IsNullOrWhiteSpace(f.DownloadUrl) ||
                    string.IsNullOrWhiteSpace(f.Sha256) ||
                    f.SizeBytes <= 0)
                {
                    reasons.Add($"Incomplete file entry in manifest: '{f.FileName}'.");
                }
                else if (f.SizeBytes > _options.MaxPackageFileBytes)
                {
                    reasons.Add($"File '{f.FileName}' exceeds maximum allowed size ({f.SizeBytes:N0} > {_options.MaxPackageFileBytes:N0} bytes).");
                }
            }
        }

        return new PackageCompatibilityResult(reasons.Count == 0, reasons);
    }

    public async Task<PackageDownloadResult> DownloadAuthorizedPackageAsync(
        PatchPackageManifest manifest,
        string currentRegion,
        int currentAdsVersion,
        bool isLocallyAuthorizedSource = false,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var compat = EvaluatePackageCompatibility(manifest, currentRegion, currentAdsVersion, isLocallyAuthorizedSource);
        if (!compat.IsCompatible)
        {
            return new PackageDownloadResult(false, null, [], compat.Reasons);
        }

        string safePackageId = ValidateSingleSegmentName(manifest.PackageId, nameof(manifest.PackageId));
        string packageDir = Path.Combine(Path.GetFullPath(_options.CacheDirectory), "packages", safePackageId);
        Directory.CreateDirectory(packageDir);

        var downloaded = new List<string>();
        var errors = new List<string>();

        foreach (PatchPackageFile file in manifest.Files)
        {
            string safeFileName = ValidateSingleSegmentName(file.FileName, nameof(file.FileName));
            string finalPath = Path.Combine(packageDir, safeFileName);
            string tempPath = Path.Combine(packageDir, $".{safeFileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                using HttpResponseMessage resp = await SendWithRetryAsync(
                    () => CreateGitHubGet(file.DownloadUrl), cancellationToken);

                if (!resp.IsSuccessStatusCode)
                {
                    errors.Add($"Failed to download '{safeFileName}': HTTP {(int)resp.StatusCode}.");
                    return new PackageDownloadResult(false, null, downloaded, errors);
                }

                long? totalBytes = resp.Content.Headers.ContentLength ?? file.SizeBytes;
                long received = 0;

                await using (Stream netStream = await resp.Content.ReadAsStreamAsync(cancellationToken))
                await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] buffer = new byte[16 * 1024];
                    while (true)
                    {
                        int read = await netStream.ReadAsync(buffer, cancellationToken);
                        if (read == 0) break;

                        received += read;
                        if (received > _options.MaxPackageFileBytes)
                        {
                            errors.Add($"Download of '{safeFileName}' exceeded safety size limit.");
                            return new PackageDownloadResult(false, null, downloaded, errors);
                        }

                        await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        progress?.Report(new DownloadProgress(safeFileName, received, totalBytes));
                    }
                    await fs.FlushAsync(cancellationToken);
                }

                // Verify exact size and SHA-256 before promoting into cache.
                if (received != file.SizeBytes)
                {
                    errors.Add($"Size mismatch for '{safeFileName}': expected {file.SizeBytes}, received {received}.");
                    return new PackageDownloadResult(false, null, downloaded, errors);
                }

                string actualHash = ComputeSha256(tempPath);
                if (!string.Equals(actualHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"SHA-256 verification failed for '{safeFileName}'.");
                    return new PackageDownloadResult(false, null, downloaded, errors);
                }

                File.Move(tempPath, finalPath, overwrite: true);
                downloaded.Add(finalPath);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        return new PackageDownloadResult(true, packageDir, downloaded, errors);
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        int attempts = Math.Max(1, _options.MaxRetries);
        Exception? lastException = null;

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_options.RequestTimeout);

            try
            {
                using var req = requestFactory();
                HttpResponseMessage resp = await _httpClient.SendAsync(
                    req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

                if (!IsTransientStatus(resp.StatusCode) || attempt == attempts)
                {
                    return resp;
                }

                resp.Dispose();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                lastException = ex;
                if (attempt == attempts)
                {
                    throw;
                }
            }

            TimeSpan delay = TimeSpan.FromMilliseconds(_options.RetryBaseDelay.TotalMilliseconds * attempt);
            await Task.Delay(delay, cancellationToken);
        }

        throw lastException ?? new HttpRequestException("Request failed after retries.");
    }

    private static HttpRequestMessage CreateGitHubGet(string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("BdoKoreanPatcher/1.0");
        return req;
    }

    private static bool IsTransientStatus(HttpStatusCode code) =>
        code is HttpStatusCode.RequestTimeout or
                HttpStatusCode.TooManyRequests or
                HttpStatusCode.InternalServerError or
                HttpStatusCode.BadGateway or
                HttpStatusCode.ServiceUnavailable or
                HttpStatusCode.GatewayTimeout;

    private static string ValidateSingleSegmentName(string name, string paramName)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            Path.IsPathRooted(name) ||
            name.Contains(Path.DirectorySeparatorChar) ||
            name.Contains(Path.AltDirectorySeparatorChar) ||
            name.Contains("..", StringComparison.Ordinal) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"Unsafe cache path segment '{name}'.", paramName);
        }
        return name;
    }

    private static string ComputeSha256(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }
}
