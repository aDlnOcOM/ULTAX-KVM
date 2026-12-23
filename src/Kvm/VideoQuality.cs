namespace Ultax;

internal enum VideoReason { Requested, Throughput, Encoding, Codec, Recovered, FrameSize, Manual }

// Written by the owner of this particular session. A stopped stream cannot
// read the next session's choice. No access to WPF on the capture thread.
internal sealed class VideoLimit
{
    internal volatile int Step;
}

internal readonly record struct VideoState(VideoRoute Size, VideoMode Mode, VideoReason Reason)
{
    internal string Explanation => Reason switch
    {
        VideoReason.Throughput => "Снижено из-за задержки сети или просмотра на ПК B.",
        VideoReason.Encoding => "Снижено из-за нагрузки при захвате или кодировании.",
        VideoReason.Codec => "Кодек не поддержал предыдущий режим.",
        VideoReason.Recovered => "Производительность восстановилась. Качество повышено.",
        VideoReason.FrameSize => "Кадр превысил лимит. Выбран меньший размер.",
        VideoReason.Manual => "Предел качества изменён на ПК A.",
        _ => ""
    };
}

// Both endpoints derive exactly the same allowed rasters from the accepted ceiling.
// A change does not create another capture, input grant, port or viewing consent.
internal sealed class VideoQuality
{
    internal static readonly int[] Levels = [144, 240, 360, 480, 720, 900, 1080, 1440, 2160];
    internal static bool Valid(int level) => level == 0 || Levels.Contains(level);
    internal static int Ceiling(int level, bool modern) =>
        Math.Min(level == 0 ? 2160 : level, modern ? 2160 : 1080);
    internal static string Label(int level) => level switch { 0 => "Авто", 2160 => "2160p · 4K", _ => $"{level}p" };

    internal static (int Width, int Height) Fit(int width, int height, int level)
    {
        if (width < 1 || height < 1 || !Valid(level)) throw new ArgumentOutOfRangeException();
        if (level == 0) level = 2160;
        double factor = Math.Min(1, Math.Min((double)level / Math.Min(width, height),
            level * 16.0 / 9 / Math.Max(width, height)));
        int Even(int size) => size == 1 ? 1 : Math.Clamp((int)Math.Round(size * factor / 2) * 2, 2, size & ~1);
        return (Even(width), Even(height));
    }

    internal static int Bitrate(VideoRoute size, int limit)
    {
        if (limit == 0) return 0;
        int rate = (size.Width * size.Height) switch
        {
            <= 130000 => 1, <= 245000 => 2, <= 460000 => 3, <= 950000 => 5,
            <= 1500000 => 7, <= 2100000 => 9, <= 3700000 => 16, _ => 32
        };
        return limit < 0 ? rate : Math.Min(limit, rate * 2);
    }

    private int index, best, requested, frames, badWindows, stableWindows;
    private int recoveryWindows = 8;
    private double cycle, work, local;
    private bool first = true;
    internal VideoRoute[] Steps { get; }
    internal VideoRoute Current => Steps[index];
    internal VideoReason Reason { get; private set; }
    internal bool ForceJpeg { get; private set; }

    internal VideoQuality(VideoRoute ceiling)
    {
        if (!ceiling.Valid) throw new ArgumentException("Invalid video size.");
        var steps = new List<VideoRoute> { ceiling };
        foreach (int level in Levels.Reverse())
        {
            var (w, h) = Fit(ceiling.Width, ceiling.Height, level);
            if (w < steps[^1].Width || h < steps[^1].Height)
                steps.Add(ceiling with { Width = w, Height = h });
        }
        Steps = steps.ToArray();
    }

    internal bool SetLimit(int next)
    {
        if ((uint)next >= Steps.Length || next == requested) return false;
        requested = next;
        int target = Math.Max(best, requested);
        if (target == index) return false;
        recoveryWindows = 8;
        Change(target, VideoReason.Manual);
        return true;
    }

    private void Change(int next, VideoReason reason)
    {
        index = next;
        Reason = reason;
        frames = badWindows = stableWindows = 0;
        work = cycle = local = 0;
        first = true;
    }

    internal bool Reduce(VideoReason reason)
    {
        if (index + 1 == Steps.Length) return false;
        // Back off if the last attempt to raise resolution immediately overloaded the link.
        if (Reason == VideoReason.Recovered && reason is VideoReason.Encoding or VideoReason.Throughput)
            recoveryWindows = Math.Min(64, recoveryWindows * 2);
        Change(index + 1, reason);
        if (reason is VideoReason.Codec or VideoReason.FrameSize) best = index;
        return true;
    }

    internal bool CodecFailed(VideoMode mode)
    {
        if (Reduce(VideoReason.Codec)) return true;
        if (mode == VideoMode.Jpeg || ForceJpeg) return false;
        ForceJpeg = true;
        Change(index, VideoReason.Codec);
        return true;
    }

    // Count only real frames. Idle desktop heartbeats and codec warm-up are not load.
    // Two slow windows or one severe overload step down. Give recovery at
    // least eight fast windows and wait longer after unsuccessful probes.
    internal bool Sample(double elapsedMs, double localMs, int fps)
    {
        if (first) { first = false; return false; }
        double budget = 1000.0 / fps;
        work += elapsedMs;
        local += localMs;
        cycle += Math.Max(elapsedMs, budget);
        ++frames;
        if (cycle + .001 < 1000 || frames < 3) return false;
        double ratio = work / (frames * budget);
        var reason = local > work * .5 ? VideoReason.Encoding : VideoReason.Throughput;
        frames = 0;
        work = cycle = local = 0;
        badWindows = ratio > 1.12 ? badWindows + 1 : 0;
        stableWindows = ratio < .68 ? stableWindows + 1 : 0;
        if (badWindows >= 2 || ratio >= 2.5) return Reduce(reason);
        if (stableWindows >= recoveryWindows && index > Math.Max(best, requested))
        {
            Change(index - 1, VideoReason.Recovered);
            return true;
        }
        return false;
    }
}
