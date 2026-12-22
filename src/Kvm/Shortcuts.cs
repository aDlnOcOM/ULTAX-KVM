using System.Windows.Input;

namespace Ultax;

// Modifiers use the Win32 MOD_ALT, MOD_CONTROL and MOD_SHIFT flags.
// Left/Right constrain a modifier only for the foreground return action.
internal readonly record struct ShortcutKey(int Vk, int Modifiers = 0, int Left = 0, int Right = 0)
{
    internal static ShortcutKey Function(int mask, int number) => new(111 + number, mask);
    internal bool IsValid(bool global) =>
        Modifiers is >= 0 and <= 7 && (Left & ~Modifiers) == 0 && (Right & ~Modifiers) == 0 &&
        (!global || (Left | Right) == 0 && Vk != 123) &&
        !(Vk == 46 && (Modifiers & 3) == 3) &&
        Vk is 8 or 9 or 13 or 19 or 20 or 27 or >= 32 and <= 40 or 45 or 46 or
            >= 48 and <= 57 or >= 65 and <= 90 or >= 96 and <= 135 or >= 186 and <= 192 or
            >= 219 and <= 222 or 226;

    internal static ShortcutKey Capture(int vk, bool sided, int left, int right)
    {
        // Windows reports a synthetic left Control for AltGr on some layouts.
        if ((right & 1) != 0) left &= ~2;
        return new(vk, left | right, sided ? left : 0, sided ? right : 0);
    }

    internal static ShortcutKey Current(int vk, bool sided)
    {
        static int Held(int alt, int ctrl, int shift) =>
            (PointerRelay.GetAsyncKeyState(alt) < 0 ? 1 : 0) |
            (PointerRelay.GetAsyncKeyState(ctrl) < 0 ? 2 : 0) |
            (PointerRelay.GetAsyncKeyState(shift) < 0 ? 4 : 0);
        return Capture(vk, sided, Held(164,162,160), Held(165,163,161));
    }

    internal bool Matches(ShortcutKey key) => Vk == key.Vk && Modifiers == key.Modifiers &&
        (Left & key.Left) == Left && (Right & key.Right) == Right &&
        ((key.Left ^ Left) & Right) == 0 && ((key.Right ^ Right) & Left) == 0;
    internal bool SameChord(ShortcutKey key) => key.Vk == Vk && key.Modifiers == Modifiers;

    private string KeyName => Vk switch
    {
        8 => "Backspace", 9 => "Tab", 13 => "Enter", 19 => "Pause", 20 => "Caps Lock", 27 => "Esc",
        32 => "Space", 33 => "PgUp", 34 => "PgDn", 35 => "End", 36 => "Home",
        45 => "Ins", 46 => "Del", >= 48 and <= 57 or >= 65 and <= 90 => ((char)Vk).ToString(),
        >= 96 and <= 105 => "Num " + (Vk - 96),
        >= 112 and <= 135 => "F" + (Vk - 111),
        186 => ";", 187 => "=", 188 => ",", 189 => "-", 190 => ".", 191 => "/", 192 => "\x60",
        219 => "[", 220 => "\\", 221 => "]", 222 => "'",
        _ => KeyInterop.KeyFromVirtualKey(Vk).ToString()
    };

    internal string Label
    {
        get
        {
            var parts = new List<string>();
            foreach (var (mask, name) in new[] { (2,"Ctrl"), (1,"Alt"), (4,"Shift") })
            {
                if ((Left & mask) != 0) parts.Add("L" + name);
                if ((Right & mask) != 0) parts.Add("R" + name);
                if ((Modifiers & mask) != 0 && ((Left | Right) & mask) == 0) parts.Add(name);
            }
            parts.Add(KeyName);
            return string.Join(" + ", parts);
        }
    }
}

internal sealed record KeyBindings(ShortcutKey Input, ShortcutKey Return, ShortcutKey Show)
{
    internal static KeyBindings Default { get; } = Legacy(3, 8, 0);
    internal static KeyBindings Legacy(int mask, int key, int mode) => new(
        ShortcutKey.Function(mask, key), new(27, 3), ShortcutKey.Function(mask, Settings.ResolveModeKey(key, mode)));
    internal bool Distinct => !Input.SameChord(Return) && !Input.SameChord(Show) && !Show.SameChord(Return);
    internal bool Valid => Distinct && Input.IsValid(true) && Return.IsValid(false) && Show.IsValid(true);
}
