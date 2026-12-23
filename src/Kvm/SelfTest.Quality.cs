using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;

namespace Ultax;

internal static partial class SelfTest
{
    private static void CheckQuality()
    {
        var route = new VideoRoute(4, 3840, 2160, true);
        var q = new VideoQuality(route);
        Verify(q.Steps.Select(s => s.Height).SequenceEqual(VideoQuality.Levels.Reverse()) &&
            q.Steps.All(s => s.Valid && s.Width % 2 == 0 && s.Height % 2 == 0) &&
            q.Steps[^1].Width == 256 && VideoQuality.Fit(2160, 3840, 1440) == (1440, 2560) &&
            VideoQuality.Fit(3440, 1440, 1080) == (1920, 804) && VideoQuality.Fit(800, 600, 0) == (800, 600),
            "144p to UHD ladder preserves portrait, wide and small screens");
        Verify(VideoQuality.Ceiling(0, false) == 1080 && VideoQuality.Ceiling(2160, true) == 2160 &&
            !new VideoRoute(4, 2161, 2161).Valid && !new VideoRoute(4, 3841, 2160).Valid &&
            q.Steps.All(s => new Settings(Resolution: s.Height).Valid) &&
            VideoQuality.Bitrate(route, -1) == 32 && VideoQuality.Bitrate(q.Steps[^1], 48) <= 2,
            "quality and bitrate limits respect the profile and old peer");
        Verify(!q.Sample(700, 680, 30) && !q.Sample(12, 6, 30), "slow codec warm-up ignored");
        bool Run(int count, int elapsed, int work)
        {
            for (int i = 0; i < count; i++) if (q.Sample(elapsed, work, 30)) return true;
            return false;
        }
        Verify(!Run(24, 42, 30) && Run(27, 42, 30) && q.Current.Height == 1440 &&
            q.Reason == VideoReason.Encoding, "two slow intervals reduce encoder load one step");
        Verify(!Run(225, 10, 5) && Run(18, 10, 5) && q.Current == route &&
            q.Reason == VideoReason.Recovered, "recovery requires eight fast intervals");
        Verify(q.SetLimit(4) && q.Current.Height == 720 && !Run(330, 12, 8) && q.Current.Height == 720 &&
            !q.SetLimit(-1) && !q.SetLimit(9) && q.SetLimit(0) && q.Current == route,
            "live limit caps automatic increases and can be removed");
        Verify(q.CodecFailed(VideoMode.Software) && !Run(300, 10, 5) && q.Current.Height == 1440,
            "unsupported encoder size never retried during the stream");
        while (q.Reduce(VideoReason.Throughput)) { }
        Verify(q.Current.Height == 144 && !Run(40, 150, 20), "overload at 144p cannot shrink frames further");
        using var format = new VideoNegotiation();
        foreach (var header in new Frame[] { new(Op.VideoSize, 4, 1920, 1080), new(Op.VideoSize, 4, 960, 411),
            new(Op.VideoSize, 4, 255 << 16 | 256, 144), new(Op.VideoSize, 3, 256, 144) })
        {
            try
            {
                format.Resize(Stream.Null, new(q.Steps[4]), header, CancellationToken.None, true);
                throw new InvalidOperationException("Invalid video change accepted");
            }
            catch (InvalidDataException) { }
        }
        Verify(true, "receiver rejects unapproved sizes, reasons and routes before decode");
    }

