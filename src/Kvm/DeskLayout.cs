namespace Ultax;

// Numbers are local to each PC. Only a device-scoped token leaves the PC.
internal sealed record ScreenSpec(long Token, int Number, int X, int Y, int Width, int Height,
    int Rotation = 0, int Scale = 100, int MmWidth = 0, int MmHeight = 0)
{
    internal bool Measured => MmWidth > 0 && MmHeight > 0;
    internal ScreenSpec WithSavedSize(ScreenSpec saved, bool allow) =>
        allow && !Measured && MmWidth == 0 && MmHeight == 0 && saved.Measured && saved.Token == Token
            ? this with { MmWidth = saved.MmWidth, MmHeight = saved.MmHeight } : this;
    internal bool Valid => Token != 0 && Number is > 0 and <= 65535 &&
        Width is >= 128 and <= 65536 && Height is >= 128 and <= 65536 &&
        X is >= -32768 and <= 32767 && Y is >= -32768 and <= 32767 &&
        X + Width <= 32768 && Y + Height <= 32768 && Rotation is 0 or 90 or 180 or 270 &&
        Scale is 0 or >= 50 and <= 1000 && (MmWidth == 0 && MmHeight == 0 ||
        MmWidth is >= 40 and <= 5000 && MmHeight is >= 40 and <= 5000 &&
        Math.Abs((double)MmWidth * Height / (MmHeight * Width) - 1) < .08);

    internal static bool ValidSet(ScreenSpec[]? set) => set is { Length: > 0 and <= 32 } &&
        set.All(s => s is { Valid: true }) && set.All(s => set.All(t => ReferenceEquals(s, t) ||
        s.Token != t.Token && s.Number != t.Number && (s.X >= t.X + t.Width || s.Y >= t.Y + t.Height ||
        t.X >= s.X + s.Width || t.Y >= s.Y + s.Height))) && set.Distinct().Count() == set.Length;
}

internal sealed record DeskPanel(ScreenSpec Screen, bool Remote, int X, int Y, int Diagonal = 0)
{
    internal string Label => (Remote ? "B" : "A") + Screen.Number;
    internal bool Valid => Screen is { Valid: true } && X is >= -5000000 and <= 5000000 &&
        Y is >= -5000000 and <= 5000000 && Diagonal is 0 or >= 30 and <= 2000;

    // All positions use pixels or tenths of a millimetre. Windows UI scale is descriptive only.
    internal DeskRect Rect(bool physical)
    {
        if (!physical) return new(X, Y, Screen.Width, Screen.Height);
        if (Diagonal == 0) return new(X, Y, Screen.MmWidth * 10, Screen.MmHeight * 10);
        double factor = Diagonal * 25.4 / Math.Sqrt((double)Screen.Width * Screen.Width + (double)Screen.Height * Screen.Height);
        return new(X, Y, (int)Math.Round(Screen.Width * factor), (int)Math.Round(Screen.Height * factor));
    }
}

internal readonly record struct DeskRect(int X, int Y, int W, int H)
{
    internal int Right => X + W;
    internal int Bottom => Y + H;
    internal int Start(bool vertical) => vertical ? Y : X;
    internal int Span(bool vertical) => vertical ? H : W;
    internal bool Overlaps(DeskRect other) => X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;
    internal Edge Touches(DeskRect other)
    {
        if (Y < other.Bottom && Bottom > other.Y)
        {
            if (Right == other.X) return Edge.Right;
            if (X == other.Right) return Edge.Left;
        }
        if (X < other.Right && Right > other.X)
        {
            if (Bottom == other.Y) return Edge.Bottom;
            if (Y == other.Bottom) return Edge.Top;
        }
        return Edge.Off;
    }
}

internal sealed record DeskJoin(int A, int B, Edge Side, EdgeRange Local, EdgeRange Remote,
    double Start, double End)
{
    internal bool Vertical => Side is Edge.Left or Edge.Right;
}

internal sealed record DeskLayout(DeskPanel[] Panels)
{
    internal bool Physical => Panels.All(p => p.Diagonal != 0 || p.Screen.Measured);
    internal bool Valid => Panels is { Length: >= 2 and <= 64 } && Panels.All(p => p is { Valid: true }) &&
        ScreenSpec.ValidSet(Side(false)) && ScreenSpec.ValidSet(Side(true));
    internal ScreenSpec[] Side(bool remote) => Panels.Where(p => p.Remote == remote).Select(p => p.Screen).ToArray();

    internal bool Matches(ScreenSpec[] a, ScreenSpec[] b, bool allowSavedSize = false)
    {
        bool Same(ScreenSpec[] expected, ScreenSpec[] current) =>
            expected.Length == current.Length && expected.Select((s, i) =>
                s == current[i].WithSavedSize(s, allowSavedSize)).All(equal => equal);
        return Same(Side(false), a) && Same(Side(true), b);
    }

