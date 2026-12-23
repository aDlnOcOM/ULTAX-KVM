using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ultax;

internal readonly record struct CaptureCheck(string Source, int Width, int Height, VideoMode Mode,
    long OpenMs, long FrameMs, long EncodeMs, int Bytes)
{
    internal string Description => $"{Source} · {Width} × {Height} · " +
        (Mode == VideoMode.Jpeg ? "JPEG" : Mode == VideoMode.Hardware ? "H.264 на GPU" : "H.264 на CPU") +
        $"\nЗапуск {OpenMs} мс · первый кадр {FrameMs} мс · кодирование {EncodeMs} мс · {Bytes:N0} байт";
}

internal static class ScreenCapture
{
    internal static nint Open(Display display)
    {
        var capture = VideoDevice.UltaxCapture(display.Handle, display.Path, display.Width, display.Height);
        if (capture == 0)
        {
            int error = Marshal.GetLastPInvokeError();
            throw new VideoFailure($"Windows не запустила захват {display.Label} (0x{error:X8}). Проверьте выбор экрана и разрешения.");
        }
        return capture;
    }

    internal static VideoFailure NoFrame() =>
        new("Windows не передала первый кадр за 5 с. Обновите список экранов и проверьте источник.");

    internal static int Read(nint capture, byte[] pixels, CancellationToken ct) =>
        ReadUntilReady(() => VideoDevice.UltaxReadCapture(capture, pixels, pixels.Length), ct);

    internal static int ReadUntilReady(Func<int> read, CancellationToken ct, int timeoutMs = 2000)
    {
        long start = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int result = read();
            if (result is 0 or 1) return result;
            if (result != 2)
                throw new VideoFailure($"Не удалось прочитать кадр с экрана (0x{result:X8}). Обновите список экранов.");
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= timeoutMs)
                throw new VideoFailure("Видеокарта не подготовила кадр за 2 с. Проверьте нагрузку на GPU.");
            if (spin.NextSpinWillYield) ct.WaitHandle.WaitOne(1);
            else spin.SpinOnce();
        }
    }

    // All capture and codec handles are opened, used and closed on one MTA
    // worker. Only measurements cross the worker boundary, never pixels.
    internal static Task<CaptureCheck> Check(Display display, int ceiling, int mbps, CancellationToken ct) =>
        Task.Factory.StartNew(() => CheckOne(display, ceiling, mbps, ct), ct,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static CaptureCheck CheckOne(Display display, int ceiling, int mbps, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!display.Available) throw new VideoFailure("Экран недоступен. Обновите список экранов.");
        var (width, height) = display.Fit(ceiling);
        var route = new VideoRoute(1, width, height, true);
        int w = display.Test ? width : display.Width, h = display.Test ? height : display.Height;
        byte[] pixels = new byte[w * h * 4];
        var timer = Stopwatch.StartNew();
        nint capture = display.Test ? 0 : Open(display);
        long opened = timer.ElapsedMilliseconds;
        try
        {
            try
            {
                if (display.Test) VideoStream.DrawPattern(pixels, w, h, 0);
                else while (Read(capture, pixels, ct) == 0)
                {
                    if (timer.ElapsedMilliseconds - opened >= 5000) throw NoFrame();
                    ct.WaitHandle.WaitOne(10);
                }
            }
            finally { if (capture != 0) VideoDevice.UltaxEndCapture(capture); }

            ct.ThrowIfCancellationRequested();
            long acquired = timer.ElapsedMilliseconds;
            using var format = new VideoNegotiation();
            format.TryEncoder(route, VideoQuality.Bitrate(route, mbps), ct);
            int bytes;
            if (format.Codec != null) bytes = format.Codec.Encode(pixels, w, h).Length;
            else
            {
                var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, w * 4);
                var jpeg = VideoStream.Encode(bitmap, route);
                bytes = jpeg.Length;
                Array.Clear(jpeg);
            }
            ct.ThrowIfCancellationRequested();
            return new(display.Label, width, height, format.Mode, opened, acquired - opened,
                timer.ElapsedMilliseconds - acquired, bytes);
        }
        finally { Array.Clear(pixels); }
    }
}
