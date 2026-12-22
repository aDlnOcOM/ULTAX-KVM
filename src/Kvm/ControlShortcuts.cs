using System.Runtime.InteropServices;

namespace Ultax;

// Exists only for the active control surface or a focused shortcut field.
// The callback only consumes keys explicitly handled by that surface.
internal sealed class ForegroundKeys(nint window, Func<int, bool, bool, bool> filter) : IDisposable
{
    private delegate nint KeyFilter(int code, nint w, nint l);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int type, KeyFilter filter, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint w, nint l);
    [DllImport("kernel32.dll")] private static extern nint GetModuleHandleW(nint name);
    private KeyFilter? callback;
    private nint hook;

    internal bool Start()
    {
        callback = OnKey;
        hook = SetWindowsHookExW(13, callback, GetModuleHandleW(0), 0);
        return hook != 0;
    }

    private nint OnKey(int code, nint w, nint l)
    {
        if (code == 0 && window == DesktopInput.GetForegroundWindow())
        {
            int flags = Marshal.ReadInt32(l, 8);
            if ((flags & 0x10) == 0 && filter(Marshal.ReadInt32(l), (flags & 0x80) == 0, (flags & 0x20) != 0))
                return 1;
        }
        return CallNextHookEx(0, code, w, l);
    }

    public void Dispose()
    {
        if (hook != 0) UnhookWindowsHookEx(hook);
        hook = 0;
        callback = null;
    }
}

internal sealed partial class ControlWindow
{
    private const int SystemKeyMessage = 0x8000 + 65;
    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, int msg, nint w, nint l);
    private readonly ShortcutKey returnChord;
    private ForegroundKeys? systemKeys;
    private bool tabHeld, returnHeld, winLeft, winRight;

    private bool IsReturn(int vk) => vk == returnChord.Vk && !winLeft && !winRight &&
        returnChord.Matches(ShortcutKey.Current(vk, true));

    internal static int ShellScan(int vk, bool alt, bool tab) => vk switch
    {
        0x5B => 0x15B, 0x5C => 0x15C,
        9 when alt || tab => 15,
        27 => 1,
        _ => 0
    };

    private bool FilterShellKey(int key, bool down, bool alt)
    {
        if (closing) return false;
        if (key == returnChord.Vk)
        {
            if (down && !returnHeld && IsReturn(key)) return PostMessageW(hwnd, SystemKeyMessage, 0, 2);
            returnHeld = down;
        }
        int scan = ShellScan(key, alt, tabHeld);
        if (scan == 0) return false;
        if (scan == 15) tabHeld = down;
        if (scan == 0x15b) winLeft = down;
        if (scan == 0x15c) winRight = down;
        return PostMessageW(hwnd, SystemKeyMessage, scan, down ? 1 : 0);
    }

    private void BeginSystemKeys()
    {
        systemKeys = new(hwnd, FilterShellKey);
        if (!systemKeys.Start()) systemKeys = null;
    }
}
