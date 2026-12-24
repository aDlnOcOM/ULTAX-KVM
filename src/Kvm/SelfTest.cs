using System.Net;
using System.Net.Sockets;
using System.IO;
using System.Security.Authentication;

namespace Ultax;

internal static partial class SelfTest
{
    internal sealed class FakeInput : IInput
    {
        public volatile bool Down;
        public volatile bool AllowEdge = true;
        public Crossing? LastEntry;
        public EdgeTrack? LastTrack;
        public bool Enter(Crossing crossing, EdgeTrack? track)
        {
            LastTrack = track;
            LastEntry = crossing;
            return AllowEdge;
        }
        public int Count;
        public (int X, int Y)? Position { get; set; }
        public Frame LastMotion;
        public void Release() => Down = false;
        public bool Apply(Frame f)
        {
            if (f.Kind is Op.Move or Op.PixelMove) LastMotion = f;
            Interlocked.Increment(ref Count);
            Down = f.Y == 1;
            return true;
        }
    }

    private static void Verify(bool ok, string check)
    {
        if (!ok) throw new InvalidOperationException(check);
        Console.WriteLine("PASS " + check);
    }

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    {
        while (!condition()) await Task.Delay(10, ct);
    }

    private static void CheckEdges()
    {
        var middle = new ScreenPoint(1920, 1080, 900, 540);
        var right = middle with { X = 1919 };
        var corner = right with { Y = 10 };
        var gate = new EdgeGate();
        int? Sample(ScreenPoint p, long now) => gate.Sample(p, Edge.Right, 200, now);
        Verify(Sample(right, 0) == null && Sample(right, 1000) == null, "switch requires leaving the edge first");
        Sample(middle, 1100);
        Verify(Sample(corner, 1200) == null && Sample(corner, 2000) == null, "corner protection");
        Sample(right, 2010);
        Sample(right with { X = 1918 }, 2200);
        Verify(Sample(right, 2300) == null && Sample(right, 2499) == null &&
            Sample(right, 2500) == right.Fraction(Edge.Right), "uninterrupted dwell threshold");
        Verify(Sample(right, 3000) == null && Sample(right, 3600) == null, "no repeated handoff at the edge");
        Sample(middle, 4000);
        Sample(right, 4010);
        var rotated = new ScreenPoint(1080, 1920, 1079, 540);
        Verify(Sample(rotated, 4400) == null && Sample(rotated, 5000) == null, "screen change resets dwell");
        foreach (Edge side in new[] { Edge.Left, Edge.Right, Edge.Top, Edge.Bottom })
        {
            var p = side switch
            {
                Edge.Left => middle with { X = 0 }, Edge.Right => right,
                Edge.Top => middle with { Y = 0 }, _ => middle with { Y = 1079 }
            };
            var route = new Crossing(side, 350, p.Fraction(side));
            var (x, y) = rotated.Landing(route.Reverse, route.Offset);
            var landed = rotated with { X = x, Y = y };
            var back = middle.Landing(side, landed.Fraction(route.Reverse));
            var returned = middle with { X = back.X, Y = back.Y };
            Verify(landed.Distance(route.Reverse) == 3 && returned.Distance(side) == 3 &&
                Math.Abs(returned.Along(side) - p.Along(side)) <= 1 &&
                Crossing.Read(route.Request(17)) == route, "mapped return through " + side);
        }
        bool invalid = false;
        try { Crossing.Read(new Frame(Op.Request, 3, (200 << 8) | 9, 65536)); }
        catch (InvalidDataException) { invalid = true; }
        Verify(invalid, "malformed edge packet rejected");
        using var sender = new Link(true, new FakeInput());
        var first = sender.Request(new Crossing(Edge.Bottom, 200, 30000));
        sender.Return();
        var next = sender.Request(new Crossing(Edge.Top, 200, 30000));
        sender.Receive(new(Op.Grant, next));
        bool oldReturn = false;
        sender.ReturnOffered += (_,_,_, _) => oldReturn = true;
        sender.Receive(new(Op.ReturnEdge, first, 0, 10000));
        Verify(!oldReturn && sender.Current.Id == next, "stale edge return ignored");
    }

