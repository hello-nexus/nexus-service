using Nexus.Service.Peripherals.Keeb;
using Xunit;

namespace Nexus.Service.Tests;

public class WindowsKeyEventTests
{
    private const uint Extended = 0x0001;
    private const uint KeyUp = 0x0002;
    private const ushort ExtendedBit = 0x100;

    [Theory]
    [InlineData(0x60, 0x52, false)]
    [InlineData(0x61, 0x4F, false)]
    [InlineData(0x62, 0x50, false)]
    [InlineData(0x63, 0x51, false)]
    [InlineData(0x64, 0x4B, false)]
    [InlineData(0x65, 0x4C, false)]
    [InlineData(0x66, 0x4D, false)]
    [InlineData(0x67, 0x47, false)]
    [InlineData(0x68, 0x48, false)]
    [InlineData(0x69, 0x49, false)]
    [InlineData(0x6A, 0x37, false)]
    [InlineData(0x6B, 0x4E, false)]
    [InlineData(0x6D, 0x4A, false)]
    [InlineData(0x6E, 0x53, false)]
    [InlineData(0x6F | ExtendedBit, 0x35, true)]
    [InlineData(0x0D | ExtendedBit, 0x1C, true)]
    [InlineData(0x90 | ExtendedBit, 0x45, true)]
    public void KeypadKeys_CarryTheRealScanCodeAndExtendedFlag(int key, int scan, bool extended)
    {
        var down = WindowsKeyEvent.Fields((ushort)key, down: true);
        Assert.Equal(key & 0xFF, down.Vk);
        Assert.Equal(scan, down.Scan);
        Assert.Equal(extended ? Extended : 0u, down.Flags);

        var up = WindowsKeyEvent.Fields((ushort)key, down: false);
        Assert.Equal(key & 0xFF, up.Vk);
        Assert.Equal(scan, up.Scan);
        Assert.Equal((extended ? Extended : 0u) | KeyUp, up.Flags);
    }

    [Theory]
    [InlineData(0x41, 0u)] // A
    [InlineData(0x0D, 0u)] // main Enter
    [InlineData(0x70, 0u)] // F1
    [InlineData(0x2E, 0u)] // Delete
    [InlineData(0xBB, 0u)] // NumpadEqual maps to VK_OEM_PLUS
    [InlineData(0xE8, 0u)] // release-modifiers no-op key
    [InlineData(0x11, 0u)] // VK_CONTROL
    [InlineData(0x90, 0u)] // VK_NUMLOCK without the extended bit
    [InlineData(0x6F, 0u)] // VK_DIVIDE without the extended bit
    [InlineData(0xA3, Extended)] // VK_RCONTROL
    [InlineData(0xA5, Extended)] // VK_RMENU
    [InlineData(0x5C, Extended)] // VK_RWIN
    public void OtherKeys_KeepScanZeroAndTheirFlags(int key, uint flags)
    {
        var down = WindowsKeyEvent.Fields((ushort)key, down: true);
        Assert.Equal(key, down.Vk);
        Assert.Equal(0, down.Scan);
        Assert.Equal(flags, down.Flags);
        Assert.Equal(flags | KeyUp, WindowsKeyEvent.Fields((ushort)key, down: false).Flags);
    }

    [Theory]
    [InlineData(0x67, 0x24, 0x47)] // 7: Home
    [InlineData(0x68, 0x26, 0x48)] // 8: Up
    [InlineData(0x69, 0x21, 0x49)] // 9: PgUp
    [InlineData(0x64, 0x25, 0x4B)] // 4: Left
    [InlineData(0x66, 0x27, 0x4D)] // 6: Right
    [InlineData(0x61, 0x23, 0x4F)] // 1: End
    [InlineData(0x62, 0x28, 0x50)] // 2: Down
    [InlineData(0x63, 0x22, 0x51)] // 3: PgDn
    [InlineData(0x60, 0x2D, 0x52)] // 0: Insert
    [InlineData(0x6E, 0x2E, 0x53)] // Decimal: Delete
    public void NumLockOff_KeypadDigitsSendTheirNavigationKeyWithTheKeypadScanCode(int key, int nav, int scan)
    {
        var off = WindowsKeyEvent.ForNumLock((ushort)key, numLockOn: false);
        var down = WindowsKeyEvent.Fields(off, down: true);
        Assert.Equal(nav, down.Vk);
        Assert.Equal(scan, down.Scan);
        Assert.Equal(0u, down.Flags);
        var up = WindowsKeyEvent.Fields(off, down: false);
        Assert.Equal(nav, up.Vk);
        Assert.Equal(scan, up.Scan);
        Assert.Equal(KeyUp, up.Flags);

        Assert.Equal(key, WindowsKeyEvent.ForNumLock((ushort)key, numLockOn: true));
        Assert.Equal(key, WindowsKeyEvent.ForNumLock((ushort)key, numLockOn: null));
    }

