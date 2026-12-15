using System.Text.RegularExpressions;

namespace CanAnalyzer.Core.Storage;

public static partial class AnalysisCacheStorage
{
    // Before session locks, each store wrote a group of files sharing one GUID directly in the cache root.
    private static bool IsLegacyPayload(string rootName, string name)
    {
        if (rootName == "mf4-import") return name.Length == 32 && Guid.TryParseExact(name, "N", out _);
        if (name.Length <= 33 || name[32] != '.' || !Guid.TryParseExact(name.AsSpan(0, 32), "N", out _)) return false;
        return rootName switch
        {
            "frame-cache" => name[33..] is "frames" or "index",
            "sample-cache" => name[33..] is "samples" or "index" or "frame-index" or "series",
            _ => false
        };
    }

    private static CleanupStatus TryClearLegacyGroup(List<string> group, bool conversion, out long deletedBytes,
        CancellationToken token)
    {
        deletedBytes = 0;
        try
        {
            var files = group;
            var directories = new List<string>();
            if (conversion)
            {
                var root = group.Single();
                EnsureNoLinks(root);
                if (!Directory.Exists(root)) return CleanupStatus.Unowned;
                files = [];
                directories.Add(root);
                CollectSafeTree(root, files, directories, token);
                // Old conversions have no owner.lock. Reject the entire tree if it contains anything
                // other than generated inputs, converter outputs and their known subdirectories.
                if (!Directory.Exists(Path.Combine(root, "input")) ||
                    directories.Skip(1).Any(path => !Regex.IsMatch(Path.GetRelativePath(root, path),
                        @"\A(input|output([\\/]batch-[0-9]{4})?)\z")) ||
                    files.Any(path => !Regex.IsMatch(Path.GetRelativePath(root, path),
                        @"\A(input[\\/][0-9]{4,5}-[^\\/]+\.mf4|output[\\/](batch-[0-9]{4}[\\/])?[^\\/]+_CAN\.trc)\z")))
                    return CleanupStatus.Unowned;
            }

            // Preflight every sibling before removing any, including the indexes a lazy reader may open later.
            foreach (var path in files)
            {
                token.ThrowIfCancellationRequested();
                EnsureNoLinks(path);
                if ((File.GetAttributes(path) & FileAttributes.Directory) != 0) return CleanupStatus.Unowned;
                using var probe = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            foreach (var path in files)
            {
                token.ThrowIfCancellationRequested();
                EnsureNoLinks(path);
                using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.None, 4096, FileOptions.DeleteOnClose);
                deletedBytes += file.Length;
            }
            foreach (var path in directories.AsEnumerable().Reverse())
            {
                EnsureNoLinks(path);
                Directory.Delete(path);
            }
            return CleanupStatus.Deleted;
        }
        catch (UnsafeCachePathException) { return CleanupStatus.Unsafe; }
        catch (IOException) { return CleanupStatus.Busy; }
        catch (UnauthorizedAccessException) { return CleanupStatus.Busy; }
    }
}
