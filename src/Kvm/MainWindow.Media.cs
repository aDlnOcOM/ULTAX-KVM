using System.Runtime.InteropServices;
using System.Windows.Controls;

namespace Ultax;

internal static class MediaConsent
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MessageSource
    {
        internal uint Device;
        internal uint Origin;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCurrentInputMessageSource(out MessageSource source);

    // Check the event that activates the button, even if the grant has ended
    // since Windows queued it. ULTAX runs without UIAccess. Its SendInput
    // events report IMO_INJECTED. Unknown origins cannot grant permission.
    internal static bool IsLocal(uint device, uint origin) =>
        origin == 1 && device is 1 or 2 or 4 or 8 or 16;

    internal static bool FromLocalDevice() =>
        GetCurrentInputMessageSource(out var source) && IsLocal(source.Device, source.Origin);
}

public partial class MainWindow
{
    private void AddMediaHint(Panel panel, string message)
    {
        var hint = Text(message);
        hint.Margin = new(0, 12, 0, 0);
        panel.Children.Add(hint);
    }

    private Button AddMediaButton(Panel panel, string label, Action approve, bool primary = false)
    {
        var session = link;
        return AddButton(panel, label, () =>
        {
            if (session == null || session != link || session.IsClosed) return;
            if (!session.Controller && !MediaConsent.FromLocalDevice())
            {
                Footer.Text = "Подтвердите запрос мышью или клавиатурой этого ПК.";
                return;
            }
            approve();
        }, primary);
    }
}
