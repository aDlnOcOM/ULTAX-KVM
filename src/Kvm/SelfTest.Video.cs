using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ultax;

internal static partial class SelfTest
{
    private static async Task CheckVideo()
    {
        CheckQuality();
        int polls = 0;
        Verify(ScreenCapture.ReadUntilReady(() => ++polls < 4 ? 2 : 1, CancellationToken.None) == 1 && polls == 4,
            "busy GPU readback retries the same frame");
        using (var stop = new CancellationTokenSource())
        {
            try
            {
                ScreenCapture.ReadUntilReady(() => { stop.Cancel(); return 2; }, stop.Token);
                throw new InvalidOperationException("GPU cancellation ignored");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        try
        {
            ScreenCapture.ReadUntilReady(() => 2, CancellationToken.None, 0);
            throw new InvalidOperationException("GPU timeout ignored");
        }
        catch (VideoFailure e) when (e.Message.Contains("GPU")) { }
        Verify(true, "GPU wait supports cancellation and reports a device timeout separately from the video port");
        var localTest = await ScreenCapture.Check(Display.Pattern, 720, 0, CancellationToken.None);
        Verify(localTest is { Width: 1280, Height: 720, Mode: VideoMode.Jpeg, Bytes: > 0 },
            "offline source check encodes one 720p JPEG frame without a link");
        var localAuto = await ScreenCapture.Check(Display.Pattern, 720, -1, CancellationToken.None);
        Verify(localAuto.Bytes > 0 && localAuto.Width == 1280, $"local automatic codec probe · {localAuto.Mode}");
        var screens = VideoDevice.List();
        Verify(screens.All(s => !s.Test && s.Width > 0 && s.Height > 0 && s.Name.Length > 0) &&
            VideoDevice.UltaxHasAdapter() is 0 or 1 && VideoDevice.UltaxCapture(0, "", 0, 0) == 0 &&
            VideoDevice.UltaxReadCapture(0, [], 0) < 0, "display inventory and missing monitor rejected without capture");
        var portrait = new Display(1, 1440, 2560, 0, "DISPLAY1", "", "a");
        var desktop = portrait with { Flags = 1 };
        var target = new Display(2, 1920, 1080, 10, "DISPLAY2", "ULTAX", "b", -1920, 250);
        await CheckModes(desktop, target);
        var plan = new VirtualDisplay([desktop]);
        Verify(plan.Available && !new VirtualDisplay([desktop, target]).Available &&
            !new VirtualDisplay([desktop with { Path = "" }]).Available, "virtual attach requires a known initial layout");
        Verify(plan.Observe([desktop]) == null && plan.Observe([desktop, target with { Flags = 2 }]) == null &&
            plan.Observe([desktop, target with { Flags = 14 }]) == null &&
            plan.Observe([desktop, target with { Path = "a" }]) == null &&
            plan.Observe([desktop with { Flags = 0 }, target with { Flags = 11 }]) == null,
            "duplicate, foreign, missing and reassigned displays never become a source");
        Verify(plan.Observe([desktop, target]) == null && plan.Observe([desktop]) == null &&
            plan.Observe([target, desktop]) == null && plan.Observe([desktop, target]) == target,
            "stable ULTAX endpoint selected across reordered snapshots");
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try
            {
                await plan.WaitForTarget(() => throw new InvalidOperationException(), canceled.Token);
                throw new InvalidOperationException("Virtual monitor request was not canceled");
            }
            catch (OperationCanceledException) { Verify(true, "canceled display request never polls or starts video"); }
        }
        Verify(portrait.Fit(1080) == (1080, 1920) && portrait.Fit(720) == (720, 1280) &&
            (portrait with { Flags = 4 }).Available == false && !(portrait with { Path = "" }).Available &&
            (Display.Pattern with { Width = 1280, Height = 720 }).Fit(1080) == (1280, 720),
            "portrait scaling, no upscale, ambiguous outputs blocked");

        using var a = new Link(true, new FakeInput());
        using var b = new Link(false, new FakeInput());
        Verify(!a.OfferVideo(1280, 720), "legacy session cannot start video");
        a.EnableVideo(true);
        b.EnableVideo(true);
        a.Request();
        Verify(!a.OfferVideo(1280, 720), "pending KVM grant blocks screen sharing");
        a.Return();
        Verify(!a.OfferVideo(3840, 2160) && a.OfferVideo(1280, 720) && !a.Video.Accepted &&
            a.VideoToken(a.Video).IsCancellationRequested, "video requires bounded dimensions and local consent");
        var old = a.Video;
        a.StopVideo(old.Id);
        a.OfferVideo(1280, 720);
        a.Receive(old.Hello);
        a.Receive(a.Video.Hello with { X = 42 });
        Verify(!a.Video.Accepted, "wrong dimensions and late grants cannot start capture");
        a.Receive(a.Video.Hello);
        var lease = a.VideoToken(a.Video);
        a.Receive(new(Op.VideoStop, old.Id));
        Verify(!lease.IsCancellationRequested && a.Video.Accepted, "old stop cannot cancel current route");
        a.Dispose();
        Verify(lease.IsCancellationRequested, "lost control connection cancels capture");
        b.Receive(new(Op.Request, 1));
        b.Receive(new(Op.VideoOffer, 1, 1280, 720));
        Verify(!b.Video.Busy && !b.AcceptVideo(old), "remote input cannot accept video");
        b.Receive(new(Op.Release, 1));
        b.Receive(new(Op.VideoOffer, 2, 1280, 720));
        b.Receive(new(Op.Request, 2));
        Verify(!b.Active && !b.AcceptVideo(old) && b.AcceptVideo(b.Video), "only current offer can be accepted locally");

        var pixels = new byte[1280 * 720 * 4];
        VideoStream.DrawPattern(pixels, 1280, 720, 0);
        var image = BitmapSource.Create(1280, 720, 96, 96, PixelFormats.Bgr32, null, pixels, 1280 * 4);
        var route = new VideoRoute(7, 640, 360, true);
        byte[] jpeg = VideoStream.Encode(image, route);
        var frame = VideoStream.Decode(jpeg, route);
        var sample = new byte[4];
        frame.CopyPixels(new Int32Rect(10, 10, 1, 1), sample, 4, 0);
        Verify(frame.IsFrozen && frame.PixelWidth == 640 && frame.PixelHeight == 360 && sample[0] > 210,
            "scaled JPEG decodes with expected dimensions and test stripe");
        foreach (var invalid in new byte[][] { jpeg[..9], new byte[24], jpeg[..^2], VideoStream.Encode(image, b.Video) })
        {
            try { VideoStream.Decode(invalid, route); throw new Exception("Invalid raster accepted"); }
            catch (InvalidDataException) { }
        }
        Verify(true, "truncated, invalid and wrong-size JPEG rejected before decode");
        foreach (Frame packet in new Frame[] { new(Op.VideoFrame, 7, 1, VideoStream.MaxBytes + 1),
            new(Op.VideoFrame, 7, 1, 0), new(Op.VideoFrame, 8, 1, 12), new(Op.VideoFrame, 7, 2, 12) })
        {
            var header = new byte[Frame.Length];
            packet.Write(header);
            using var stream = new MemoryStream(header, false);
            try
            {
                await VideoStream.Receive(stream, route, _ => Task.CompletedTask, CancellationToken.None);
                throw new Exception("Invalid video header accepted");
            }
            catch (InvalidDataException) { }
        }
        Verify(true, "oversize, empty first frame, foreign route and out-of-order frame rejected");
    }

    private static async Task CheckVideoNetwork(Link a, Link b, PairedConnection left,
        PairedConnection right, CancellationToken ct)
    {
        a.EnableVideo(left.SupportsVideo);
        b.EnableVideo(right.SupportsVideo);
        Verify(a.Request() != 0, "KVM available before quick switch");
        await Until(() => a.Active && b.Active, ct);
        a.Return();
        a.OfferVideo(1280, 720);
        await Until(() => b.Video.Busy, ct);
        Verify(!a.Active && !b.Active && !b.Video.Accepted && b.Request() == 0 &&
            a.Audio.Live && b.Audio.Live, "KVM release arrives before video consent and audio stays live");
        b.StopVideo(b.Video.Id);
        await Until(() => !a.Video.Busy, ct);
        Verify(!a.Video.Accepted && !b.Video.Busy, "video rejection leaves control connection open");
        a.OfferVideo(1280, 720);
        await Until(() => b.Video.Busy, ct);
        Verify(a.Request() == 0 && b.AcceptVideo(b.Video), "KVM suspended until video ends");
        await Until(() => a.Video.Accepted, ct);
        var route = a.Video;
        var local = IPAddress.Loopback;
        int port = TestPort();
        var server = Pairing.OpenVideo(right, false, route, local, local, ct, port);
        var client = Pairing.OpenVideo(left, true, route, local, local, ct, port);
        await Task.WhenAll(server, client);
        using var sender = client.Result;
        using var viewer = server.Result;
        Verify(sender.IsMutuallyAuthenticated && viewer.IsMutuallyAuthenticated &&
            Pairing.CanNegotiate(sender) && Pairing.CanNegotiate(viewer), "independent pinned video TLS with format negotiation");
        var sending = a.VideoToken(route);
        var receiving = b.VideoToken(route);
        int frames = 0, acknowledged = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = VideoStream.Receive(viewer, route, async frame =>
        {
            if (frame.PixelWidth != 1280 || frame.PixelHeight != 720) throw new InvalidDataException();
            if (Interlocked.Increment(ref frames) == 1)
            {
                first.TrySetResult();
                await allow.Task.WaitAsync(ct);
            }
        }, receiving);
        VideoMode mode = VideoMode.Jpeg;
        var write = VideoStream.Send(sender, Display.Pattern, route, () => Interlocked.Increment(ref acknowledged),
            sending, report: sample => mode = sample.Mode);
        var progress = await Task.WhenAny(first.Task, write, read).WaitAsync(ct);
        await progress;
        Verify(frames == 1 && acknowledged == 0, "no first-frame confirmation until viewer accepts image");
        var text = new TaskCompletionSource<Delivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.TextArrived += value => text.TrySetResult(value);
        a.SetAccess(Share.Send);
        b.SetAccess(Share.Receive);
        // The last test left B in Both mode. Its old permission also allows
        // sending, but an offer using that obsolete epoch must be rejected.
        await Until(() => a.Access.Remote == Share.Receive && b.Access.Remote == Share.Send, ct);
        Verify(a.OfferText("Тест во время показа", 41, a.Access), "text queued while first video frame is pending");
        var copy = await text.Task.WaitAsync(ct);
        Verify(b.CanApply(copy) && copy.Text == "Тест во время показа" && acknowledged == 0 && frames == 1,
            "video backpressure does not delay authenticated clipboard delivery");
        b.Acknowledge(copy, true);
        allow.SetResult();
        await Until(() => Volatile.Read(ref frames) >= 3, ct);
        Verify(acknowledged == 1 && a.Audio.Live && b.Audio.Live,
            $"moving test signal ({mode}) and audio coexist, one startup acknowledgement");
        b.StopVideo(route.Id);
        await Until(() => sending.IsCancellationRequested && receiving.IsCancellationRequested, ct);
        try { await Task.WhenAll(write, read).WaitAsync(ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        Verify(write.IsCompleted && read.IsCompleted && !a.Video.Busy && !b.Video.Busy, "viewer stop releases both video workers");
        Verify(a.Access.Send && b.Access.Receive, "video stop preserves clipboard permissions");
        for (int i = 0; i < 5; ++i)
        {
            if (a.Request() == 0) throw new InvalidOperationException("Cannot return to KVM");
            await Until(() => a.Active && b.Active, ct);
            a.Return();
            if (!a.OfferVideo(1280, 720)) throw new InvalidOperationException("Cannot switch to video");
            await Until(() => b.Video.Busy, ct);
            if (b.Video.Accepted || b.AcceptVideo(route with { Accepted = false }) || !b.AcceptVideo(b.Video))
                throw new InvalidOperationException("Consent did not match current offer");
            await Until(() => a.Video.Accepted, ct);
            var current = a.VideoToken(a.Video);
            if (i % 2 == 0) a.StopVideo(a.Video.Id);
            else b.StopVideo(b.Video.Id);
            await Until(() => !a.Video.Busy && !b.Video.Busy, ct);
            if (!current.IsCancellationRequested || a.Active || b.Active) throw new InvalidOperationException();
        }
        Verify(a.Audio.Live && b.Audio.Live && a.Access.Send && b.Access.Receive,
            "five KVM/video cycles with independent consent, stop from either PC, audio and clipboard intact");
        a.SetAccess(Share.Off);
        b.SetAccess(Share.Off);
    }
}
