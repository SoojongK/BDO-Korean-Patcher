namespace BdoKoreanPatcher.ClientInspector;

public static class GameMetadataReader
{
    public static void PopulateGameMetadata(string gameDirectory, ClientInspectionReport report)
    {
        if (!Directory.Exists(gameDirectory))
        {
            report.Errors.Add($"Installed game directory does not exist: {gameDirectory}");
            return;
        }

        ReadAdsVersion(gameDirectory, report);
        ReadAdsFiles(gameDirectory, report);
        ReadRegionAndLanguageMetadata(gameDirectory, report);
        ValidateMetadataConsistency(report);
    }

    private static void ReadAdsVersion(string gameDir, ClientInspectionReport report)
    {
        string path = Path.Combine(gameDir, "ads_version");
        if (!File.Exists(path))
        {
            report.Errors.Add($"Missing localization version file: {path}");
            return;
        }

        string text = File.ReadAllText(path).Trim();
        if (int.TryParse(text, out int ver))
        {
            report.AdsVersion = ver;
        }
        else
        {
            report.Errors.Add($"Invalid integer in ads_version: '{text}'.");
        }
    }

    private static void ReadAdsFiles(string gameDir, ClientInspectionReport report)
    {
        string adsFilesPath = Path.Combine(gameDir, "ads_files");
        string adsDir = Path.Combine(gameDir, "ads");

        if (!Directory.Exists(adsDir))
        {
            report.Errors.Add($"Missing 'ads' localization directory: {adsDir}");
        }

        var indexedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!File.Exists(adsFilesPath))
        {
            report.Errors.Add($"Missing localization index file: {adsFilesPath}");
        }
        else
        {
            foreach (string rawLine in File.ReadAllLines(adsFilesPath))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line)) continue;

                string[] parts = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                {
                    parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                }

                if (parts.Length != 2 || !int.TryParse(parts[1], out int fileVer))
                {
                    report.Warnings.Add($"Unrecognized entry in ads_files: '{line}'.");
                    continue;
                }

                string filename = parts[0].Trim();
                if (!indexedNames.Add(filename))
                {
                    report.Errors.Add($"Duplicate localization entry in ads_files: '{filename}'.");
                    continue;
                }

                string fullLocPath = Path.Combine(adsDir, filename);
                bool exists = File.Exists(fullLocPath);
                long? size = exists ? new FileInfo(fullLocPath).Length : null;

                if (!exists)
                {
                    report.Errors.Add($"Localization file listed in ads_files is missing on disk: ads\\{filename}");
                }

                report.LocalizationFiles.Add(new LocalizationFileReport(filename, fileVer, exists, size));
            }
        }

        // Check for .loc files present in ads\ that are not listed in ads_files
        if (Directory.Exists(adsDir))
        {
            foreach (string filePath in Directory.GetFiles(adsDir, "*.loc"))
            {
                string name = Path.GetFileName(filePath);
                if (!indexedNames.Contains(name))
                {
                    long size = new FileInfo(filePath).Length;
                    report.Warnings.Add($"Unindexed .loc file found in ads\\: {name} ({size:N0} bytes).");
                    report.LocalizationFiles.Add(new LocalizationFileReport(name, null, true, size));
                }
            }
        }
    }

    private static void ReadRegionAndLanguageMetadata(string gameDir, ClientInspectionReport report)
    {
        string regionPath = Path.Combine(gameDir, "region");
        if (File.Exists(regionPath))
        {
            report.Region = File.ReadAllText(regionPath).Trim();
        }
        else
        {
            report.Warnings.Add($"Missing region metadata file: {regionPath}");
        }

        string lanPath = Path.Combine(gameDir, "Lan.txt");
        if (File.Exists(lanPath))
        {
            report.LanTxt = File.ReadAllText(lanPath).Trim();
        }
        else
        {
            report.Warnings.Add($"Missing language metadata file: {lanPath}");
        }

        string resourceIniPath = Path.Combine(gameDir, "Resource.ini");
        if (File.Exists(resourceIniPath))
        {
            var ini = ParseSimpleIni(File.ReadAllText(resourceIniPath));
            report.ResourceIniRes = GetIniValue(ini, "SERVICE", "RES");
        }
        else
        {
            report.Warnings.Add($"Missing Resource.ini: {resourceIniPath}");
        }

        string serviceIniPath = Path.Combine(gameDir, "service.ini");
        if (File.Exists(serviceIniPath))
        {
            var ini = ParseSimpleIni(File.ReadAllText(serviceIniPath));
            report.ServiceIniType = GetIniValue(ini, "SERVICE", "TYPE");
            report.ServiceIniRes = GetIniValue(ini, "SERVICE", "RES");
        }
        else
        {
            report.Warnings.Add($"Missing service.ini: {serviceIniPath}");
        }
    }

    private static void ValidateMetadataConsistency(ClientInspectionReport report)
    {
        if (!string.IsNullOrWhiteSpace(report.Region) &&
            !string.IsNullOrWhiteSpace(report.ServiceIniType) &&
            !string.Equals(report.Region, report.ServiceIniType, StringComparison.OrdinalIgnoreCase))
        {
            report.Warnings.Add(
                $"Region mismatch: 'region' is '{report.Region}' but service.ini [SERVICE] TYPE is '{report.ServiceIniType}'.");
        }

        string? normalizedResIni = NormalizeResCode(report.ResourceIniRes);
        string? normalizedSvcRes = NormalizeResCode(report.ServiceIniRes);

        if (!string.IsNullOrWhiteSpace(report.LanTxt) &&
            !string.IsNullOrWhiteSpace(normalizedResIni) &&
            !string.Equals(report.LanTxt, normalizedResIni, StringComparison.OrdinalIgnoreCase))
        {
            report.Warnings.Add(
                $"Language mismatch: Lan.txt is '{report.LanTxt}' but Resource.ini RES is '{report.ResourceIniRes}'.");
        }

        if (!string.IsNullOrWhiteSpace(normalizedResIni) &&
            !string.IsNullOrWhiteSpace(normalizedSvcRes) &&
            !string.Equals(normalizedResIni, normalizedSvcRes, StringComparison.OrdinalIgnoreCase))
        {
            report.Warnings.Add(
                $"Resource mismatch: Resource.ini RES is '{report.ResourceIniRes}' but service.ini RES is '{report.ServiceIniRes}'.");
        }
    }

    private static string? NormalizeResCode(string? res) =>
        string.IsNullOrWhiteSpace(res) ? null : res.Trim().Trim('_');

    private static Dictionary<string, Dictionary<string, string>> ParseSimpleIni(string content)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        string currentSection = string.Empty;

        foreach (string rawLine in content.Split('\n'))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith(';') || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                currentSection = line[1..^1].Trim();
                if (!result.ContainsKey(currentSection))
                {
                    result[currentSection] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq > 0)
            {
                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim();
                if (!result.ContainsKey(currentSection))
                {
                    result[currentSection] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                result[currentSection][key] = val;
            }
        }

        return result;
    }

    private static string? GetIniValue(
        Dictionary<string, Dictionary<string, string>> ini,
        string section,
        string key) =>
        ini.TryGetValue(section, out var sec) && sec.TryGetValue(key, out var val) ? val : null;
}
