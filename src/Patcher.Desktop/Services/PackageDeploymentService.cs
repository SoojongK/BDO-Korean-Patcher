using System.Diagnostics;
using System.IO;
using System.Text.Json;
using BdoKoreanPatcher.BackupRecovery;
using BdoKoreanPatcher.ClientInspector;
using BdoKoreanPatcher.DataProvider;

namespace BdoKoreanPatcher.Desktop.Services;

public enum InstalledPatchHealth
{
    NotInstalled,
    InstalledAndIntact,
    GameUpdatedNeedsReapply,
    OverwrittenOrMissingFiles
}

public sealed record LanguageSlotOption(
    string Code,
    string DisplayName,
    string ResourceIniRes,
    bool IsResourceIniVerified)
{
    public override string ToString() => DisplayName;
}

public sealed class UserPreferences
{
    public string SelectedLanguageCode { get; set; } = "de";
}

public sealed class InstalledPatchRecord
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string PackageRevisionSha { get; set; } = string.Empty;
    public string InstallationIdentity { get; set; } = string.Empty;
    public string SourceVersion { get; set; } = string.Empty;
    public string DestinationLanguage { get; set; } = "de";
    public string? PreviousResourceIniRes { get; set; }
    public string? AppliedResourceIniRes { get; set; }
    public string BackupId { get; set; } = string.Empty;
    public DateTimeOffset InstalledAtUtc { get; set; }
    public Dictionary<string, string> InstalledFileHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record InstalledPatchEvaluation(
    InstalledPatchHealth Health,
    InstalledPatchRecord? Record,
    bool IsBackupEligibleForCurrentVersion,
    IReadOnlyList<string> Discrepancies);

public sealed record StagedDeploymentFile(
    string TargetRelativePath,
    string StagedFilePath,
    long SizeBytes,
    string Sha256,
    int? ParsedLocRecordCount);

public sealed record DeploymentPreview(
    bool IsEligible,
    bool IsStructurallyValid,
    bool IsCompatibilityConfirmed,
    string InstallationIdentity,
    string SourceVersion,
    IReadOnlyList<StagedDeploymentFile> Files,
    IReadOnlyDictionary<string, string?> ExpectedCurrentTargetHashes,
    IReadOnlyList<string> Reasons);

public sealed record DeploymentExecutionResult(
    bool Succeeded,
    string? BackupId,
    string Message);

/// <summary>
/// Connects DataProvider (authorized multi-file remote acquisition),
/// ClientInspector (pre-apply revalidation), Localization.Core (structural
/// .loc verification), and BackupRecovery (transactional backup/apply/restore).
/// Preserves English reference localization (ads\languagedata_en.loc).
/// </summary>
public sealed class PackageDeploymentService
{
    private const string ReferenceEnglishRelativePath = @"ads\languagedata_en.loc";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly BackupRecoveryManager _backupManager;
    private readonly string _stagingRoot;
    private readonly string _installedStatePath;
    private readonly string _preferencesPath;

    public static IReadOnlyList<LanguageSlotOption> SupportedLanguageSlots { get; } =
    [
        new("de", "독일어 (German · 권장)", "_DE_", IsResourceIniVerified: true),
        new("en", "영어 (English · 원본 덮어쓰기)", "_EN_", IsResourceIniVerified: true),
        new("fr", "프랑스어 (French)", "_FR_", IsResourceIniVerified: false),
        new("sp", "스페인어 (Spanish)", "_SP_", IsResourceIniVerified: false)
    ];

    public static LanguageSlotOption GetLanguageSlot(string? code) =>
        SupportedLanguageSlots.FirstOrDefault(s =>
            string.Equals(s.Code, code, StringComparison.OrdinalIgnoreCase))
        ?? SupportedLanguageSlots[0];

