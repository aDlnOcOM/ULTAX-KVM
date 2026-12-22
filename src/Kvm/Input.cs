using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Ultax;

internal sealed class DesktopInput : IInput
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseSample { internal int X, Y, Buttons, Wheel; }
    [DllImport("UltaxInput.dll")] internal static extern int UltaxValidate(Op kind, int x, int y);
    [DllImport("UltaxInput.dll")] private static extern int UltaxApply(Op kind, int x, int y);
    [DllImport("UltaxInput.dll")] private static extern int UltaxEnd();
    [DllImport("UltaxInput.dll")] internal static extern int UltaxDesktopReady();
    [DllImport("UltaxInput.dll")] internal static extern int UltaxWatchMouse(nint hwnd);
    [DllImport("UltaxInput.dll")] internal static extern int UltaxReadMouse(nint input, out MouseSample sample);
    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int code);
    internal static bool ModifiersHeld() =>
        new[] {16, 17, 18, 91, 92, 1, 2, 4}.Any(key => GetAsyncKeyState(key) < 0);

    internal static bool NeedsCleanup { get; private set; }
    public bool Enter(Crossing crossing, EdgeTrack? track) =>
        DesktopEdge.Free && DesktopEdge.Place(crossing.Reverse, crossing.Offset, track);
    public bool Apply(Frame f) => UltaxApply(f.Kind, f.X, f.Y) != 0;
    public void Release() => NeedsCleanup = UltaxEnd() == 0;
}

// A normal foreground window owns the controller's keyboard messages.
// Switching to another app, Escape, timeout and closing all return control.
internal sealed partial class ControlWindow : Window
{
    private readonly Link link;
    private readonly double speed;
    private readonly HashSet<int> keys = [];
    private readonly TextBlock message;
    private nint hwnd;
    private double remainderX, remainderY;
    private int? lastX, lastY;
    private bool closing;
    internal int RequestId { get; private set; }
    internal bool FocusDenied { get; private set; }
    internal int ReturnOffset { get; private set; }
    internal Edge ReturnSide { get; private set; }
    internal ControlWindow(Link session, string peer, double factor, Crossing? crossing,
        Display[]? monitors = null, Display? selected = null)
    {
        link = session;
        speed = factor;
        Title = "ULTAX KVM — " + peer;
        Icon = (ImageSource)FindResource("Logo");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = monitors is { Length: > 1 } ? WindowState.Normal : WindowState.Maximized;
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
        if (crossing is Crossing passage)
        {
            ReturnOffset = passage.Offset;
            ReturnSide = passage.Side;
            // The desktop remains visible. Only this foreground window receives input.
            AllowsTransparency = true;
            WindowState = WindowState.Normal;
            Left = Top = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
            Background = Paint.B("#01000000");
            Topmost = true;
            message.FontSize = 14;
            var strip = new StackPanel { Orientation = Orientation.Horizontal };
            strip.Children.Add(new Image { Source = Icon, Width = 20, Margin = new(0,0,10,0) });
            stack.Children.Remove(message);
            strip.Children.Add(message);
            strip.Children.Add(new TextBlock { Text = "Esc  ·  Вернуться", Foreground = Paint.B("#F2C681"),
                FontSize = 14, Margin = new(20,0,0,0) });
            Content = new Border { Background = Paint.B("#15181D"), BorderBrush = Paint.B("#F2C681"),
                BorderThickness = new(1), CornerRadius = new(4), VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0,12,0,0), Padding = new(16,11,16,11),
                Child = strip };
        }
        else Content = stack;
        SourceInitialized += (_,_) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(WindowMessage);
        };
        Loaded += (_,_) =>
        {
            if (!IsActive || hwnd != DesktopInput.GetForegroundWindow())
            {
                FocusDenied = true;
                Close();
                return;
            }
            if (monitors != null && !PrepareDisplays(monitors, selected, peer))
            {
                LayoutDenied = true;
                if (!closing) Close();
                return;
            }
            if (crossing != null && !DesktopEdge.Free || DesktopInput.UltaxWatchMouse(hwnd) == 0)
            {
                Close();
                return;
            }
            RequestId = link.Request(crossing);
            if (RequestId == 0) Close();
        };
        Deactivated += (_,_) => { if (IsVisible && !closing) Close(); };
        Closing += (_,_) =>
        {
            closing = true;
            DesktopInput.UltaxWatchMouse(0);
            link.Return();
            foreach (var panel in companions)
                if (panel.IsVisible) panel.Close();
        };
    }

    internal void Granted(string peer) => message.Text = "Управление на " + peer;

    internal void ReturnAt(int offset, Edge side)
    {
        ReturnSide = side;
        ReturnOffset = offset;
        Close();
    }

    private nint WindowMessage(nint window, int id, nint w, nint l, ref bool handled)
    {
        if (!IsActive || !IsVisible || window != DesktopInput.GetForegroundWindow()) return 0;
        if (id == 0xFF && w == 0 && link.Active)
        {
            int mode = DesktopInput.UltaxReadMouse(l, out var m);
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
        if (DesktopInput.UltaxValidate(Op.Key, scan, down ? 1 : 0) == 0) return 0;
        handled = true;
        if (!link.Active) return 0;
        if (down) keys.Add(scan);
        else if (!keys.Remove(scan)) return 0;
        link.Send(Op.Key, scan, down ? 1 : 0);
        return 0;
    }
}
