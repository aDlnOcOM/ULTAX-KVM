using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Ultax;

internal static partial class Lan
{
    internal const int Port = 24830;
    internal static bool Private(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 192 && b[1] == 168 ||
            b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 169 && b[1] == 254;
    }

    internal static IPAddress[] Addresses()
    {
        try
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback);
            return AvailableAddresses(adapters.Select(n => (Func<IPInterfaceProperties>)n.GetIPProperties));
        }
        catch (Exception ex) when (ex is NetworkInformationException or UnauthorizedAccessException)
        {
            // Keep the window and its Refresh button available while Windows resumes.
            return [];
        }
    }

    internal static IPAddress[] AvailableAddresses(IEnumerable<Func<IPInterfaceProperties>> adapters)
    {
        var addresses = new List<(bool Preferred, IPAddress Address)>();
        foreach (var read in adapters)
        {
            try
            {
                var properties = read();
                bool preferred = properties.GatewayAddresses.Count != 0;
                foreach (var item in properties.UnicastAddresses)
                    if (Private(item.Address)) addresses.Add((preferred, item.Address));
            }
            catch (Exception ex) when (ex is NetworkInformationException or UnauthorizedAccessException)
            {
                // A removable or VPN interface can disappear after enumeration.
            }
        }
        return addresses.OrderByDescending(x => x.Preferred).Select(x => x.Address).Distinct().ToArray();
    }

}

internal sealed class PairingRejected : Exception;

internal sealed record PairedConnection(SslStream Stream, string Name, Guid Device, X509Certificate2 Certificate,
    byte[] PeerPin, bool SupportsAudio, bool SupportsVideo, bool SupportsEdgeMap, bool SupportsPairs,
    bool SupportsV8, bool SupportsPorts = false, bool SupportsDesk = false, bool SupportsFiles = false,
    bool SupportsAdaptive = false, bool SupportsMappedReturn = false, Guid SessionId = default,
    bool SupportsMediaRetry = false, bool SupportsParallelMedia = false) : IDisposable
{
    public void Dispose() { Stream.Dispose(); Certificate.Dispose(); }
}

internal static partial class Pairing
{
    private static readonly SslApplicationProtocol ParallelMedia = new("ultax-kvm/15");
    private static readonly SslApplicationProtocol MediaRetry = new("ultax-kvm/14");
    private static readonly SslApplicationProtocol MappedReturn = new("ultax-kvm/13");
    private static readonly SslApplicationProtocol QualityAndPointer = new("ultax-kvm/12");
    private static readonly SslApplicationProtocol FileCards = new("ultax-kvm/11");
    private static readonly SslApplicationProtocol JoinedScreens = new("ultax-kvm/10");
    private static readonly SslApplicationProtocol NegotiatedPorts = new("ultax-kvm/9");
    private static readonly SslApplicationProtocol Desktop = new("ultax-kvm/8");
    private static readonly SslApplicationProtocol Pairs = new("ultax-kvm/7");
    private static readonly SslApplicationProtocol Mapped = new("ultax-kvm/6");
    private static readonly SslApplicationProtocol Protocol = new("ultax-kvm/5");
    private static readonly SslApplicationProtocol WithSound = new("ultax-kvm/4");
    private static readonly SslApplicationProtocol Legacy = new("ultax-kvm/3");
    private const SslProtocols Allowed = SslProtocols.Tls12 | SslProtocols.Tls13;
    private static readonly UTF8Encoding HostEncoding = new(false, true);