    private static async Task CheckVariableVideo(PairedConnection left, PairedConnection right, CancellationToken ct)
    {
        var ip = IPAddress.Loopback;
        async Task Run(VideoRoute route, int rate, bool delay)
        {
            int port = TestPort();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(TimeSpan.FromSeconds(23));
            var server = Pairing.OpenVideo(right, false, route, ip, ip, stop.Token, port);
            using var tx = await Pairing.OpenVideo(left, true, route, ip, ip, stop.Token, port);
            using var rx = await server;
            if (!Pairing.CanResize(tx) || !Pairing.CanResize(rx)) throw new InvalidDataException();
            var seen = new List<VideoState>();
            int frames = 0;
            var receive = VideoStream.Receive(rx, route, image =>
            {
                var size = seen[^1].Size;
                if (image.PixelWidth != size.Width || image.PixelHeight != size.Height) throw new InvalidDataException();
                ++frames;
                return delay && seen.Count == 1 ? Task.Delay(100, stop.Token) : Task.CompletedTask;
            }, stop.Token, changed: seen.Add);
            var sent = new List<VideoState>();
            var limit = new VideoLimit();
            var steps = new VideoQuality(route).Steps;
            var send = VideoStream.Send(tx, Display.Pattern, route, () => { }, stop.Token, rate, sample =>
            {
                if (delay)
                {
                    if (sent[^1].Reason == VideoReason.Recovered) stop.Cancel();
                }
                else if (rate == 0 && sample.Sequence <= steps.Length) limit.Step = sample.Sequence % steps.Length;
                else if (rate == 0 || sample.Sequence == 2) stop.Cancel();
            }, sent.Add, limit);
            await Task.WhenAny(send, receive);
            stop.Cancel();
            try { await Task.WhenAll(send, receive); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            Verify(frames >= 2 && seen.SequenceEqual(sent) && seen.Count > 0 &&
                (delay ? seen[0].Size == route && seen.Count == 3 && seen[1].Size.Height == 144 &&
                    seen[1].Reason == VideoReason.Throughput && seen[2].Size == route &&
                    seen[2].Reason == VideoReason.Recovered
                 : rate == 0 ? seen.Select(s => s.Size).SequenceEqual(steps.Append(route)) :
                    seen[0].Size == route || seen[0].Reason == VideoReason.Codec),
                delay ? "live TLS video steps 240p to 144p and back without reconnecting" :
                $"UHD test source over TLS, received {seen[0].Size.Width}x{seen[0].Size.Height} {seen[0].Mode}");
            if (!delay && rate == 0)
                Verify(seen.Count == 10, "all nine rasters from 4K through 144p and back in a single TLS session");
        }
        await Run(new(1, 3840, 2160, true), -1, false);
        await Run(new(2, 3840, 2160, true), 0, false);
        await Run(new(3, 426, 240, true), 0, true);
    }
}

public partial class MainWindow
{
    internal static void CheckQualityUI()
    {
        var window = new MainWindow(true);
        Button Find(string name) => window.Body.Children.OfType<Border>()
            .SelectMany(card => ((StackPanel)card.Child).Children.OfType<WrapPanel>())
            .SelectMany(row => row.Children.OfType<Button>())
            .Single(button => button.Content as string == name);
        void Click(string name)
        {
            var button = Find(name);
            if (!button.IsEnabled) throw new InvalidOperationException(name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        window.PreviewPage(54);
        foreach (int level in VideoQuality.Levels)
        {
            Click(VideoQuality.Label(level));
            if (window.book.Defaults.Resolution != level) throw new InvalidOperationException("Missing video preference");
        }
        Click("32 Мбит/с");
        Click("Начать показ");
        if (window.link!.Video is not { Width: 3840, Height: 2160, Accepted: false } ||
            window.book.Defaults.VideoMbps != 32) throw new InvalidOperationException("Incorrect UHD offer");
        window.link.Dispose();
        window.PreviewPage(21);
        var auto = Find("Авто");
        Click("256 × 144");
        if (window.liveLimit!.Step == 0 || window.book.Defaults.Resolution != 2160)
            throw new InvalidOperationException("Temporary limit altered profile");
        window.activeFormat = new(new(1, 256, 144, true), VideoMode.Jpeg, VideoReason.Manual);
        window.updateVideoFormat!();
        var status = (StackPanel)((Border)window.Body.Children[0]).Child;
        if (Find("Авто") != auto || !status.Children.OfType<TextBlock>().Any(t =>
            t.Text.Contains("256 × 144") && t.Text.Contains("JPEG")))
            throw new InvalidOperationException("Updating live quality replaced the controls or left stale format text");
        Console.WriteLine("PASS live quality change updates the format without replacing focused controls");
        Click("Авто");
        if (window.liveLimit.Step != 0) throw new InvalidOperationException("Cannot restore Auto");
        window.link!.Dispose();
        window.PreviewPage(24);
        if (Find(VideoQuality.Label(2160)).IsEnabled || Find("48 Мбит/с").IsEnabled)
            throw new InvalidOperationException("Legacy limits");
        window.link!.Dispose();
        Console.WriteLine("PASS WPF quality menu, UHD offer, live cap, Auto and old peer limits");
    }
}
