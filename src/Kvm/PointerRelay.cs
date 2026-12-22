using System.Runtime.InteropServices;

namespace Ultax;

// Read the physical distance Windows actually moved on A, including mouse speed
// and acceleration. Leave the user's system settings and cursor clip intact.
internal sealed class PointerRelay(Display? selected,
    Func<(int X, int Y)?>? sample = null, Func<int, int, bool>? move = null)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Position { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Position value);
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint window, ref Position value);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, int message, nint w, nint l);
    [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
    private readonly Func<(int X, int Y)?> read = sample ?? ReadPosition;
    private readonly Func<int,int,bool> place = move ?? DesktopEdge.Move;
    private (int X, int Y) original, last;
    private bool restore;
    private static (int X, int Y)? ReadPosition() => GetCursorPos(out var p) ? (p.X, p.Y) : null;
    private Display? source;
    internal bool Ready { get; private set; }

    internal static void WakeDrag()
    {
        // Notify only this thread's OLE capture window. Moving a stationary
        // pointer alone need not trigger IDropSource::QueryContinueDrag.
        var capture = GetCapture();
        if (capture == 0 || GetWindowThreadProcessId(capture, out uint pid) == 0 ||
            pid != Environment.ProcessId) return;
        if (!GetCursorPos(out var p) || !ScreenToClient(capture, ref p)) p = default;
        int point = (p.X & 65535) | (p.Y << 16);
        PostMessageW(capture, 0x202, 0, point); // WM_LBUTTONUP, no click in the target
    }

    internal bool Begin()
    {
        if (read() is not { } current) return false;
        original = current;
        source = selected ?? DesktopEdge.Inventory().FirstOrDefault(m => m.Contains(original.X, original.Y));
        return Ready = source != null && Center(source);
    }

    private bool Center(Display screen)
    {
        int x = screen.X + screen.Width / 2, y = screen.Y + screen.Height / 2;
        if (!place(x, y)) return false;
        restore = true;
        // The clip can change between the preflight and SetCursorPos. The
        // requested coordinates are never a reliable baseline for the next event.
        if (read() is not { } actual || AtMargin(screen, actual.X, actual.Y)) return false;
        last = actual;
        return true;
    }

    internal static bool AtMargin(Display screen, int x, int y) =>
        x < screen.X + 32 || x >= screen.X + screen.Width - 32 ||
        y < screen.Y + 32 || y >= screen.Y + screen.Height - 32;

    internal (int X, int Y) Read()
    {
        if (source == null || !Ready) return (0,0);
        if (read() is not { } current)
        {
            Ready = false;
            return (0,0);
        }
        var delta = (current.X - last.X, current.Y - last.Y);
        last = current;
        if (AtMargin(source, current.X, current.Y)) Ready = Center(source);
        return delta;
    }

    internal void Restore(bool placedAtEdge = false)
    {
        if (restore && !placedAtEdge && (move != null || DesktopInput.UltaxDesktopReady() != 0))
            place(original.X, original.Y);
        restore = Ready = false;
    }
}
