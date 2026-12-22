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

// Only the explicitly granted, active foreground surface owns input.
internal sealed partial class ControlWindow : Window
{
    private readonly Link link;
    private readonly double speed;
    private readonly HashSet<int> keys = [];
    private nint hwnd;
    private double remainderX, remainderY;
    private int? lastX, lastY;
    private bool closing;
    private readonly PointerRelay? pointer;
    internal int RequestId { get; private set; }
    internal bool FocusDenied { get; private set; }
    internal int ReturnOffset { get; private set; }
    internal Edge ReturnSide { get; private set; }
    internal ControlWindow(Link session, string peer, double factor, Crossing? crossing,
        Display[]? monitors = null, Display? selected = null, bool matchPointer = true,
        ShortcutKey? returnChord = null, int existingGrant = 0)
    {
        link = session;
        this.returnChord = returnChord ?? KeyBindings.Default.Return;
        speed = factor;
        Title = "ULTAX KVM — " + peer;
        Icon = (ImageSource)FindResource("Logo");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        AllowsTransparency = true;
        Left = Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
        Background = Paint.B("#01000000");
        Topmost = true;
        Cursor = Cursors.None;
        ForceCursor = true;
        Content = new Border();
        if (crossing is Crossing passage)
        {
            ReturnOffset = passage.Offset;
            ReturnSide = passage.Side;
        }
        if (matchPointer && session.SupportsV8) pointer = new(selected);
        SourceInitialized += (_,_) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(WindowMessage);
        };
        Loaded += (_,_) =>
        {
            if (closing) return;
            if (!IsActive || hwnd != DesktopInput.GetForegroundWindow()) Activate();
            if (!IsActive || hwnd != DesktopInput.GetForegroundWindow())
            {
                FocusDenied = true;
                Close();
                return;
            }
            if (monitors != null && !PrepareDisplays(monitors, selected))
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
            // Reuse the drag grant. A second edge request would move B back
            // to the entry edge after a successful drop.
            if (existingGrant != 0)
            {
                if (link.Current != (existingGrant, crossing)) { Close(); return; }
                RequestId = existingGrant;
                Granted();
                return;
            }
            RequestId = link.Request(crossing);
            if (RequestId == 0) Close();
        };
        Deactivated += (_,_) => { if (IsVisible && !closing) Close(); };
        Closing += (_,_) =>
        {
            closing = true;
            systemKeys?.Dispose();
            DesktopInput.UltaxWatchMouse(0);
            link.Return();
            if (Mouse.OverrideCursor == Cursors.None) Mouse.OverrideCursor = null;
            pointer?.Restore();
            foreach (var panel in companions)
                if (panel.IsVisible) panel.Close();
        };
    }

    internal void Granted()
    {
        if (closing || !IsActive || hwnd != DesktopInput.GetForegroundWindow()) return;
        Mouse.OverrideCursor = Cursors.None;
        SetCursor(0);
        pointer?.Begin();
        BeginSystemKeys();
    }

    internal void ReturnAt(int offset, Edge side)
    {
        ReturnSide = side;
        ReturnOffset = offset;
        Close();
    }

    private void MoveBy(Op kind, double x, double y)
    {
        remainderX += x * speed;
        remainderY += y * speed;
        int dx = (int)remainderX, dy = (int)remainderY;
        remainderX -= dx; remainderY -= dy;
        if (dx != 0 || dy != 0)
            link.Send(kind, Math.Clamp(dx,-8192,8192), Math.Clamp(dy,-8192,8192));
    }

    private nint WindowMessage(nint window, int id, nint w, nint l, ref bool handled)
    {
        if (closing || !IsActive || !IsVisible || window != DesktopInput.GetForegroundWindow()) return 0;
        if (id == 0x200 && pointer?.Ready == true && link.Active)
        {
            var delta = pointer.Read();
            MoveBy(Op.PixelMove, delta.X, delta.Y);
        }
        if (id == 0xFF && w == 0 && link.Active)
        {
            int mode = DesktopInput.UltaxReadMouse(l, out var m);
            if (mode == 0) return 0;
            if (pointer?.Ready == true)
            {
                var delta = pointer.Read();
                MoveBy(Op.PixelMove, delta.X, delta.Y);
            }
            else if (mode == 2)
            {
                int x = m.X, y = m.Y;
                MoveBy(Op.Move, (x - (lastX ?? x)) / 16.0, (y - (lastY ?? y)) / 16.0);
                lastX = x; lastY = y;
            }
            else MoveBy(Op.Move, m.X, m.Y);
            for (int i = 0; i < 5; ++i)
            {
                if ((m.Buttons & (1 << (i * 2))) != 0) link.Send(Op.Button, i, 1);
                if ((m.Buttons & (2 << (i * 2))) != 0) link.Send(Op.Button, i, 0);
            }
            if ((m.Buttons & 1024) != 0) link.Send(Op.Wheel, 0, m.Wheel);
            if ((m.Buttons & 2048) != 0) link.Send(Op.Wheel, 1, m.Wheel);
            return 0;
        }
        if (id is not (0x100 or 0x101 or 0x104 or 0x105 or SystemKeyMessage)) return 0;
        bool down = id == SystemKeyMessage ? l != 0 : id is 0x100 or 0x104;
        int scan = id == SystemKeyMessage ? (int)w : (int)((l.ToInt64() >> 16) & 511);
        if (down && (id == SystemKeyMessage ? l == 2 : systemKeys == null && IsReturn((int)w)))
        {
            handled = true;
            Close();
            return 0;
        }
        if (DesktopInput.UltaxValidate(Op.Key, scan, down ? 1 : 0) == 0) return 0;
        handled = true;
        if (!link.Active || !link.SupportsV8 && scan is 1 or 0x15B or 0x15C) return 0;
        if (down) keys.Add(scan);
        else if (!keys.Remove(scan)) return 0;
        link.Send(Op.Key, scan, down ? 1 : 0);
        return 0;
    }
}
