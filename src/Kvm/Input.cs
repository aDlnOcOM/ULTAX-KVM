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
    public (int X, int Y)? Position => DesktopEdge.CursorState() is { } p ? (p.X, p.Y) : null;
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
    private bool granted;
    private bool moved;
    internal long Started { get; init; }
    private Cursor? previousCursor;
    internal bool PlacementDenied { get; private set; }
    internal bool PointerUnavailable { get; private set; }
    private readonly PointerRelay? pointer;
    internal int RequestId { get; private set; }
    internal bool FocusDenied { get; private set; }
    internal int ReturnOffset { get; private set; }
    private int returnRoute;
    internal Edge ReturnSide { get; private set; }
    internal ControlWindow(Link session, string peer, double factor, Crossing? crossing,
        Display[]? monitors = null, Display? selected = null, bool matchPointer = true,
        ShortcutKey? returnChord = null, int existingGrant = 0)
    {
        link = session;
        this.returnChord = returnChord ?? KeyBindings.Default.Return;
        speed = session.SupportsAdaptive ? 1 : factor;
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
            returnRoute = passage.RouteId;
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
            bool busy = crossing != null && !DesktopEdge.Free;
            if (busy || DesktopInput.UltaxWatchMouse(hwnd) == 0)
            {
                link.Trace?.Record(busy ? HandoffStep.InputBusy : HandoffStep.MouseUnavailable, link, existingGrant, ReturnSide);
                Close();
                return;
            }
            if (existingGrant == 0 || link.Current != (existingGrant, crossing)) { Close(); return; }
            RequestId = existingGrant;
            Granted();
        };
        Deactivated += (_,_) =>
        {
            if (!IsVisible || closing) return;
            link.Trace?.Record(HandoffStep.FocusChanged, link, existingGrant, ReturnSide);
            Close();
        };
        Closing += (_,_) =>
        {
            closing = true;
            systemKeys?.Dispose();
            DesktopInput.UltaxWatchMouse(0);
            bool ownsGrant = existingGrant != 0 && link.Current.Id == existingGrant;
            if (ownsGrant) link.Return();
            // Land while the old cursor is still hidden. Do not visit the
            // original edge first, especially when returning to another display.
            bool placed = false;
            if (ownsGrant && granted && (crossing != null || returnRoute > 0) && !link.IsClosed)
            {
                var target = link.Edges.Routes.At(ReturnSide, returnRoute);
                placed = (returnRoute == 0 || target != null) && DesktopEdge.Place(ReturnSide, ReturnOffset, target);
                PlacementDenied = !placed;
            }
            pointer?.Restore(placed);
            if (link.Trace?.Enabled == true)
            {
                var step = LayoutDenied ? HandoffStep.LayoutDenied : FocusDenied ? HandoffStep.FocusDenied :
                    PointerUnavailable ? HandoffStep.PointerRestricted : PlacementDenied ? HandoffStep.PlacementDenied :
                    link.IsClosed ? HandoffStep.Disconnected : HandoffStep.Returned;
                link.Trace.Record(step, link, existingGrant, ReturnSide, inset: placed ?
                    DesktopEdge.InsetAt(ReturnSide, link.Edges.Routes.At(ReturnSide, returnRoute)) : -1);
            }
            if (granted && Mouse.OverrideCursor == Cursors.None) Mouse.OverrideCursor = previousCursor;
            foreach (var panel in companions)
                if (panel.IsVisible) panel.Close();
        };
    }

    private void Granted()
    {
        if (closing || granted || RequestId == 0 || link.Current.Id != RequestId) return;
        if (!IsActive || hwnd != DesktopInput.GetForegroundWindow())
        {
            FocusDenied = true;
            Close();
            return;
        }
        previousCursor = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.None;
        SetCursor(0);
        granted = true;
        if (pointer != null && !pointer.Begin())
        {
            PointerUnavailable = true;
            Close();
            return;
        }
        BeginSystemKeys();
        link.Trace?.Record(HandoffStep.Ready, link, RequestId, ReturnSide, Started);
    }

    internal void ReturnAt(int offset, Edge side, int routeId = 0)
    {
        ReturnSide = side;
        returnRoute = routeId;
        ReturnOffset = offset;
        Close();
    }

    private void MoveBy(Op kind, double x, double y)
    {
        remainderX += x * speed;
        remainderY += y * speed;
        int dx = (int)remainderX, dy = (int)remainderY;
        remainderX -= dx; remainderY -= dy;
        if (dx == 0 && dy == 0) return;
        if (!moved)
        {
            moved = true;
            link.Trace?.Record(HandoffStep.FirstMotion, link, RequestId, ReturnSide, Started);
        }
        link.Send(kind, Math.Clamp(dx,-8192,8192), Math.Clamp(dy,-8192,8192));
    }

    private bool FlushPointer()
    {
        if (pointer == null) return true;
        var delta = pointer.Read();
        if (!pointer.Ready)
        {
            PointerUnavailable = true;
            Close();
            return false;
        }
        MoveBy(Op.PixelMove, delta.X, delta.Y);
        return true;
    }

    private nint WindowMessage(nint window, int id, nint w, nint l, ref bool handled)
    {
        if (closing || !IsActive || !IsVisible || window != DesktopInput.GetForegroundWindow()) return 0;
        if (id == 0x20 && granted && (l.ToInt64() & 65535) == 1) // WM_SETCURSOR, HTCLIENT
        {
            SetCursor(0);
            handled = true;
            return 1;
        }
        if (id == 0x200 && granted && pointer != null && link.Current.Id == RequestId)
        {
            FlushPointer();
            return 0;
        }
        if (id == 0xFF && w == 0 && granted && link.Current.Id == RequestId)
        {
            int mode = DesktopInput.UltaxReadMouse(l, out var m);
            if (mode == 0) return 0;
            if (pointer != null)
            {
                // Windows coalesces WM_MOUSEMOVE. Only flush ahead of a button
                // or wheel event here so the click cannot overtake its movement.
                if (m.Buttons == 0 || !FlushPointer()) return 0;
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
        if (!granted || link.Current.Id != RequestId || !link.SupportsV8 && scan is 1 or 0x15B or 0x15C) return 0;
        if (!FlushPointer()) return 0;
        if (down) keys.Add(scan);
        else if (!keys.Remove(scan)) return 0;
        link.Send(Op.Key, scan, down ? 1 : 0);
        return 0;
    }
}
