using System.IO;
using System.Net;
using System.Threading.Channels;

namespace Ultax;

internal static partial class SelfTest
{
    private static void CheckProfiles()
    {
        var old = Settings.Legacy(["10", "125", "Left", "350"]);
        Verify(old == new Settings(10, 125, Edge.Left, 350), "0.0.2 settings migration");
        var first = Guid.NewGuid();
        var next = Guid.NewGuid();
        var config = new Profiles { Defaults = old };
        config.Remember(first, "DEVICE", "192.168.0.5");
        var specific = new Settings(9, 80, Edge.Top, 50, 16, 25, 75, 6, "game.exe, studio.exe", 45, 720, 4, 7,
            "desktop-port-2", "desktop-port-3");
        Verify(System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"EdgeDisplay\":\"a\"}") is
            { Valid: true, SecondDisplay: "" } && !(specific with { SecondDisplay = "DESKTOP-PORT-2" }).Valid &&
            !(specific with { EdgeDisplay = "" }).Valid && !(specific with { Side = Edge.Off }).Valid,
            "0.0.8 migration keeps a single route, invalid display pairs refused");
        Verify(System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"ModeKey\":7}") is
            { Valid: true, EdgeDisplay: "" } && !(specific with { EdgeDisplay = "a\rb" }).Valid &&
            !(specific with { EdgeDisplay = new string('x', 128) }).Valid, "0.0.7 defaults and validated monitor identities");
        Verify(System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"Key\":9}") is { Valid: true, ModeKey: 0 } &&
            Settings.ResolveModeKey(9, 0) == 10 && Settings.ResolveModeKey(8, 0) == 9 &&
            Settings.ResolveModeKey(8, 7) == 7, "old profiles automatically choose a separate video shortcut");
        Verify(!(specific with { ModeKey = 9 }).Valid && !(specific with { ModeKey = 11 }).Valid &&
            !(specific with { ModeKey = -1 }).Valid, "mode shortcut cannot conflict or use reserved keys");
        Verify(System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"Volume\":45}") is
            { Valid: true, VideoMbps: 8, Resolution: 1080 }, "0.0.5 profiles inherit video defaults");
        Verify(!(specific with { Resolution = 0 }).Valid && !(specific with { VideoMbps = 500 }).Valid,
            "reject out-of-range profile video settings");
        Verify(System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"Key\":8}")?.Volume == 70,
            "v0.0.3 profile has safe initial playback level");
        config.Devices[first] = config.Devices[first] with { Options = specific, Label = "Ноутбук" };
        config.Remember(first, "NEW-NAME", "192.168.0.28");
        config.Remember(next, "NEW-NAME", "192.168.0.5");
        Verify(config.Devices[first] == new Device("NEW-NAME", "Ноутбук", "192.168.0.28", specific) &&
               config.Devices[next].Options == old, "independent profiles survive new names and addresses");
        string path = Path.Combine(Path.GetTempPath(), $"ultax-{Guid.NewGuid():N}.json");
        try
        {
            config.MinimizeToTray = true;
            config.Save(path);
            var read = Profiles.Load(path);
            Verify(read.MinimizeToTray && !new Profiles().MinimizeToTray, "minimize to tray is optional and persists");
            Verify(read.LocalId == config.LocalId && read.Devices[first] == config.Devices[first] &&
                read.Devices[next] == config.Devices[next], "profile persistence");
            Verify(read.Last == null, "old profiles do not guess the most recent device");
            var home = IPAddress.Parse("192.168.0.28");
            var local = IPAddress.Parse("192.168.0.40");
            config.Confirm(first, "NEW-NAME", new(home, Lan.Port), new(local, 50107), true);
            config.Save(path);
            read = Profiles.Load(path);
            Verify(read.Last == new LastConnection(first, true, home.ToString(), Lan.Port) &&
                read.Devices[first].Options == specific, "restore a confirmed controller destination with the correct settings");
            bool badPort = false;
            try { config.Confirm(next, "WRONG", new(home, 50107), new(local, 50000), true); }
            catch (InvalidDataException) { badPort = true; }
            Verify(badPort && read.Last == config.Last && config.Devices[next].Host == "NEW-NAME",
                "reject an invalid endpoint without replacing the working destination");
            config.Confirm(next, "WORK", new(home, 50107), new(local, Lan.Port), false);
            config.Save(path);
            read = Profiles.Load(path);
            Verify(read.Last == new LastConnection(next, false, local.ToString(), Lan.Port) &&
                read.Last.InterfaceIndex([home, local]) == 1 && read.Last.InterfaceIndex([home]) == -1,
                "receiver stores its own interface and never the client's temporary port");
            read.Forget(next);
            Verify(read.Last == null && read.Devices.ContainsKey(first), "forgetting the last device clears only its reconnect information");
            config.Last = new(Guid.NewGuid(), true, home.ToString(), Lan.Port);
            config.Save(path);
            Verify(Profiles.Load(path) is { Last: null, Devices.Count: 2 },
                "a stale reconnect hint leaves the other profiles usable");
            config.Defaults = specific with { To = 27 };
            bool refused = false;
            try { config.Save(path); }
            catch (InvalidDataException) { refused = true; }
            Verify(refused && Profiles.Load(path).Defaults == old, "invalid settings preserve previous revision");
        }
        finally { File.Delete(path); }
        Verify(Settings.Excludes(specific.Exclusions, "GAME.EXE") && !Settings.Excludes(specific.Exclusions, "mygame.exe")
            && !Settings.ValidExclusions("a/b.exe"), "exact application exclusions");
        var route = new Crossing(Edge.Left, 750, 20921, 96, 20, 80);
        Verify(Crossing.Read(route.Request(55)) == route, "custom screen rule on the wire");
        var gate = new EdgeGate();
        int? Try(int x, int y, long t) => gate.Sample(new(1024, 768, x, y), Edge.Left, 50, t, 128, 10, 75);
        Try(512, 384, 0);
        Verify(Try(0, 100, 10) == null && Try(0, 100, 100) == null &&
            Try(0, 600, 105) == null && Try(0, 600, 190) == null &&
            Try(0, 400, 200) == null && Try(0, 400, 250) != null, "custom corners, segment and dwell");
    }

    private static void CheckClipboardConflicts()
    {
        Verify(NativeClip.Read(0, 1).Result == -6 && NativeClip.UltaxWriteText(0, 1, "A", 1) == -6,
            "native clipboard exports reject missing owner before accessing Windows");
        uint version = 91;
        using var receiver = new Link(false, new FakeInput(), () => version);
        Delivery? copy = null;
        receiver.TextArrived += value => copy = value;
        receiver.SetAccess(Share.Receive);
        receiver.Receive(new(Op.ClipMode, 1, (int)Share.Send));
        receiver.Receive(new(Op.ClipOffer, 1, 2, 1));
        ++version;
        receiver.Receive(new(Op.ClipData, 1, 2), [65, 66]);
        Verify(copy == null, "local copy during transfer wins");
        receiver.Receive(new(Op.ClipOffer, 2, 2, 1));
        receiver.Receive(new(Op.ClipData, 2, 2), [0xC0, 0x80]);
        receiver.Receive(new(Op.ClipOffer, 3, Link.ClipLimit + 1, 1));
        receiver.Receive(new(Op.ClipData, 3, 2), [65, 66]);
        Verify(copy == null, "reject malformed UTF-8 and oversized offers");
        receiver.Receive(new(Op.ClipOffer, 4, 2, 1));
        receiver.Receive(new(Op.ClipData, 4, 2), [65, 66]);
        var accepted = copy ?? throw new InvalidOperationException("No clipboard delivery");
        Verify(receiver.CanApply(accepted), "fresh clipboard revision accepted");
        receiver.SetAccess(Share.Off);
        receiver.SetAccess(Share.Receive);
        Verify(!receiver.CanApply(accepted), "revocation cancels a queued write");
        copy = null;
        receiver.Receive(new(Op.ClipOffer, 5, 2, 1));
        receiver.Receive(new(Op.ClipData, 5, 2), [65, 66]);
        Verify(copy == null, "old permission epoch rejected");
    }

    private static async Task CheckClipboard(Link a, Link b, CancellationToken ct)
    {
        var atA = Channel.CreateUnbounded<Delivery>();
        var atB = Channel.CreateUnbounded<Delivery>();
        var fromA = Channel.CreateUnbounded<string>();
        var fromB = Channel.CreateUnbounded<string>();
        a.TextArrived += item => atA.Writer.TryWrite(item);
        b.TextArrived += item => atB.Writer.TryWrite(item);
        a.ClipStatus += message => fromA.Writer.TryWrite(message);
        b.ClipStatus += message => fromB.Writer.TryWrite(message);
        Verify(!a.OfferText("blocked", 41, a.Access) && !b.Access.Receive, "link waits for both profile permissions");
        a.SetAccess(Share.Send);
        await Until(() => b.Access.Remote == Share.Send, ct);
        Verify(!a.OfferText("blocked", 41, a.Access), "sender alone cannot enable sharing");
        b.SetAccess(Share.Receive);
        await Until(() => a.Access.Send, ct);
        Verify(!b.OfferText("blocked", 42, b.Access) && !a.OfferText("old", 40, a.Access) &&
            !a.OfferText(new string('я', 32769), 41, a.Access), "direction, revision and UTF-8 size enforced");
        var payload = new string('x', 4095) + "☕ Привет!\r\n日本語 🚀" + new string('ю', 30000);
        Verify(a.OfferText(payload, 41, a.Access), "multiblock text queued");
        a.Request();
        var received = await atB.Reader.ReadAsync(ct);
        await Until(() => a.Active, ct);
        Verify(b.CanApply(received) && received.Text == payload && b.Active, "UTF-8 across block boundary with active control");
        b.Acknowledge(received, true);
        await fromA.Reader.ReadAsync(ct);
        a.Return();
        await Until(() => !b.Active, ct);
        a.SetAccess(Share.Both);
        b.SetAccess(Share.Both);
        await Until(() => b.Access.Send && a.Access.Receive, ct);
        string reverse = new('z', Link.ClipLimit);
        Verify(b.OfferText(reverse, 42, b.Access), "reverse clipboard at size limit");
        received = await atA.Reader.ReadAsync(ct);
        Verify(a.CanApply(received) && received.Text == reverse, "64 KiB binary framing over TLS");
        a.Acknowledge(received, true);
        await fromB.Reader.ReadAsync(ct);
        if (a.SupportsV8)
            await CheckDesktopTransfer(a, b, atA.Reader, atB.Reader, fromA.Reader, fromB.Reader, ct);
        else Verify(a.Offer(Op.ClipImage, [1], 41, a.Access) == 0, "legacy peer only accepts text");
        a.SetAccess(Share.Off);
        await Until(() => b.Access.Remote == Share.Off, ct);
        Verify(!b.OfferText("blocked", 42, b.Access) && !a.Access.Receive, "revocation stops both directions");
    }
}
