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
}