    public PackageDeploymentService(string? appDataRoot = null)
    {
        string root = string.IsNullOrWhiteSpace(appDataRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BdoKoreanPatcher")
            : Path.GetFullPath(appDataRoot);

        _backupManager = new BackupRecoveryManager(Path.Combine(root, "backup-storage"));
        _stagingRoot = Path.Combine(root, "cache", "staged");
        _installedStatePath = Path.Combine(root, "installed-patch.json");
        _preferencesPath = Path.Combine(root, "preferences.json");
    }

    public UserPreferences LoadPreferences()
    {
        if (!File.Exists(_preferencesPath)) return new UserPreferences();
        try
        {
            return JsonSerializer.Deserialize<UserPreferences>(File.ReadAllText(_preferencesPath), JsonOptions)
                ?? new UserPreferences();
        }
        catch
        {
            return new UserPreferences();
        }
    }

    public void SavePreferences(UserPreferences prefs) =>
        StorageSafety.WriteTextAtomically(_preferencesPath, JsonSerializer.Serialize(prefs, JsonOptions));

    public static bool IsGameOrLauncherRunning()
    {
        string[] names = ["BlackDesert64", "BlackDesertLauncher", "BlackDesertPatcher32"];
        foreach (string name in names)
        {
            if (Process.GetProcessesByName(name).Length > 0) return true;
        }
        return false;
    }

    public InstalledPatchRecord? LoadInstalledPatchRecord()
    {
        if (!File.Exists(_installedStatePath)) return null;
        try
        {
            var rec = JsonSerializer.Deserialize<InstalledPatchRecord>(File.ReadAllText(_installedStatePath), JsonOptions);
            return rec?.SchemaVersion == InstalledPatchRecord.CurrentSchemaVersion ? rec : null;
        }
        catch
        {
            return null;
        }
    }

    public void SaveInstalledPatchRecord(InstalledPatchRecord record) =>
        StorageSafety.WriteTextAtomically(_installedStatePath, JsonSerializer.Serialize(record, JsonOptions));

    public void ClearInstalledPatchRecord()
    {
        if (File.Exists(_installedStatePath)) File.Delete(_installedStatePath);
    }

    public InstalledPatchEvaluation EvaluateInstalledPatch(ClientInspectionReport report)
    {
        InstalledPatchRecord? rec = LoadInstalledPatchRecord();
        if (rec is null || string.IsNullOrWhiteSpace(report.GameDirectory))
        {
            return new InstalledPatchEvaluation(InstalledPatchHealth.NotInstalled, null, false, []);
        }

        string currentSourceVer = BuildSourceVersion(report);
        bool backupEligible = !string.IsNullOrWhiteSpace(rec.BackupId) &&
            _backupManager.CheckRestoreEligibility(rec.BackupId, report.GameDirectory, currentSourceVer).IsEligible;

        var discrepancies = new List<string>();
        foreach (var (relPath, expectedSha) in rec.InstalledFileHashes)
        {
            string fullPath = StorageSafety.ResolveContainedRelativePath(report.GameDirectory, relPath);
            if (!File.Exists(fullPath))
            {
                discrepancies.Add($"누락된 파일: {relPath}");
                continue;
            }
            string actualSha = StorageSafety.ComputeSha256(fullPath);
            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                discrepancies.Add($"변경/복원된 파일: {relPath}");
            }
        }

        if (!string.Equals(rec.SourceVersion, currentSourceVer, StringComparison.Ordinal))
        {
            discrepancies.Add($"게임 버전 변경됨 ({rec.SourceVersion} -> {currentSourceVer})");
            return new InstalledPatchEvaluation(
                InstalledPatchHealth.GameUpdatedNeedsReapply, rec, backupEligible, discrepancies);
        }

        if (discrepancies.Count > 0)
        {
            return new InstalledPatchEvaluation(
                InstalledPatchHealth.OverwrittenOrMissingFiles, rec, backupEligible, discrepancies);
        }

        return new InstalledPatchEvaluation(
            InstalledPatchHealth.InstalledAndIntact, rec, backupEligible, discrepancies);
    }

    public static string BuildSourceVersion(ClientInspectionReport report) =>
        $"ads:{report.AdsVersion?.ToString() ?? "unknown"};build:{report.Manifest?.BuildId ?? "unknown"}";

    public bool HasEligibleRestore(ClientInspectionReport report, string? lastBackupId)
    {
        var journal = _backupManager.ReadJournal();
        if (journal is { IsInterrupted: true }) return true;

        if (string.IsNullOrWhiteSpace(lastBackupId) || string.IsNullOrWhiteSpace(report.GameDirectory))
        {
            return false;
        }

        return _backupManager.CheckRestoreEligibility(
            lastBackupId,
            report.GameDirectory,
            BuildSourceVersion(report)).IsEligible;
    }

