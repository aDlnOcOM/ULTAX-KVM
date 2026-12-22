namespace Ultax;

// Own the two local WM_HOTKEY registrations together. Reserve changed chords
// before releasing the old ones, so a conflict cannot lose the return key.
internal sealed class Hotkeys(Func<int, uint, uint, bool> register, Action<int> unregister)
{
    private int sequence;
    private readonly record struct Key(int Id, ShortcutKey Shortcut);
    private Key input, mode;

    internal bool HasInput => input.Id != 0;
    internal bool IsInput(nint id) => HasInput && id == input.Id;
    internal bool IsMode(nint id) => mode.Id != 0 && id == mode.Id;

    private Key Reserve(ShortcutKey chord)
    {
        if (chord == default) return default;
        if (input.Shortcut == chord) return input;
        if (mode.Shortcut == chord) return mode;
        // A queued message from an earlier registration must not start a new show.
        sequence = sequence % 0xbfff + 1;
        return register(sequence, (uint)(0x4000 | chord.Modifiers), (uint)chord.Vk)
            ? new Key(sequence, chord) : default;
    }

    private void Release(Key old, Key first = default, Key second = default)
    {
        if (old.Id != 0 && old != first && old != second) unregister(old.Id);
    }

    internal bool TrySet(ShortcutKey key, ShortcutKey show = default)
    {
        if (!key.IsValid(true) || show != default && (!show.IsValid(true) || key.SameChord(show))) return false;
        var first = Reserve(key);
        if (first.Id == 0) return false;
        var second = Reserve(show);
        if (show != default && second.Id == 0)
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