    // Display numbers and DPI are reassigned by Windows. Keep positions attached
    // to the corresponding token and require confirmation for geometry changes.
    internal DeskLayout? Restore(ScreenSpec[] a, ScreenSpec[] b, bool allowSavedSize = true)
    {
        if (Matches(a, b, allowSavedSize)) return this;
        if (a.Length + b.Length != Panels.Length) return null;
        var next = new List<DeskPanel>();
        foreach (bool remote in new[] { false, true })
        foreach (var screen in remote ? b : a)
        {
            var panel = Panels.FirstOrDefault(p => p.Remote == remote && p.Screen.Token == screen.Token);
            if (panel == null) return null;
            var restored = screen.WithSavedSize(panel.Screen, allowSavedSize);
            if (panel.Screen with { Number = screen.Number, Scale = screen.Scale } != restored)
                return null;
            next.Add(panel with { Screen = restored });
        }
        return new(next.ToArray());
    }

    internal static DeskLayout Create(ScreenSpec[] a, ScreenSpec[] b, Edge side = Edge.Right) =>
        new DeskLayout([..a.Select(s => new DeskPanel(s, false, 0, 0)), ..b.Select(s => new DeskPanel(s, true, 0, 0))]).Arrange(side);

    internal DeskLayout Arrange(Edge side)
    {
        bool vertical = side is Edge.Top or Edge.Bottom, reverse = side is Edge.Left or Edge.Top;
        var result = Panels.ToArray();
        bool physical = Physical;
        int start = 0;
        foreach (var i in Enumerable.Range(0, Panels.Length).OrderBy(i => Panels[i].Remote ^ reverse)
            .ThenBy(i => vertical ? Panels[i].Screen.Y : Panels[i].Screen.X))
        {
            result[i] = Panels[i] with { X = vertical ? 0 : start, Y = vertical ? start : 0 };
            start += result[i].Rect(physical).Span(vertical);
        }
        var anchor = result.First(p => !p.Remote);
        return new(result.Select(p => p with { X = p.X - anchor.X, Y = p.Y - anchor.Y }).ToArray());
    }

    internal DeskLayout Replace(int index, DeskPanel panel)
    {
        var next = Panels.ToArray();
        next[index] = panel;
        return new(next);
    }

    internal DeskLayout Measure(int index, int diagonal)
    {
        var next = Replace(index, Panels[index] with { Diagonal = diagonal });
        bool before = Physical, after = next.Physical;
        if (!before && !after) return next;
        // Keep the original side and alignment of each neighbouring panel when units change.
        var original = Panels.Select(p => p.Rect(before)).ToArray();
        var placed = new HashSet<int> { 0 };
        var queue = new Queue<int>();
        queue.Enqueue(0);
        while (queue.TryDequeue(out int i))
        {
            var a = original[i];
            var r = next.Panels[i].Rect(after);
            for (int j = 0; j < Panels.Length; j++)
            {
                var b = original[j];
                var side = a.Touches(b);
                if (side == Edge.Off || !placed.Add(j)) continue;
                var t = next.Panels[j].Rect(after);
                static int Align(int start, int size, int length, int offset, int span, int oldLength) =>
                    offset == 0 ? start : offset + oldLength == span ? start + size - length :
                    2 * offset + oldLength == span ? start + (size - length) / 2 :
                    start + (int)Math.Round((double)offset * size / span);
                int x = side == Edge.Left ? r.X - t.W : side == Edge.Right ? r.Right :
                    Align(r.X, r.W, t.W, b.X - a.X, a.W, b.W);
                int y = side == Edge.Top ? r.Y - t.H : side == Edge.Bottom ? r.Bottom :
                    Align(r.Y, r.H, t.H, b.Y - a.Y, a.H, b.H);
                next = next.Move(j, x, y, 0);
                queue.Enqueue(j);
            }
        }
        return next;
    }