    private static byte[] Identity(bool reusable)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=ULTAXKVM", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), reusable ? now.AddYears(1) : now.AddHours(24));
        return cert.Export(X509ContentType.Pfx);
    }

    // New private certificates have no public CA. TLS proves possession. Both
    // operators then verify the same ordered pair of certificates out of band.
    private static bool Provisional(object sender, X509Certificate? certificate,
        X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is not X509Certificate2 cert || chain == null ||
            errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) return false;
        return cert.Subject == "CN=ULTAXKVM" && cert.Issuer == cert.Subject &&
            cert.NotBefore <= DateTime.Now && cert.NotAfter >= DateTime.Now &&
            chain.ChainStatus.All(x => x.Status is X509ChainStatusFlags.UntrustedRoot or X509ChainStatusFlags.NoError);
    }

    private static async Task AcceptPeer(SslStream stream, CancellationToken ct)
    {
        var reply = new byte[1];
        await stream.ReadExactlyAsync(reply, ct);
        if (reply[0] != 1) throw new PairingRejected();
    }

    internal static async Task<PairedConnection> Authenticate(TcpClient socket, bool controller,
        Guid device, Func<string, Task<bool>> confirm, CancellationToken ct, int maxVersion = 15, Guid expected = default,
        PairTrust? trust = null)
    {
        socket.NoDelay = true;
        using var identity = new HandshakeIdentity();
        var cert = identity.Load(trust, device, expected, controller);
        List<SslApplicationProtocol> protocols = maxVersion switch
        {
            3 => [Legacy], 4 => [WithSound, Legacy], 5 => [Protocol, WithSound, Legacy],
            6 => [Mapped, Protocol, WithSound, Legacy],
            7 => [Pairs, Mapped, Protocol, WithSound, Legacy],
            8 => [Desktop, Pairs, Mapped, Protocol, WithSound, Legacy],
            9 => [NegotiatedPorts, Desktop, Pairs, Mapped, Protocol, WithSound, Legacy],
            10 => [JoinedScreens, NegotiatedPorts, Desktop, Pairs, Mapped, Protocol, WithSound, Legacy],
            11 => [FileCards, JoinedScreens, NegotiatedPorts, Desktop, Pairs, Mapped, Protocol, WithSound, Legacy],
            12 => [QualityAndPointer, FileCards, JoinedScreens, NegotiatedPorts, Desktop, Pairs, Mapped, Protocol, WithSound, Legacy],
            13 => [MappedReturn, QualityAndPointer, FileCards, JoinedScreens, NegotiatedPorts, Desktop, Pairs, Mapped, Protocol, WithSound, Legacy],
            14 => [MediaRetry, MappedReturn, QualityAndPointer, FileCards, JoinedScreens, NegotiatedPorts, Desktop, Pairs, Mapped, Protocol, WithSound, Legacy],
            _ => [ParallelMedia, MediaRetry, MappedReturn, QualityAndPointer, FileCards, JoinedScreens, NegotiatedPorts, Desktop, Pairs, Mapped, Protocol, WithSound, Legacy]
        };
        var stream = new SslStream(socket.GetStream(), false, Provisional);
        try
        {
            if (controller)
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "ULTAXKVM", ClientCertificates = new() {cert},
                    EnabledSslProtocols = Allowed, ApplicationProtocols = protocols,
                    AllowRenegotiation = false, AllowTlsResume = false
                }, ct);
            else
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert, ClientCertificateRequired = true,
                    EnabledSslProtocols = Allowed, ApplicationProtocols = protocols,
                    AllowRenegotiation = false, AllowTlsResume = false
                }, ct);
            bool parallelMedia = stream.NegotiatedApplicationProtocol == ParallelMedia;
            bool mediaRetry = parallelMedia || stream.NegotiatedApplicationProtocol == MediaRetry;
            bool mappedReturn = mediaRetry || stream.NegotiatedApplicationProtocol == MappedReturn;
            bool adaptive = mappedReturn || stream.NegotiatedApplicationProtocol == QualityAndPointer;
            bool files = adaptive || stream.NegotiatedApplicationProtocol == FileCards;
            bool desk = files || stream.NegotiatedApplicationProtocol == JoinedScreens;
            bool ports = desk || stream.NegotiatedApplicationProtocol == NegotiatedPorts;
            bool desktop = ports || stream.NegotiatedApplicationProtocol == Desktop;
            bool pairs = desktop || stream.NegotiatedApplicationProtocol == Pairs;
            bool mapped = pairs || stream.NegotiatedApplicationProtocol == Mapped;
            bool video = mapped || stream.NegotiatedApplicationProtocol == Protocol;
            bool audio = video || stream.NegotiatedApplicationProtocol == WithSound;
            if (!stream.IsMutuallyAuthenticated || (!audio && stream.NegotiatedApplicationProtocol != Legacy) ||
                stream.RemoteCertificate == null) throw new AuthenticationException();

            var peer = stream.RemoteCertificate.GetCertHash(HashAlgorithmName.SHA256);
            var own = cert.GetCertHash(HashAlgorithmName.SHA256);
            var both = controller ? own.Concat(peer) : peer.Concat(own);
            var fingerprint = Convert.ToHexString(SHA256.HashData(both.ToArray()).AsSpan(0, 10));
            string code = string.Join("  ", fingerprint.Chunk(4).Select(chars => new string(chars)));
            bool automatic = ports && await BothAgree(stream, identity.Matches(peer), ct);
            if (!automatic)
            {
                bool allowManual = trust?.RequireKnown != true;
                if (ports) allowManual = await BothAgree(stream, allowManual, ct);
                if (!allowManual) throw new UnexpectedDevice();
            }
            if (trust != null)
            {
                trust.CanOffer = ports;
                trust.Automatic = automatic;
            }
            if (!automatic)
            {
                Task<bool> local = confirm(code);
                Task other = AcceptPeer(stream, ct);
                if (await Task.WhenAny(local, other).WaitAsync(ct) == other) await other;
                bool accepted = await local.WaitAsync(ct);
                await stream.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, ct);
                if (!accepted) throw new PairingRejected();
                await other;
            }
            // A short-lived correlation ID for both diagnostic reports. Never log device IDs.
            Guid sessionId = Guid.NewGuid();
            byte[] name = new byte[mappedReturn ? 96 : 80];
            device.TryWriteBytes(name.AsSpan(64));
            if (mappedReturn && controller) sessionId.TryWriteBytes(name.AsSpan(80));
            HostEncoding.GetEncoder().Convert(Environment.MachineName.AsSpan(), name.AsSpan(0, 63),
                true, out _, out _, out _);
            await stream.WriteAsync(name, ct);
            await stream.ReadExactlyAsync(name, ct);
            var peerId = new Guid(name.AsSpan(64, 16));
            if (mappedReturn && !controller) sessionId = new Guid(name.AsSpan(80));
            if (peerId == Guid.Empty || peerId == device) throw new InvalidDataException();
            string host = HostEncoding.GetString(name, 0, 64).TrimEnd('\0');
            if (host.Length is < 1 or > 63 || host.Any(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator)) throw new InvalidDataException();
            bool matches = expected == Guid.Empty || peerId == expected;
            if (ports)
            {
                // Drain both decisions before either peer closes the TLS connection.
                // Closing with the peer's decision unread may discard our rejection.
                bool approved = await BothAgree(stream, matches, ct);
                if (matches && !approved) throw new PairingRejected();
            }
            if (!matches) throw new UnexpectedDevice();
            if (automatic || ports && await BothAgree(stream, trust?.Requested == true, ct))
                trust!.Commit(device, peerId, controller, identity.Envelope, peer);
            return new(stream, host, peerId, cert, peer, audio, video, mapped, pairs, desktop, ports, desk, files,
                adaptive, mappedReturn, sessionId, mediaRetry, parallelMedia);
        }
        catch { stream.Dispose(); cert.Dispose(); throw; }
    }
}

