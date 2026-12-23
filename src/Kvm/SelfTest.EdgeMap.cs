using System.IO;

namespace Ultax;

internal static partial class SelfTest
{
    private static void CheckEdgeMaps()
    {
        var clip = new WindowRecovery.Bounds(-1080, -100, 0, 900);
        Verify(DesktopEdge.Allowed(clip, -1080, -100) && DesktopEdge.Allowed(clip, -1, 899) &&
            !DesktopEdge.Allowed(clip, 0, 899) && !DesktopEdge.Allowed(clip, -1081, 500) &&
            !DesktopEdge.Allowed(clip, -1, 900), "respect the current cursor clip without modifying it");
        var main = new Display(1, 1920, 1080, 1, "DISPLAY1", "", "a");
        var west = new Display(2, 1080, 1920, 0, "DISPLAY2", "", "b", -1080, -200);
        var part = new Display(3, 800, 480, 0, "DISPLAY3", "", "c", 1920, 300);
        Display[] screens = [main, west, part];
        var rule = new Crossing(Edge.Right, 200, 0);
        var map = new EdgeMap(screens, "A");
        Verify(map.Valid && map.Selected == main && new EdgeMap([main], "").Selected == main &&
            new EdgeMap(screens, "").Resolve(rule, false).Status == EdgeStatus.Choose &&
            new EdgeMap([west, main], "c").Resolve(rule, false).Status == EdgeStatus.Missing,
            "multiple monitors need a selection, missing paths never fall back to primary");
        Verify(new EdgeMap([main with { Name = "DISPLAY8", Handle = 10 }, west], "a").Selected?.Handle == 10 &&
            !new EdgeMap([main with { Flags = 5 }], "").Valid &&
            !new EdgeMap([main, west with { Path = "A" }], "a").Valid &&
            !new EdgeMap([main, part with { X = 1919 }], "a").Valid &&
            !new EdgeMap([main with { X = int.MaxValue }], "a").Valid,
            "monitor identity survives renumbering, clones, overlapping and invalid maps rejected");
        Verify(map.Resolve(rule, true).Status == EdgeStatus.Blocked &&
            map.Resolve(rule with { From = 35, To = 65 }, false).Status == EdgeStatus.Blocked &&
            map.Resolve(rule with { From = 15, To = 25, Guard = 128 }, false).Status == EdgeStatus.Ready,
            "no handoff across a shared edge or a fully covered active interval");
        var track = map.Resolve(rule, false).Track!;
        Verify(track.Ranges.SequenceEqual([new EdgeRange(32, 299), new EdgeRange(780, 1047)]) &&
            track.Length == 536 && track.Offset(300) == null && track.Offset(779) == null &&
            track.Offset(32) == 0 && track.Offset(1047) == 65535 &&
            track.Landing(0) == (1916, 32) && track.Landing(65535) == (1916, 1047),
            "partially shared side maps its two exposed pieces without a gap in wire coordinates");
        Verify(track.Matches([west, part, main]) && !track.Matches([main, west]) &&
            !track.Matches([main, part, west with { Y = -199 }]) &&
            !track.Matches([main with { Handle = 5 }, part, west]),
            "active handoff rechecks the complete current layout before moving the pointer");
        var vertical = new EdgeMap(screens, "b").Resolve(rule, true).Track!;
        Verify(vertical.Point(-1080, -200) == new ScreenPoint(1080, 1920, 0, 0) &&
            !vertical.Point(0, 100).Valid && vertical.Landing(0) == (-1077, -168) &&
            vertical.Landing(65535) == (-1077, 1687), "negative coordinates and portrait monitor landing");
        var above = new Display(4, 1280, 720, 0, "DISPLAY4", "", "d", 320, -720);
        var top = new EdgeMap([main, above], "a").Resolve(rule with { Side = Edge.Top }, false).Track!;
        Verify(top.Ranges.SequenceEqual([new EdgeRange(32, 319), new EdgeRange(1600, 1887)]) &&
            top.Landing(65535) == (1887, 3) &&
            new EdgeMap([main, above], "d").Resolve(rule with { Side = Edge.Bottom }, false).Track == null,
            "horizontal shared seam and opposite edge tested independently");
        var gate = new EdgeGate();
        int? Sample(int x, int y, int time, EdgeTrack t) =>
            gate.Sample(t.Point(x, y), t.Side, 200, time, mapped: t);
        Sample(800, 400, 0, track);
        Sample(1919, 220, 20, track);
        Verify(Sample(1919, 350, 240, track) == null && Sample(1919, 220, 300, track) == null &&
            Sample(1919, 920, 550, track) == null && Sample(1919, 920, 750, track) == track.Offset(920),
            "stationary dwell restarts after entering a seam or jumping between segments");
        Sample(800, 400, 800, track);
        Sample(1919, 220, 850, track);
        var changed = map.Resolve(rule, false).Track!;
        Verify(Sample(1919, 220, 1100, changed) == null && Sample(1919, 220, 1600, changed) == null,
            "switching to an equally sized monitor disarms dwell");
        for (int i = 0; i <= 65535; ++i)
        {
            var p = track.Landing(i);
            if (track.Segment(p.Y) < 0 || !main.Contains(p.X, p.Y) ||
                track.Landing(track.Offset(p.Y)!.Value) != p) throw new InvalidOperationException("Unsafe landing");
        }
        Verify(true, "all 65536 normalized positions round-trip on exposed pixels");

        using var a = new Link(true, new FakeInput(), mappedEdges: true);
        a.ConfigureEdges(map, rule);
        Verify(a.Edges.Peer == EdgeStatus.Waiting && a.Request(rule) == 0, "no automatic request before edge readiness");
        a.ConfigureEdges(map, rule with { Delay = 350 });
        a.Receive(new(Op.EdgeReply, 1, (int)EdgeStatus.Ready));
        Verify(!a.Edges.Ready, "stale acknowledgement cannot approve a different rule");
        a.Receive(new(Op.EdgeReply, 2, (int)EdgeStatus.Ready));
        Verify(a.Edges.Ready && a.Request(rule) == 0, "stale dwell cannot use a new plan");
        using var b = new Link(false, new FakeInput(), mappedEdges: true);
        b.ConfigureEdges(new(screens, "b"), null);
        b.Receive(rule.Request(1) with { Kind = Op.EdgePlan });
        b.Receive((rule with { Guard = 10 }).Request(1));
        Verify(!b.Active && b.Edges.Ready, "receiver independently checks the rule before granting input");
        b.Receive(new(Op.EdgePlan, 2));
        Verify(b.Edges.Rule == null && !b.Edges.Ready, "pausing clears the return edge");
        static bool Rejected(Link session, Frame frame)
        {
            try { session.Receive(frame); return false; }
            catch (InvalidDataException) { return true; }
        }
        Verify(Rejected(a, new(Op.EdgeReply, 2, 255)) && Rejected(a, new(Op.EdgePlan, 3)) &&
            Rejected(b, new(Op.EdgeReply, 1)) && Rejected(b, (rule with { Offset = 5 }).Request(3) with { Kind = Op.EdgePlan }),
            "wrong-direction and malformed edge plans rejected");
        using var old = new Link(true, new FakeInput());
        old.ConfigureEdges(map, rule);
        Verify(old.Request(rule) == 0 && old.Request() > 0, "legacy multi-monitor session still supports manual control");
    }

