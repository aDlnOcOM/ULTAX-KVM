using System.Globalization;
using System.Net;

namespace Ultax;

// The same small set of explicitly configured reserves is shared by all channels.
internal sealed record PortPlan(int Primary = Lan.Port, string Reserves = "24833, 24834, 24835, 24836")
{
    internal const int MaxReserves = 6;
    internal static bool Allowed(int port) => port is >= 1024 and <= 65535;
    internal static bool Parse(string text, out int port) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) && Allowed(port);

    internal bool TryReserves(out int[] ports)
    {
        ports = [];
        if (!Allowed(Primary) || Reserves is not { Length: <= 64 } || Reserves.Any(char.IsControl)) return false;
        if (string.IsNullOrWhiteSpace(Reserves)) return true;
        var tokens = Reserves.Split(',');
        if (tokens.Length > MaxReserves) return false;
        var list = new List<int>();
        foreach (var token in tokens)
        {
            if (!Parse(token, out int port) || port == Primary || list.Contains(port) ||
                port is Pairing.AudioPort or Pairing.VideoPort) return false;
            list.Add(port);
        }
        ports = list.ToArray();
        return true;
    }

    internal int[] Candidates(int preferred)
    {
        if (!TryReserves(out int[] other) || !Allowed(preferred))
            throw new ArgumentException("Invalid port list.");
        return [preferred, ..other.Where(p => p != preferred)];
    }

    internal int[] DialOrder(int last)
    {
        var normal = Candidates(Primary);
        return last == Primary || !normal.Contains(last) ? normal : [last, ..normal.Where(p => p != last)];
    }

    internal static bool Private(string? value) => IPAddress.TryParse(value, out var ip) &&
        Lan.Private(ip) && ip.ToString() == value;

    internal static IPEndPoint? ParseDestination(string value, int primary)
    {
        string[] parts = value.Trim().Split(':');
        if (parts.Length > 2 || !Private(parts[0]) ||
            parts.Length == 2 && !Parse(parts[1], out primary) || !Allowed(primary)) return null;
        return new IPEndPoint(IPAddress.Parse(parts[0]), primary);
    }
}
