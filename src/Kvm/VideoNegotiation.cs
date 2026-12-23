using System.IO;

namespace Ultax;

internal enum VideoMode { Jpeg, Hardware, Software }

internal readonly record struct VideoSample(VideoMode Mode, int Sequence, int Bytes, double Milliseconds);

// Version 1 has no format exchange. Version 2 tests a synthetic grey frame
// before screen capture starts. Version 3 repeats that handshake at each
// approved resolution change. Both endpoints keep the tested codec state.
internal sealed class VideoNegotiation : IDisposable
{
    private H264? codec;
    internal VideoMode Mode { get; private set; }
    internal H264? Codec => codec;
    internal int FrameRate => Mode == VideoMode.Jpeg ? 15 : 30;

    internal VideoState Configure(Stream stream, VideoQuality quality, int mbps, CancellationToken ct)
    {
        bool resize = Pairing.CanResize(stream);
        do
        {
            Dispose();
            var route = quality.Current;
            if (resize)
            {
                var header = new byte[Frame.Length];
                new Frame(Op.VideoSize, route.Id, route.Width | ((int)quality.Reason << 16), route.Height).Write(header);
                stream.WriteAsync(header, ct).AsTask().GetAwaiter().GetResult();
            }
            var rate = quality.ForceJpeg ? 0 : VideoQuality.Bitrate(route, mbps);
            Sender(stream, route, resize ? rate : mbps < 0 ? rate : Math.Min(20, mbps), ct);
            if (!resize || rate == 0 || Mode != VideoMode.Jpeg || Math.Max(route.Width, route.Height) <= 1280 ||
                !quality.Reduce(VideoReason.Codec)) return new(route, Mode, quality.Reason);
        } while (true);
    }

    internal VideoState Resize(Stream stream, VideoQuality quality, Frame header, CancellationToken ct, bool allowH264)
    {
        int width = header.X & 65535;
        var reason = (VideoReason)(header.X >> 16);
        var next = quality.Current with { Width = width, Height = header.Y };
        if (header.Kind != Op.VideoSize || header.Id != next.Id || !Enum.IsDefined(reason) || !quality.Steps.Contains(next))
            throw new InvalidDataException("Unapproved video size.");
        Dispose();
        Receiver(stream, next, ct, allowH264);
        return new(next, Mode, reason);
    }

    public void Dispose()
    {
        codec?.Dispose();
        codec = null;
        Mode = VideoMode.Jpeg;
    }

    internal ReadOnlyMemory<byte> TryEncoder(VideoRoute route, int mbps, CancellationToken token)
    {
        if (mbps == 0 || route.Width % 2 != 0 || route.Height % 2 != 0) return default;
        int count = H264.HardwareCount();
        byte[] grey = Enumerable.Repeat((byte)96, 16).ToArray();
        for (int i = 0; i <= count; ++i)
        {
            token.ThrowIfCancellationRequested();
            var kind = i == count ? H264.Software : i;
            codec = H264.Open(kind, route, mbps);
            if (codec == null) continue;
            try
            {
                var probe = codec.Encode(grey, 2, 2);
                H264.Validate(probe.Span, route, true);
                Mode = kind == H264.Software ? VideoMode.Software : VideoMode.Hardware;
                return probe;
            }
            catch (Exception e) when (e is VideoFailure or InvalidDataException) { Dispose(); }
        }
        return default;
    }

    internal void Sender(Stream stream, VideoRoute route, int mbps, CancellationToken ct)
    {
        if (!Pairing.CanNegotiate(stream)) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(10000);
        var token = deadline.Token;
        var probe = TryEncoder(route, mbps, token);
        var header = new byte[Frame.Length];
        new Frame(Op.VideoFormat, route.Id, (int)Mode, probe.Length).Write(header);
        stream.WriteAsync(header, token).AsTask().GetAwaiter().GetResult();
        if (!probe.IsEmpty) stream.WriteAsync(probe, token).AsTask().GetAwaiter().GetResult();
        stream.ReadExactlyAsync(header, token).AsTask().GetAwaiter().GetResult();
        var reply = Frame.Read(header);
        if (reply == new Frame(Op.VideoFormat, route.Id)) Dispose();
        else if (reply != new Frame(Op.VideoFormat, route.Id, (int)Mode)) throw new InvalidDataException();
    }

    internal void Receiver(Stream stream, VideoRoute route, CancellationToken ct, bool allowH264)
    {
        if (!Pairing.CanNegotiate(stream)) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(10000);
        var token = deadline.Token;
        var header = new byte[Frame.Length];
        stream.ReadExactlyAsync(header, token).AsTask().GetAwaiter().GetResult();
        var offer = Frame.Read(header);
        if (offer.Kind != Op.VideoFormat || offer.Id != route.Id || !Enum.IsDefined((VideoMode)offer.X) ||
            offer.Y < 0 || offer.Y > route.FrameLimit || (offer.X == 0) != (offer.Y == 0))
            throw new InvalidDataException();
        if (offer.Y > 0)
        {
            var probe = new byte[offer.Y];
            stream.ReadExactlyAsync(probe, token).AsTask().GetAwaiter().GetResult();
            codec = allowH264 ? H264.Open(H264.Decoder, route) : null;
            if (codec != null)
            {
                try
                {
                    var test = codec.Decode(probe, true);
                    var pixel = new byte[4];
                    test.CopyPixels(new System.Windows.Int32Rect(route.Width / 2, route.Height / 2, 1, 1), pixel, 4, 0);
                    if (pixel[0] is < 80 or > 112) Dispose();
                    else Mode = (VideoMode)offer.X;
                }
                catch (Exception e) when (e is VideoFailure or InvalidDataException) { Dispose(); }
            }
        }
        new Frame(Op.VideoFormat, route.Id, (int)Mode).Write(header);
        stream.WriteAsync(header, token).AsTask().GetAwaiter().GetResult();
    }
}
