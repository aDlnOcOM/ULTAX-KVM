namespace Ultax;

// One visit to one seam. A response to a previous grant must never arm a new visit.
internal sealed class EdgeReturn(int grant, EdgeTrack track, int along, nint foreground, long started)
{
    private readonly int segment = track.Segment(along);
    private long next;
    private int lastOffset = -1;
    internal EdgeTrack Track => track;
    internal bool Due(long now) => now >= next;

    internal bool Valid(int current, EdgeTrack? candidate, ScreenPoint point, nint window, long now)
        => current == grant && candidate == track && foreground != 0 && foreground == window &&
            now - started is >= 0 and <= 600 && point.Valid && point.Distance(track.Side) < track.Depth &&
            segment >= 0 && track.Segment(point.Along(track.Side)) == segment;

    internal void Busy(int id, int routeId, int offset, long now)
    {
        if (id == grant && track.RouteId == routeId && lastOffset == offset && next == long.MaxValue)
            next = now + 50;
    }

    // Sending consumes the attempt until A explicitly reports a busy desktop.
    internal int? Take(ScreenPoint point, long now)
    {
        if (!Due(now) || track.Offset(point.Along(track.Side)) is not int offset) return null;
        next = long.MaxValue;
        lastOffset = offset;
        return offset;
    }
}
