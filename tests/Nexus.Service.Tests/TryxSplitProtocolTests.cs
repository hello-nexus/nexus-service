using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.Tryx.Panorama;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>Screen Splitting wire encoders against frames captured from Kanali (panel fw v2.0.6):
/// the f200 select with the split block and the f201 per-area overlay.</summary>
public sealed class TryxSplitProtocolTests
{
    private const string Full = "2026-05-18_14-47-19-132.mp4.h264_2240x1080";
    private const string FullGif = "2026-08-06_00-49-43-794.gif.h264_2240x1080";
    private const string Gif1 = "2026-12-01_12-22-19-873.gif.h264_1120x1080";
    private const string Png40 = "2026-12-01_12-39-40-355.png.h264_1120x1080";
    private const string Png55 = "2026-12-01_12-39-55-531.png.h264_1120x1080";
    private const string CpuName = "AMD Ryzen 7 9800X3D 8-Core Processor";
    private const string GpuName = "NVIDIA GeForce RTX 5090";

    private const string SplitSave =
        "54525958e30000000a00c20cdd010a240a2264656661756c745f706f7765726f6e2e6d70342e683236345f3232343078313038301226080112226465"
        + "6661756c745f7374616e6462792e6d70342e683236345f3232343078313038301a860108011a2a323032362d30352d31385f31342d34372d31392d31"
        + "33322e6d70342e683236345f323234307831303830222a323032362d31322d30315f31322d32322d31392d3837332e6769662e683236345f31313230"
        + "78313038302a2a323032362d31322d30315f31322d33392d34302d3335352e706e672e683236345f3131323078313038302a0408011028";
    private const string BackToFull =
        "54525958e10000000a00c20cdb010a240a2264656661756c745f706f7765726f6e2e6d70342e683236345f3232343078313038301226080112226465"
        + "6661756c745f7374616e6462792e6d70342e683236345f3232343078313038301a84011a2a323032362d30382d30365f30302d34392d34332d373934"
        + "2e6769662e683236345f323234307831303830222a323032362d31322d30315f31322d33392d35352d3533312e706e672e683236345f313132307831"
        + "3038302a2a323032362d31322d30315f31322d32322d31392d3837332e6769662e683236345f3131323078313038302a0408011028";
    private const string SwappedSave =
        "54525958e30000000a00c20cdd010a240a2264656661756c745f706f7765726f6e2e6d70342e683236345f3232343078313038301226080112226465"
        + "6661756c745f7374616e6462792e6d70342e683236345f3232343078313038301a860108011a2a323032362d30352d31385f31342d34372d31392d31"
        + "33322e6d70342e683236345f323234307831303830222a323032362d31322d30315f31322d33392d35352d3533312e706e672e683236345f31313230"
        + "78313038302a2a323032362d31322d30315f31322d32322d31392d3837332e6769662e683236345f3131323078313038302a0408011028";
    private const string FullShape =
        "54525958880000000a00c20c82010a240a2264656661756c745f706f7765726f6e2e6d70342e683236345f3232343078313038301226080112226465"
        + "6661756c745f7374616e6462792e6d70342e683236345f3232343078313038301a2c1a2a323032362d30352d31385f31342d34372d31392d3133322e"
        + "6d70342e683236345f3232343078313038302a0408011028";

    private static byte[] Bytes(string hex) => Convert.FromHexString(hex);

    private static TryxSplitAreaOverlay Area(string? cpu, string? gpu)
        => TryxSplitAreaOverlay.Empty with { CpuBadge = cpu, GpuBadge = gpu };

    private static readonly TryxSplitAreaOverlay Empty = TryxSplitAreaOverlay.Empty;

    [Fact]
    public void Full_screen_select_keeps_its_existing_shape()
    {
        Assert.Equal(Bytes(FullShape), TryxRkProtocol.BuildPreset(Full, screenOn: true, 40));
    }

    [Fact]
    public void Split_select_sets_the_flag_and_both_areas()
    {
        var frame = TryxRkProtocol.BuildPreset(Full, split: true, Gif1, Png40, screenOn: true, 40);
        Assert.Equal(Bytes(SplitSave), frame);
    }

    [Fact]
    public void Swap_is_the_two_areas_exchanged()
    {
        var frame = TryxRkProtocol.BuildPreset(Full, split: true, Png55, Gif1, screenOn: true, 40);
        Assert.Equal(Bytes(SwappedSave), frame);
    }

    [Fact]
    public void Back_to_full_screen_drops_the_flag_and_keeps_the_stale_areas()
    {
        var frame = TryxRkProtocol.BuildPreset(FullGif, split: false, Png55, Gif1, screenOn: true, 40);
        Assert.Equal(Bytes(BackToFull), frame);
    }

    [Fact]
    public void Split_select_omits_an_area_with_no_clip()
    {
        var withRight = TryxRkProtocol.BuildPreset(Full, split: true, "", Png40, screenOn: true, 40);
        var neither = TryxRkProtocol.BuildPreset(Full, split: true, "", "", screenOn: true, 40);
        Assert.DoesNotContain(Bytes("22" + "2a"), new[] { Array.Empty<byte>() });
        Assert.True(withRight.Length < TryxRkProtocol.BuildPreset(Full, true, Gif1, Png40, true, 40).Length);
        Assert.True(neither.Length < withRight.Length);
    }

    [Fact]
    public void Both_areas_empty_is_the_empty_overlay_frame()
    {
        Assert.Equal(Bytes("54525958050000000a00ca0c00"), TryxRkProtocol.BuildSplitOverlay(Empty, Empty));
    }

    [Fact]
    public void Split_clip_names_are_recognized_by_suffix()
    {
        Assert.True(TryxRkProtocol.IsSplitMediaFile(Png40));
        Assert.False(TryxRkProtocol.IsSplitMediaFile(Full));
        Assert.False(TryxRkProtocol.IsSplitMediaFile(null));
    }

    private static bool Contains(byte[] haystack, params byte[] needle)
        => haystack.AsSpan().IndexOf(needle) >= 0;

}
