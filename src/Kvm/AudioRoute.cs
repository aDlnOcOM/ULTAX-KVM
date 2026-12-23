using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace Ultax;

internal enum AudioMode { Off, Send, Listen }

internal readonly record struct AudioRoute(AudioMode Local, AudioMode Peer, int LocalId, int PeerId)
{
    internal bool Live => (Local, Peer) is (AudioMode.Send, AudioMode.Listen) or (AudioMode.Listen, AudioMode.Send);
    internal bool Waiting => !Live && Local != AudioMode.Off;
    internal Frame Hello => new(Op.AudioChoice, LocalId, (int)Local, PeerId);
    internal bool Matches(Frame f) => Live && f == new Frame(Op.AudioChoice, PeerId, (int)Peer, LocalId);
}

internal sealed partial class Link
{
    private bool soundSupported;
    private AudioRoute audio;
    private AudioMode repeatAudio;
    private CancellationTokenSource? soundLease;
    private long audioRequestedAt;
    internal event Action? AudioChanged;
    internal AudioRoute Audio { get { lock (gate) return closed ? default : audio; } }

    internal void EnableAudio(bool supported)
    {
        lock (gate) soundSupported = supported;
    }

    internal CancellationToken AudioToken(AudioRoute expected)
    {
        lock (gate)
            return !closed && audio == expected && soundLease != null ? soundLease.Token : new CancellationToken(true);
    }

    private void StopAudioLease()
    {
        var previous = soundLease;
        soundLease = null;
        RenewEndpoint(ref audioEndpoint, false);
        previous?.Cancel();
    }

    private void AudioTransition()
    {
        StopAudioLease();
        if (closed) return;
        if (audio.Live) soundLease = new CancellationTokenSource();
        RenewEndpoint(ref audioEndpoint, audio.Live);
        AudioChanged?.Invoke();
    }

    internal AudioMode RepeatAudio { get { lock (gate) return closed ? AudioMode.Off : repeatAudio; } }

    // A repeat is opt-in on B and scoped to this exact session and direction.
    internal bool PermitAudioRepeat(AudioRoute expected, bool localApproval)
    {
        lock (gate)
        {
            if (!localApproval || closed || controller || !SupportsParallelMedia || audio != expected || !audio.Live)
                return false;
            repeatAudio = expected.Local;
            return true;
        }
    }

    internal void RevokeAudioRepeat() { lock (gate) repeatAudio = AudioMode.Off; }

    internal bool ResumeAudio(AudioRoute request)
    {
        lock (gate)
        {
            if (closed || controller || audio != request || request.Local != AudioMode.Off ||
                !(request with { Local = repeatAudio }).Live) return false;
            return ChooseAudio(repeatAudio, localApproval: true);
        }
    }

    internal bool ChooseAudio(AudioMode mode, bool localApproval = false, AudioRoute? expected = null)
    {
        lock (gate)
        {
            if (!soundSupported || closed || !Enum.IsDefined(mode) || mode == audio.Local ||
                expected.HasValue && expected.Value != audio) return false;
            if (mode != AudioMode.Off && (audio.Live ||
                !controller && (SupportsParallelMedia ? !localApproval : active != 0))) return false;
            if (mode != repeatAudio) repeatAudio = AudioMode.Off;
            bool stopRoute = audio.Live;
            audio = audio with { Local = mode, LocalId = audio.LocalId + 1,
                Peer = stopRoute ? AudioMode.Off : audio.Peer };
            audioRequestedAt = Environment.TickCount64;
            Queue(new(Op.AudioChoice, audio.LocalId, (int)mode));
            AudioTransition();
            return true;
        }
    }

    private void ReceiveAudioChoice(Frame command)
    {
        if (!soundSupported || command.Id <= audio.PeerId || command.Y != 0 ||
            command.X is < 0 or > (int)AudioMode.Listen) return;
        bool live = audio.Live;
        audio = audio with { Peer = (AudioMode)command.X, PeerId = command.Id };
        if (live)
        {
            // A peer cannot resume a stopped stream with a new offer.
            audio = audio with { Local = AudioMode.Off, LocalId = audio.LocalId + 1 };
            Queue(new(Op.AudioChoice, audio.LocalId, 0));
        }
        AudioTransition();
    }

    private void ExpireAudio(long now)
    {
        if (audio.Waiting && now - audioRequestedAt >= 90000) ChooseAudio(AudioMode.Off);
    }
}

internal static partial class Pairing
{
    private static readonly SslApplicationProtocol AudioProtocol = new("ultax-audio/1");
    internal const int AudioPort = 24831;

    internal static async Task<SslStream> OpenAudio(PairedConnection pair, bool controller, AudioRoute route,
        IPAddress local, IPAddress peer, CancellationToken ct, int port = AudioPort, Link? session = null)
    {
        if (!pair.SupportsAudio || !route.Live) throw new InvalidOperationException();
        return await OpenMedia(pair, controller, local, peer, ct, port, AudioProtocol, route.Hello, route.Matches, session: session);
    }

