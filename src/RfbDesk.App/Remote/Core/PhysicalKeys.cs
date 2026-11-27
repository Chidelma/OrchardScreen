namespace RfbDesk.App.Remote;

// Set 1 make codes, with bit 8 for an E0 prefix. X11 keysyms refer to the
// unshifted US key. macOS applies its input source and the separate modifiers.
internal static class PhysicalKeys
{
    public const int LCtrl = 0x1d, RCtrl = 0x11d, LAlt = 0x38, RAlt = 0x138,
        LWin = 0x15b, RWin = 0x15c, LShift = 0x2a, RShift = 0x36;
    // Option = Alt, Command = Super. Keep the Mac interpretation isolated.
    private static readonly Dictionary<int, (uint Positional, uint Labels)> Modifiers = new()
    {
        [LCtrl] = (0xffe3, 0xffe3), [RCtrl] = (0xffe4, 0xffe4),
        [LShift] = (0xffe1, 0xffe1), [RShift] = (0xffe2, 0xffe2),
        [LAlt] = (0xffeb, 0xffe9), [RAlt] = (0xffec, 0xffea),
        [LWin] = (0xffe9, 0xffeb), [RWin] = (0xffea, 0xffec)
    };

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
        keys[0x1c] = 0xff0d; keys[0x39] = ' '; keys[0x3a] = 0xffe5;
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
        keys[0x11c] = 0xff8d; keys[0x135] = 0xffaf; keys[0x137] = 0xff61;
        keys[0x145] = 0xff13; keys[0x15d] = 0xff67;
        keys[0x147] = 0xff50; keys[0x148] = 0xff52; keys[0x149] = 0xff55;
        keys[0x14b] = 0xff51; keys[0x14d] = 0xff53; keys[0x14f] = 0xff57;
        keys[0x150] = 0xff54; keys[0x151] = 0xff56; keys[0x152] = 0xff63;
        keys[0x153] = 0xffff;
        return keys;
    }

    public static uint Lookup(int code, ModifierLayout layout) =>
        Modifiers.TryGetValue(code, out var m) ? (layout == ModifierLayout.Positional ? m.Positional : m.Labels) :
        (uint)code < Keys.Length ? Keys[code] : 0;
}

// Owned by the UI thread. A reset retires physical keys until key-up, so a
// repeat cannot resurrect a released modifier or repeat a local command.
internal sealed class KeyboardState
{
    private readonly HashSet<int> held = [];
    private readonly Dictionary<int, uint> sent = [];

    private readonly List<(int Code, uint Symbol)> prefix = [];

    public LocalCommand? Change(int code, bool down, ModifierLayout layout, Action<uint, bool> send,
        bool pointerHeld = false)
    {
        if (!down)
        {
            held.Remove(code);
            if (prefix.Exists(k => k.Code == code)) FlushModifiers(send);
            if (sent.Remove(code, out uint key)) send(key, false);
            return null;
        }
        if (!held.Add(code))
        {
            if (sent.TryGetValue(code, out uint repeat)) send(repeat, true);
            return null;
        }
        if ((held.Contains(PhysicalKeys.LCtrl) || held.Contains(PhysicalKeys.RCtrl)) &&
            (held.Contains(PhysicalKeys.LAlt) || held.Contains(PhysicalKeys.RAlt)) &&
            (held.Contains(PhysicalKeys.LShift) || held.Contains(PhysicalKeys.RShift)))
        {
            LocalCommand? command = code switch
            {
                0x21 => LocalCommand.ToggleFullScreen, 0x32 => LocalCommand.ShowMenu,
                0x22 => LocalCommand.ReleaseInput, _ => null
            };
            if (command.HasValue)
            {
                Release(send);
                return command;
            }
        }
        uint symbol = PhysicalKeys.Lookup(code, layout);
        if (symbol == 0) return null;
        // Hold an ambiguous shortcut prefix until a remote key, pointer event,
        // or modifier tap resolves it. Modifiers during a drag go out immediately.
        if (!pointerHeld && sent.Count == 0 && code is PhysicalKeys.LCtrl or PhysicalKeys.RCtrl or
            PhysicalKeys.LAlt or PhysicalKeys.RAlt or PhysicalKeys.LShift or PhysicalKeys.RShift)
            prefix.Add((code, symbol));
        else
        {
            FlushModifiers(send);
            sent[code] = symbol;
            send(symbol, true);
        }
        return null;
    }

    public void FlushModifiers(Action<uint, bool> send)
    {
        foreach (var (code, symbol) in prefix)
        {
            sent[code] = symbol;
            send(symbol, true);
        }
        prefix.Clear();
    }

    public void Release(Action<uint, bool> send)
    {
        prefix.Clear();
        foreach (var key in sent.Values.Reverse()) send(key, false);
        sent.Clear();
    }

    public void Blur(Action<uint, bool> send)
    {
        Release(send);
        held.Clear();
    }
}
