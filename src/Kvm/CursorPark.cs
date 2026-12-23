using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Ultax;

// Only the receiving PC can park after an acknowledged edge return. A hotkey
// release, a disconnect or a new local action must leave the desktop alone.
internal sealed class CursorPark
{
    internal readonly record struct Offer(int Grant, Edge Side, int X, int Y, nint Foreground, long At)
    {
        internal bool Matches(DesktopEdge.CursorInfo? current, nint foreground, long now) =>
            current is { Flags: 1, Cursor: not 0 } c && c.X == X && c.Y == Y &&
            Foreground != 0 && Foreground == foreground && now - At is >= 0 and <= 750;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string title,
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")] private static extern nint LoadCursorW(nint instance, nint resource);

    private readonly DispatcherTimer watch = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(32) };
    private Offer? pending;
    private Offer parked;
    private Link? owner;
    private nint surface, previous;

    internal CursorPark() => watch.Tick += (_, _) =>
    {
        if (owner is not { Active: false, IsClosed: false } session || session.VideoBlocksInput ||
            DesktopInput.GetForegroundWindow() != parked.Foreground ||
            DesktopEdge.CursorState() is not { } c || c.X != parked.X || c.Y != parked.Y ||
            c.Cursor != 0 || DesktopInput.UltaxDesktopReady() == 0 || DesktopInput.ModifiersHeld()) Clear();
    };

    internal void Prepare(int grant, Edge side)
    {
        pending = DesktopEdge.CursorState() is { Flags: 1, Cursor: not 0 } c
            ? new(grant, side, c.X, c.Y, DesktopInput.GetForegroundWindow(), Environment.TickCount64) : null;
    }

    internal void OnGrantChanged(Link session, bool active)
    {
        var offer = pending;
        Clear();
        if (active || offer is not Offer point) return;
        bool hidden = !session.IsClosed && !session.Active && !session.VideoBlocksInput && (!session.SupportsDesk || session.Edges.Ready) &&
            DesktopEdge.Free && TryHide(point);
        if (hidden)
        {
            owner = session;
            watch.Start();
        }
        else Clear();
        session.Trace?.Record(hidden ? HandoffStep.Parked : HandoffStep.ParkSkipped, session, point.Grant, point.Side);
    }

    private bool TryHide(Offer point)
    {
        if (!point.Matches(DesktopEdge.CursorState(), DesktopInput.GetForegroundWindow(), Environment.TickCount64))
            return false;
        // WS_EX_NOACTIVATE | LAYERED | TOOLWINDOW | TRANSPARENT | TOPMOST.
        // This one-pixel surface never takes focus, captures the mouse or eats a click.
        const uint styles = 0x08000000 | 0x80000 | 0x80 | 0x20 | 8;
        surface = CreateWindowExW(styles, "STATIC", "", 0x80000000, point.X, point.Y, 1, 1, 0, 0, 0, 0);
        if (surface == 0 || !SetLayeredWindowAttributes(surface, 0, 1, 2)) return false;
        ShowWindow(surface, 4); // SW_SHOWNOACTIVATE
        if (!point.Matches(DesktopEdge.CursorState(), DesktopInput.GetForegroundWindow(), Environment.TickCount64))
            return false;
        parked = point;
        previous = SetCursor(0);
        if (previous == 0) previous = LoadCursorW(0, 32512); // IDC_ARROW
        return DesktopEdge.CursorState() is { Cursor: 0, Flags: not 2 };
    }

    internal void Clear()
    {
        pending = null;
        watch.Stop();
        if (surface != 0)
        {
            if (previous != 0 && DesktopInput.UltaxDesktopReady() != 0 &&
                DesktopEdge.CursorState() is { Cursor: 0, Flags: not 2 })
                SetCursor(previous);
            DestroyWindow(surface);
            surface = previous = 0;
        }
        if (owner is { } session) session.Trace?.Record(HandoffStep.Restored, session, parked.Grant, parked.Side);
        owner = null;
    }
}

public partial class MainWindow
{
    private readonly CursorPark parkedCursor = new();

    private void OfferReturn(Link session, int id, int offset, Edge side, bool across = false, int routeId = 0)
    {
        parkedCursor.Prepare(id, side);
        session.OfferReturn(id, offset, across, routeId);
    }
}