    private static async Task CheckMappedNetwork(Link a, Link b, FakeInput sink, CancellationToken ct)
    {
        var main = new Display(1, 1920, 1080, 1, "DISPLAY1", "", "a");
        var left = new Display(2, 1080, 1920, 0, "DISPLAY2", "", "b", -1080, -380);
        var first = new EdgeMap([main, left], "a");
        var rule = new Crossing(Edge.Right, 100, 0, 32, 10, 90);
        b.ConfigureEdges(new([main, left], ""), null);
        a.ConfigureEdges(first, rule);
        await Until(() => a.Edges.Peer == EdgeStatus.Choose, ct);
        Verify(a.Request(rule) == 0 && a.Request() != 0, "TLS missing selection blocks edge grants only");
        await Until(() => a.Active && b.Active, ct);
        a.Return();
        await Until(() => !b.Active, ct);
        b.ConfigureEdges(new([main, left], "a"), null);
        await Until(() => a.Edges.Peer == EdgeStatus.Blocked, ct);
        Verify(a.Request(rule) == 0, "TLS receiver reports an internal seam before input starts");
        b.ConfigureEdges(new([main, left], "b"), null);
        await Until(() => a.Edges.Ready && b.Edges.Ready, ct);
        Verify(a.Edges.Track?.Monitor == main && b.Edges.Track?.Monitor == left,
            "local monitor choices and reverse route negotiated on both ends");
        var returns = System.Threading.Channels.Channel.CreateUnbounded<(int, int)>();
        a.ReturnOffered += (id, pos, _, _) => returns.Writer.TryWrite((id, pos));
        for (int i = 0; i < 100; ++i)
        {
            int offset = (int)Math.Round(i * 65535.0 / 99);
            int id = a.Request(rule with { Offset = offset });
            if (id == 0) throw new InvalidOperationException("Missing edge grant");
            await Until(() => a.Active, ct);
            var destination = sink.LastTrack!;
            var point = destination.Landing(sink.LastEntry!.Value.Offset);
            if (!left.Contains(point.X, point.Y) || destination.Side != Edge.Left ||
                b.ConfigureEdges(first, null)) throw new InvalidOperationException("Destination changed during a grant");
            int back = destination.Offset(point.Y - left.Y)!.Value;
            b.OfferReturn(id, back);
            var response = await returns.Reader.ReadAsync(ct);
            if (response.Item1 != id || Math.Abs(a.Edges.Track!.Landing(response.Item2).Y -
                a.Edges.Track.Landing(offset).Y) > 1) throw new InvalidDataException("Mapped return drift");
            a.Return();
        }
        await Until(() => !b.Active, ct);
        a.ConfigureEdges(first, null);
        await Until(() => b.Edges.Rule == null, ct);
        Verify(!a.Active && !b.Active && !a.Edges.Ready && !b.Edges.Ready,
            "100 mapped TLS round trips across different display sizes and clean pause");
    }
}
