namespace Ultax;

internal enum EdgeStatus { Off, Waiting, Ready, Choose, Missing, Ambiguous, Blocked }

internal readonly record struct EdgeRange(int First, int Last)
{
    internal int Count => Last - First + 1;
    internal bool Contains(int pixel) => pixel >= First && pixel <= Last;
}

// All geometry stays on its owner. Only the relative position in the ordered
// list of usable pixels crosses the network.
internal sealed class EdgeTrack(Display[] layout, Display monitor, Edge side, EdgeRange[] ranges)
{
    internal Display Monitor => monitor;
    internal Edge Side => side;
    internal IReadOnlyList<EdgeRange> Ranges => ranges;
    internal int Length { get; } = ranges.Sum(r => r.Count);
    internal ScreenPoint Point(int x, int y) => monitor.Contains(x, y)
        ? new(monitor.Width, monitor.Height, x - monitor.X, y - monitor.Y) : default;

    internal bool Matches(Display[] current) => layout.Length == current.Length &&
        layout.All(screen => current.Contains(screen));

    internal int Segment(int pixel)
    {
        for (int i = 0; i < ranges.Length; ++i)
            if (ranges[i].Contains(pixel)) return i;
        return -1;
    }

    internal int? Offset(int pixel)
    {
        int before = 0;
        foreach (var range in ranges)
        {
            if (range.Contains(pixel))
                return (int)Math.Round((before + pixel - range.First) * 65535.0 / (Length - 1));
            before += range.Count;
        }
        return null;
    }

    internal (int X, int Y) Landing(int offset)
    {
        if (offset is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(offset));
        int index = (int)Math.Round((Length - 1) * (offset / 65535.0));
        foreach (var range in ranges)
        {
            if (index < range.Count)
            {
                var point = new ScreenPoint(monitor.Width, monitor.Height, 0, 0);
                var local = point.LandingAt(side, range.First + index);
                return (monitor.X + local.X, monitor.Y + local.Y);
            }
            index -= range.Count;
        }
        throw new InvalidOperationException("No landing pixel");
    }
}

internal sealed class EdgeMap(Display[] screens, string path)
{
    internal static readonly EdgeMap Empty = new([], "");
    internal IReadOnlyList<Display> Screens => screens;
    internal Display? Selected => path.Length == 0 ? (screens.Length == 1 ? screens[0] : null) :
        screens.FirstOrDefault(d => StringComparer.OrdinalIgnoreCase.Equals(d.Path, path));

    internal bool Valid => screens.Length is > 0 and <= 32 && screens.Count(d => (d.Flags & 1) != 0) == 1 &&
        screens.All(s => !s.Test && s.Width is >= 128 and <= 65536 && s.Height is >= 128 and <= 65536 &&
            s.X is >= -32768 and <= 32767 && s.Y is >= -32768 and <= 32767 &&
            s.X + s.Width <= 32768 && s.Y + s.Height <= 32768 && (s.Flags & 4) == 0 &&
            s.Path.Length > 0 && screens.Count(d => StringComparer.OrdinalIgnoreCase.Equals(s.Path, d.Path)) == 1 &&
            screens.All(d => ReferenceEquals(d, s) || !s.Overlaps(d)));

    internal (EdgeStatus Status, EdgeTrack? Track) Resolve(Crossing? rule, bool receiving)
    {
        if (rule is not { Valid: true } plan) return (EdgeStatus.Off, null);
        if (!Valid) return (EdgeStatus.Ambiguous, null);
        if (Selected is not { } source)
            return (path.Length == 0 ? EdgeStatus.Choose : EdgeStatus.Missing, null);
        Edge side = receiving ? plan.Reverse : plan.Side;
        bool vertical = side is Edge.Left or Edge.Right;
        int span = (vertical ? source.Height : source.Width) - 1;
        int first = Math.Max(plan.Guard, (span * plan.From + 99) / 100);
        int last = Math.Min(span - plan.Guard, span * plan.To / 100);
        int origin = vertical ? source.Y : source.X;
        // A monitor touching only part of this side removes exactly its shared
        // pixels. Interior seams always belong to the local Windows desktop.
        var covered = new List<EdgeRange>();
        foreach (var other in screens)
        {
            bool touches = side switch
            {
                Edge.Left => other.X + other.Width == source.X,
                Edge.Right => source.X + source.Width == other.X,
                Edge.Top => other.Y + other.Height == source.Y,
                Edge.Bottom => source.Y + source.Height == other.Y,
                _ => false
            };
            if (!touches) continue;
            int start = (vertical ? other.Y : other.X) - origin;
            int end = start + (vertical ? other.Height : other.Width) - 1;
            if (start <= last && end >= first) covered.Add(new(start, end));
        }
        var free = new List<EdgeRange>();
        foreach (var part in covered.OrderBy(p => p.First))
        {
            if (part.First - first >= 2) free.Add(new(first, part.First - 1));
            first = Math.Max(first, part.Last + 1);
        }
        if (last > first) free.Add(new(first, last));
        return free.Count == 0 ? (EdgeStatus.Blocked, null) :
            (EdgeStatus.Ready, new EdgeTrack(screens, source, side, free.ToArray()));
    }
}
