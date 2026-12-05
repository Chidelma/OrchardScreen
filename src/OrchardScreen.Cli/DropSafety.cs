using OrchardScreen.Client;

namespace OrchardScreen.Cli;

internal sealed class DropSafety(string root, Func<CancellationToken, Task<double>>? readIdle = null)
{
    internal static DropSafety Live { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OrchardScreenDropTest"));

    internal Task RequireIdleAsync(string host, CancellationToken ct)
    {
        if (readIdle == null) LiveSafety.RequireLocalMac(host);
        return LiveSafety.RequireMacIdleAsync(ct, readIdle);
    }

    // An APFS volume can be case-sensitive even when the OS default is case-insensitive.
    private static bool Within(string directory, string path) =>
        path == directory || path.StartsWith(Path.EndsInDirectorySeparator(directory)
            ? directory : directory + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private string RequireDirectory(string directory)
    {
        // The receiver sends absolute POSIX paths, including when a test receiver runs on Windows.
        if (!directory.StartsWith('/') || directory.StartsWith("//", StringComparison.Ordinal) ||
            directory.Contains('\\') || directory.Split('/').Contains("..") || directory.Contains('\0'))
            throw new IOException("Expected an absolute drop directory without traversal.");
        string path = Path.GetFullPath(directory, root);
        if (!Within(root, path)) throw new IOException("Drop directory is outside the allowed root.");

        var ancestors = new Stack<DirectoryInfo>();
        for (DirectoryInfo? dir = new(path); dir != null; dir = dir.Parent) ancestors.Push(dir);
        string resolved = Path.GetPathRoot(path)!;
        foreach (var dir in ancestors)
        {
            if (dir.Parent == null) continue;
            var next = new DirectoryInfo(Path.Combine(resolved, dir.Name));
            if (!next.Exists) throw new IOException("Drop directory does not exist locally.");
            if (next.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // A link at or above the configured root cannot establish the trust boundary.
                if (Within(dir.FullName, root)) throw new IOException("Drop root has a linked ancestor.");
                resolved = next.ResolveLinkTarget(true)?.FullName ?? throw new IOException("Cannot resolve drop directory link.");
                // ResolveLinkTarget need not canonicalize intermediate components of its target.
                for (DirectoryInfo? ancestor = new(resolved); ancestor != null; ancestor = ancestor.Parent)
                    if (ancestor.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException("Cannot verify linked ancestors of the drop directory.");
                if (!Within(root, resolved)) throw new IOException("Drop directory link escapes the allowed root.");
            }
            else resolved = next.FullName;
        }
        return resolved;
    }

    private static string ItemPath(string directory, string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\') || Path.IsPathRooted(name))
            throw new IOException("Unsafe drop item name.");
        return Path.Combine(directory, name);
    }

    private void Cleanup(string directory, string local, string name, bool isDirectory, HashSet<string> existing)
    {
        string path = ItemPath(local, name);
        if (RequireDirectory(directory) != local) throw new IOException("Drop cleanup directory changed.");
        if (existing.Contains(path) || (!File.Exists(path) && !Directory.Exists(path))) return;

        // Compare the actual directory entries, including their on-disk case and Unicode spelling.
        var matches = Directory.EnumerateFileSystemEntries(local).Where(entry =>
            string.Equals(Path.GetFileName(entry).Normalize(), name.Normalize(), StringComparison.OrdinalIgnoreCase)).ToArray();
        string created = matches.Contains(path, StringComparer.Ordinal) ? path :
            matches.Length == 1 ? matches[0] : throw new IOException("Cannot identify the created drop item.");
        if (existing.Contains(created)) return;
        if (new FileInfo(created).LinkTarget != null) throw new IOException("Drop cleanup item is a symbolic link.");
        bool createdIsDirectory = Directory.Exists(created);
        if (createdIsDirectory != isDirectory) throw new IOException("Drop cleanup item type does not match the uploaded source.");
        if (createdIsDirectory) Directory.Delete(created, recursive: true);
        else File.Delete(created);
    }

    internal async Task<UploadResult> UploadAsync(string directory, string sourceName, bool isDirectory, Func<string, Task<UploadResult>> upload)
    {
        string local = RequireDirectory(directory);
        string item = ItemPath(local, sourceName);
        if (new FileInfo(item).LinkTarget != null) throw new IOException("Drop item is a symbolic link.");
        var existing = Directory.EnumerateFileSystemEntries(local).ToHashSet(StringComparer.Ordinal);
        // Upload and clean up in the verified physical directory, even if the reply used an alias.
        string wirePath = "/" + Path.GetRelativePath(Path.GetPathRoot(local)!, local).Replace(Path.DirectorySeparatorChar, '/');
        UploadResult? result = null;
        try
        {
            result = await upload(wirePath);
            return result;
        }
        finally { Cleanup(wirePath, local, string.IsNullOrEmpty(result?.FinalName) ? sourceName : result.FinalName, isDirectory, existing); }
    }
}