    private static async Task CheckRoundTrips(Link source, Link target, FakeInput sink, CancellationToken ct)
    {
        var rejection = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Declined += id => rejection.TrySetResult(id);
        sink.AllowEdge = false;
        int denied = source.Request(new Crossing(Edge.Top, 100, 9999));
        Verify(await rejection.Task.WaitAsync(ct) == denied && !source.Active && !target.Active,
            "busy receiver declines without losing the session");
        sink.AllowEdge = true;
        var returned = System.Threading.Channels.Channel.CreateUnbounded<(int, int)>();
        source.ReturnOffered += (id, offset, _, _) => returned.Writer.TryWrite((id, offset));
        for (int i = 0; i < 100; i++)
        {
            var crossing = new Crossing((Edge)(1 + i % 4), 200, 3000 + i * 500);
            int id = source.Request(crossing);
            await Until(() => source.Active, ct);
            if (target.Current != (id, crossing) || sink.LastEntry != crossing)
                throw new InvalidOperationException("Wrong destination for grant " + id);
            target.OfferReturn(id, 65535 - crossing.Offset);
            var offer = await returned.Reader.ReadAsync(ct);
            if (offer != (id, 65535 - crossing.Offset)) throw new InvalidDataException();
            source.Return();
            // The next grant is ordered after Release on the same TLS stream.
        }
        await Until(() => !target.Active, ct);
        Verify(!source.Active && !sink.Down, "100 TLS edge round trips on four sides, simulated input");
    }

