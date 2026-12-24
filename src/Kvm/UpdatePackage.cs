using System.Diagnostics;
using System.IO;
using System.IO.Compression;

namespace Ultax;

internal sealed class UpdatePackage
{
    private const string Helper = "UltaxUpdate.exe";
    private const string Prefix = ".ULTAX-update-";
    internal const string Manifest = "docs/package-files.txt";
    internal readonly UpdateRelease Release;
    internal readonly string Work;
    private readonly string current;
    private bool committed;
    private string Archive => Path.Combine(Work, Release.Archive);
    private string Target => Path.Combine(Work, "ULTAXKVM");

    internal UpdatePackage(UpdateRelease release, string root)
    {
        Release = release;
        current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var parent = Directory.GetParent(current) ?? throw new IOException("Portable folder required.");
        Work = Path.Combine(parent.FullName, Prefix + Guid.NewGuid().ToString("N"));
    }

    // A directory swap is safe only for a dedicated, unpacked release.
    // Never move unrelated files, follow a junction or merge runtimes.
    internal static void CheckInstallation(string folder)
    {
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Linked installation directory.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(string path, int depth)
        {
            if (depth > 8) throw new IOException("Unexpected folder.");
            foreach (string item in Directory.EnumerateFileSystemEntries(path))
            {
                var flags = File.GetAttributes(item);
                if (flags.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked file.");
                if (flags.HasFlag(FileAttributes.Directory)) Collect(item, depth + 1);
                else paths.Add(Path.GetRelativePath(folder, item).Replace('\\', '/'));
                if (paths.Count > 2048) throw new IOException("Unexpected files.");
            }
        }
        Collect(folder, 0);
        if (!paths.Contains(Manifest) || !paths.Contains(Helper) || !paths.Contains("ULTAXKVM.exe") ||
            !paths.Contains("ULTAXKVM.dll") || !paths.Contains("coreclr.dll") || !paths.Contains("hostfxr.dll") ||
            !paths.SetEquals(File.ReadAllLines(Path.Combine(folder, Manifest))))
            throw new IOException("Use a separate application folder.");
    }

    internal async Task Download(IProgress<int> progress, CancellationToken ct)
    {
        CheckInstallation(current);
        if (Directory.Exists(Work)) throw new IOException("Update directory exists.");
        Directory.CreateDirectory(Work);
        try
        {
            await Release.Download(Archive, progress, ct);
            using var stream = File.OpenRead(Archive);
            await Release.Verify(stream, ct);
        }
        catch { Discard(); throw; }
    }

    internal static void Unpack(Stream input, string destination, CancellationToken ct)
    {
        const string prefix = "ULTAXKVM/";
        long remaining = 768L << 20;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, true);
        if (zip.Entries.Count is 0 or > 2048 || Directory.Exists(destination))
            throw new InvalidDataException("Invalid package.");
        string root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        byte[] buffer = new byte[81920];
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string name = entry.FullName;
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Contains('\\') ||
                name.Length > 250 || (entry.ExternalAttributes & 0xF0000000u) == 0xA0000000u ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Unexpected archive entry.");
            if (name == prefix) continue;
            var part = name[prefix.Length..];
            bool directory = part.EndsWith('/');
            if (directory) part = part[..^1];
            if (part.Split('/').Any(p => !ClipboardFiles.ValidName(p)) || !files.Add(part))
                throw new InvalidDataException("Unsafe or duplicate path.");
            var path = Path.GetFullPath(Path.Combine(root, part));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || entry.Length > remaining)
                throw new InvalidDataException("Invalid file.");
            if (directory) continue;
            remaining -= entry.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = entry.Open();
            using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            int count;
            while ((count = source.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (target.Position + count > entry.Length) throw new InvalidDataException("Unexpected file size.");
                target.Write(buffer, 0, count);
            }
            if (target.Length != entry.Length) throw new InvalidDataException("Incomplete file.");
        }
    }

    internal async Task Prepare(CancellationToken ct)
    {
        CheckInstallation(current);
        using (var stream = File.OpenRead(Archive))
        {
            await Release.Verify(stream, ct);
            Unpack(stream, Target, ct);
        }
        CheckInstallation(Target);
        string? version = FileVersionInfo.GetVersionInfo(Path.Combine(Target, "ULTAXKVM.exe")).ProductVersion;
        if (version?.Split('+')[0] != Release.Version.ToString())
            throw new InvalidDataException("Version mismatch.");
        File.Copy(Path.Combine(current, Helper), Path.Combine(Work, Helper));
        File.Delete(Archive);
    }

    internal async Task StartWorker(bool restart)
    {
        var start = new ProcessStartInfo(Path.Combine(Work, Helper))
        {
            WorkingDirectory = Work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        start.ArgumentList.Add(restart ? "restart" : "exit");
        using var worker = Process.Start(start) ?? throw new IOException("Update worker unavailable.");
        try
        {
            if (await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) != "ready")
                throw new IOException("Update worker rejected the installation.");
            await worker.StandardInput.WriteLineAsync("commit");
            await worker.StandardInput.FlushAsync();
            committed = true;
        }
        finally { worker.StandardInput.Close(); }
    }

    internal void Discard()
    {
        if (committed || !Path.GetFileName(Work).StartsWith(Prefix, StringComparison.Ordinal)) return;
        try
        {
            if (Directory.Exists(Work) && !File.GetAttributes(Work).HasFlag(FileAttributes.ReparsePoint) &&
                !Directory.Exists(Path.Combine(Work, "previous"))) Directory.Delete(Work, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
