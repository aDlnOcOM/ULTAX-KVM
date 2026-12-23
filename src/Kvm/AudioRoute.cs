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

    internal bool ChooseAudio(AudioMode mode)
    {
        lock (gate)
        {
            if (!soundSupported || closed || !Enum.IsDefined(mode) || mode == audio.Local) return false;
            if (mode != AudioMode.Off && (audio.Live || !controller && active != 0)) return false;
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
        var negotiated = pair.SupportsPorts ? session?.MediaPorts : null;
        Socket socket;
        if (!controller)
        {
            TcpListener bound;
            try { bound = Lan.Listen(local, negotiated == null ? [port] : session!.MediaCandidates(greeting, port)); }
            catch (SocketException)
            {
                if (negotiated != null) session!.AnnounceEndpoint(greeting, 0);
                throw;
            }
            using var listener = bound;
            if (negotiated != null) session!.AnnounceEndpoint(greeting, ((IPEndPoint)listener.LocalEndpoint).Port);
            while (true)
            {
                socket = await listener.AcceptSocketAsync(token);
                if (socket.RemoteEndPoint is IPEndPoint ep && ep.Address.Equals(peer)) break;
                socket.Dispose();
            }
        }
        else
        {
            if (negotiated != null) port = await session!.WaitEndpoint(greeting, port, token);
            while (true)
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.Bind(new IPEndPoint(local, 0));
                    await socket.ConnectAsync(new IPEndPoint(peer, port), token);
                    break;
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused)
                {
                    socket.Dispose();
                    await Task.Delay(120, token);
                }
                catch { socket.Dispose(); throw; }
            }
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
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
}
