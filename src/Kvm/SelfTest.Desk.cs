using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Ultax;

internal static partial class SelfTest
{
    private static Display[] Simulated(ScreenSpec[] screens) => screens.Select((s,i) =>
        new Display(i + 1, s.Width, s.Height, i == 0 ? 1 : 0, "DISPLAY" + s.Number,
            "private title", "local path " + i, s.X, s.Y)).ToArray();

    private static void CheckDesk()
    {
        var actual = DesktopEdge.Inventory();
        var info = ScreenInventory.Read(actual, Guid.NewGuid(), true);
        Verify(info.Length == 0 || info.Length == actual.Length && ScreenSpec.ValidSet(info),
            $"local discovery completed, {info.Length} eligible screens, {info.Count(s => s.Measured)} measured");
        ScreenSpec[] a = [new(1, 1, 0, 0, 3840, 2160, 0, 200)];
        ScreenSpec[] b = [new(2, 1, 0, 0, 1920, 1080, 0, 125)];
        var rule = new Crossing(Edge.Right, 0, 0, 0);
        var model = DeskLayout.Create(a, b).Move(1, 3847, 1074, 10);
        var join = model.Analyze(rule).Joins.Single();
        Verify(!model.Physical && model.Panels[1] is { X: 3840, Y: 1080 } &&
            join.Local == new EdgeRange(1080, 2159) && join.Remote == new EdgeRange(0,1079),
            "4K to 1080p bottom alignment and pixel snap ignore Windows UI scaling");
        var left = model.Routes(Simulated(a), false, rule).First!;
        var right = model.Routes(Simulated(b), true, rule).First!;
        Verify(left.Offset(1079) == null && left.Offset(1080) == 0 && right.Offset(1079) == 65535 &&
            right.Landing(left.Offset(1485)!.Value) == (3, 405) &&
            left.Landing(right.Offset(405)!.Value) == (3836, 1485), "only the shared half transfers and returns on the same line");
        Verify(model.Analyze(rule with { Guard = 64, From = 10, To = 90 }).Joins.Single() is
            { Local.First: 1188, Local.Last: 2051, Remote.First: 108, Remote.Last: 971 },
            "zone percentages use the intersection of two edges");
        Verify(model.Move(1, 3841, 0, 0).Analyze(rule).Error.Length > 0 &&
            model.Move(1, 3839, 0, 0).Analyze(rule).Error.Length > 0 &&
            model.Move(1, 3840, 2160, 0).Analyze(rule).Error.Length > 0 &&
            model.Move(1, 3840, 2140, 0).Analyze(rule with { Guard = 32 }).Joins.Length == 0,
            "gaps, collisions, corner-only and guarded contacts cannot arm a route");
        var portrait = new ScreenSpec(3, 2, -1080, -340, 1080, 1920, 90, 150, 300, 530);
        var rotated = DeskLayout.Create(a, [portrait], Edge.Top).Move(1, -540, -1920, 0);
        Verify(rotated.Valid && rotated.Analyze(rule).Joins.Single() is { Side: Edge.Top,
            Local.First: 0, Local.Last: 539, Remote.First: 540, Remote.Last: 1079 } &&
            rotated.Routes(Simulated([portrait]), true, rule).First!.Landing(0) == (-540, 1576),
            "rotated monitor above the main display with a negative desktop origin");
        var sizes = DeskLayout.Create([b[0]], [b[0] with { Token = 55, Scale = 100 }]).Measure(0, 240);
        var measured = sizes.Measure(1, 320);
        var scaled = measured.Analyze(rule).Joins.Single();
        Verify(!sizes.Physical && measured.Physical && scaled.Local.Last == 1079 &&
            scaled.Remote.Last is >= 808 and <= 811 && measured.Measure(1, 0).Analyze(rule).Joins.Length == 1,
            "equal resolutions with different diagonals retain physical proportions and contact");
        Verify(DeskLayout.Create([b[0] with { MmWidth = 530, MmHeight = 300 }], [portrait]).Physical &&
            !(portrait with { MmWidth = 530, MmHeight = 300 }).Valid && !(portrait with { MmWidth = 0 }).Valid &&
            ScreenInventory.Instance(@"\\?\DISPLAY#MON001#1&2&3#{guid}") == @"DISPLAY\MON001\1&2&3",
            "use dimensions of the exact rotated instance and reject unreliable sizes");
        ScreenSpec[] split = [b[0], b[0] with { Token = 4, Number = 2, Y = 1080 }];
        var pair = DeskLayout.Create(a, split).Move(2, 3840, 1080, 0);
        var sides = pair.Routes(Simulated(a), false, rule);
        ScreenSpec[] renumbered = [split[1] with { Number = 7, Scale = 200 }, split[0]];
        var rebound = pair.Restore(a, renumbered);
        Verify(rebound != null && rebound.Panels[1] is { Y: 1080, Screen.Number: 7 } &&
            rebound.Routes(Simulated(renumbered), true, rule).ById(1)!.Monitor.Y == 1080 &&
            pair.Restore(a, [split[1] with { Rotation = 180 }, split[0]]) == null,
            "renumbered screens retain their own positions while a changed rotation needs review");
        Verify(sides.At(Edge.Right) == null && sides.At(Edge.Left, 1) == null &&
            sides.At(Edge.Right, 1)!.Offset(1079) == 65535 && sides.At(Edge.Right, 1)!.Offset(1080) == null &&
            sides.At(Edge.Right, 2)!.Offset(1080) == 0 && sides.At(Edge.Right, 2)!.Offset(1079) == null,
            "two destinations sharing a side have disjoint pixel intervals and distinct routes");
        var packet = DragPacket.Pack(rule with { RouteId = 2, Revision = 7, Offset = 185 }, [1,2,3,4]);
        Verify(DragPacket.Route(packet) == 2 && DragPacket.Landing(packet) == (Edge.Right,185) &&
            DragPacket.Files(packet).SequenceEqual(new byte[] { 1,2,3,4 }), "file drag keeps its seam and offset");
        Verify(!(new Settings(Desk: new DeskLayout([new(a[0], false, 0, 0), new(a[0], false, 0, 0)]))).Valid &&
            !ScreenSpec.ValidSet([a[0], a[0] with { Number = 3, X = 3840 }]) &&
            !ScreenSpec.ValidSet([a[0], b[0] with { Number = 2 }]) &&
            !ScreenSpec.ValidSet([a[0] with { Width = int.MaxValue }]), "invalid and ambiguous inventories rejected");
        var location = Guid.NewGuid();
        var profiles = new Profiles();
        profiles.Items[location] = new("Studio", new Settings(Desk: measured), "192.168.0.8");
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            profiles.Save(file);
            var saved = Profiles.Load(file);
            var restored = saved.Items[location].Options.Desk!;
            Verify(saved.Defaults.Desk == null && restored.Panels.SequenceEqual(measured.Panels) &&
                restored.Analyze(rule).Joins.Single() == scaled &&
                !restored.Matches(measured.Side(false), [measured.Side(true)[0] with { Token = 87 }]),
                "profile round trip preserves manual dimensions and refuses a replacement display");
        }
        finally { File.Delete(file); }

