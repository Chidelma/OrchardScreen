using OrchardScreen.Client;

namespace OrchardScreen.Viewer.Input;

internal sealed record UploadSource(string Path, DragItem Item);

internal static class UploadSources
{
    internal static UploadSource[] Select(IReadOnlyList<string> paths)
    {
        List<UploadSource> sources = [];
        foreach (string path in paths)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var attributes = File.GetAttributes(full);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            string name = Path.GetFileName(full);
            if (name.Length == 0) throw new ArgumentException("Cannot transfer a filesystem root.");
            sources.Add(new(full, new(name, attributes.HasFlag(FileAttributes.Directory))));
        }
        return sources.ToArray();
    }

    // One immutable preorder listing supplies both ItemInfo totals and the later send order.
    internal static IReadOnlyList<UploadEntry> Scan(UploadSource source, CancellationToken ct)
    {
        List<UploadEntry> entries = [];
        Stack<(FileSystemInfo Info, int Depth)> pending = [];
        pending.Push((source.Item.IsDirectory ? new DirectoryInfo(source.Path) : new FileInfo(source.Path), 0));
        while (pending.TryPop(out var next))
        {
            ct.ThrowIfCancellationRequested();
            var (info, depth) = next;
            var attributes = info.Attributes;
            if ((int)attributes == -1) throw new FileNotFoundException("Source disappeared.", info.FullName);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (depth == 0) throw new IOException("Source became a link.");
                continue;
            }
            bool directory = attributes.HasFlag(FileAttributes.Directory);
            if (directory != (info is DirectoryInfo)) throw new IOException("Source type changed.");
            string path = info.FullName;
            entries.Add(new(depth, info.Name, directory, directory ? 0 : ((FileInfo)info).Length,
                info.CreationTimeUtc, info.LastWriteTimeUtc, info.LastWriteTimeUtc, info.LastAccessTimeUtc, null,
                directory ? null : () => OpenFile(path)));
            if (info is DirectoryInfo folder)
            {
                foreach (var child in folder.EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    pending.Push((child, depth + 1));
                }
            }
        }
        return entries;
    }

    private static FileStream OpenFile(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("File became a link.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            32768, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    internal static bool IsSourceError(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException;
}
