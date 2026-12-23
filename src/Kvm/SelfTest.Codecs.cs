using System.Diagnostics;
using System.IO;
using System.Net;
using System.Windows;

namespace Ultax;

internal static partial class SelfTest
{
    internal static Task Benchmark() => Session(true, version: 12, benchmark: true);

    private static void CheckCodecs()
    {
        var route = new VideoRoute(1, 1280, 720, true);
        Verify(H264.Open(H264.Software, route with { Width = 1279 }) == null &&
            H264.Open(H264.Software, route, 0) == null, "unsupported H.264 geometry and bitrate rejected");
        foreach (var item in new byte[][] { [0,0,1,0x65,0x80], [0,0,1,0x67,0x42,0,31,0], [0,0,1,0xff,0] })
        {
            try { H264.Validate(item, route, true); throw new InvalidOperationException("Bad probe accepted"); }
            catch (InvalidDataException) { }
        }
        Verify(true, "probe requires Baseline dimensions, parameter sets and an IDR slice");
        int count = H264.HardwareCount();
        for (int kind = H264.Software; kind < count; ++kind)
        {
            using var enc = H264.Open(kind, route);
            if (enc == null)
            {
                Console.WriteLine($"INFO H.264 encoder {kind} unavailable");
                continue;
            }
            using var dec = H264.Open(H264.Decoder, route);
            if (dec == null) { Console.WriteLine("INFO Windows H.264 decoder unavailable"); break; }
            var sample = new byte[4];
            byte[] data = new byte[16];
            for (int i = 0; i < 3; ++i)
            {
                int level = 50 + i * 70;
                Array.Fill(data, (byte)level);
                byte[] compressed = enc.Encode(data, 2, 2).ToArray();
                if (i == 0)
                {
                    try
                    {
                        H264.Validate(compressed, route with { Width = 640 }, true);
                        throw new InvalidOperationException("Mismatched H.264 raster accepted");
                    }
                    catch (InvalidDataException) { }
                }
                var decoded = dec.Decode(compressed, i == 0);
                decoded.CopyPixels(new Int32Rect(640, 360, 1, 1), sample, 4, 0);
                if (!decoded.IsFrozen || Math.Abs(level - sample[1]) > 12)
                    throw new InvalidOperationException("H.264 changed or reordered the test pixels");
            }
            Verify(true, $"H.264 {(kind < 0 ? "software" : "hardware " + kind)} encoder and decoder round trip");
        }
    }

    private static async Task MeasureVideo(PairedConnection left, PairedConnection right, int width, int mbps,
        CancellationToken ct, bool legacy = false, bool noDecoder = false)
    {
        var route = new VideoRoute(1, width, (int)Math.Round(width * 9.0 / 32) * 2, true);
        var display = Display.Pattern with { Width = route.Width, Height = route.Height };
        int port = TestPort();
        var local = IPAddress.Loopback;
        var server = Pairing.OpenVideo(right, false, route, local, local, ct, port, legacy);
        var client = Pairing.OpenVideo(left, true, route, local, local, ct, port);
        await Task.WhenAll(server, client);
        using var tx = client.Result;
        using var rx = server.Result;
        if (Pairing.CanNegotiate(tx) == legacy || Pairing.CanNegotiate(rx) == legacy) throw new InvalidDataException();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        const int warmup = 5;
        int total = legacy || noDecoder ? 3 : warmup + (width == 3840 && mbps != 0 ? 160 : 45);
        var samples = new List<(VideoState State, VideoSample Sample, long Time)>();
        VideoState sent = default, seen = default;
        VideoMode? selected = null;
        int images = 0;
        var receive = VideoStream.Receive(rx, route, image =>
        {
            if (image.PixelWidth != seen.Size.Width || image.PixelHeight != seen.Size.Height) throw new InvalidDataException();
            var pixel = new byte[4];
            image.CopyPixels(new Int32Rect(10, 10, 1, 1), pixel, 4, 0);
            if (pixel[0] < 190) throw new InvalidDataException("Test pattern stripe not found");
            ++images;
            return Task.CompletedTask;
        }, stop.Token, mode => selected = mode, !noDecoder, state => seen = state);
        var send = VideoStream.Send(tx, display, route, () => { }, stop.Token, mbps, sample =>
        {
            samples.Add((sent, sample, Stopwatch.GetTimestamp()));
            if (samples.Count == total) stop.Cancel();
        }, state => sent = state);
        await Task.WhenAny(send, receive);
        stop.Cancel();
        try { await Task.WhenAll(send, receive); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        if (samples.Count != total || images != total || samples.Any(s => s.Sample.Mode != s.State.Mode) || seen != sent)
            throw new InvalidOperationException("Video negotiation or delivery failed");
        if (legacy || noDecoder)
        {
            Verify(selected == VideoMode.Jpeg, legacy ? "0.0.5 video protocol retains JPEG" :
                "decoder refusal permits JPEG on the same TLS stream");
            return;
        }
        for (int i = warmup; i < total;)
        {
            var state = samples[i].State;
            var frames = samples.Skip(i).TakeWhile(x => x.State == state).Select(x => x.Sample).ToArray();
            double seconds = Stopwatch.GetElapsedTime(samples[i - 1].Time, samples[i + frames.Length - 1].Time).TotalSeconds;
            var times = frames.Select(s => s.Milliseconds).Order().ToArray();
            Console.WriteLine(FormattableString.Invariant(
                $"BENCH {width}x{route.Height} -> {state.Size.Width}x{state.Size.Height} {state.Mode} {state.Reason} frames={frames.Length} fps={frames.Length / seconds:F1} p50={times[times.Length / 2]:F2}ms p95={times[(int)Math.Ceiling(times.Length * .95) - 1]:F2}ms payload={frames.Sum(s => (long)s.Bytes) * 8 / seconds / 1e6:F3}Mbps"));
            i += frames.Length;
        }
    }
}
