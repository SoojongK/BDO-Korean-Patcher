using Microsoft.Win32;

namespace BdoKoreanPatcher.ClientInspector;

public interface ISteamPathProvider
{
    string? GetSteamInstallPath();
}

public sealed class WindowsRegistrySteamPathProvider : ISteamPathProvider
{
    public string? GetSteamInstallPath()
    {
        // 1. HKCU\Software\Valve\Steam -> SteamPath
        using (var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
        {
            if (hkcu?.GetValue("SteamPath") is string path && !string.IsNullOrWhiteSpace(path))
            {
                return NormalizePath(path);
            }
        }

        // 2. HKLM\SOFTWARE\WOW6432Node\Valve\Steam -> InstallPath
        using (var hklmWow = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam"))
        {
            if (hklmWow?.GetValue("InstallPath") is string path && !string.IsNullOrWhiteSpace(path))
            {
                return NormalizePath(path);
            }
        }

        // 3. HKLM\SOFTWARE\Valve\Steam -> InstallPath
        using (var hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam"))
        {
            if (hklm?.GetValue("InstallPath") is string path && !string.IsNullOrWhiteSpace(path))
            {
                return NormalizePath(path);
            }
        }

        return null;
    }

    private static string NormalizePath(string raw) =>
        raw.Replace('/', Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);
}

public static class SteamDiscovery
{
    public const string BdoAppId = "582660";

    public static string? FindLibraryForApp(string steamPath, string appId, List<string> errors)
    {
        string vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdfPath))
        {
            errors.Add($"Steam library configuration not found: {vdfPath}");
            return null;
        }

        VdfParser.VdfObject root;
        try
        {
            root = VdfParser.Parse(File.ReadAllText(vdfPath));
        }
        catch (Exception ex)
        {
            errors.Add($"Failed to parse {vdfPath}: {ex.Message}");
            return null;
        }

        var libraries = root.GetObject("libraryfolders");
        if (libraries is null)
        {
            errors.Add($"Missing 'libraryfolders' root section in {vdfPath}.");
            return null;
        }

        foreach (var (_, value) in libraries)
        {
            if (value is not VdfParser.VdfObject entry)
            {
                continue;
            }

            var apps = entry.GetObject("apps");
            if (apps is not null && apps.ContainsKey(appId))
            {
                string? libPath = entry.GetString("path");
                if (string.IsNullOrWhiteSpace(libPath))
                {
                    errors.Add($"Library entry containing App ID {appId} has an empty 'path' in {vdfPath}.");
                    return null;
                }
                return libPath;
            }
        }

        errors.Add($"Steam App ID {appId} (Black Desert Online) was not found in any library listed in {vdfPath}.");
        return null;
    }

    public static SteamAppManifest? ReadAppManifest(string libraryPath, string appId, List<string> errors)
    {
        string acfPath = Path.Combine(libraryPath, "steamapps", $"appmanifest_{appId}.acf");
        if (!File.Exists(acfPath))
        {
            errors.Add($"Steam app manifest not found: {acfPath}");
            return null;
        }

        VdfParser.VdfObject root;
        try
        {
            root = VdfParser.Parse(File.ReadAllText(acfPath));
        }
        catch (Exception ex)
        {
            errors.Add($"Failed to parse {acfPath}: {ex.Message}");
            return null;
        }

        var appState = root.GetObject("AppState");
        if (appState is null)
        {
            errors.Add($"Missing 'AppState' root section in {acfPath}.");
            return null;
        }

        string? manifestAppId = appState.GetString("appid");
        string? name = appState.GetString("name");
        string? installDir = appState.GetString("installdir");
        string? buildId = appState.GetString("buildid");
        string? sizeStr = appState.GetString("SizeOnDisk");
        string? userLang = appState.GetObject("UserConfig")?.GetString("language");

        if (string.IsNullOrWhiteSpace(manifestAppId) || manifestAppId != appId)
        {
            errors.Add($"App manifest {acfPath} has mismatched or missing appid ('{manifestAppId ?? "<null>"}', expected '{appId}').");
        }

        if (string.IsNullOrWhiteSpace(installDir))
        {
            errors.Add($"App manifest {acfPath} is missing 'installdir'.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(buildId))
        {
            errors.Add($"App manifest {acfPath} is missing 'buildid'.");
        }

        long? sizeOnDisk = long.TryParse(sizeStr, out long parsedSize) ? parsedSize : null;

        return new SteamAppManifest(
            AppId: manifestAppId ?? appId,
            Name: name ?? string.Empty,
            InstallDir: installDir,
            BuildId: buildId ?? string.Empty,
            SizeOnDisk: sizeOnDisk,
            UserLanguage: userLang);
    }
}
