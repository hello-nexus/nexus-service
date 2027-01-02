using System;
using System.Runtime.InteropServices;
using System.Threading;
using Nexus.Service.Models.Peripherals.Keeb;

namespace Nexus.Service.Peripherals.Keeb;

/// <summary>
/// Windows keyboard input injection via SendInput P/Invoke.
/// AOT-safe - no NuGet packages, no WinRT/COM dependencies.
/// </summary>
public sealed class WindowsInputter : IInputterProvider
{
    public void Send(InputterBody body) => TrySend(body);

    /// <summary>
    /// Same injection as <see cref="Send"/>, but returns false when any
    /// SendInput call is rejected by the OS (0 events queued) - the tell for
    /// UIPI blocking a lower-integrity process from injecting into a
    /// higher-integrity foreground window.
    /// </summary>
    public bool TrySend(InputterBody body)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return false;
        if (body.Strokes == null || body.Strokes.Count == 0) return false;

        var allOk = true;
        bool? numLockOn = null;
        foreach (var stroke in body.Strokes)
        {
            if (string.Equals(stroke.Type, MacroStroke.ReleaseModifiersType, StringComparison.Ordinal))
            {
                // Releasing Win or Alt with no other key between would open the Start menu or the menu bar; a no-op key tap first cancels that.
                if (stroke.Meta || stroke.Alt)
                {
                    allOk &= SendKey(VK_NOOP, true);
                    allOk &= SendKey(VK_NOOP, false);
                }
                if (stroke.Meta) allOk &= SendKey(VK_LWIN, false) & SendKey(VK_RWIN, false);
                if (stroke.Alt) allOk &= SendKey(VK_MENU, false) & SendKey(VK_RMENU, false);
                if (stroke.Shift) allOk &= SendKey(VK_SHIFT, false) & SendKey(VK_RSHIFT, false);
                if (stroke.Ctrl) allOk &= SendKey(VK_CONTROL, false) & SendKey(VK_RCONTROL, false);
                continue;
            }
            var vk = ParseKey(stroke.Key);
            if (vk == 0)
            {
                allOk = false;
                continue;
            }
            if (WindowsKeyEvent.FollowsNumLock(vk))
            {
                // Read in the sending process's session, once per body, so a key's down and up agree.
                numLockOn ??= Nexus.Service.Platform.Windows.NumLockKey.IsOn();
                vk = WindowsKeyEvent.ForNumLock(vk, numLockOn);
                if (vk == 0)
                {
                    continue;
                }
            }

            bool isDown = string.Equals(stroke.Type, "keydown", StringComparison.OrdinalIgnoreCase);

            // Press modifiers
            if (stroke.Ctrl) allOk &= SendKey(VK_CONTROL, true);
            if (stroke.Shift) allOk &= SendKey(VK_SHIFT, true);
            if (stroke.Alt) allOk &= SendKey(VK_MENU, true);
            if (stroke.Meta) allOk &= SendKey(VK_LWIN, true);

            // Key event
            allOk &= SendKey(vk, isDown);

            if (stroke.Duration > 0)
                Thread.Sleep(stroke.Duration);

            // Release modifiers (reverse order)
            if (stroke.Meta) allOk &= SendKey(VK_LWIN, false);
            if (stroke.Alt) allOk &= SendKey(VK_MENU, false);
            if (stroke.Shift) allOk &= SendKey(VK_SHIFT, false);
            if (stroke.Ctrl) allOk &= SendKey(VK_CONTROL, false);
        }
        return allOk;
    }

    private static bool SendKey(ushort vk, bool down)
    {
        var (wVk, wScan, flags) = WindowsKeyEvent.Fields(vk, down);
        var input = new INPUT { type = INPUT_KEYBOARD };
        input.ki.wVk = wVk;
        input.ki.wScan = wScan;
        input.ki.dwFlags = flags;
        return SendInput(1, ref input, Marshal.SizeOf<INPUT>()) == 1;
    }

    internal static ushort ParseKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return 0;

        // Letters: KeyA..KeyZ
        if (key.StartsWith("Key", StringComparison.Ordinal) && key.Length == 4)
            return (ushort)key[3]; // A-Z map to their ASCII values

        // Digits: Digit0..Digit9
        if (key.StartsWith("Digit", StringComparison.Ordinal) && key.Length == 6)
            return (ushort)('0' + (key[5] - '0'));

        // Function keys: F1..F24
        if (key.StartsWith('F') && key.Length >= 2 && key.Length <= 3
            && int.TryParse(key.AsSpan(1), out var fn) && fn >= 1 && fn <= 24)
        {
            return (ushort)(0x70 + fn - 1); // VK_F1 = 0x70
        }

        return key switch
        {
            "Space" => 0x20,
            "Enter" => 0x0D,
            "Tab" => 0x09,
            "Escape" => 0x1B,
            "Backspace" => 0x08,
            "Delete" => 0x2E,
            "Insert" => 0x2D,
            "Home" => 0x24,
            "End" => 0x23,
            "PageUp" => 0x21,
            "PageDown" => 0x22,
            "ArrowUp" => 0x26,
            "ArrowDown" => 0x28,
            "ArrowLeft" => 0x25,
            "ArrowRight" => 0x27,
            "CapsLock" => 0x14,
            "NumLock" => 0x90 | ExtendedKeyBit,
            "Numpad0" => 0x60,
            "Numpad1" => 0x61,
            "Numpad2" => 0x62,
            "Numpad3" => 0x63,
            "Numpad4" => 0x64,
            "Numpad5" => 0x65,
            "Numpad6" => 0x66,
            "Numpad7" => 0x67,
            "Numpad8" => 0x68,
            "Numpad9" => 0x69,
            "NumpadMultiply" => 0x6A,
            "NumpadAdd" => 0x6B,
            "NumpadSubtract" => 0x6D,
            "NumpadDecimal" => 0x6E,
            "NumpadDivide" => 0x6F | ExtendedKeyBit,
            "NumpadEnter" => 0x0D | ExtendedKeyBit,
            "NumpadEqual" => 0xBB, // Windows has no keypad equals VK; the main-row key is the closest
            "ScrollLock" => 0x91,
            "PrintScreen" => 0x2C,
            "Period" => 0xBE, // VK_OEM_PERIOD
            "Comma" => 0xBC, // VK_OEM_COMMA
            "Slash" => 0xBF, // VK_OEM_2
            "Semicolon" => 0xBA, // VK_OEM_1
            "Quote" => 0xDE, // VK_OEM_7
            "BracketLeft" => 0xDB, // VK_OEM_4
            "BracketRight" => 0xDD, // VK_OEM_6
            "Backslash" => 0xDC, // VK_OEM_5
            "Minus" => 0xBD, // VK_OEM_MINUS
            "Equal" => 0xBB, // VK_OEM_PLUS
            "Backquote" => 0xC0, // VK_OEM_3
            "Pause" => 0x13,
            "ContextMenu" => 0x5D,
            "MediaPlayPause" => 0xB3,
            "MediaStop" => 0xB2,
            "MediaTrackNext" => 0xB0,
            "MediaTrackPrevious" => 0xB1,
            "AudioVolumeMute" => 0xAD,
            "AudioVolumeDown" => 0xAE,
            "AudioVolumeUp" => 0xAF,
            _ => 0,
        };
    }

    // P/Invoke constants
    private const uint INPUT_KEYBOARD = 1;
    private const ushort ExtendedKeyBit = WindowsKeyEvent.ExtendedKeyBit;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = WindowsKeyEvent.VK_RWIN;
    private const ushort VK_RSHIFT = 0xA1;
    private const ushort VK_RCONTROL = WindowsKeyEvent.VK_RCONTROL;
    private const ushort VK_RMENU = WindowsKeyEvent.VK_RMENU;
    private const ushort VK_NOOP = 0xE8;

    // SendInput validates cbSize against the OS INPUT layout: 40 bytes on
    // x64 (4-byte type, 4 alignment, 32-byte union sized by MOUSEINPUT).
    // Any other size fails the whole call with 0 events queued.
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
        private readonly IntPtr _pad; // pads the 24 keyboard bytes to MOUSEINPUT's 32
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, ref INPUT pInputs, int cbSize);
}
