using System.Runtime.InteropServices;

namespace Ultax;

internal sealed class TrayIcon : IDisposable
{
    internal const int Callback = 0x8000 + 0x162;
    internal readonly int Restart = RegisterWindowMessageW("TaskbarCreated");
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Data
    {
        public int Size;
        public nint Window;
        public uint Id, Flags, Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool Shell_NotifyIconW(uint operation, ref Data data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string file, int index, nint large, out nint small, uint count);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string label);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(nint menu, uint flags,
        int x, int y, nint owner, nint parameters);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint owner);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, int msg, nint w, nint l);

    private const uint Normal = 1 | 2 | 4 | 128; // MESSAGE | ICON | TIP | SHOWTIP
    private Data data;
    private readonly Func<uint, bool>? simulate;
    private bool registered;
    internal static int NativeSize => Marshal.SizeOf<Data>();
    private bool Shell(uint operation) => simulate?.Invoke(operation) ?? Shell_NotifyIconW(operation, ref data);

    internal TrayIcon(nint hwnd, Func<uint, bool>? simulate = null)
    {
        this.simulate = simulate;
        data = new Data { Size = NativeSize, Window = hwnd, Id = 1, Message = Callback,
            Tip = "ULTAX KVM", Info = "", InfoTitle = "", Version = 4 };
        if (Environment.ProcessPath is string path)
            ExtractIconExW(path, 0, 0, out data.Icon, 1);
    }

    internal bool Register()
    {
        if (data.Icon == 0) return false;
        data.Flags = Normal;
        if (registered && Shell(1)) return true;
        registered = Shell(0);
        if (registered && !Shell(4))
        {
            Shell(2);
            registered = false;
        }
        return registered;
    }

    internal static string Tooltip(string text) => text.Length <= 127 ? text :
        text[..(char.IsHighSurrogate(text[125]) ? 125 : 126)] + "…";

    internal bool Update(string text)
    {
        string next = Tooltip(text);
        if (!registered || data.Tip == next) return registered;
        data.Tip = next;
        return Register();
    }

    internal void Notify(string text)
    {
        if (!registered || simulate != null) return;
        var balloon = data;
        balloon.Flags = 16;
        balloon.InfoFlags = 1 | 16; // NIIF_INFO | NIIF_NOSOUND
        balloon.InfoTitle = "ULTAX KVM";
        balloon.Info = text;
        Shell_NotifyIconW(1, ref balloon);
    }

    internal readonly record struct Option(string Label, Action? Run = null);

    internal void Menu(nint coordinates, IReadOnlyList<Option> items)
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return;
        int index;
        try
        {
            for (int i = 0; i < items.Count; ++i)
            {
                var item = items[i];
                uint style = item.Label.Length == 0 ? 0x800u : item.Run == null ? 1u : 0u;
                AppendMenuW(menu, style, (nuint)(i + 1), item.Label.Replace("&", "&&"));
            }
            int x = (short)(long)coordinates, y = (short)((long)coordinates >> 16);
            SetForegroundWindow(data.Window);
            // TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN
            index = TrackPopupMenuEx(menu, 0x1A2, x, y, data.Window, 0) - 1;
            PostMessageW(data.Window, 0, 0, 0);
        }
        finally { DestroyMenu(menu); }
        if (registered && index >= 0 && index < items.Count) items[index].Run?.Invoke();
    }

    public void Dispose()
    {
        if (registered) Shell(2);
        registered = false;
        if (data.Icon != 0) DestroyIcon(data.Icon);
        data.Icon = 0;
    }
}
