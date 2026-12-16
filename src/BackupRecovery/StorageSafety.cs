using System.Security.Cryptography;

namespace BdoKoreanPatcher.BackupRecovery;

/// <summary>
/// Strict path validation, storage isolation, atomic file writes, and
/// cross-process file locking helpers.
/// </summary>
public static class StorageSafety
{
    public static void EnsureDisjointDirectories(string storageDir, string targetDir)
    {
        string fullStorage = NormalizeDir(storageDir);
        string fullTarget = NormalizeDir(targetDir);

        if (fullStorage.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Backup storage directory '{storageDir}' must not be inside target directory '{targetDir}'.");
        }

        if (fullTarget.StartsWith(fullStorage, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Target directory '{targetDir}' must not be inside backup storage directory '{storageDir}'.");
        }
    }

    public static string ResolveContainedRelativePath(string rootDir, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("Relative path must not be empty.", nameof(relativePath));
        }

        if (Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException($"Relative path must not be rooted: '{relativePath}'.", nameof(relativePath));
        }

        string normalizedRel = relativePath.Replace('/', Path.DirectorySeparatorChar);
        string[] segments = normalizedRel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".." || s == "."))
        {
            throw new ArgumentException($"Path traversal segment detected in '{relativePath}'.", nameof(relativePath));
        }

        string fullRoot = NormalizeDir(rootDir);
        string resolved = Path.GetFullPath(Path.Combine(rootDir, normalizedRel));

        if (!resolved.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Resolved path '{resolved}' escapes root '{rootDir}'.");
        }

        return resolved;
    }

    public static string ComputeSha256(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static void WriteTextAtomically(string targetPath, string content)
    {
        string dir = Path.GetDirectoryName(targetPath)
            ?? throw new InvalidOperationException($"Cannot determine directory for '{targetPath}'.");
        Directory.CreateDirectory(dir);

        string tempPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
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
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    public static void CopyFileAtomically(string sourcePath, string destinationPath)
    {
        string dir = Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidOperationException($"Cannot determine directory for '{destinationPath}'.");
        Directory.CreateDirectory(dir);

        string tempPath = Path.Combine(dir, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var src = File.OpenRead(sourcePath))
            using (var dst = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static string NormalizeDir(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
}

/// <summary>
/// Cross-process exclusive file lock inside application-owned storage.
/// </summary>
public sealed class CrossProcessLock : IDisposable
{
    private readonly FileStream _lockStream;

    private CrossProcessLock(FileStream lockStream)
    {
        _lockStream = lockStream;
    }

    public static CrossProcessLock Acquire(string storageDirectory)
    {
        Directory.CreateDirectory(storageDirectory);
        string lockPath = Path.Combine(storageDirectory, "operation.lock");

        try
        {
            var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new CrossProcessLock(fs);
        }
        catch (IOException)
        {
            throw new OperationLockedException(
                $"Another backup/recovery operation is already active (lock held: '{lockPath}').");
        }
    }

    public void Dispose() => _lockStream.Dispose();
}
