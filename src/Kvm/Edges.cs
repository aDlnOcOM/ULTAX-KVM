using System.IO;
using System.Runtime.InteropServices;

namespace Ultax;

internal enum Edge { Off, Left, Right, Top, Bottom }

// Side is the edge on computer A. Offset runs from top to bottom or left to right.
internal readonly record struct Crossing(Edge Side, int Delay, int Offset, int Guard = 32, int From = 0, int To = 100)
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
        if (!Valid) throw new ArgumentOutOfRangeException(nameof(Side));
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
        const int inset = 24;
        return edge switch
        {
            Edge.Left => (inset, along), Edge.Right => (Width - 1 - inset, along),
            Edge.Top => (along, inset), Edge.Bottom => (along, Height - 1 - inset),
            _ => throw new ArgumentOutOfRangeException(nameof(edge))
        };
    }
}

// After a switch, cancellation or topology change the pointer must leave the edge.
internal sealed class EdgeGate
{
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
        if (distance >= 12) armed = true;
        int span = point.Span(edge);
        int part = track?.Segment(along) ?? 0;
        if (part != segment) { since = null; segment = part; }
        // Mapped ranges have already applied the guard and percentages. For a
        // shared edge the percentages refer to the overlap, not the full panel.
        bool outside = track == null && (along < guard || span - along < guard ||
            along * 100 < span * from || along * 100 > span * to);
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
    private struct CursorInfo
    {
        public int Size, Flags;
        public nint Cursor;
        public int X, Y;
    }
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int metric);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out WindowRecovery.Bounds area);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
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
            if (track.Side != edge || !track.Matches(Inventory())) return false;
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
