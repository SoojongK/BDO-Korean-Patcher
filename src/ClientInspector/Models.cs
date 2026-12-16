namespace BdoKoreanPatcher.ClientInspector;

public sealed record SteamAppManifest(
    string AppId,
    string Name,
    string InstallDir,
    string BuildId,
    long? SizeOnDisk,
    string? UserLanguage);

public sealed record LocalizationFileReport(
    string Filename,
    int? Version,
    bool ExistsOnDisk,
    long? SizeBytes);

public sealed class ClientInspectionReport
{
    public string? SteamPath { get; set; }
    public string? LibraryPath { get; set; }
    public string? GameDirectory { get; set; }
    public SteamAppManifest? Manifest { get; set; }
    public int? AdsVersion { get; set; }
    public string? Region { get; set; }
    public string? LanTxt { get; set; }
    public string? ResourceIniRes { get; set; }
    public string? ServiceIniType { get; set; }
    public string? ServiceIniRes { get; set; }
    public List<LocalizationFileReport> LocalizationFiles { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Errors { get; } = [];

    public bool HasErrors => Errors.Count > 0;
}
