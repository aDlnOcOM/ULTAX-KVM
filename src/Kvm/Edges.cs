using System.IO;
using System.Runtime.InteropServices;

namespace Ultax;

internal enum Edge { Off, Left, Right, Top, Bottom }

// Side is the edge on computer A. Offset runs from top to bottom or left to right.
internal readonly record struct Crossing(Edge Side, int Delay, int Offset, int Guard = 32, int From = 0, int To = 100,
    int RouteId = 0, int Revision = 0)
{
    internal static bool ValidDelay(int delay) => delay is 0 or 50 or 100 or 200 or 350 or 500 or 750;
    internal static int EffectiveDelay(int delay, bool paired, bool modern) =>
        delay == 0 && (paired || !modern) ? 50 : delay;
    internal static bool ValidZone(int guard, int from, int to) =>
        guard is >= 0 and <= 128 && from >= 0 && to <= 100 && from <= to - 5 && to >= 5;
    internal bool Valid => Side is >= Edge.Left and <= Edge.Bottom && ValidDelay(Delay) &&
                           Offset is >= 0 and <= 65535 && ValidZone(Guard, From, To);
    internal Edge Reverse => Side switch
    {
        Edge.Left => Edge.Right, Edge.Right => Edge.Left, Edge.Top => Edge.Bottom,
        Edge.Bottom => Edge.Top, _ => throw new InvalidOperationException()
    };

    internal Frame Request(int id)
    {
        if (!Valid || RouteId is < 0 or > 1024 || (RouteId != 0) != (Revision > 0))
            throw new ArgumentOutOfRangeException(nameof(Side));
        if (RouteId != 0) return new(Op.DeskRequest, id, Revision, (RouteId << 16) | Offset);
        return new Frame(Op.Request, id, (Guard << 20) | (Delay << 8) | (int)Side,
            (To << 24) | (From << 16) | Offset);
    }

    internal static Crossing? Read(Frame packet)
    {
        if (packet.X == 0 && packet.Y == 0) return null;
        var crossing = new Crossing((Edge)(packet.X & 255), (packet.X >> 8) & 4095, packet.Y & 65535,
            packet.X >> 20, (packet.Y >> 16) & 255, packet.Y >> 24);
        return crossing.Valid ? crossing : throw new InvalidDataException("Invalid edge request.");
    }
}

internal readonly record struct ScreenPoint(int Width, int Height, int X, int Y)
{
    internal const int Inset = 3;
    internal bool Valid => Width >= 128 && Height >= 128 &&
                           X >= 0 && Y >= 0 && X < Width && Y < Height;
    internal int Distance(Edge edge) => edge switch
    {
        Edge.Left => X, Edge.Right => Width - 1 - X, Edge.Top => Y,
        Edge.Bottom => Height - 1 - Y, _ => int.MaxValue
    };
    private static bool Vertical(Edge edge) => edge is Edge.Left or Edge.Right;
    internal int Along(Edge edge) => Vertical(edge) ? Y : X;
    internal int Span(Edge edge) => (Vertical(edge) ? Height : Width) - 1;
    internal int Fraction(Edge edge) => (int)Math.Round(Along(edge) * 65535.0 / Span(edge));

    internal (int X, int Y) Landing(Edge edge, int offset) =>
        LandingAt(edge, (int)Math.Round(Span(edge) * (offset / 65535.0)));

    internal (int X, int Y) LandingAt(Edge edge, int along)
    {
        return edge switch
        {
            Edge.Left => (Inset, along), Edge.Right => (Width - 1 - Inset, along),
            Edge.Top => (along, Inset), Edge.Bottom => (along, Height - 1 - Inset),
            _ => throw new ArgumentOutOfRangeException(nameof(edge))
        };
    }
}

// After a switch, cancellation or topology change the pointer must leave the edge.
internal sealed class EdgeGate
{
    // Keep the 0.1.2 release distance independent of the landing position.
    internal const int RearmDistance = 12;

    // The peer has already positioned its cursor by the time the grant arrives.
    // Tolerate small recoil at the original seam, but never cross a gap or
    // a protected corner just because Windows still reports the same monitor.
    internal static bool StillAtEntry(ScreenPoint point, Crossing crossing, EdgeTrack? mapped)
    {
        var side = crossing.Side;
        if (!point.Valid || point.Distance(side) >= Math.Max(ScreenPoint.Inset + 1, mapped?.Depth ?? 1))
            return false;
        int along = point.Along(side);
        if (mapped == null)
            return InZone(along, point.Span(side), crossing.Guard, crossing.From, crossing.To);
        if (mapped.Side != side) return false;
        var landing = mapped.Landing(crossing.Offset);
        int start = mapped.Point(landing.X, landing.Y).Along(side);
        int segment = mapped.Segment(along);
        return segment >= 0 && segment == mapped.Segment(start);
    }

    private static bool InZone(int along, int span, int guard, int from, int to) =>
        along >= guard && span - along >= guard && along * 100 >= span * from && along * 100 <= span * to;

    private bool armed;
    private long? since;
    private EdgeTrack? track;
    private int segment;
    private (Edge, int, int, int, int, int, int) layout;

    internal void Reset() { since = null; armed = false; }

