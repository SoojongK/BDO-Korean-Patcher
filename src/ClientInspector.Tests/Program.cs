using BdoKoreanPatcher.ClientInspector;

namespace BdoKoreanPatcher.ClientInspector.Tests;

internal sealed class StaticSteamPathProvider(string? path) : ISteamPathProvider
{
    public string? GetSteamInstallPath() => path;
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
        if (!condition)
        {
            throw new Exception($"Assert.True failed. {message}");
        }
    }

    public static void False(bool condition, string message = "")
    {
        if (condition)
        {
            throw new Exception($"Assert.False failed. {message}");
        }
    }

    public static void Throws<TException>(Action action, string message = "") where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new Exception($"Assert.Throws<{typeof(TException).Name}> failed (no exception thrown). {message}");
    }
}

public static class Program
{
    public static int Main()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("VdfParser_ParsesNestedObjectsAndEscapedPaths", TestVdfParserValid),
            ("VdfParser_ThrowsOnMalformedInput", TestVdfParserMalformed),
            ("Inspector_DiscoversBdoInSecondaryLibraryAndReadsMetadata", TestFullValidSyntheticClient),
            ("Inspector_ReportsErrorWhenSteamRegistryMissing", TestMissingSteamPath),
            ("Inspector_ReportsErrorWhenAppIdNotInLibraryFolders", TestAppIdNotFound),
            ("Inspector_ReportsErrorWhenAppManifestMissing", TestMissingAppManifest),
            ("Inspector_DetectsMissingAndInconsistentMetadata", TestInconsistentMetadata),
            ("Snapshot_CapturesHashesRolesAndRoundTripsJson", TestSnapshotCaptureAndJsonRoundTrip),
            ("SnapshotStore_RefusesStorageInsideGameDirectory", TestSnapshotStoreRefusesGameDir),
            ("SnapshotComparer_NoChangesDetected", TestSnapshotNoChanges),
            ("SnapshotComparer_DetectsContentChangeWithoutVersionChange", TestSnapshotContentChangeWithoutVersionChange),
            ("SnapshotComparer_DetectsBuildAdsVersionLanguageAndFileAddRemoveMissing", TestSnapshotAllChangeKindsAndRoles),
            ("SnapshotBuilder_DetectsMidInspectionMutationAsInconclusive", TestSnapshotInconsistentMidInspection),
            ("Hardening_UnresolvedUpdatePersistsAcrossRepeatedInspectionsAndRestarts", TestUnresolvedUpdateAcrossRestarts),
            ("Hardening_CorruptedJsonAndUnsupportedSchemaRecoverSafely", TestCorruptedJsonAndUnsupportedSchema),
            ("Hardening_UnsafeSnapshotFilenamesRejected", TestUnsafeFilenamesRejected),
            ("Hardening_RegionChangeAndDuplicateAdsFilesMarkInconsistent", TestRegionChangeAndDuplicateAdsFiles),
            ("Coordinator_EvaluatesAllClientAndPersistentStatesDeterministically", TestPatchStateCoordinatorAllStates),
            ("Hardening2_CoordinatorDistinguishesLanguageUnrelatedLocAndMetadataChanges", TestCoordinatorGranularStates),
        };

        int passed = 0;
        int failed = 0;

        foreach (var (name, run) in tests)
        {
            try
            {
                run();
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
        string dir = Path.Combine(Path.GetTempPath(), "BdoClientInspectorTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string EscapeVdf(string path) => path.Replace("\\", "\\\\");

    private static void TestVdfParserValid()
    {
        string vdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path" "C:\\Program Files (x86)\\Steam"
                    "apps"
                    {
                        "228980" "400"
                    }
                }
            }
            """;

        var root = VdfParser.Parse(vdf);
        var libs = root.GetObject("libraryfolders");
        Assert.True(libs is not null);
        var lib0 = libs!.GetObject("0");
        Assert.Equal(@"C:\Program Files (x86)\Steam", lib0!.GetString("path"));
        Assert.True(lib0.GetObject("apps")!.ContainsKey("228980"));
    }

    private static void TestVdfParserMalformed()
    {
        Assert.Throws<FormatException>(() => VdfParser.Parse("\"root\" { \"k\" \"v\""));
        Assert.Throws<FormatException>(() => VdfParser.Parse("\"unterminated"));
    }

    private static void TestFullValidSyntheticClient()
    {
        string root = CreateTempDir();
        try
        {
            string steamDir = Path.Combine(root, "Steam");
            string lib2Dir = Path.Combine(root, "SecondaryLibrary");
            string gameDir = Path.Combine(lib2Dir, "steamapps", "common", "Black Desert Online");
            string adsDir = Path.Combine(gameDir, "ads");

            Directory.CreateDirectory(Path.Combine(steamDir, "steamapps"));
            Directory.CreateDirectory(adsDir);

            File.WriteAllText(Path.Combine(steamDir, "steamapps", "libraryfolders.vdf"), $$"""
                "libraryfolders"
                {
                    "0"
                    {
                        "path" "{{EscapeVdf(steamDir)}}"
                        "apps"
                        {
                            "228980" "100"
                        }
                    }
                    "1"
                    {
                        "path" "{{EscapeVdf(lib2Dir)}}"
                        "apps"
                        {
                            "582660" "94114054504"
                        }
                    }
                }
                """);

            File.WriteAllText(Path.Combine(lib2Dir, "steamapps", "appmanifest_582660.acf"), """
                "AppState"
                {
                    "appid" "582660"
                    "name" "Black Desert"
                    "installdir" "Black Desert Online"
                    "buildid" "27287963"
                    "SizeOnDisk" "94114054504"
                    "UserConfig"
                    {
                        "language" "english"
                    }
                }
                """);

            File.WriteAllText(Path.Combine(gameDir, "ads_version"), "285\n");
            File.WriteAllText(Path.Combine(gameDir, "ads_files"), "languagedata_en.loc\t421\nlanguagedata_de.loc\t410\n");
            File.WriteAllText(Path.Combine(gameDir, "region"), "NA");
            File.WriteAllText(Path.Combine(gameDir, "Lan.txt"), "EN");
            File.WriteAllText(Path.Combine(gameDir, "Resource.ini"), "[SERVICE]\nRES = _EN_\n");
            File.WriteAllText(Path.Combine(gameDir, "service.ini"), "[SERVICE]\nTYPE=NA\nRES=_EN_\n");

            File.WriteAllBytes(Path.Combine(adsDir, "languagedata_en.loc"), new byte[1234]);
            File.WriteAllBytes(Path.Combine(adsDir, "languagedata_de.loc"), new byte[5678]);

            var service = new InspectorService(new StaticSteamPathProvider(steamDir));
            var report = service.Inspect();

            Assert.False(report.HasErrors, string.Join("; ", report.Errors));
            Assert.Equal(0, report.Warnings.Count, string.Join("; ", report.Warnings));
            Assert.Equal(lib2Dir, report.LibraryPath);
            Assert.Equal(gameDir, report.GameDirectory);
            Assert.Equal("582660", report.Manifest!.AppId);
            Assert.Equal("27287963", report.Manifest.BuildId);
            Assert.Equal(285, report.AdsVersion);
            Assert.Equal("NA", report.Region);
            Assert.Equal("EN", report.LanTxt);
            Assert.Equal("_EN_", report.ResourceIniRes);
            Assert.Equal(2, report.LocalizationFiles.Count);
            Assert.Equal(1234L, report.LocalizationFiles[0].SizeBytes);
            Assert.Equal(421, report.LocalizationFiles[0].Version);
            Assert.Equal(5678L, report.LocalizationFiles[1].SizeBytes);
            Assert.Equal(410, report.LocalizationFiles[1].Version);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestMissingSteamPath()
    {
        var service = new InspectorService(new StaticSteamPathProvider(null));
        var report = service.Inspect();
        Assert.True(report.HasErrors);
        Assert.True(report.Errors[0].Contains("Registry", StringComparison.OrdinalIgnoreCase));
    }

    private static void TestAppIdNotFound()
    {
        string root = CreateTempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "steamapps"));
            File.WriteAllText(Path.Combine(root, "steamapps", "libraryfolders.vdf"), $$"""
                "libraryfolders"
                {
                    "0"
                    {
                        "path" "{{EscapeVdf(root)}}"
                        "apps"
                        {
                            "228980" "100"
                        }
                    }
                }
                """);

            var service = new InspectorService(new StaticSteamPathProvider(root));
            var report = service.Inspect();
            Assert.True(report.HasErrors);
            Assert.True(report.Errors[0].Contains("582660"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestMissingAppManifest()
    {
        string root = CreateTempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "steamapps"));
            File.WriteAllText(Path.Combine(root, "steamapps", "libraryfolders.vdf"), $$"""
                "libraryfolders"
                {
                    "0"
                    {
                        "path" "{{EscapeVdf(root)}}"
                        "apps"
                        {
                            "582660" "100"
                        }
                    }
                }
                """);

            var service = new InspectorService(new StaticSteamPathProvider(root));
            var report = service.Inspect();
            Assert.True(report.HasErrors);
            Assert.True(report.Errors[0].Contains("appmanifest_582660.acf"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestInconsistentMetadata()
    {
        string root = CreateTempDir();
        try
        {
            string gameDir = Path.Combine(root, "steamapps", "common", "Black Desert Online");
            string adsDir = Path.Combine(gameDir, "ads");
            Directory.CreateDirectory(adsDir);

            File.WriteAllText(Path.Combine(root, "steamapps", "libraryfolders.vdf"), $$"""
                "libraryfolders"
                {
                    "0"
                    {
                        "path" "{{EscapeVdf(root)}}"
                        "apps"
                        {
                            "582660" "100"
                        }
                    }
                }
                """);

            File.WriteAllText(Path.Combine(root, "steamapps", "appmanifest_582660.acf"), """
                "AppState"
                {
                    "appid" "582660"
                    "name" "Black Desert"
                    "installdir" "Black Desert Online"
                    "buildid" "999"
                }
                """);

            // Missing ads_version, missing languagedata_en.loc on disk,
            // unindexed languagedata_kr.loc on disk, and EN vs DE mismatch
            File.WriteAllText(Path.Combine(gameDir, "ads_files"), "languagedata_en.loc\t421\n");
            File.WriteAllBytes(Path.Combine(adsDir, "languagedata_kr.loc"), new byte[42]);
            File.WriteAllText(Path.Combine(gameDir, "region"), "NA");
            File.WriteAllText(Path.Combine(gameDir, "Lan.txt"), "EN");
            File.WriteAllText(Path.Combine(gameDir, "Resource.ini"), "[SERVICE]\nRES = _DE_\n");
            File.WriteAllText(Path.Combine(gameDir, "service.ini"), "[SERVICE]\nTYPE=EU\nRES=_DE_\n");

            var service = new InspectorService(new StaticSteamPathProvider(root));
            var report = service.Inspect();

            Assert.True(report.HasErrors);
            Assert.True(report.Errors.Any(e => e.Contains("ads_version")));
            Assert.True(report.Errors.Any(e => e.Contains("languagedata_en.loc")));
            Assert.True(report.Warnings.Any(w => w.Contains("languagedata_kr.loc")));
            Assert.True(report.Warnings.Any(w => w.Contains("Region mismatch")));
            Assert.True(report.Warnings.Any(w => w.Contains("Language mismatch")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static (string Root, string SteamDir, string GameDir, string AdsDir) CreateSyntheticClient(
        string buildId = "27287963",
        int adsVersion = 285,
        string lan = "EN")
    {
        string root = CreateTempDir();
        string steamDir = Path.Combine(root, "Steam");
        string gameDir = Path.Combine(steamDir, "steamapps", "common", "Black Desert Online");
        string adsDir = Path.Combine(gameDir, "ads");
        Directory.CreateDirectory(adsDir);

        File.WriteAllText(Path.Combine(steamDir, "steamapps", "libraryfolders.vdf"), $$"""
            "libraryfolders"
            {
                "0"
                {
                    "path" "{{EscapeVdf(steamDir)}}"
                    "apps"
                    {
                        "582660" "94114054504"
                    }
                }
            }
            """);

        File.WriteAllText(Path.Combine(steamDir, "steamapps", "appmanifest_582660.acf"), $$"""
            "AppState"
            {
                "appid" "582660"
                "name" "Black Desert"
                "installdir" "Black Desert Online"
                "buildid" "{{buildId}}"
            }
            """);

        File.WriteAllText(Path.Combine(gameDir, "ads_version"), $"{adsVersion}\n");
        File.WriteAllText(Path.Combine(gameDir, "ads_files"),
            "languagedata_en.loc\t421\nlanguagedata_de.loc\t410\nlanguagedata_fr.loc\t412\n");
        File.WriteAllText(Path.Combine(gameDir, "region"), "NA");
        File.WriteAllText(Path.Combine(gameDir, "Lan.txt"), lan);
        File.WriteAllText(Path.Combine(gameDir, "Resource.ini"), $"[SERVICE]\nRES = _{lan}_\n");
        File.WriteAllText(Path.Combine(gameDir, "service.ini"), $"[SERVICE]\nTYPE=NA\nRES=_{lan}_\n");

        File.WriteAllText(Path.Combine(adsDir, "languagedata_en.loc"), "EN_CONTENT_V1");
        File.WriteAllText(Path.Combine(adsDir, "languagedata_de.loc"), "DE_CONTENT_V1");
        File.WriteAllText(Path.Combine(adsDir, "languagedata_fr.loc"), "FR_CONTENT_V1");

        return (root, steamDir, gameDir, adsDir);
    }

    private static void TestSnapshotCaptureAndJsonRoundTrip()
    {
        var (root, steamDir, gameDir, _) = CreateSyntheticClient();
        try
        {
            var service = new InspectorService(new StaticSteamPathProvider(steamDir));
            ClientSnapshot snap = SnapshotBuilder.Capture(service);

            Assert.True(snap.IsConsistent);
            Assert.Equal("27287963", snap.SteamBuildId);
            Assert.Equal(285, snap.AdsVersion);
            Assert.Equal("NA", snap.Region);
            Assert.Equal("EN", snap.CurrentLanguage);
            Assert.Equal(3, snap.LocalizationFiles.Count);

            var en = snap.GetByLanguage("en");
            var de = snap.GetByLanguage("de");
            var fr = snap.GetByLanguage("fr");
            Assert.Equal(LocalizationRole.Reference, en!.Role);
            Assert.Equal(LocalizationRole.CandidateDestination, de!.Role);
            Assert.Equal(LocalizationRole.CandidateDestination, fr!.Role);
            Assert.True(!string.IsNullOrEmpty(en.Sha256));

            string storageDir = Path.Combine(root, "AppOwnedSnapshots");
            var store = new SnapshotStore(storageDir);
            store.Save(snap, gameDir);

            ClientSnapshot? loaded = store.Load();
            Assert.True(loaded is not null);
            Assert.Equal(snap.SteamBuildId, loaded!.SteamBuildId);
            Assert.Equal(snap.AdsVersion, loaded.AdsVersion);
            Assert.Equal(en.Sha256, loaded.GetByLanguage("en")!.Sha256);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestSnapshotStoreRefusesGameDir()
    {
        var (root, _, gameDir, _) = CreateSyntheticClient();
        try
        {
            var badStore = new SnapshotStore(Path.Combine(gameDir, "snapshots"));
            Assert.Throws<InvalidOperationException>(() =>
                badStore.Save(new ClientSnapshot(), gameDir));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestSnapshotNoChanges()
    {
        var (root, steamDir, _, _) = CreateSyntheticClient();
        try
        {
            var service = new InspectorService(new StaticSteamPathProvider(steamDir));
            var s1 = SnapshotBuilder.Capture(service);
            var s2 = SnapshotBuilder.Capture(service);

            var diff = SnapshotComparer.Compare(s1, s2);
            Assert.False(diff.IsInconclusive);
            Assert.False(diff.HasChanges);
            Assert.False(diff.ReferenceLocalizationChanged);
            Assert.Equal(0, diff.ChangedCandidateDestinations.Count);
            Assert.Equal(SnapshotChangeKind.NoChangesDetected, diff.Changes[0].Kind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestSnapshotContentChangeWithoutVersionChange()
    {
        var (root, steamDir, _, adsDir) = CreateSyntheticClient();
        try
        {
            var service = new InspectorService(new StaticSteamPathProvider(steamDir));
            var s1 = SnapshotBuilder.Capture(service);

            // Modify German .loc bytes WITHOUT changing ads_files version (still 410)
            File.WriteAllText(Path.Combine(adsDir, "languagedata_de.loc"), "DE_CONTENT_PATCHED_SAME_VER");

            var s2 = SnapshotBuilder.Capture(service);
            var diff = SnapshotComparer.Compare(s1, s2);

            Assert.True(diff.HasChanges);
            Assert.False(diff.ReferenceLocalizationChanged);
            Assert.True(diff.ChangedCandidateDestinations.Contains("de"));
            Assert.True(diff.Changes.Any(c =>
                c.Kind == SnapshotChangeKind.FileContentChanged && c.LanguageCode == "de"));
            Assert.False(diff.Changes.Any(c => c.Kind == SnapshotChangeKind.LocalizationVersionChanged));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestSnapshotAllChangeKindsAndRoles()
    {
        var prev = new ClientSnapshot
        {
            SteamBuildId = "100",
            AdsVersion = 285,
            Region = "NA",
            CurrentLanguage = "EN",
            IsConsistent = true,
            LocalizationFiles =
            [
                new("en", "languagedata_en.loc", LocalizationRole.Reference, 421, true, 100, "AAA"),
                new("de", "languagedata_de.loc", LocalizationRole.CandidateDestination, 410, true, 100, "BBB"),
                new("fr", "languagedata_fr.loc", LocalizationRole.CandidateDestination, 412, true, 100, "CCC"),
            ]
        };

        var curr = new ClientSnapshot
        {
            SteamBuildId = "101",
            AdsVersion = 286,
            Region = "NA",
            CurrentLanguage = "DE",
            IsConsistent = true,
            LocalizationFiles =
            [
                // EN version & content changed
                new("en", "languagedata_en.loc", LocalizationRole.Reference, 422, true, 105, "AAA2"),
                // DE missing on disk
                new("de", "languagedata_de.loc", LocalizationRole.CandidateDestination, 410, false, null, null),
                // FR removed, SP added
                new("sp", "languagedata_sp.loc", LocalizationRole.Other, 415, true, 90, "DDD"),
            ]
        };

        var diff = SnapshotComparer.Compare(prev, curr);
        Assert.True(diff.HasChanges);
        Assert.True(diff.ReferenceLocalizationChanged);
        Assert.True(diff.ChangedCandidateDestinations.Contains("de"));
        Assert.True(diff.ChangedCandidateDestinations.Contains("fr"));

        var kinds = diff.Changes.Select(c => c.Kind).ToHashSet();
        Assert.True(kinds.Contains(SnapshotChangeKind.SteamBuildChanged));
        Assert.True(kinds.Contains(SnapshotChangeKind.AdsVersionChanged));
        Assert.True(kinds.Contains(SnapshotChangeKind.LanguageSettingChanged));
        Assert.True(kinds.Contains(SnapshotChangeKind.LocalizationVersionChanged));
        Assert.True(kinds.Contains(SnapshotChangeKind.FileContentChanged));
        Assert.True(kinds.Contains(SnapshotChangeKind.FileMissing));
        Assert.True(kinds.Contains(SnapshotChangeKind.FileRemoved));
        Assert.True(kinds.Contains(SnapshotChangeKind.FileAdded));
    }

    private static void TestSnapshotInconsistentMidInspection()
    {
        var (root, steamDir, gameDir, _) = CreateSyntheticClient();
        try
        {
            var service = new InspectorService(new StaticSteamPathProvider(steamDir));
            var baseline = SnapshotBuilder.Capture(service);

            // Simulate launcher mutating ads_version while hashing is in progress
            var midUpdate = SnapshotBuilder.Capture(service, onBeforeReverify: () =>
            {
                File.WriteAllText(Path.Combine(gameDir, "ads_version"), "286\n");
            });

            Assert.False(midUpdate.IsConsistent);
            Assert.True(midUpdate.ConsistencyWarnings.Any(w => w.Contains("ads_version")));

            var diff = SnapshotComparer.Compare(baseline, midUpdate);
            Assert.True(diff.IsInconclusive);
            Assert.Equal(SnapshotChangeKind.Inconclusive, diff.Changes[0].Kind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestUnresolvedUpdateAcrossRestarts()
    {
        var (root, steamDir, gameDir, adsDir) = CreateSyntheticClient();
        try
        {
            string storageDir = Path.Combine(root, "AppOwnedState");
            var service = new InspectorService(new StaticSteamPathProvider(steamDir));

            // 1. Explicitly promote initial validated baseline.
            var store1 = new SnapshotStore(storageDir);
            var initial = SnapshotBuilder.Capture(service);
            store1.PromoteValidatedSnapshot(initial, gameDir);

            // 2. Client receives an update (ads_version 285 -> 286, EN content changed).
            File.WriteAllText(Path.Combine(gameDir, "ads_version"), "286\n");
            File.WriteAllText(Path.Combine(adsDir, "languagedata_en.loc"), "EN_CONTENT_V2");

            // 3. Ordinary inspection #1 detects update but MUST NOT promote validated baseline.
            var obs1 = SnapshotBuilder.Capture(service);
            var (state1, cmp1) = store1.RecordObservation(obs1, gameDir);
            Assert.True(cmp1 is not null && cmp1.HasChanges);
            Assert.Equal(285, state1.LastValidatedSnapshot!.AdsVersion);
            Assert.Equal(286, state1.LastObservedSnapshot!.AdsVersion);

            // 4. Simulate application restart (brand-new SnapshotStore instance) + inspection #2.
            var storeAfterRestart = new SnapshotStore(storageDir);
            var obs2 = SnapshotBuilder.Capture(service);
            var (state2, cmp2) = storeAfterRestart.RecordObservation(obs2, gameDir);
            Assert.True(cmp2 is not null && cmp2.HasChanges);
            Assert.True(cmp2.ReferenceLocalizationChanged);
            Assert.Equal(285, state2.LastValidatedSnapshot!.AdsVersion);

            // 5. Explicitly resolve/promote -> subsequent inspection reports NoChangesDetected.
            storeAfterRestart.PromoteValidatedSnapshot(obs2, gameDir);
            var obs3 = SnapshotBuilder.Capture(service);
            var (_, cmp3) = storeAfterRestart.RecordObservation(obs3, gameDir);
            Assert.True(cmp3 is not null && !cmp3.HasChanges);
            Assert.Equal(SnapshotChangeKind.NoChangesDetected, cmp3.Changes[0].Kind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestCorruptedJsonAndUnsupportedSchema()
    {
        string root = CreateTempDir();
        try
        {
            var store = new SnapshotStore(root);
            Directory.CreateDirectory(root);

            // Corrupted JSON -> quarantined and safely recovered
            File.WriteAllText(store.DefaultStatePath, "{ invalid json !!!");
            var corruptResult = store.LoadState();
            Assert.Equal(SnapshotLoadStatus.CorruptedRecovered, corruptResult.Status);
            Assert.True(corruptResult.Value is null);
            Assert.True(!string.IsNullOrEmpty(corruptResult.QuarantinedPath) && File.Exists(corruptResult.QuarantinedPath));

            // Unsupported future schema version
            File.WriteAllText(store.DefaultStatePath, """{ "SchemaVersion": 99 }""");
            var schemaResult = store.LoadState();
            Assert.Equal(SnapshotLoadStatus.UnsupportedSchema, schemaResult.Status);
            Assert.True(schemaResult.Value is null);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestUnsafeFilenamesRejected()
    {
        string root = CreateTempDir();
        try
        {
            var store = new SnapshotStore(root);
            Assert.Throws<ArgumentException>(() => store.ResolveSafePath("../escape.json"));
            Assert.Throws<ArgumentException>(() => store.ResolveSafePath(@"sub\file.json"));
            Assert.Throws<ArgumentException>(() => store.ResolveSafePath(@"C:\Windows\evil.json"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestRegionChangeAndDuplicateAdsFiles()
    {
        var (root, steamDir, gameDir, _) = CreateSyntheticClient();
        try
        {
            var service = new InspectorService(new StaticSteamPathProvider(steamDir));

            // Mid-inspection region change -> inconsistent
            var regionChanged = SnapshotBuilder.Capture(service, onBeforeReverify: () =>
            {
                File.WriteAllText(Path.Combine(gameDir, "region"), "EU");
            });
            Assert.False(regionChanged.IsConsistent);
            Assert.True(regionChanged.ConsistencyWarnings.Any(w => w.Contains("Region changed")));

            // Duplicate ads_files entry -> inspection error -> inconsistent
            File.WriteAllText(Path.Combine(gameDir, "region"), "NA");
            File.WriteAllText(Path.Combine(gameDir, "ads_files"),
                "languagedata_en.loc\t421\nlanguagedata_en.loc\t421\n");
            var dupSnap = SnapshotBuilder.Capture(service);
            Assert.False(dupSnap.IsConsistent);
            Assert.True(dupSnap.ConsistencyWarnings.Any(w => w.Contains("Duplicate localization entry")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestPatchStateCoordinatorAllStates()
    {
        // 1. Client not detected
        var missingCoord = new PatchStateCoordinator(
            new InspectorService(new StaticSteamPathProvider(null)),
            new SnapshotStore(Path.Combine(Path.GetTempPath(), "BdoCoordMissing_" + Guid.NewGuid().ToString("N"))));
        var rMissing = missingCoord.Evaluate();
        Assert.Equal(PatchClientState.ClientNotDetected, rMissing.ClientState);
        Assert.False(rMissing.IsKoreanDataSourceAvailable);

        var (root, steamDir, gameDir, adsDir) = CreateSyntheticClient();
        try
        {
            string storageDir = Path.Combine(root, "CoordState");
            var service = new InspectorService(new StaticSteamPathProvider(steamDir));
            var store = new SnapshotStore(storageDir);
            var coord = new PatchStateCoordinator(service, store, koreanDataSourceAvailable: false);

            // 2. Never validated (and Korean source unavailable)
            var rNever = coord.Evaluate();
            Assert.Equal(PatchClientState.NeverValidated, rNever.ClientState);
            Assert.False(rNever.IsKoreanDataSourceAvailable);

            // Repeated observation still NeverValidated (never auto-promotes)
            var rNever2 = coord.Evaluate();
            Assert.Equal(PatchClientState.NeverValidated, rNever2.ClientState);

            // 3. Explicitly promote -> ValidatedStateUnchanged
            store.PromoteValidatedSnapshot(rNever2.CurrentSnapshot!, gameDir);
            var rUnchanged = coord.Evaluate();
            Assert.Equal(PatchClientState.ValidatedStateUnchanged, rUnchanged.ClientState);
            Assert.False(rUnchanged.IsKoreanDataSourceAvailable);

            // 4. Game build changed without localization content changes
            File.WriteAllText(Path.Combine(steamDir, "steamapps", "appmanifest_582660.acf"), """
                "AppState"
                {
                    "appid" "582660"
                    "name" "Black Desert"
                    "installdir" "Black Desert Online"
                    "buildid" "99999999"
                }
                """);
            var rBuildOnly = coord.Evaluate();
            Assert.Equal(PatchClientState.GameBuildChangedWithoutLocContentChange, rBuildOnly.ClientState);

            // 5. Candidate destination (DE) changed
            File.WriteAllText(Path.Combine(adsDir, "languagedata_de.loc"), "DE_MODIFIED");
            var rCand = coord.Evaluate();
            Assert.Equal(PatchClientState.CandidateDestinationChanged, rCand.ClientState);

            // 6. English reference changed — persists across simulated restart
            File.WriteAllText(Path.Combine(adsDir, "languagedata_en.loc"), "EN_MODIFIED");
            var rRef1 = coord.Evaluate();
            Assert.Equal(PatchClientState.ReferenceLocalizationChanged, rRef1.ClientState);

            var restartedCoord = new PatchStateCoordinator(service, new SnapshotStore(storageDir));
            var rRef2 = restartedCoord.Evaluate();
            Assert.Equal(PatchClientState.ReferenceLocalizationChanged, rRef2.ClientState);

            // 7. Inspection failed / inconclusive (mid-inspection mutation)
            var rInc = restartedCoord.Evaluate(onBeforeReverify: () =>
            {
                File.WriteAllText(Path.Combine(gameDir, "ads_version"), "999\n");
            });
            Assert.Equal(PatchClientState.InspectionFailedOrInconclusive, rInc.ClientState);

            // 8. Corrupted persistent state
            File.WriteAllText(store.DefaultStatePath, "{ bad json");
            var rCorrupt = restartedCoord.Evaluate();
            Assert.Equal(PatchClientState.CorruptedOrUnsupportedState, rCorrupt.ClientState);
            Assert.Equal(SnapshotLoadStatus.CorruptedRecovered, rCorrupt.PersistentStateLoadStatus);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestCoordinatorGranularStates()
    {
        var (root, steamDir, gameDir, adsDir) = CreateSyntheticClient();
        try
        {
            // Add Spanish (Other) file to synthetic client
            File.WriteAllText(Path.Combine(gameDir, "ads_files"),
                "languagedata_en.loc\t421\nlanguagedata_de.loc\t410\nlanguagedata_fr.loc\t412\nlanguagedata_sp.loc\t415\n");
            File.WriteAllText(Path.Combine(adsDir, "languagedata_sp.loc"), "SP_CONTENT_V1");

            string storageDir = Path.Combine(root, "GranularState");
            var service = new InspectorService(new StaticSteamPathProvider(steamDir));
            var store = new SnapshotStore(storageDir);
            var coord = new PatchStateCoordinator(service, store);

            var initial = coord.Evaluate();
            store.PromoteValidatedSnapshot(initial.CurrentSnapshot!, gameDir);

            // 1. Language-setting-only change (Lan.txt EN -> DE) must NOT be misclassified as ReferenceLocalizationChanged
            File.WriteAllText(Path.Combine(gameDir, "Lan.txt"), "DE");
            File.WriteAllText(Path.Combine(gameDir, "Resource.ini"), "[SERVICE]\nRES = _DE_\n");
            File.WriteAllText(Path.Combine(gameDir, "service.ini"), "[SERVICE]\nTYPE=NA\nRES=_DE_\n");
            Assert.Equal(PatchClientState.LanguageSettingChanged, coord.Evaluate().ClientState);

            // Reset language, test metadata-only ads_version change
            File.WriteAllText(Path.Combine(gameDir, "Lan.txt"), "EN");
            File.WriteAllText(Path.Combine(gameDir, "Resource.ini"), "[SERVICE]\nRES = _EN_\n");
            File.WriteAllText(Path.Combine(gameDir, "service.ini"), "[SERVICE]\nTYPE=NA\nRES=_EN_\n");
            File.WriteAllText(Path.Combine(gameDir, "ads_version"), "286\n");
            Assert.Equal(PatchClientState.MetadataOnlyChanged, coord.Evaluate().ClientState);

            // Reset ads_version, test unrelated localization (sp / Other) change
            File.WriteAllText(Path.Combine(gameDir, "ads_version"), "285\n");
            File.WriteAllText(Path.Combine(adsDir, "languagedata_sp.loc"), "SP_CONTENT_V2");
            Assert.Equal(PatchClientState.UnrelatedLocalizationChanged, coord.Evaluate().ClientState);

            // Test region change
            File.WriteAllText(Path.Combine(gameDir, "region"), "EU");
            File.WriteAllText(Path.Combine(gameDir, "service.ini"), "[SERVICE]\nTYPE=EU\nRES=_EN_\n");
            Assert.Equal(PatchClientState.RegionChanged, coord.Evaluate().ClientState);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
