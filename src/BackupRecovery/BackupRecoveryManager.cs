using System.Text.Json;

namespace BdoKoreanPatcher.BackupRecovery;

/// <summary>
/// Standalone backup, integrity verification, restore eligibility, transaction
/// journal, and recovery manager with strict eligibility checks, originally-absent
/// file rollback protection, and cross-process locking.
/// </summary>
public sealed class BackupRecoveryManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string StorageDirectory { get; }
    private string BackupsRoot => Path.Combine(StorageDirectory, "backups");
    private string JournalPath => Path.Combine(StorageDirectory, "transaction-journal.json");

    public BackupRecoveryManager(string storageDirectory)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory))
        {
            throw new ArgumentException("Storage directory must be specified.", nameof(storageDirectory));
        }
        StorageDirectory = Path.GetFullPath(storageDirectory);
    }

    public BackupManifest CreateBackup(
        string targetDirectory,
        string installationIdentity,
        string sourceVersion,
        IReadOnlyList<string> relativePaths,
        bool allowOriginallyAbsent = false)
    {
        StorageSafety.EnsureDisjointDirectories(StorageDirectory, targetDirectory);

        using var _ = CrossProcessLock.Acquire(StorageDirectory);
        return CreateBackupInternal(targetDirectory, installationIdentity, sourceVersion, relativePaths, allowOriginallyAbsent);
    }

    public VerificationResult VerifyBackup(string backupId)
    {
        var errors = new List<string>();
        BackupManifest? manifest = LoadManifest(backupId, errors);
        if (manifest is null)
        {
            return new VerificationResult(false, errors);
        }

        string backupDir = GetBackupDirectory(backupId);
        foreach (BackupFileEntry entry in manifest.Entries)
        {
            if (entry.OriginallyAbsent)
            {
                continue;
            }

            string storedFile;
            try
            {
                storedFile = StorageSafety.ResolveContainedRelativePath(backupDir, entry.BackupFileName);
            }
            catch (Exception ex)
            {
                errors.Add($"Invalid backup entry path '{entry.BackupFileName}': {ex.Message}");
                continue;
            }

            if (!File.Exists(storedFile))
            {
                errors.Add($"Missing backup file for '{entry.RelativePath}': {entry.BackupFileName}");
                continue;
            }

            long actualSize = new FileInfo(storedFile).Length;
            if (actualSize != entry.SizeBytes)
            {
                errors.Add($"Size mismatch for '{entry.RelativePath}': expected {entry.SizeBytes}, actual {actualSize}.");
                continue;
            }

            string actualHash = StorageSafety.ComputeSha256(storedFile);
            if (!string.Equals(actualHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"SHA-256 mismatch for '{entry.RelativePath}': backup file is corrupted.");
            }
        }

        return new VerificationResult(errors.Count == 0, errors);
    }

    public RestoreEligibilityResult CheckRestoreEligibility(
        string backupId,
        string currentInstallationIdentity,
        string currentSourceVersion)
    {
        var reasons = new List<string>();
        BackupManifest? manifest = LoadManifest(backupId, reasons);
        if (manifest is null)
        {
            return new RestoreEligibilityResult(false, reasons);
        }

        if (!string.Equals(manifest.InstallationIdentity, currentInstallationIdentity, StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add(
                $"Installation identity mismatch: backup is for '{manifest.InstallationIdentity}', current is '{currentInstallationIdentity}'.");
        }

        if (!string.Equals(manifest.SourceVersion, currentSourceVersion, StringComparison.Ordinal))
        {
            reasons.Add(
                $"Stale or incompatible backup version: backup is '{manifest.SourceVersion}', current is '{currentSourceVersion}'.");
        }

        VerificationResult integrity = VerifyBackup(backupId);
        if (!integrity.IsValid)
        {
            reasons.AddRange(integrity.Errors);
        }

        return new RestoreEligibilityResult(reasons.Count == 0, reasons);
    }

    public void RestoreBackup(
        string backupId,
        string targetDirectory,
        string currentInstallationIdentity,
        string currentSourceVersion,
        Action<string>? onBeforeRestoreFile = null)
    {
        StorageSafety.EnsureDisjointDirectories(StorageDirectory, targetDirectory);

        using var _ = CrossProcessLock.Acquire(StorageDirectory);
        EnsureNoUnresolvedJournal();

        var eligibility = CheckRestoreEligibility(backupId, currentInstallationIdentity, currentSourceVersion);
        if (!eligibility.IsEligible)
        {
            throw new InvalidOperationException(
                $"Backup '{backupId}' is not eligible for restore: {string.Join("; ", eligibility.Reasons)}");
        }

        var errors = new List<string>();
        BackupManifest manifest = LoadManifest(backupId, errors)!;
        string backupDir = GetBackupDirectory(backupId);

        var journal = new TransactionJournal
        {
            TransactionId = Guid.NewGuid().ToString("N"),
            BackupId = backupId,
            InstallationIdentity = currentInstallationIdentity,
            SourceVersion = currentSourceVersion,
            State = TransactionState.Restoring,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            TargetRelativePaths = manifest.Entries.Select(e => e.RelativePath).ToList()
        };

        // Record pre-restore (original) and expected post-restore (output) hashes for each file.
        foreach (BackupFileEntry entry in manifest.Entries)
        {
            if (entry.OriginallyAbsent) continue;
            string dst = StorageSafety.ResolveContainedRelativePath(targetDirectory, entry.RelativePath);
            if (File.Exists(dst))
            {
                journal.ExpectedOriginalFileSha256[entry.RelativePath] = StorageSafety.ComputeSha256(dst);
            }
            journal.ExpectedOutputFileSha256[entry.RelativePath] = entry.Sha256;
        }

        SaveJournal(journal);

        foreach (BackupFileEntry entry in manifest.Entries)
        {
            if (entry.OriginallyAbsent) continue;
            onBeforeRestoreFile?.Invoke(entry.RelativePath);
            string src = StorageSafety.ResolveContainedRelativePath(backupDir, entry.BackupFileName);
            string dst = StorageSafety.ResolveContainedRelativePath(targetDirectory, entry.RelativePath);
            StorageSafety.CopyFileAtomically(src, dst);
        }

        journal.State = TransactionState.Committed;
        journal.UpdatedAtUtc = DateTimeOffset.UtcNow;
        SaveJournal(journal);
    }

    public BackupManifest ApplyStagedFilesWithTransaction(
        string targetDirectory,
        string installationIdentity,
        string sourceVersion,
        IReadOnlyDictionary<string, string> stagedFilesByRelativePath,
        Action<string>? onBeforeApplyFile = null)
    {
        StorageSafety.EnsureDisjointDirectories(StorageDirectory, targetDirectory);

        using var _ = CrossProcessLock.Acquire(StorageDirectory);
        EnsureNoUnresolvedJournal();

        var relPaths = stagedFilesByRelativePath.Keys.ToList();
        var journal = new TransactionJournal
        {
            TransactionId = Guid.NewGuid().ToString("N"),
            InstallationIdentity = installationIdentity,
            SourceVersion = sourceVersion,
            State = TransactionState.BackingUp,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            TargetRelativePaths = relPaths
        };
        SaveJournal(journal);

        BackupManifest manifest = CreateBackupInternal(
            targetDirectory,
            installationIdentity,
            sourceVersion,
            relPaths,
            allowOriginallyAbsent: true);

        foreach (BackupFileEntry entry in manifest.Entries)
        {
            if (!entry.OriginallyAbsent)
            {
                journal.ExpectedOriginalFileSha256[entry.RelativePath] = entry.Sha256;
            }
            if (stagedFilesByRelativePath.TryGetValue(entry.RelativePath, out string? stagedPath))
            {
                journal.ExpectedOutputFileSha256[entry.RelativePath] = StorageSafety.ComputeSha256(stagedPath);
            }
        }

        journal.BackupId = manifest.BackupId;
        journal.State = TransactionState.Applying;
        journal.UpdatedAtUtc = DateTimeOffset.UtcNow;
        SaveJournal(journal);

        foreach (var (relPath, stagedSourcePath) in stagedFilesByRelativePath)
        {
            onBeforeApplyFile?.Invoke(relPath);
            string dst = StorageSafety.ResolveContainedRelativePath(targetDirectory, relPath);
            StorageSafety.CopyFileAtomically(stagedSourcePath, dst);
        }

        // Verify all written target outputs match expected SHA-256 BEFORE marking transaction Committed.
        foreach (var (relPath, expectedSha) in journal.ExpectedOutputFileSha256)
        {
            string dst = StorageSafety.ResolveContainedRelativePath(targetDirectory, relPath);
            if (!File.Exists(dst))
            {
                throw new IOException($"Pre-commit verification failed: target file '{relPath}' is missing.");
            }
            string actualSha = StorageSafety.ComputeSha256(dst);
            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    $"Pre-commit verification failed for '{relPath}': expected SHA-256 {expectedSha}, actual {actualSha}.");
            }
        }

        journal.State = TransactionState.Committed;
        journal.UpdatedAtUtc = DateTimeOffset.UtcNow;
        SaveJournal(journal);
        return manifest;
    }

    public TransactionJournal? ReadJournal()
    {
        if (!File.Exists(JournalPath)) return null;
        return JsonSerializer.Deserialize<TransactionJournal>(File.ReadAllText(JournalPath), JsonOptions);
    }

    /// <summary>
    /// Recovers an interrupted transaction only after validating the journal
    /// schema/fields and confirming restore eligibility (installation identity,
    /// source version, and backup integrity). Rejects incompatible attempts
    /// without modifying target files or discarding the journal.
    /// </summary>
    public RecoveryResult RecoverInterruptedTransaction(
        string targetDirectory,
        string currentInstallationIdentity,
        string currentSourceVersion)
    {
        StorageSafety.EnsureDisjointDirectories(StorageDirectory, targetDirectory);

        using var _ = CrossProcessLock.Acquire(StorageDirectory);

        if (!File.Exists(JournalPath))
        {
            return new RecoveryResult(false, false, [], [], [], []);
        }

        var errors = new List<string>();
        TransactionJournal? journal;
        try
        {
            journal = ReadJournal();
        }
        catch (JsonException ex)
        {
            errors.Add($"Corrupted transaction journal JSON: {ex.Message}");
            return new RecoveryResult(false, true, [], [], [], errors);
        }

        if (journal is null)
        {
            errors.Add("Transaction journal deserialized to null.");
            return new RecoveryResult(false, true, [], [], [], errors);
        }

        ValidateJournal(journal, errors);
        if (errors.Count > 0)
        {
            return new RecoveryResult(false, true, [], [], [], errors);
        }

        if (!journal.IsInterrupted)
        {
            return new RecoveryResult(false, false, [], [], [], []);
        }

        if (!string.Equals(journal.InstallationIdentity, currentInstallationIdentity, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(
                $"Journal installation identity mismatch: journal is for '{journal.InstallationIdentity}', current is '{currentInstallationIdentity}'.");
            return new RecoveryResult(false, true, [], [], [], errors);
        }

        if (!string.Equals(journal.SourceVersion, currentSourceVersion, StringComparison.Ordinal))
        {
            errors.Add(
                $"Journal source version mismatch: journal is for '{journal.SourceVersion}', current is '{currentSourceVersion}'.");
            return new RecoveryResult(false, true, [], [], [], errors);
        }

        var restored = new List<string>();
        var removed = new List<string>();
        var conflicts = new List<string>();

        if (string.IsNullOrWhiteSpace(journal.BackupId))
        {
            // Interrupted during BackingUp before any target files were modified.
            journal.State = TransactionState.RolledBack;
            journal.UpdatedAtUtc = DateTimeOffset.UtcNow;
            SaveJournal(journal);
            return new RecoveryResult(true, true, restored, removed, conflicts, errors);
        }

        // Enforce full restore eligibility (installation identity, source version, integrity).
        var eligibility = CheckRestoreEligibility(journal.BackupId, currentInstallationIdentity, currentSourceVersion);
        if (!eligibility.IsEligible)
        {
            errors.AddRange(eligibility.Reasons);
            return new RecoveryResult(false, true, restored, removed, conflicts, errors);
        }

        BackupManifest manifest = LoadManifest(journal.BackupId, errors)!;
        string backupDir = GetBackupDirectory(journal.BackupId);

        // Preflight ALL affected files before performing any recovery writes.
        var plannedRestores = new List<(string RelativePath, string SrcPath, string DstPath)>();
        var plannedDeletes = new List<(string RelativePath, string DstPath)>();

        foreach (BackupFileEntry entry in manifest.Entries)
        {
            string dst = StorageSafety.ResolveContainedRelativePath(targetDirectory, entry.RelativePath);

            if (entry.OriginallyAbsent)
            {
                if (!File.Exists(dst))
                {
                    continue;
                }

                if (!journal.ExpectedOutputFileSha256.TryGetValue(entry.RelativePath, out string? expectedCreatedHash))
                {
                    conflicts.Add(
                        $"Preserved '{entry.RelativePath}': originally absent file has no recorded expected output hash.");
                    continue;
                }

                string actualHash = StorageSafety.ComputeSha256(dst);
                if (string.Equals(actualHash, expectedCreatedHash, StringComparison.OrdinalIgnoreCase))
                {
                    plannedDeletes.Add((entry.RelativePath, dst));
                }
                else
                {
                    conflicts.Add(
                        $"Preserved '{entry.RelativePath}': originally absent file was externally modified.");
                }
                continue;
            }

            // Pre-existing file
            if (!File.Exists(dst))
            {
                conflicts.Add(
                    $"Unexpectedly missing pre-existing file '{entry.RelativePath}'; cannot safely recover.");
                continue;
            }

            string currentHash = StorageSafety.ComputeSha256(dst);
            string src = StorageSafety.ResolveContainedRelativePath(backupDir, entry.BackupFileName);

            if (journal.State == TransactionState.Applying)
            {
                // Original hash is the backup hash; output hash is the staged file hash.
                if (string.Equals(currentHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    // Already matches original state -> leave unchanged.
                    continue;
                }

                if (journal.ExpectedOutputFileSha256.TryGetValue(entry.RelativePath, out string? expectedApplyHash) &&
                    string.Equals(currentHash, expectedApplyHash, StringComparison.OrdinalIgnoreCase))
                {
                    plannedRestores.Add((entry.RelativePath, src, dst));
                }
                else
                {
                    conflicts.Add(
                        $"Preserved '{entry.RelativePath}': pre-existing file was externally modified (matches neither original nor transaction output).");
                }
            }
            else if (journal.State == TransactionState.Restoring)
            {
                // Target state of restore is entry.Sha256; pre-restore state is ExpectedOriginalFileSha256.
                if (string.Equals(currentHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    // Already restored -> leave unchanged.
                    continue;
                }

                if (journal.ExpectedOriginalFileSha256.TryGetValue(entry.RelativePath, out string? preRestoreHash) &&
                    string.Equals(currentHash, preRestoreHash, StringComparison.OrdinalIgnoreCase))
                {
                    plannedRestores.Add((entry.RelativePath, src, dst));
                }
                else
                {
                    conflicts.Add(
                        $"Preserved '{entry.RelativePath}': file was externally modified during interrupted restore.");
                }
            }
        }

        // If any conflict was detected during preflight, perform ZERO writes and preserve the unresolved journal.
        if (conflicts.Count > 0)
        {
            return new RecoveryResult(false, true, restored, removed, conflicts, errors);
        }

        // Execute planned recovery actions.
        foreach (var (relPath, srcPath, dstPath) in plannedRestores)
        {
            StorageSafety.CopyFileAtomically(srcPath, dstPath);
            restored.Add(relPath);
        }

        foreach (var (relPath, dstPath) in plannedDeletes)
        {
            File.Delete(dstPath);
            removed.Add(relPath);
        }

        journal.State = TransactionState.RolledBack;
        journal.UpdatedAtUtc = DateTimeOffset.UtcNow;
        SaveJournal(journal);

        return new RecoveryResult(true, true, restored, removed, conflicts, errors);
    }

    private void EnsureNoUnresolvedJournal()
    {
        if (!File.Exists(JournalPath)) return;

        TransactionJournal? existing;
        try
        {
            existing = ReadJournal();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Cannot start operation: transaction journal is corrupted ({ex.Message}).", ex);
        }

        if (existing is null)
        {
            throw new InvalidOperationException("Cannot start operation: transaction journal is invalid.");
        }

        if (existing.SchemaVersion != TransactionJournal.CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Cannot start operation: unsupported transaction journal schema version {existing.SchemaVersion}.");
        }

        if (existing.IsInterrupted)
        {
            throw new InvalidOperationException(
                $"Cannot start operation: interrupted transaction '{existing.TransactionId}' (state={existing.State}) must be recovered first.");
        }
    }

    private static void ValidateJournal(TransactionJournal journal, List<string> errors)
    {
        if (journal.SchemaVersion != TransactionJournal.CurrentSchemaVersion)
        {
            errors.Add($"Unsupported transaction journal schema version {journal.SchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(journal.TransactionId))
        {
            errors.Add("Transaction journal is missing required 'TransactionId'.");
        }

        if (!Enum.IsDefined(journal.State))
        {
            errors.Add($"Transaction journal has invalid state '{journal.State}'.");
        }

        if (journal.IsInterrupted &&
            (string.IsNullOrWhiteSpace(journal.InstallationIdentity) || string.IsNullOrWhiteSpace(journal.SourceVersion)))
        {
            errors.Add("Interrupted transaction journal is missing InstallationIdentity or SourceVersion.");
        }
    }

    private BackupManifest CreateBackupInternal(
        string targetDirectory,
        string installationIdentity,
        string sourceVersion,
        IReadOnlyList<string> relativePaths,
        bool allowOriginallyAbsent)
    {
        string backupId = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}";
        string backupDir = GetBackupDirectory(backupId);
        Directory.CreateDirectory(backupDir);

        var manifest = new BackupManifest
        {
            BackupId = backupId,
            InstallationIdentity = installationIdentity,
            SourceVersion = sourceVersion,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        int index = 0;
        foreach (string relPath in relativePaths)
        {
            string srcFull = StorageSafety.ResolveContainedRelativePath(targetDirectory, relPath);
            if (!File.Exists(srcFull))
            {
                if (!allowOriginallyAbsent)
                {
                    throw new FileNotFoundException($"Target file to back up does not exist: '{relPath}'.", srcFull);
                }

                manifest.Entries.Add(new BackupFileEntry(relPath, 0, string.Empty, string.Empty, OriginallyAbsent: true));
                continue;
            }

            string storedName = $"file_{index++:D4}.bak";
            string dstFull = StorageSafety.ResolveContainedRelativePath(backupDir, storedName);
            StorageSafety.CopyFileAtomically(srcFull, dstFull);

            long size = new FileInfo(dstFull).Length;
            string hash = StorageSafety.ComputeSha256(dstFull);
            manifest.Entries.Add(new BackupFileEntry(relPath, size, hash, storedName, OriginallyAbsent: false));
        }

        string manifestPath = Path.Combine(backupDir, "manifest.json");
        StorageSafety.WriteTextAtomically(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions));
        return manifest;
    }

    private BackupManifest? LoadManifest(string backupId, List<string> errors)
    {
        string backupDir;
        try
        {
            backupDir = GetBackupDirectory(backupId);
        }
        catch (Exception ex)
        {
            errors.Add($"Invalid backup ID '{backupId}': {ex.Message}");
            return null;
        }

        string manifestPath = Path.Combine(backupDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            errors.Add($"Backup manifest not found for '{backupId}'.");
            return null;
        }

        try
        {
            var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath), JsonOptions);
            if (manifest is null)
            {
                errors.Add($"Backup manifest for '{backupId}' deserialized to null.");
                return null;
            }
            if (manifest.SchemaVersion != BackupManifest.CurrentSchemaVersion)
            {
                errors.Add($"Unsupported backup manifest schema version {manifest.SchemaVersion}.");
                return null;
            }
            return manifest;
        }
        catch (JsonException ex)
        {
            errors.Add($"Corrupted backup manifest for '{backupId}': {ex.Message}");
            return null;
        }
    }

    private string GetBackupDirectory(string backupId) =>
        StorageSafety.ResolveContainedRelativePath(BackupsRoot, backupId);

    private void SaveJournal(TransactionJournal journal) =>
        StorageSafety.WriteTextAtomically(JournalPath, JsonSerializer.Serialize(journal, JsonOptions));
}