    internal int? Sample(ScreenPoint point, Edge edge, int delay, long now, int guard = 32, int from = 0,
        int to = 100, EdgeTrack? mapped = null)
    {
        var next = (edge, delay, point.Width, point.Height, guard, from, to);
        if (layout != next || mapped != track) { Reset(); layout = next; track = mapped; }
        if (!point.Valid || edge == Edge.Off) { Reset(); return null; }
        int distance = point.Distance(edge);
        int along = point.Along(edge);
        // A landing in the 8 px shared strip must not trigger a delayed bounce.
        // Require a deliberate move away before allowing the reverse transfer.
        if (distance >= RearmDistance) armed = true;
        int span = point.Span(edge);
        int part = track?.Segment(along) ?? 0;
        if (part != segment) { since = null; segment = part; }
        // Mapped ranges have already applied the guard and percentages. For a
        // shared edge the percentages refer to the overlap, not the full panel.
        bool outside = track == null && !InZone(along, span, guard, from, to);
        if (!armed || distance >= (track?.Depth ?? 1) || part < 0 || outside)
        {
            since = null;
            return null;
        }
        since ??= now;
        if (now - since < delay) return null;
        Reset();
        return track == null ? point.Fraction(edge) : track.Offset(along);
    }
}

internal static class DesktopEdge
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct CursorInfo
    {
        public int Size, Flags;
        public nint Cursor;
        public int X, Y;
    }
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int metric);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    internal static CursorInfo? CursorState()
    {
        var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        return GetCursorInfo(ref cursor) ? cursor : null;
    }
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out WindowRecovery.Bounds area);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public WindowRecovery.Bounds Display, Work;
        public int Flags;
    }
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("UltaxInput.dll")] private static extern int UltaxBusy();

    internal static bool Single => GetSystemMetrics(80) == 1;
    internal static bool Free => DesktopInput.UltaxDesktopReady() != 0 && UltaxBusy() == 0;

    internal static void ReturnCursor(VirtualDisplay plan)
    {
        var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (DesktopInput.UltaxDesktopReady() == 0 || !GetCursorInfo(ref cursor)) return;
        if (plan.ReturnPoint(VideoDevice.List(), cursor.X, cursor.Y) is { } point)
            SetCursorPos(point.X, point.Y);
    }

    internal static ScreenPoint Read(EdgeTrack? track = null)
    {
        var c = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref c) || c.Flags != 1) return default;
        if (track != null) return track.Point(c.X, c.Y);
        if (!Single) return default;
        return new(GetSystemMetrics(0), GetSystemMetrics(1), c.X, c.Y);
    }

    internal static int InsetAt(Edge side, EdgeTrack? track)
    {
        var c = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (side == Edge.Off || !GetCursorInfo(ref c) || track == null && !Single) return -1;
        var point = track?.Point(c.X, c.Y) ?? new ScreenPoint(GetSystemMetrics(0), GetSystemMetrics(1), c.X, c.Y);
        return point.Valid ? point.Distance(side) : -1;
    }

    internal static (ScreenPoint First, ScreenPoint Second) ReadPair(EdgeTrack first, EdgeTrack second)
    {
        var c = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref c) || c.Flags != 1) return default;
        return (first.Point(c.X, c.Y), second.Point(c.X, c.Y));
    }

    internal static Display[] Inventory()
    {
        try { return VideoDevice.List(); }
        catch (Exception error) when (error is IOException or DllNotFoundException or EntryPointNotFoundException)
        { return []; }
    }

    // Recheck physical rectangles on the hot path. Full device paths and
    // descriptions are resolved when the monitor map is built or changed.
    internal static bool CurrentLayout(IReadOnlyList<Display> monitors)
    {
        if (monitors.Count == 0 || GetSystemMetrics(80) != monitors.Count) return false;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        foreach (var screen in monitors)
        {
            if (!GetMonitorInfoW(screen.Handle, ref info) ||
                info.Display.Left != screen.X || info.Display.Top != screen.Y ||
                info.Display.Right != screen.X + screen.Width || info.Display.Bottom != screen.Y + screen.Height ||
                (info.Flags & 1) != (screen.Flags & 1)) return false;
        }
        return true;
    }

    internal static bool Allowed(WindowRecovery.Bounds area, int x, int y) =>
        x >= area.Left && y >= area.Top && x < area.Right && y < area.Bottom;

    internal static bool Move(int x, int y) =>
        GetClipCursor(out var area) && Allowed(area, x, y) && SetCursorPos(x, y);

    internal static bool Place(Edge edge, int offset, EdgeTrack? track = null)
    {
        if (edge == Edge.Off || offset is < 0 or > 65535 || DesktopInput.UltaxDesktopReady() == 0)
            return false;
        if (track != null)
        {
            if (track.Side != edge || !track.IsCurrent()) return false;
            var position = track.Landing(offset);
            return Move(position.X, position.Y);
        }
        if (!Single) return false;
        var screen = new ScreenPoint(GetSystemMetrics(0), GetSystemMetrics(1), 0, 0);
        if (!screen.Valid) return false;
        var (x, y) = screen.Landing(edge, offset);
        return Move(x, y);
    }
}
