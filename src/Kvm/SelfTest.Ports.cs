using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Ultax;

internal static partial class SelfTest
{
    internal static async Task CheckPorts(bool extended = false)
    {
        var basic = new PortPlan();
        Verify(basic.DialOrder(24835).SequenceEqual([24835, 24830, 24833, 24834, 24836]) &&
            basic.DialOrder(25111).SequenceEqual(basic.Candidates(24830)) &&
            new PortPlan(25000, "").Candidates(25000).SequenceEqual([25000]),
            "prefer only configured last-good ports and allow disabling fallback");
        Verify(new[] { "1", "65536", "24831", "24832", "24830", "4500, 4500", "5000,,6000",
            "5000,5001,5002,5003,5004,5005,5006" }.All(s => !new PortPlan(24830, s).TryReserves(out _)),
            "invalid, repeated, oversized and ambiguous port lists rejected");
        using (var restricted = new Link(true, new FakeInput()) { MediaPorts = new PortPlan(25000, "") })
        {
            restricted.EnableVideo(true);
            restricted.OfferVideo(1280, 720);
            restricted.Receive(restricted.Video.Hello);
            restricted.Receive(new(Op.VideoEndpoint, restricted.Video.Id, 0, 32000));
            try
            {
                await restricted.WaitEndpoint(restricted.Video.Hello, Pairing.VideoPort, CancellationToken.None);
                throw new InvalidDataException("Unconfigured port accepted.");
            }
            catch (ChannelPortError) { }
            Verify(!restricted.IsClosed, "unconfigured video port is rejected before opening a socket");
        }
        using (var retry = new Link(true, new FakeInput()) { MediaPorts = new(), SupportsMediaRetry = true })
        {
            retry.EnableVideo(true);
            retry.OfferVideo(1280, 720);
            retry.Receive(retry.Video.Hello);
            var offer = new Frame(Op.VideoEndpoint, retry.Video.Id, 0, Pairing.VideoPort);
            var triedPorts = new HashSet<int>();
            retry.Receive(offer);
            var hello = retry.Video.Hello;
            var firstPort = await retry.WaitEndpoint(hello, Pairing.VideoPort, CancellationToken.None, triedPorts);
            retry.RejectEndpoint(hello, firstPort);
            retry.Receive(offer);
            try
            {
                await retry.WaitEndpoint(hello, Pairing.VideoPort, CancellationToken.None, triedPorts);
                throw new InvalidDataException("Repeated offer accepted.");
            }
            catch (ChannelPortError) { }
            Verify(triedPorts.Count == 1 && retry.ActiveVideoPort == 0 && !retry.IsClosed,
                "a repeated port ends negotiation without another dial or a control disconnect");
        }
        Verify(PortPlan.ParseDestination("192.168.1.4:25000", 24830)?.Port == 25000 &&
            PortPlan.ParseDestination("10.10.0.1", 25100)?.Port == 25100 &&
            new[] { "10.0.0.1:0", "10.0.0.1:5000:5", "8.8.8.8", "10.1", "localhost", "127.0.0.1" }
                .All(s => PortPlan.ParseDestination(s, Lan.Port) == null), "parse private IPv4 with optional explicit port");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(extended ? 720 : 90));
        var ct = timeout.Token;
        var ip = IPAddress.Loopback;
        static int Number(TcpListener server) => ((IPEndPoint)server.LocalEndpoint).Port;
        using var controlBusy = Lan.Listen(ip, [0]);
        using var soundBusy = Lan.Listen(ip, [0]);
        using var videoBusy = Lan.Listen(ip, [0]);
        int port = Number(controlBusy);
        int spare = TestPort();
        using var control = Lan.Listen(ip, [port, spare]);
        Verify(Number(control) == spare, "receiver holds a reserve while another application owns the primary");
        bool exhausted = false;
        try { using var unavailable = Lan.Listen(ip, [port, spare]); }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AccessDenied or SocketError.AddressAlreadyInUse)
        { exhausted = true; }
        Verify(exhausted, "exhausted control ports report a binding failure");

        var controller = Guid.NewGuid();
        var receiver = Guid.NewGuid();
        var tried = new List<int>();
        static Task<bool> Accept(string _) => Task.FromResult(true);
        var dial = Lan.Dial(ip, ip, [port, spare], controller, receiver, Accept, ep => tried.Add(ep.Port), ct);
        using var inbound = await control.AcceptTcpClientAsync(ct);
        using var right = await Pairing.Authenticate(inbound, false, receiver, Accept, ct, expected: controller);
        using var left = await dial;
        Verify(tried.SequenceEqual([port, spare]) && left.Local.Address.Equals(ip) && left.Remote.Port == spare &&
            left.Pair.SupportsPorts && right.SupportsPorts && left.Pair.SupportsDesk && right.SupportsDesk,
            "current protocol reaches a reserve and verifies both profile IDs");
        Verify(left.Pair.SupportsMappedReturn && right.SupportsMappedReturn &&
            left.Pair.SessionId != Guid.Empty && left.Pair.SessionId == right.SessionId &&
            left.Pair.SessionId != controller && left.Pair.SessionId != receiver,
            "manual return and a shared diagnostic ID unrelated to device IDs");
        Verify(left.Pair.SupportsMediaRetry && right.SupportsMediaRetry, "protocol 14 negotiates media port retries");
        Verify(left.Pair.SupportsAdaptive && right.SupportsAdaptive, "both peers negotiate variable video and monitor speeds");
        Verify(left.Pair.SupportsFiles && right.SupportsFiles, "both peers agree on streamed file cards");
        using var reserved = Lan.Listen(ip, [0]);
        int audioSpare = Number(reserved), videoSpare = TestPort();
        reserved.Stop();
        var plan = new PortPlan(port, $"{spare}, {audioSpare}, {videoSpare}");
        var sink = new FakeInput();
        using var a = new Link(true, new FakeInput(), mappedEdges: true, edgePairs: true, desktop: true)
            { MediaPorts = plan, ControlPort = spare, SupportsDesk = true, SupportsFiles = true, SupportsAdaptive = true,
                SupportsParallelMedia = left.Pair.SupportsParallelMedia,
                SupportsMappedReturn = left.Pair.SupportsMappedReturn, SessionId = left.Pair.SessionId,
                SupportsMediaRetry = left.Pair.SupportsMediaRetry };
        using var b = new Link(false, sink, mappedEdges: true, edgePairs: true, desktop: true)
            { MediaPorts = plan, ControlPort = spare, SupportsDesk = true, SupportsFiles = true, SupportsAdaptive = true,
                SupportsParallelMedia = right.SupportsParallelMedia,
                SupportsMappedReturn = right.SupportsMappedReturn, SessionId = right.SessionId,
                SupportsMediaRetry = right.SupportsMediaRetry };
        foreach (var side in new[] { a, b })
        {
            side.EnableAudio(true);
            side.EnableVideo(true);
        }
        var send = a.Run(left.Pair.Stream, ct);
        var receive = b.Run(right.Stream, ct);
        try
        {
            await CheckDeskNetwork(a, b, sink, ct);
            if (!extended) await CheckVariableVideo(left.Pair, right, ct);
            await CheckFiles(a, b, left.Pair, right, sink, port, extended, ct);
            if (!extended) await CheckSensitivityNetwork(a, b, sink, ct);
            int grant = a.Request();
            await Until(() => a.Active && b.Active, ct);
            Verify(a.SupportsParallelMedia && b.SupportsParallelMedia && grant > 0, "protocol 15 allows independent KVM and media");
            a.ChooseAudio(AudioMode.Listen);
            Verify(!b.ChooseAudio(AudioMode.Send) && b.ChooseAudio(AudioMode.Send, localApproval: true),
                "B can start system audio with local approval during an active grant");
            await Until(() => a.Audio.Live && b.Audio.Live, ct);
            int audioPort = Number(soundBusy);
            var client = Pairing.OpenAudio(left.Pair, true, a.Audio, ip, ip, ct, audioPort, a);
            using var audioB = await Pairing.OpenAudio(right, false, b.Audio, ip, ip, ct, audioPort, b);
            using var audioA = await client;
            Verify(audioA.IsMutuallyAuthenticated && audioB.IsMutuallyAuthenticated &&
                a.ActiveAudioPort == audioSpare && b.ActiveAudioPort == audioSpare,
                "busy audio port switches to an authenticated reserve distinct from control");
            a.OfferVideo(1280, 720);
            await Until(() => b.Video.Busy, ct);
            Verify(!b.AcceptVideo(b.Video) && b.AcceptVideo(b.Video, localApproval: true),
                "B requires local video approval even during an active grant");
            await Until(() => a.Video.Accepted, ct);
            int videoPort = Number(videoBusy);
            // The first B-side listener is outside A's approved list. A must
            // decline it without connecting. B then offers the shared reserve.
            int onlyOnB = TestPort();
            var server = Pairing.OpenVideo(right, false, b.Video, ip, ip, ct, onlyOnB, session: b);
            Verify(b.ActiveVideoPort == 0, "a bound port is not displayed as connected before TLS");
            using var videoA = await Pairing.OpenVideo(left.Pair, true, a.Video, ip, ip, ct, videoPort, session: a);
            using var videoB = await server;
            Verify(videoA.IsMutuallyAuthenticated && videoB.IsMutuallyAuthenticated &&
                a.ActiveVideoPort == videoSpare && b.ActiveVideoPort == videoSpare,
                "video skips an unshared port and preserves the live audio and control channels");
            using var releasedListener = Lan.Listen(ip, [onlyOnB]);
            Verify(Number(releasedListener) == onlyOnB, "B releases the declined listener before confirming the next one");
            await audioB.WriteAsync(new byte[] { 33 }, ct);
            await videoA.WriteAsync(new byte[] { 48 }, ct);
            byte[] probe = new byte[2];
            await audioA.ReadExactlyAsync(probe.AsMemory(0, 1), ct);
            await videoB.ReadExactlyAsync(probe.AsMemory(1, 1), ct);
            Verify(probe.SequenceEqual(new byte[] { 33, 48 }), "audio and video traffic reaches only the intended peer channel");
            Verify(a.Current.Id == grant && b.Current.Id == grant, "media negotiation and reserve selection preserve the input grant");
            await CheckParallelVideo(a, b, sink, videoA, videoB, audioA, audioB, ct);
            int previous = a.Video.Id;
            a.StopVideo(previous);
            await Until(() => !b.Video.Busy, ct);
            Verify(a.Active && b.Active && b.Audio.Live, "stopping a stream preserves the next grant and sound");
            a.OfferVideo(1280, 720);
            await Until(() => b.Video.Busy, ct);
            b.AcceptVideo(b.Video, localApproval: true);
            await Until(() => a.Video.Accepted, ct);
            a.Receive(new(Op.VideoEndpoint, previous, 0, videoSpare));
            var pending = a.WaitEndpoint(a.Video.Hello, videoPort, ct);
            Verify(!pending.IsCompleted, "a late port offer cannot activate a subsequent stream");
            using var stale = new CancellationTokenSource();
            b.AnnounceEndpoint(b.Video.Hello, videoSpare, stale);
            Verify(await pending == videoSpare, "current endpoint is delivered");
            b.Receive(new(Op.VideoEndpoint, previous, 0, videoSpare));
            b.Receive(new(Op.VideoEndpoint, b.Video.Id, 0, audioSpare));
            Verify(!stale.IsCancellationRequested, "stale or mismatched declines cannot close a later listener");
            a.RejectEndpoint(a.Video.Hello, videoSpare);
            await Until(() => stale.IsCancellationRequested, ct);
            pending = a.WaitEndpoint(a.Video.Hello, videoPort, ct);
            b.AnnounceEndpoint(b.Video.Hello, 0);
            try { await pending; throw new InvalidDataException("Invalid port accepted."); }
            catch (ChannelPortError) { }
            a.StopVideo(a.Video.Id);
            await Until(() => !b.Video.Busy, ct);
            Verify(a.Active && b.Active && a.Audio.Live && b.Audio.Live, "failed video allocation leaves input and existing sound connected");
        }
        finally
        {
            timeout.Cancel();
            try { await Task.WhenAll(send, receive); }
            catch (Exception) when (send.IsCompleted && receive.IsCompleted) { }
        }

        using var secondDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = secondDeadline.Token;
        tried.Clear();
        var wrong = Lan.Dial(ip, ip, [spare, port], controller, Guid.NewGuid(), Accept, ep => tried.Add(ep.Port), token);
        using var declined = await control.AcceptTcpClientAsync(token);
        var partner = Pairing.Authenticate(declined, false, receiver, Accept, token, expected: controller);
        try { await Task.WhenAll(wrong, partner); }
        catch (Exception e) when (e is UnexpectedDevice or PairingRejected) { }
        if (wrong.Exception?.GetBaseException() is not UnexpectedDevice || partner.Exception?.GetBaseException() is not PairingRejected)
            throw new InvalidDataException($"Mismatch results {wrong.Exception?.GetBaseException().GetType().Name} and {partner.Exception?.GetBaseException().GetType().Name}");
        Verify(tried.SequenceEqual([spare]), "device mismatch aborts both ends before sharing and never tries another port");
    }
}
