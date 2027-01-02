using System;

namespace Nexus.Service.Peripherals.Keeb;

/// <summary>KEYBDINPUT fields for a WindowsInputter.ParseKey code; OS-independent so its tests run on every host.</summary>
internal static class WindowsKeyEvent
{
    internal const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    internal const uint KEYEVENTF_KEYUP = 0x0002;
    /// <summary>Above the 8-bit VK range: marks a key (keypad Divide, keypad Enter, Num Lock) that SendInput needs flagged extended.</summary>
    internal const ushort ExtendedKeyBit = 0x100;
    /// <summary>Marks a navigation key sent by a keypad digit or Decimal with Num Lock off, so it keeps that keypad key's scan code and stays non-extended.</summary>
    internal const ushort KeypadNavBit = 0x200;
    internal const ushort VK_RWIN = 0x5C;
    internal const ushort VK_RCONTROL = 0xA3;
    internal const ushort VK_RMENU = 0xA5;

    internal static (ushort Vk, ushort Scan, uint Flags) Fields(ushort key, bool down)
    {
        // The right-hand Ctrl, Alt and Win are extended keys; without the flag Windows maps them to the left-hand keys.
        var extended = key is VK_RCONTROL or VK_RMENU or VK_RWIN || (key & ExtendedKeyBit) != 0 ? KEYEVENTF_EXTENDEDKEY : 0u;
        return ((ushort)(key & 0xFF), KeypadScanCode(key), extended | (down ? 0u : KEYEVENTF_KEYUP));
    }

    /// <summary>True for a keypad digit or Decimal, whose keystroke depends on Num Lock.</summary>
    internal static bool FollowsNumLock(ushort key) => key is >= 0x60 and <= 0x69 or 0x6E;

    /// <summary>The key a keypad digit or Decimal sends with Num Lock off, as a real keypad does; 0 for keypad 5, which sends nothing. Num Lock on or unknown, and every other key, keep their key.</summary>
    internal static ushort ForNumLock(ushort key, bool? numLockOn)
    {
        if (numLockOn != false || !FollowsNumLock(key))
        {
            return key;
        }
        ushort nav = key switch
        {
            0x60 => 0x2D, // VK_INSERT
            0x61 => 0x23, // VK_END
            0x62 => 0x28, // VK_DOWN
            0x63 => 0x22, // VK_NEXT
            0x64 => 0x25, // VK_LEFT
            0x66 => 0x27, // VK_RIGHT
            0x67 => 0x24, // VK_HOME
            0x68 => 0x26, // VK_UP
            0x69 => 0x21, // VK_PRIOR
            0x6E => 0x2E, // VK_DELETE
            _ => 0,
        };
        return nav == 0 ? (ushort)0 : (ushort)(nav | KeypadNavBit);
    }

    /// <summary>The key a stroke sends; 0 sends nothing. Only with <paramref name="followNumLock"/> does a keypad digit or Decimal go through <see cref="ForNumLock"/>, reading Num Lock at most once per body into <paramref name="numLockOn"/> so a key's down and up agree.</summary>
    internal static ushort StrokeKey(ushort key, bool followNumLock, ref bool? numLockOn, Func<bool> readNumLock)
    {
        if (!followNumLock || !FollowsNumLock(key))
        {
            return key;
        }
        numLockOn ??= readNumLock();
        return ForNumLock(key, numLockOn);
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
        0x2D | KeypadNavBit => 0x52, // keypad Insert
        0x23 | KeypadNavBit => 0x4F,
        0x28 | KeypadNavBit => 0x50,
        0x22 | KeypadNavBit => 0x51,
        0x25 | KeypadNavBit => 0x4B,
        0x27 | KeypadNavBit => 0x4D,
        0x24 | KeypadNavBit => 0x47,
        0x26 | KeypadNavBit => 0x48,
        0x21 | KeypadNavBit => 0x49,
        0x2E | KeypadNavBit => 0x53, // keypad Delete
        0x6F | ExtendedKeyBit => 0x35, // VK_DIVIDE
        0x0D | ExtendedKeyBit => 0x1C, // keypad Enter
        0x90 | ExtendedKeyBit => 0x45, // VK_NUMLOCK; kept extended because SendInput toggles Num Lock reliably only with the flag
        _ => 0,
    };
}
