using System.IO;

namespace Ultax;

internal sealed class ChannelPortError(string message) : IOException(message);

internal sealed partial class Link
{
    // Null for versions 3–8. Each negotiated port belongs to one accepted
    // operation. An early message is retained until the media worker starts.
    internal PortPlan? MediaPorts { get; init; }
    internal int ControlPort { get; init; } = Lan.Port;
    private TaskCompletionSource<int>? audioEndpoint, videoEndpoint;
    internal int ActiveAudioPort { get { lock (gate) return PortOf(audioEndpoint); } }
    internal int ActiveVideoPort { get { lock (gate) return PortOf(videoEndpoint); } }
    private static int PortOf(TaskCompletionSource<int>? signal) =>
        signal?.Task.IsCompletedSuccessfully == true ? signal.Task.Result : 0;

    internal int[] MediaCandidates(Frame hello, int preferred)
    {
        lock (gate)
        {
            return MediaPorts!.Candidates(preferred).Where(p => p != ControlPort && p != PortOf(audioEndpoint) &&
                p != PortOf(videoEndpoint) && p != PortOf(parcelEndpoint)).ToArray();
        }
    }

    private void RenewEndpoint(ref TaskCompletionSource<int>? signal, bool live)
    {
        signal?.TrySetCanceled();
        signal = live && MediaPorts != null ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
    }

    private (Frame Message, TaskCompletionSource<int> Signal) CurrentEndpoint(Frame hello)
    {
        if (!closed && hello.Kind == Op.AudioChoice && hello == audio.Hello && audio.Live && audioEndpoint != null)
            return (new(Op.AudioEndpoint, controller ? audio.LocalId : audio.PeerId,
                controller ? audio.PeerId : audio.LocalId), audioEndpoint);
        if (!closed && hello.Kind == Op.VideoAccept && hello == video.Hello && video.Accepted && videoEndpoint != null)
            return (new(Op.VideoEndpoint, video.Id), videoEndpoint);
        if (!closed && hello.Kind == Op.ParcelOffer && hello == parcel?.Hello && parcelEndpoint != null)
            return (new(Op.ParcelEndpoint, hello.Id, hello.X), parcelEndpoint);
        throw new OperationCanceledException("Media operation changed.");
    }

    internal void AnnounceEndpoint(Frame hello, int port)
    {
        lock (gate)
        {
            var (key, signal) = CurrentEndpoint(hello);
            if (controller || !signal.TrySetResult(port)) throw new InvalidOperationException();
            Queue(key with { Y = port });
        }
    }

    private void ReceiveEndpoint(Frame packet)
    {
        if (!controller || MediaPorts == null) throw new InvalidDataException("Unexpected endpoint message.");
        if (packet.Kind == Op.AudioEndpoint)
        {
            if (audio.Live && packet.Id == audio.LocalId && packet.X == audio.PeerId)
                audioEndpoint?.TrySetResult(packet.Y);
        }
        else if (packet.Kind == Op.ParcelEndpoint)
        {
            if (!SupportsFiles) throw new InvalidDataException();
            if (parcel != null && parcel.Hello.Id == packet.Id && parcel.Hello.X == packet.X)
                parcelEndpoint?.TrySetResult(packet.Y);
        }
        else if (video.Accepted && packet.Id == video.Id && packet.X == 0)
            videoEndpoint?.TrySetResult(packet.Y);
    }

    internal async Task<int> WaitEndpoint(Frame hello, int preferred, CancellationToken ct)
    {
        Task<int> pendingPort;
        lock (gate) pendingPort = CurrentEndpoint(hello).Signal.Task;
        int port = await pendingPort.WaitAsync(ct);
        if (port == 0) throw new ChannelPortError("На ПК B нет свободных портов для этого канала.");
        if (port == ControlPort || !MediaPorts!.Candidates(preferred).Contains(port))
            throw new ChannelPortError("Списки резервных портов на двух ПК различаются. Проверьте профили.");
        return port;
    }
}
