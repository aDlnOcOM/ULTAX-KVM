using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Ultax;

// Only installed during a local KVM turn with an explicit non-default A speed.
// The callback never touches WPF, the network, a settings file or system speed.
internal sealed class LocalPointer : IDisposable
{
    private delegate nint MouseFilter(int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int type, MouseFilter filter, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("kernel32.dll")] private static extern nint GetModuleHandleW(nint name);

    private sealed record Map(ScreenSpec[] Screens, Dictionary<long, int> Speeds);
    private volatile Map? active;
    private readonly MonitorMotion motion = new();
    private bool placing;
    private Dispatcher? worker;
    private readonly MouseFilter callback;

    internal LocalPointer() => callback = OnMove;

    internal bool Update(ScreenSpec[] screens, Dictionary<long, int> speeds)
    {
        active = new(screens, new(speeds));
        if (worker != null) return true;
        var started = new TaskCompletionSource<Dispatcher?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var loop = Dispatcher.CurrentDispatcher;
            nint hook = SetWindowsHookExW(14, callback, GetModuleHandleW(0), 0);
            started.SetResult(hook == 0 ? null : loop);
            if (hook == 0) return;
            try { Dispatcher.Run(); }
            finally { UnhookWindowsHookEx(hook); GC.KeepAlive(callback); }
        }) { IsBackground = true, Name = "ULTAX local pointer" };
        thread.Start();
        worker = started.Task.GetAwaiter().GetResult();
        return worker != null;
    }

    private nint OnMove(int code, nint message, nint data)
    {
        // WM_MOUSEMOVE only. Leave software-generated movement, hidden cursors,
        // absolute jumps, clicks, wheel and all other events untouched.
        if (code == 0 && message == 0x200 && !placing && active is { } map &&
            (Marshal.ReadInt32(data, 12) & 3) == 0 && DesktopEdge.CursorState() is { Flags: 1 } p)
        {
            long token = MonitorMotion.At(map.Screens, p.X, p.Y);
            int value = map.Speeds.GetValueOrDefault(token, 100);
            int dx = Marshal.ReadInt32(data) - p.X, dy = Marshal.ReadInt32(data, 4) - p.Y;
            if (value == 100 || dx is < -8192 or > 8192 || dy is < -8192 or > 8192)
                motion.Reset();
            else if (dx != 0 || dy != 0)
            {
                var next = motion.Scale(new(Op.PixelMove, 0, dx, dy), token, value);
                if (next.X == 0 && next.Y == 0) return 1;
                if (next.X != dx || next.Y != dy)
                {
                    placing = true;
                    try
                    {
                        if (active == map && DesktopEdge.Move(p.X + next.X, p.Y + next.Y)) return 1;
                    }
                    finally { placing = false; }
                }
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        active = null;
        worker?.BeginInvokeShutdown(DispatcherPriority.Send);
        worker = null;
    }
}
