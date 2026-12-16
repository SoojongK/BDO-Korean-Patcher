using System.Net;
using System.Text.Json;

namespace BdoKoreanPatcher.DataProvider;

/// <summary>
/// Read-only catalog inspector for the legacy BDOKRPatchData repository layout.
/// Resolves repository redirects and enumerates public metadata without
/// downloading binary asset payloads or requiring a custom PatchPackageManifest.
/// </summary>
public sealed class LegacyRepositoryCatalog
{
    private readonly HttpClient _httpClient;
    private readonly GitHubProviderOptions _options;

    public LegacyRepositoryCatalog(HttpClient httpClient, GitHubProviderOptions? options = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? new GitHubProviderOptions();
    }

    public async Task<LegacyCatalogReport> InspectAsync(
        AuthorizationState localAuthorizationPolicy = AuthorizationState.Unverified,
        CancellationToken cancellationToken = default)
    {
        string requested = $"{_options.RepositoryOwner}/{_options.RepositoryName}";
        string repoUrl = $"https://api.github.com/repos/{_options.RepositoryOwner}/{_options.RepositoryName}";

        try
        {
            using HttpResponseMessage repoResp = await SendGitHubGetAsync(repoUrl, cancellationToken);
            if (repoResp.StatusCode == HttpStatusCode.NotFound)
            {
                return BuildUnavailable(requested, RepositoryAvailabilityState.NotFound, localAuthorizationPolicy, "Repository returned HTTP 404.");
            }
            if (!repoResp.IsSuccessStatusCode)
            {
                return BuildUnavailable(requested, RepositoryAvailabilityState.Unavailable, localAuthorizationPolicy, $"Repository API returned HTTP {(int)repoResp.StatusCode}.");
            }

            string repoJson = await repoResp.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument repoDoc = JsonDocument.Parse(repoJson);
            JsonElement root = repoDoc.RootElement;

            string resolvedFullName = root.TryGetProperty("full_name", out var fn) && !string.IsNullOrWhiteSpace(fn.GetString())
                ? fn.GetString()!
                : requested;
            string branch = root.TryGetProperty("default_branch", out var db) && !string.IsNullOrWhiteSpace(db.GetString())
                ? db.GetString()!
                : _options.Branch;
            DateTimeOffset? pushedAt = root.TryGetProperty("pushed_at", out var pa) &&
                                       DateTimeOffset.TryParse(pa.GetString(), out var dt)
                ? dt
                : null;

            string treeUrl = $"https://api.github.com/repos/{resolvedFullName}/git/trees/{branch}?recursive=1";
            using HttpResponseMessage treeResp = await SendGitHubGetAsync(treeUrl, cancellationToken);
            if (!treeResp.IsSuccessStatusCode)
            {
                return BuildUnavailable(requested, RepositoryAvailabilityState.Unavailable, localAuthorizationPolicy, $"Git tree API returned HTTP {(int)treeResp.StatusCode}.");
            }

            string treeJson = await treeResp.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument treeDoc = JsonDocument.Parse(treeJson);
            string? revisionSha = treeDoc.RootElement.TryGetProperty("sha", out var shaEl) ? shaEl.GetString() : null;

            var entries = new List<LegacyCatalogEntry>();
            if (treeDoc.RootElement.TryGetProperty("tree", out var treeArray) && treeArray.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in treeArray.EnumerateArray())
                {
                    if (!item.TryGetProperty("type", out var typeEl) || typeEl.GetString() != "blob")
                    {
                        continue;
                    }

                    string path = item.TryGetProperty("path", out var pathEl) ? (pathEl.GetString() ?? string.Empty) : string.Empty;
                    long size = item.TryGetProperty("size", out var sizeEl) ? sizeEl.GetInt64() : 0;
                    string blobSha = item.TryGetProperty("sha", out var bShaEl) ? (bShaEl.GetString() ?? string.Empty) : string.Empty;
                    string category = ClassifyLegacyPath(path);

                    entries.Add(new LegacyCatalogEntry(path, category, size, blobSha));
                }
            }

            DataAgeState age = !pushedAt.HasValue
                ? DataAgeState.Unknown
                : (DateTimeOffset.UtcNow - pushedAt.Value) > _options.HistoricalStalenessThreshold
                    ? DataAgeState.Historical
                    : DataAgeState.Recent;

            // Do NOT classify a legacy package as incompatible solely because of its commit date.
            // Compatibility remains UnknownUnverified until format/version verification is performed.
            return new LegacyCatalogReport
            {
                RequestedRepository = requested,
                ResolvedRepository = resolvedFullName,
                Branch = branch,
                RevisionSha = revisionSha,
                LastCommitDateUtc = pushedAt,
                Availability = RepositoryAvailabilityState.Accessible,
                DataAge = age,
                Compatibility = PackageCompatibilityState.UnknownUnverified,
                Authorization = localAuthorizationPolicy,
                Entries = entries
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return BuildUnavailable(requested, RepositoryAvailabilityState.Unavailable, localAuthorizationPolicy, ex.Message);
        }
    }

    private static string ClassifyLegacyPath(string path)
    {
        if (path.StartsWith("Data/font/", StringComparison.OrdinalIgnoreCase)) return "Font";
        if (path.StartsWith("Data/", StringComparison.OrdinalIgnoreCase)) return "PatchData";
        if (path.StartsWith("Original/", StringComparison.OrdinalIgnoreCase)) return "Original";
        if (path.StartsWith("Release/", StringComparison.OrdinalIgnoreCase)) return "Release";
        return "Metadata";
    }

    private async Task<HttpResponseMessage> SendGitHubGetAsync(string url, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.RequestTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("BdoKoreanPatcher/1.0");
        return await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
    }

    private static LegacyCatalogReport BuildUnavailable(
        string requested,
        RepositoryAvailabilityState availability,
        AuthorizationState auth,
        string error) =>
        new()
        {
            RequestedRepository = requested,
            Availability = availability,
            DataAge = DataAgeState.Unknown,
            Compatibility = PackageCompatibilityState.UnknownUnverified,
            Authorization = auth,
            ErrorMessage = error
        };
}