internal enum Op
{
    Ping = 1, Pong, Request, Grant, Release, ReturnEdge, Decline, EdgePlan, EdgeReply,
    Move = 10, Button, Wheel, Key, PixelMove,
    ClipMode = 20, ClipOffer, ClipPull, ClipData, ClipAck, ClipAbort, ClipImage, ClipFiles, ClipDrag, DragEnd, DragReady = 31,
    AudioChoice = 30,
    VideoOffer = 40, VideoAccept, VideoStop, VideoFrame, VideoAck, VideoFormat, VideoSize,
    EdgePairPlan = 50, AudioEndpoint = 51, VideoEndpoint = 52,
    Screens = 60, DeskPlan, DeskAck, DeskRequest, PointerSpeed, ReturnBusy,
    ParcelOffer = 70, ParcelEndpoint, ParcelStop
}

internal readonly record struct Frame(Op Kind, int Id, int X = 0, int Y = 0, byte[]? Body = null)
{
    // Combine only consecutive pixels on the same ray. Reversals and turns
    // must survive, particularly near a clipped edge or a monitor boundary.
    internal bool Joins(Frame next) => Kind == Op.PixelMove && next.Kind == Kind && next.Id == Id &&
        (long)X * next.Y == (long)Y * next.X && (long)X * next.X + (long)Y * next.Y > 0 &&
        Math.Abs((long)X + next.X) <= 8192 && Math.Abs((long)Y + next.Y) <= 8192;

    internal const int Length = 16;
    internal void Write(Span<byte> data)
    {
        BinaryPrimitives.WriteInt32BigEndian(data, (int)Kind);
        BinaryPrimitives.WriteInt32BigEndian(data[4..], Id);
        BinaryPrimitives.WriteInt32BigEndian(data[8..], X);
        BinaryPrimitives.WriteInt32BigEndian(data[12..], Y);
    }

    internal static Frame Read(ReadOnlySpan<byte> data) =>
        new((Op)BinaryPrimitives.ReadInt32BigEndian(data), BinaryPrimitives.ReadInt32BigEndian(data[4..]),
            BinaryPrimitives.ReadInt32BigEndian(data[8..]), BinaryPrimitives.ReadInt32BigEndian(data[12..]));
}