    private static async Task Session(bool approve, int version = 8, bool benchmark = false)
    {
        bool silent = version == 3;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(benchmark ? 140 : 45));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var a = new TcpClient();
        await a.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var b = await listener.AcceptTcpClientAsync(ct);
        string? first = null, second = null;
        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        var left = Pairing.Authenticate(a, true, leftId, code => { first = code; return Task.FromResult(true); }, ct);
        var right = Pairing.Authenticate(b, false, rightId, code => { second = code; return Task.FromResult(approve); }, ct, version);
        try { await Task.WhenAll(left, right); }
        catch (PairingRejected) when (!approve)
        {
            Verify(!left.IsCompletedSuccessfully && !right.IsCompletedSuccessfully, "rejected pairing");
            return;
        }
        Verify(approve && first != null && first == second, "matching certificate fingerprints");
        using var leftPair = left.Result;
        using var rightPair = right.Result;
        Verify(leftPair.SupportsAudio == !silent && rightPair.SupportsAudio == !silent,
            silent ? "0.0.3 protocol fallback without audio" : "audio-capable pairing");
        Verify(leftPair.SupportsVideo == (version >= 5) && rightPair.SupportsVideo == (version >= 5) &&
            leftPair.SupportsEdgeMap == (version >= 6) && rightPair.SupportsEdgeMap == (version >= 6) &&
            leftPair.SupportsPairs == (version >= 7) && rightPair.SupportsPairs == (version >= 7) &&
            leftPair.SupportsV8 == (version >= 8) && rightPair.SupportsV8 == (version >= 8) &&
            leftPair.SupportsPorts == (version >= 9) && rightPair.SupportsPorts == (version >= 9) &&
            leftPair.SupportsDesk == (version >= 10) && rightPair.SupportsDesk == (version >= 10),
            $"control protocol {version} negotiated video and edge capabilities");
        if (version == 4) return;
        Verify(left.Result.Device == rightId && right.Result.Device == leftId, "paired device IDs");
        using var outgoing = left.Result.Stream;
        using var incoming = right.Result.Stream;
        Verify(outgoing.SslProtocol is SslProtocols.Tls13 or SslProtocols.Tls12 &&
            incoming.IsMutuallyAuthenticated, "mutual " + outgoing.SslProtocol);
        if (benchmark)
        {
            foreach (int width in new[] { 256, 426, 640, 854, 1280, 1600, 1920, 2560, 3840 })
                await MeasureVideo(leftPair, rightPair, width, -1, ct);
            foreach (int width in new[] { 1280, 1920, 3840 })
                await MeasureVideo(leftPair, rightPair, width, 0, ct);
            return;
        }
        var sink = new FakeInput();
        using var source = new Link(true, new FakeInput(), () => 41, leftPair.SupportsEdgeMap, leftPair.SupportsPairs, leftPair.SupportsV8);
        using var target = new Link(false, sink, () => 42, rightPair.SupportsEdgeMap, rightPair.SupportsPairs, rightPair.SupportsV8);
        if (silent)
        {
            var run = target.Run(incoming, ct);
            byte[] frames = new byte[2 * Frame.Length];
            new Frame(Op.Request, 1).Write(frames);
            new Frame(Op.Key, 1, 30, 1).Write(frames.AsSpan(Frame.Length));
            await outgoing.WriteAsync(frames, ct);
            await Until(() => sink.Down, ct);
            // Keep the socket open but never send a Pong.
            try { await run.WaitAsync(ct); }
            catch (TimeoutException)
            {
                Verify(!target.Active && !sink.Down, "silent peer timeout releases simulated key");
                return;
            }
            throw new InvalidOperationException("Watchdog did not time out.");
        }
        var send = source.Run(outgoing, ct);
        var receive = target.Run(incoming, ct);
        await CheckClipboard(source, target, ct);
        source.Send(Op.Key, 10, 1);
        source.Request();
        await Until(() => source.Active, ct);
        source.Send(Op.Key, 10, 1);
        await Until(() => sink.Down, ct);
        Verify(sink.Count == 1, "no input before grant");
        source.Return();
        await Until(() => !target.Active, ct);
        Verify(!sink.Down, "release on return");
        if (leftPair.SupportsV8)
        {
            int before = sink.Count;
            source.Request();
            await Until(() => source.Active, ct);
            source.Send(Op.PixelMove, -87, 13);
            foreach (int scan in new[] { 1, 0x15b, 15 })
            {
                source.Send(Op.Key, scan, 1);
                source.Send(Op.Key, scan, 0);
            }
            await Until(() => sink.Count == before + 7 && !sink.Down, ct);
            Verify(source.Active && target.Active, "pixel motion, Escape, Windows and Tab keep the input grant");
            source.Return();
            await Until(() => !target.Active, ct);
        }
        if (leftPair.SupportsEdgeMap) await CheckMappedNetwork(source, target, sink, ct);
        else await CheckRoundTrips(source, target, sink, ct);
        if (leftPair.SupportsPairs) await CheckPairNetwork(source, target, sink, ct);
        if (!leftPair.SupportsV8)
        {
            source.Dispose();
            target.Dispose();
            try { await Task.WhenAll(send, receive).WaitAsync(ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (IOException) when (send.IsCompleted && receive.IsCompleted) { }
            return;
        }
        await CheckAudioNetwork(source, target, leftPair, rightPair, ct);
        await MeasureVideo(leftPair, rightPair, 1280, 8, ct, legacy: true);
        await MeasureVideo(leftPair, rightPair, 1280, 8, ct, noDecoder: true);
        source.Request();
        await Until(() => source.Active, ct);
        source.Send(Op.Button, 1, 1);
        await Until(() => sink.Down, ct);
        await Task.Delay(1650, ct);
        Verify(source.Active && target.Active, "heartbeat keeps current grant alive");
        a.Dispose();
        try { await Task.WhenAll(send, receive).WaitAsync(ct); }
        catch (Exception) when (send.IsCompleted && receive.IsCompleted) { }
        Verify(!target.Active && !sink.Down, "disconnect releases simulated buttons");
    }

    internal static async Task Run()
    {
        CheckProfiles();
        await CheckOutbound();
        CheckDesk();
        await CheckPorts();
        await CheckTrust();
        CheckAudio();
        CheckMediaConsent();
        await CheckVideo();
        CheckCodecs();
        CheckClipboardConflicts();
        CheckDesktop();
        CheckPointer();
        await CheckUpdates();
        CheckSensitivity();
        CheckTray();
        CheckEdges();
        CheckEdgeMaps();
        CheckPairs();
        Verify(DesktopInput.UltaxValidate(Op.Key, 30, 1) == 1 &&
               DesktopInput.UltaxValidate(Op.Key, 1, 1) == 1 &&
               DesktopInput.UltaxValidate(Op.Key, 0x15B, 1) == 1 &&
               DesktopInput.UltaxValidate(Op.Key, 512, 1) == 0 &&
               DesktopInput.UltaxValidate(Op.PixelMove, -8192, 20) == 1 &&
               DesktopInput.UltaxValidate(Op.Move, -8193, 0) == 0 &&
               DesktopInput.UltaxValidate(Op.Button, 5, 1) == 0 &&
               DesktopInput.UltaxValidate(Op.Wheel, 0, -120) == 1, "native input validation");
        Verify(Lan.Private(IPAddress.Parse("192.168.1.10")) && !Lan.Private(IPAddress.Parse("8.8.8.8")), "private LAN only");
        Verify(Lan.AvailableAddresses([() => throw new System.Net.NetworkInformation.NetworkInformationException(),
            () => throw new UnauthorizedAccessException()]).Length == 0,
            "network adapters unavailable during startup or resume leave the UI usable");
        var f = new Frame(Op.Move, 37, -401, 563);
        var data = new byte[Frame.Length];
        f.Write(data);
        Verify(Frame.Read(data) == f, "signed frame round trip");
        using var sender = new Link(true, new FakeInput());
        sender.Request();
        sender.Return();
        sender.Receive(new(Op.Grant, 1));
        Verify(!sender.Active, "stale grant ignored");
        var sink = new FakeInput();
        using var receiver = new Link(false, sink);
        bool rejected = false;
        try { receiver.Receive(new(Op.Key, 1, 30, 1)); }
        catch (InvalidDataException) { rejected = true; }
        Verify(rejected && sink.Count == 0, "receiver rejects input without a grant");
        await Session(true);
        await Session(false);
        await Session(true, 3);
        await Session(true, 4);
        await Session(true, 5);
        await Session(true, 6);
        await Session(true, 7);
    }
}
