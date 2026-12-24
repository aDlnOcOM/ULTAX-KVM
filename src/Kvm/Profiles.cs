using System.IO;
using System.Net;
using System.Text.Json;

namespace Ultax;

internal sealed record Settings(int Key = 8, int Speed = 100, Edge Side = Edge.Off, int Delay = 0,
    int Guard = 32, int From = 0, int To = 100, int Modifiers = 3, string Exclusions = "", int Volume = 70,
    int Resolution = 0, int VideoMbps = -1, int ModeKey = 0, string EdgeDisplay = "", string SecondDisplay = "",
    Share Clipboard = Share.Both, bool MatchPointer = true, KeyBindings? Bindings = null, string? OutputId = null,
    DeskLayout? Desk = null, int InboxMiB = FileInbox.DefaultLimit, Dictionary<long, int>? PointerSpeeds = null,
    Dictionary<long, string>? MonitorNames = null, long? VideoSource = null, bool MinimizeToTray = false)
{
    internal const int MaxMonitorName = 48;
    internal static bool ValidMonitorName(string? name) => name is { Length: > 0 and <= MaxMonitorName } &&
        name.Trim() == name && !name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' or >= '\u202a' and <= '\u202e');

    internal static int ResolveModeKey(int key, int mode) => mode != 0 ? mode : key == 9 ? 10 : 9;

    internal KeyBindings Shortcuts => Bindings ?? KeyBindings.Legacy(Modifiers, Key, ModeKey);

    internal bool Valid => Key is >= 6 and <= 10 && Speed is >= 25 and <= 200 && Enum.IsDefined(Side) &&
        (PointerSpeeds == null || PointerSpeeds.All(p => p.Key != 0 && p.Value is >= 25 and <= 200)) &&
        (MonitorNames == null || MonitorNames.All(p => p.Key != 0 && ValidMonitorName(p.Value))) &&
        Crossing.ValidDelay(Delay) && Enum.IsDefined(Clipboard) && Crossing.ValidZone(Guard, From, To) && Modifiers is 3 or 5 or 6 &&
        (OutputId == null || OutputId.Length is > 0 and <= 1024 && !OutputId.Any(char.IsControl)) &&
        Desk?.Valid != false && FileInbox.ValidLimit(InboxMiB) && Shortcuts.Valid && ValidExclusions(Exclusions) &&
        Volume is >= 0 and <= 100 && VideoQuality.Valid(Resolution) &&
        VideoMbps is -1 or 0 or 4 or 8 or 16 or 32 or 48 && (ModeKey == 0 || ModeKey is >= 6 and <= 10 && ModeKey != Key) &&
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

// Device and LastConnection are on-disk records from formats 0 and 1.
internal sealed record LastConnection(Guid DeviceId, bool Controller, string Address, int Port);

internal sealed record LocationProfile(string Label, Settings Options, string Address, bool Controller = true,
    Guid DeviceId = default, string LocalAddress = "", PortPlan? Ports = null, int LastPort = 0,
    string LastInterface = "", string? ProtectedPair = null)
{
    internal PortPlan Plan => Ports ?? new PortPlan();
    internal LocationProfile SaveControlPort(int port)
    {
        if (!PortPlan.Allowed(port) || !Plan.TryReserves(out var reserves))
            throw new InvalidDataException("Invalid control port.");
        return this with { Ports = new(port, string.Join(", ", reserves.Where(p => p != port))), LastPort = port };
    }
    internal bool Valid => Label is { Length: > 0 and <= 63 } && !string.IsNullOrWhiteSpace(Label) &&
        !Label.Any(char.IsControl) && Options is { Valid: true } &&
        (Address == "" || PortPlan.Private(Address)) && (LocalAddress == "" || PortPlan.Private(LocalAddress)) &&
        (LastInterface == "" || PortPlan.Private(LastInterface)) &&
        (ProtectedPair == null || DeviceId != Guid.Empty && ProtectedPair.Length is > 0 and <= 32768) &&
        Plan.TryReserves(out _) && (LastPort == 0 || Plan.Candidates(Plan.Primary).Contains(LastPort));

    internal int InterfaceIndex(IPAddress[] addresses) =>
        Array.FindIndex(addresses, ip => ip.ToString() == (LocalAddress.Length == 0 ? LastInterface : LocalAddress));
}

internal sealed class UnexpectedDevice : Exception;

// Installation IDs select settings. They never authorize a connection.
internal sealed class Profiles
{
    public Guid LocalId { get; init; } = Guid.NewGuid();
    public int FormatVersion => 3;
    public bool AutoUpdate { get; set; }
    public Settings Defaults { get; set; } = new();
    public Guid LastId { get; set; }
    public Dictionary<Guid, string> Hosts { get; init; } = [];
    public Dictionary<Guid, LocationProfile> Items { get; init; } = [];
    private int? migratedFrom;
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    private sealed class Legacy
    {
        public Guid LocalId { get; init; } = Guid.NewGuid();
        public Settings Defaults { get; init; } = new();
        public bool MinimizeToTray { get; init; }
        public LastConnection? Last { get; init; }
        public Dictionary<Guid, Device> Devices { get; init; } = [];
    }

    internal Guid Add(LocationProfile profile)
    {
        if (!profile.Valid || profile.DeviceId != Guid.Empty && !Hosts.ContainsKey(profile.DeviceId))
            throw new InvalidDataException("Invalid profile.");
        var id = Guid.NewGuid();
        Items.Add(id, profile);
        return id;
    }

    internal Guid Confirm(Guid selection, Guid device, string host, IPEndPoint remote, IPEndPoint local,
        bool controller, PortPlan ports, PairTrust? trust = null, int oneTimePort = 0)
    {
        var server = controller ? remote : local;
        if (device == Guid.Empty || device == LocalId || !Lan.Private(server.Address) ||
            !Lan.Private(remote.Address) || !ValidHost(host) || !ports.TryReserves(out _) ||
            (oneTimePort == 0 ? !ports.Candidates(ports.Primary).Contains(server.Port) :
                !controller || oneTimePort != server.Port || !PortPlan.Allowed(oneTimePort)))
            throw new InvalidDataException("Invalid connection.");
        if (selection != Guid.Empty && !Items.ContainsKey(selection)) throw new InvalidDataException("Unknown profile.");
        if (selection == Guid.Empty && trust == null)
        {
            var matches = Items.Where(p => p.Value.DeviceId == device && p.Value.Controller == controller).ToArray();
            if (matches.Length == 1) selection = matches[0].Key;
        }
        var profile = Items.GetValueOrDefault(selection) ?? new LocationProfile(host, Defaults, "");
        if (profile.DeviceId != Guid.Empty && profile.DeviceId != device) throw new UnexpectedDevice();
        var next = profile with
        {
            DeviceId = device, Controller = controller, Address = remote.Address.ToString(),
            LastInterface = local.Address.ToString(),
            Ports = oneTimePort == 0 ? ports : profile.Ports,
            LastPort = oneTimePort == 0 ? server.Port : profile.LastPort, ProtectedPair = trust?.Result
        };
        if (!next.Valid) throw new InvalidDataException("Invalid profile.");
        if (selection == Guid.Empty)
        {
            selection = trust?.ProfileId ?? Guid.NewGuid();
            if (selection == Guid.Empty || Items.ContainsKey(selection)) throw new InvalidDataException();
        }
        else if (trust != null && selection != trust.ProfileId) throw new InvalidDataException();
        Hosts[device] = host;
        Items[selection] = next;
        return LastId = selection;
    }

    internal void Forget(Guid id)
    {
        if (!Items.Remove(id, out var removed)) return;
        if (LastId == id) LastId = Guid.Empty;
        if (Items.Values.All(p => p.DeviceId != removed.DeviceId)) Hosts.Remove(removed.DeviceId);
    }

    private static bool ValidHost(string host) => host is { Length: > 0 and <= 63 } && !host.Any(char.IsControl);

    private void Validate()
    {
        if (LocalId == Guid.Empty || Defaults is not { Valid: true } ||
            Hosts == null || Items == null ||
            Hosts.Any(p => p.Key == Guid.Empty || p.Key == LocalId || !ValidHost(p.Value)) ||
            Items.Any(p => p.Key == Guid.Empty || p.Value is not { Valid: true } ||
                p.Value.DeviceId != Guid.Empty && !Hosts.ContainsKey(p.Value.DeviceId)))
            throw new InvalidDataException("Invalid preferences.");
        if (!Items.ContainsKey(LastId)) LastId = Guid.Empty;
    }

    private static Profiles Upgrade(Legacy legacy, int version)
    {
        Settings Migrate(Settings value) => value with
        {
            Delay = version == 0 && value.Delay == 200 ? 0 : value.Delay,
            MinimizeToTray = legacy.MinimizeToTray
        };
        if (legacy.Defaults is not { Valid: true } || legacy.Devices == null) throw new InvalidDataException();
        var result = new Profiles { LocalId = legacy.LocalId, Defaults = Migrate(legacy.Defaults),
            migratedFrom = version };
        foreach (var (device, entry) in legacy.Devices)
        {
            if (entry is not { Valid: true }) throw new InvalidDataException();
            var last = legacy.Last;
            bool known = last != null && last.DeviceId == device && last.Port == Lan.Port &&
                PortPlan.Private(last.Address) && (!last.Controller || last.Address == entry.Address);
            bool receiving = known && !last!.Controller;
            result.Hosts.Add(device, entry.Host);
            var id = result.Add(new(entry.Label, Migrate(entry.Options), entry.Address, !receiving, device,
                receiving ? last!.Address : "", LastPort: known ? Lan.Port : 0));
            if (known) result.LastId = id;
        }
        return result;
    }

    internal static Profiles Load(string path)
    {
        if (!File.Exists(path)) return new();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        int version = 0;
        if (root.TryGetProperty(nameof(FormatVersion), out var value) &&
            (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out version))) throw new InvalidDataException();
        var result = version switch
        {
            0 or 1 when root.TryGetProperty(nameof(Defaults), out _) || root.TryGetProperty("Devices", out _) =>
                Upgrade(root.Deserialize<Legacy>() ?? throw new InvalidDataException(), version),
            2 or 3 when root.TryGetProperty(nameof(LocalId), out _) && root.TryGetProperty(nameof(Items), out _) &&
                root.TryGetProperty(nameof(Hosts), out _) => root.Deserialize<Profiles>() ?? throw new InvalidDataException(),
            _ => throw new InvalidDataException("Unknown or incomplete profile version.")
        };
        result.Validate();
        if (version == 2)
        {
            bool minimize = root.TryGetProperty(nameof(Settings.MinimizeToTray), out var setting) && setting.Deserialize<bool>();
            result.Defaults = result.Defaults with { MinimizeToTray = minimize };
            foreach (var (id, item) in result.Items.ToArray())
                result.Items[id] = item with { Options = item.Options with { MinimizeToTray = minimize } };
            result.migratedFrom = 2;
        }
        return result;
    }

    internal void Save(string path)
    {
        Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string data = JsonSerializer.Serialize(this, Format);
            File.WriteAllText(temp, data);
            if (JsonSerializer.Serialize(Load(temp), Format) != data) throw new InvalidDataException("Profile verification failed.");
            if (File.Exists(path))
            {
                string? backup = migratedFrom is int version ? path + $".v{version}.bak" : null;
                if (backup != null && File.Exists(backup)) backup += "." + Guid.NewGuid().ToString("N");
                File.Replace(temp, path, backup);
            }
            else File.Move(temp, path);
            migratedFrom = null;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
