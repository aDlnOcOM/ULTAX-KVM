using System.IO;

namespace Ultax;

internal sealed class ChannelPortError(string message) : IOException(message);

internal sealed partial class Link
{
    // Null for versions 3–8. Each negotiated port belongs to one accepted
    // operation. An early message is retained until the media worker starts.
    internal PortPlan? MediaPorts { get; init; }
    internal int ControlPort { get; init; } = Lan.Port;
    internal bool SupportsMediaRetry { get; init; }

    private sealed class MediaEndpoint
    {
        internal TaskCompletionSource<int> Offer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Proposed => Offer.Task.IsCompletedSuccessfully ? Offer.Task.Result : 0;
        internal int Confirmed;
        internal CancellationTokenSource? Listener;

        internal void Reject()
        {
            Offer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CancelListener();
        }

        internal void CancelListener()
        {
            if (Listener != null) _ = Listener.CancelAsync();
            Listener = null;
        }
    }

    private MediaEndpoint? audioEndpoint, videoEndpoint;
    internal int ActiveAudioPort { get { lock (gate) return audioEndpoint?.Confirmed ?? 0; } }
    internal int ActiveVideoPort { get { lock (gate) return videoEndpoint?.Confirmed ?? 0; } }

    internal int[] MediaCandidates(Frame hello, int preferred)
    {
        lock (gate)
        {
            CurrentEndpoint(hello);
            return MediaPorts!.Candidates(preferred).Where(p => p != ControlPort &&
                p != audioEndpoint?.Proposed && p != videoEndpoint?.Proposed && p != parcelEndpoint?.Proposed).ToArray();
        }
    }

    private void RenewEndpoint(ref MediaEndpoint? endpoint, bool live)
    {
        endpoint?.Offer.TrySetCanceled();
        endpoint?.CancelListener();
        endpoint = live && MediaPorts != null ? new() : null;
    }

    private (Frame Message, MediaEndpoint Endpoint) CurrentEndpoint(Frame hello)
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

    internal void AnnounceEndpoint(Frame hello, int port, CancellationTokenSource? listener = null)
    {
        lock (gate)
        {
            var (key, endpoint) = CurrentEndpoint(hello);
            if (controller || !endpoint.Offer.TrySetResult(port)) throw new InvalidOperationException();
            endpoint.Listener = listener;
            Queue(key with { Y = port });
        }
    }

    internal void DetachListener(CancellationTokenSource listener)
    {
        lock (gate)
        {
            if (audioEndpoint?.Listener == listener) audioEndpoint.Listener = null;
            if (videoEndpoint?.Listener == listener) videoEndpoint.Listener = null;
            if (parcelEndpoint?.Listener == listener) parcelEndpoint.Listener = null;
        }
    }

    internal void ConfirmEndpoint(Frame hello, int port)
    {
        lock (gate)
        {
            var endpoint = CurrentEndpoint(hello).Endpoint;
            if (port <= 0 || endpoint.Proposed != port) throw new OperationCanceledException("Port changed.");
            endpoint.Confirmed = port;
        }
    }

    // Protocol 14 echoes a declined offer back on the authenticated control
    // connection. Only B chooses a new port. A cannot supply a replacement.
    internal void RejectEndpoint(Frame hello, int port)
    {
        lock (gate)
        {
            var (key, endpoint) = CurrentEndpoint(hello);
            if (!controller || !SupportsMediaRetry || port <= 0 || endpoint.Proposed != port || endpoint.Confirmed != 0)
                throw new ChannelPortError("Порт канала уже изменился.");
            endpoint.Reject();
            RecordRetry(key);
            Queue(key with { Y = port });
        }
    }

    private void RecordRetry(Frame key) => Trace?.Record(key.Kind switch
    {
        Op.AudioEndpoint => HandoffStep.AudioPortRetry,
        Op.VideoEndpoint => HandoffStep.VideoPortRetry,
        _ => HandoffStep.FilePortRetry
    }, this, active, Edge.Off, operation: key.Id);

    private void ReceiveEndpoint(Frame packet)
    {
        if (MediaPorts == null || !controller && !SupportsMediaRetry ||
            packet.Kind == Op.ParcelEndpoint && !SupportsFiles) throw new InvalidDataException("Unexpected endpoint message.");
        var endpoint = packet.Kind switch
        {
            Op.AudioEndpoint when audio.Live && packet.Id == (controller ? audio.LocalId : audio.PeerId) &&
                packet.X == (controller ? audio.PeerId : audio.LocalId) => audioEndpoint,
            Op.ParcelEndpoint when parcel?.Hello.Id == packet.Id && parcel.Hello.X == packet.X => parcelEndpoint,
            Op.VideoEndpoint when video.Accepted && packet.Id == video.Id && packet.X == 0 => videoEndpoint,
            _ => null
        };
        if (endpoint == null) return;
        if (controller) endpoint.Offer.TrySetResult(packet.Y);
        else if (endpoint.Listener != null && endpoint.Proposed == packet.Y && endpoint.Confirmed == 0)
        {
            RecordRetry(packet);
            endpoint.Reject();
        }
    }

    internal async Task<int> WaitEndpoint(Frame hello, int preferred, CancellationToken ct, HashSet<int>? tried = null)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task<int> pendingPort;
            lock (gate) pendingPort = CurrentEndpoint(hello).Endpoint.Offer.Task;
            int port = await pendingPort.WaitAsync(ct);
            if (port == 0) throw new ChannelPortError("Нет доступного порта для этого канала. Проверьте резервы на обоих ПК.");
            if (!PortPlan.Allowed(port) || tried != null && (!tried.Add(port) || tried.Count > 1 + PortPlan.MaxReserves))
                throw new ChannelPortError("Второй ПК сообщил недопустимый или повторный порт.");
            if (port != ControlPort && MediaPorts!.Candidates(preferred).Contains(port)) return port;
            if (tried == null || !SupportsMediaRetry)
                throw new ChannelPortError("Списки резервных портов на двух ПК различаются. Проверьте профили.");
            RejectEndpoint(hello, port);
        }
    }
}
