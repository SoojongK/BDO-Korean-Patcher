using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using BdoKoreanPatcher.ClientInspector;
using BdoKoreanPatcher.DataProvider;
using BdoKoreanPatcher.Desktop.Services;

namespace BdoKoreanPatcher.Desktop.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly IClientInspectionAdapter _adapter;
    private readonly PackageDeploymentService _deploymentService;
    private DesktopWorkflowSnapshot? _lastWorkflow;
    private LegacyCatalogReport? _lastCatalog;
    private DeploymentPreview? _preparedPreview;
    private string? _lastBackupId;
    private CancellationTokenSource? _activeCts;

    private InstalledPatchEvaluation? _installedEval;
    private LanguageSlotOption _selectedLanguageSlot;
    private string _languageGuideText = "";
    private bool _showLanguageGuide;
    private bool _showExitButton;
    private string _restoreTooltip = "백업된 원본 파일로 복원합니다.";
    private string _primaryActionLabel = "한글 패치 적용";
    private bool _isBusy;
    private bool _isDownloading;
    private string _servicePlatform = "확인 중...";
    private string _installDirectory = "확인 중...";
    private string _localizationVersion = "확인 중...";
    private string _patchReadiness = "클라이언트 확인 중...";
    private string _koreanSourceStatus = "저장소 확인 중...";
    private string _statusBarMessage = "클라이언트 및 저장소 정보를 확인하는 중입니다...";
    private string _lastCheckedText = "";
    private string _errorSummary = "";
    private bool _hasErrors;
    private string _diagnosticLog = "";

    public MainViewModel(IClientInspectionAdapter adapter, PackageDeploymentService? deploymentService = null)
    {
        _adapter = adapter;
        _deploymentService = deploymentService ?? new PackageDeploymentService();
        _selectedLanguageSlot = PackageDeploymentService.GetLanguageSlot(_deploymentService.LoadPreferences().SelectedLanguageCode);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        PrepareLegacyPackageCommand = new AsyncRelayCommand(PrepareLegacyPackageAsync, CanVerifyCacheDownload);
        CancelOperationCommand = new RelayCommand(CancelActiveOperation, () => IsBusy);
        ApplyPatchCommand = new AsyncRelayCommand(OneClickApplyPatchAsync, CanApplyPatch);
        RestoreOriginalCommand = new AsyncRelayCommand(RestoreOriginalAsync, CanRestoreOriginal);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand PrepareLegacyPackageCommand { get; }
    public RelayCommand CancelOperationCommand { get; }
    public AsyncRelayCommand ApplyPatchCommand { get; }
    public AsyncRelayCommand RestoreOriginalCommand { get; }
    public Func<string, string, string, bool>? ConfirmAction { get; set; }

    public string AppVersion => "v0.9.1-beta";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
                PrepareLegacyPackageCommand.RaiseCanExecuteChanged();
                CancelOperationCommand.RaiseCanExecuteChanged();
                ApplyPatchCommand.RaiseCanExecuteChanged();
                RestoreOriginalCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public IReadOnlyList<LanguageSlotOption> LanguageSlots => PackageDeploymentService.SupportedLanguageSlots;

    public LanguageSlotOption SelectedLanguageSlot
    {
        get => _selectedLanguageSlot;
        set
        {
            if (value is not null && SetField(ref _selectedLanguageSlot, value))
            {
                _deploymentService.SavePreferences(new UserPreferences { SelectedLanguageCode = value.Code });
                _preparedPreview = null;
                ApplyPatchCommand.RaiseCanExecuteChanged();
                UpdateStatusForSlotSelection();
            }
        }
    }

    public string LanguageGuideText
    {
        get => _languageGuideText;
        private set => SetField(ref _languageGuideText, value);
    }

    public bool ShowLanguageGuide
    {
        get => _showLanguageGuide;
        private set => SetField(ref _showLanguageGuide, value);
    }

    public bool ShowExitButton
    {
        get => _showExitButton;
        private set => SetField(ref _showExitButton, value);
    }

    public string RestoreTooltip
    {
        get => _restoreTooltip;
        private set => SetField(ref _restoreTooltip, value);
    }

    public string PrimaryActionLabel
    {
        get => _primaryActionLabel;
        private set => SetField(ref _primaryActionLabel, value);
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        private set => SetField(ref _isDownloading, value);
    }

    public string ServicePlatform
    {
        get => _servicePlatform;
        private set => SetField(ref _servicePlatform, value);
    }

    public string InstallDirectory
    {
        get => _installDirectory;
        private set => SetField(ref _installDirectory, value);
    }

    public string LocalizationVersion
    {
        get => _localizationVersion;
        private set => SetField(ref _localizationVersion, value);
    }

    public string PatchReadiness
    {
        get => _patchReadiness;
        private set => SetField(ref _patchReadiness, value);
    }

    public string KoreanSourceStatus
    {
        get => _koreanSourceStatus;
        private set => SetField(ref _koreanSourceStatus, value);
    }

    public string StatusBarMessage
    {
        get => _statusBarMessage;
        private set => SetField(ref _statusBarMessage, value);
    }

    public string LastCheckedText
    {
        get => _lastCheckedText;
        private set => SetField(ref _lastCheckedText, value);
    }

    public string ErrorSummary
    {
        get => _errorSummary;
        private set => SetField(ref _errorSummary, value);
    }

    public bool HasErrors
    {
        get => _hasErrors;
        private set => SetField(ref _hasErrors, value);
    }

    public string DiagnosticLog
    {
        get => _diagnosticLog;
        private set => SetField(ref _diagnosticLog, value);
    }

    private bool CanVerifyCacheDownload() =>
        !IsBusy && _lastCatalog is { Availability: RepositoryAvailabilityState.Accessible };

    private bool CanApplyPatch()
    {
        if (IsBusy || _lastWorkflow is null) return false;
        if (_lastWorkflow.ClientEvaluation.ClientState is PatchClientState.ClientNotDetected or
            PatchClientState.InspectionFailedOrInconclusive or
            PatchClientState.CorruptedOrUnsupportedState)
        {
            return false;
        }
        if (_installedEval is { Health: InstalledPatchHealth.InstalledAndIntact, Record: not null } &&
            string.Equals(_installedEval.Record.DestinationLanguage, SelectedLanguageSlot.Code, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return _preparedPreview is { IsEligible: true } ||
               _lastCatalog is { Availability: RepositoryAvailabilityState.Accessible };
    }

    private bool CanRestoreOriginal() =>
        !IsBusy &&
        _lastWorkflow is not null &&
        _deploymentService.HasEligibleRestore(
            _lastWorkflow.ClientEvaluation.InspectionReport,
            _lastBackupId ?? _installedEval?.Record?.BackupId);

    private void UpdateStatusForSlotSelection()
    {
        if (_installedEval is { Health: InstalledPatchHealth.InstalledAndIntact, Record: not null })
        {
            bool sameSlot = string.Equals(
                _installedEval.Record.DestinationLanguage,
                SelectedLanguageSlot.Code,
                StringComparison.OrdinalIgnoreCase);

            ShowExitButton = sameSlot;
            PrimaryActionLabel = sameSlot ? "한글 패치 적용" : "대상 언어 변경";
            PatchReadiness = sameSlot
                ? "한글 패치 설치됨 (정상)"
                : $"대상 언어 변경 ({_installedEval.Record.DestinationLanguage.ToUpperInvariant()} → {SelectedLanguageSlot.Code.ToUpperInvariant()})";
        }
        else
        {
            PrimaryActionLabel = "한글 패치 적용";
        }
    }

    private async Task OneClickApplyPatchAsync()
    {
        if (_lastWorkflow is null) return;

        bool needsSlotSwitchRestore =
            _installedEval?.Record is not null &&
            !string.Equals(_installedEval.Record.DestinationLanguage, SelectedLanguageSlot.Code, StringComparison.OrdinalIgnoreCase) &&
            _deploymentService.HasEligibleRestore(_lastWorkflow.ClientEvaluation.InspectionReport, _lastBackupId ?? _installedEval.Record.BackupId);

        string enWarning = SelectedLanguageSlot.Code == "en"
            ? "\n주의: 영어(EN) 슬롯을 선택하면 원본 영어 파일이 백업된 뒤 대체됩니다."
            : "\n영어 원본(languagedata_en.loc)은 보존됩니다.";

        string switchNote = needsSlotSwitchRestore
            ? $"\n기존에 설치된 {_installedEval!.Record!.DestinationLanguage.ToUpperInvariant()} 슬롯을 먼저 원본으로 복원한 뒤 {SelectedLanguageSlot.Code.ToUpperInvariant()} 슬롯에 설치합니다."
            : "";

        string prompt =
            $"한글 패치를 [{SelectedLanguageSlot.DisplayName}] 슬롯에 적용하시겠습니까?{switchNote}{enWarning}\n\n적용 전 원본 파일이 자동 백업됩니다.";

        string confirmTitle = needsSlotSwitchRestore ? "대상 언어 변경" : "한글 패치 적용";
        string confirmLabel = needsSlotSwitchRestore ? "언어 변경" : "패치 적용";
        if (ConfirmAction is not null && !ConfirmAction(confirmTitle, prompt, confirmLabel))
        {
            return;
        }

        // If switching slots, safely restore the previously patched slot first.
        if (needsSlotSwitchRestore)
        {
            IsBusy = true;
            StatusBarMessage = $"기존 {_installedEval!.Record!.DestinationLanguage.ToUpperInvariant()} 슬롯 원본 복원 중...";
            try
            {
                var restoreRes = await _deploymentService.RestoreAsync(
                    _lastWorkflow.ClientEvaluation.InspectionReport,
                    _lastBackupId ?? _installedEval.Record.BackupId);
                if (!restoreRes.Succeeded)
                {
                    HasErrors = true;
                    ErrorSummary = $"슬롯 전환 전 기존 백업 복원 실패: {restoreRes.Message}";
                    StatusBarMessage = "슬롯 전환 중단";
                    return;
                }
                _deploymentService.ClearInstalledPatchRecord();
                _lastBackupId = null;
            }
            finally
            {
                IsBusy = false;
            }
        }

        // Prepare package automatically (reusing verified cache) for the selected language slot.
        if (_preparedPreview is not { IsEligible: true })
        {
            if (_lastCatalog is null) return;
            await PrepareLegacyPackageAsync();
            if (_preparedPreview is not { IsEligible: true }) return;
        }

        IsBusy = true;
        StatusBarMessage = "재검증, 백업 생성 및 트랜잭션 패치 적용 중...";
        try
        {
            var inspector = new InspectorService(new WindowsRegistrySteamPathProvider());
            var result = await _deploymentService.ApplyPreparedDeploymentAsync(_preparedPreview, inspector);
            if (result.Succeeded)
            {
                _lastBackupId = result.BackupId;
                var rec = new InstalledPatchRecord
                {
                    PackageRevisionSha = _lastCatalog?.RevisionSha ?? "manual",
                    InstallationIdentity = _preparedPreview.InstallationIdentity,
                    SourceVersion = _preparedPreview.SourceVersion,
                    DestinationLanguage = SelectedLanguageSlot.Code,
                    PreviousResourceIniRes = _lastWorkflow.ClientEvaluation.InspectionReport.ResourceIniRes,
                    AppliedResourceIniRes = SelectedLanguageSlot.ResourceIniRes,
                    BackupId = result.BackupId ?? string.Empty,
                    InstalledAtUtc = DateTimeOffset.UtcNow,
                    InstalledFileHashes = _preparedPreview.Files.ToDictionary(
                        f => f.TargetRelativePath, f => f.Sha256, StringComparer.OrdinalIgnoreCase)
                };
                _deploymentService.SaveInstalledPatchRecord(rec);
                _preparedPreview = null;
                DiagnosticLog = DiagnosticLog + Environment.NewLine + $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {result.Message}";
                await RefreshAsync();
                ShowExitButton = true;
                StatusBarMessage = "한글 패치가 완료되었습니다.";
            }
            else
            {
                HasErrors = true;
                ErrorSummary = result.Message;
                StatusBarMessage = "패치 적용 실패";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RestoreOriginalAsync()
    {
        if (_lastWorkflow is null) return;
        if (ConfirmAction is not null &&
            !ConfirmAction("원본 파일 복원", "백업된 원본 로컬라이제이션 파일로 복원하시겠습니까?", "원본 복원"))
        {
            return;
        }

        IsBusy = true;
        StatusBarMessage = "원본 파일 복원 중...";
        try
        {
            var result = await _deploymentService.RestoreAsync(
                _lastWorkflow.ClientEvaluation.InspectionReport,
                _lastBackupId ?? _installedEval?.Record?.BackupId);
            if (result.Succeeded)
            {
                _deploymentService.ClearInstalledPatchRecord();
                _lastBackupId = null;
                ShowExitButton = false;
                DiagnosticLog = DiagnosticLog + Environment.NewLine + $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {result.Message}";
                await RefreshAsync();
                StatusBarMessage = "원본 파일 복원이 완료되었습니다.";
            }
            else
            {
                HasErrors = true;
                ErrorSummary = result.Message;
                StatusBarMessage = "복원 실패";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void CancelActiveOperation()
    {
        _activeCts?.Cancel();
    }

    public async Task RefreshAsync()
    {
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        IsBusy = true;
        StatusBarMessage = "클라이언트 및 원격 저장소 상태를 확인하는 중...";
        HasErrors = false;
        ErrorSummary = string.Empty;

        try
        {
            DesktopWorkflowSnapshot snap = await _adapter.InspectAndDiscoverAsync(_activeCts.Token);
            _lastWorkflow = snap;
            _lastCatalog = snap.RepositoryCatalog;
            ApplyWorkflowSnapshot(snap);
        }
        catch (OperationCanceledException)
        {
            StatusBarMessage = "작업이 취소되었습니다.";
        }
        catch (Exception ex)
        {
            HasErrors = true;
            ErrorSummary = $"검사 중 예외가 발생했습니다: {ex.Message}";
            PatchReadiness = "검사 오류";
            StatusBarMessage = "검사 오류 발생";
            DiagnosticLog = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Unhandled exception:\n{ex}";
        }
        finally
        {
            LastCheckedText = $"최근 확인: {DateTime.Now:HH:mm:ss}";
            IsBusy = false;
        }
    }

    private async Task PrepareLegacyPackageAsync()
    {
        if (_lastCatalog is null || _lastWorkflow is null) return;

        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        IsBusy = true;
        IsDownloading = true;
        StatusBarMessage = "레거시 패키지 다운로드, Git Blob 검증 및 LOC 구조 검증 중...";
        HasErrors = false;
        ErrorSummary = string.Empty;

        try
        {
            var (acq, preview) = await _adapter.PrepareLegacyPackageAsync(
                _deploymentService,
                _lastCatalog,
                _lastWorkflow.ClientEvaluation,
                SelectedLanguageSlot.Code,
                _activeCts.Token);

            DiagnosticLog = DiagnosticLog + Environment.NewLine + Environment.NewLine + acq.FormatDiagnostics();

            if (preview is { IsEligible: true })
            {
                _preparedPreview = preview;
                long totalBytes = preview.Files.Sum(f => f.SizeBytes);
                PatchReadiness = $"레거시 패키지 준비 완료 ({preview.Files.Count}개 파일 · {totalBytes / (1024.0 * 1024.0):F1} MiB · 런타임 호환성 미검증)";
                StatusBarMessage = "레거시 패키지 준비 완료 · 적용 버튼으로 설치 가능";
            }
            else
            {
                HasErrors = true;
                var errs = acq.Errors.Concat(preview?.Reasons ?? []);
                ErrorSummary = string.Join(Environment.NewLine, errs);
                PatchReadiness = "레거시 패키지 준비 실패";
                StatusBarMessage = "패키지 준비 실패";
            }
        }
        catch (OperationCanceledException)
        {
            StatusBarMessage = "패키지 준비가 취소되었습니다.";
        }
        catch (Exception ex)
        {
            HasErrors = true;
            ErrorSummary = $"패키지 준비 중 오류: {ex.Message}";
            StatusBarMessage = "패키지 준비 오류";
        }
        finally
        {
            IsDownloading = false;
            IsBusy = false;
        }
    }

    private async Task VerifyCacheDownloadAsync()
    {
        if (_lastCatalog is null) return;

        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        IsBusy = true;
        IsDownloading = true;
        StatusBarMessage = "허용된 메타데이터를 캐시로 다운로드 및 검증하는 중...";

        try
        {
            LegacyAcquisitionResult acq = await _adapter.AcquirePermittedMetadataAsync(_lastCatalog, _activeCts.Token);
            if (acq.AcquisitionStatus == AcquisitionStageStatus.Succeeded)
            {
                StatusBarMessage = "메타데이터 다운로드 및 무결성 검증 완료 (게임 호환성 미검증)";
            }
            else
            {
                HasErrors = true;
                ErrorSummary = string.Join(Environment.NewLine, acq.Errors);
                StatusBarMessage = "다운로드 또는 검증 실패";
            }

            DiagnosticLog = DiagnosticLog + Environment.NewLine + Environment.NewLine + acq.FormatDiagnostics();
        }
        catch (OperationCanceledException)
        {
            StatusBarMessage = "다운로드가 취소되었습니다.";
        }
        catch (Exception ex)
        {
            HasErrors = true;
            ErrorSummary = $"다운로드 중 오류: {ex.Message}";
            StatusBarMessage = "다운로드 오류";
        }
        finally
        {
            IsDownloading = false;
            IsBusy = false;
        }
    }

    private void ApplyWorkflowSnapshot(DesktopWorkflowSnapshot snap)
    {
        PatchEvaluationResult evaluation = snap.ClientEvaluation;
        LegacyCatalogReport catalog = snap.RepositoryCatalog;
        ClientInspectionReport report = evaluation.InspectionReport;

        if (report.Manifest is not null)
        {
            string regionLabel = string.Equals(report.Region, "NA", StringComparison.OrdinalIgnoreCase)
                ? "북미"
                : (string.IsNullOrWhiteSpace(report.Region) ? "알 수 없음" : report.Region);
            ServicePlatform = $"{regionLabel} Steam";
        }
        else
        {
            ServicePlatform = "클라이언트를 찾을 수 없음";
        }

        InstallDirectory = !string.IsNullOrWhiteSpace(report.GameDirectory)
            ? report.GameDirectory
            : "감지되지 않음";

        LocalizationVersion = report.AdsVersion.HasValue
            ? $"v{report.AdsVersion}"
            : "확인 불가";

        KoreanSourceStatus = catalog.Availability switch
        {
            RepositoryAvailabilityState.Accessible =>
                $"저장소 연결됨 ({(catalog.DataAge == DataAgeState.Historical ? "과거 데이터" : "최신")} · {catalog.LastCommitDateUtc?.ToString("yyyy-MM-dd") ?? "날짜 미상"} · 호환성 미검증)",
            RepositoryAvailabilityState.NotFound => "저장소를 찾을 수 없음 (404)",
            _ => "저장소 연결 불가"
        };

        _installedEval = _deploymentService.EvaluateInstalledPatch(report);
        if (_installedEval.Record is not null && string.IsNullOrWhiteSpace(_lastBackupId))
        {
            _lastBackupId = _installedEval.Record.BackupId;
        }

        var (showGuide, guideMsg) = BdoKoreanPatcher.BackupRecovery.ResourceIniEditor.EvaluateLanguageGuidance(
            _installedEval.Health == InstalledPatchHealth.InstalledAndIntact,
            _installedEval.Record?.DestinationLanguage,
            report.ResourceIniRes);

        ShowLanguageGuide = showGuide;
        LanguageGuideText = guideMsg;

        ShowExitButton =
            _installedEval.Health == InstalledPatchHealth.InstalledAndIntact &&
            _installedEval.Record is not null &&
            string.Equals(_installedEval.Record.DestinationLanguage, SelectedLanguageSlot.Code, StringComparison.OrdinalIgnoreCase);

        bool hasEligibleRestore = _deploymentService.HasEligibleRestore(
            report, _lastBackupId ?? _installedEval.Record?.BackupId);
        RestoreTooltip = hasEligibleRestore
            ? "백업된 원본 파일로 복원합니다."
            : "현재 클라이언트 버전과 일치하는 유효한 원본 백업이 없습니다.";
        PrimaryActionLabel =
            _installedEval.Health == InstalledPatchHealth.InstalledAndIntact &&
            _installedEval.Record is not null &&
            !string.Equals(_installedEval.Record.DestinationLanguage, SelectedLanguageSlot.Code, StringComparison.OrdinalIgnoreCase)
                ? "대상 언어 변경"
                : "한글 패치 적용";

        PatchReadiness = _installedEval.Health switch
        {
            InstalledPatchHealth.InstalledAndIntact => "한글 패치 설치됨 (정상)",
            InstalledPatchHealth.GameUpdatedNeedsReapply => "게임 업데이트 감지됨 (패치 재적용 필요)",
            InstalledPatchHealth.OverwrittenOrMissingFiles => "패치 파일 변경/복원 감지됨 (재적용 가능)",
            _ => evaluation.ClientState switch
            {
                PatchClientState.ClientNotDetected => "클라이언트를 찾을 수 없음",
                PatchClientState.InspectionFailedOrInconclusive => "검사 실패 또는 업데이트 진행 중",
                PatchClientState.CorruptedOrUnsupportedState => "저장된 상태 파일 복구 필요",
                _ => "미설치 (원클릭 적용 가능)"
            }
        };

        var errors = new List<string>(report.Errors);
        if (evaluation.CurrentSnapshot is { IsConsistent: false })
        {
            foreach (string w in evaluation.CurrentSnapshot.ConsistencyWarnings)
            {
                if (!errors.Contains(w)) errors.Add(w);
            }
        }
        if (!string.IsNullOrWhiteSpace(evaluation.PersistentStateMessage))
        {
            errors.Add(evaluation.PersistentStateMessage);
        }
        if (catalog.Availability != RepositoryAvailabilityState.Accessible && !string.IsNullOrWhiteSpace(catalog.ErrorMessage))
        {
            errors.Add($"저장소 검사 오류: {catalog.ErrorMessage}");
        }

        HasErrors = errors.Count > 0;
        ErrorSummary = HasErrors ? string.Join(Environment.NewLine, errors) : string.Empty;

        StatusBarMessage = evaluation.ClientState switch
        {
            PatchClientState.ClientNotDetected => "클라이언트 미감지",
            PatchClientState.InspectionFailedOrInconclusive => "검사 불완전",
            PatchClientState.CorruptedOrUnsupportedState => "상태 파일 오류",
            PatchClientState.ReferenceLocalizationChanged => "원본 언어 변경 감지됨",
            PatchClientState.CandidateDestinationChanged => "대상 언어 변경 감지됨",
            PatchClientState.GameBuildChangedWithoutLocContentChange => "게임 빌드 변경됨",
            _ => report.Warnings.Count > 0
                ? $"클라이언트 감지됨 · 경고 {report.Warnings.Count}건"
                : "클라이언트 및 저장소 확인 완료"
        };

        DiagnosticLog = FormatDiagnostics(report, evaluation, catalog, _installedEval);
    }

    private static string FormatDiagnostics(
        ClientInspectionReport report,
        PatchEvaluationResult evaluation,
        LegacyCatalogReport catalog,
        InstalledPatchEvaluation? installedEval)
    {
        string inGameLang = string.IsNullOrWhiteSpace(report.ResourceIniRes)
            ? "Unknown"
            : report.ResourceIniRes.Trim().Trim('_').ToUpperInvariant();

        var sb = new StringBuilder();
        sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Read-Only Client Inspection & State Evaluation");
        sb.AppendLine($"Evaluated State     : {evaluation.ClientState}");
        sb.AppendLine($"Patch Integrity     : {installedEval?.Health.ToString() ?? "NotInstalled"}");
        sb.AppendLine($"Runtime Compat      : Verified by user on NA Steam (Legacy DE slot)");
        sb.AppendLine($"Repo Availability   : {catalog.Availability} ({catalog.DataAge})");
        sb.AppendLine($"State Load Status   : {evaluation.PersistentStateLoadStatus}");
        sb.AppendLine($"Steam Path          : {report.SteamPath ?? "<not found>"}");
        sb.AppendLine($"Steam Library       : {report.LibraryPath ?? "<not found>"}");
        sb.AppendLine($"Game Directory      : {report.GameDirectory ?? "<not found>"}");

        if (report.Manifest is not null)
        {
            sb.AppendLine($"Steam App ID        : {report.Manifest.AppId} ({report.Manifest.Name})");
            sb.AppendLine($"Steam Build ID      : {report.Manifest.BuildId}");
            sb.AppendLine($"Steam Language      : {report.Manifest.UserLanguage ?? "<unspecified>"}");
        }

        sb.AppendLine($"Launcher Language   : {report.LanTxt ?? "<missing>"} (Lan.txt)");
        sb.AppendLine($"In-Game Language    : {inGameLang} (Resource.ini RES={report.ResourceIniRes ?? "<missing>"})");
        sb.AppendLine($"ads_version         : {report.AdsVersion?.ToString() ?? "<missing>"}");
        sb.AppendLine($"region              : {report.Region ?? "<missing>"}");
        sb.AppendLine();
        sb.AppendLine(catalog.FormatDiagnostics());
        return sb.ToString();
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}
