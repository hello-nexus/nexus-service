using System;
using Nexus.Service.Peripherals.Tryx.Panorama;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>Screen Splitting frames from the second Kanali capture: every alignment, font and System Info
/// option, the right-area badge, the play modes and the 1:1 upload frames.</summary>
public sealed class TryxSplitSecondCaptureTests
{
    private const string Pic = "2026-12-01_13-59-05-104.png.h264_1120x1080";
    private const string Vid = "2026-12-01_13-59-40-273.mp4.h264_1120x1080";
    private const string FullGif = "2026-08-06_00-49-43-794.gif.h264_2240x1080";
    private const string CpuName = "AMD Ryzen 7 9800X3D 8-Core Processor";
    private const string GpuName = "NVIDIA GeForce RTX 5090";

    private const string SplitDefault =
        "54525958d50000000a00c20ccf010a240a2264656661756c745f706f7765726f6e2e6d70342e683236345f3232343078313038301226080112226465"
        + "6661756c745f7374616e6462792e6d70342e683236345f3232343078313038301a7908011a1d64656661756c745f30312e6d70342e683236345f3232"
        + "34307831303830222a323032362d31322d30315f31332d35392d30352d3130342e706e672e683236345f3131323078313038302a2a323032362d3132"
        + "2d30315f31332d35392d34302d3237332e6d70342e683236345f3131323078313038302a0408011028";
    private const string PlaySingle =
        "54525958e10000000a00c20cdb010a240a2264656661756c745f706f7765726f6e2e6d70342e683236345f3232343078313038301226080112226465"
        + "6661756c745f7374616e6462792e6d70342e683236345f3232343078313038301a84011a2a323032362d30382d30365f30302d34392d34332d373934"
        + "2e6769662e683236345f323234307831303830222a323032362d31322d30315f31332d35392d30352d3130342e706e672e683236345f313132307831"
        + "3038302a2a323032362d31322d30315f31332d35392d34302d3237332e6d70342e683236345f3131323078313038302a0408011028";
    private const string PlayShuffle =
        "54525958e30000000a00c20cdd010a240a2264656661756c745f706f7765726f6e2e6d70342e683236345f3232343078313038301226080112226465"
        + "6661756c745f7374616e6462792e6d70342e683236345f3232343078313038301a860110021a2a323032362d30382d30365f30302d34392d34332d37"
        + "39342e6769662e683236345f323234307831303830222a323032362d31322d30315f31332d35392d30352d3130342e706e672e683236345f31313230"
        + "78313038302a2a323032362d31322d30315f31332d35392d34302d3237332e6d70342e683236345f3131323078313038302a0408011028";
    private const string PlayLoop =
        "54525958e30000000a00c20cdd010a240a2264656661756c745f706f7765726f6e2e6d70342e683236345f3232343078313038301226080112226465"
        + "6661756c745f7374616e6462792e6d70342e683236345f3232343078313038301a860110011a2a323032362d30382d30365f30302d34392d34332d37"
        + "39342e6769662e683236345f323234307831303830222a323032362d31322d30315f31332d35392d30352d3130342e706e672e683236345f31313230"
        + "78313038302a2a323032362d31322d30315f31332d35392d34302d3237332e6d70342e683236345f3131323078313038302a0408011028";
    private const string Begin =
        "54525958390000000a0410baab218219300a2a323032362d31322d30315f31332d35392d30352d3130342e706e672e683236345f3131323078313038"
        + "3010d2aa02";
    private const string Commit =
        "54525958160000000a0410baab2192190d0a056d6564696110a7aad29f02";

    private static byte[] Bytes(string hex) => Convert.FromHexString(hex);

    private static TryxSplitAreaOverlay Left(bool large = false)
        => TryxSplitAreaOverlay.Empty with { CpuBadge = CpuName, GpuBadge = GpuName, LargeBadge = large };

    private static bool Contains(byte[] haystack, params byte[] needle)
        => haystack.AsSpan().IndexOf(needle) >= 0;

    [Fact]
    public void Normal_badges_keep_kanalis_size_and_gpu_offset()
    {
        // The right area carries no badge, so the badge bytes can only come from the left one.
        var frame = TryxRkProtocol.BuildSplitOverlay(Left(), TryxSplitAreaOverlay.Empty);
        Assert.True(Contains(frame, 0x48, 30));
        Assert.True(Contains(frame, 0x20, 20));
        Assert.False(Contains(frame, 0x48, 45));
    }

    [Fact]
    public void Large_badges_grow_the_text_and_scale_the_second_badge_offset()
    {
        var frame = TryxRkProtocol.BuildSplitOverlay(Left(large: true), TryxSplitAreaOverlay.Empty);
        Assert.True(Contains(frame, 0x48, 45));
        Assert.True(Contains(frame, 0x20, 30));
        Assert.False(Contains(frame, 0x48, 30));
        Assert.False(Contains(frame, 0x20, 20));
    }

    [Fact]
    public void Split_select_with_the_default_wallpaper_as_the_full_screen_file()
    {
        var frame = TryxRkProtocol.BuildPreset(
            TryxRkProtocol.PresetMediaFile(1), split: true, Pic, Vid, screenOn: true, 40);
        Assert.Equal(Bytes(SplitDefault), frame);
    }

    [Theory]
    [InlineData(TryxRkProtocol.PlayModeSingle)]
    [InlineData(TryxRkProtocol.PlayModeShuffle)]
    [InlineData(TryxRkProtocol.PlayModeLoop)]
    public void Full_screen_play_mode_is_the_wallpaper_blocks_f2(int mode)
    {
        var expected = mode switch
        {
            TryxRkProtocol.PlayModeShuffle => PlayShuffle,
            TryxRkProtocol.PlayModeLoop => PlayLoop,
            _ => PlaySingle,
        };
        var frame = TryxRkProtocol.BuildPreset(FullGif, split: false, Pic, Vid, screenOn: true, 40, mode);
        Assert.Equal(Bytes(expected), frame);
    }

    [Fact]
    public void Upload_begin_and_commit_frames_match_the_capture()
    {
        Assert.Equal(Bytes(Begin), TryxRkProtocol.BuildFileBegin(546234, Pic, 38226));
        Assert.Equal(Bytes(Commit), TryxRkProtocol.BuildFileCommit(546234, "media", 603231527));
    }

    [Fact]
    public void Crc32C_matches_the_standard_check_value()
    {
        Assert.Equal(0xE3069283u, Crc32C.Compute("123456789"u8));
    }

    [Fact]
    public void Picture_container_header_carries_the_picture_type_at_30_fps_and_one_frame()
    {
        var container = TryxRkProtocol.WrapMediaContainer(
            ReadOnlySpan<byte>.Empty, 30, 1120, 1080, 1, TryxRkProtocol.MediaHeaderMagic, TryxRkProtocol.MediaTypePicture);
        Assert.Equal(
            Bytes("4200000008c490e1ea04122c54727978206d65646961206865616465722076312c206670733d33302c2073697a653d31313230783130383018022001281e30e00838b8084001"),
            container);
    }
}