    /// <summary>
    /// Acquires and prepares the legacy BDOKRPatchData package as a complete,
    /// opaque package (LOC + PAZ + optional TTF) using the original Kesk file
    /// mappings without requiring modern Localization.Core record validation.
    /// Runtime compatibility with the current client remains unconfirmed until tested.
    /// </summary>
    public async Task<(LegacyAcquisitionResult Acquisition, DeploymentPreview? Preview)> PrepareFromLegacyCatalogAsync(
        LegacyPackageAcquirer acquirer,
        LegacyCatalogReport catalog,
        PatchEvaluationResult evaluation,
        bool isPermittedByPolicy,
        string destinationLangCode = "de",
        string? fontRepoPath = "Data/font/NanumSquareB.ttf",
        CancellationToken cancellationToken = default)
    {
        string lang = destinationLangCode.Trim().ToLowerInvariant();
        if (lang is not ("en" or "fr" or "de" or "sp"))
        {
            throw new ArgumentException($"Unsupported legacy language code '{destinationLangCode}'. Expected en, fr, de, or sp.", nameof(destinationLangCode));
        }

        var repoPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Data/languagedata_en.loc",
            "Data/languagedata_en_toKR.PAZ"
        };
        if (!string.IsNullOrWhiteSpace(fontRepoPath))
        {
            repoPaths.Add(fontRepoPath);
        }

        LegacyAcquisitionPlan plan = acquirer.BuildPlan(catalog, repoPaths);
        LegacyAcquisitionResult acq = await acquirer.AcquireAsync(plan, isPermittedByPolicy, cancellationToken);
        if (acq.AcquisitionStatus != AcquisitionStageStatus.Succeeded)
        {
            return (acq, null);
        }

        var targetMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (AcquiredLegacyFile f in acq.AcquiredFiles)
        {
            if (string.Equals(f.RepositoryPath, "Data/languagedata_en.loc", StringComparison.OrdinalIgnoreCase))
            {
                targetMap[$@"ads\languagedata_{lang}.loc"] = f.CachedFilePath;
            }
            else if (string.Equals(f.RepositoryPath, "Data/languagedata_en_toKR.PAZ", StringComparison.OrdinalIgnoreCase))
            {
                targetMap[$@"ads\languagedata_{lang}_toKR.PAZ"] = f.CachedFilePath;
            }
            else if (!string.IsNullOrWhiteSpace(fontRepoPath) &&
                     string.Equals(f.RepositoryPath, fontRepoPath, StringComparison.OrdinalIgnoreCase))
            {
                targetMap[@"prestringtable\font\pearl.ttf"] = f.CachedFilePath;
            }
        }

        // Prepare automatic in-game language configuration via Resource.ini (only if not already _DE_).
        string? gameDir = evaluation.InspectionReport.GameDirectory;
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            string resIniPath = Path.Combine(gameDir, "Resource.ini");
            string desiredRes = $"_{lang.ToUpperInvariant()}_";
            Directory.CreateDirectory(_stagingRoot);
            string stagedResIni = Path.Combine(_stagingRoot, $"Resource_{Guid.NewGuid():N}.ini");
            ResourceIniUpdatePlan iniPlan = ResourceIniEditor.PrepareUpdate(resIniPath, stagedResIni, desiredRes);

            if (!iniPlan.Succeeded)
            {
                var failedPreview = new DeploymentPreview(
                    IsEligible: false,
                    IsStructurallyValid: false,
                    IsCompatibilityConfirmed: false,
                    InstallationIdentity: gameDir,
                    SourceVersion: BuildSourceVersion(evaluation.InspectionReport),
                    Files: [],
                    ExpectedCurrentTargetHashes: new Dictionary<string, string?>(),
                    Reasons: [iniPlan.ErrorMessage ?? "Resource.ini 업데이트 준비에 실패했습니다."]);
                return (acq, failedPreview);
            }