    internal DeskLayout Move(int index, int x, int y, int snap)
    {
        var moved = Panels[index] with { X = Math.Clamp(x, -5000000, 5000000), Y = Math.Clamp(y, -5000000, 5000000) };
        if (snap == 0) return Replace(index, moved);
        bool physical = Physical;
        var r = moved.Rect(physical);
        int dx = snap + 1, dy = snap + 1;
        static void Near(ref int best, int delta)
        {
            if (Math.Abs(delta) < Math.Abs(best)) best = delta;
        }
        for (int i = 0; i < Panels.Length; i++)
        {
            if (i == index) continue;
            var t = Panels[i].Rect(physical);
            if (t.Y <= r.Bottom + snap && r.Y <= t.Bottom + snap)
            {
                Near(ref dx, t.X - r.Right);
                Near(ref dx, t.Right - r.X);
            }
            if (t.X <= r.Right + snap && r.X <= t.Right + snap)
            {
                Near(ref dy, t.Y - r.Bottom);
                Near(ref dy, t.Bottom - r.Y);
            }
            if (Math.Min(Math.Abs(t.X - r.Right), Math.Abs(t.Right - r.X)) <= snap)
            {
                Near(ref dy, t.Y - r.Y);
                Near(ref dy, t.Bottom - r.Bottom);
                Near(ref dy, (t.Y + t.Bottom - r.Y - r.Bottom) / 2);
            }
            if (Math.Min(Math.Abs(t.Y - r.Bottom), Math.Abs(t.Bottom - r.Y)) <= snap)
            {
                Near(ref dx, t.X - r.X);
                Near(ref dx, t.Right - r.Right);
                Near(ref dx, (t.X + t.Right - r.X - r.Right) / 2);
            }
        }
        return Move(index, r.X + (dx <= snap ? dx : 0), r.Y + (dy <= snap ? dy : 0), 0);
    }

    internal (DeskJoin[] Joins, string Error) Analyze(Crossing rule)
    {
        if (!Valid || !rule.Valid) return ([], "Проверьте параметры экранов.");
        bool physical = Physical;
        var rects = Panels.Select(p => p.Rect(physical)).ToArray();
        var joins = new List<DeskJoin>();
        var connected = new HashSet<int> { 0 };
        var contacts = new List<(int A, int B)>();
        for (int i = 0; i < Panels.Length; ++i)
        for (int j = i + 1; j < Panels.Length; ++j)
        {
            if (rects[i].Overlaps(rects[j]))
                return ([], $"Экраны {Panels[i].Label} и {Panels[j].Label} перекрываются. Разведите их.");
            if (rects[i].Touches(rects[j]) == Edge.Off) continue;
            contacts.Add((i,j));
            if (Panels[i].Remote == Panels[j].Remote) continue;
            int a = Panels[i].Remote ? j : i, b = a == i ? j : i;
            var side = rects[a].Touches(rects[b]);
            bool vertical = side is Edge.Left or Edge.Right;
            int Start(int k) => rects[k].Start(vertical);
            int Span(int k) => rects[k].Span(vertical);
            int Pixels(int k) => vertical ? Panels[k].Screen.Height : Panels[k].Screen.Width;
            double Guard(int k) => (double)rule.Guard * Span(k) / Pixels(k);
            int start = Math.Max(Start(a), Start(b));
            int end = Math.Min(Start(a) + Span(a), Start(b) + Span(b));
            double from = Math.Max(start + (end - start) * rule.From / 100.0,
                Math.Max(Start(a) + Guard(a), Start(b) + Guard(b)));
            double to = Math.Min(start + (end - start) * rule.To / 100.0,
                Math.Min(Start(a) + Span(a) - Guard(a), Start(b) + Span(b) - Guard(b)));
            // Half-open intervals prevent two adjacent destinations from owning the same pixel.
            int Pixel(int k, double v) => (int)Math.Ceiling((v - Start(k)) * Pixels(k) / Span(k) - 1e-8);
            EdgeRange Range(int k) => new(Pixel(k, from), Pixel(k, to) - 1);
            var local = Range(a);
            var remote = Range(b);
            if (local.Count >= 2 && remote.Count >= 2) joins.Add(new(a, b, side, local, remote, from, to));
        }
        int previous;
        do
        {
            previous = connected.Count;
            foreach (var (a,b) in contacts)
            {
                if (connected.Contains(a)) connected.Add(b);
                if (connected.Contains(b)) connected.Add(a);
            }
        } while (previous != connected.Count);
        if (connected.Count < Panels.Length) return ([], "Между экранами есть зазор. Совместите края.");
        return joins.Count == 0 ? ([], "Нет доступного стыка. Увеличьте общую границу или уменьшите защиту углов.") :
            (joins.ToArray(), "");
    }

    internal EdgeRoutes Routes(Display[] displays, bool receiver, Crossing rule)
    {
        var (joins, _) = Analyze(rule);
        if (joins.Length == 0) return new(EdgeStatus.Blocked);
        var tracks = new List<EdgeTrack>();
        foreach (var join in joins)
        {
            int index = receiver ? join.B : join.A;
            var screen = displays[Panels.Take(index).Count(p => p.Remote == receiver)];
            var side = receiver ? (rule with { Side = join.Side }).Reverse : join.Side;
            var range = receiver ? join.Remote : join.Local;
            bool shared = displays.Any(other => EdgeMap.SharedSide(screen, other) == side);
            tracks.Add(new(displays, screen, side, [range], shared) { RouteId = tracks.Count + 1 });
        }
        return new(EdgeStatus.Ready, tracks[0], Mapped: tracks.ToArray());
    }
}
