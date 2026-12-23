using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Ultax;

internal static partial class SelfTest
{
    private static void CheckSensitivity()
    {
        var scale = new MonitorMotion();
        Frame Step(long token, int percent, int x = 1) => scale.Scale(new(Op.PixelMove, 5, x, -x), token, percent);
        Verify(Step(1, 25).X == 0 && Step(1, 25).X == 0 && Step(1, 25).X == 0 &&
            Step(1, 25) == new Frame(Op.PixelMove, 5, 1, -1), "25 percent retains subpixel motion on both axes");
        Verify(Step(1, 150).X == 1 && Step(2, 150).X == 1 && Step(2, 150).X == 2 &&
            Step(2, 200, 8192) is { X: 8192, Y: -8192 }, "fractional motion stays on one screen within input bounds");
        var settings = new Settings(Resolution: 2160, VideoMbps: 48, PointerSpeeds: new() { [-2] = 25, [15] = 200 });
        var copy = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings))!;
        Verify(copy.Valid && copy.PointerSpeeds![-2] == 25 && copy.PointerSpeeds[15] == 200 &&
            copy.Resolution == 2160 && copy.VideoMbps == 48 && !(copy with { PointerSpeeds = new() { [1] = 201 } }).Valid &&
            !(copy with { PointerSpeeds = new() { [0] = 100 } }).Valid, "signed monitor IDs and quality round trip in a profile");
        using var sink = new Link(false, new FakeInput(), desktop: true) { SupportsDesk = true, SupportsAdaptive = true };
        ScreenSpec[] screens = [new(100, 1, -1920, 0, 1920, 1080)];
        sink.PublishScreens(Simulated(screens), screens);
        foreach (Frame frame in new Frame[] { new(Op.PointerSpeed, 1, 0, 24), new(Op.PointerSpeed, 1, -1),
            new(Op.PointerSpeed, 1, 0, 201), new(Op.PointerSpeed, 2, 0, 100), new(Op.PointerSpeed, 1, 1, 50) })
        {
            try { sink.Receive(frame); throw new InvalidOperationException("Bad monitor setting accepted"); }
            catch (InvalidDataException) { }
        }
        Verify(true, "receiver rejects invalid speed, screen index and future inventory");
        using var old = new Link(true, new FakeInput(), desktop: true) { SupportsDesk = true };
        old.ConfigurePointer(140, settings.PointerSpeeds!);
        Verify(old.QueueDepth == 0, "previous protocols keep sender-side speed only");
    }

    private static async Task CheckSensitivityNetwork(Link a, Link b, FakeInput sink, CancellationToken ct)
    {
        ScreenSpec[] remote = [new(15, 1, 0, 0, 1920, 1080), new(-16, 2, -1920, 0, 1920, 1080)];
        b.PublishScreens(Simulated(remote), remote);
        await Until(() => a.Desk.B?.Length == 2, ct);
        var values = new Dictionary<long, int> { [15] = 50, [-16] = 175 };
        a.ConfigurePointer(125, values);
        async Task Move(int x, Op kind, int expected)
        {
            sink.Position = (x, 40);
            int count = Volatile.Read(ref sink.Count);
            a.Send(kind, 12, -12);
            await Until(() => Volatile.Read(ref sink.Count) > count, ct);
            if (sink.LastMotion != new Frame(kind, a.Current.Id, expected, -expected))
                throw new InvalidOperationException("Monitor speed applied incorrectly.");
        }
        await a.RequestControl(null, 0).WaitAsync(ct);
        await Move(0, Op.PixelMove, 6);
        await Move(-1, Op.PixelMove, 21);
        await Move(-1919, Op.Move, 21);
        await Move(100, Op.Move, 6);
        Verify(true, "one TLS grant follows actual B1 and B2 positions for pixel and relative movement");
        values.Remove(15);
        a.ConfigurePointer(125, values);
        await Move(40, Op.PixelMove, 15);
        await Move(-40, Op.PixelMove, 21);
        Verify(true, "reset restores the profile speed on one screen only");
        a.Return();
        await Until(() => !b.Active, ct);
        remote = [remote[1] with { Number = 3 }, remote[0] with { Number = 4 }];
        b.PublishScreens(Simulated(remote), remote);
        await Until(() => a.Desk.B?[0].Token == -16, ct);
        a.ConfigurePointer(125, values);
        b.Receive(new(Op.PointerSpeed, 1, 1, 95));
        await a.RequestControl(null, 0).WaitAsync(ct);
        await Move(-30, Op.PixelMove, 21);
        await Move(30, Op.PixelMove, 15);
        Verify(true, "reordered and renumbered monitors keep their speed, late updates ignored");
        a.Return();
        await Until(() => !b.Active, ct);
    }
}

public partial class MainWindow
{
    internal static void CheckSensitivityUI()
    {
        var window = new MainWindow(true);
        window.PreviewPage(55);
        var panel = (StackPanel)((Border)window.Body.Children[0]).Child;
        var rows = panel.Children.OfType<WrapPanel>().ToArray();
        var sliders = rows.Select(row => row.Children.OfType<Slider>().Single()).ToArray();
        sliders[0].Value = 115;
        sliders[2].Value = 60;
        if (!sliders.Select(s => s.Value).SequenceEqual([115d, 85d, 60d, 145d])) throw new InvalidOperationException();
        rows[3].Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        sliders[0].Value = 120;
        if (sliders[3].Value != 120 || window.book.Defaults.PointerSpeeds!.Count != 2 ||
            window.localPointer != null) throw new InvalidOperationException("Monitor reset failed");
        window.link!.Dispose();
        window.link = null;
        var other = window.book.Add(new("Studio", new Settings(Resolution: 480), "192.168.1.40"));
        window.SelectProfile(other);
        if (window.monitorSpeeds.Count != 0 || window.resolution != 480) throw new InvalidOperationException("Profile leak");
        window.SelectProfile(Guid.Empty);
        if (window.monitorSpeeds[1] != 85 || window.monitorSpeeds[2] != 60 || window.DefaultSpeed != 120)
            throw new InvalidOperationException("Monitor values missing");
        Console.WriteLine("PASS independent WPF speed controls, inheritance, reset and profile isolation");
    }
}
