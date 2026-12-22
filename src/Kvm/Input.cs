using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Axis;

internal sealed class DesktopInput : IInput
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseSample { internal int X, Y, Buttons, Wheel; }
    [DllImport("AxisInput.dll")] internal static extern int AxisValidate(Op kind, int x, int y);
    [DllImport("AxisInput.dll")] private static extern int AxisApply(Op kind, int x, int y);
    [DllImport("AxisInput.dll")] private static extern int AxisEnd();
    [DllImport("AxisInput.dll")] internal static extern int AxisDesktopReady();
    [DllImport("AxisInput.dll")] internal static extern int AxisWatchMouse(nint hwnd);
    [DllImport("AxisInput.dll")] internal static extern int AxisReadMouse(nint input, out MouseSample sample);
    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int code);
    internal static bool ModifiersHeld() =>
        new[] {16, 17, 18, 91, 92, 1, 2, 4}.Any(key => GetAsyncKeyState(key) < 0);

    internal static bool NeedsCleanup { get; private set; }
    public bool Apply(Frame f) => AxisApply(f.Kind, f.X, f.Y) != 0;
    public void Release() => NeedsCleanup = AxisEnd() == 0;
}

// A normal foreground window owns the controller's keyboard messages.
// Switching to another app, Escape, timeout and closing all return control.
internal sealed class ControlWindow : Window
{
    private readonly Link link;
    private readonly double speed;
    private readonly HashSet<int> keys = [];
    private readonly TextBlock message;
    private nint hwnd;
    private double remainderX, remainderY;
    private int? lastX, lastY;
    private bool closing;
    internal ControlWindow(Link session, string peer, double factor)
    {
        link = session;
        speed = factor;
        Title = "Axis KVM — " + peer;
        Icon = (ImageSource)FindResource("Logo");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
        Background = Paint.B("#0E1013");
        FontFamily = (FontFamily)FindResource("Inter");
        Cursor = Cursors.None;
        var stack = new StackPanel {VerticalAlignment = VerticalAlignment.Center};
        stack.Children.Add(new Image {Source = Icon, Width = 52, Margin = new(0,0,0,28)});
        message = new TextBlock {Text = "Подключение к " + peer, Foreground = Paint.B("#F5F5F6"),
            TextAlignment = TextAlignment.Center, FontSize = 26, FontWeight = FontWeights.SemiBold};
        stack.Children.Add(message);
        stack.Children.Add(new TextBlock {Text = "Нажмите Esc, чтобы вернуться на этот ПК",
            Margin = new(0,14,0,0), FontSize = 17, Foreground = Paint.B("#C1C7D2"), TextAlignment = TextAlignment.Center});
        Content = stack;
        SourceInitialized += (_,_) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(WindowMessage);
        };
        Loaded += (_,_) =>
        {
            if (!IsActive || DesktopInput.AxisWatchMouse(hwnd) == 0) { Close(); return; }
            link.Request();
        };
        Deactivated += (_,_) => { if (IsVisible && !closing) Close(); };
        Closing += (_,_) =>
        {
            closing = true;
            DesktopInput.AxisWatchMouse(0);
            link.Return();
        };
    }

    internal void Granted(string peer) => message.Text = "Управление на " + peer;

    private nint WindowMessage(nint window, int id, nint w, nint l, ref bool handled)
    {
        if (!IsActive || !IsVisible || window != DesktopInput.GetForegroundWindow()) return 0;
        if (id == 0xFF && w == 0 && link.Active)
        {
            int mode = DesktopInput.AxisReadMouse(l, out var m);
            if (mode == 0) return 0;
            if (mode == 2)
            {
                int x = m.X, y = m.Y;
                m.X = (x - (lastX ?? x)) / 16;
                m.Y = (y - (lastY ?? y)) / 16;
                lastX = x; lastY = y;
            }
            remainderX += m.X * speed;
            remainderY += m.Y * speed;
            int dx = (int)remainderX, dy = (int)remainderY;
            remainderX -= dx; remainderY -= dy;
            if (dx != 0 || dy != 0)
                link.Send(Op.Move, Math.Clamp(dx,-8192,8192), Math.Clamp(dy,-8192,8192));
            for (int i = 0; i < 5; ++i)
            {
                if ((m.Buttons & (1 << (i * 2))) != 0) link.Send(Op.Button, i, 1);
                if ((m.Buttons & (2 << (i * 2))) != 0) link.Send(Op.Button, i, 0);
            }
            if ((m.Buttons & 1024) != 0) link.Send(Op.Wheel, 0, m.Wheel);
            if ((m.Buttons & 2048) != 0) link.Send(Op.Wheel, 1, m.Wheel);
            return 0;
        }
        if (id is not (0x100 or 0x101 or 0x104 or 0x105)) return 0;
        bool down = id is 0x100 or 0x104;
        if (w == 27)
        {
            handled = true;
            if (down) Close();
            return 0;
        }
        if (w == 91 || w == 92 || (w == 9 && (l.ToInt64() & (1L << 29)) != 0)) return 0;
        int scan = (int)((l.ToInt64() >> 16) & 511);
        if (DesktopInput.AxisValidate(Op.Key, scan, down ? 1 : 0) == 0) return 0;
        handled = true;
        if (!link.Active) return 0;
        if (down) keys.Add(scan);
        else if (!keys.Remove(scan)) return 0;
        link.Send(Op.Key, scan, down ? 1 : 0);
        return 0;
    }
}
