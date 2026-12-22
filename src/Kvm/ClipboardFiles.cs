using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ultax;

internal static class ClipboardFiles
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int MaxCount = 32;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "CON", "AUX", "PRN", "NUL", "CONIN$", "CONOUT$", "CLOCK$" };

    internal static bool ValidName(string name)
    {
        if (name.Length is < 1 or > 180 || name.Trim() != name || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Any(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) return false;
        string stem = name.Split('.')[0].TrimEnd();
        if (Reserved.Contains(stem) || stem.Length == 4 && "0123456789¹²³".Contains(stem[3]) &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))) return false;
        return Path.GetExtension(name).ToLowerInvariant() is not
            (".lnk" or ".url" or ".scf" or ".library-ms" or ".search-ms" or ".website");
    }

    internal static FileInfo LocalFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' || path.AsSpan(2).Contains(':') ||
            !string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException();
        var file = new FileInfo(path);
        if (!ValidName(file.Name)) throw new InvalidDataException();
        for (var parent = file.Directory; parent != null; parent = parent.Parent)
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
            FileAttributes.Offline | FileAttributes.Device)) != 0) throw new InvalidDataException();
        return file;
    }

    // The only strings on the wire are base names. Preflight the complete set
    // before reading any file. The destination never uses a sender directory.
    internal static async Task<byte[]> Pack(string[] paths, CancellationToken token)
    {
        if (paths.Length is < 1 or > MaxCount) throw new InvalidDataException();
        var items = paths.Select(LocalFile).ToArray();
        if (items.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            throw new InvalidDataException();
        int total = 4;
        foreach (var item in items)
        {
            if (item.Length > Link.BinaryLimit) throw new InvalidDataException();
            total += 8 + Utf8.GetByteCount(item.Name) + (int)item.Length;
            if (total > Link.BinaryLimit) throw new InvalidDataException();
        }
        var data = new byte[total];
        BinaryPrimitives.WriteInt32LittleEndian(data, items.Length);
        int pos = 4;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            int n = Utf8.GetBytes(item.Name, data.AsSpan(pos + 8));
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(pos), n);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(pos + 4), (int)item.Length);
            pos += 8 + n;
            await using var stream = new FileStream(item.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != item.Length) throw new InvalidDataException();
            await stream.ReadExactlyAsync(data.AsMemory(pos, (int)item.Length), token);
            pos += (int)item.Length;
        }
        return data;
    }

    internal static (string Name, ReadOnlyMemory<byte> Bytes)[] Parse(byte[] data)
    {
        if (data.Length is < 4 or > Link.BinaryLimit) throw new InvalidDataException();
        int count = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (count is < 1 or > MaxCount) throw new InvalidDataException();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new (string, ReadOnlyMemory<byte>)[count];
        int pos = 4;
        for (int i = 0; i < count; ++i)
        {
            if (data.Length - pos < 8) throw new InvalidDataException();
            int n = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos));
            int size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4));
            pos += 8;
            if (n is < 1 or > 720 || n > data.Length - pos || size < 0 || size > data.Length - pos - n)
                throw new InvalidDataException();
            string name;
            try { name = Utf8.GetString(data, pos, n); }
            catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid UTF-8 file name.", e); }
            if (!ValidName(name) || !names.Add(name)) throw new InvalidDataException();
            pos += n;
            result[i] = (name, data.AsMemory(pos, size));
            pos += size;
        }
        if (pos != data.Length) throw new InvalidDataException();
        return result;
    }

    internal static async Task<string[]> Stage(byte[] data, CancellationToken token)
    {
        var entries = Parse(data);
        token.ThrowIfCancellationRequested();
        var dir = Directory.CreateTempSubdirectory("ULTAXKVM-");
        var written = new List<string>();
        try
        {
            foreach (var item in entries)
            {
                token.ThrowIfCancellationRequested();
                string path = Path.Combine(dir.FullName, item.Name);
                await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    65536, FileOptions.Asynchronous))
                {
                    written.Add(path);
                    await file.WriteAsync(item.Bytes, token);
                }
                // A copy received over the network is not a trusted local file.
                await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", token);
            }
            return written.ToArray();
        }
        catch
        {
            Discard(written.ToArray());
            throw;
        }
    }

    // Only files created by this transfer, never a directory tree.
    internal static void Discard(string[] paths)
    {
        if (paths.Length == 0) return;
        string? folder = Path.GetDirectoryName(paths[0]);
        if (folder == null || !Path.GetFileName(folder).StartsWith("ULTAXKVM-", StringComparison.Ordinal) ||
            !string.Equals(Path.GetDirectoryName(folder), Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (string path in paths)
                if (Path.GetDirectoryName(path) == folder) File.Delete(path);
            Directory.Delete(folder, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static bool ValidImage(byte[] data)
    {
        if (data.Length is < 44 or > Link.BinaryLimit) return false;
        int w = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
        int h = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
        return w is >= 1 and <= 8192 && h is >= 1 and <= 8192 && data.Length == 40 + w * h * 4 &&
            BinaryPrimitives.ReadInt32LittleEndian(data) == 40 &&
            BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12)) == 0x200001 &&
            data.AsSpan(16, 24).IndexOfAnyExcept((byte)0) == -1;
    }

    internal static byte[] FromPng(byte[] png)
    {
        if (png.Length < 33 || !png.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8)) throw new InvalidDataException();
        int w = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
        int h = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        if (w is < 1 or > 8192 || h is < 1 or > 8192 || w * h * 4 + 40 > Link.BinaryLimit)
            throw new InvalidDataException();
        using var stream = new MemoryStream(png, false);
        var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        if (frame.PixelWidth != w || frame.PixelHeight != h) throw new InvalidDataException();
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
        var data = new byte[40 + w * h * 4];
        BinaryPrimitives.WriteInt32LittleEndian(data, 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), w);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), h);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), 0x200001);
        var pixels = new byte[w * h * 4];
        converted.CopyPixels(pixels, w * 4, 0);
        for (int y = 0; y < h; ++y)
            Buffer.BlockCopy(pixels, y * w * 4, data, 40 + (h - 1 - y) * w * 4, w * 4);
        return data;
    }
}
