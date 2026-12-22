using System.IO;

namespace Ultax;

internal enum VideoMode { Jpeg, Hardware, Software }

internal readonly record struct VideoSample(VideoMode Mode, int Sequence, int Bytes, double Milliseconds);

// Version 1 has no format exchange. Version 2 tests a synthetic grey frame
// before screen capture starts. Both endpoints keep the tested codec state.
internal sealed class VideoNegotiation : IDisposable
{
    private H264? codec;
    internal VideoMode Mode { get; private set; }
    internal H264? Codec => codec;
    internal int FrameRate => Mode == VideoMode.Jpeg ? 15 : 30;

    public void Dispose()
    {
        codec?.Dispose();
        codec = null;
        Mode = VideoMode.Jpeg;
    }

    private ReadOnlyMemory<byte> TryEncoder(VideoRoute route, int mbps, CancellationToken token)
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
            offer.Y is < 0 or > VideoStream.MaxBytes || (offer.X == 0) != (offer.Y == 0))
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
