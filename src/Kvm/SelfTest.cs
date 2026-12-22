using System.Net;
using System.Net.Sockets;
using System.IO;
using System.Security.Authentication;

namespace Axis;

internal static class SelfTest
{
    private sealed class FakeInput : IInput
    {
        public volatile bool Down;
        public int Count;
        public void Release() => Down = false;
        public bool Apply(Frame f)
        {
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

    private static async Task Session(bool approve, bool silent = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var a = new TcpClient();
        await a.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var b = await listener.AcceptTcpClientAsync(ct);
        string? first = null, second = null;
        var left = Pairing.Authenticate(a, true, code => { first = code; return Task.FromResult(true); }, ct);
        var right = Pairing.Authenticate(b, false, code => { second = code; return Task.FromResult(approve); }, ct);
        try { await Task.WhenAll(left, right); }
        catch (PairingRejected) when (!approve)
        {
            Verify(!left.IsCompletedSuccessfully && !right.IsCompletedSuccessfully, "rejected pairing");
            return;
        }
        Verify(approve && first != null && first == second, "matching certificate fingerprints");
        using var outgoing = left.Result.Stream;
        using var incoming = right.Result.Stream;
        Verify(outgoing.SslProtocol is SslProtocols.Tls13 or SslProtocols.Tls12 &&
            incoming.IsMutuallyAuthenticated, "mutual " + outgoing.SslProtocol);
        var sink = new FakeInput();
        using var source = new Link(true, new FakeInput());
        using var target = new Link(false, sink);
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
        source.Send(Op.Key, 10, 1);
        source.Request();
        await Until(() => source.Active, ct);
        source.Send(Op.Key, 10, 1);
        await Until(() => sink.Down, ct);
        Verify(sink.Count == 1, "no input before grant");
        source.Return();
        await Until(() => !target.Active, ct);
        Verify(!sink.Down, "release on return");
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
        Verify(DesktopInput.AxisValidate(Op.Key, 30, 1) == 1 &&
               DesktopInput.AxisValidate(Op.Key, 1, 1) == 0 &&
               DesktopInput.AxisValidate(Op.Key, 0x15B, 1) == 0 &&
               DesktopInput.AxisValidate(Op.Move, -8193, 0) == 0 &&
               DesktopInput.AxisValidate(Op.Button, 5, 1) == 0 &&
               DesktopInput.AxisValidate(Op.Wheel, 0, -120) == 1, "native input validation");
        Verify(Lan.Private(IPAddress.Parse("192.168.1.10")) && !Lan.Private(IPAddress.Parse("8.8.8.8")), "private LAN only");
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
        await Session(true, silent: true);
    }
}
