namespace Nexus.Service.Peripherals.Keeb;

/// <summary>KEYBDINPUT fields for a WindowsInputter.ParseKey code; OS-independent so its tests run on every host.</summary>
internal static class WindowsKeyEvent
{
    internal const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    internal const uint KEYEVENTF_KEYUP = 0x0002;
    /// <summary>Above the 8-bit VK range: marks a key (keypad Divide, keypad Enter, Num Lock) that SendInput needs flagged extended.</summary>
    internal const ushort ExtendedKeyBit = 0x100;
    internal const ushort VK_RWIN = 0x5C;
    internal const ushort VK_RCONTROL = 0xA3;
    internal const ushort VK_RMENU = 0xA5;

    internal static (ushort Vk, ushort Scan, uint Flags) Fields(ushort key, bool down)
    {
        // The right-hand Ctrl, Alt and Win are extended keys; without the flag Windows maps them to the left-hand keys.
        var extended = key is VK_RCONTROL or VK_RMENU or VK_RWIN || (key & ExtendedKeyBit) != 0 ? KEYEVENTF_EXTENDEDKEY : 0u;
        return ((ushort)(key & 0xFF), KeypadScanCode(key), extended | (down ? 0u : KEYEVENTF_KEYUP));
    }

    // Scan 1 make codes from learn.microsoft.com/windows/win32/inputdev/about-keyboard-input (Scan Codes table); the E0 prefix is the ExtendedKeyBit.
    /// <summary>Scan code a real keypad key carries in WM_KEYDOWN's lParam (0 for every other key); without it apps see scan 0, which no keyboard sends.</summary>
    internal static ushort KeypadScanCode(ushort key) => key switch
    {
        0x60 => 0x52, // VK_NUMPAD0
        0x61 => 0x4F,
        0x62 => 0x50,
        0x63 => 0x51,
        0x64 => 0x4B,
        0x65 => 0x4C,
        0x66 => 0x4D,
        0x67 => 0x47,
        0x68 => 0x48,
        0x69 => 0x49, // VK_NUMPAD9
        0x6A => 0x37, // VK_MULTIPLY
        0x6B => 0x4E, // VK_ADD
        0x6D => 0x4A, // VK_SUBTRACT
        0x6E => 0x53, // VK_DECIMAL
        0x6F | ExtendedKeyBit => 0x35, // VK_DIVIDE
        0x0D | ExtendedKeyBit => 0x1C, // keypad Enter
        0x90 | ExtendedKeyBit => 0x45, // VK_NUMLOCK; kept extended because SendInput toggles Num Lock reliably only with the flag
        _ => 0,
    };
}
