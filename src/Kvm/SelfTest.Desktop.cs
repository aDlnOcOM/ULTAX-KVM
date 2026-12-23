using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ultax;

internal static partial class SelfTest
{
    private static void CheckDesktop()
    {
        var defaults = new Settings();
        var leftAlt = ShortcutKey.Capture(27, true, 1, 0);
        var custom = new KeyBindings(new(75, 6), leftAlt, new(121));
        Verify(defaults.Clipboard == Share.Both && defaults.MatchPointer && defaults.Delay == 0 &&
            defaults.Shortcuts == KeyBindings.Default && custom.Valid && !(custom with { Input = new(123) }).Valid,
            "profile starts with bidirectional clipboard, immediate outer edges and matched pointer");
        Verify(leftAlt.Label == "LAlt + Esc" && leftAlt.Matches(new(27,1,1)) &&
            !leftAlt.Matches(ShortcutKey.Capture(27, true, 0, 1)) && !leftAlt.Matches(new(27)) &&
            defaults.Shortcuts.Return.Matches(new(27,3,3)) && !defaults.Shortcuts.Return.Matches(new(27)) &&
            !(custom with { Show = new(27,1) }).Valid && custom.Input.Label == "Ctrl + Shift + K" &&
            ControlWindow.ShellScan(27, false, false) == 1 && ControlWindow.ShellScan(9, true, false) == 15 &&
            ControlWindow.ShellScan(9, false, true) == 15 && ControlWindow.ShellScan(9, false, false) == 0 &&
            ControlWindow.ShellScan(0x5b, false, false) == 0x15b && ControlWindow.ShellScan(65, true, false) == 0,
            "return chord distinguishes left Alt, right Alt and plain Escape, system-key routing");
        var folder = Directory.CreateTempSubdirectory("ULTAXKVM-");
        string path = Path.Combine(folder.FullName, "test.json");
        try
        {
            File.WriteAllText(path, "{\"Defaults\":{\"Delay\":200,\"Speed\":135}}");
            var prefs = Profiles.Load(path);
            Verify(prefs.Defaults == defaults with { Speed = 135 }, "0.1.1 migration preserves speed and upgrades old delay");
            prefs.Defaults = defaults with { Clipboard = Share.Off, MatchPointer = false, Bindings = custom, Delay = 200 };
            prefs.Save(path);
            Verify(Profiles.Load(path).Defaults == prefs.Defaults, "explicit 200 ms, clipboard off and LAlt + Esc persist");
        }
        finally { ClipboardFiles.Discard([path, path + ".v0.bak"]); }

        var gate = new EdgeGate();
        var edge = new ScreenPoint(1920, 1080, 1919, 500);
        var screen = new Display(1, 1920, 1080, 1, "DISPLAY1", "", "a");
        Verify(gate.Sample(edge with { X = 100 }, Edge.Right, 0, 1) == null &&
            gate.Sample(edge, Edge.Right, 0, 2) != null && gate.Sample(edge, Edge.Right, 0, 3) == null &&
            Crossing.EffectiveDelay(0, false, false) == 50 && Crossing.EffectiveDelay(0, true, true) == 50 &&
            PointerRelay.AtMargin(screen, 1919, 500) && !PointerRelay.AtMargin(screen, 960, 540),
            "immediate outer handoff, safe seam, pointer recentring");
        Verify(new[] { "..", "NUL.txt", "COM1", "a:b", @"..\x", "/x", "evil.lnk", "x.", "x\u202ey" }
            .All(n => !ClipboardFiles.ValidName(n)), "file paths, streams and reserved names refused");
        Verify(DragPacket.Action(true, false, true, false, null) == DragAction.Continue &&
            DragPacket.Action(true, false, true, false, true) == DragAction.Drop &&
            DragPacket.Action(true, true, true, false, true) == DragAction.Cancel &&
            DragPacket.Action(false, false, false, false, null) == DragAction.Cancel &&
            DragPacket.Action(true, false, false, false, null) == DragAction.Drop,
            "OLE drag waits for source release and cancels on Escape or disconnect");
    }

