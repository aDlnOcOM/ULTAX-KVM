using System.Runtime.InteropServices;

namespace Ultax;

// Explicit user action on A. Do not enumerate titles, change activation,
// resize, or touch minimized, maximized, owned, cloaked or tool windows.
internal static class WindowRecovery
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Bounds(int left, int top, int right, int bottom)
    {
        internal int Left = left, Top = top, Right = right, Bottom = bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal int Size;
        internal Bounds Monitor, Work;
        internal int Flags;
    }

    private delegate bool Visit(nint window, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Visit visit, nint data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Bounds rect);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y,
        int width, int height, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute,
        out int value, int size);

    internal static (int X, int Y)? Position(Display source, Bounds window, Bounds work)
    {
        if (!source.Ultax || !source.Available || window.Left >= window.Right || window.Top >= window.Bottom ||
            !source.Contains(window.Left, window.Top) || !source.Contains(window.Right - 1, window.Bottom - 1) ||
            work.Left >= work.Right || work.Top >= work.Bottom) return null;
        // Keep the title bar accessible even for a window larger than the primary work area.
        int x = Math.Min(window.Left - source.X, Math.Max(0, work.Right - work.Left - (window.Right - window.Left)));
        int y = Math.Min(window.Top - source.Y, Math.Max(0, work.Bottom - work.Top - (window.Bottom - window.Top)));
        return (work.Left + x, work.Top + y);
    }

    internal static int Request(VirtualDisplay plan, Display[] current)
    {
        if (plan.OwnedTarget(current) is not { } source || DesktopInput.UltaxDesktopReady() == 0) return -1;
        var primary = current.Single(s => (s.Flags & 1) != 0);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(primary.Handle, ref info) || (info.Flags & 1) == 0) return -1;
        const int owner = 4, style = -16, extendedStyle = -20, caption = 0xc00000, child = 0x40000000;
        const int toolWindow = 0x80, noActivate = 0x08000000, cloaked = 14;
        const uint moveOnly = 0x4000 | 0x200 | 0x10 | 0x4 | 0x1; // async, keep owner/Z, activation, size
        int requested = 0;
        bool Move(nint window, nint data)
        {
            if (!IsWindowVisible(window) || IsIconic(window) || IsZoomed(window) || GetWindow(window, owner) != 0 ||
                (GetWindowLongW(window, style) & (caption | child)) != caption ||
                (GetWindowLongW(window, extendedStyle) & (toolWindow | noActivate)) != 0 ||
                DwmGetWindowAttribute(window, cloaked, out int hidden, sizeof(int)) != 0 || hidden != 0 ||
                !GetWindowRect(window, out var bounds)) return true;
            if (Position(source, bounds, info.Work) is { } point &&
                SetWindowPos(window, 0, point.X, point.Y, 0, 0, moveOnly)) requested++;
            return true;
        }
        return EnumWindows(Move, 0) ? requested : -1;
    }
}
