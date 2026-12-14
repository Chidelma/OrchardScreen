namespace OrchardScreen.Desktop.Input;

public enum ModifierLayout { Positional, Labels }
public enum LocalCommand { ToggleFullScreen, ShowMenu, ReleaseInput, ToggleDesktopPointer }

[Flags]
internal enum ModifierMask { None = 0, Ctrl = 1, Alt = 2, Shift = 4, Win = 8 }

/// <summary>The keysym for a character key, given Shift and the client's Caps Lock state.</summary>
internal delegate uint CharacterMap(int code, bool shift, bool capsLock);

// Set 1 make codes, with bit 8 for an E0 prefix.
// Live Mac: for a character keysym the server picks the key and derives Shift and Option
// from the character, overriding held Shift/Option; Ctrl and Command are kept. Shift+1 must
// therefore send '!'. Non-character keys keep every modifier. The server ignores Caps Lock.
internal static class PhysicalKeys
{
    public const int LCtrl = 0x1d, RCtrl = 0x11d, LAlt = 0x38, RAlt = 0x138,
        LWin = 0x15b, RWin = 0x15c, LShift = 0x2a, RShift = 0x36, CapsLock = 0x3a;
    // Live Mac: Meta = Option; Alt and Super both = Command.
    private const uint OptionL = 0xffe7, OptionR = 0xffe8, CommandL = 0xffeb, CommandR = 0xffec;
    internal static bool IsCommand(uint symbol) => symbol is CommandL or CommandR;
    private static readonly Dictionary<int, (ModifierMask Mask, uint Positional, uint Labels)> Modifiers = new()
    {
        [LCtrl] = (ModifierMask.Ctrl, 0xffe3, 0xffe3), [RCtrl] = (ModifierMask.Ctrl, 0xffe4, 0xffe4),
        [LShift] = (ModifierMask.Shift, 0xffe1, 0xffe1), [RShift] = (ModifierMask.Shift, 0xffe2, 0xffe2),
        [LAlt] = (ModifierMask.Alt, CommandL, OptionL), [RAlt] = (ModifierMask.Alt, CommandR, OptionR),
        [LWin] = (ModifierMask.Win, OptionL, CommandL), [RWin] = (ModifierMask.Win, OptionR, CommandR)
    };

    public static bool IsModifier(int code) => Modifiers.ContainsKey(code);
    public static ModifierMask ModifierOf(int code) => Modifiers.TryGetValue(code, out var modifier) ? modifier.Mask : ModifierMask.None;

    /// <summary>Ctrl or Command under this layout: the key is a shortcut, so Caps Lock must not add Shift.</summary>
    public static bool IsShortcutModifier(int code, ModifierLayout layout) =>
        Lookup(code, layout) is 0xffe3 or 0xffe4 or CommandL or CommandR;

    private const string Unshifted = "1234567890-=qwertyuiop[]asdfghjkl;'`\\zxcvbnm,./<";
    private const string Shifted = "!@#$%^&*()_+QWERTYUIOP{}ASDFGHJKL:\"~|ZXCVBNM<>?>";
    private static readonly uint[] Keys = Build();

    private static uint[] Build()
    {
        var keys = new uint[512];
        void Row(int start, string row)
        {
            foreach (char c in row) keys[start++] = c;
        }
        Row(0x02, "1234567890-=");
        Row(0x10, "qwertyuiop[]");
        Row(0x1e, "asdfghjkl;'\u0060");
        Row(0x2b, "\\zxcvbnm,./");
        keys[0x01] = 0xff1b; keys[0x0e] = 0xff08; keys[0x0f] = 0xff09;
        keys[0x1c] = 0xff0d; keys[0x39] = ' ';
        for (int i = 0; i < 10; i++) keys[0x3b + i] = (uint)(0xffbe + i);
        keys[0x57] = 0xffc8; keys[0x58] = 0xffc9;
        for (int i = 0; i < 11; i++) keys[0x64 + i] = (uint)(0xffca + i); // F13–F23
        keys[0x76] = 0xffd5;
        keys[0x45] = 0xff7f; keys[0x46] = 0xff14; keys[0x56] = '<';
        keys[0x37] = 0xffaa; keys[0x4a] = 0xffad; keys[0x4e] = 0xffab;
        keys[0x47] = 0xffb7; keys[0x48] = 0xffb8; keys[0x49] = 0xffb9;
        keys[0x4b] = 0xffb4; keys[0x4c] = 0xffb5; keys[0x4d] = 0xffb6;
        keys[0x4f] = 0xffb1; keys[0x50] = 0xffb2; keys[0x51] = 0xffb3;
        keys[0x52] = 0xffb0; keys[0x53] = 0xffae;
        keys[0x11c] = 0xff8d; keys[0x135] = 0xffaf; // PrintScreen stays with Windows.
        keys[0x145] = 0xff13; keys[0x15d] = 0xff67;
        keys[0x147] = 0xff50; keys[0x148] = 0xff52; keys[0x149] = 0xff55;
        keys[0x14b] = 0xff51; keys[0x14d] = 0xff53; keys[0x14f] = 0xff57;
        keys[0x150] = 0xff54; keys[0x151] = 0xff56; keys[0x152] = 0xff63;
        keys[0x153] = 0xffff;
        return keys;
    }

    public static uint Lookup(int code, ModifierLayout layout) =>
        Modifiers.TryGetValue(code, out var m) ? (layout == ModifierLayout.Positional ? m.Positional : m.Labels) :
        code == CapsLock ? 0xffe5 : (uint)code < Keys.Length ? Keys[code] : 0;

