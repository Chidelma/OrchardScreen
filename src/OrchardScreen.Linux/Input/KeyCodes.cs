using Avalonia.Input;

namespace OrchardScreen.Linux;

/// <summary>Maps Avalonia's physical keys, which name a key's position whatever the keyboard layout, to the
/// set 1 scan codes (bit 8 for an E0 prefix) that the shared keyboard state uses on every platform.</summary>
internal static class KeyCodes
{
    private static readonly Dictionary<PhysicalKey, int> Codes = Build();

    public static int Set1(PhysicalKey key) => Codes.GetValueOrDefault(key);

    private static Dictionary<PhysicalKey, int> Build()
    {
        var codes = new Dictionary<PhysicalKey, int>
        {
            [PhysicalKey.Escape] = 0x01,
            [PhysicalKey.Minus] = 0x0c, [PhysicalKey.Equal] = 0x0d, [PhysicalKey.Backspace] = 0x0e, [PhysicalKey.Tab] = 0x0f,
            [PhysicalKey.BracketLeft] = 0x1a, [PhysicalKey.BracketRight] = 0x1b, [PhysicalKey.Enter] = 0x1c,
            [PhysicalKey.ControlLeft] = 0x1d, [PhysicalKey.Semicolon] = 0x27, [PhysicalKey.Quote] = 0x28,
            [PhysicalKey.Backquote] = 0x29, [PhysicalKey.ShiftLeft] = 0x2a, [PhysicalKey.Backslash] = 0x2b,
            [PhysicalKey.Comma] = 0x33, [PhysicalKey.Period] = 0x34, [PhysicalKey.Slash] = 0x35,
            [PhysicalKey.ShiftRight] = 0x36, [PhysicalKey.NumPadMultiply] = 0x37, [PhysicalKey.AltLeft] = 0x38,
            [PhysicalKey.Space] = 0x39, [PhysicalKey.CapsLock] = 0x3a, [PhysicalKey.NumLock] = 0x45,
            [PhysicalKey.ScrollLock] = 0x46, [PhysicalKey.NumPad7] = 0x47, [PhysicalKey.NumPad8] = 0x48,
            [PhysicalKey.NumPad9] = 0x49, [PhysicalKey.NumPadSubtract] = 0x4a, [PhysicalKey.NumPad4] = 0x4b,
            [PhysicalKey.NumPad5] = 0x4c, [PhysicalKey.NumPad6] = 0x4d, [PhysicalKey.NumPadAdd] = 0x4e,
            [PhysicalKey.NumPad1] = 0x4f, [PhysicalKey.NumPad2] = 0x50, [PhysicalKey.NumPad3] = 0x51,
            [PhysicalKey.NumPad0] = 0x52, [PhysicalKey.NumPadDecimal] = 0x53, [PhysicalKey.IntlBackslash] = 0x56,
            [PhysicalKey.F11] = 0x57, [PhysicalKey.F12] = 0x58, [PhysicalKey.F24] = 0x76,
            [PhysicalKey.NumPadEnter] = 0x11c, [PhysicalKey.ControlRight] = 0x11d, [PhysicalKey.NumPadDivide] = 0x135,
            [PhysicalKey.PrintScreen] = 0x137, [PhysicalKey.AltRight] = 0x138, [PhysicalKey.Pause] = 0x145,
            [PhysicalKey.Home] = 0x147, [PhysicalKey.ArrowUp] = 0x148, [PhysicalKey.PageUp] = 0x149,
            [PhysicalKey.ArrowLeft] = 0x14b, [PhysicalKey.ArrowRight] = 0x14d, [PhysicalKey.End] = 0x14f,
            [PhysicalKey.ArrowDown] = 0x150, [PhysicalKey.PageDown] = 0x151, [PhysicalKey.Insert] = 0x152,
            [PhysicalKey.Delete] = 0x153, [PhysicalKey.MetaLeft] = 0x15b, [PhysicalKey.MetaRight] = 0x15c,
            [PhysicalKey.ContextMenu] = 0x15d,
        };
        Row(codes, 0x02, PhysicalKey.Digit1, PhysicalKey.Digit2, PhysicalKey.Digit3, PhysicalKey.Digit4, PhysicalKey.Digit5,
            PhysicalKey.Digit6, PhysicalKey.Digit7, PhysicalKey.Digit8, PhysicalKey.Digit9, PhysicalKey.Digit0);
        Row(codes, 0x10, PhysicalKey.Q, PhysicalKey.W, PhysicalKey.E, PhysicalKey.R, PhysicalKey.T, PhysicalKey.Y,
            PhysicalKey.U, PhysicalKey.I, PhysicalKey.O, PhysicalKey.P);
        Row(codes, 0x1e, PhysicalKey.A, PhysicalKey.S, PhysicalKey.D, PhysicalKey.F, PhysicalKey.G, PhysicalKey.H,
            PhysicalKey.J, PhysicalKey.K, PhysicalKey.L);
        Row(codes, 0x2c, PhysicalKey.Z, PhysicalKey.X, PhysicalKey.C, PhysicalKey.V, PhysicalKey.B, PhysicalKey.N, PhysicalKey.M);
        Row(codes, 0x3b, PhysicalKey.F1, PhysicalKey.F2, PhysicalKey.F3, PhysicalKey.F4, PhysicalKey.F5,
            PhysicalKey.F6, PhysicalKey.F7, PhysicalKey.F8, PhysicalKey.F9, PhysicalKey.F10);
        Row(codes, 0x64, PhysicalKey.F13, PhysicalKey.F14, PhysicalKey.F15, PhysicalKey.F16, PhysicalKey.F17, PhysicalKey.F18,
            PhysicalKey.F19, PhysicalKey.F20, PhysicalKey.F21, PhysicalKey.F22, PhysicalKey.F23);
        return codes;
    }

    private static void Row(Dictionary<PhysicalKey, int> codes, int first, params PhysicalKey[] keys)
    {
        foreach (var key in keys) codes[key] = first++;
    }
}
