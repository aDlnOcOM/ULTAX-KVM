namespace Ultax;

internal static partial class SelfTest
{
    private static void CheckTray()
    {
        Verify(TrayIcon.NativeSize == 976 && TrayIcon.Tooltip(new string('a', 180)).Length == 127 &&
            !char.IsSurrogate(TrayIcon.Tooltip(new string('a', 125) + "🙂🙂")[^2]),
            "x64 notification data and Unicode tooltip fit the shell limits");

        var calls = new List<uint>();
        bool exists = false;
        using var icon = new TrayIcon(0, op =>
        {
            calls.Add(op);
            switch (op)
            {
                case 0: return exists = true;
                case 2: exists = false; return true;
                default: return exists;
            }
        });
        Verify(icon.Register() && calls.SequenceEqual([0u, 4u]), "register version 4 notification icon using the embedded executable icon");
        for (int i = 0; i < 10; ++i)
            if (!icon.Register()) throw new InvalidOperationException("tray registration");
        Verify(calls.Count(op => op == 0) == 1, "ten hide requests reuse one simulated tray icon");
        exists = false;
        Verify(icon.Register() && calls.TakeLast(3).SequenceEqual([1u, 0u, 4u]),
            "simulated Explorer restart adds the icon again and selects version 4");
        icon.Dispose();
        icon.Dispose();
        Verify(!exists && calls.Count(op => op == 2) == 1, "remove an icon exactly once on exit");
        using var denied = new TrayIcon(0, op => op == 0);
        Verify(!denied.Register(), "a failed notification area setup keeps the main window accessible");
    }
}