    /// <summary>A key in the US printable rows, whose keysym depends on Shift and Caps Lock.</summary>
    public static bool IsCharacter(int code) => (uint)code < Keys.Length && Keys[code] is > ' ' and < 0x7f;

    /// <summary>US layout. Caps Lock affects letters only, and Shift inverts it as on Windows.</summary>
    public static uint UsCharacter(int code, bool shift, bool capsLock)
    {
        uint plain = Keys[code];
        int i = Unshifted.IndexOf((char)plain);
        if (plain is >= 'a' and <= 'z') shift ^= capsLock;
        return shift && i >= 0 ? Shifted[i] : plain;
    }

    /// <summary>X11 keysym for a typed character: Latin-1 directly, others in the Unicode range.</summary>
    public static uint Keysym(int codePoint) => codePoint is >= 0x20 and <= 0x7e or >= 0xa0 and <= 0xff ?
        (uint)codePoint : 0x01000000u | (uint)codePoint;
}

// Owned by the UI thread. A reset retires physical keys until key-up, so a
// repeat cannot resurrect a released modifier or repeat a local command.
internal sealed class KeyboardState(CharacterMap? characters = null)
{
    private readonly CharacterMap characters = characters ?? PhysicalKeys.UsCharacter;
    /// <summary>The client's Caps Lock. Caps Lock itself is never sent; it changes letter keysyms.</summary>
    public bool CapsLock { get; set; }
    public bool IsPaste(uint symbol, bool down) => down && symbol is 'v' or 'V' && sent.Values.Any(PhysicalKeys.IsCommand);
    /// <summary>Restart the one-shot timer on each new prefix key, or stop it when the prefix clears.</summary>
    public event Action<bool>? PrefixTimerChanged;

    private readonly HashSet<int> held = [];
    private readonly OrderedDictionary<int, uint> sent = [];

    private readonly List<(int Code, uint Symbol)> prefix = [];

    public LocalCommand? Change(int code, bool down, ModifierLayout layout, Action<uint, bool> send,
        bool pointerHeld = false)
    {
        if (!down)
        {
            held.Remove(code);
            if (code == PhysicalKeys.CapsLock) return null;
            if (prefix.Exists(k => k.Code == code)) FlushModifiers(send);
            if (sent.Remove(code, out uint key)) send(key, false);
            return null;
        }
        if (!held.Add(code))
        {
            // Live Mac repeats on repeated key-downs and never repeats a held key by itself.
            if (PhysicalKeys.IsModifier(code) || !sent.TryGetValue(code, out uint repeat)) return null;
            uint now = Symbol(code, layout);
            if (now != repeat)
            {
                // Shift changed during the repeat: 1 held after Shift+1 types 1 again.
                send(repeat, false);
                sent.Remove(code);
                sent.Add(code, now);
                repeat = now;
            }
            send(repeat, true);
            return null;
        }
        if (code == PhysicalKeys.CapsLock)
        {
            CapsLock = !CapsLock;
            return null;
        }
        LocalCommand? command = code switch
        {
            0x21 => LocalCommand.ToggleFullScreen, 0x32 => LocalCommand.ShowMenu,
            0x22 => LocalCommand.ReleaseInput, 0x19 => LocalCommand.ToggleDesktopPointer, _ => null
        };
        if (command.HasValue && HeldModifiers() == LocalModifiers)
        {
            Release(send);
            return command;
        }
        uint symbol = Symbol(code, layout);
        if (symbol == 0) return null;
        // Hold an ambiguous shortcut prefix until a remote key, pointer event,
        // or modifier tap resolves it. Modifiers during a drag go out immediately.
        if (!pointerHeld && sent.Count == 0 && (PhysicalKeys.ModifierOf(code) & LocalModifiers) != 0)
        {
            prefix.Add((code, symbol));
            PrefixTimerChanged?.Invoke(true);
        }
        else
        {
            FlushModifiers(send);
            sent[code] = symbol;
            send(symbol, true);
        }
        return null;
    }

    private const ModifierMask LocalModifiers = ModifierMask.Ctrl | ModifierMask.Alt | ModifierMask.Shift;

    private ModifierMask HeldModifiers()
    {
        ModifierMask modifiers = ModifierMask.None;
        foreach (int code in held) modifiers |= PhysicalKeys.ModifierOf(code);
        return modifiers;
    }

    private uint Symbol(int code, ModifierLayout layout)
    {
        if (!PhysicalKeys.IsCharacter(code)) return PhysicalKeys.Lookup(code, layout);
        bool shift = held.Contains(PhysicalKeys.LShift) || held.Contains(PhysicalKeys.RShift);
        // With Caps Lock on, Cmd+Z must stay Cmd+Z: the Mac would turn 'Z' into Cmd+Shift+Z.
        bool shortcut = held.Any(c => PhysicalKeys.IsShortcutModifier(c, layout));
        return characters(code, shift, CapsLock && !shortcut);
    }

    public void FlushModifiers(Action<uint, bool> send)
    {
        foreach (var (code, symbol) in prefix)
        {
            sent[code] = symbol;
            send(symbol, true);
        }
        ClearPrefix();
    }

    private void ClearPrefix()
    {
        if (prefix.Count == 0) return;
        prefix.Clear();
        PrefixTimerChanged?.Invoke(false);
    }

    public void Release(Action<uint, bool> send)
    {
        ClearPrefix();
        for (int i = sent.Count - 1; i >= 0; i--) send(sent.GetAt(i).Value, false);
        sent.Clear();
    }

    public void Blur(Action<uint, bool> send)
    {
        Release(send);
        held.Clear();
    }
}
