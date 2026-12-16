namespace BdoKoreanPatcher.ClientInspector;

public enum PatchClientState
{
    ClientNotDetected,
    InspectionFailedOrInconclusive,
    CorruptedOrUnsupportedState,
    NeverValidated,
    ValidatedStateUnchanged,
    InstallationIdentityChanged,
    RegionChanged,
    ReferenceLocalizationChanged,
    CandidateDestinationChanged,
    UnrelatedLocalizationChanged,
    LanguageSettingChanged,
    GameBuildChangedWithoutLocContentChange,
    MetadataOnlyChanged,
    UnclassifiedChange
}

public sealed class PatchEvaluationResult
{
    public PatchClientState ClientState { get; init; }
    public bool IsKoreanDataSourceAvailable { get; init; }
    public ClientInspectionReport InspectionReport { get; init; } = new();
    public ClientSnapshot? CurrentSnapshot { get; init; }
    public SnapshotComparisonResult? Comparison { get; init; }
    public SnapshotLoadStatus PersistentStateLoadStatus { get; init; }
    public string? PersistentStateMessage { get; init; }
}

/// <summary>
/// Lightweight read-only coordinator integrating InspectorService,
/// SnapshotBuilder, SnapshotComparer, and SnapshotStore.
/// Never promotes LastValidatedSnapshot during ordinary evaluation and never
/// interprets an unchanged snapshot as proof that a Korean patch is installed.
/// </summary>
public sealed class PatchStateCoordinator
{
    private readonly InspectorService _inspectorService;
    private readonly SnapshotStore _snapshotStore;
    private readonly Func<bool> _koreanDataSourceAvailableProvider;

    public PatchStateCoordinator(
        InspectorService inspectorService,
        SnapshotStore snapshotStore,
        bool koreanDataSourceAvailable = false)
        : this(inspectorService, snapshotStore, () => koreanDataSourceAvailable)
    {
    }

    public PatchStateCoordinator(
        InspectorService inspectorService,
        SnapshotStore snapshotStore,
        Func<bool> koreanDataSourceAvailableProvider)
    {
        _inspectorService = inspectorService;
        _snapshotStore = snapshotStore;
        _koreanDataSourceAvailableProvider = koreanDataSourceAvailableProvider
            ?? throw new ArgumentNullException(nameof(koreanDataSourceAvailableProvider));
    }

    public PatchEvaluationResult Evaluate(
        string appId = SteamDiscovery.BdoAppId,
        Action? onBeforeReverify = null)
    {
        bool krAvailable = _koreanDataSourceAvailableProvider();
        ClientInspectionReport report = _inspectorService.Inspect(appId);

        // 1. Client not detected (missing Steam, library, manifest, or game directory).
        if (string.IsNullOrWhiteSpace(report.SteamPath) ||
            string.IsNullOrWhiteSpace(report.LibraryPath) ||
            report.Manifest is null ||
            string.IsNullOrWhiteSpace(report.GameDirectory) ||
            !Directory.Exists(report.GameDirectory))
        {
            return new PatchEvaluationResult
            {
                ClientState = PatchClientState.ClientNotDetected,
                IsKoreanDataSourceAvailable = krAvailable,
                InspectionReport = report
            };
        }

        // 2. Capture snapshot with mid-inspection stability checks.
        ClientSnapshot current = SnapshotBuilder.Capture(_inspectorService, appId, onBeforeReverify);
        if (!current.IsConsistent)
        {
            return new PatchEvaluationResult
            {
                ClientState = PatchClientState.InspectionFailedOrInconclusive,
                IsKoreanDataSourceAvailable = krAvailable,
                InspectionReport = report,
                CurrentSnapshot = current
            };
        }

        // 3. Load persistent state (detect corrupted JSON or unsupported schema).
        var loadResult = _snapshotStore.LoadState();
        if (loadResult.Status is SnapshotLoadStatus.CorruptedRecovered or SnapshotLoadStatus.UnsupportedSchema)
        {
            return new PatchEvaluationResult
            {
                ClientState = PatchClientState.CorruptedOrUnsupportedState,
                IsKoreanDataSourceAvailable = krAvailable,
                InspectionReport = report,
                CurrentSnapshot = current,
                PersistentStateLoadStatus = loadResult.Status,
                PersistentStateMessage = loadResult.Message
            };
        }

        // 4. Record observation without ever promoting LastValidatedSnapshot.
        var (state, comparison) = _snapshotStore.RecordObservation(current, report.GameDirectory);

        if (state.LastValidatedSnapshot is null || comparison is null)
        {
            return new PatchEvaluationResult
            {
                ClientState = PatchClientState.NeverValidated,
                IsKoreanDataSourceAvailable = krAvailable,
                InspectionReport = report,
                CurrentSnapshot = current,
                PersistentStateLoadStatus = loadResult.Status
            };
        }

        if (comparison.IsInconclusive)
        {
            return new PatchEvaluationResult
            {
                ClientState = PatchClientState.InspectionFailedOrInconclusive,
                IsKoreanDataSourceAvailable = krAvailable,
                InspectionReport = report,
                CurrentSnapshot = current,
                Comparison = comparison,
                PersistentStateLoadStatus = loadResult.Status
            };
        }

        // 5. Classify comparison against LastValidatedSnapshot deterministically.
        PatchClientState classified = ClassifyComparison(comparison);

        return new PatchEvaluationResult
        {
            ClientState = classified,
            IsKoreanDataSourceAvailable = krAvailable,
            InspectionReport = report,
            CurrentSnapshot = current,
            Comparison = comparison,
            PersistentStateLoadStatus = loadResult.Status
        };
    }

    private static PatchClientState ClassifyComparison(SnapshotComparisonResult comparison)
    {
        if (!comparison.HasChanges)
        {
            return PatchClientState.ValidatedStateUnchanged;
        }

        if (comparison.Changes.Any(c => c.Kind == SnapshotChangeKind.InstallationIdentityChanged))
        {
            return PatchClientState.InstallationIdentityChanged;
        }

        if (comparison.Changes.Any(c => c.Kind == SnapshotChangeKind.RegionChanged))
        {
            return PatchClientState.RegionChanged;
        }

        if (comparison.ReferenceLocalizationChanged)
        {
            return PatchClientState.ReferenceLocalizationChanged;
        }

        if (comparison.ChangedCandidateDestinations.Count > 0)
        {
            return PatchClientState.CandidateDestinationChanged;
        }

        bool hasOtherLocChange = comparison.Changes.Any(c => c.Role == LocalizationRole.Other);
        if (hasOtherLocChange)
        {
            return PatchClientState.UnrelatedLocalizationChanged;
        }

        bool hasBuildChange = comparison.Changes.Any(c => c.Kind == SnapshotChangeKind.SteamBuildChanged);
        bool hasLocContentChange = comparison.Changes.Any(c =>
            c.Kind is SnapshotChangeKind.FileContentChanged or
                      SnapshotChangeKind.FileAdded or
                      SnapshotChangeKind.FileRemoved or
                      SnapshotChangeKind.FileMissing);

        if (hasBuildChange && !hasLocContentChange)
        {
            return PatchClientState.GameBuildChangedWithoutLocContentChange;
        }

        if (comparison.Changes.Any(c => c.Kind == SnapshotChangeKind.LanguageSettingChanged))
        {
            return PatchClientState.LanguageSettingChanged;
        }

        if (comparison.Changes.Any(c => c.Kind == SnapshotChangeKind.AdsVersionChanged))
        {
            return PatchClientState.MetadataOnlyChanged;
        }

        return PatchClientState.UnclassifiedChange;
    }
}
