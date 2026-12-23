using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Ultax;

internal static class ScreenInventory
{
    [DllImport("shcore.dll")]
    private static extern int GetScaleFactorForMonitor(nint monitor, out int scale);

    internal static int Scale(Display display) =>
        GetScaleFactorForMonitor(display.Handle, out int percent) == 0 ? percent : 0;

    // Match the full instance, including the connector, even for identical models.
    internal static string Instance(string path)
    {
        var parts = path.Split('#');
        return parts.Length == 4 && parts[0].Equals(@"\\?\DISPLAY", StringComparison.OrdinalIgnoreCase)
            ? @"DISPLAY\" + parts[1] + @"\" + parts[2] : "";
    }

    private static Dictionary<string, (int W, int H)> Dimensions()
    {
        var found = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var type = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (type == null) return found;
            dynamic locator = Activator.CreateInstance(type)!;
            dynamic service = locator.ConnectServer(".", @"root\wmi");
            foreach (dynamic row in service.ExecQuery("SELECT InstanceName, Active, MaxHorizontalImageSize, " +
                "MaxVerticalImageSize FROM WmiMonitorBasicDisplayParams"))
            {
                if (!(bool)row.Active) continue;
                string name = row.InstanceName;
                int suffix = name.LastIndexOf('_');
                if (suffix > 0 && int.TryParse(name.AsSpan(suffix + 1), out _)) name = name[..suffix];
                var size = ((int)row.MaxHorizontalImageSize * 10, (int)row.MaxVerticalImageSize * 10);
                if (!found.TryAdd(name, size)) found[name] = default;
            }
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidCastException or
            System.Reflection.TargetInvocationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { /* Measurements are optional on virtual displays and systems without WMI. */ }
        return found;
    }

    internal static long Token(Guid device, string path)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(device.ToString("N") + path.ToUpperInvariant()));
        return BinaryPrimitives.ReadInt64LittleEndian(hash);
    }

    internal static ScreenSpec[] Read(Display[] screens, Guid device, bool measure)
    {
        if (!new EdgeMap(screens, "").Valid) return [];
        var sizes = measure ? Dimensions() : null;
        var result = new List<ScreenSpec>();
        foreach (var d in screens)
        {
            long token = Token(device, d.Path);
            int number = int.TryParse(d.Name.AsSpan(d.Name.AsSpan().TrimEnd("0123456789").Length), out int n)
                ? n : result.Count + 1;
            int rotation = ((d.Flags >> 4) & 3) * 90;
            var screen = new ScreenSpec(token, number, d.X, d.Y, d.Width, d.Height, rotation, Scale(d));
            if (sizes != null && sizes.TryGetValue(Instance(d.Path), out var size))
            {
                var (w, h) = rotation is 90 or 270 ? (size.H, size.W) : size;
                var measured = screen with { MmWidth = w, MmHeight = h };
                if (measured.Valid) screen = measured;
            }
            result.Add(screen);
        }
        return ScreenSpec.ValidSet(result.ToArray()) ? result.ToArray() : [];
    }
}
