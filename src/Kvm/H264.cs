using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ultax;

// Media Foundation objects are created, used and released by one dedicated worker.
internal sealed class H264 : IDisposable
{
    internal const int Software = -1, Decoder = -2;
    private readonly VideoRoute route;
    private readonly byte[] buffer;
    private nint handle;

    [DllImport("UltaxCodec")] private static extern int UltaxEncoderCount();
    [DllImport("UltaxCodec")] private static extern int UltaxCodecOpen(int kind, int width, int height,
        int bitrate, out nint handle);
    [DllImport("UltaxCodec")] private static extern int UltaxCodecFrame(nint handle, byte[] data, int size,
        int width, int height, [Out] byte[] output, int capacity, out int length);
    [DllImport("UltaxCodec")] private static extern void UltaxCodecClose(nint handle);

    private static bool Missing(Exception error) => error is DllNotFoundException or EntryPointNotFoundException
        or BadImageFormatException;

    internal static int HardwareCount()
    {
        try { return UltaxEncoderCount(); }
        catch (Exception e) when (Missing(e)) { return 0; }
    }

    internal static H264? Open(int kind, VideoRoute route, int mbps = 8)
    {
        if (!route.Valid || route.Width < 64 || route.Height < 64 || (route.Width | route.Height) % 2 != 0 ||
            mbps is < 1 or > 48) return null;
        try
        {
            var codec = new H264(kind, route, mbps);
            return codec.handle == 0 ? null : codec;
        }
        catch (Exception e) when (Missing(e)) { return null; }
    }

    private H264(int kind, VideoRoute route, int mbps)
    {
        this.route = route;
        buffer = new byte[kind == Decoder ? route.Width * route.Height * 4 : route.FrameLimit];
        UltaxCodecOpen(kind, route.Width, route.Height, mbps * 1000000, out handle);
    }

    // Output remains valid until the next encode. The transport waits for each acknowledgement.
    internal ReadOnlyMemory<byte> Encode(byte[] bgr, int width, int height)
    {
        int hr = UltaxCodecFrame(handle, bgr, bgr.Length, width, height, buffer, buffer.Length, out int length);
        if (hr < 0 || length <= 0) throw new VideoFailure("Сбой кодирования H.264. Выберите JPEG.");
        return buffer.AsMemory(0, length);
    }

    internal BitmapSource Decode(byte[] data, bool probe)
    {
        Validate(data, route, probe);
        int hr = UltaxCodecFrame(handle, data, data.Length, 0, 0, buffer, buffer.Length, out int length);
        if (hr < 0 || length != buffer.Length) throw new VideoFailure("Сбой декодирования H.264. Выберите JPEG на ПК A.");
        var image = BitmapSource.Create(route.Width, route.Height, 96, 96, PixelFormats.Bgr32, null, buffer, route.Width * 4);
        image.Freeze();
        return image;
    }

    public void Dispose()
    {
        if (handle == 0) return;
        UltaxCodecClose(handle);
        handle = 0;
        Array.Clear(buffer);
    }

    // Accept one Annex B access unit. Every parameter set must describe the
    // negotiated progressive Baseline raster before it reaches the decoder.
    internal static void Validate(ReadOnlySpan<byte> data, VideoRoute route, bool probe)
    {
        if (data.Length < 5 || data.Length > route.FrameLimit || !route.Valid) throw new InvalidDataException();
        ReadOnlySpan<byte> marker = [0, 0, 1];
        int start = data.IndexOf(marker);
        if (start < 0 || start > 1 || (start == 1 && data[0] != 0)) throw new InvalidDataException();
        bool sps = false, pps = false, slice = false, key = false;
        for (int count = 0; ; count++)
        {
            data = data[(start + 3)..];
            if (count >= 512 || data.Length < 2 || (data[0] & 0x80) != 0) throw new InvalidDataException();
            start = data.IndexOf(marker);
            int end = start < 0 ? data.Length : start;
            if (end < 2) throw new InvalidDataException();
            switch (data[0] & 31)
            {
                case 7: CheckSize(data[1..end], route); sps = true; break;
                case 8: pps = true; break;
                case 5: key = true; slice = true; break;
                case 1: slice = true; break;
                case 6 or 9 or 12: break;
                default: throw new InvalidDataException();
            }
            if (start < 0) break;
        }
        if (!slice || probe && !(sps && pps && key)) throw new InvalidDataException();
    }

    private static void CheckSize(ReadOnlySpan<byte> nal, VideoRoute route)
    {
        Span<byte> payload = stackalloc byte[128];
        int used = 0, zeros = 0;
        foreach (byte value in nal)
        {
            if (zeros == 2 && value == 3) { zeros = 0; continue; }
            zeros = value == 0 ? zeros + 1 : 0;
            payload[used++] = value;
            if (used == payload.Length) break;
        }
        if (used < 4 || payload[0] != 66 || payload[2] > 52) throw new InvalidDataException();
        var bits = new Bits(payload[3..used]);
        bits.Unsigned(31); // seq_parameter_set_id
        bits.Unsigned(12); // log2_max_frame_num_minus4
        int order = bits.Unsigned(2);
        if (order == 0) bits.Unsigned(12);
        if (order == 1) throw new InvalidDataException();
        bits.Unsigned(16); // max_num_ref_frames
        bits.Read();
        int width = (bits.Unsigned(239) + 1) * 16;
        int height = (bits.Unsigned(239) + 1) * 16;
        if (bits.Read() != 1) throw new InvalidDataException();
        bits.Read();
        if (bits.Read() == 1)
        {
            bits.Unsigned(0);
            width -= 2 * bits.Unsigned(7);
            bits.Unsigned(0);
            height -= 2 * bits.Unsigned(7);
        }
        if (width != route.Width || height != route.Height) throw new InvalidDataException();
    }

    private ref struct Bits(ReadOnlySpan<byte> source)
    {
        private readonly ReadOnlySpan<byte> bytes = source;
        private int position;
        internal int Read()
        {
            if (position >= bytes.Length * 8) throw new InvalidDataException();
            int p = position++;
            return (bytes[p / 8] >> (7 - p % 8)) & 1;
        }

        internal int Unsigned(int max)
        {
            int leading = 0;
            while (Read() == 0)
                if (++leading > 7) throw new InvalidDataException();
            int value = 1;
            for (int i = 0; i < leading; i++) value = value * 2 + Read();
            if (value - 1 > max) throw new InvalidDataException();
            return value - 1;
        }
    }
}
