namespace CanAnalyzer.Core.Storage;

/// <summary>Manages only CANalyser's disposable online download archives.</summary>
public sealed class OnlineDownloadCache(string directory)
{
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CANalyser", "online-cache");

    public CacheUsage Inspect() => Scan(null, false);

    public CacheUsage Clear(string? preservedPath = null, ICollection<string>? removedPaths = null) =>
        Scan(preservedPath, true, removedPaths);

    private static bool IsArchiveOrPartial(string path)
    {
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".zip.partial", StringComparison.OrdinalIgnoreCase)) return true;
        // Concurrent downloads use a unique suffix: online-logs-<hash>.zip.<guid>.partial.
        if (!path.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)) return false;
        var stem = Path.GetFileNameWithoutExtension(path);
        return stem.Length > 37 && stem.AsSpan(..^32).EndsWith(".zip.", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(stem.AsSpan(^32), "N", out _);
    }

    private CacheUsage Scan(string? preservedPath, bool delete, ICollection<string>? removedPaths = null)
    {
        long bytes = 0;
        long deletedBytes = 0;
        var count = 0;
        if (!Directory.Exists(directory)) return new(0, 0, 0);
        var root = Path.GetFullPath(directory);
        AnalysisCacheStorage.EnsureNoLinks(root);
        var preserve = string.IsNullOrEmpty(preservedPath) || !Path.IsPathFullyQualified(preservedPath)
            ? null : Path.GetFullPath(preservedPath);
        foreach (var path in Directory.EnumerateFiles(root, "online-logs-*", SearchOption.TopDirectoryOnly))
        {
            if (!IsArchiveOrPartial(path)) continue;
            try
            {
                var info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var length = info.Length;
                if (delete && !string.Equals(path, preserve, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        // Exclusive access prevents removal during a download/import.
                        AnalysisCacheStorage.EnsureNoLinks(path);
                        using (File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose)) { }
                        removedPaths?.Add(path);
                        deletedBytes += length;
                        continue;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                bytes += length;
                count++;
            }
            catch (FileNotFoundException) { }
        }
        return new(bytes, count, deletedBytes);
    }
}

public sealed record CacheUsage(long Bytes, int Files, long DeletedBytes);
