using System.IO;
using System.Net;
using System.Net.Security;

namespace Ultax;

internal readonly record struct VideoRoute(int Id, int Width, int Height, bool Accepted = false)
{
    internal bool Busy => Id > 0;
    internal bool Valid => Busy && Width is >= 1 and <= 3840 && Height is >= 1 and <= 3840 &&
        Math.Min(Width, Height) <= 2160;
    internal bool FullHd => Valid && Math.Max(Width, Height) <= 1920 && Math.Min(Width, Height) <= 1080;
    internal int FrameLimit => FullHd ? VideoStream.MaxBytes : 12 * 1024 * 1024;
    internal Frame Hello => new(Op.VideoAccept, Id, Width, Height);
}

internal sealed partial class Link
{
    private VideoRoute video;
    private int lastVideo;
    private long deadlineVideo;
    private CancellationTokenSource? videoLease;
    private bool videoSupported;
    internal bool SupportsAdaptive { get; init; }
    internal bool SupportsParallelMedia { get; init; }
    internal bool VideoBlocksInput => !SupportsParallelMedia && Video.Busy;
    internal event Action? VideoChanged;
    internal VideoRoute Video { get { lock (gate) return video; } }
    internal void EnableVideo(bool supported) { lock (gate) videoSupported = supported; }
    internal CancellationToken VideoToken(VideoRoute route)
    {
        lock (gate)
            return videoLease != null && video == route ? videoLease.Token : new CancellationToken(true);
    }

    private void SetVideo(VideoRoute route)
    {
        if (closed) return;
        video = route;
        RenewEndpoint(ref videoEndpoint, route.Accepted);
        if (route.Accepted) videoLease = new();
        else deadlineVideo = Environment.TickCount64 + 90000;
        VideoChanged?.Invoke();
    }

    private void RevokeVideo()
    {
        if (!video.Busy) return;
        var lease = videoLease;
        videoLease = null;
        RenewEndpoint(ref videoEndpoint, false);
        video = default;
        lease?.Cancel();
        if (!closed) VideoChanged?.Invoke();
    }

    internal bool OfferVideo(int width, int height)
    {
        lock (gate)
        {
            var next = new VideoRoute(lastVideo + 1, width, height);
            if (!controller || !videoSupported || closed || video.Busy || !next.Valid || !SupportsAdaptive && !next.FullHd ||
                !SupportsParallelMedia && (active != 0 || pending != 0)) return false;
            lastVideo = next.Id;
            Queue(new(Op.VideoOffer, next.Id, width, height));
            SetVideo(next);
            return !closed;
        }
    }

    internal bool AcceptVideo(VideoRoute offer, bool localApproval = false)
    {
        lock (gate)
        {
            if (controller || closed || !offer.Busy || offer.Accepted || offer != video) return false;
            if (SupportsParallelMedia ? !localApproval : active != 0) return false;
            Queue(offer.Hello);
            SetVideo(offer with { Accepted = true });
            return !closed;
        }
    }

    internal void StopVideo(int id)
    {
        lock (gate)
        {
            if (closed || !video.Busy || video.Id != id) return;
            Queue(new(Op.VideoStop, id));
            RevokeVideo();
        }
    }

    private void ExpireVideo(long now)
    {
        if (video.Busy && !video.Accepted && now >= deadlineVideo) StopVideo(video.Id);
    }

    private void ReceiveVideo(Frame frame)
    {
        if (!videoSupported) return;
        if (!controller && frame.Kind == Op.VideoOffer && frame.Id > lastVideo)
        {
            lastVideo = frame.Id;
            var offer = new VideoRoute(frame.Id, frame.X, frame.Y);
            if (!SupportsParallelMedia && active != 0 || video.Busy || !offer.Valid || !SupportsAdaptive && !offer.FullHd)
                Queue(new(Op.VideoStop, frame.Id));
            else SetVideo(offer);
        }
        else if (frame.Id == video.Id && frame.Kind == Op.VideoStop) RevokeVideo();
        else if (controller && video.Busy && !video.Accepted && frame == video.Hello)
            SetVideo(video with { Accepted = true });
    }
}

internal static partial class Pairing
{
    private static readonly SslApplicationProtocol VideoProtocol = new("ultax-video/1");
    private static readonly SslApplicationProtocol AdaptiveVideo = new("ultax-video/2");
    private static readonly SslApplicationProtocol VariableVideo = new("ultax-video/3");
    internal static bool CanResize(Stream stream) =>
        stream is SslStream tls && tls.NegotiatedApplicationProtocol == VariableVideo;
    internal static bool CanNegotiate(Stream stream) => CanResize(stream) ||
        stream is SslStream tls && tls.NegotiatedApplicationProtocol == AdaptiveVideo;
    internal const int VideoPort = 24832;

    internal static Task<SslStream> OpenVideo(PairedConnection pair, bool controller, VideoRoute route,
        IPAddress local, IPAddress peer, CancellationToken ct, int port = VideoPort, bool legacy = false, Link? session = null)
    {
        if (!pair.SupportsVideo || !route.Valid || !route.Accepted) throw new InvalidOperationException();
        if (pair.SupportsAdaptive && !legacy)
            return OpenMedia(pair, controller, local, peer, ct, port, VariableVideo,
                route.Hello, f => f == route.Hello, session: session);
        if (!route.FullHd) throw new InvalidOperationException();
        return OpenMedia(pair, controller, local, peer, ct, port, legacy ? VideoProtocol : AdaptiveVideo,
            route.Hello, f => f == route.Hello, legacy ? null : VideoProtocol, session);
    }
}
