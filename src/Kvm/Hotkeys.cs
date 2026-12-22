namespace Ultax;

// Own the two local WM_HOTKEY registrations together. Reserve changed chords
// before releasing the old ones, so a conflict cannot lose the return key.
internal sealed class Hotkeys(Func<int, uint, uint, bool> register, Action<int> unregister)
{
    private int sequence;
    private readonly record struct Key(int Id, int Mask, int Function);
    private Key input, mode;

    internal bool HasInput => input.Id != 0;
    internal bool IsInput(nint id) => HasInput && id == input.Id;
    internal bool IsMode(nint id) => mode.Id != 0 && id == mode.Id;

    private Key Reserve(int mask, int function)
    {
        if (function == 0) return default;
        if (input.Mask == mask && input.Function == function) return input;
        if (mode.Mask == mask && mode.Function == function) return mode;
        // A queued message from an earlier registration must not start a new show.
        sequence = sequence % 0xbfff + 1;
        return register(sequence, (uint)(0x4000 | mask), (uint)(111 + function))
            ? new Key(sequence, mask, function) : default;
    }

    private void Release(Key old, Key first = default, Key second = default)
    {
        if (old.Id != 0 && old != first && old != second) unregister(old.Id);
    }

    internal bool TrySet(int mask, int key, int show)
    {
        if (mask is not (3 or 5 or 6) || key == show || key is < 6 or > 10 ||
            show != 0 && show is < 6 or > 10) return false;
        var first = Reserve(mask, key);
        if (first.Id == 0) return false;
        var second = Reserve(mask, show);
        if (show != 0 && second.Id == 0)
        {
            Release(first, input, mode);
            return false;
        }
        Release(input, first, second);
        Release(mode, first, second);
        (input, mode) = (first, second);
        return true;
    }

    internal void ClearMode()
    {
        Release(mode);
        mode = default;
    }

    internal void Clear()
    {
        ClearMode();
        Release(input);
        input = default;
    }
}
