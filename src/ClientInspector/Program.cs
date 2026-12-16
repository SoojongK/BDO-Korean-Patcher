using System.Text.Json;

namespace BdoKoreanPatcher.ClientInspector;

public static class Program
{
    public static int Main(string[] args)
    {
        bool outputJson = args.Any(a => string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase));
        bool runSnapshot = args.Any(a => string.Equals(a, "--snapshot", StringComparison.OrdinalIgnoreCase));

        var service = new InspectorService(new WindowsRegistrySteamPathProvider());

        if (runSnapshot)
        {
            return RunSnapshotMode(service, outputJson);
        }

        ClientInspectionReport report = service.Inspect();

        if (outputJson)
        {
            Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions
            {
                WriteIndented = true
            }));
        }
        else
        {
            PrintReport(report);
        }

        return report.HasErrors ? 1 : 0;
    }

    private static int RunSnapshotMode(InspectorService service, bool outputJson)
    {
        var store = new SnapshotStore();
        ClientSnapshot current = SnapshotBuilder.Capture(service);

        if (!current.IsConsistent)
        {
            Console.WriteLine("[INCONCLUSIVE] Snapshot was inconsistent; state not updated.");
            foreach (string w in current.ConsistencyWarnings)
            {
                Console.WriteLine($"  - {w}");
            }
            return 2;
        }

        var (state, comparison) = store.RecordObservation(current);

        if (outputJson)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { state, comparison }, new JsonSerializerOptions
            {
                WriteIndented = true
            }));
        }
        else
        {
            Console.WriteLine("=== Client Snapshot & Change Detection ===");
            Console.WriteLine($"State Saved      : {store.DefaultStatePath}");
            Console.WriteLine($"Captured (UTC)   : {current.CapturedAtUtc:O}");
            Console.WriteLine($"Steam Build ID   : {current.SteamBuildId}");
            Console.WriteLine($"ADS Version      : {current.AdsVersion?.ToString() ?? "<missing>"}");
            Console.WriteLine($"Region / Lang    : {current.Region ?? "<missing>"} / {current.CurrentLanguage ?? "<missing>"}");
            if (comparison is null)
            {
                Console.WriteLine("Comparison       : Observed snapshot recorded (no validated baseline promoted yet).");
            }
            else
            {
                Console.WriteLine($"Inconclusive     : {comparison.IsInconclusive}");
                Console.WriteLine($"Reference (EN)   : {(comparison.ReferenceLocalizationChanged ? "CHANGED" : "unchanged")}");
                Console.WriteLine($"Candidates (DE/FR): {(comparison.ChangedCandidateDestinations.Count > 0 ? string.Join(", ", comparison.ChangedCandidateDestinations) : "unchanged")}");
                foreach (var c in comparison.Changes)
                {
                    Console.WriteLine($"  [{c.Kind}] {c.Detail}");
                }
            }
        }

        return 0;
    }

    private static void PrintReport(ClientInspectionReport report)
    {
        Console.WriteLine("=== Black Desert Online Steam Client Inspector ===");
        Console.WriteLine($"Steam Path       : {report.SteamPath ?? "<not found>"}");
        Console.WriteLine($"Steam Library    : {report.LibraryPath ?? "<not found>"}");
        Console.WriteLine($"Game Directory   : {report.GameDirectory ?? "<not found>"}");

        if (report.Manifest is not null)
        {
            Console.WriteLine($"Steam App ID     : {report.Manifest.AppId} ({report.Manifest.Name})");
            Console.WriteLine($"Steam Build ID   : {report.Manifest.BuildId}");
            Console.WriteLine($"Steam Language   : {report.Manifest.UserLanguage ?? "<unspecified>"}");
        }

        Console.WriteLine();
        Console.WriteLine("--- Localization & Region Metadata ---");
        Console.WriteLine($"ads_version      : {report.AdsVersion?.ToString() ?? "<missing>"}");
        Console.WriteLine($"region           : {report.Region ?? "<missing>"}");
        Console.WriteLine($"Lan.txt          : {report.LanTxt ?? "<missing>"}");
        Console.WriteLine($"Resource.ini RES : {report.ResourceIniRes ?? "<missing>"}");
        Console.WriteLine($"service.ini TYPE : {report.ServiceIniType ?? "<missing>"}");
        Console.WriteLine($"service.ini RES  : {report.ServiceIniRes ?? "<missing>"}");

        Console.WriteLine();
        Console.WriteLine("--- Localization Files (ads\\) ---");
        if (report.LocalizationFiles.Count == 0)
        {
            Console.WriteLine("  (none)");
        }
        else
        {
            foreach (var loc in report.LocalizationFiles)
            {
                string ver = loc.Version?.ToString() ?? "unindexed";
                string size = loc.ExistsOnDisk && loc.SizeBytes.HasValue
                    ? $"{loc.SizeBytes.Value:N0} bytes"
                    : "MISSING ON DISK";
                Console.WriteLine($"  {loc.Filename,-24} version={ver,-10} size={size}");
            }
        }

        if (report.Warnings.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("--- Warnings ---");
            foreach (string w in report.Warnings)
            {
                Console.WriteLine($"  [WARN] {w}");
            }
        }

        if (report.Errors.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("--- Errors ---");
            foreach (string e in report.Errors)
            {
                Console.WriteLine($"  [ERROR] {e}");
            }
        }
    }
}
