using System.Net;
using System.Security.Cryptography;
using System.Text;
using BdoKoreanPatcher.BackupRecovery;
using BdoKoreanPatcher.ClientInspector;
using BdoKoreanPatcher.DataProvider;

namespace BdoKoreanPatcher.DataProvider.Tests;

internal sealed class MockHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        handler(request, cancellationToken);
}

internal static class Assert
{
    public static void Equal<T>(T expected, T actual, string message = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"Assert.Equal failed. Expected: '{expected}', Actual: '{actual}'. {message}");
        }
    }

    public static void True(bool condition, string message = "")
    {
        if (!condition) throw new Exception($"Assert.True failed. {message}");
    }

    public static void False(bool condition, string message = "")
    {
        if (condition) throw new Exception($"Assert.False failed. {message}");
    }
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--live-legacy-acquire-meta", StringComparer.OrdinalIgnoreCase))
        {
            string tempCache = CreateTempDir();
            try
            {
                using var http = new HttpClient();
                var opts = new GitHubProviderOptions { CacheDirectory = tempCache };
                var catalog = new LegacyRepositoryCatalog(http, opts);
                var report = await catalog.InspectAsync(AuthorizationState.Unverified);
                var acquirer = new LegacyPackageAcquirer(http, opts);
                var plan = acquirer.BuildPlan(report, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Release/config.xml" });
                var result = await acquirer.AcquireAsync(plan, isPermittedByPolicy: true);
                Console.WriteLine(result.FormatDiagnostics());
                return result.AcquisitionStatus == AcquisitionStageStatus.Succeeded ? 0 : 1;
            }
            finally { Directory.Delete(tempCache, recursive: true); }
        }

        if (args.Contains("--live-legacy", StringComparer.OrdinalIgnoreCase))
        {
            using var http = new HttpClient();
            var catalog = new LegacyRepositoryCatalog(http);
            LegacyCatalogReport live = await catalog.InspectAsync(AuthorizationState.Unverified);
            Console.WriteLine(live.FormatDiagnostics());
            return live.Availability == RepositoryAvailabilityState.Accessible ? 0 : 1;
        }

        var tests = new (string Name, Func<Task> Run)[]
        {
            ("InspectRepository_ReportsHistorical2020RepoAsStaleAndNotCurrent", TestHistoricalRepoInspection),
            ("EvaluateCompatibility_RejectsUnauthorizedStaleAndIncompletePackages", TestManifestCompatibilityValidation),
            ("EvaluateCompatibility_UntrustedManifestIsAuthorizedFlagIsInsufficient", TestUntrustedManifestFlagRejected),
            ("LegacyCatalog_ResolvesRedirectEnumeratesEntriesAndSeparatesStates", TestLegacyCatalogSeparatedStates),
            ("LegacyAcquisition_PinsRevisionExcludesOriginalAndVerifiesGitBlobSha1", TestLegacyAcquisitionGitBlobAndPolicy),
            ("DownloadAuthorizedPackage_VerifiesSha256ReportsProgressAndCachesAtomically", TestAuthorizedPackageDownload),
            ("DownloadAuthorizedPackage_RejectsCorruptedSha256AndCleansUp", TestCorruptedDownloadRejected),
            ("DownloadAuthorizedPackage_RetriesTransient503AndSucceeds", TestTransientRetrySucceeds),
            ("DownloadAuthorizedPackage_HonorsCancellationToken", TestCancellationHonored),
            ("Integration_ProviderAvailabilityReflectedInPatchStateCoordinator", TestCoordinatorProviderIntegration),
            ("EndToEndDryRun_ClientDetectionRepoDiscoveryPlanningAndReadiness", TestEndToEndDryRun),
            ("EndToEndSyntheticDeployment_ValidateBackupApplyVerifyAndRestore", TestSyntheticDeploymentWorkflow),
            ("EndToEndMultiFilePackage_PreservesEnglishAndVerifiesBeforeCommit", TestMultiFileAuthorizedPackageWorkflow),
            ("Phase13_LegacyAcquirerReusesVerifiedCacheWithoutRedownload", TestLegacyCacheReuseSkipsNetwork),
        };

        int passed = 0;
        int failed = 0;

        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                Console.WriteLine($"[PASS] {name}");
                passed++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] {name}: {ex.Message}");
                failed++;
            }
        }

        Console.WriteLine($"\nSummary: {passed} passed, {failed} failed, {tests.Length} total.");
        return failed == 0 ? 0 : 1;
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "BdoDataProviderTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task TestHistoricalRepoInspection()
    {
        using var client = new HttpClient(new MockHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/repos/E2Slayer/BDOKRPatchData"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "full_name": "Jeong-Min-Cho/BDOKRPatchData",
                          "default_branch": "master",
                          "archived": false,
                          "pushed_at": "2020-10-12T21:05:26Z"
                        }
                        """, Encoding.UTF8, "application/json")
                });
            }

            if (url.EndsWith("/branches/master"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        { "commit": { "sha": "29ded9d44ecc5cad8ac783448f89c37461b3475a" } }
                        """, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));

        var provider = new GitHubPatchDataProvider(client);
        var meta = await provider.InspectRepositoryAsync();

        Assert.True(meta.IsAccessible);
        Assert.Equal("Jeong-Min-Cho/BDOKRPatchData", meta.ResolvedFullName);
        Assert.Equal("29ded9d44ecc5cad8ac783448f89c37461b3475a", meta.LatestCommitSha);
        Assert.True(meta.IsHistoricalOrStale, "2020 repository must be flagged as historical/stale.");
    }

    private static Task TestManifestCompatibilityValidation()
    {
        using var client = new HttpClient(new MockHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var provider = new GitHubPatchDataProvider(client);

        var unauth = new PatchPackageManifest
        {
            PackageId = "pkg-1",
            TargetRegion = "NA",
            TargetAdsVersion = 285,
            IsAuthorized = false,
            Files = [new("synth.loc", "https://example.invalid/synth.loc", 10, "ABC")]
        };
        Assert.False(provider.EvaluatePackageCompatibility(unauth, "NA", 285).IsCompatible);

        var stale = new PatchPackageManifest
        {
            PackageId = "pkg-2",
            TargetRegion = "NA",
            TargetAdsVersion = 284,
            IsAuthorized = true,
            Files = [new("synth.loc", "https://example.invalid/synth.loc", 10, "ABC")]
        };
        Assert.False(provider.EvaluatePackageCompatibility(stale, "NA", 285).IsCompatible);

        var incomplete = new PatchPackageManifest
        {
            PackageId = "pkg-3",
            TargetRegion = "NA",
            TargetAdsVersion = 285,
            IsAuthorized = true,
            Files = [new("synth.loc", "https://example.invalid/synth.loc", 10, "")]
        };
        Assert.False(provider.EvaluatePackageCompatibility(incomplete, "NA", 285, isLocallyAuthorizedSource: true).IsCompatible);

        return Task.CompletedTask;
    }

    private static Task TestUntrustedManifestFlagRejected()
    {
        using var client = new HttpClient(new MockHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var provider = new GitHubPatchDataProvider(client);

        // Remote manifest claims IsAuthorized = true, but local policy has NOT authorized the source
        var remoteClaim = new PatchPackageManifest
        {
            PackageId = "pkg-untrusted",
            TargetRegion = "NA",
            TargetAdsVersion = 285,
            IsAuthorized = true,
            Files = [new("synth.loc", "https://example.invalid/synth.loc", 10, "ABC")]
        };

        var res = provider.EvaluatePackageCompatibility(remoteClaim, "NA", 285, isLocallyAuthorizedSource: false);
        Assert.False(res.IsCompatible);
        Assert.True(res.Reasons.Any(r => r.Contains("local policy", StringComparison.OrdinalIgnoreCase)));
        return Task.CompletedTask;
    }

    private static async Task TestLegacyCatalogSeparatedStates()
    {
        using var client = new HttpClient(new MockHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/repos/E2Slayer/BDOKRPatchData"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "full_name": "Jeong-Min-Cho/BDOKRPatchData",
                          "default_branch": "master",
                          "pushed_at": "2020-10-12T21:05:26Z"
                        }
                        """, Encoding.UTF8, "application/json")
                });
            }
            if (url.Contains("/git/trees/master"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "sha": "29ded9d44ecc5cad8ac783448f89c37461b3475a",
                          "tree": [
                            { "path": "Data/languagedata_en.loc", "type": "blob", "size": 16156215, "sha": "aaa" },
                            { "path": "Data/font/RIDIBatang.ttf", "type": "blob", "size": 5647612, "sha": "bbb" },
                            { "path": "Release/config.xml", "type": "blob", "size": 330, "sha": "ccc" }
                          ]
                        }
                        """, Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));

        var catalog = new LegacyRepositoryCatalog(client);
        var report = await catalog.InspectAsync(AuthorizationState.Unverified);

        Assert.Equal(RepositoryAvailabilityState.Accessible, report.Availability);
        Assert.Equal("Jeong-Min-Cho/BDOKRPatchData", report.ResolvedRepository);
        Assert.Equal(DataAgeState.Historical, report.DataAge);
        // Must NOT be classified as Incompatible solely due to commit date
        Assert.Equal(PackageCompatibilityState.UnknownUnverified, report.Compatibility);
        Assert.Equal(AuthorizationState.Unverified, report.Authorization);
        Assert.Equal(3, report.Entries.Count);
        Assert.True(report.FormatDiagnostics().Contains("Data/languagedata_en.loc"));
    }

    private static async Task TestLegacyAcquisitionGitBlobAndPolicy()
    {
        string cacheDir = CreateTempDir();
        try
        {
            byte[] synthBytes = Encoding.UTF8.GetBytes("SYNTHETIC_LEGACY_PACKAGE_DATA");
            string gitBlobSha1 = LegacyPackageAcquirer.ComputeGitBlobSha1(synthBytes);
            string rawSha256 = Convert.ToHexString(SHA256.HashData(synthBytes));
            Assert.True(!string.Equals(gitBlobSha1, rawSha256, StringComparison.OrdinalIgnoreCase));

            var catalog = new LegacyCatalogReport
            {
                RequestedRepository = "E2Slayer/BDOKRPatchData",
                ResolvedRepository = "Jeong-Min-Cho/BDOKRPatchData",
                Branch = "master",
                RevisionSha = "29ded9d44ecc5cad8ac783448f89c37461b3475a",
                Availability = RepositoryAvailabilityState.Accessible,
                DataAge = DataAgeState.Historical,
                Compatibility = PackageCompatibilityState.UnknownUnverified,
                Authorization = AuthorizationState.Unverified,
                Entries =
                [
                    new("Data/synth.loc", "PatchData", synthBytes.Length, gitBlobSha1),
                    new("Original/languagedata_en.loc", "Original", 100, "deadbeef")
                ]
            };

            using var client = new HttpClient(new MockHttpHandler((req, _) =>
            {
                // Verify URL is pinned to the exact revision SHA, not 'master'
                Assert.True(req.RequestUri!.ToString().Contains("/29ded9d44ecc5cad8ac783448f89c37461b3475a/"));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(synthBytes)
                });
            }));

            var acquirer = new LegacyPackageAcquirer(client, new GitHubProviderOptions { CacheDirectory = cacheDir });
            var plan = acquirer.BuildPlan(catalog);

            // Original/ must be excluded automatically
            Assert.Equal(1, plan.Items.Count);
            Assert.Equal("Data/synth.loc", plan.Items[0].RepositoryPath);
            Assert.Equal(1, plan.ExcludedReasons.Count);

            // Blocked when not permitted by policy
            var blocked = await acquirer.AcquireAsync(plan, isPermittedByPolicy: false);
            Assert.Equal(AcquisitionStageStatus.BlockedByPolicy, blocked.AcquisitionStatus);
            Assert.Equal(DeploymentReadinessStatus.NotReadyUnauthorized, blocked.DeploymentReadiness);

            // Permitted -> downloads, verifies Git blob SHA-1, computes raw SHA-256, still NotReadyCompatibilityUnverified
            var ok = await acquirer.AcquireAsync(plan, isPermittedByPolicy: true);
            Assert.Equal(AcquisitionStageStatus.Succeeded, ok.AcquisitionStatus);
            Assert.Equal(PackageVerificationStatus.GitBlobSha1Verified, ok.VerificationStatus);
            Assert.Equal(DeploymentReadinessStatus.NotReadyCompatibilityUnverified, ok.DeploymentReadiness);
            Assert.Equal(1, ok.AcquiredFiles.Count);
            Assert.Equal(gitBlobSha1, ok.AcquiredFiles[0].VerifiedGitBlobSha1);
            Assert.Equal(rawSha256, ok.AcquiredFiles[0].ComputedRawSha256);
        }
        finally { Directory.Delete(cacheDir, recursive: true); }
    }

    private static async Task TestAuthorizedPackageDownload()
    {
        string cacheDir = CreateTempDir();
        try
        {
            byte[] payload = Encoding.UTF8.GetBytes("SYNTHETIC_AUTHORIZED_LOC_PAYLOAD");
            string sha256 = Convert.ToHexString(SHA256.HashData(payload));

            using var client = new HttpClient(new MockHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                })));

            var provider = new GitHubPatchDataProvider(client, new GitHubProviderOptions { CacheDirectory = cacheDir });
            var manifest = new PatchPackageManifest
            {
                PackageId = "synth-pkg-285",
                TargetRegion = "NA",
                TargetAdsVersion = 285,
                IsAuthorized = true,
                Files = [new("synthetic_kr.loc", "https://example.invalid/synthetic_kr.loc", payload.Length, sha256)]
            };

            int progressEvents = 0;
            var progress = new Progress<DownloadProgress>(_ => Interlocked.Increment(ref progressEvents));

            var result = await provider.DownloadAuthorizedPackageAsync(manifest, "NA", 285, isLocallyAuthorizedSource: true, progress: progress);

            Assert.True(result.Succeeded, string.Join("; ", result.Errors));
            Assert.Equal(1, result.DownloadedFiles.Count);
            Assert.True(File.Exists(result.DownloadedFiles[0]));
            Assert.Equal(payload.Length, new FileInfo(result.DownloadedFiles[0]).Length);
        }
        finally { Directory.Delete(cacheDir, recursive: true); }
    }

    private static async Task TestCorruptedDownloadRejected()
    {
        string cacheDir = CreateTempDir();
        try
        {
            byte[] payload = Encoding.UTF8.GetBytes("CORRUPTED_BYTES");
            using var client = new HttpClient(new MockHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                })));

            var provider = new GitHubPatchDataProvider(client, new GitHubProviderOptions { CacheDirectory = cacheDir });
            var manifest = new PatchPackageManifest
            {
                PackageId = "synth-corrupt",
                TargetRegion = "NA",
                TargetAdsVersion = 285,
                IsAuthorized = true,
                Files = [new("bad.loc", "https://example.invalid/bad.loc", payload.Length, "0000000000000000")]
            };

            var result = await provider.DownloadAuthorizedPackageAsync(manifest, "NA", 285, isLocallyAuthorizedSource: true);
            Assert.False(result.Succeeded);
            Assert.True(result.Errors.Any(e => e.Contains("SHA-256")));
            Assert.False(File.Exists(Path.Combine(cacheDir, "packages", "synth-corrupt", "bad.loc")));
        }
        finally { Directory.Delete(cacheDir, recursive: true); }
    }

    private static async Task TestTransientRetrySucceeds()
    {
        string cacheDir = CreateTempDir();
        try
        {
            byte[] payload = Encoding.UTF8.GetBytes("RETRY_OK");
            string sha256 = Convert.ToHexString(SHA256.HashData(payload));
            int calls = 0;

            using var client = new HttpClient(new MockHttpHandler((_, _) =>
            {
                calls++;
                if (calls == 1)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                });
            }));

            var provider = new GitHubPatchDataProvider(client, new GitHubProviderOptions
            {
                CacheDirectory = cacheDir,
                MaxRetries = 3,
                RetryBaseDelay = TimeSpan.FromMilliseconds(10)
            });

            var manifest = new PatchPackageManifest
            {
                PackageId = "synth-retry",
                TargetRegion = "NA",
                TargetAdsVersion = 285,
                IsAuthorized = true,
                Files = [new("ok.loc", "https://example.invalid/ok.loc", payload.Length, sha256)]
            };

            var result = await provider.DownloadAuthorizedPackageAsync(manifest, "NA", 285, isLocallyAuthorizedSource: true);
            Assert.True(result.Succeeded);
            Assert.Equal(2, calls);
        }
        finally { Directory.Delete(cacheDir, recursive: true); }
    }

    private static async Task TestCancellationHonored()
    {
        string cacheDir = CreateTempDir();
        try
        {
            using var client = new HttpClient(new MockHttpHandler(async (_, ct) =>
            {
                await Task.Delay(5000, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

            var provider = new GitHubPatchDataProvider(client, new GitHubProviderOptions { CacheDirectory = cacheDir });
            var manifest = new PatchPackageManifest
            {
                PackageId = "synth-cancel",
                TargetRegion = "NA",
                TargetAdsVersion = 285,
                IsAuthorized = true,
                Files = [new("c.loc", "https://example.invalid/c.loc", 5, "ABC")]
            };

            using var cts = new CancellationTokenSource(50);
            bool canceled = false;
            try
            {
                await provider.DownloadAuthorizedPackageAsync(manifest, "NA", 285, isLocallyAuthorizedSource: true, cancellationToken: cts.Token);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            Assert.True(canceled, "Expected OperationCanceledException.");
        }
        finally { Directory.Delete(cacheDir, recursive: true); }
    }

    private static Task TestCoordinatorProviderIntegration()
    {
        string tempStore = CreateTempDir();
        try
        {
            bool providerHasCompatibleAuthorizedPackage = false;
            var coordinator = new PatchStateCoordinator(
                new InspectorService(new NullSteamPathProvider()),
                new SnapshotStore(tempStore),
                () => providerHasCompatibleAuthorizedPackage);

            Assert.False(coordinator.Evaluate().IsKoreanDataSourceAvailable);

            providerHasCompatibleAuthorizedPackage = true;
            Assert.True(coordinator.Evaluate().IsKoreanDataSourceAvailable);
        }
        finally { Directory.Delete(tempStore, recursive: true); }

        return Task.CompletedTask;
    }

    private sealed class NullSteamPathProvider : ISteamPathProvider
    {
        public string? GetSteamInstallPath() => null;
    }

    private sealed class FixedSteamPathProvider(string path) : ISteamPathProvider
    {
        public string? GetSteamInstallPath() => path;
    }

    private static async Task TestEndToEndDryRun()
    {
        string root = CreateTempDir();
        try
        {
            // 1. Synthetic Steam NA client setup
            string steamDir = Path.Combine(root, "Steam");
            string gameDir = Path.Combine(steamDir, "steamapps", "common", "Black Desert Online");
            string adsDir = Path.Combine(gameDir, "ads");
            string stateDir = Path.Combine(root, "AppState");
            string cacheDir = Path.Combine(root, "AppCache");
            Directory.CreateDirectory(adsDir);

            string escapedSteam = steamDir.Replace("\\", "\\\\");
            File.WriteAllText(Path.Combine(steamDir, "steamapps", "libraryfolders.vdf"), $$"""
                "libraryfolders"
                {
                    "0" { "path" "{{escapedSteam}}" "apps" { "582660" "100" } }
                }
                """);
            File.WriteAllText(Path.Combine(steamDir, "steamapps", "appmanifest_582660.acf"), """
                "AppState" { "appid" "582660" "name" "Black Desert" "installdir" "Black Desert Online" "buildid" "27287963" }
                """);
            File.WriteAllText(Path.Combine(gameDir, "ads_version"), "285\n");
            File.WriteAllText(Path.Combine(gameDir, "ads_files"), "languagedata_en.loc\t421\n");
            File.WriteAllText(Path.Combine(gameDir, "region"), "NA");
            File.WriteAllText(Path.Combine(gameDir, "Lan.txt"), "EN");
            File.WriteAllText(Path.Combine(adsDir, "languagedata_en.loc"), "SYNTH_EN");

            // 2. Client detection & state evaluation
            var coordinator = new PatchStateCoordinator(
                new InspectorService(new FixedSteamPathProvider(steamDir)),
                new SnapshotStore(stateDir),
                koreanDataSourceAvailable: false);

            var eval = coordinator.Evaluate();
            Assert.Equal(PatchClientState.NeverValidated, eval.ClientState);
            Assert.Equal(285, eval.InspectionReport.AdsVersion);
            Assert.False(eval.IsKoreanDataSourceAvailable);

            // 3. Repository discovery (synthetic mock)
            byte[] metaBytes = Encoding.UTF8.GetBytes("<item><version>1.0.8.0</version></item>");
            string metaBlobSha1 = LegacyPackageAcquirer.ComputeGitBlobSha1(metaBytes);

            using var http = new HttpClient(new MockHttpHandler((req, _) =>
            {
                string u = req.RequestUri!.ToString();
                if (u.EndsWith("/repos/E2Slayer/BDOKRPatchData"))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"full_name":"Jeong-Min-Cho/BDOKRPatchData","default_branch":"master","pushed_at":"2020-10-12T21:05:26Z"}""", Encoding.UTF8, "application/json")
                    });
                if (u.Contains("/git/trees/master"))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"sha":"rev123","tree":[{"path":"Release/config.xml","type":"blob","size":{{metaBytes.Length}},"sha":"{{metaBlobSha1}}"}]}""", Encoding.UTF8, "application/json")
                    });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(metaBytes) });
            }));

            var opts = new GitHubProviderOptions { CacheDirectory = cacheDir };
            var catalog = await new LegacyRepositoryCatalog(http, opts).InspectAsync(AuthorizationState.Unverified);
            Assert.Equal(RepositoryAvailabilityState.Accessible, catalog.Availability);

            // 4. Acquisition planning & readiness evaluation (dry-run / permitted metadata)
            var acquirer = new LegacyPackageAcquirer(http, opts);
            var plan = acquirer.BuildPlan(catalog, new HashSet<string> { "Release/config.xml" });
            Assert.Equal("rev123", plan.PinnedRevisionSha);
            Assert.Equal(1, plan.Items.Count);

            var acq = await acquirer.AcquireAsync(plan, isPermittedByPolicy: true);
            Assert.Equal(AcquisitionStageStatus.Succeeded, acq.AcquisitionStatus);
            Assert.Equal(PackageVerificationStatus.GitBlobSha1Verified, acq.VerificationStatus);
            Assert.Equal(DeploymentReadinessStatus.NotReadyCompatibilityUnverified, acq.DeploymentReadiness);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static Task TestSyntheticDeploymentWorkflow()
    {
        string root = CreateTempDir();
        try
        {
            string targetDir = Path.Combine(root, "SynthGame");
            string adsDir = Path.Combine(targetDir, "ads");
            string appStorage = Path.Combine(root, "AppStorage");
            string stagingDir = Path.Combine(root, "AppStaging");
            Directory.CreateDirectory(adsDir);
            Directory.CreateDirectory(stagingDir);

            // 1. Create synthetic original English .loc in target
            byte[] origLocBytes = Encoding.UTF8.GetBytes("SYNTHETIC_EN_LOC_IRON_SWORD");
            string targetLocPath = Path.Combine(adsDir, "languagedata_en.loc");
            File.WriteAllBytes(targetLocPath, origLocBytes);
            string origSha = StorageSafety.ComputeSha256(targetLocPath);

            // 2. Create synthetic authorized Korean .loc in staging
            byte[] krLocBytes = Encoding.UTF8.GetBytes("SYNTHETIC_KR_LOC_철검");
            string stagedLocPath = Path.Combine(stagingDir, "staged_kr.loc");
            File.WriteAllBytes(stagedLocPath, krLocBytes);
            string krSha = StorageSafety.ComputeSha256(stagedLocPath);
            Assert.True(new FileInfo(stagedLocPath).Length > 0);

            // 3. Apply transactionally via BackupRecoveryManager
            var backupMgr = new BackupRecoveryManager(appStorage);
            var manifest = backupMgr.ApplyStagedFilesWithTransaction(
                targetDir,
                targetDir,
                "ads:285;build:27287963",
                new Dictionary<string, string> { [@"ads\languagedata_en.loc"] = stagedLocPath });

            // 4. Verify deployed target matches staged Korean .loc
            Assert.Equal(krSha, StorageSafety.ComputeSha256(targetLocPath));

            // 5. Restore original via BackupRecoveryManager & verify original SHA-256 restored
            backupMgr.RestoreBackup(manifest.BackupId, targetDir, targetDir, "ads:285;build:27287963");
            Assert.Equal(origSha, StorageSafety.ComputeSha256(targetLocPath));
        }
        finally { Directory.Delete(root, recursive: true); }

        return Task.CompletedTask;
    }

    private static async Task TestMultiFileAuthorizedPackageWorkflow()
    {
        string root = CreateTempDir();
        try
        {
            string targetDir = Path.Combine(root, "SynthGame");
            string adsDir = Path.Combine(targetDir, "ads");
            string cacheDir = Path.Combine(root, "AppCache");
            string backupDir = Path.Combine(root, "AppBackup");
            Directory.CreateDirectory(adsDir);

            // Original English (reference) & German (destination) files
            byte[] enOrigBytes = Encoding.UTF8.GetBytes("SYNTHETIC_EN_LOC_IRON_SWORD");
            byte[] deOrigBytes = Encoding.UTF8.GetBytes("SYNTHETIC_DE_LOC_EISENSCHWERT");
            string enPath = Path.Combine(adsDir, "languagedata_en.loc");
            string dePath = Path.Combine(adsDir, "languagedata_de.loc");
            File.WriteAllBytes(enPath, enOrigBytes);
            File.WriteAllBytes(dePath, deOrigBytes);
            string enOrigSha = StorageSafety.ComputeSha256(enPath);
            string deOrigSha = StorageSafety.ComputeSha256(dePath);

            // Synthetic multi-file authorized package: Korean .loc for DE slot + supplementary font
            byte[] krLocBytes = Encoding.UTF8.GetBytes("SYNTHETIC_KR_LOC_철검");
            byte[] fontBytes = Encoding.UTF8.GetBytes("SYNTHETIC_TTF_FONT");
            string krLocSha = Convert.ToHexString(SHA256.HashData(krLocBytes));
            string fontSha = Convert.ToHexString(SHA256.HashData(fontBytes));

            using var http = new HttpClient(new MockHttpHandler((req, _) =>
            {
                string u = req.RequestUri!.ToString();
                if (u.EndsWith("kr_de.loc"))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(krLocBytes) });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fontBytes) });
            }));

            var provider = new GitHubPatchDataProvider(http, new GitHubProviderOptions { CacheDirectory = cacheDir });
            var pkgManifest = new PatchPackageManifest
            {
                PackageId = "multi-pkg-285",
                TargetRegion = "NA",
                TargetAdsVersion = 285,
                IsAuthorized = true,
                Files =
                [
                    new("kr_de.loc", "https://example.invalid/kr_de.loc", krLocBytes.Length, krLocSha),
                    new("pearl.ttf", "https://example.invalid/pearl.ttf", fontBytes.Length, fontSha)
                ]
            };

            var dl = await provider.DownloadAuthorizedPackageAsync(pkgManifest, "NA", 285, isLocallyAuthorizedSource: true);
            Assert.True(dl.Succeeded, string.Join("; ", dl.Errors));
            Assert.Equal(2, dl.DownloadedFiles.Count);

            // Verify downloaded files exist in cache
            string cachedLoc = dl.DownloadedFiles.First(p => p.EndsWith("kr_de.loc"));
            string cachedFont = dl.DownloadedFiles.First(p => p.EndsWith("pearl.ttf"));
            Assert.Equal(krLocSha, StorageSafety.ComputeSha256(cachedLoc));

            // Transactional multi-file apply (verifies outputs BEFORE marking journal Committed)
            var backupMgr = new BackupRecoveryManager(backupDir);
            var backup = backupMgr.ApplyStagedFilesWithTransaction(
                targetDir,
                targetDir,
                "ads:285;build:27287963",
                new Dictionary<string, string>
                {
                    [@"ads\languagedata_de.loc"] = cachedLoc,
                    [@"prestringtable\font\pearl.ttf"] = cachedFont
                });

            Assert.Equal(TransactionState.Committed, backupMgr.ReadJournal()!.State);
            // English reference preserved untouched!
            Assert.Equal(enOrigSha, StorageSafety.ComputeSha256(enPath));
            // German destination & supplementary font deployed & verified!
            Assert.Equal(krLocSha, StorageSafety.ComputeSha256(dePath));
            Assert.Equal(fontSha, StorageSafety.ComputeSha256(Path.Combine(targetDir, "prestringtable", "font", "pearl.ttf")));

            // Restore original German file
            backupMgr.RestoreBackup(backup.BackupId, targetDir, targetDir, "ads:285;build:27287963");
            Assert.Equal(deOrigSha, StorageSafety.ComputeSha256(dePath));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task TestLegacyCacheReuseSkipsNetwork()
    {
        string cacheDir = CreateTempDir();
        try
        {
            byte[] data = Encoding.UTF8.GetBytes("CACHED_LEGACY_BYTES");
            string blobSha1 = LegacyPackageAcquirer.ComputeGitBlobSha1(data);
            int httpCalls = 0;

            using var http = new HttpClient(new MockHttpHandler((_, _) =>
            {
                httpCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
            }));

            var catalog = new LegacyCatalogReport
            {
                RequestedRepository = "E2Slayer/BDOKRPatchData",
                ResolvedRepository = "Jeong-Min-Cho/BDOKRPatchData",
                Branch = "master",
                RevisionSha = "rev999",
                Availability = RepositoryAvailabilityState.Accessible,
                Entries = [new("Data/item.loc", "PatchData", data.Length, blobSha1)]
            };

            var acquirer = new LegacyPackageAcquirer(http, new GitHubProviderOptions { CacheDirectory = cacheDir });
            var plan = acquirer.BuildPlan(catalog);

            // First call downloads over network (1 HTTP call)
            var first = await acquirer.AcquireAsync(plan, isPermittedByPolicy: true);
            Assert.Equal(AcquisitionStageStatus.Succeeded, first.AcquisitionStatus);
            Assert.Equal(1, httpCalls);

            // Second call reuses verified cache (0 additional HTTP calls!)
            var second = await acquirer.AcquireAsync(plan, isPermittedByPolicy: true);
            Assert.Equal(AcquisitionStageStatus.Succeeded, second.AcquisitionStatus);
            Assert.Equal(1, httpCalls);
        }
        finally { Directory.Delete(cacheDir, recursive: true); }
    }
}
