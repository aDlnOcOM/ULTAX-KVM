using System.IO;

namespace Ultax;

internal sealed record FileItem(string Name, long Length);
internal sealed record FileSource(string Path, FileItem Item, DateTime LastWrite)
{
    internal static FileSource Inspect(string path)
    {
        var info = ClipboardFiles.LocalFile(path);
        return new(info.FullName, new(info.Name, info.Length), info.LastWriteTimeUtc);
    }

    internal void Check()
    {
        if (Inspect(Path) != this) throw new ParcelException(ParcelError.Changed);
    }
}

internal sealed record FileBatch(string Folder, string[] Paths)
{
    internal void RemoveCopy(string path)
    {
        if (!Paths.Contains(path) || Path.GetDirectoryName(path) != Folder ||
            !Guid.TryParseExact(Path.GetFileName(Folder), "N", out _)) throw new InvalidDataException();
        var item = ClipboardFiles.LocalFile(path);
        // Exclusive access fails if a drop target is still reading the file.
        using (new FileStream(item.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1,
            FileOptions.DeleteOnClose)) { }
        try { Directory.Delete(Folder, false); }
        catch (IOException) { /* Other files remain. */ }
    }
}

internal sealed class FileInbox(string root)
{
    internal const long MiB = 1024 * 1024;
    internal const long Maximum = 65536 * MiB;
    internal const int DefaultLimit = 8192;
    internal const long Reserve = 256 * MiB;
    internal static bool ValidLimit(int limit) => limit is 0 or 32 or 1024 or 8192 or 65536;

    internal static long Validate(FileItem[]? items, long limit, long free)
    {
        if (items is not { Length: > 0 and <= 32 }) throw new ParcelException(ParcelError.Invalid);
        long total = 0;
        foreach (var file in items)
        {
            if (file?.Name == null || !ClipboardFiles.ValidName(file.Name) || file.Length < 0)
                throw new ParcelException(ParcelError.Invalid);
            if (limit <= 0 || file.Length > Math.Min(Maximum, limit) - total)
                throw new ParcelException(ParcelError.Limit);
            total += file.Length;
        }
        if (free < total + Reserve) throw new ParcelException(ParcelError.Space);
        return total;
    }

    internal static string[] UniqueNames(FileItem[] items)
    {
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        string Unique(string name)
        {
            if (used.Add(name)) return name;
            string ext = Path.GetExtension(name), stem = Path.GetFileNameWithoutExtension(name);
            if (stem.Length == 0) { stem = name; ext = ""; }
            for (int n = 2; ; n++)
            {
                string suffix = $" ({n})";
                int length = Math.Min(stem.Length, 180 - suffix.Length - ext.Length);
                if (length > 0 && char.IsHighSurrogate(stem[length - 1])) length--;
                if (length < 0) throw new ParcelException(ParcelError.Invalid);
                string next = stem[..length] + suffix + ext;
                if (!ClipboardFiles.ValidName(next)) throw new ParcelException(ParcelError.Invalid);
                if (used.Add(next)) return next;
            }
        }
        return items.Select(f => Unique(f.Name)).ToArray();
    }

    private static void CheckFolder(string folder)
    {
        for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Invalid inbox directory.");
    }

    internal FileBatch[] List()
    {
        if (!Directory.Exists(root)) return [];
        CheckFolder(root);
        var batches = new List<FileBatch>();
        foreach (var dir in new DirectoryInfo(root).EnumerateDirectories().OrderByDescending(d => d.CreationTimeUtc))
        {
            if (!Guid.TryParseExact(dir.Name, "N", out _) || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            var paths = dir.EnumerateFiles().Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                ClipboardFiles.ValidName(f.Name)).Select(f => f.FullName).Take(32).ToArray();
            if (paths.Length != 0) batches.Add(new(dir.FullName, paths));
        }
        return batches.ToArray();
    }

    internal PendingFiles Prepare(FileItem[] items, int limit)
    {
        Directory.CreateDirectory(root);
        CheckFolder(root);
        var drive = new DriveInfo(Path.GetPathRoot(root)!);
        long total = Validate(items, limit * MiB, drive.AvailableFreeSpace);
        if (drive.DriveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase) ||
            drive.DriveFormat.Equals("exFAT", StringComparison.OrdinalIgnoreCase))
            throw new ParcelException(ParcelError.Storage);
        return new PendingFiles(root, UniqueNames(items), total);
    }

    internal sealed class PendingFiles : IDisposable
    {
        private readonly string partial, ready;
        private readonly string[] names;
        private readonly List<string> created = [];
        private bool committed;
        internal long Total { get; }

        internal PendingFiles(string root, string[] names, long total)
        {
            this.names = names;
            Total = total;
            string key = Guid.NewGuid().ToString("N");
            ready = Path.Combine(root, key);
            partial = Path.Combine(root, ".partial-" + key);
            if (Directory.Exists(partial) || Directory.Exists(ready)) throw new IOException();
            Directory.CreateDirectory(partial);
            CheckFolder(partial);
        }

        internal FileStream Create(int index, long size)
        {
            CheckFolder(partial);
            string path = Path.Combine(partial, $"{Guid.NewGuid():N}.part");
            var file = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan, PreallocationSize = size
            });
            created.Add(path);
            return file;
        }

        internal async Task Mark(int index, CancellationToken ct)
        {
            string path = created[index];
            await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", ct);
            string marked = Path.Combine(partial, names[index]);
            File.Move(path, marked);
            created[index] = marked;
        }

        internal FileBatch Commit(CancellationToken ct)
        {
            CheckFolder(partial);
            ct.ThrowIfCancellationRequested();
            Directory.Move(partial, ready);
            committed = true;
            return new(ready, names.Select(n => Path.Combine(ready, n)).ToArray());
        }

        public void Dispose()
        {
            if (committed) return;
            try
            {
                CheckFolder(partial);
                foreach (var path in created) File.Delete(path);
                Directory.Delete(partial, false);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
    }
}