        using var source = new Link(true, new FakeInput(), mappedEdges: true) { SupportsDesk = true };
        source.PublishScreens(Simulated(a), a);
        var inventory = Link.DeskFrame(Op.Screens, 1, b);
        source.Receive(inventory, inventory.Body);
        source.ConfigureDesk(model, rule, true);
        var first = source.Edges.Rule!.Value with { RouteId = 1 };
        Verify(!source.Edges.Ready && source.Request(first) == 0, "controller waits for confirmation of the current revision");
        source.ConfigureDesk(model, rule with { Delay = 100 }, true);
        source.Receive(new(Op.DeskAck, 1, (int)EdgeStatus.Ready));
        Verify(!source.Edges.Ready && source.Desk.Revision == 2, "late confirmation cannot activate a changed map");
        source.Receive(new(Op.DeskAck, 2, (int)EdgeStatus.Ready));
        Verify(source.Edges.Ready && source.Request(first) == 0 && source.Request(rule) == 0 &&
            source.Request(source.Edges.Rule!.Value with { RouteId = 44 }) == 0,
            "old dwell, unnumbered and out-of-range routes cannot get a grant");
        using var sink = new Link(false, new FakeInput(), mappedEdges: true) { SupportsDesk = true };
        sink.PublishScreens(Simulated(b), b);
        var announced = Link.DeskFrame(Op.Screens, 1, a);
        sink.Receive(announced, announced.Body);
        var invalid = Link.DeskFrame(Op.DeskPlan, 1, new DeskProposal(1, 1, measured, true, 0, 0, 0, 100));
        bool rejected = false;
        try { sink.Receive(invalid, invalid.Body); }
        catch (InvalidDataException) { rejected = true; }
        Verify(rejected && !sink.Edges.Ready && !System.Text.Encoding.UTF8.GetString(announced.Body!)
            .Contains("local path", StringComparison.Ordinal),
            "receiver checks announced identities and keeps device paths private");
    }

    private static async Task CheckDeskNetwork(Link a, Link b, FakeInput sink, CancellationToken ct)
    {
        ScreenSpec[] local = [new(1, 1, -1920, 0, 1920, 1080), new(2, 2, 0, 0, 1920, 1080)];
        ScreenSpec[] peer = [new(15, 1, 0, 0, 2560, 1440, 0, 150)];
        var rule = new Crossing(Edge.Right, 0, 0);
        var map = DeskLayout.Create(local, peer).Move(1, 4480, 0, 0).Move(2, 1920, -180, 0);
        a.PublishScreens(Simulated(local), local);
        b.PublishScreens(Simulated(peer), peer);
        await Until(() => a.Desk.Complete && b.Desk.Complete, ct);
        a.ConfigureDesk(map, rule, true);
        await Until(() => a.Edges.Ready && b.Edges.Ready, ct);
        Verify(a.Edges.Routes.Mapped is { Length: 2 } && b.Edges.Routes.Mapped is { Length: 2 } &&
            a.Edges.Routes.ById(1)!.Depth == 8 && b.Edges.Routes.ById(1)!.Depth == 1,
            "TLS peers agree on A1 to B to A2 with a shared local seam");
        var returned = new TaskCompletionSource<(int Id, int Pos, Edge Side, int Route)>(TaskCreationOptions.RunContinuationsAsynchronously);
        a.ReturnOffered += (id, pos, side, index) => returned.TrySetResult((id, pos, side, index));
        int grant = await a.RequestControl(rule with { Revision = a.Desk.Revision, RouteId = 1, Offset = 32768 }, 0).WaitAsync(ct);
        Verify(grant > 0 && sink.LastTrack is { Side: Edge.Left, RouteId: 1 } &&
            sink.LastTrack.Landing(32768) == (3,720), "TLS request lands on the announced monitor at the matching pixel");
        b.OfferReturn(grant, 65535, routeId: 2);
        var exit = await returned.Task.WaitAsync(ct);
        Verify(exit == (grant, 65535, Edge.Left, 2) &&
            a.Edges.Routes.At(exit.Side, exit.Route)!.Landing(exit.Pos) == (3,1047),
            "TLS return through the far edge selects A2 instead of A1");
        a.Return();
        await Until(() => !b.Active, ct);
        a.ConfigureDesk(map, rule, false);
        await Until(() => b.Desk.Plan is { Enabled: false } && a.Edges.Peer == EdgeStatus.Off, ct);
        Verify(!a.Edges.Ready && !b.Edges.Ready, "pause disables automatic crossings on both PCs");
        a.ConfigureDesk(map, rule, true);
        await Until(() => a.Edges.Ready, ct);
        ScreenSpec[] changed = [peer[0] with { Token = 16 }];
        b.PublishScreens(Simulated(changed), changed);
        await Until(() => !a.Edges.Ready, ct);
        a.ConfigureDesk(map, rule, true);
        await Until(() => a.Edges.Peer == EdgeStatus.Off, ct);
        Verify(!b.Edges.Ready && a.Desk.Plan?.Map == null, "a same-size replacement disables the saved map");
        b.PublishScreens(Simulated(peer), peer);
        await Until(() => a.Desk.B?[0].Token == 15, ct);
        a.ConfigureDesk(map, rule, true);
        await Until(() => a.Edges.Ready, ct);
        Verify(b.Edges.Ready && a.Edges.Routes.ById(2)!.Monitor.X == 0, "matching display identities restore the map");
    }
}