    [Fact]
    public void NumLockOff_Keypad5SendsNothing()
    {
        Assert.True(WindowsKeyEvent.FollowsNumLock(0x65));
        Assert.Equal(0, WindowsKeyEvent.ForNumLock(0x65, numLockOn: false));
        Assert.Equal(0x65, WindowsKeyEvent.ForNumLock(0x65, numLockOn: true));
        Assert.Equal(0x65, WindowsKeyEvent.ForNumLock(0x65, numLockOn: null));
    }

    [Theory]
    [InlineData(0x6A)] // Multiply
    [InlineData(0x6B)] // Add
    [InlineData(0x6D)] // Subtract
    [InlineData(0x6F | ExtendedBit)] // Divide
    [InlineData(0x0D | ExtendedBit)] // keypad Enter
    [InlineData(0x90 | ExtendedBit)] // Num Lock
    [InlineData(0x24)] // Home
    [InlineData(0x41)] // A
    public void NumLockOff_OperatorsEnterAndOtherKeysAreUnchanged(int key)
    {
        Assert.False(WindowsKeyEvent.FollowsNumLock((ushort)key));
        Assert.Equal(key, WindowsKeyEvent.ForNumLock((ushort)key, numLockOn: false));
    }

    [Fact]
    public void AMainNavigationKeyKeepsScanZero() => Assert.Equal(0, WindowsKeyEvent.Fields(0x24, down: true).Scan);

    [Fact]
    public void WithoutOptIn_Numpad7WithNumLockOffIsUnchangedAndNumLockIsNotRead()
    {
        bool? numLockOn = null;
        var reads = 0;
        var key = WindowsKeyEvent.StrokeKey(0x67, followNumLock: false, ref numLockOn, () => { reads++; return false; });
        var fields = WindowsKeyEvent.Fields(key, down: true);

        Assert.Equal(0x67, fields.Vk);
        Assert.Equal(0x47, fields.Scan);
        Assert.Equal(0, reads);
        Assert.Null(numLockOn);
    }

    [Fact]
    public void WithOptIn_Numpad7WithNumLockOffSendsHome()
    {
        bool? numLockOn = null;
        var fields = WindowsKeyEvent.Fields(WindowsKeyEvent.StrokeKey(0x67, followNumLock: true, ref numLockOn, () => false), down: true);
        Assert.Equal(0x24, fields.Vk);
        Assert.Equal(0x47, fields.Scan);
        Assert.Equal(0u, fields.Flags);
    }

    [Fact]
    public void Keypad5IsSkippedOnlyWithOptIn()
    {
        bool? optedIn = null;
        bool? notOptedIn = null;
        Assert.Equal(0, WindowsKeyEvent.StrokeKey(0x65, followNumLock: true, ref optedIn, () => false));
        Assert.Equal(0x65, WindowsKeyEvent.StrokeKey(0x65, followNumLock: false, ref notOptedIn, () => false));
    }

    [Fact]
    public void WithOptIn_NumLockIsReadOncePerBody()
    {
        bool? numLockOn = null;
        var reads = 0;
        bool Read() { reads++; return reads == 1; }

        Assert.Equal(0x41, WindowsKeyEvent.StrokeKey(0x41, followNumLock: true, ref numLockOn, Read));
        Assert.Equal(0, reads);
        Assert.Equal(0x67, WindowsKeyEvent.StrokeKey(0x67, followNumLock: true, ref numLockOn, Read));
        Assert.Equal(0x67, WindowsKeyEvent.StrokeKey(0x67, followNumLock: true, ref numLockOn, Read));
        Assert.Equal(1, reads);
    }

    [Fact]
    public void InputterBody_OptInRoundTripsAndDefaultsOff()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(
            new Nexus.Service.Models.Peripherals.Keeb.InputterBody { KeypadFollowsNumLock = true },
            Nexus.Service.Serialization.AppJsonContext.Default.InputterBody);
        Assert.Contains("\"keypadFollowsNumLock\":true", json);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize(json, Nexus.Service.Serialization.AppJsonContext.Default.InputterBody)!.KeypadFollowsNumLock);

        var old = System.Text.Json.JsonSerializer.Deserialize("{\"strokes\":[{\"key\":\"Numpad7\"}]}", Nexus.Service.Serialization.AppJsonContext.Default.InputterBody)!;
        Assert.False(old.KeypadFollowsNumLock);
        Assert.Equal("Numpad7", old.Strokes[0].Key);
    }

    [Fact]
    public void InputterBody_UnknownFieldsAreIgnored()
    {
        // An older helper meets the new field the same way this build meets any field it does not know.
        var body = System.Text.Json.JsonSerializer.Deserialize("{\"strokes\":[{\"key\":\"Numpad7\"}],\"someNewerField\":true}", Nexus.Service.Serialization.AppJsonContext.Default.InputterBody)!;
        Assert.Equal("Numpad7", body.Strokes[0].Key);
        Assert.False(body.KeypadFollowsNumLock);
    }
}
