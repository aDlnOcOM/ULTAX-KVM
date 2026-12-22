using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace Ultax;

// The local cursor can still move across several monitors during a foreground
// grant. Keep clicks inside ULTAX while the operator is controlling the peer.
internal sealed partial class ControlWindow
{
    private readonly List<Window> companions = [];
    internal bool LayoutDenied { get; private set; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out WindowRecovery.Bounds rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after,
        int x, int y, int width, int height, uint flags);
    private const uint KeepFocus = 0x0010 | 0x0004; // SWP_NOACTIVATE | SWP_NOZORDER

    internal static bool Fit(nint window, Display monitor)
    {
        // Moving to a different DPI may cause Windows to suggest a size once.
        for (int i = 0; i < 2; ++i)
        {
            if (!SetWindowPos(window, 0, monitor.X, monitor.Y, monitor.Width, monitor.Height, KeepFocus) ||
                !GetWindowRect(window, out var bounds)) return false;
            if (bounds.Left == monitor.X && bounds.Top == monitor.Y &&
                bounds.Right == monitor.X + monitor.Width && bounds.Bottom == monitor.Y + monitor.Height)
                return true;
        }
        return false;
    }

    private static nint KeepOwnerActive(nint window, int id, nint w, nint l, ref bool handled)
    {
        if (id != 0x0021) return 0; // WM_MOUSEACTIVATE
        handled = true;
        return 3; // MA_NOACTIVATE
    }

    private bool PrepareDisplays(Display[] monitors, Display? selected, string peer)
    {
        if (DesktopEdge.Single) return monitors.Length <= 1;
        var main = selected ?? monitors.FirstOrDefault(d => (d.Flags & 1) != 0);
        if (monitors.Length < 2 || main == null || !monitors.Contains(main) || !Fit(hwnd, main)) return false;
        foreach (var screen in monitors)
        {
            if (screen == main) continue;
            var panel = new Window
            {
                Title = Title, Owner = this, ShowInTaskbar = false, ShowActivated = false,
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
                Width = 180, Height = 48, Topmost = true, Cursor = Cursors.None, Background = Paint.B("#01000000"),
                Content = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                    Background = Paint.B("#15181D"), Margin = new(0,12,0,0), Padding = new(16,11,16,11),
                    CornerRadius = new(4), Child = new TextBlock
                    {
                        Text = $"ULTAX KVM    ·    {peer}    ·    Esc — вернуться", Foreground = Paint.B("#F2C681")
                    }
                }
            };
            companions.Add(panel);
            var handle = new WindowInteropHelper(panel).EnsureHandle();
            HwndSource.FromHwnd(handle)?.AddHook(KeepOwnerActive);
            panel.Closed += (_,_) => { if (!closing && IsVisible) Close(); };
            panel.Show();
            if (closing || !Fit(handle, screen)) return false;
        }
        var current = DesktopEdge.Inventory();
        return IsActive && hwnd == DesktopInput.GetForegroundWindow() &&
            monitors.Length == current.Length && monitors.All(current.Contains);
    }

    internal static void PlacePrompt(Window popup, EdgeTrack track, int offset)
    {
        nint handle = new WindowInteropHelper(popup).Handle;
        Position(handle, track.Monitor, track.Landing(offset));
    }

    internal static void Position(nint panel, Display monitor, (int X, int Y) point)
    {
        for (int i = 0; i < 2; ++i)
        {
            if (!GetWindowRect(panel, out var rect)) return;
            int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
            int x = Math.Clamp(point.X - width / 2, monitor.X, monitor.X + Math.Max(0, monitor.Width - width));
            int y = Math.Clamp(point.Y - height / 2, monitor.Y, monitor.Y + Math.Max(0, monitor.Height - height));
            if (!SetWindowPos(panel, 0, x, y, 0, 0, KeepFocus | 1)) return;
        }
    }
}