            if (!iniPlan.AlreadyConfigured && !string.IsNullOrWhiteSpace(iniPlan.StagedFilePath))
            {
                targetMap["Resource.ini"] = iniPlan.StagedFilePath;
            }
        }

        // Treat legacy Kesk package as opaque (skip modern LocReader validation);
        // runtime compatibility remains unconfirmed (false) until tested by the user.
        DeploymentPreview preview = await PrepareOpaquePackageAsync(
            targetMap,
            evaluation,
            isCompatibilityConfirmed: false,
            cancellationToken);

        return (acq, preview);
    }

    public Task<DeploymentPreview> PrepareOpaquePackageAsync(
        IReadOnlyDictionary<string, string> sourceFilesByTargetRelativePath,
        PatchEvaluationResult evaluation,
        bool isCompatibilityConfirmed,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reasons = new List<string>();
            var report = evaluation.InspectionReport;
            string installId = report.GameDirectory ?? string.Empty;
            string sourceVer = BuildSourceVersion(report);

            if (string.IsNullOrWhiteSpace(installId) || !Directory.Exists(installId))
            {
                reasons.Add("설치된 게임 디렉터리를 확인할 수 없습니다.");
            }

            if (evaluation.ClientState is PatchClientState.ClientNotDetected or
                PatchClientState.InspectionFailedOrInconclusive or
                PatchClientState.CorruptedOrUnsupportedState)
            {
                reasons.Add($"현재 클라이언트 상태({evaluation.ClientState})에서는 배포할 수 없습니다.");
            }

            var journal = _backupManager.ReadJournal();
            if (journal is { IsInterrupted: true })
            {
                reasons.Add("중단된 이전 작업이 감지되었습니다. 먼저 원본 복원을 실행해주세요.");
            }

            Directory.CreateDirectory(_stagingRoot);
            var stagedFiles = new List<StagedDeploymentFile>();
            var expectedTargetHashes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            foreach (var (targetRel, sourcePath) in sourceFilesByTargetRelativePath)
            {
                string normRel = targetRel.Replace('/', '\\');
                if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                {
                    reasons.Add($"패키지 파일을 찾을 수 없습니다: {sourcePath}");
                    continue;
                }

                string stagedPath = Path.Combine(_stagingRoot, $"staged_{Guid.NewGuid():N}{Path.GetExtension(sourcePath)}");
                StorageSafety.CopyFileAtomically(sourcePath, stagedPath);

                long size = new FileInfo(stagedPath).Length;
                string sha = StorageSafety.ComputeSha256(stagedPath);
                stagedFiles.Add(new StagedDeploymentFile(normRel, stagedPath, size, sha, ParsedLocRecordCount: null));

                if (!string.IsNullOrWhiteSpace(installId) && Directory.Exists(installId))
                {
                    string targetFull = StorageSafety.ResolveContainedRelativePath(installId, normRel);
                    expectedTargetHashes[normRel] = File.Exists(targetFull)
                        ? StorageSafety.ComputeSha256(targetFull)
                        : null;
                }
            }

            if (stagedFiles.Count == 0)
            {
                reasons.Add("적용 가능한 스테이징 파일이 없습니다.");
            }

            return new DeploymentPreview(
                IsEligible: reasons.Count == 0,
                IsStructurallyValid: true,
                IsCompatibilityConfirmed: isCompatibilityConfirmed,
                InstallationIdentity: installId,
                SourceVersion: sourceVer,
                Files: stagedFiles,
                ExpectedCurrentTargetHashes: expectedTargetHashes,
                Reasons: reasons);
        }, cancellationToken);

    /// <summary>
    /// Revalidates installation identity, build/ADS version, current target
    /// hashes, and unresolved transaction state immediately before applying.
    /// </summary>
    public Task<DeploymentExecutionResult> ApplyPreparedDeploymentAsync(
        DeploymentPreview preview,
        InspectorService inspectorService,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsGameOrLauncherRunning())
            {
                return new DeploymentExecutionResult(false, null, "게임 또는 런처가 실행 중입니다. 종료 후 다시 시도해주세요.");
            }

            if (!preview.IsEligible || preview.Files.Count == 0)
            {
                return new DeploymentExecutionResult(false, null, "배포 준비 상태가 유효하지 않습니다.");
            }

            // Revalidate live client state immediately before applying.
            ClientInspectionReport liveReport = inspectorService.Inspect();
            if (liveReport.HasErrors || string.IsNullOrWhiteSpace(liveReport.GameDirectory))
            {
                return new DeploymentExecutionResult(false, null, "적용 직전 클라이언트 재검증에 실패했습니다.");
            }

            if (!string.Equals(liveReport.GameDirectory, preview.InstallationIdentity, StringComparison.OrdinalIgnoreCase))
            {
                return new DeploymentExecutionResult(false, null, "적용 직전 설치 경로가 변경되어 배포를 중단했습니다.");
            }

            string liveSourceVer = BuildSourceVersion(liveReport);
            if (!string.Equals(liveSourceVer, preview.SourceVersion, StringComparison.Ordinal))
            {
                return new DeploymentExecutionResult(false, null,
                    $"적용 직전 클라이언트 버전이 변경되었습니다 ({preview.SourceVersion} -> {liveSourceVer}).");
            }

            var journal = _backupManager.ReadJournal();
            if (journal is { IsInterrupted: true })
            {
                return new DeploymentExecutionResult(false, null, "미해결 트랜잭션 저널이 존재하여 배포를 중단했습니다.");
            }

            // Verify current target hashes still match preview-time expectations.
            foreach (var (relPath, expectedHash) in preview.ExpectedCurrentTargetHashes)
            {
                string targetFull = StorageSafety.ResolveContainedRelativePath(liveReport.GameDirectory, relPath);
                string? actualHash = File.Exists(targetFull) ? StorageSafety.ComputeSha256(targetFull) : null;
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    return new DeploymentExecutionResult(false, null,
                        $"적용 직전 대상 파일 '{relPath}'이(가) 외부에서 변경되어 배포를 중단했습니다.");
                }
            }

            var stagedMap = preview.Files.ToDictionary(
                f => f.TargetRelativePath,
                f => f.StagedFilePath,
                StringComparer.OrdinalIgnoreCase);

            // BackupRecoveryManager verifies all output SHA-256 hashes BEFORE marking Committed.
            BackupManifest manifest = _backupManager.ApplyStagedFilesWithTransaction(
                liveReport.GameDirectory,
                liveReport.GameDirectory,
                liveSourceVer,
                stagedMap);

            return new DeploymentExecutionResult(
                true,
                manifest.BackupId,
                $"패치 적용 및 커밋 전 무결성 검증 완료 (백업 ID: {manifest.BackupId})");
        }, cancellationToken);

    public Task<DeploymentExecutionResult> RestoreAsync(
        ClientInspectionReport report,
        string? backupId,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsGameOrLauncherRunning())
            {
                return new DeploymentExecutionResult(false, null, "게임 또는 런처가 실행 중입니다. 종료 후 다시 시도해주세요.");
            }

            if (string.IsNullOrWhiteSpace(report.GameDirectory))
            {
                return new DeploymentExecutionResult(false, null, "게임 디렉터리가 감지되지 않았습니다.");
            }

            string sourceVer = BuildSourceVersion(report);
            var journal = _backupManager.ReadJournal();
            if (journal is { IsInterrupted: true })
            {
                var recovery = _backupManager.RecoverInterruptedTransaction(
                    report.GameDirectory, report.GameDirectory, sourceVer);
                return recovery.Recovered
                    ? new DeploymentExecutionResult(true, journal.BackupId, "중단된 작업을 안전하게 원본으로 복원했습니다.")
                    : new DeploymentExecutionResult(false, journal.BackupId,
                        $"복원 실패: {string.Join("; ", recovery.Errors.Concat(recovery.Conflicts))}");
            }

            if (string.IsNullOrWhiteSpace(backupId))
            {
                return new DeploymentExecutionResult(false, null, "복원 가능한 백업이 없습니다.");
            }

            // Preserve user's external Resource.ini change if current RES no longer matches our recorded setting.
            var installedRec = LoadInstalledPatchRecord();
            string resIniPath = Path.Combine(report.GameDirectory, "Resource.ini");
            byte[]? preservedExternalResIni = null;
            if (installedRec is not null &&
                !string.IsNullOrWhiteSpace(installedRec.AppliedResourceIniRes) &&
                File.Exists(resIniPath))
            {
                var (found, curRes, _) = ResourceIniEditor.ReadCurrentRes(resIniPath);
                if (found && !string.Equals(curRes, installedRec.AppliedResourceIniRes, StringComparison.OrdinalIgnoreCase))
                {
                    preservedExternalResIni = File.ReadAllBytes(resIniPath);
                }
            }

            _backupManager.RestoreBackup(backupId, report.GameDirectory, report.GameDirectory, sourceVer);

            if (preservedExternalResIni is not null)
            {
                File.WriteAllBytes(resIniPath, preservedExternalResIni);
            }

            return new DeploymentExecutionResult(true, backupId, $"원본 파일 복원이 완료되었습니다 (백업 ID: {backupId}).");
        }, cancellationToken);
}
