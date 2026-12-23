using System.IO;
using System.Threading.Channels;

namespace Ultax;

internal static partial class SelfTest
{
    private static void CheckPairs()
    {
        var a = new Display(1, 1920, 1080, 1, "DISPLAY1", "", "a");
        var b = new Display(2, 1440, 1600, 0, "DISPLAY2", "", "b", 1920, -200);
        var map = new EdgeMap([a, b], "a", "b");
        var rule = new Crossing(Edge.Right, 200, 0, 32, 20, 80);
        var pair = map.Routes(rule, false, true);
        Verify(map.Resolve(rule, false).Status == EdgeStatus.Blocked && pair.Status == EdgeStatus.Ready &&
            pair.First!.Length == 648 && pair.Second!.Length == 648, "only an explicit pair can open an internal seam");
        var first = pair.First!;
        var second = pair.Second!;
        for (int i = 0; i <= 65535; ++i)
        {
            var p = first.Landing(i);
            var q = second.Landing(i);
            if (p.Y != q.Y || p.X != 1916 || q.X != 1923 || p.Y is < 216 or > 863)
                throw new InvalidOperationException("Misaligned return");
        }
        Verify(true, "65536 seam positions agree across unequal monitors with a negative origin");
        var gate = new EdgeGate();
        int? Sample(int x, long time) => gate.Sample(first.Point(x, 400), first.Side, 200, time, mapped: first);
        Sample(1700, 0);
        Verify(Sample(1912, 50) == null && Sample(1925, 90) == null && Sample(1915, 500) == null &&
            Sample(1900, 540) == null && Sample(1911, 560) == null && Sample(1912, 700) == null &&
            Sample(1916, 899) == null && Sample(1919, 900) == first.Offset(400) && Sample(1917, 1200) == null,
            "fast local crossing bypasses KVM, 8 pixel dwell needs rearming");
        var below = b with { X = -250, Y = 1080 };
        var horizontal = new EdgeMap([a, below], "b", "a").Routes(rule with { Side = Edge.Top }, false, true);
        Verify(horizontal.First?.Side == Edge.Top && horizontal.Second?.Side == Edge.Bottom &&
            horizontal.First.Landing(51000).X == horizontal.Second.Landing(51000).X &&
            EdgeMap.SharedSide(a, below) == Edge.Bottom && EdgeMap.SharedSide(b, a) == Edge.Left,
            "vertical arrangement and reversed pair preserve the shared axis");
        Verify(new EdgeMap([a], "a", "b").Routes(rule, false, true).Status == EdgeStatus.Missing &&
            new EdgeMap([a, below], "a", "b").Routes(rule, false, true).Status == EdgeStatus.Blocked &&
            new EdgeMap([a, b with { Y = 1040 }], "a", "b").Routes(rule, false, true).Status == EdgeStatus.Blocked &&
            EdgeMap.SharedSide(a, b with { Y = 1080 }) == Edge.Off, "missing, moved, corner-only and short seams fail closed");
        Verify(map.Routes(rule, true, true).Status == EdgeStatus.Blocked,
            "receiver requires both exits on its selected monitor");

        using var legacy = new Link(true, new FakeInput(), mappedEdges: true);
        legacy.ConfigureEdges(map, rule);
        Verify(!legacy.Edges.Ready && legacy.Request(rule) == 0 && legacy.Request() > 0,
            "protocol 6 cannot silently replace a paired route");
        using var listener = new Link(false, new FakeInput(), mappedEdges: true);
        try
        {
            listener.Receive(rule.Request(1) with { Kind = Op.EdgePairPlan });
            throw new InvalidOperationException("Unnegotiated pair accepted");
        }
        catch (InvalidDataException) { Verify(true, "older protocol rejects a paired plan"); }
        using var single = new Link(true, new FakeInput(), mappedEdges: true, edgePairs: true);
        single.ConfigureEdges(new([a], "a"), rule);
        single.Receive(new(Op.EdgeReply, 1, (int)EdgeStatus.Ready));
        int id = single.Request(rule);
        single.Receive(new(Op.Grant, id));
        try
        {
            single.Receive(new(Op.ReturnEdge, id, 1, 12));
            throw new InvalidOperationException("Unconfigured alternate exit accepted");
        }
        catch (InvalidDataException) { Verify(true, "remote return cannot choose an unauthorized monitor"); }
    }

    private static async Task CheckPairNetwork(Link a, Link b, FakeInput sink, CancellationToken ct)
    {
        var first = new Display(1, 1920, 1080, 1, "DISPLAY1", "", "a");
        var second = new Display(2, 1440, 1600, 0, "DISPLAY2", "", "b", 1920, -200);
        var rule = new Crossing(Edge.Right, 100, 0, 32, 10, 90);
        b.ConfigureEdges(new([first, second], "a"), null);
        a.ConfigureEdges(new([first, second], "a", "b"), rule);
        await Until(() => a.Edges.Peer == EdgeStatus.Blocked, ct);
        Verify(!a.Edges.Ready && a.Request(rule) == 0, "TLS blocks both directions if one receiver edge is covered");
        b.ConfigureEdges(new([first], ""), null);
        await Until(() => a.Edges.Ready && b.Edges.Ready, ct);
        var replies = Channel.CreateUnbounded<(int Id, int Position, Edge Side)>();
        a.ReturnOffered += (id, pos, side, _) => replies.Writer.TryWrite((id, pos, side));
        for (int i = 0; i < 100; ++i)
        {
            bool fromFirst = (i & 1) == 0, across = (i & 2) != 0;
            var request = rule with { Side = fromFirst ? Edge.Right : Edge.Left, Offset = i * 65535 / 99 };
            int id = a.Request(request);
            if (id == 0) throw new InvalidOperationException("Pair was not ready");
            await Until(() => a.Active, ct);
            if (sink.LastTrack?.Side != request.Reverse || sink.LastEntry != request || a.ConfigureEdges(EdgeMap.Empty, null))
                throw new InvalidOperationException("Wrong paired entry or mutable active plan");
            int offset = 65535 - request.Offset;
            b.OfferReturn(id, offset, across);
            var returned = await replies.Reader.ReadAsync(ct);
            var track = a.Edges.Routes.At(returned.Side);
            if (returned.Id != id || returned.Position != offset || track == null ||
                track.Monitor != (fromFirst != across ? first : second))
                throw new InvalidOperationException("Wrong paired return");
            a.Return();
        }
        await Until(() => !b.Active, ct);
        a.ConfigureEdges(new([first], ""), null);
        await Until(() => !b.Edges.Paired && b.Edges.Rule == null, ct);
        Verify(!a.Active && !b.Active && !a.Edges.Paired, "100 TLS A1-B-A2 round trips with both entries and both exits");
    }
}
