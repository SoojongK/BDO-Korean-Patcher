namespace BdoKoreanPatcher.ClientInspector;

public sealed class InspectorService
{
    private readonly ISteamPathProvider _steamPathProvider;

    public InspectorService(ISteamPathProvider steamPathProvider)
    {
        _steamPathProvider = steamPathProvider;
    }

    public ClientInspectionReport Inspect(string appId = SteamDiscovery.BdoAppId)
    {
        var report = new ClientInspectionReport();

        string? steamPath = _steamPathProvider.GetSteamInstallPath();
        if (string.IsNullOrWhiteSpace(steamPath))
        {
            report.Errors.Add("Steam installation path could not be discovered from the Windows Registry.");
            return report;
        }

        report.SteamPath = steamPath;

        string? libraryPath = SteamDiscovery.FindLibraryForApp(steamPath, appId, report.Errors);
        if (string.IsNullOrWhiteSpace(libraryPath))
        {
            return report;
        }

        report.LibraryPath = libraryPath;

        SteamAppManifest? manifest = SteamDiscovery.ReadAppManifest(libraryPath, appId, report.Errors);
        if (manifest is null)
        {
            return report;
        }

        report.Manifest = manifest;

        string gameDir = Path.Combine(libraryPath, "steamapps", "common", manifest.InstallDir);
        report.GameDirectory = gameDir;

        GameMetadataReader.PopulateGameMetadata(gameDir, report);
        return report;
    }
}
