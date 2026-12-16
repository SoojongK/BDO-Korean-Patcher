using System.Net.Http;
using BdoKoreanPatcher.ClientInspector;
using BdoKoreanPatcher.DataProvider;

namespace BdoKoreanPatcher.Desktop.Services;

public sealed record DesktopWorkflowSnapshot(
    PatchEvaluationResult ClientEvaluation,
    LegacyCatalogReport RepositoryCatalog);

public interface IClientInspectionAdapter
{
    Task<DesktopWorkflowSnapshot> InspectAndDiscoverAsync(CancellationToken cancellationToken = default);

    Task<LegacyAcquisitionResult> AcquirePermittedMetadataAsync(
        LegacyCatalogReport catalog,
        CancellationToken cancellationToken = default);

    Task<(LegacyAcquisitionResult Acquisition, DeploymentPreview? Preview)> PrepareLegacyPackageAsync(
        PackageDeploymentService deploymentService,
        LegacyCatalogReport catalog,
        PatchEvaluationResult evaluation,
        string destinationLangCode = "de",
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Thin async adapter integrating PatchStateCoordinator, LegacyRepositoryCatalog,
/// and LegacyPackageAcquirer for Patcher.Desktop without duplicating logic.
/// </summary>
public sealed class ClientInspectionAdapter : IClientInspectionAdapter, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly GitHubProviderOptions _providerOptions;
    private readonly PatchStateCoordinator _coordinator;
    private readonly LegacyRepositoryCatalog _legacyCatalog;
    private readonly LegacyPackageAcquirer _legacyAcquirer;

    public ClientInspectionAdapter()
    {
        _httpClient = new HttpClient();
        _providerOptions = new GitHubProviderOptions();
        _legacyCatalog = new LegacyRepositoryCatalog(_httpClient, _providerOptions);
        _legacyAcquirer = new LegacyPackageAcquirer(_httpClient, _providerOptions);
        _coordinator = new PatchStateCoordinator(
            new InspectorService(new WindowsRegistrySteamPathProvider()),
            new SnapshotStore(),
            koreanDataSourceAvailable: false);
    }

    public async Task<DesktopWorkflowSnapshot> InspectAndDiscoverAsync(CancellationToken cancellationToken = default)
    {
        Task<PatchEvaluationResult> clientTask = Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _coordinator.Evaluate();
        }, cancellationToken);

        Task<LegacyCatalogReport> repoTask = _legacyCatalog.InspectAsync(
            AuthorizationState.Unverified,
            cancellationToken);

        await Task.WhenAll(clientTask, repoTask);
        return new DesktopWorkflowSnapshot(clientTask.Result, repoTask.Result);
    }

    public Task<LegacyAcquisitionResult> AcquirePermittedMetadataAsync(
        LegacyCatalogReport catalog,
        CancellationToken cancellationToken = default)
    {
        // Only acquire non-asset public metadata (Release/config.xml) until
        // compatibility and permitted use of game localization payloads are established.
        var permittedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Release/config.xml"
        };
        LegacyAcquisitionPlan plan = _legacyAcquirer.BuildPlan(catalog, permittedPaths);
        return _legacyAcquirer.AcquireAsync(plan, isPermittedByPolicy: true, cancellationToken);
    }

    public Task<(LegacyAcquisitionResult Acquisition, DeploymentPreview? Preview)> PrepareLegacyPackageAsync(
        PackageDeploymentService deploymentService,
        LegacyCatalogReport catalog,
        PatchEvaluationResult evaluation,
        string destinationLangCode = "de",
        CancellationToken cancellationToken = default) =>
        deploymentService.PrepareFromLegacyCatalogAsync(
            _legacyAcquirer,
            catalog,
            evaluation,
            isPermittedByPolicy: true,
            destinationLangCode: destinationLangCode,
            fontRepoPath: "Data/font/NanumSquareB.ttf",
            cancellationToken: cancellationToken);

    public void Dispose() => _httpClient.Dispose();
}
