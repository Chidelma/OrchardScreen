namespace OrchardScreen.Desktop.Input;

internal enum KeyDestination { Remote, Windows, Both, StartWindowsSwitcher }

// Tracks which Alt presses reached Windows so that their releases follow the same route.
internal sealed class WindowsKeyRouting
{
    private readonly HashSet<int> nativeAlt = [];
    private bool switching;

    public void Reset(bool leftAltDown = false, bool rightAltDown = false)
    {
        switching = false;
        nativeAlt.Clear();
        if (leftAltDown) nativeAlt.Add(PhysicalKeys.LAlt);
        if (rightAltDown) nativeAlt.Add(PhysicalKeys.RAlt);
    }

    public KeyDestination Route(int code, bool down, bool altDown, bool captureSystemKeys)
    {
        if (code == 0x0f && down && !switching && !captureSystemKeys && altDown)
        {
            switching = true;
            return KeyDestination.StartWindowsSwitcher;
        }
        if (switching)
        {
            if (code is PhysicalKeys.LAlt or PhysicalKeys.RAlt)
            {
                if (down) nativeAlt.Add(code);
                else
                {
                    nativeAlt.Remove(code);
                    switching = nativeAlt.Count != 0;
                }
            }
            return KeyDestination.Windows;
        }
        if (PhysicalKeys.Lookup(code, ModifierLayout.Positional) == 0) return KeyDestination.Windows;
        if (code == PhysicalKeys.CapsLock) return KeyDestination.Both;
        if (code is PhysicalKeys.LAlt or PhysicalKeys.RAlt)
        {
            if (down && !captureSystemKeys) nativeAlt.Add(code);
            if (down ? nativeAlt.Contains(code) : nativeAlt.Remove(code)) return KeyDestination.Both;
        }
        return KeyDestination.Remote;
    }
}
