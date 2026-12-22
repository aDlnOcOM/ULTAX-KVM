using System.IO;
using System.Runtime.InteropServices;

namespace Ultax;

internal enum Edge { Off, Left, Right, Top, Bottom }

// Side is the edge on computer A. Offset runs from top to bottom or left to right.
internal readonly record struct Crossing(Edge Side, int Delay, int Offset)
{
    internal static bool ValidDelay(int delay) => delay is 100 or 200 or 350 or 500;
    internal bool Valid => Side is >= Edge.Left and <= Edge.Bottom && ValidDelay(Delay) &&
                           Offset is >= 0 and <= 65535;
    internal Edge Reverse => Side switch
    {
        Edge.Left => Edge.Right, Edge.Right => Edge.Left, Edge.Top => Edge.Bottom,
        Edge.Bottom => Edge.Top, _ => throw new InvalidOperationException()
    };

    internal Frame Request(int id)
    {
        if (!Valid) throw new ArgumentOutOfRangeException(nameof(Side));
        return new Frame(Op.Request, id, (Delay << 8) | (int)Side, Offset);
    }

    internal static Crossing? Read(Frame packet)
    {
        if (packet.X == 0 && packet.Y == 0) return null;
        var crossing = new Crossing((Edge)(packet.X & 255), packet.X >> 8, packet.Y);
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

    internal (int X, int Y) Landing(Edge edge, int offset)
    {
        const int inset = 24;
        int along = (int)Math.Round(Span(edge) * (offset / 65535.0));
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
    private (Edge, int, int, int) layout;

    internal void Reset() { since = null; armed = false; }

    internal int? Sample(ScreenPoint point, Edge edge, int delay, long now)
    {
        var next = (edge, delay, point.Width, point.Height);
        if (layout != next) { Reset(); layout = next; }
        if (!point.Valid || edge == Edge.Off) { Reset(); return null; }
        int distance = point.Distance(edge);
        int along = point.Along(edge);
        if (distance >= 12) armed = true;
        if (!armed || distance != 0 || along < 32 || point.Span(edge) - along < 32)
        {
            since = null;
            return null;
        }
        since ??= now;
        if (now - since < delay) return null;
        Reset();
        return point.Fraction(edge);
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
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("UltaxInput.dll")] private static extern int UltaxBusy();

    internal static bool Single => GetSystemMetrics(80) == 1;
    internal static bool Free => DesktopInput.UltaxDesktopReady() != 0 && UltaxBusy() == 0;

    internal static ScreenPoint Read()
    {
        var c = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!Single || !GetCursorInfo(ref c) || c.Flags != 1) return default;
        return new(GetSystemMetrics(0), GetSystemMetrics(1), c.X, c.Y);
    }

    internal static bool Place(Edge edge, int offset)
    {
        if (edge == Edge.Off || offset is < 0 or > 65535 || !Single || DesktopInput.UltaxDesktopReady() == 0)
            return false;
        var screen = new ScreenPoint(GetSystemMetrics(0), GetSystemMetrics(1), 0, 0);
        if (!screen.Valid) return false;
        var (x, y) = screen.Landing(edge, offset);
        return SetCursorPos(x, y);
    }
}
