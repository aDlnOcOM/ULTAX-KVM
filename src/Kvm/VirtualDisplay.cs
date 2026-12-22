using System.IO;
using Microsoft.Win32.SafeHandles;

namespace Ultax;

internal sealed record QuickSource(Display? Screen)
{
    internal string Label => Screen?.Label ?? "Новый экран ULTAX";

    internal bool Available(Display[] screens, bool adapter) => Screen switch
    {
        null => adapter && new VirtualDisplay(screens).Available,
        { Test: true } => Screen == Display.Pattern,
        _ => Screen.Available && screens.Contains(Screen) &&
            screens.Count(s => StringComparer.OrdinalIgnoreCase.Equals(s.Path, Screen.Path)) == 1
    };

    internal static async Task WaitForRelease(Func<bool> free, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (!free()) await Task.Delay(40, ct);
    }
}

internal sealed class VirtualDisplay(Display[] original)
{
    private Display? previous, confirmed;
    internal IReadOnlyList<Display> Initial => original;
    private Task<SafeFileHandle>? pending;
    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal bool Available => original.Length > 0 && original.Count(s => (s.Flags & 1) != 0) == 1 &&
        original.All(s => !s.Test && !s.Ultax && s.Width > 0 && s.Height > 0 &&
            s.Path.Length > 0 && (s.Flags & 4) == 0 &&
            original.Count(d => SamePath(d.Path, s.Path)) == 1 &&
            original.All(d => ReferenceEquals(d, s) || !s.Overlaps(d)));

    // HMONITOR and DISPLAY numbers may change during a topology update.
    private bool BaselineMatches(Display[] current) => Available && original.All(source =>
        current.Count(s => !s.Test && SamePath(source.Path, s.Path) && source.Flags == s.Flags &&
            source.Width == s.Width && source.Height == s.Height && source.X == s.X && source.Y == s.Y) == 1);

    internal bool Restored(Display[] current) => current.Length == original.Length && BaselineMatches(current);

    private Display? Target(Display[] current)
    {
        if (current.Length != original.Length + 1 || current.Count(s => s.Ultax) != 1 ||
            !BaselineMatches(current)) return null;
        var target = current.Single(s => s.Ultax);
        return target.Test || !target.Available || (target.Flags & 1) != 0 ||
            original.Any(s => SamePath(s.Path, target.Path) || s.Overlaps(target)) ? null : target;
    }

    internal (int X, int Y)? ReturnPoint(Display[] current, int x, int y)
    {
        if (Target(current) is not { } target || !target.Contains(x, y)) return null;
        var primary = original.Single(s => (s.Flags & 1) != 0);
        return (primary.X + primary.Width / 2, primary.Y + primary.Height / 2);
    }

    internal bool Attached => pending is { IsCompletedSuccessfully: true } &&
        !pending.Result.IsInvalid && !pending.Result.IsClosed;

    internal Display? OwnedTarget(Display[] current) =>
        Attached && confirmed is { } target && Target(current) == target ? target : null;

    // Windows can publish a transient cloned source and reuse HMONITOR values.
    internal Display? Observe(Display[] current)
    {
        var last = previous;
        previous = Target(current);
        return confirmed = previous == last ? previous : null;
    }

    internal async Task<Display> WaitForTarget(Func<Display[]> inventory, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(350, ct).ConfigureAwait(false);
            Display[] displays;
            try { displays = inventory(); }
            catch (IOException) { previous = confirmed = null; continue; }
            ct.ThrowIfCancellationRequested();
            if (Observe(displays) is { } result) return result;
        }
    }

    internal async Task WaitForRecovery(Func<Display[]> inventory, CancellationToken ct)
    {
        int matches = 0;
        while (matches < 2)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            try { matches = Restored(inventory()) ? matches + 1 : 0; }
            catch (IOException) { matches = 0; }
            ct.ThrowIfCancellationRequested();
        }
    }

    internal Task Detached { get; private set; } = Task.CompletedTask;

    internal async Task Attach(Task<SafeFileHandle> request, CancellationToken ct)
    {
        previous = confirmed = null;
        pending = request;
        var handle = await pending.WaitAsync(ct).ConfigureAwait(false);
        if (handle.IsInvalid) throw new VideoFailure("Драйвер недоступен или экран уже занят.");
    }

    internal void Detach()
    {
        if (pending == null) return;
        Detached = Close(pending);
        pending = null;
        previous = confirmed = null;

        static async Task Close(Task<SafeFileHandle> request)
        {
            try { (await request.ConfigureAwait(false)).Dispose(); }
            // The caller of Attach reports errors. A failed request owns no monitor.
            catch (Exception e) when (e is OperationCanceledException or DllNotFoundException or EntryPointNotFoundException) { }
        }
    }
}