internal interface IInput
{
    bool Enter(Crossing crossing, EdgeTrack? track);
    (int X, int Y)? Position { get; }
    bool Apply(Frame frame);
    void Release();
}

// TCP provides ordering within this authenticated connection. Each takeover
// uses a fresh grant id. A delayed grant can never reactivate local capture.
internal sealed partial class Link(bool controller, IInput input, Func<uint>? revision = null,
    bool mappedEdges = false, bool edgePairs = false, bool desktop = false) : IDisposable
{
    private readonly OutboundFrames output = new();
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private int active, serial, pending, ping, pong;
    private TaskCompletionSource<int>? awaitingControl;
    private long responseAt, askedAt;
    private bool closed;
    private Crossing? route;
    private int manualRevision;
    internal bool SupportsMappedReturn { get; init; }
    private bool CurrentMap => SupportsDesk && edgeRevision > 0 &&
        (route?.Revision ?? manualRevision) == edgeRevision &&
        edgePeer == EdgeStatus.Ready && edgeRoutes.Status == EdgeStatus.Ready;
    internal bool CanReturnViaMap { get { lock (gate) return active != 0 && CurrentMap; } }
    internal event Action<int, int, Edge, int>? ReturnOffered;
    internal event Action<int, int, int>? ReturnDeferred;
    internal event Action<int>? Declined;
    internal event Action<bool>? Changed;
    internal bool Active { get { lock (gate) return active != 0; } }
    internal int QueueDepth => output.Count;
    internal event Action? InputOverloaded;
    internal bool ControlOverflow { get; private set; }
    internal HandoffTrace? Trace { get; init; }
    internal Guid SessionId { get; init; } = Guid.NewGuid();
    internal int MapRevision => Volatile.Read(ref edgeRevision);
    internal long ResponseAge
    {
        get
        {
            long at = Volatile.Read(ref responseAt);
            return at == 0 ? -1 : Math.Max(0, Environment.TickCount64 - at);
        }
    }
    private bool firstMovement;
    private long requestStart;
    internal bool IsClosed { get { lock (gate) return closed; } }
    internal bool Controller => controller;
    internal bool SupportsV8 => desktop;
    internal (int Id, Crossing? Route) Current
    {
        get { lock (gate) return (active, active == 0 ? null : route); }
    }

    private void Queue(Frame item)
    {
        if (output.TryWrite(item)) return;
        Trace?.Record(HandoffStep.QueueFull, this, active | pending, route?.Side ?? Edge.Off);
        if (controller && active != 0 && item.Id == active && OutboundFrames.IsInput(item.Kind))
        {
            output.DiscardInput(active);
            Return();
            InputOverloaded?.Invoke();
            return;
        }
        ControlOverflow = true;
        Dispose();
    }

    internal Task<int> RequestControl(Crossing? crossing, long started)
    {
        lock (gate)
        {
            if (Request(crossing, started) == 0) return Task.FromResult(0);
            awaitingControl = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return awaitingControl.Task;
        }
    }

    private void CompleteRequest(int id)
    {
        awaitingControl?.TrySetResult(id);
        awaitingControl = null;
    }

    internal int Request(Crossing? crossing = null, long started = 0)
    {
        lock (gate)
        {
            if (!controller || closed || active != 0 || pending != 0 || VideoBlocksInput ||
                crossing is Crossing edge && !AllowsEdge(edge)) return 0;
            askedAt = Environment.TickCount64;
            route = crossing;
            // Protocol 13 reserves desk route zero for a manual entry. It pins
            // the return map without relocating the cursor on the receiving PC.
            manualRevision = crossing == null && SupportsMappedReturn && SupportsDesk &&
                Edges.Ready ? edgeRevision : 0;
            pending = ++serial;
            requestStart = started != 0 ? started : Stopwatch.GetTimestamp();
            Trace?.Record(HandoffStep.Requested, this, pending, crossing?.Side ?? Edge.Off, requestStart);
            Queue(crossing?.Request(pending) ?? (manualRevision > 0
                ? new(Op.DeskRequest, pending, manualRevision) : new(Op.Request, pending)));
            return closed ? 0 : pending;
        }
    }

    internal void OfferReturn(int id, int offset, bool across = false, int routeId = 0)
    {
        lock (gate)
        {
            if (!controller && !closed && active == id && id > 0 &&
                offset is >= 0 and <= 65535 && (!across || pairedRule) &&
                (SupportsDesk ? CurrentMap && edgeRoutes.ById(routeId) != null : route != null && routeId == 0))
            {
                Trace?.Record(HandoffStep.ReturnOffered, this, id,
                    edgeRoutes.ById(routeId)?.Side ?? (across ? route!.Value.Side : route!.Value.Reverse));
                Queue(new(Op.ReturnEdge, id, SupportsDesk ? routeId : across ? 1 : 0, offset));
            }
        }
    }

    internal void DeferReturn(int id, int routeId, int offset)
    {
        lock (gate)
        {
            if (!controller || closed || id <= 0 || active != id || !SupportsMappedReturn ||
                !CurrentMap || edgeRoutes.ById(routeId) is not { } track || offset is < 0 or > 65535) return;
            Trace?.Record(HandoffStep.ReturnBusy, this, id, track.Side);
            Queue(new(Op.ReturnBusy, id, routeId, offset));
        }
    }

    internal void Send(Op kind, int x, int y)
    {
        lock (gate)
            if (!closed && active != 0 && controller) Queue(new(kind, active, x, y));
    }

    internal void Return()
    {
        lock (gate)
        {
            if (closed || !controller || (active | pending) == 0) return;
            int id = active | pending;
            active = pending = 0;
            CompleteRequest(0);
            route = null;
            Queue(new(Op.Release, id));
            Changed?.Invoke(false);
        }
    }

    internal void Receive(Frame packet, byte[]? block = null)
    {
        lock (gate)
        {
            if (closed) return;
            if (packet.Id <= 0) throw new InvalidDataException();
            switch (packet.Kind)
            {
                case Op.PointerSpeed:
                    ReceivePointer(packet);
                    break;
                case Op.Screens or Op.DeskPlan or Op.DeskAck:
                    ReceiveDesk(packet, block);
                    break;
                case Op.EdgePlan or Op.EdgePairPlan or Op.EdgeReply:
                    ReceiveEdgePlan(packet);
                    break;
                case >= Op.ClipMode and <= Op.DragEnd or Op.DragReady:
                    ReceiveClip(packet, block);
                    break;
                case Op.ParcelOffer or Op.ParcelStop:
                    ReceiveParcel(packet);
                    break;
                case Op.AudioEndpoint or Op.VideoEndpoint or Op.ParcelEndpoint:
                    ReceiveEndpoint(packet);
                    break;
                case Op.AudioChoice:
                    ReceiveAudioChoice(packet);
                    break;
                case Op.VideoOffer or Op.VideoAccept or Op.VideoStop:
                    ReceiveVideo(packet);
                    break;
                case Op.Ping:
                    Queue(new(Op.Pong, packet.Id));
                    break;
                case Op.Pong:
                    if (packet.Id == ping && pong != ping)
                    {
                        pong = ping;
                        responseAt = Environment.TickCount64;
                    }
                    break;
                case Op.Request or Op.DeskRequest when !controller && active == 0 && packet.Id > serial:
                    serial = packet.Id;
                    var requested = packet.Kind == Op.DeskRequest ? ReadDeskRequest(packet) : Crossing.Read(packet);
                    bool manual = SupportsMappedReturn && SupportsDesk && packet.Kind == Op.DeskRequest &&
                        packet.Y == 0 && packet.X > 0 && packet.X == edgeRevision && Edges.Ready;
                    if (packet.Kind == Op.DeskRequest && requested == null && !manual)
                    {
                        Trace?.Record(HandoffStep.StaleMap, this, serial, Edge.Off);
                        Queue(new(Op.Decline, serial));
                        break;
                    }
                    long entering = Stopwatch.GetTimestamp();
                    if (VideoBlocksInput || requested is Crossing next &&
                        (!AllowsEdge(next) || !input.Enter(next, edgeRoutes.At(next.Reverse, next.RouteId))))
                    {
                        Trace?.Record(HandoffStep.Declined, this, serial, requested?.Reverse ?? Edge.Off, entering);
                        Queue(new(Op.Decline, serial));
                        break;
                    }
                    route = requested;
                    manualRevision = manual ? packet.X : 0;
                    firstMovement = true;
                    motion.Reset();
                    active = serial;
                    if (requested == null) Trace?.Record(HandoffStep.ManualEntry, this, active, Edge.Off);
                    if (Trace?.Enabled == true && requested is Crossing landed)
                        Trace.Record(HandoffStep.Placed, this, active, landed.Reverse, entering,
                            input is DesktopInput ? DesktopEdge.InsetAt(landed.Reverse, edgeRoutes.At(landed.Reverse, landed.RouteId)) : -1);
                    Changed?.Invoke(true);
                    Queue(new(Op.Grant, active));
                    break;
                case Op.Decline when controller:
                    if (packet.Id != pending) return;
                    Trace?.Record(HandoffStep.Declined, this, pending, route?.Side ?? Edge.Off, requestStart);
                    pending = 0;
                    CompleteRequest(0);
                    route = null;
                    Declined?.Invoke(packet.Id);
                    break;
                case Op.Grant when controller:
                    if (packet.Id != pending) return;
                    active = pending;
                    pending = 0;
                    Trace?.Record(HandoffStep.Confirmed, this, active, route?.Side ?? Edge.Off, requestStart);
                    CompleteRequest(active);
                    Changed?.Invoke(true);
                    break;
                case Op.ReturnBusy when !controller && SupportsMappedReturn:
                    if (packet.Id != active || !CurrentMap) return;
                    if (packet.Y is < 0 or > 65535 || edgeRoutes.ById(packet.X) == null)
                        throw new InvalidDataException();
                    ReturnDeferred?.Invoke(active, packet.X, packet.Y);
                    break;
                case Op.ReturnEdge when controller:
                    if (packet.Id != active) return;
                    if (packet.Y is < 0 or > 65535) throw new InvalidDataException();
                    if (SupportsDesk)
                    {
                        if (!CurrentMap) return;
                        var exit = edgeRoutes.ById(packet.X) ?? throw new InvalidDataException();
                        ReturnOffered?.Invoke(active, packet.Y, exit.Side, packet.X);
                        break;
                    }
                    if (route is not Crossing passage || packet.X != 0 && (!pairedRule || packet.X != 1))
                        throw new InvalidDataException();
                    ReturnOffered?.Invoke(active, packet.Y, packet.X == 0 ? passage.Side : passage.Reverse, 0);
                    break;
                case Op.Release when !controller && packet.Id <= serial:
                    if (packet.Id == revokedByDisplayChange) revokedByDisplayChange = 0;
                    if (packet.Id != active) return;
                    active = 0;
                    route = null;
                    input.Release();
                    Changed?.Invoke(false);
                    break;
                // The peer can still have frames in flight until its Release catches up.
                case Op.Move or Op.Wheel or Op.Button or Op.Key or Op.PixelMove when !controller && packet.Id == revokedByDisplayChange:
                    break;
                case Op.Move or Op.Wheel or Op.Button or Op.Key or Op.PixelMove when !controller && packet.Id == active:
                    if (!desktop && (packet.Kind == Op.PixelMove || packet.Kind == Op.Key && packet.X is 1 or 0x15b or 0x15c))
                        throw new InvalidDataException("Input requires protocol 8.");
                    if (SupportsAdaptive && packet.Kind is Op.Move or Op.PixelMove)
                    {
                        packet = ScalePointer(packet);
                        if (packet.X == 0 && packet.Y == 0) break;
                    }
                    if (!input.Apply(packet)) throw new InvalidOperationException("Windows не приняла ввод.");
                    if (firstMovement && packet.Kind is Op.Move or Op.PixelMove)
                    {
                        firstMovement = false;
                        Trace?.Record(HandoffStep.FirstMotion, this, active, route?.Reverse ?? Edge.Off);
                    }
                    break;
                default: throw new InvalidDataException();
            }
        }
    }

    private async Task ReadLoop(Stream stream)
    {
        byte[] buffer = new byte[Frame.Length];
        while (true)
        {
            await stream.ReadExactlyAsync(buffer, stop.Token);
            var packet = Frame.Read(buffer);
            byte[]? data = null;
            if (packet.Kind == Op.ClipData)
            {
                if (packet.X < 1 || packet.X > (desktop ? ClipBlock : TextBlockSize))
                    throw new InvalidDataException("Invalid clipboard frame.");
                data = new byte[packet.X];
                await stream.ReadExactlyAsync(data, stop.Token);
            }
            else if (packet.Kind is Op.Screens or Op.DeskPlan)
            {
                if (!SupportsDesk || packet.X is < 1 or > DeskBlock) throw new InvalidDataException();
                data = new byte[packet.X];
                await stream.ReadExactlyAsync(data, stop.Token);
            }
            Receive(packet, data);
        }
    }

    private async Task WriteLoop(Stream stream)
    {
        const int batch = Frame.Length * 32;
        byte[] buffer = new byte[batch + ClipBlock];
        while (await output.WaitToReadAsync())
        {
            int n = 0;
            while (n < batch && output.TryRead(out var packet))
            {
                if (packet.Kind == Op.ClipData)
                {
                    n += WriteClip(packet, buffer.AsSpan(n));
                    break;
                }
                packet.Write(buffer.AsSpan(n));
                n += Frame.Length;
                if (packet.Body is { } body)
                {
                    body.CopyTo(buffer, n);
                    n += body.Length;
                    break;
                }
            }
            if (n != 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, n), stop.Token);
                Array.Clear(buffer, 0, n);
            }
        }
    }

    private async Task Watchdog()
    {
        using var clock = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await clock.WaitForNextTickAsync(stop.Token))
        {
            lock (gate)
            {
                var now = Environment.TickCount64;
                ExpireClip(now);
                ExpireAudio(now);
                ExpireVideo(now);
                if (now - responseAt >= 1500)
                {
                    Trace?.Record(HandoffStep.HeartbeatTimeout, this, active | pending, route?.Side ?? Edge.Off);
                    throw new TimeoutException();
                }
                if (pending != 0 && now - askedAt >= 1500)
                {
                    Trace?.Record(HandoffStep.GrantTimeout, this, pending, route?.Side ?? Edge.Off, requestStart);
                    Return();
                }
                if (ping == pong) Queue(new(Op.Ping, ++ping));
            }
        }
    }

    internal async Task Run(Stream stream, CancellationToken ct)
    {
        using var cancel = ct.Register(Dispose);
        responseAt = Environment.TickCount64;
        var workers = new[] {ReadLoop(stream), WriteLoop(stream), Watchdog()};
        try { await await Task.WhenAny(workers); }
        finally
        {
            Dispose();
            stream.Dispose();
            try { await Task.WhenAll(workers); }
            catch (Exception) when (stop.IsCancellationRequested) { /* Primary error is returned above. */ }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            Trace?.Record(HandoffStep.Disconnected, this, active | pending, route?.Side ?? Edge.Off);
            if (parcel != null) EndParcel(parcel, ParcelError.Connection);
            StopAudioLease();
            RevokeVideo();
            ResetClip();
            active = pending = 0;
            CompleteRequest(0);
            route = null;
            if (!controller) input.Release();
            output.Complete();
            stop.Cancel();
        }
    }
}
