namespace Ultax;

internal static partial class SelfTest
{
    private static async Task CheckOutbound()
    {
        var frames = new OutboundFrames();
        var wait = frames.WaitToReadAsync();
        Verify(!wait.IsCompleted && frames.TryWrite(new(Op.PixelMove, 5, 1, 0)) && await wait,
            "an idle network writer wakes on the first packet");
        for (int i = 1; i < 513; i++) frames.TryWrite(new(Op.PixelMove, 5, 1, 0));
        int depth = frames.Count, distance = 0;
        while (frames.TryRead(out var item)) distance += item.X;
        Verify(depth == 33 && distance == 513, "513 straight moves fit in 33 packets without losing distance");

        Frame[] events = [new(Op.PixelMove, 5, 1, 0), new(Op.Button, 5, 0, 1),
            new(Op.PixelMove, 5, 1, 0), new(Op.PixelMove, 5, -1, 0), new(Op.PixelMove, 5, 0, 1),
            new(Op.Key, 5, 30, 1), new(Op.Wheel, 5, 0, 120), new(Op.PixelMove, 5, 0, 1),
            new(Op.PixelMove, 6, 0, 1), new(Op.Button, 6, 0, 0), new(Op.Release, 6)];
        for (int cycle = 0; cycle < 60; cycle++)
        {
            foreach (var item in events) frames.TryWrite(item);
            foreach (var item in events)
                if (!frames.TryRead(out var next) || next != item) throw new InvalidOperationException("Input order");
        }
        Verify(frames.Count == 0, "turns, reversals, grants, button events, keys and wheel retain order across ring wrap");
        for (int i = 0; i < OutboundFrames.InputLimit; i++)
            frames.TryWrite(new(Op.Move, 1, 1, 0));
        Verify(!frames.TryWrite(new(Op.Move, 1, 1, 0)) && frames.TryWrite(new(Op.Ping, 1)) &&
            frames.TryWrite(new(Op.Pong, 1)) && frames.TryWrite(new(Op.Release, 1)),
            "input cannot consume the reserved heartbeat and release slots");
        frames.DiscardInput(1);
        Verify(frames.Count == 3 && frames.TryRead(out var ping) && ping.Kind == Op.Ping &&
            frames.TryRead(out var pong) && pong.Kind == Op.Pong &&
            frames.TryRead(out var release) && release.Kind == Op.Release, "only unsent input from the aborted grant is discarded");
        var idle = frames.WaitToReadAsync();
        frames.Complete();
        Verify(!await idle && !frames.TryWrite(new(Op.Ping, 1)), "closing an idle queue wakes the network writer");

        using var a = new Link(true, new FakeInput(), desktop: true);
        int grant = a.Request();
        a.Receive(new(Op.Grant, grant));
        int notices = 0;
        a.InputOverloaded += () => notices++;
        for (int i = 0; i < 1024; i++) a.Send(Op.PixelMove, i % 2 == 0 ? 1 : -1, 0);
        Verify(!a.IsClosed && !a.Active && notices == 1 && a.QueueDepth == 2 && a.Request() > grant,
            "non-mergeable overload returns control once, queues release and permits a fresh grant");
    }
}