    private static async Task CheckDesktopTransfer(Link a, Link b, ChannelReader<Delivery> atA,
        ChannelReader<Delivery> atB, ChannelReader<string> fromA, ChannelReader<string> fromB, CancellationToken ct)
    {
        var folder = Directory.CreateTempSubdirectory("ULTAXKVM-");
        string[] originals = [Path.Combine(folder.FullName, "Фото 例.bin"), Path.Combine(folder.FullName, "empty.txt")];
        byte[] content = new byte[150123];
        new Random(42).NextBytes(content);
        byte[] batch;
        try
        {
            await File.WriteAllBytesAsync(originals[0], content, ct);
            await File.WriteAllBytesAsync(originals[1], [], ct);
            batch = await ClipboardFiles.Pack(originals, ct);
        }
        finally { ClipboardFiles.Discard(originals); }

        static bool Rejected(byte[] data)
        {
            try { ClipboardFiles.Parse(data); return false; }
            catch (InvalidDataException) { return true; }
        }
        var corrupt = batch.ToArray();
        corrupt[12] = (byte)'/';
        Verify(Rejected(corrupt) && Rejected(batch[..^1]) && Rejected([.. batch, 0]) && Rejected([33,0,0,0]),
            "invalid file envelope, truncation and extra bytes rejected");
        Verify(a.Offer(Op.ClipFiles, batch.ToArray(), 41, a.Access) > 0, "multiblock file list queued");
        var received = await atB.ReadAsync(ct);
        var staged = await ClipboardFiles.Stage(received.Data!, ct);
        try
        {
            var data = DragPacket.FileList(staged);
            Verify(data.GetDataPresent(DataFormats.FileDrop, false) &&
                data.GetData(DataFormats.FileDrop, false) is string[] paths && paths.SequenceEqual(staged),
                "WPF file-drop object supplies staged paths without clipboard paste");
            Verify(b.CanApply(received) && received.Kind == Op.ClipFiles && staged.Length == 2 &&
                Path.GetFileName(staged[0]) == Path.GetFileName(originals[0]) && new FileInfo(staged[1]).Length == 0 &&
                (await File.ReadAllBytesAsync(staged[0], ct)).SequenceEqual(content) &&
                (await File.ReadAllTextAsync(staged[0] + ":Zone.Identifier", ct)).Contains("ZoneId=3"),
                "TLS file transfer, Unicode names, empty file, byte equality and Windows zone");
        }
        finally { ClipboardFiles.Discard(staged); }
        b.Acknowledge(received, true);
        await fromA.ReadAsync(ct);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgr32,
            null, new byte[] { 0,0,255,255,0,255,0,255 }, 8)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        byte[] image = ClipboardFiles.FromPng(stream.ToArray());
        Verify(ClipboardFiles.ValidImage(image) && !ClipboardFiles.ValidImage(image[..^1]) &&
            b.Offer(Op.ClipImage, image.ToArray(), 42, b.Access) != 0, "PNG to canonical image and dimension checks");
        received = await atA.ReadAsync(ct);
        Verify(a.CanApply(received) && received.Kind == Op.ClipImage && image.SequenceEqual(received.Data!),
            "reverse TLS image transfer");
        a.Acknowledge(received, true);
        await fromB.ReadAsync(ct);

        var monitor = new Display(1, 1920, 1080, 1, "DISPLAY1", "", "p");
        var map = new EdgeMap([monitor], "p");
        var rule = new Crossing(Edge.Right, 0, 0);
        var crossing = rule with { Offset = 27321 };
        b.ConfigureEdges(map, null);
        a.ConfigureEdges(map, rule);
        await Until(() => a.Edges.Ready && b.Edges.Ready, ct);
        var packet = DragPacket.Pack(crossing, batch);
        Verify(a.Offer(Op.ClipDrag, packet, 0, a.Access) == 0 && a.Request(crossing) > 0,
            "drag requires an active edge grant");
        await Until(() => a.Active && b.Active, ct);
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        a.DragPrepared += id => ready.TrySetResult(id);
        b.DragFinished += (id, drop) => ended.TrySetResult(drop ? id : -1);
        int transfer = a.Offer(Op.ClipDrag, packet, 0, a.Access);
        received = await atB.ReadAsync(ct);
        Verify(transfer > 0 && b.CanApply(received) && received.Kind == Op.ClipDrag &&
            DragPacket.Landing(received.Data!) == (Edge.Right, crossing.Offset) &&
            DragPacket.Files(received.Data!).SequenceEqual(batch), "TLS drag landing and file payload");
        b.DragSignal(transfer, true);
        Verify(await ready.Task.WaitAsync(ct) == transfer, "drag readiness reaches source");
        a.DragSignal(transfer, false, true);
        Verify(await ended.Task.WaitAsync(ct) == transfer, "drag release reaches target");
        b.Acknowledge(received, true);
        await fromA.ReadAsync(ct);
        var back = DragPacket.Pack(crossing with { Side = Edge.Left }, batch);
        int aborted = b.Offer(Op.ClipDrag, back.ToArray(), 0, b.Access);
        received = await atA.ReadAsync(ct);
        b.AbortDrag(aborted);
        await Until(() => !a.HasDrag(aborted), ct);
        Verify(!a.CanApply(received) && a.Active && b.Active, "cancelled drag cannot drop into a later grant");
        Verify(b.Offer(Op.ClipDrag, back, 0, b.Access) != 0, "reverse drag offered");
        received = await atA.ReadAsync(ct);
        Verify(a.CanApply(received) && DragPacket.Files(received.Data!).SequenceEqual(batch), "reverse drag received");
        a.Return();
        await Until(() => !b.Active, ct);
        a.Acknowledge(received, true);
        await fromB.ReadAsync(ct);
        a.ConfigureEdges(map, null);
        await Until(() => b.Edges.Rule == null, ct);
    }
}