public partial class MainWindow
{
    internal static void CheckDeskUI()
    {
        var window = new MainWindow(true);
        window.PreviewDesk(48);
        StackPanel Card() => (StackPanel)((Border)window.Body.Children[0]).Child;
        DeskBoard Board() => Card().Children.OfType<DeskBoard>().Single();
        IEnumerable<T> Inputs<T>() where T : UIElement => Card().Children.OfType<WrapPanel>()
            .SelectMany(row => row.Children.OfType<T>());
        Button Find(string name) => Inputs<Button>().Single(b => b.Content as string == name);
        void Click(string name)
        {
            var button = Find(name);
            if (!button.IsEnabled) throw new InvalidOperationException(name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        var board = Board();
        Click("Следующий экран");
        Inputs<TextBox>().Single().Text = "23,8";
        Click("Задать");
        if (board.FocusPanel.Diagonal != 238 || board.Selected != 1 || window.savedDesk != null)
            throw new InvalidOperationException("Uncommitted map edit");
        board.Edit(board.Model.Move(1, 0, 0, 0));
        if (Find("Применить карту").IsEnabled) throw new InvalidOperationException("Overlapping monitors");
        Click("Отменить");
        Click("Применить карту");
        var session = window.link!;
        if (session.Edges.Ready || window.book.Defaults.Desk?.Panels[1].Diagonal != 238)
            throw new InvalidOperationException("Layout active before confirmation");
        session.Receive(new(Op.DeskAck, session.Desk.Revision, (int)EdgeStatus.Ready));
        window.Switch(View.Edges);
        if (!Board().Active) throw new InvalidOperationException("Confirmed layout missing");
        Click("Приостановить переходы");
        if (session.Edges.Ready || Board().Active) throw new InvalidOperationException("Paused map");
        session.Dispose();
        window.link = null;
        window.Switch(View.Edges);
        Click("Сбросить");
        Click("Сохранить карту");
        if (window.book.Defaults.Desk!.Panels[1].Diagonal != 0) throw new InvalidOperationException("Offline map not saved");
        Console.WriteLine("PASS screen editor selection, diagonal, validation, undo, confirmation, pause and offline reset");
    }
}
