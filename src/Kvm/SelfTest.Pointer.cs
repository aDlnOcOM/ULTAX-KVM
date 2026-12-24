namespace Ultax;

internal static partial class SelfTest
{
    private static void CheckPointer()
    {
        var screen = new Display(1, 1920, 1080, 1, "DISPLAY1", "", "a");
        (int X, int Y)? position = (1919, 400);
        var moves = new List<(int X, int Y)>();
        var relay = new PointerRelay(screen, () => position, (x, y) =>
        {
            moves.Add((x, y));
            position = (x + 2, y + 1);
            return true;
        });
        Verify(relay.Begin() && relay.Read() == (0, 0), "measure the actual centre after Windows clips the pointer");
        position = (970, 550);
        Verify(relay.Read() == (8, 9) && relay.Read() == (0, 0), "repeated samples do not double a movement");
        position = (1901, 550);
        Verify(relay.Read() == (931, 0) && moves.Count == 2 && relay.Read() == (0, 0),
            "recentering introduces no synthetic jump");
        relay.Restore(true);
        relay.Restore();
        Verify(moves.Count == 2 && !relay.Ready, "a successful landing skips the original cursor position");
        position = (112, 247);
        Verify(relay.Begin(), "a fresh grant starts with a new pointer baseline");
        position = null;
        Verify(relay.Read() == (0, 0) && !relay.Ready, "lost pointer sample ends the relay without a raw delta");
        relay.Restore();
        relay.Restore();
        Verify(moves.Count == 4 && moves[^1] == (112, 247), "restore the original position only once on failure");
        var clipped = new PointerRelay(screen, () => (0, 340), (_, _) => true);
        Verify(!clipped.Begin() && !clipped.Ready, "refuse a centre clipped to the edge");

        var gate = new EdgeGate();
        foreach (var side in new[] { Edge.Left, Edge.Right, Edge.Top, Edge.Bottom })
        {
            ScreenPoint Point(int distance, int along = 450) => new(1920, 1080,
                side switch { Edge.Left => distance, Edge.Right => 1919 - distance, _ => along },
                side switch { Edge.Top => distance, Edge.Bottom => 1079 - distance, _ => along });
            var seam = new EdgeTrack([screen], screen, side, [new(40, 500), new(650, 900)]);
            var crossing = new Crossing(side, 0, seam.Offset(450)!.Value);
            gate.Reset();
            int? At(int x) => gate.Sample(Point(x), side, 0, 0, mapped: seam);
            Verify(At(3) == null && At(0) == null && At(6) == null && At(0) == null &&
                At(11) == null && At(0) == null && At(12) == null && At(0) != null && At(0) == null,
                $"{side} landing tolerates recoil until 12 pixels, then returns once");
            Verify(EdgeGate.StillAtEntry(Point(3), crossing, seam) && !EdgeGate.StillAtEntry(Point(4), crossing, seam) &&
                !EdgeGate.StillAtEntry(Point(0, 550), crossing, seam) && !EdgeGate.StillAtEntry(Point(0, 720), crossing, seam) &&
                !EdgeGate.StillAtEntry(default, crossing, seam) && !EdgeGate.StillAtEntry(Point(0, 12), crossing, null),
                $"{side} grant tolerates small motion but rejects withdrawal, gap, another segment or corner");
        }
        var screens = DesktopEdge.Inventory();
        if (screens.Length > 0)
        {
            var changed = screens.ToArray();
            changed[0] = changed[0] with { Width = changed[0].Width + 1 };
            Verify(DesktopEdge.CurrentLayout(screens) && !DesktopEdge.CurrentLayout(changed),
                "fast monitor check detects a physical size change");
        }

        var delta = new Frame(Op.PixelMove, 4, 8, -4);
        Verify(delta.Joins(new(Op.PixelMove, 4, 4, -2)) && !delta.Joins(new(Op.PixelMove, 4, -8, 4)) &&
            !delta.Joins(new(Op.PixelMove, 4, 8, 4)) && !delta.Joins(new(Op.PixelMove, 4, 8192, -4096)),
            "merge adjacent straight movements only within the packet limit");
        Verify(!delta.Joins(delta with { Id = 5 }) &&
            new[] { Op.Wheel, Op.Button, Op.Key, Op.Move, Op.Release }.All(kind => !delta.Joins(delta with { Kind = kind })),
            "movement cannot cross grants or input barriers");

        var park = new CursorPark.Offer(3, Edge.Left, -50, 350, 1234, 100);
        var cursor = new DesktopEdge.CursorInfo { Flags = 1, Cursor = 1, X = -50, Y = 350 };
        Verify(park.Matches(cursor, 1234, 130) && !park.Matches(cursor with { X = -49 }, 1234, 130) &&
            !park.Matches(cursor, 4321, 130) && !park.Matches(cursor, 1234, 900),
            "park only on the original desktop point after a prompt return");
        Verify(!park.Matches(null, 1234, 130) && !park.Matches(cursor with { Flags = 2 }, 1234, 130) &&
            !park.Matches(cursor with { Cursor = 0 }, 1234, 130), "do not park a suppressed or invisible pointer");

        using var handoff = new Link(true, new FakeInput());
        var waiting = handoff.RequestControl(null, 0);
        Verify(!waiting.IsCompleted && !handoff.Active, "input stays local while the peer decides");
        handoff.Return();
        var second = handoff.RequestControl(null, 0);
        handoff.Receive(new(Op.Grant, 1));
        Verify(waiting.IsCompletedSuccessfully && waiting.Result == 0 && !second.IsCompleted, "cancelled grant cannot open a later window");
        handoff.Receive(new(Op.Grant, 2));
        Verify(second.IsCompletedSuccessfully && second.Result == 2 && handoff.Active, "only a matching grant can open the control surface");
        handoff.Return();
        var declined = handoff.RequestControl(null, 0);
        handoff.Receive(new(Op.Decline, 3));
        Verify(declined.IsCompletedSuccessfully && declined.Result == 0, "decline leaves the foreground window intact");
        var disconnected = handoff.RequestControl(null, 0);
        handoff.Dispose();
        Verify(disconnected.IsCompletedSuccessfully && disconnected.Result == 0, "disconnect completes a pending request without capture");

        var log = new HandoffTrace();
        using var link = new Link(true, new FakeInput()) { Trace = log };
        var route = new Crossing(Edge.Right, 0, 123);
        int previous = link.Request(route);
        link.Return();
        Verify(previous > 0 && log.Count == 0, "handoff tracing is opt-in");
        log.SetEnabled(true);
        int current = link.Request(route);
        link.Receive(new(Op.Grant, previous));
        link.Receive(new(Op.Decline, previous));
        Verify(!link.Active && log.Count == 1 && current > previous, "late grant and decline cannot affect a new transfer");
        link.Receive(new(Op.Grant, current));
        Verify(link.Current.Id == current && log.Count == 2 && log.Report().Contains($",Confirmed,A,{current},Right,"),
            "trace ties confirmation to the correct grant");
        Verify(log.Report().Contains($",{link.SessionId:N},0,-1,0") &&
            log.Report().Split('\n', StringSplitOptions.RemoveEmptyEntries).All(row => row.Split(',').Length == 12),
            "handoff CSV adds session, revision, heartbeat age and operation without changing existing columns");
        link.Return();
        for (int i = 0; i <= HandoffTrace.Capacity; ++i)
            log.Record(HandoffStep.Ready, link, i, Edge.Bottom);
        log.SetEnabled(false);
        log.Record(HandoffStep.Returned, link, current, Edge.Right);
        Verify(log.Count == HandoffTrace.Capacity && !log.Report().Contains(",Confirmed,") &&
            !log.Report().Contains(",Returned,") && log.Report().Split('\n')[1].Contains(",Ready,A,1,"),
            "trace is bounded and a stopped recording remains unchanged");
        log.SetEnabled(true);
        Verify(log.Count == 0, "new recording clears the previous measurements");
    }
}
