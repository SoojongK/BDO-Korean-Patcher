using System.Text.Json;

namespace BdoKoreanPatcher.ClientInspector;

/// <summary>
/// Persists ClientSnapshot and SnapshotStateDocument JSON files atomically
/// inside application-owned storage, with strict path/filename validation,
/// schema versioning, and safe recovery from corrupted JSON.
/// </summary>
public sealed class SnapshotStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public const string DefaultSnapshotFileName = "latest-snapshot.json";
    public const string DefaultStateFileName = "snapshot-state.json";

    public string StorageDirectory { get; }

    public SnapshotStore(string? storageDirectory = null)
    {
        StorageDirectory = string.IsNullOrWhiteSpace(storageDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BdoKoreanPatcher",
                "snapshots")
            : Path.GetFullPath(storageDirectory);
    }

    public string DefaultSnapshotPath => ResolveSafePath(DefaultSnapshotFileName);
    public string DefaultStatePath => ResolveSafePath(DefaultStateFileName);

    public void EnsureOutsideGameDirectory(string? gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return;
        }

        string fullStorage = Path.GetFullPath(StorageDirectory)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string fullGame = Path.GetFullPath(gameDirectory)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (fullStorage.StartsWith(fullGame, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Snapshot storage directory '{StorageDirectory}' must not be inside the game directory '{gameDirectory}'.");
        }
    }

    /// <summary>
    /// Validates that <paramref name="fileName"/> is a single safe filename
    /// with no path traversal or directory separators, resolving strictly
    /// inside <see cref="StorageDirectory"/>.
    /// </summary>
    public string ResolveSafePath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("Snapshot filename must not be empty.", nameof(fileName));
        }

        if (Path.IsPathRooted(fileName) ||
            fileName.Contains(Path.DirectorySeparatorChar) ||
            fileName.Contains(Path.AltDirectorySeparatorChar) ||
            fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException(
                $"Unsafe snapshot filename '{fileName}': path traversal and directory separators are prohibited.",
                nameof(fileName));
        }

        string fullStorage = Path.GetFullPath(StorageDirectory)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string resolved = Path.GetFullPath(Path.Combine(StorageDirectory, fileName));

        if (!resolved.StartsWith(fullStorage, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Resolved snapshot path '{resolved}' escapes storage directory '{StorageDirectory}'.");
        }

        return resolved;
    }

    public static string Serialize(ClientSnapshot snapshot) =>
        JsonSerializer.Serialize(snapshot, JsonOptions);

    public static ClientSnapshot? Deserialize(string json) =>
        JsonSerializer.Deserialize<ClientSnapshot>(json, JsonOptions);

    public void Save(ClientSnapshot snapshot, string? gameDirectory = null, string? fileName = null)
    {
        EnsureOutsideGameDirectory(gameDirectory ?? snapshot.GameDirectory);
        string path = ResolveSafePath(string.IsNullOrWhiteSpace(fileName) ? DefaultSnapshotFileName : fileName);
        WriteAtomically(path, Serialize(snapshot));
    }

    public ClientSnapshot? Load(string? fileName = null)
    {
        var result = LoadWithRecovery(fileName);
        return result.Status == SnapshotLoadStatus.Ok ? result.Value : null;
    }

    public SnapshotLoadResult<ClientSnapshot> LoadWithRecovery(string? fileName = null)
    {
        string path = ResolveSafePath(string.IsNullOrWhiteSpace(fileName) ? DefaultSnapshotFileName : fileName);
        return LoadJsonWithRecovery<ClientSnapshot>(
            path,
            s => s.SchemaVersion == ClientSnapshot.CurrentSchemaVersion,
            s => $"Unsupported ClientSnapshot schema version {s.SchemaVersion} (expected {ClientSnapshot.CurrentSchemaVersion}).");
    }

    // --- Separated Validated vs. Observed State Persistence ---

    public SnapshotLoadResult<SnapshotStateDocument> LoadState(string? fileName = null)
    {
        string path = ResolveSafePath(string.IsNullOrWhiteSpace(fileName) ? DefaultStateFileName : fileName);
        return LoadJsonWithRecovery<SnapshotStateDocument>(
            path,
            d => d.SchemaVersion == SnapshotStateDocument.CurrentSchemaVersion,
            d => $"Unsupported SnapshotStateDocument schema version {d.SchemaVersion} (expected {SnapshotStateDocument.CurrentSchemaVersion}).");
    }

    public void SaveState(SnapshotStateDocument state, string? gameDirectory = null, string? fileName = null)
    {
        EnsureOutsideGameDirectory(gameDirectory ?? state.LastObservedSnapshot?.GameDirectory ?? state.LastValidatedSnapshot?.GameDirectory);
        string path = ResolveSafePath(string.IsNullOrWhiteSpace(fileName) ? DefaultStateFileName : fileName);
        state.SchemaVersion = SnapshotStateDocument.CurrentSchemaVersion;
        state.UpdatedAtUtc = DateTimeOffset.UtcNow;
        WriteAtomically(path, JsonSerializer.Serialize(state, JsonOptions));
    }

    /// <summary>
    /// Records an ordinary observed snapshot without ever promoting
    /// <see cref="SnapshotStateDocument.LastValidatedSnapshot"/>.
    /// Compares the observation against the last validated snapshot (if any).
    /// </summary>
    public (SnapshotStateDocument State, SnapshotComparisonResult? ComparisonAgainstValidated) RecordObservation(
        ClientSnapshot observed,
        string? gameDirectory = null,
        string? fileName = null)
    {
        var loaded = LoadState(fileName);
        SnapshotStateDocument state = loaded.Status == SnapshotLoadStatus.Ok && loaded.Value is not null
            ? loaded.Value
            : new SnapshotStateDocument();

        SnapshotComparisonResult? comparison = state.LastValidatedSnapshot is not null
            ? SnapshotComparer.Compare(state.LastValidatedSnapshot, observed)
            : null;

        if (observed.IsConsistent)
        {
            state.LastObservedSnapshot = observed;
            SaveState(state, gameDirectory ?? observed.GameDirectory, fileName);
        }

        return (state, comparison);
    }

    /// <summary>
    /// Explicitly promotes a consistent snapshot to <see cref="SnapshotStateDocument.LastValidatedSnapshot"/>.
    /// </summary>
    public SnapshotStateDocument PromoteValidatedSnapshot(
        ClientSnapshot validated,
        string? gameDirectory = null,
        string? fileName = null)
    {
        if (!validated.IsConsistent)
        {
            throw new InvalidOperationException("Cannot promote an inconsistent snapshot as the validated baseline.");
        }

        var loaded = LoadState(fileName);
        SnapshotStateDocument state = loaded.Status == SnapshotLoadStatus.Ok && loaded.Value is not null
            ? loaded.Value
            : new SnapshotStateDocument();

        state.LastValidatedSnapshot = validated;
        state.LastObservedSnapshot = validated;
        SaveState(state, gameDirectory ?? validated.GameDirectory, fileName);
        return state;
    }

    private SnapshotLoadResult<T> LoadJsonWithRecovery<T>(
        string path,
        Func<T, bool> isSchemaSupported,
        Func<T, string> unsupportedMessage) where T : class
    {
        if (!File.Exists(path))
        {
            return new SnapshotLoadResult<T>(SnapshotLoadStatus.NotFound, null);
        }

        try
        {
            string json = File.ReadAllText(path);
            T? parsed = JsonSerializer.Deserialize<T>(json, JsonOptions);
            if (parsed is null)
            {
                string? backup = TryQuarantineCorruptFile(path);
                return new SnapshotLoadResult<T>(
                    SnapshotLoadStatus.CorruptedRecovered,
                    null,
                    "Snapshot JSON deserialized to null; quarantined corrupted file.",
                    backup);
            }

            if (!isSchemaSupported(parsed))
            {
                return new SnapshotLoadResult<T>(
                    SnapshotLoadStatus.UnsupportedSchema,
                    null,
                    unsupportedMessage(parsed));
            }

            return new SnapshotLoadResult<T>(SnapshotLoadStatus.Ok, parsed);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            string? backup = TryQuarantineCorruptFile(path);
            return new SnapshotLoadResult<T>(
                SnapshotLoadStatus.CorruptedRecovered,
                null,
                $"Corrupted snapshot file recovered by quarantine: {ex.Message}",
                backup);
        }
    }

    private static string? TryQuarantineCorruptFile(string path)
    {
        try
        {
            string backupPath = $"{path}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.bak";
            File.Move(path, backupPath, overwrite: true);
            return backupPath;
        }
        catch
        {
            return null;
        }
    }

    private void WriteAtomically(string targetPath, string content)
    {
        Directory.CreateDirectory(StorageDirectory);
        string tempPath = Path.Combine(
            StorageDirectory,
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs))
            {
                writer.Write(content);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best-effort cleanup */ }
            throw;
        }
    }
}
