using System.Security.Cryptography;

namespace BdoKoreanPatcher.ClientInspector;

/// <summary>
/// Builds a ClientSnapshot from a ClientInspectionReport, computing SHA-256
/// hashes for localization files and verifying metadata, installation identity,
/// region, and file stability before and after hashing.
/// </summary>
public static class SnapshotBuilder
{
    public static LocalizationRole ClassifyLanguageRole(string langCode) =>
        langCode.ToLowerInvariant() switch
        {
            "en" => LocalizationRole.Reference,
            "de" or "fr" => LocalizationRole.CandidateDestination,
            _ => LocalizationRole.Other
        };

    public static string ExtractLanguageCode(string filename)
    {
        string stem = Path.GetFileNameWithoutExtension(filename);
        const string prefix = "languagedata_";
        if (stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && stem.Length > prefix.Length)
        {
            return stem[prefix.Length..].ToLowerInvariant();
        }
        return stem.ToLowerInvariant();
    }

    public static ClientSnapshot Capture(
        InspectorService inspectorService,
        string appId = SteamDiscovery.BdoAppId,
        Action? onBeforeReverify = null)
    {
        ClientInspectionReport initial = inspectorService.Inspect(appId);
        var snapshot = new ClientSnapshot
        {
            GameDirectory = initial.GameDirectory,
            SteamBuildId = initial.Manifest?.BuildId ?? string.Empty,
            AdsVersion = initial.AdsVersion,
            Region = initial.Region,
            CurrentLanguage = initial.LanTxt ?? initial.Manifest?.UserLanguage,
            CapturedAtUtc = DateTimeOffset.UtcNow,
            IsConsistent = !initial.HasErrors
        };

        if (initial.HasErrors)
        {
            snapshot.ConsistencyWarnings.AddRange(initial.Errors);
        }

        if (string.IsNullOrWhiteSpace(initial.GameDirectory) || !Directory.Exists(initial.GameDirectory))
        {
            snapshot.IsConsistent = false;
            return snapshot;
        }

        string adsDir = Path.Combine(initial.GameDirectory, "ads");
        var fileMetaBefore = new Dictionary<string, (long Length, DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);

        foreach (LocalizationFileReport loc in initial.LocalizationFiles)
        {
            string langCode = ExtractLanguageCode(loc.Filename);
            LocalizationRole role = ClassifyLanguageRole(langCode);
            string fullPath = Path.Combine(adsDir, loc.Filename);

            if (File.Exists(fullPath))
            {
                try
                {
                    var infoBefore = new FileInfo(fullPath);
                    fileMetaBefore[loc.Filename] = (infoBefore.Length, infoBefore.LastWriteTimeUtc);
                    string hash = ComputeSha256(fullPath);
                    snapshot.LocalizationFiles.Add(new LocFileSnapshot(
                        LanguageCode: langCode,
                        Filename: loc.Filename,
                        Role: role,
                        Version: loc.Version,
                        Exists: true,
                        SizeBytes: infoBefore.Length,
                        Sha256: hash));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    snapshot.IsConsistent = false;
                    snapshot.ConsistencyWarnings.Add(
                        $"File access failure while hashing '{loc.Filename}': {ex.Message}");
                }
            }
            else
            {
                snapshot.LocalizationFiles.Add(new LocFileSnapshot(
                    LanguageCode: langCode,
                    Filename: loc.Filename,
                    Role: role,
                    Version: loc.Version,
                    Exists: false,
                    SizeBytes: null,
                    Sha256: null));
            }
        }

        onBeforeReverify?.Invoke();

        ClientInspectionReport after = inspectorService.Inspect(appId);
        VerifyStability(initial, after, adsDir, fileMetaBefore, snapshot);

        return snapshot;
    }

    private static void VerifyStability(
        ClientInspectionReport before,
        ClientInspectionReport after,
        string adsDir,
        Dictionary<string, (long Length, DateTime LastWriteUtc)> fileMetaBefore,
        ClientSnapshot snapshot)
    {
        if (after.HasErrors)
        {
            snapshot.IsConsistent = false;
            snapshot.ConsistencyWarnings.AddRange(after.Errors.Select(e => $"Post-hash inspection error: {e}"));
        }

        if (!string.Equals(before.GameDirectory, after.GameDirectory, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(before.SteamPath, after.SteamPath, StringComparison.OrdinalIgnoreCase))
        {
            snapshot.IsConsistent = false;
            snapshot.ConsistencyWarnings.Add(
                $"Installation identity changed during inspection ('{before.GameDirectory}' -> '{after.GameDirectory}').");
        }

        if (!string.Equals(before.Region, after.Region, StringComparison.OrdinalIgnoreCase))
        {
            snapshot.IsConsistent = false;
            snapshot.ConsistencyWarnings.Add(
                $"Region changed during inspection ('{before.Region}' -> '{after.Region}').");
        }

        if (!string.Equals(before.Manifest?.BuildId, after.Manifest?.BuildId, StringComparison.Ordinal))
        {
            snapshot.IsConsistent = false;
            snapshot.ConsistencyWarnings.Add(
                $"Steam Build ID changed during inspection ('{before.Manifest?.BuildId}' -> '{after.Manifest?.BuildId}').");
        }

        if (before.AdsVersion != after.AdsVersion)
        {
            snapshot.IsConsistent = false;
            snapshot.ConsistencyWarnings.Add(
                $"ads_version changed during inspection ({before.AdsVersion} -> {after.AdsVersion}).");
        }

        if (!string.Equals(before.LanTxt, after.LanTxt, StringComparison.OrdinalIgnoreCase))
        {
            snapshot.IsConsistent = false;
            snapshot.ConsistencyWarnings.Add(
                $"Lan.txt changed during inspection ('{before.LanTxt}' -> '{after.LanTxt}').");
        }

        var beforeVersions = before.LocalizationFiles.ToDictionary(
            f => f.Filename, f => f.Version, StringComparer.OrdinalIgnoreCase);
        var afterVersions = after.LocalizationFiles.ToDictionary(
            f => f.Filename, f => f.Version, StringComparer.OrdinalIgnoreCase);

        if (beforeVersions.Count != afterVersions.Count ||
            beforeVersions.Any(kv => !afterVersions.TryGetValue(kv.Key, out var v) || v != kv.Value))
        {
            snapshot.IsConsistent = false;
            snapshot.ConsistencyWarnings.Add("ads_files localization versions changed during inspection.");
        }

        foreach (var (filename, (origLen, origWriteUtc)) in fileMetaBefore)
        {
            string fullPath = Path.Combine(adsDir, filename);
            if (!File.Exists(fullPath))
            {
                snapshot.IsConsistent = false;
                snapshot.ConsistencyWarnings.Add($"Localization file '{filename}' disappeared during inspection.");
                continue;
            }

            try
            {
                var infoAfter = new FileInfo(fullPath);
                if (infoAfter.Length != origLen || infoAfter.LastWriteTimeUtc != origWriteUtc)
                {
                    snapshot.IsConsistent = false;
                    snapshot.ConsistencyWarnings.Add($"Localization file '{filename}' was modified during inspection.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                snapshot.IsConsistent = false;
                snapshot.ConsistencyWarnings.Add($"File access failure re-verifying '{filename}': {ex.Message}");
            }
        }
    }

    private static string ComputeSha256(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash);
    }
}
