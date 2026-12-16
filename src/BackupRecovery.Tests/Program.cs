using System.Diagnostics;
using System.Text;
using BdoKoreanPatcher.BackupRecovery;

namespace BdoKoreanPatcher.BackupRecovery.Tests;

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
        throw new Exception($"Assert.Throws<{typeof(TException).Name}> failed. {message}");
    }
}

public static class Program
{
    public static int Main(string[] args)
    {
        // Helper mode for independent cross-process lock contention test.
        if (args.Length >= 3 && args[0] == "--hold-lock")
        {
            string lockDir = args[1];
            string readyFile = args[2];
            int holdMs = args.Length >= 4 && int.TryParse(args[3], out int ms) ? ms : 3000;
            using var _ = CrossProcessLock.Acquire(lockDir);
            File.WriteAllText(readyFile, "LOCKED");
            Thread.Sleep(holdMs);
            return 0;
        }

        var tests = new (string Name, Action Run)[]
        {
            ("CreateBackup_PersistsVersionedManifestAndVerifiesIntegrity", TestCreateAndVerifyBackup),
            ("VerifyBackup_DetectsCorruptedBackupFile", TestCorruptedBackupDetection),
            ("RestoreEligibility_RejectsVersionAndIdentityMismatch", TestRestoreEligibilityMismatch),
            ("CrossProcessLock_BlocksConcurrentOperation", TestConcurrentOperationLocked),
            ("CrossProcessLock_IndependentProcessContention", TestIndependentProcessLockContention),
            ("InterruptedTransaction_DetectedAndRecoveredFromPartialFailure", TestInterruptedTransactionRecovery),
            ("Hardening2_InterruptedRecoveryRejectedAfterSourceVersionChange", TestRecoveryRejectedAfterVersionChange),
            ("Hardening2_InterruptedRecoveryRejectedForDifferentInstallation", TestRecoveryRejectedForDifferentInstallation),
            ("Hardening2_InterruptedRestorationFollowedByRecovery", TestInterruptedRestorationThenRecovery),
            ("Hardening2_RestoreBackupBlockedByUnresolvedJournal", TestRestoreBlockedByUnresolvedJournal),
            ("Hardening2_OriginallyAbsentFileRemovedOnRollback", TestOriginallyAbsentFileRollback),
            ("Hardening2_ExternallyModifiedCreatedFilePreservedWithConflict", TestExternallyModifiedCreatedFilePreserved),
            ("Hardening2_1_MixedValidAndExternallyModifiedPreExistingFilePreflightBlocks", TestExternallyModifiedPreExistingFilePreflight),
            ("Hardening2_1_UnexpectedlyMissingPreExistingFileConflict", TestMissingPreExistingFileConflict),
            ("Hardening2_1_AlreadyRestoredAndUnchangedFilesSkipped", TestAlreadyRestoredAndUnchangedFilesSkipped),
            ("Hardening2_1_RepeatedRecoveryIsIdempotent", TestRepeatedRecovery),
            ("Phase13_2_ResourceIniPreservesFormattingBomAndComments", TestResourceIniPreservesFormatting),
            ("Phase13_2_ResourceIniAlreadyConfiguredPerformsNoWrite", TestResourceIniAlreadyConfiguredNoWrite),
            ("Phase13_2_ResourceIniMissingOrMalformedFailsSafely", TestResourceIniMissingOrMalformed),
            ("Phase13_2_ResourceIniRollbackAndConditionalRestore", TestResourceIniRollbackAndConditionalRestore),
            ("Phase13_3_AllLanguageSlotsAndSafeSlotSwitching", TestLanguageSlotsAndSafeSwitching),
            ("Phase13_4_LanguageGuidanceAcrossAllSupportedSlots", TestLanguageGuidanceAllSlots),
            ("StorageSafety_RejectsPathTraversalAndOverlappingDirectories", TestPathTraversalAndIsolation),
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

    private static (string Root, string StorageDir, string TargetDir, string StagingDir) CreateSyntheticEnv()
    {
        string root = Path.Combine(Path.GetTempPath(), "BdoBackupRecoveryTests_" + Guid.NewGuid().ToString("N"));
        string storageDir = Path.Combine(root, "AppStorage");
        string targetDir = Path.Combine(root, "SyntheticTarget");
        string stagingDir = Path.Combine(root, "SyntheticStaging");

        Directory.CreateDirectory(Path.Combine(targetDir, "ads"));
        Directory.CreateDirectory(stagingDir);

        File.WriteAllText(Path.Combine(targetDir, "ads", "file_a.loc"), "ORIGINAL_A");
        File.WriteAllText(Path.Combine(targetDir, "ads", "file_b.loc"), "ORIGINAL_B");

        File.WriteAllText(Path.Combine(stagingDir, "new_a.loc"), "PATCHED_A");
        File.WriteAllText(Path.Combine(stagingDir, "new_b.loc"), "PATCHED_B");
        File.WriteAllText(Path.Combine(stagingDir, "new_font.ttf"), "SYNTHETIC_FONT_BYTES");

        return (root, storageDir, targetDir, stagingDir);
    }

    private static void TestCreateAndVerifyBackup()
    {
        var (root, storageDir, targetDir, _) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            BackupManifest manifest = mgr.CreateBackup(
                targetDir, "SYNTH-INSTALL-1", "ads:285;build:100", [@"ads\file_a.loc", @"ads\file_b.loc"]);

            Assert.Equal(BackupManifest.CurrentSchemaVersion, manifest.SchemaVersion);
            Assert.Equal(2, manifest.Entries.Count);
            Assert.True(mgr.VerifyBackup(manifest.BackupId).IsValid);
            Assert.True(mgr.CheckRestoreEligibility(manifest.BackupId, "SYNTH-INSTALL-1", "ads:285;build:100").IsEligible);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestCorruptedBackupDetection()
    {
        var (root, storageDir, targetDir, _) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var manifest = mgr.CreateBackup(targetDir, "ID-1", "v1", [@"ads\file_a.loc"]);

            string storedFile = Path.Combine(storageDir, "backups", manifest.BackupId, manifest.Entries[0].BackupFileName);
            File.WriteAllText(storedFile, "CORRUPTED_BYTES_DIFFERENT");

            Assert.False(mgr.VerifyBackup(manifest.BackupId).IsValid);
            Assert.False(mgr.CheckRestoreEligibility(manifest.BackupId, "ID-1", "v1").IsEligible);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestRestoreEligibilityMismatch()
    {
        var (root, storageDir, targetDir, _) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var manifest = mgr.CreateBackup(targetDir, "ID-1", "ads:285", [@"ads\file_a.loc"]);

            Assert.False(mgr.CheckRestoreEligibility(manifest.BackupId, "ID-1", "ads:286").IsEligible);
            Assert.False(mgr.CheckRestoreEligibility(manifest.BackupId, "ID-OTHER", "ads:285").IsEligible);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestConcurrentOperationLocked()
    {
        var (root, storageDir, targetDir, _) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            using var heldLock = CrossProcessLock.Acquire(storageDir);
            Assert.Throws<OperationLockedException>(() =>
                mgr.CreateBackup(targetDir, "ID-1", "v1", [@"ads\file_a.loc"]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestIndependentProcessLockContention()
    {
        var (root, storageDir, targetDir, _) = CreateSyntheticEnv();
        Process? child = null;
        try
        {
            string readyFile = Path.Combine(root, "lock.ready");
            string exePath = Environment.ProcessPath!;
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--hold-lock");
            psi.ArgumentList.Add(storageDir);
            psi.ArgumentList.Add(readyFile);
            psi.ArgumentList.Add("4000");

            child = Process.Start(psi);
            Assert.True(child is not null, "Failed to start child lock-holder process.");

            // Wait for child process to signal it holds the lock
            for (int i = 0; i < 50 && !File.Exists(readyFile); i++)
            {
                Thread.Sleep(50);
            }
            Assert.True(File.Exists(readyFile), "Child process did not acquire lock in time.");

            var mgr = new BackupRecoveryManager(storageDir);
            Assert.Throws<OperationLockedException>(() =>
                mgr.CreateBackup(targetDir, "ID-1", "v1", [@"ads\file_a.loc"]));
        }
        finally
        {
            if (child is not null && !child.HasExited)
            {
                child.Kill();
                child.WaitForExit(2000);
            }
            Directory.Delete(root, recursive: true);
        }
    }

    private static void TestInterruptedTransactionRecovery()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var staged = new Dictionary<string, string>
            {
                [@"ads\file_a.loc"] = Path.Combine(stagingDir, "new_a.loc"),
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc"),
            };

            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash");
                }));

            var recovery = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v1");
            Assert.True(recovery.HadInterruptedTransaction);
            Assert.True(recovery.Recovered, string.Join("; ", recovery.Errors));
            Assert.Equal("ORIGINAL_A", File.ReadAllText(Path.Combine(targetDir, "ads", "file_a.loc")));
            Assert.Equal("ORIGINAL_B", File.ReadAllText(Path.Combine(targetDir, "ads", "file_b.loc")));
            Assert.Equal(TransactionState.RolledBack, mgr.ReadJournal()!.State);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestRecoveryRejectedAfterVersionChange()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var staged = new Dictionary<string, string>
            {
                [@"ads\file_a.loc"] = Path.Combine(stagingDir, "new_a.loc"),
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc"),
            };

            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash");
                }));

            // Attempt recovery under newer source version "v2" -> must be rejected without touching files or journal
            var recovery = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v2");
            Assert.False(recovery.Recovered);
            Assert.True(recovery.HadInterruptedTransaction);
            Assert.True(recovery.Errors.Any(e => e.Contains("source version mismatch")));
            Assert.Equal("PATCHED_A", File.ReadAllText(Path.Combine(targetDir, "ads", "file_a.loc")));
            Assert.Equal(TransactionState.Applying, mgr.ReadJournal()!.State);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestRecoveryRejectedForDifferentInstallation()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var staged = new Dictionary<string, string>
            {
                [@"ads\file_a.loc"] = Path.Combine(stagingDir, "new_a.loc"),
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc"),
            };

            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash");
                }));

            var recovery = mgr.RecoverInterruptedTransaction(targetDir, "ID-DIFFERENT", "v1");
            Assert.False(recovery.Recovered);
            Assert.True(recovery.Errors.Any(e => e.Contains("installation identity mismatch")));
            Assert.Equal("PATCHED_A", File.ReadAllText(Path.Combine(targetDir, "ads", "file_a.loc")));
            Assert.Equal(TransactionState.Applying, mgr.ReadJournal()!.State);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestInterruptedRestorationThenRecovery()
    {
        var (root, storageDir, targetDir, _) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var manifest = mgr.CreateBackup(targetDir, "ID-1", "v1", [@"ads\file_a.loc", @"ads\file_b.loc"]);

            File.WriteAllText(Path.Combine(targetDir, "ads", "file_a.loc"), "MOD_A");
            File.WriteAllText(Path.Combine(targetDir, "ads", "file_b.loc"), "MOD_B");

            // Interrupt RestoreBackup halfway through
            Assert.Throws<IOException>(() =>
                mgr.RestoreBackup(manifest.BackupId, targetDir, "ID-1", "v1", rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated restore crash");
                }));

            Assert.Equal(TransactionState.Restoring, mgr.ReadJournal()!.State);

            // Recover the interrupted restoration -> completes cleanly
            var recovery = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v1");
            Assert.True(recovery.Recovered, string.Join("; ", recovery.Errors));
            Assert.Equal("ORIGINAL_A", File.ReadAllText(Path.Combine(targetDir, "ads", "file_a.loc")));
            Assert.Equal("ORIGINAL_B", File.ReadAllText(Path.Combine(targetDir, "ads", "file_b.loc")));
            Assert.Equal(TransactionState.RolledBack, mgr.ReadJournal()!.State);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestRestoreBlockedByUnresolvedJournal()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var validBackup = mgr.CreateBackup(targetDir, "ID-1", "v1", [@"ads\file_a.loc"]);

            var staged = new Dictionary<string, string>
            {
                [@"ads\file_a.loc"] = Path.Combine(stagingDir, "new_a.loc"),
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc"),
            };

            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash");
                }));

            // RestoreBackup must refuse to overwrite the unresolved journal
            Assert.Throws<InvalidOperationException>(() =>
                mgr.RestoreBackup(validBackup.BackupId, targetDir, "ID-1", "v1"));
            Assert.Equal(TransactionState.Applying, mgr.ReadJournal()!.State);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestOriginallyAbsentFileRollback()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var staged = new Dictionary<string, string>
            {
                [@"prestringtable\font\pearl.ttf"] = Path.Combine(stagingDir, "new_font.ttf"),
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc"),
            };

            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash after creating font");
                }));

            string createdFont = Path.Combine(targetDir, "prestringtable", "font", "pearl.ttf");
            Assert.True(File.Exists(createdFont));

            var recovery = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v1");
            Assert.True(recovery.Recovered, string.Join("; ", recovery.Errors));
            Assert.False(File.Exists(createdFont), "Originally absent file created by transaction should be removed.");
            Assert.True(recovery.RemovedRelativePaths.Contains(@"prestringtable\font\pearl.ttf"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestExternallyModifiedCreatedFilePreserved()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var staged = new Dictionary<string, string>
            {
                [@"prestringtable\font\pearl.ttf"] = Path.Combine(stagingDir, "new_font.ttf"),
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc"),
            };

            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash");
                }));

            // Externally modify the newly created file before recovery
            string createdFont = Path.Combine(targetDir, "prestringtable", "font", "pearl.ttf");
            File.WriteAllText(createdFont, "USER_CUSTOM_EXTERNAL_FONT");

            var recovery = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v1");
            Assert.False(recovery.Recovered); // Conflict reported
            Assert.True(recovery.Conflicts.Count == 1);
            Assert.True(File.Exists(createdFont), "Externally modified file must be preserved.");
            Assert.Equal("USER_CUSTOM_EXTERNAL_FONT", File.ReadAllText(createdFont));
            // Journal must remain unresolved when conflicts occur
            Assert.Equal(TransactionState.Applying, mgr.ReadJournal()!.State);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestExternallyModifiedPreExistingFilePreflight()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var staged = new Dictionary<string, string>
            {
                [@"ads\file_a.loc"] = Path.Combine(stagingDir, "new_a.loc"),
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc"),
            };

            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash");
                }));

            // Mixed state: file_a matches transaction output ("PATCHED_A"),
            // but file_b was externally modified ("EXTERNAL_TOOL_EDIT")
            File.WriteAllText(Path.Combine(targetDir, "ads", "file_b.loc"), "EXTERNAL_TOOL_EDIT");

            var recovery = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v1");
            Assert.False(recovery.Recovered);
            Assert.True(recovery.Conflicts.Any(c => c.Contains("file_b.loc")));
            // Preflight must have performed ZERO writes (file_a still PATCHED_A, file_b still EXTERNAL_TOOL_EDIT)
            Assert.Equal(0, recovery.RestoredRelativePaths.Count);
            Assert.Equal("PATCHED_A", File.ReadAllText(Path.Combine(targetDir, "ads", "file_a.loc")));
            Assert.Equal("EXTERNAL_TOOL_EDIT", File.ReadAllText(Path.Combine(targetDir, "ads", "file_b.loc")));
            // Unresolved journal must be preserved
            Assert.Equal(TransactionState.Applying, mgr.ReadJournal()!.State);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestMissingPreExistingFileConflict()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var staged = new Dictionary<string, string>
            {
                [@"ads\file_a.loc"] = Path.Combine(stagingDir, "new_a.loc"),
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc"),
            };

            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash");
                }));

            // Delete pre-existing file_b externally
            File.Delete(Path.Combine(targetDir, "ads", "file_b.loc"));

            var recovery = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v1");
            Assert.False(recovery.Recovered);
            Assert.True(recovery.Conflicts.Any(c => c.Contains("Unexpectedly missing")));
            Assert.Equal(0, recovery.RestoredRelativePaths.Count);
            Assert.Equal(TransactionState.Applying, mgr.ReadJournal()!.State);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestAlreadyRestoredAndUnchangedFilesSkipped()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var staged = new Dictionary<string, string>
            {
                [@"ads\file_a.loc"] = Path.Combine(stagingDir, "new_a.loc"),
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc"),
            };

            // Interrupted after writing file_a, before writing file_b (so file_b is still ORIGINAL_B)
            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash");
                }));

            var recovery = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v1");
            Assert.True(recovery.Recovered);
            // Only file_a needed restoration; file_b already matched original hash and was left untouched
            Assert.Equal(1, recovery.RestoredRelativePaths.Count);
            Assert.Equal(@"ads\file_a.loc", recovery.RestoredRelativePaths[0]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestRepeatedRecovery()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            var mgr = new BackupRecoveryManager(storageDir);
            var staged = new Dictionary<string, string>
            {
                [@"ads\file_a.loc"] = Path.Combine(stagingDir, "new_a.loc"),
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc"),
            };

            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash");
                }));

            var first = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v1");
            Assert.True(first.HadInterruptedTransaction);
            Assert.True(first.Recovered);

            var second = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v1");
            Assert.False(second.HadInterruptedTransaction);
            Assert.False(second.Recovered);
            Assert.Equal(0, second.Errors.Count);
            Assert.Equal(0, second.Conflicts.Count);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestResourceIniPreservesFormatting()
    {
        var (root, _, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            string resIni = Path.Combine(targetDir, "Resource.ini");
            string original = "; Top comment\r\n[SERVICE]\r\nRES = _EN_ ; inline comment\r\nOTHER = 123\r\n\r\n[EXTRA]\r\nFOO = BAR\r\n";
            byte[] utf8WithBom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(original)];
            File.WriteAllBytes(resIni, utf8WithBom);

            string staged = Path.Combine(stagingDir, "Resource_staged.ini");
            var plan = ResourceIniEditor.PrepareUpdate(resIni, staged, "_DE_");

            Assert.True(plan.Succeeded, plan.ErrorMessage ?? "");
            Assert.False(plan.AlreadyConfigured);
            Assert.Equal("_EN_", plan.PreviousRes);

            byte[] outBytes = File.ReadAllBytes(staged);
            // BOM preserved
            Assert.True(outBytes.Length >= 3 && outBytes[0] == 0xEF && outBytes[1] == 0xBB && outBytes[2] == 0xBF);
            string outText = Encoding.UTF8.GetString(outBytes, 3, outBytes.Length - 3);
            Assert.Equal("; Top comment\r\n[SERVICE]\r\nRES = _DE_ ; inline comment\r\nOTHER = 123\r\n\r\n[EXTRA]\r\nFOO = BAR\r\n", outText);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestResourceIniAlreadyConfiguredNoWrite()
    {
        var (root, _, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            string resIni = Path.Combine(targetDir, "Resource.ini");
            File.WriteAllText(resIni, "[SERVICE]\r\nRES =_DE_\r\n");

            string staged = Path.Combine(stagingDir, "Resource_should_not_exist.ini");
            var plan = ResourceIniEditor.PrepareUpdate(resIni, staged, "_DE_");

            Assert.True(plan.Succeeded);
            Assert.True(plan.AlreadyConfigured);
            Assert.False(File.Exists(staged), "No staged file should be written when already _DE_.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestResourceIniMissingOrMalformed()
    {
        var (root, _, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            string missing = Path.Combine(targetDir, "Resource.ini");
            string staged = Path.Combine(stagingDir, "out.ini");
            Assert.False(ResourceIniEditor.PrepareUpdate(missing, staged, "_DE_").Succeeded);

            // Malformed (missing [SERVICE] RES)
            File.WriteAllText(missing, "[OTHER]\r\nKEY=VAL\r\n");
            Assert.False(ResourceIniEditor.PrepareUpdate(missing, staged, "_DE_").Succeeded);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestResourceIniRollbackAndConditionalRestore()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            string resIni = Path.Combine(targetDir, "Resource.ini");
            File.WriteAllText(resIni, "[SERVICE]\r\nRES = _EN_\r\n");

            string stagedIni = Path.Combine(stagingDir, "Resource_de.ini");
            var plan = ResourceIniEditor.PrepareUpdate(resIni, stagedIni, "_DE_");
            Assert.True(plan.Succeeded);

            // 1. Interrupted transaction rolls back Resource.ini to _EN_
            var mgr = new BackupRecoveryManager(storageDir);
            var staged = new Dictionary<string, string>
            {
                ["Resource.ini"] = stagedIni,
                [@"ads\file_b.loc"] = Path.Combine(stagingDir, "new_b.loc")
            };
            Assert.Throws<IOException>(() =>
                mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", staged, rel =>
                {
                    if (rel == @"ads\file_b.loc") throw new IOException("Simulated crash");
                }));

            Assert.Equal("_DE_", ResourceIniEditor.ReadCurrentRes(resIni).Value);
            var rec = mgr.RecoverInterruptedTransaction(targetDir, "ID-1", "v1");
            Assert.True(rec.Recovered);
            Assert.Equal("_EN_", ResourceIniEditor.ReadCurrentRes(resIni).Value);

            // 2. Conditional uninstall restore: restores _EN_ when current is _DE_
            File.WriteAllText(resIni, "[SERVICE]\r\nRES = _DE_\r\n");
            var (restored, preservedExt, err) = ResourceIniEditor.RestorePreviousResIfUnchanged(resIni, "_DE_", "_EN_");
            Assert.True(restored && !preservedExt && err is null);
            Assert.Equal("_EN_", ResourceIniEditor.ReadCurrentRes(resIni).Value);

            // 3. External change (_FR_) -> preserved during uninstall!
            File.WriteAllText(resIni, "[SERVICE]\r\nRES = _FR_\r\n");
            var (restored2, preservedExt2, err2) = ResourceIniEditor.RestorePreviousResIfUnchanged(resIni, "_DE_", "_EN_");
            Assert.False(restored2);
            Assert.True(preservedExt2);
            Assert.Equal("_FR_", ResourceIniEditor.ReadCurrentRes(resIni).Value);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestLanguageSlotsAndSafeSwitching()
    {
        var (root, storageDir, targetDir, stagingDir) = CreateSyntheticEnv();
        try
        {
            string adsDir = Path.Combine(targetDir, "ads");
            foreach (string code in new[] { "en", "de", "fr", "sp" })
            {
                File.WriteAllText(Path.Combine(adsDir, $"languagedata_{code}.loc"), $"ORIG_{code.ToUpperInvariant()}");
            }
            string resIni = Path.Combine(targetDir, "Resource.ini");
            File.WriteAllText(resIni, "[SERVICE]\r\nRES = _EN_\r\n");

            string stagedLoc = Path.Combine(stagingDir, "kr.loc");
            string stagedPaz = Path.Combine(stagingDir, "kr.paz");
            File.WriteAllText(stagedLoc, "KR_LOC");
            File.WriteAllText(stagedPaz, "KR_PAZ");

            var mgr = new BackupRecoveryManager(storageDir);

            // 1. Install into DE slot
            string stagedDeIni = Path.Combine(stagingDir, "res_de.ini");
            Assert.True(ResourceIniEditor.PrepareUpdate(resIni, stagedDeIni, "_DE_").Succeeded);
            var deBackup = mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", new Dictionary<string, string>
            {
                [@"ads\languagedata_de.loc"] = stagedLoc,
                [@"ads\languagedata_de_toKR.PAZ"] = stagedPaz,
                ["Resource.ini"] = stagedDeIni
            });
            Assert.Equal("KR_LOC", File.ReadAllText(Path.Combine(adsDir, "languagedata_de.loc")));
            Assert.Equal("_DE_", ResourceIniEditor.ReadCurrentRes(resIni).Value);

            // 2. Switch slot DE -> FR: restore DE first, then install FR
            mgr.RestoreBackup(deBackup.BackupId, targetDir, "ID-1", "v1");
            Assert.Equal("ORIG_DE", File.ReadAllText(Path.Combine(adsDir, "languagedata_de.loc")));
            Assert.Equal("_EN_", ResourceIniEditor.ReadCurrentRes(resIni).Value);

            string stagedFrIni = Path.Combine(stagingDir, "res_fr.ini");
            Assert.True(ResourceIniEditor.PrepareUpdate(resIni, stagedFrIni, "_FR_").Succeeded);
            var frBackup = mgr.ApplyStagedFilesWithTransaction(targetDir, "ID-1", "v1", new Dictionary<string, string>
            {
                [@"ads\languagedata_fr.loc"] = stagedLoc,
                [@"ads\languagedata_fr_toKR.PAZ"] = stagedPaz,
                ["Resource.ini"] = stagedFrIni
            });
            Assert.Equal("KR_LOC", File.ReadAllText(Path.Combine(adsDir, "languagedata_fr.loc")));
            Assert.Equal("ORIG_EN", File.ReadAllText(Path.Combine(adsDir, "languagedata_en.loc")));
            Assert.Equal("_FR_", ResourceIniEditor.ReadCurrentRes(resIni).Value);

            // Restore FR cleanly
            mgr.RestoreBackup(frBackup.BackupId, targetDir, "ID-1", "v1");
            Assert.Equal("ORIG_FR", File.ReadAllText(Path.Combine(adsDir, "languagedata_fr.loc")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestLanguageGuidanceAllSlots()
    {
        // Matching installed slot & detected Resource.ini -> hide banner for ALL 4 slots
        foreach (var (code, res) in new[] { ("en", "_EN_"), ("de", "_DE_"), ("fr", "_FR_"), ("sp", "_SP_") })
        {
            var (show, msg) = ResourceIniEditor.EvaluateLanguageGuidance(true, code, res);
            Assert.False(show, $"Expected guidance hidden when installed={code} matches res={res}.");
            Assert.Equal(string.Empty, msg);
        }

        // Mismatch: installed in EN, detected DE -> mentions 영어(English), NOT hardcoded German
        var (showEn, msgEn) = ResourceIniEditor.EvaluateLanguageGuidance(true, "en", "_DE_");
        Assert.True(showEn);
        Assert.True(msgEn.Contains("영어(English)"));
        Assert.True(msgEn.Contains("DE"));

        // Mismatch: installed in FR, detected EN -> mentions 프랑스어(French)
        var (showFr, msgFr) = ResourceIniEditor.EvaluateLanguageGuidance(true, "fr", "_EN_");
        Assert.True(showFr);
        Assert.True(msgFr.Contains("프랑스어(French)"));

        // Mismatch: installed in SP, unknown Resource.ini -> mentions 스페인어(Spanish) & unknown
        var (showSp, msgSp) = ResourceIniEditor.EvaluateLanguageGuidance(true, "sp", null);
        Assert.True(showSp);
        Assert.True(msgSp.Contains("스페인어(Spanish)"));
        Assert.True(msgSp.Contains("확인할 수 없습니다"));

        // Not installed -> always hidden
        var (showNotInstalled, _) = ResourceIniEditor.EvaluateLanguageGuidance(false, "de", "_EN_");
        Assert.False(showNotInstalled);
    }

    private static void TestPathTraversalAndIsolation()
    {
        var (root, storageDir, targetDir, _) = CreateSyntheticEnv();
        try
        {
            var badMgr = new BackupRecoveryManager(Path.Combine(targetDir, "backups"));
            Assert.Throws<InvalidOperationException>(() =>
                badMgr.CreateBackup(targetDir, "ID-1", "v1", [@"ads\file_a.loc"]));

            var mgr = new BackupRecoveryManager(storageDir);
            Assert.Throws<ArgumentException>(() => mgr.CreateBackup(targetDir, "ID-1", "v1", [@"..\escape.txt"]));
            Assert.Throws<ArgumentException>(() => mgr.CreateBackup(targetDir, "ID-1", "v1", [@"C:\Windows\win.ini"]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
