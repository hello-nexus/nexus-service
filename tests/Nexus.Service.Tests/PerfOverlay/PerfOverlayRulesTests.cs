using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests.PerfOverlay;

public class PerfOverlayRulesTests
{
    [Fact]
    public void Defaults_are_off_top_left_every_row_on()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings());
        Assert.False(s.Enabled);
        Assert.Equal("top-left", s.Corner);
        Assert.Equal("", s.DisplayId);
        Assert.Equal(100, s.ScalePercent);
        Assert.True(s.ShowGpu && s.ShowCpu && s.ShowRam && s.ShowFps && s.ShowFrametime && s.ShowClock && s.ShowPower);
        Assert.False(s.Plate);
        Assert.False(s.HideFromCapture);
    }

    [Fact]
    public void Unknown_choices_fall_back_and_numbers_are_clamped()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Corner = "middle",
            ScalePercent = 900,
            DisplayId = new string('x', PerfOverlayRules.MaxDisplayIdLength + 1),
        });
        Assert.Equal("top-left", s.Corner);
        Assert.Equal(PerfOverlayRules.MaxScalePercent, s.ScalePercent);
        Assert.Equal("", s.DisplayId);
        Assert.Equal(PerfOverlayRules.MinScalePercent, PerfOverlayRules.Normalized(new PerfOverlaySettings { ScalePercent = 1 }).ScalePercent);
    }

    [Fact]
    public void Null_settings_normalize_to_defaults()
    {
        Assert.Equal("top-left", PerfOverlayRules.Normalized(null).Corner);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Fps_capture_is_wanted_by_the_fps_row_or_the_graph(bool fps, bool frametime, bool expected)
    {
        var s = new PerfOverlaySettings { ShowFps = fps, ShowFrametime = frametime };
        Assert.Equal(expected, PerfOverlayRules.WantsFps(s));
    }

    [Theory]
    [InlineData(18363, false)]
    [InlineData(19041, true)]
    [InlineData(26100, true)]
    public void Capture_exclusion_needs_windows_10_2004(int build, bool expected)
    {
        Assert.Equal(expected, PerfOverlayRules.CaptureExclusionSupported(new OperatingSystem(PlatformID.Win32NT, new Version(10, 0, build))));
    }

    [Fact]
    public void Capture_exclusion_is_unsupported_off_windows()
    {
        Assert.False(PerfOverlayRules.CaptureExclusionSupported(new OperatingSystem(PlatformID.Unix, new Version(10, 0, 19041))));
    }

    [Fact]
    public void A_patch_changes_only_the_fields_it_carries()
    {
        var current = new PerfOverlaySettings { Enabled = true, Corner = "bottom-right", ShowRam = false };
        var next = PerfOverlayRoutes.Apply(current, new PerfOverlaySettingsPatch { ScalePercent = 150 });
        Assert.True(next.Enabled);
        Assert.Equal("bottom-right", next.Corner);
        Assert.False(next.ShowRam);
        Assert.Equal(150, next.ScalePercent);
    }

    [Fact]
    public void A_patch_is_normalized()
    {
        var next = PerfOverlayRoutes.Apply(new PerfOverlaySettings(), new PerfOverlaySettingsPatch { Corner = "nowhere", ScalePercent = 1 });
        Assert.Equal("top-left", next.Corner);
        Assert.Equal(PerfOverlayRules.MinScalePercent, next.ScalePercent);
    }

    [Fact]
    public void The_state_block_mirrors_the_normalized_settings()
    {
        var state = PerfOverlayRoutes.State(new PerfOverlaySettings { Corner = "bottom-left", ScalePercent = 10, ShowCpu = false });
        Assert.False(state.ShowCpu);
        Assert.Equal("bottom-left", state.Corner);
        Assert.Equal(PerfOverlayRules.MinScalePercent, state.ScalePercent);
    }
}
