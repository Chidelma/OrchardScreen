using System.Runtime.InteropServices;
using OrchardScreen.Desktop.Input;

namespace OrchardScreen.Linux;

/// <summary>The character the active X keyboard layout types for a key, as Windows' ToUnicodeEx gives it there:
/// only Shift and Caps Lock apply, and dead or unmapped keys fall back to the US layout. Evdev codes, and so X
/// keycodes minus 8, equal set 1 scan codes for every character key. Caps Lock comes from the X server too, since
/// it may have been turned on in another app. Without an X display or libxkbcommon (a Wayland-only session, say),
/// every key uses the US layout.</summary>
internal static partial class LinuxKeyboard
{
    private const uint UseCoreKeyboard = 0x0100;
    private const byte LockMask = 1 << 1;
    // XkbStateRec from XKBstr.h: group, locked_group, base_group (u16), latched_group (u16), mods, base_mods,
    // latched_mods, locked_mods, ...
    private const int GroupOffset = 0, LockedModsOffset = 9;
    private static readonly Lock gate = new();
    private static nint display;
    private static bool unavailable;

    public static uint Character(int code, bool shift, bool capsLock)
    {
        if ((uint)code >= 0x80) return PhysicalKeys.UsCharacter(code, shift, capsLock);
        lock (gate)
        {
            if (!Open()) return PhysicalKeys.UsCharacter(code, shift, capsLock);
            try
            {
                var state = new byte[32];
                int group = 0;
                if (XkbGetState(display, UseCoreKeyboard, state) == 0)
                {
                    group = state[GroupOffset];
                    capsLock = (state[LockedModsOffset] & LockMask) != 0;
                }
                byte keycode = (byte)(code + 8);
                return Choose(level => (ulong)XkbKeycodeToKeysym(display, keycode, group, level), ToUtf32, shift, capsLock)
                    ?? PhysicalKeys.UsCharacter(code, shift, capsLock);
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                unavailable = true;
                return PhysicalKeys.UsCharacter(code, shift, capsLock);
            }
        }
    }

    /// <summary>The keysym to send, or null for the US fallback. <paramref name="lookup"/> gives the layout's X keysym
    /// at a shift level, <paramref name="toUtf32"/> its character (0 for none).</summary>
    internal static uint? Choose(Func<int, ulong> lookup, Func<ulong, uint> toUtf32, bool shift, bool capsLock)
    {
        uint plain = toUtf32(lookup(0)), shifted = toUtf32(lookup(1));
        // Caps Lock affects letters only, and Shift inverts it, as on Windows.
        bool letter = plain != 0 && shifted != 0 && plain != shifted &&
            char.IsLetter(char.ConvertFromUtf32((int)plain), 0) && char.IsLetter(char.ConvertFromUtf32((int)shifted), 0);
        uint typed = (letter ? shift ^ capsLock : shift) ? shifted : plain;
        return typed is 0 || typed < 0x20 || typed is >= 0x7f and < 0xa0 ? null : PhysicalKeys.Keysym((int)typed);
    }

    private static uint ToUtf32(ulong keysym) => keysym is 0 or > uint.MaxValue ? 0 : xkb_keysym_to_utf32((uint)keysym);

    private static bool Open()
    {
        // libxkbcommon can be missing with X itself working; don't retry it on every key.
        if (unavailable) return false;
        if (display != 0) return true;
        try { display = XOpenDisplay(0); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
        unavailable = display == 0;
        return !unavailable;
    }

    [LibraryImport("libX11.so.6")]
    private static partial nint XOpenDisplay(nint name);

    [LibraryImport("libX11.so.6")]
    private static partial int XkbGetState(nint display, uint deviceSpec, [Out] byte[] state);

    [LibraryImport("libX11.so.6")]
    private static partial nuint XkbKeycodeToKeysym(nint display, byte keycode, int group, int level);

    [LibraryImport("libxkbcommon.so.0")]
    private static partial uint xkb_keysym_to_utf32(uint keysym);
}