    // Each media channel is pinned to the two identities already confirmed on the control connection.
    private static async Task<SslStream> OpenMedia(PairedConnection pair, bool controller, IPAddress local,
        IPAddress peer, CancellationToken ct, int port, SslApplicationProtocol protocol, Frame greeting,
        Func<Frame, bool> matches, SslApplicationProtocol? fallback = null, Link? session = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        var token = deadline.Token;
        Link? negotiated = pair.SupportsPorts && session?.MediaPorts != null ? session : null;
        bool retry = pair.SupportsMediaRetry && negotiated?.SupportsMediaRetry == true;
        Socket socket;
        try
        {
            socket = controller
                ? await ConnectMedia(local, peer, port, greeting, negotiated, retry, token, ct)
                : await AcceptMedia(local, peer, port, greeting, negotiated, retry, token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ChannelPortError("Истекло время подключения канала. Проверьте доступность портов на обоих ПК.");
        }

        var stream = new SslStream(new NetworkStream(socket, ownsSocket: true), false,
            (_, cert, _, _) => cert != null && CryptographicOperations.FixedTimeEquals(
                cert.GetCertHash(HashAlgorithmName.SHA256), pair.PeerPin));
        try
        {
            socket.NoDelay = true;
            List<SslApplicationProtocol> protocols = fallback.HasValue ? [protocol, fallback.Value] : [protocol];
            if (protocol == AudioProtocol) socket.SendBufferSize = socket.ReceiveBufferSize = 16384;
            if (controller)
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "ULTAXKVM", ClientCertificates = new() { pair.Certificate },
                    EnabledSslProtocols = Allowed, ApplicationProtocols = protocols,
                    AllowRenegotiation = false, AllowTlsResume = false
                }, token);
            else
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = pair.Certificate, ClientCertificateRequired = true,
                    EnabledSslProtocols = Allowed, ApplicationProtocols = protocols,
                    AllowRenegotiation = false, AllowTlsResume = false
                }, token);
            if (!stream.IsMutuallyAuthenticated || !protocols.Contains(stream.NegotiatedApplicationProtocol))
                throw new AuthenticationException();
            var hello = new byte[Frame.Length];
            greeting.Write(hello);
            await stream.WriteAsync(hello, token);
            await stream.ReadExactlyAsync(hello, token);
            if (!matches(Frame.Read(hello))) throw new InvalidDataException("Media route changed.");
            negotiated?.ConfirmEndpoint(greeting, ((IPEndPoint)(controller ? socket.RemoteEndPoint! : socket.LocalEndPoint!)).Port);
            return stream;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            stream.Dispose();
            throw new ChannelPortError("Порт доступен. Истекло время подтверждения защищённого канала.");
        }
        catch { stream.Dispose(); throw; }
    }

    private static async Task<Socket> AcceptMedia(IPAddress local, IPAddress peer, int preferred, Frame hello,
        Link? session, bool retry, CancellationToken ct)
    {
        int[] candidates = session?.MediaCandidates(hello, preferred) ?? [preferred];
        for (int i = 0; i < candidates.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            TcpListener bound;
            try { bound = Lan.Listen(local, [candidates[i]]); }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            { continue; }
            using var listener = bound;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            session?.AnnounceEndpoint(hello, candidates[i], retry ? attempt : null);
            try
            {
                while (true)
                {
                    var accepted = await listener.AcceptSocketAsync(attempt.Token);
                    if (accepted.RemoteEndPoint is IPEndPoint ep && ep.Address.Equals(peer))
                    {
                        // Stop accepting declines before handing the socket to TLS.
                        session?.DetachListener(attempt);
                        if (!attempt.IsCancellationRequested) return accepted;
                    }
                    accepted.Dispose();
                    attempt.Token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) when (retry && !ct.IsCancellationRequested)
            {
                // A rejected exactly this offer, or the operation ended.
                // AnnounceEndpoint verifies the operation again before publishing.
            }
            finally { session?.DetachListener(attempt); }
        }
        session?.AnnounceEndpoint(hello, 0);
        throw new ChannelPortError("Нет доступного порта для этого канала. Проверьте резервы на обоих ПК.");
    }

    private static async Task<Socket> ConnectMedia(IPAddress local, IPAddress peer, int preferred, Frame hello,
        Link? session, bool retry, CancellationToken ct, CancellationToken caller)
    {
        HashSet<int>? seen = retry ? new() : null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int port;
            try { port = session == null ? preferred : await session.WaitEndpoint(hello, preferred, ct, seen); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && !caller.IsCancellationRequested)
            {
                throw new ChannelPortError("ПК B не сообщил порт канала вовремя. Повторите запрос.");
            }
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.Bind(new IPEndPoint(local, 0));
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (retry) attempt.CancelAfter(900);
                await socket.ConnectAsync(new IPEndPoint(peer, port), attempt.Token);
                return socket;
            }
            catch (OperationCanceledException) when (retry && !ct.IsCancellationRequested)
            {
                socket.Dispose();
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused ||
                retry && e.SocketErrorCode == SocketError.TimedOut)
            {
                socket.Dispose();
                if (!retry) { await Task.Delay(120, ct); continue; }
            }
            catch { socket.Dispose(); throw; }
            ct.ThrowIfCancellationRequested();
            session!.RejectEndpoint(hello, port);
        }
    }
}
