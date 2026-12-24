using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;

namespace Ultax;

// Only this project includes these partials. Move complete frames without Windows input.
internal sealed partial class Link
{
    internal void ExpireVideoOffer()
    {
        lock (gate) ExpireVideo(deadlineVideo);
    }

    internal int ForwardTo(Link peer)
    {
        int count = 0;
        while (output.TryRead(out var frame))
        {
            peer.Receive(frame, frame.Body);
            count++;
        }
        return count;
    }
}

internal sealed class LabApp : App
{
    protected override void OnStartup(StartupEventArgs e) { } // No normal startup, hooks or profile.
}

public partial class MainWindow
{
    // The preview window does not subscribe WatchEdge. Use the same timer with a
    // controlled callback, leaving the user's foreground, input and shell alone.
    internal void ProbeHidden(Link session, Action tick)
    {
        if (!previewOnly) throw new InvalidOperationException();
        link = session;
        tray = new TrayIcon(0, _ => true);
        var frame = new DispatcherFrame();
        int ticks = 0;
        var deadline = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        deadline.Tick += (_, _) => frame.Continue = false;
        watchEdge.Tick += (_, _) =>
        {
            tick();
            if (++ticks == 30) frame.Continue = false;
        };
        try
        {
            ShowActivated = false;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Top = -32000;
            WindowState = WindowState.Minimized;
            Show();
            watchEdge.Start();
            if (!HideInTray() || IsVisible) throw new InvalidOperationException("Simulated tray");
            deadline.Start();
            Dispatcher.PushFrame(frame);
            Console.WriteLine($"WPF preview hidden={!IsVisible} timer-ticks={ticks} protocol-roundtrips={ticks} connected={link == session && !session.IsClosed}");
            if (ticks != 30) throw new TimeoutException("Hidden window timer");
        }
        finally
        {
            watchEdge.Stop();
            deadline.Stop();
            tray.Dispose();
            tray = null;
            link = null;
            Close();
        }
    }
}

internal static partial class SelfTest
{
    private static void Require(bool condition, string context)
    {
        if (!condition) throw new InvalidOperationException(context);
    }

