using System.IO;
using System.Net;
using System.Text.Json;

namespace Ultax;

internal sealed record Settings(int Key = 8, int Speed = 100, Edge Side = Edge.Off, int Delay = 0,
    int Guard = 32, int From = 0, int To = 100, int Modifiers = 3, string Exclusions = "", int Volume = 70,
    int Resolution = 1080, int VideoMbps = 8, int ModeKey = 0, string EdgeDisplay = "", string SecondDisplay = "",
    Share Clipboard = Share.Both, bool MatchPointer = true, KeyBindings? Bindings = null)
{
    internal static int ResolveModeKey(int key, int mode) => mode != 0 ? mode : key == 9 ? 10 : 9;

    internal KeyBindings Shortcuts => Bindings ?? KeyBindings.Legacy(Modifiers, Key, ModeKey);

    internal bool Valid => Key is >= 6 and <= 10 && Speed is >= 25 and <= 200 && Enum.IsDefined(Side) &&
        Crossing.ValidDelay(Delay) && Enum.IsDefined(Clipboard) && Crossing.ValidZone(Guard, From, To) && Modifiers is 3 or 5 or 6 &&
        Shortcuts.Valid && ValidExclusions(Exclusions) && Volume is >= 0 and <= 100 && Resolution is 720 or 1080 &&
        VideoMbps is 0 or 4 or 8 or 16 && (ModeKey == 0 || ModeKey is >= 6 and <= 10 && ModeKey != Key) &&
        EdgeDisplay is { Length: <= 127 } && !EdgeDisplay.Any(char.IsControl) &&
        SecondDisplay is { Length: <= 127 } && !SecondDisplay.Any(char.IsControl) &&
        (SecondDisplay.Length == 0 || EdgeDisplay.Length > 0 && Side != Edge.Off &&
            !StringComparer.OrdinalIgnoreCase.Equals(EdgeDisplay, SecondDisplay));

    internal static bool ValidExclusions(string? list) => list is { Length: <= 512 } &&
        !list.Any(char.IsControl) && list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .All(name => name.Length > 4 && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);

    internal static bool Excludes(string list, string executable) =>
        list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Contains(executable, StringComparer.OrdinalIgnoreCase);

    internal static Settings Legacy(string[] lines)
    {
        if (lines.Length < 2 || !int.TryParse(lines[0], out int key) || !int.TryParse(lines[1], out int speed))
            return new();
        var value = new Settings(key, speed);
        if (lines.Length == 4 && Enum.TryParse<Edge>(lines[2], out var side) && int.TryParse(lines[3], out int delay))
            value = value with { Side = side, Delay = delay };
        return value.Valid ? value : new();
    }
}

internal sealed record Device(string Host, string Label, string Address, Settings Options)
{
    internal bool Valid => Host is { Length: > 0 and <= 63 } && !Host.Any(char.IsControl) &&
        Label is { Length: > 0 and <= 63 } && !Label.Any(char.IsControl) &&
        (Address == "" || IPAddress.TryParse(Address, out var ip) && Lan.Private(ip) && ip.ToString() == Address) &&
        Options is { Valid: true };
}

// Address is the server endpoint, including when this computer was the server.
internal sealed record LastConnection(Guid DeviceId, bool Controller, string Address, int Port)
{
    internal bool ValidFor(Dictionary<Guid, Device> devices) =>
        devices.TryGetValue(DeviceId, out var device) && Port == Lan.Port &&
        IPAddress.TryParse(Address, out var ip) && Lan.Private(ip) && ip.ToString() == Address &&
        (!Controller || Address == device.Address);

    internal int InterfaceIndex(IPAddress[] addresses) => Controller ? -1 :
        Array.FindIndex(addresses, ip => ip.ToString() == Address);
}

// IDs match preferences only. Every connection still requires interactive pairing.
internal sealed class Profiles
{
    public Guid LocalId { get; init; } = Guid.NewGuid();
    public int FormatVersion { get; set; }
    public Settings Defaults { get; set; } = new();
    public LastConnection? Last { get; set; }
    public bool MinimizeToTray { get; set; }
    public Dictionary<Guid, Device> Devices { get; init; } = new();
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    internal void Confirm(Guid id, string name, IPEndPoint remote, IPEndPoint local, bool controller)
    {
        var server = controller ? remote : local;
        if (server.Port != Lan.Port || !Lan.Private(server.Address)) throw new InvalidDataException("Invalid server.");
        Remember(id, name, remote.Address.ToString());
        Last = new(id, controller, server.Address.ToString(), server.Port);
    }

    internal void Forget(Guid id)
    {
        Devices.Remove(id);
        if (Last?.DeviceId == id) Last = null;
    }

    internal void Remember(Guid id, string name, string address)
    {
        var previous = Devices.GetValueOrDefault(id);
        var record = new Device(name, previous?.Label ?? name, address, previous?.Options ?? Defaults);
        if (id == Guid.Empty || id == LocalId || !record.Valid) throw new InvalidDataException("Invalid profile.");
        Devices[id] = record;
    }

    private void Validate()
    {
        if (LocalId == Guid.Empty || Defaults is not { Valid: true } || Devices == null ||
            Devices.Any(p => p.Key == Guid.Empty || p.Key == LocalId || p.Value is not { Valid: true }))
            throw new InvalidDataException("Invalid preferences.");
    }

    internal static Profiles Load(string path)
    {
        if (!File.Exists(path)) return new();
        var result = JsonSerializer.Deserialize<Profiles>(File.ReadAllText(path)) ?? throw new InvalidDataException();
        result.Validate();
        if (result.Last?.ValidFor(result.Devices) == false) result.Last = null;
        if (result.FormatVersion == 0)
        {
            // 0.1.1 stored the previous default even when the user never picked a delay.
            static Settings Upgrade(Settings s) => s.Delay == 200 ? s with { Delay = 0 } : s;
            result.Defaults = Upgrade(result.Defaults);
            foreach (var (id, device) in result.Devices.ToArray())
                result.Devices[id] = device with { Options = Upgrade(device.Options) };
            result.FormatVersion = 1;
        }
        else if (result.FormatVersion != 1) throw new InvalidDataException("Unknown profile version.");
        return result;
    }

    internal void Save(string path)
    {
        Validate();
        FormatVersion = 1;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Format));
        File.Move(temp, path, true);
    }
}
