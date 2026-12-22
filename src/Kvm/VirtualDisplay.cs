using System.IO;
using Microsoft.Win32.SafeHandles;

namespace Ultax;

internal sealed class VirtualDisplay(Display[] original)
{
    private Display? previous;
    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal bool Available => original.Length > 0 && original.All(s => !s.Test && !s.Ultax &&
        s.Path.Length > 0 && (s.Flags & 4) == 0) && original.Count(s => (s.Flags & 1) != 0) == 1;

    // Windows can publish a transient cloned source and reuse HMONITOR values.
    // Require the same separate target in two consecutive snapshots.
    internal Display? Observe(Display[] current)
    {
        var last = previous;
        previous = null;
        if (!Available || current.Length != original.Length + 1 || current.Count(s => s.Ultax) != 1) return null;
        var candidate = current.Single(s => s.Ultax);
        if (candidate.Test || !candidate.Available || (candidate.Flags & 1) != 0 ||
            original.Any(s => SamePath(s.Path, candidate.Path))) return null;
        foreach (var source in original)
        {
            if (current.Count(s => !s.Ultax && SamePath(source.Path, s.Path) && source.Width == s.Width &&
                source.Height == s.Height && (source.Flags & 5) == (s.Flags & 5)) != 1) return null;
        }
        previous = candidate;
        return candidate == last ? candidate : null;
    }

    internal async Task<Display> WaitForTarget(Func<Display[]> inventory, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(350, ct).ConfigureAwait(false);
            Display[] displays;
            try { displays = inventory(); }
            catch (IOException) { previous = null; continue; }
            ct.ThrowIfCancellationRequested();
            if (Observe(displays) is { } result) return result;
        }
    }

    internal static async Task<SafeFileHandle> Attach(CancellationToken ct)
    {
        var pending = Task.Run(VideoDevice.UltaxAttach, ct);
        try { return await pending.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            // DeviceIoControl may finish after the user closed the session.
            _ = pending.ContinueWith(task =>
            {
                if (task.IsCompletedSuccessfully) task.Result.Dispose();
                else _ = task.Exception;
            }, TaskScheduler.Default);
            throw;
        }
    }
}