    [STAThread]
    public static int Main()
    {
        try
        {
            Console.WriteLine($"OS={Environment.OSVersion.Version} runtime={Environment.Version}");
            var app = new LabApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            ProbeReturn();
            ProbeGates();
            ProbeSettings();
            ProbeQueue();
            ProbeDispatcher();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            ProbeNetwork(stop.Token).GetAwaiter().GetResult();
            Console.WriteLine("END");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void ProbeReturn()
    {
        var input = new FakeInput();
        Link Side(bool control) => new(control, control ? new FakeInput() : input,
            mappedEdges: true, edgePairs: true, desktop: true)
            { SupportsDesk = true, SupportsFiles = true, SupportsAdaptive = true, SupportsMappedReturn = true,
                SupportsParallelMedia = true, MediaPorts = new() };
        using var a = Side(true);
        using var b = Side(false);
        void Exchange()
        {
            for (int i = 0; i < 20; i++)
                if (a.ForwardTo(b) + b.ForwardTo(a) == 0) return;
            throw new InvalidOperationException("Unexpected response loop");
        }

        ScreenSpec[] left = [new(1, 1, 0, 0, 1920, 1080)];
        ScreenSpec[] right = [new(2, 1, 0, 0, 2560, 1440)];
        a.PublishScreens(Simulated(left), left);
        b.PublishScreens(Simulated(right), right);
        Exchange();
        a.ConfigureDesk(DeskLayout.Create(left, right), new(Edge.Right, 0, 0), true);
        ParcelJob? inbound = null;
        b.ParcelOffered += job => inbound = job;
        foreach (var link in new[] { a, b })
        {
            link.EnableAudio(true);
            link.EnableVideo(true);
            link.SetAccess(Share.Both);
            link.SetInboxLimit(8192);
        }
        Exchange();
        Require(a.Edges.Ready && b.Edges.Ready && a.Access.Send, "Map and access");
        var entry = a.Edges.Rule!.Value with { RouteId = 1, Offset = 32768 };
        int returned = 0;
        a.ReturnOffered += (id, _, _, _) => returned = id;
        new MainWindow(true).ProbeHidden(a, () =>
        {
            int grant = a.Request(entry);
            Exchange();
            int before = input.Count;
            a.Send(Op.PixelMove, 2, 3);
            Exchange();
            b.OfferReturn(grant, 24000, routeId: 1);
            Exchange();
            Require(grant > 0 && returned == grant && input.Count == before + 1, "Hidden handoff");
            a.Return();
            Exchange();
        });
        foreach (bool manual in new[] { false, true })
        foreach (string scenario in new[] { "idle", "cancel-A", "cancel-B", "complete" })
        {
            int offers = 0;
            for (int i = 0; i < 100; i++)
            {
                int grant = a.Request(manual ? null : entry);
                Exchange();
                Require(grant > 0 && a.Active && b.Active, "Takeover");
                if (scenario != "idle")
                {
                    inbound = null;
                    var job = a.BeginParcel(a.Edges.Routes.ById(1)!, a.Desk.Revision, 19999, a.Access)
                        ?? throw new InvalidOperationException("Offer");
                    Exchange();
                    Require(inbound != null, "Accept");
                    if (scenario == "cancel-A") a.EndParcel(job, ParcelError.Cancelled);
                    if (scenario == "cancel-B") b.EndParcel(inbound!, ParcelError.Cancelled);
                    if (scenario == "complete")
                    {
                        b.EndParcel(inbound!, ParcelError.None);
                        a.EndParcel(job, ParcelError.None);
                    }
                    Exchange();
                }
                int before = input.Count;
                a.Send(Op.PixelMove, 5, 4);
                Exchange();
                Require(input.Count == before + 1 && b.Edges.Ready && b.Active, "Motion after transfer");
                b.OfferReturn(grant, 24000, routeId: 1);
                Exchange();
                if (returned == grant) offers++;
                a.Return();
                Exchange();
                Require(!a.Active && !b.Active && !input.Down, "Release");
            }
            Console.WriteLine($"handoff origin={(manual ? "manual" : "edge")} file={scenario} motion=100/100 return-offers={offers}/100 explicit-release=100/100");
        }
        foreach (var direction in new[] { AudioMode.Send, AudioMode.Listen })
        {
            var peer = direction == AudioMode.Send ? AudioMode.Listen : AudioMode.Send;
            int current = a.Request(entry);
            Exchange();
            Require(a.ChooseAudio(peer), "Audio request");
            Exchange();
            Require(!b.ChooseAudio(direction) && b.ChooseAudio(direction, true), "Local audio approval");
            Exchange();
            Require(a.Audio.Live && b.Audio.Live && b.Current.Id == current && current > 0, "Start while active");
            for (int i = 0; i < 100; ++i)
            {
                Require(a.OfferVideo(1280, 720), "Offer while active");
                Exchange();
                Require(!b.AcceptVideo(b.Video) && b.Video.Busy && !b.Video.Accepted, "No remote consent");
                a.Return();
                Exchange();
                current = a.Request(entry);
                Exchange();
                Require(b.Current.Id == current && current > 0 && b.Video.Busy, "Entry while pending");
                if (i % 4 == 0) b.StopVideo(b.Video.Id);
                else if (i % 4 == 1) a.StopVideo(a.Video.Id);
                else if (i % 4 == 2) b.ExpireVideoOffer();
                else
                {
                    Require(b.AcceptVideo(b.Video, true), "Local viewer approval");
                    Exchange();
                    Require(a.Video.Accepted && b.Video.Accepted, "Accepted");
                }
                Exchange();
                int before = input.Count;
                a.Send(Op.PixelMove, 4, 3);
                Exchange();
                b.OfferReturn(current, 24000, routeId: 1);
                Exchange();
                Require(input.Count == before + 1 && returned == current && a.Audio.Live && b.Audio.Live, "Parallel return");
                if (i % 4 == 3) a.StopVideo(a.Video.Id);
                Exchange();
                Require(!a.Video.Busy && !b.Video.Busy && a.Current.Id == current && b.Current.Id == current, "Grant preserved");
            }
            Require(b.ChooseAudio(AudioMode.Off), "Stop audio");
            Exchange();
            Require(a.Active && b.Active && !a.Audio.Live && !b.Audio.Live, "Audio stop");
            Console.WriteLine($"parallel B={direction} pending-entry=100/100 decline=25 cancel=25 expire=25 accept=25 motion-return=100/100 audio-stop-keeps-grant=True");
            a.Return();
            Exchange();
        }
        a.Request(entry);
        Exchange();
        a.Send(Op.Button, 0, 1);
        Exchange();
        Require(input.Down, "Pressed before inventory update");
        int originalPort = b.ControlPort;
        b.PublishScreens(Simulated(right), right);
        bool unchanged = b.IsClosed;
        int applied = input.Count;
        a.Send(Op.Button, 0, 1);
        b.PublishScreens(Simulated(right), [right[0] with { Scale = 150 }]);
        Exchange();
        Require(!a.Active && !b.Active && input.Count == applied && !input.Down, "Discard input from invalidated layout");
        Console.WriteLine($"receiver active-route closed-same-inventory={unchanged} closed-dpi-change={b.IsClosed} released={!input.Down} control-port-unchanged={originalPort == b.ControlPort}");
        a.ConfigureDesk(DeskLayout.Create(left, right), new(Edge.Right, 0, 0), true);
        Exchange();
        Require(a.Edges.Ready && b.Edges.Ready, "Restore after DPI update");
        a.Request();
        Exchange();
        Console.WriteLine($"receiver dpi-recovery stale-input=ignored map-ready={b.Edges.Ready} manual-return={a.CanReturnViaMap && b.CanReturnViaMap}");
    }

    private static void ProbeGates()
    {
        var gate = new EdgeGate();
        int? At(int x, long t) => gate.Sample(new(1920, 1080, x, 520), Edge.Left, 0, t);
        At(30, 0);
        bool first = At(0, 8) != null; // caller drops the result while busy
        int retries = Enumerable.Range(1, 125).Count(i => At(0, 8 + i * 8) != null);
        At(5, 1024);
        bool after5 = At(0, 1032) != null;
        At(6, 1040);
        bool after6 = At(0, 1048) != null;
        At(11, 1056);
        bool after11 = At(0, 1064) != null;
        At(12, 1072);
        bool after12 = At(0, 1080) != null;
        Console.WriteLine($"edge consumed={first} retries-in-125-polls={retries} rearm-5px={after5} rearm-6px={after6} rearm-11px={after11} rearm-12px={after12}");
        var marker = new CursorPark.Offer(1, Edge.Left, 0, 520, 42, 1000);
        var cursor = new DesktopEdge.CursorInfo { Flags = 1, Cursor = 1, X = 0, Y = 520 };
        Console.WriteLine($"park 750ms={marker.Matches(cursor, 42, 1750)} 751ms={marker.Matches(cursor, 42, 1751)} focus-change={marker.Matches(cursor, 43, 1001)}");
    }

    private static void ProbeSettings()
    {
        ScreenSpec[] an = [new(1, 1, 0, 0, 1920, 1080, 0, 100, 530, 300)];
        ScreenSpec[] bn = [new(2, 1, 0, 0, 1920, 1080, 0, 100, 530, 300)];
        var profiles = new Profiles();
        var profile = profiles.Add(new("Home", new(Exclusions: "game.exe", Desk: DeskLayout.Create(an, bn),
            PointerSpeeds: new() { [1] = 80, [2] = 120 }), "192.168.1.4"));
        var device = Guid.NewGuid();
        var local = new IPEndPoint(IPAddress.Parse("192.168.1.3"), 50000);
        profiles.Confirm(profile, device, "Lab", new(IPAddress.Parse("192.168.1.4"), 24835), local, true, new(), new(profile));
        string path = Path.Combine(AppContext.BaseDirectory, "simulated-profiles.json");
        profiles.Save(path);
        var copy = Profiles.Load(path);
        var home = copy.Items[profile];
        Require(home.Options.PointerSpeeds is { } speeds && speeds[1] == 80 && speeds[2] == 120 &&
            home.Options.Exclusions == "game.exe" && home.Address == "192.168.1.4" && home.LastPort == 24835,
            "Settings round trip");
        var map = home.Options.Desk!;
        bool Restores(ScreenSpec next) => map.Restore([next], bn) != null;
        Console.WriteLine($"profile JSON=ok primary={home.Plan.Primary} next-dial={home.Plan.DialOrder(home.LastPort)[0]}");
        Console.WriteLine($"restore same={Restores(an[0])} dpi+number={Restores(an[0] with { Scale = 150, Number = 3 })} missing-mm={Restores(an[0] with { MmWidth = 0, MmHeight = 0 })} rotation={Restores(an[0] with { Rotation = 180 })}");
        var other = copy.Confirm(Guid.Empty, device, "Lab", new(IPAddress.Parse("192.168.2.4"), 25990),
            new(IPAddress.Parse("192.168.2.3"), 50001), true, new(25990), new(Guid.NewGuid()));
        Console.WriteLine($"profile unselected new-profile={other != profile} original-unchanged={copy.Items[profile] == home}");
        // A one-time connection must not change the next automatic dial.
        copy.Confirm(profile, device, "Lab", new(IPAddress.Parse("192.168.1.4"), 25991),
            local, true, home.Plan, new(profile), oneTimePort: 25991);
        copy.Save(path);
        var again = Profiles.Load(path);
        Require(again.Items[profile].Plan == home.Plan && again.Items[profile].LastPort == home.LastPort, "One-time port");
        Console.WriteLine($"profile explicit-port saved-primary={again.Items[profile].Plan.Primary} next={again.Items[profile].LastPort} other-primary={again.Items[other].Plan.Primary}");
    }

    private static void ProbeQueue()
    {
        using var a = new Link(true, new FakeInput(), desktop: true);
        var input = new FakeInput();
        using var b = new Link(false, input, desktop: true);
        a.Request();
        a.ForwardTo(b);
        b.ForwardTo(a);
        Require(a.Active, "Queue grant");
        for (int i = 0; i < 512; i++) a.Send(Op.PixelMove, 1, 0);
        bool full = a.IsClosed;
        int depth = a.QueueDepth;
        a.Send(Op.PixelMove, 1, 0);
        Console.WriteLine($"writer paused depth={depth} closed-at-512={full} closed-at-513={a.IsClosed}");
        Require(a.ForwardTo(b) == 33 && a.Active, "513 straight movements");
        a.Send(Op.Button, 0, 1);
        a.ForwardTo(b);
        Require(input.Down, "Button before overload");
        int applied = input.Count;
        for (int i = 0; i < 1024; i++) a.Send(Op.PixelMove, i % 2 == 0 ? 1 : -1, 0);
        a.ForwardTo(b);
        Require(!a.IsClosed && !a.Active && !b.Active && !input.Down && input.Count == applied, "Overload release");
        a.Request();
        a.ForwardTo(b);
        b.ForwardTo(a);
        Console.WriteLine($"writer reversals=1024 released={!input.Down} late-input={input.Count - applied} new-grant={a.Active && b.Active}");
    }

    // Measure a stalled dispatcher independently of focus, the tray and any real mouse.
    private static void ProbeDispatcher()
    {
        var watch = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(8) };
        long first = 0;
        timer.Tick += (_, _) =>
        {
            if (first == 0) { first = watch.ElapsedMilliseconds; Thread.Sleep(200); }
            else { timer.Stop(); frame.Continue = false; }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Console.WriteLine($"dispatcher requested-ms=8 UI-stall-ms=200 tick-gap-ms={watch.ElapsedMilliseconds - first}");
    }

    private static async Task ProbeNetwork(CancellationToken ct)
    {
        var ip = IPAddress.Loopback;
        using var listener = new TcpListener(ip, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        var lhs = Pairing.Authenticate(client, true, Guid.NewGuid(), _ => Task.FromResult(true), ct);
        var rhs = Pairing.Authenticate(server, false, Guid.NewGuid(), _ => Task.FromResult(true), ct);
        await Task.WhenAll(lhs, rhs);
        using var left = lhs.Result;
        using var right = rhs.Result;
        var route = new VideoRoute(1, 1280, 720, true);
        int port = TestPort();
        var opening = Pairing.OpenVideo(right, false, route, ip, ip, ct, port);
        using var tx = await Pairing.OpenVideo(left, true, route, ip, ip, ct, port);
        using var rx = await opening;
        Require(tx.IsMutuallyAuthenticated && rx.IsMutuallyAuthenticated, "Video TLS");
        var buffer = new byte[Frame.Length];
        byte[] data = [10, 20, 30, 40];
        for (int i = 1; i <= 2; i++)
        {
            var watch = Stopwatch.StartNew();
            var sending = VideoStream.SendFrame(tx, route.Id, i, data, ct);
            await rx.ReadExactlyAsync(buffer, ct);
            Require(Frame.Read(buffer) == new Frame(Op.VideoFrame, route.Id, i, data.Length), "Video header");
            byte[] payload = new byte[data.Length];
            await rx.ReadExactlyAsync(payload, ct);
            Require(payload.SequenceEqual(data), "Payload");
            if (i == 1)
            {
                new Frame(Op.VideoAck, route.Id, i).Write(buffer);
                await rx.WriteAsync(buffer, ct);
                Require(await sending, "Fast acknowledgement");
                Console.WriteLine("video TLS frame=1 payload=ok ACK=ok");
            }
            else
            {
                try { await sending; throw new InvalidOperationException("Missing ACK accepted"); }
                catch (VideoFrameTimeout error) when (error.AwaitingAck && !ct.IsCancellationRequested)
                {
                    Console.WriteLine($"video TLS same-channel frame=2 payload=ok ACK=withheld error=ack-timeout timeout-ms={watch.ElapsedMilliseconds}");
                }
            }
        }
        await ProbeRefusal(left, right, ct);
        await ProbeViewer(left, right, ct);
        await ProbeHeartbeat(left.Stream, right.Stream, ct);
    }

    private static async Task ProbeViewer(PairedConnection left, PairedConnection right, CancellationToken ct)
    {
        var ip = IPAddress.Loopback;
        int port = TestPort();
        var route = new VideoRoute(2, 1280, 720, true);
        var opening = Pairing.OpenVideo(right, false, route, ip, ip, ct, port);
        using var tx = await Pairing.OpenVideo(left, true, route, ip, ip, ct, port);
        using var rx = await opening;
        using var worker = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int count = 0;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = VideoStream.Receive(rx, route, frame =>
        {
            Require(frame.PixelWidth == 1280 && frame.PixelHeight == 720, "Decoded raster");
            if (++count == 1) return Task.CompletedTask;
            blocked.TrySetResult();
            return Task.Delay(Timeout.Infinite, worker.Token);
        }, worker.Token, allowH264: false);
        var sending = VideoStream.Send(tx, Display.Pattern, route, () => { }, worker.Token, mbps: 0);
        try
        {
            await await Task.WhenAny(blocked.Task, reading, sending).WaitAsync(ct);
            var watch = Stopwatch.StartNew();
            try { await sending; throw new InvalidOperationException("Viewer timeout missing"); }
            catch (VideoFrameTimeout error) when (error.AwaitingAck && !worker.IsCancellationRequested)
            {
                Console.WriteLine($"video TLS JPEG decoded={count} presentation-2=blocked error=ack-timeout sender-timeout-ms={watch.ElapsedMilliseconds}");
            }
        }
        finally
        {
            worker.Cancel();
            try { await Task.WhenAll(reading, sending); }
            catch (VideoFrameTimeout error) when (error.AwaitingAck && !ct.IsCancellationRequested) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    private static async Task ProbeRefusal(PairedConnection left, PairedConnection right, CancellationToken ct)
    {
        var ip = IPAddress.Loopback;
        using var closed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            { ExclusiveAddressUse = true };
        closed.Bind(new IPEndPoint(ip, 0)); // Exclusive to the test, deliberately no Listen.
        int port = ((IPEndPoint)closed.LocalEndPoint!).Port;
        int reserve = TestPort();
        var plan = new PortPlan(Lan.Port, reserve.ToString());
        using var a = new Link(true, new FakeInput()) { MediaPorts = plan, SupportsMediaRetry = left.SupportsMediaRetry };
        using var b = new Link(false, new FakeInput()) { MediaPorts = plan, SupportsMediaRetry = right.SupportsMediaRetry };
        a.EnableVideo(true);
        b.EnableVideo(true);
        Require(a.OfferVideo(1280, 720), "Port offer");
        a.ForwardTo(b);
        Require(b.AcceptVideo(b.Video), "Video accepted");
        using var attempt = new CancellationTokenSource();
        b.AnnounceEndpoint(b.Video.Hello, port, attempt);
        b.ForwardTo(a);
        var watch = Stopwatch.StartNew();
        var opening = Pairing.OpenVideo(left, true, a.Video, ip, ip, ct, port, session: a);
        while (!attempt.IsCancellationRequested)
        {
            if (opening.IsCompleted) throw new InvalidOperationException("Expected a refusal", opening.Exception);
            a.ForwardTo(b);
            await Task.Delay(5, ct);
        }
        Require(a.ActiveVideoPort == 0 && b.ActiveVideoPort == 0, "Unconfirmed ports stay hidden");
        var listening = Pairing.OpenVideo(right, false, b.Video, ip, ip, ct, reserve, session: b);
        b.ForwardTo(a);
        using var tx = await opening;
        using var rx = await listening;
        await tx.WriteAsync(new byte[] { 123 }, ct);
        var data = new byte[1];
        await rx.ReadExactlyAsync(data, ct);
        Require(data[0] == 123 && tx.IsMutuallyAuthenticated && rx.IsMutuallyAuthenticated &&
            a.ActiveVideoPort == reserve && b.ActiveVideoPort == reserve, "Mutual TLS on reserve");
        a.StopVideo(a.Video.Id);
        a.ForwardTo(b);
        a.Request();
        a.ForwardTo(b);
        b.ForwardTo(a);
        Console.WriteLine($"video refused recovery-ms={watch.ElapsedMilliseconds} reserve-TLS=ok control-active={a.Active && b.Active}");
    }

    private static async Task ProbeHeartbeat(Stream tx, Stream rx, CancellationToken ct)
    {
        var input = new FakeInput();
        using var b = new Link(false, input);
        b.Receive(new(Op.Request, 1));
        b.Receive(new(Op.Button, 1, 1, 1));
        Require(input.Down, "Fake button");
        var run = b.Run(rx, ct);
        var buffer = new byte[Frame.Length];
        async Task<Frame> ReadPing()
        {
            do { await tx.ReadExactlyAsync(buffer, ct); } while (Frame.Read(buffer).Kind != Op.Ping);
            return Frame.Read(buffer);
        }
        var ping = await ReadPing();
        await Task.Delay(500, ct);
        new Frame(Op.Pong, ping.Id).Write(buffer);
        await tx.WriteAsync(buffer, ct);
        var watch = Stopwatch.StartNew();
        var next = await ReadPing();
        Require(next.Id != ping.Id && input.Down && !b.IsClosed, "First response");
        int count = input.Count;
        for (int i = 0; i < 8; i++)
        {
            new Frame(Op.Button, 1, 1, 1).Write(buffer);
            await tx.WriteAsync(buffer, ct);
            await Task.Delay(100, ct);
        }
        try { await run; throw new InvalidOperationException("Missing heartbeat accepted"); }
        catch (TimeoutException)
        {
            Console.WriteLine($"watchdog TLS pong-delay-500ms=ok next-pong=withheld other-input={input.Count - count} closed-after-last-pong-ms={watch.ElapsedMilliseconds} released={!input.Down}");
        }
    }
}
