using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

namespace Ultax;

internal sealed record Display(nint Handle, int Width, int Height, int Flags, string Name, string Title, string Path,
    int X = 0, int Y = 0)
{
    internal bool Contains(int x, int y) => x >= X && y >= Y && (long)x - X < Width && (long)y - Y < Height;
    internal bool Overlaps(Display other) => X < (long)other.X + other.Width && other.X < (long)X + Width &&
        Y < (long)other.Y + other.Height && other.Y < (long)Y + Height;
    internal bool Test => Handle == 0;
    internal bool Ultax => (Flags & 8) != 0;
    internal static readonly Display Pattern = new(0, 3840, 2160, 0, "Тест", "Цветовые полосы", "");
    internal bool Available => Test || (Flags & 4) == 0 && Path.Length > 0 &&
        Width is > 0 and <= 4096 && Height is > 0 and <= 4096 && Width * Height <= 4096 * 2160;
    internal string Label => Test ? "Тестовый сигнал" : Name.Replace(@"\\.\", "") +
        (Ultax ? "  ·  ULTAX" : (Flags & 1) != 0 ? "  ·  основной" : "");
    internal (int Width, int Height) Fit(int limit) => VideoQuality.Fit(Width, Height, limit);
}

internal static class VideoDevice
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Screen
    {
        public nint Handle;
        public int Width, Height, Flags, X, Y;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Path;
    }

    [DllImport("UltaxVideo")] internal static extern SafeFileHandle UltaxAttach();
    [DllImport("UltaxVideo")] internal static extern int UltaxHasAdapter();
    [DllImport("UltaxVideo")] private static extern int UltaxScreensV2([Out] Screen[] screens, int count);
    [DllImport("UltaxVideo", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern nint UltaxCapture(nint monitor, string path, int width, int height);
    [DllImport("UltaxVideo")] internal static extern int UltaxReadCapture(nint capture, [Out] byte[] buffer, int capacity);
    [DllImport("UltaxVideo")] internal static extern void UltaxEndCapture(nint capture);

    internal static Display[] List()
    {
        var result = new Screen[32];
        int count = UltaxScreensV2(result, result.Length);
        if (count < 0) throw new IOException("Не удалось получить список экранов.");
        return result.Take(count).Select(s =>
            new Display(s.Handle, s.Width, s.Height, s.Flags, s.Name, s.Title, s.Path, s.X, s.Y)).ToArray();
    }
}

internal sealed class VideoFailure(string message) : Exception(message);

internal sealed class VideoFrameTimeout(int sequence, bool awaitingAck) : TimeoutException(awaitingAck
    ? $"Кадр {sequence} отправлен. ПК B не подтвердил показ в срок. Снизьте качество трансляции."
    : $"Не удалось отправить кадр {sequence} за 5 с. Проверьте сеть или снизьте качество трансляции.")
{
    internal bool AwaitingAck => awaitingAck;
}

internal static class VideoStream
{
    internal const int MaxBytes = 4 * 1024 * 1024;

    internal static void DrawPattern(byte[] pixels, int width, int height, int tick)
    {
        ReadOnlySpan<int> colors = [0xeeeeee, 0xe0d650, 0x55d3db, 0x58be88, 0xd361bf, 0xe46262, 0x445ccd, 0x17191f];
        var target = MemoryMarshal.Cast<byte, int>(pixels.AsSpan());
        for (int x = 0; x < width; x++)
            target[x] = colors[x * colors.Length / width];
        for (int y = 1; y < height; y++) target[..width].CopyTo(target.Slice(y * width, width));
        if (width <= 60 || height < 80) return;
        target.Slice(width * (height - 80), width * 80).Fill(0x121418);
        int left = (int)(tick * 13L % (width - 60));
        for (int y = height - 55; y < height - 25; y++) target.Slice(y * width + left, 60).Fill(0xf2c681);
    }

    internal static byte[] Encode(BitmapSource source, VideoRoute route)
    {
        if (!route.Valid) throw new InvalidDataException();
        if (source.PixelWidth != route.Width || source.PixelHeight != route.Height)
            source = new TransformedBitmap(source, new ScaleTransform((double)route.Width / source.PixelWidth,
                (double)route.Height / source.PixelHeight));
        var jpeg = new JpegBitmapEncoder { QualityLevel = 82 };
        jpeg.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        jpeg.Save(stream);
        if (stream.Length > route.FrameLimit) throw new VideoFailure("Кадр слишком большой. Снизьте разрешение.");
        return stream.ToArray();
    }

    // Permit only the baseline format emitted by our encoder. Limit the raster
    // before handing compressed bytes to WIC, independently of the wire length.
    private static bool MatchesRaster(ReadOnlySpan<byte> data, VideoRoute route)
    {
        if (!route.Valid || data.Length < 12 || data.Length > route.FrameLimit || data[0] != 0xff || data[1] != 0xd8 ||
            data[^2] != 0xff || data[^1] != 0xd9) return false;
        bool found = false;
        int i = 2;
        while (i + 4 <= data.Length)
        {
            if (data[i++] != 0xff) return false;
            int marker = data[i++];
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
            if (length < 2 || length > data.Length - i) return false;
            if (marker == 0xda) return found;
            if (marker == 0xc0)
            {
                if (found || length != 17 || data[i + 2] != 8 || data[i + 7] != 3 ||
                    BinaryPrimitives.ReadUInt16BigEndian(data[(i + 3)..]) != route.Height ||
                    BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]) != route.Width) return false;
                found = true;
            }
            else if (marker is not (0xdb or 0xc4 or 0xdd or >= 0xe0 and <= 0xef)) return false;
            i += length;
        }
        return false;
    }

    internal static BitmapSource Decode(byte[] bytes, VideoRoute route)
    {
        if (!MatchesRaster(bytes, route)) throw new InvalidDataException();
        using var input = new MemoryStream(bytes, false);
        var jpeg = new JpegBitmapDecoder(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        var frame = jpeg.Frames.Single();
        if (frame.PixelWidth != route.Width || frame.PixelHeight != route.Height) throw new InvalidDataException();
        frame.Freeze();
        return frame;
    }

    internal static Task Send(Stream stream, Display display, VideoRoute route, Action ready, CancellationToken ct,
        int mbps = 8, Action<VideoSample>? report = null, Action<VideoState>? changed = null, VideoLimit? limit = null) =>
        Task.Factory.StartNew(() => CaptureLoop(stream, display, route, ready, ct, mbps, report, changed, limit), ct,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void CaptureLoop(Stream stream, Display display, VideoRoute route, Action ready, CancellationToken ct,
        int mbps, Action<VideoSample>? report, Action<VideoState>? changed, VideoLimit? limit)
    {
        if (!display.Available || !route.Valid || !route.Accepted) throw new InvalidOperationException();
        using var format = new VideoNegotiation();
        bool adaptive = Pairing.CanResize(stream);
        if (route.Width > display.Width || route.Height > display.Height || !adaptive && !route.FullHd)
            throw new InvalidDataException("Video size exceeds source or protocol.");
        var quality = new VideoQuality(route);
        var state = format.Configure(stream, quality, mbps, ct);
        // Keep the original raster across format changes. The test signal also
        // exercises the real downscaler instead of drawing a cheaper source.
        int width = display.Test ? route.Width : display.Width;
        int height = display.Test ? route.Height : display.Height;
        var pixels = new byte[width * height * 4];
        WriteableBitmap? source = null;
        bool repaint = false;
        void Reconfigure()
        {
            state = format.Configure(stream, quality, mbps, ct);
            repaint = true;
        }
        ct.ThrowIfCancellationRequested();
        nint capture = display.Test ? 0 :
            VideoDevice.UltaxCapture(display.Handle, display.Path, display.Width, display.Height);
        if (!display.Test && capture == 0)
            throw new VideoFailure("Захват недоступен. Проверьте экран и разрешения Windows.");
        try
        {
            var timer = Stopwatch.StartNew();
            long lastSent = 0;
            int sequence = 0;
            bool started = false;
            while (!ct.IsCancellationRequested)
            {
                if (adaptive && started && !repaint && limit != null && quality.SetLimit(limit.Step))
                    Reconfigure();
                long start = timer.ElapsedMilliseconds;
                long timestamp = Stopwatch.GetTimestamp();
                int result = 1;
                if (display.Test) DrawPattern(pixels, width, height, sequence);
                else result = VideoDevice.UltaxReadCapture(capture, pixels, pixels.Length);
                if (result < 0 || !started && result == 0 && start >= 5000)
                    throw new VideoFailure("Экран недоступен. Обновите список экранов.");
                if (result > 0 || repaint || started && start - lastSent >= 1000)
                {
                    ReadOnlyMemory<byte> data = default;
                    try
                    {
                        if (result > 0 || repaint)
                        {
                            if (format.Codec != null) data = format.Codec.Encode(pixels, width, height);
                            else
                            {
                                source ??= new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                                source.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
                                data = Encode(source, state.Size);
                            }
                        }
                    }
                    catch (VideoFailure) when (adaptive && (format.Codec != null ?
                        quality.CodecFailed(format.Mode) : quality.Reduce(VideoReason.FrameSize)))
                    {
                        Reconfigure();
                        continue;
                    }
                    double localMs = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
                    bool shown = SendFrame(stream, route.Id, ++sequence, data, ct).GetAwaiter().GetResult();
                    if (!shown)
                    {
                        if (!adaptive || !quality.CodecFailed(format.Mode)) throw new VideoFailure("Кодек на ПК B недоступен.");
                        Reconfigure();
                        continue;
                    }
                    // Only publish the new format once B has displayed its first frame.
                    if (!started || repaint) changed?.Invoke(state);
                    repaint = false;
                    lastSent = timer.ElapsedMilliseconds;
                    double elapsed = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
                    report?.Invoke(new(format.Mode, sequence, data.Length, elapsed));
                    if (!started) { started = true; ready(); }
                    if (adaptive && data.Length > 0 && quality.Sample(elapsed, localMs, format.FrameRate))
                    {
                        Reconfigure();
                        continue;
                    }
                }
                int remaining = (int)Math.Ceiling(1000.0 / format.FrameRate - Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds);
                if (remaining > 0 && ct.WaitHandle.WaitOne(remaining)) break;
            }
        }
        finally
        {
            if (capture != 0) VideoDevice.UltaxEndCapture(capture);
            Array.Clear(pixels);
        }
    }

    internal static async Task<bool> SendFrame(Stream stream, int id, int sequence, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(5000);
        var token = deadline.Token;
        var header = new byte[Frame.Length];
        new Frame(Op.VideoFrame, id, sequence, data.Length).Write(header);
        bool awaitingAck = false;
        try
        {
            await stream.WriteAsync(header, token).ConfigureAwait(false);
            if (data.Length > 0) await stream.WriteAsync(data, token).ConfigureAwait(false);
            awaitingAck = true;
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new VideoFrameTimeout(sequence, awaitingAck);
        }
        var reply = Frame.Read(header);
        if (reply == new Frame(Op.VideoAck, id, sequence)) return true;
        if (Pairing.CanResize(stream) && reply == new Frame(Op.VideoAck, id, sequence, 1)) return false;
        throw new InvalidDataException();
    }

    internal static Task Receive(Stream stream, VideoRoute route, Func<BitmapSource, Task> show, CancellationToken ct,
        Action<VideoMode>? selected = null, bool allowH264 = true, Action<VideoState>? changed = null,
        Action<VideoSample>? report = null) =>
        Task.Factory.StartNew(() => ReceiveLoop(stream, route, show, ct, selected, allowH264, changed, report), ct,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void ReceiveLoop(Stream stream, VideoRoute route, Func<BitmapSource, Task> show, CancellationToken ct,
        Action<VideoMode>? selected, bool allowH264, Action<VideoState>? changed, Action<VideoSample>? report)
    {
        if (!route.Valid || !route.Accepted) throw new InvalidOperationException();
        using var format = new VideoNegotiation();
        bool adaptive = Pairing.CanResize(stream);
        if (!adaptive && !route.FullHd) throw new InvalidDataException();
        var quality = new VideoQuality(route);
        VideoState? state = null;
        if (!adaptive)
        {
            format.Receiver(stream, route, ct, allowH264);
            state = new(route, format.Mode, VideoReason.Requested);
        }
        var header = new byte[Frame.Length];
        int sequence = 1, changes = 0;
        bool first = true;
        while (true)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(first ? 15000 : 6500);
            var token = deadline.Token;
            stream.ReadExactlyAsync(header, token).AsTask().GetAwaiter().GetResult();
            var message = Frame.Read(header);
            if (adaptive && message.Kind == Op.VideoSize)
            {
                if (++changes > quality.Steps.Length + 1) throw new InvalidDataException("Excessive format changes");
                state = format.Resize(stream, quality, message, ct, allowH264);
                first = true;
                continue;
            }
            if (state is not VideoState current || message.Kind != Op.VideoFrame || message.Id != route.Id ||
                message.X != sequence || message.Y < 0 || message.Y > current.Size.FrameLimit || first && message.Y == 0)
                throw new InvalidDataException();
            long start = Stopwatch.GetTimestamp();
            int retry = 0;
            if (message.Y > 0)
            {
                var data = new byte[message.Y];
                stream.ReadExactlyAsync(data, token).AsTask().GetAwaiter().GetResult();
                try
                {
                    var image = format.Codec == null ? Decode(data, current.Size) : format.Codec.Decode(data, false);
                    if (first) { selected?.Invoke(format.Mode); changed?.Invoke(current); }
                    show(image).WaitAsync(token).GetAwaiter().GetResult();
                    first = false;
                    changes = 0;
                }
                catch (VideoFailure) when (adaptive && format.Codec != null)
                {
                    retry = 1;
                    state = null;
                    first = true;
                }
            }
            token.ThrowIfCancellationRequested();
            if (retry == 0) report?.Invoke(new(format.Mode, sequence, message.Y, Stopwatch.GetElapsedTime(start).TotalMilliseconds));
            new Frame(Op.VideoAck, route.Id, sequence++, retry).Write(header);
            stream.WriteAsync(header, token).AsTask().GetAwaiter().GetResult();
        }
    }
}
