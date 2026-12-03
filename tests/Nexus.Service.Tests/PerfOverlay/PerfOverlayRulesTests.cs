using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests.PerfOverlay;

public class PerfOverlayRulesTests
{
    [Fact]
    public void Defaults_are_off_in_games_top_left_every_row_on()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings());
        Assert.False(s.Enabled);
        Assert.Equal("games", s.Show);
        Assert.Equal("top-left", s.Corner);
        Assert.Equal("", s.DisplayId);
        Assert.Equal(100, s.ScalePercent);
        Assert.Equal(500, s.IntervalMs);
        Assert.True(s.ShowGpu && s.ShowCpu && s.ShowRam && s.ShowFps && s.ShowFrametime && s.ShowClock && s.ShowPower);
        Assert.False(s.Plate);
        Assert.False(s.HideFromCapture);
        Assert.False(s.Hidden);
    }

    [Fact]
    public void Unknown_choices_fall_back_and_numbers_are_clamped()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Show = "sometimes",
            Corner = "middle",
            ScalePercent = 900,
            IntervalMs = 333,
            DisplayId = new string('x', PerfOverlayRules.MaxDisplayIdLength + 1),
        });
        Assert.Equal("games", s.Show);
        Assert.Equal("top-left", s.Corner);
        Assert.Equal(PerfOverlayRules.MaxScalePercent, s.ScalePercent);
        Assert.Equal(500, s.IntervalMs);
        Assert.Equal("", s.DisplayId);
        Assert.Equal(PerfOverlayRules.MinScalePercent, PerfOverlayRules.Normalized(new PerfOverlaySettings { ScalePercent = 1 }).ScalePercent);
    }

    [Fact]
    public void Null_settings_normalize_to_defaults()
    {
        Assert.Equal("games", PerfOverlayRules.Normalized(null).Show);
    }

    [Theory]
    [InlineData("games", false, false, true)]
    [InlineData("always", false, false, false)]
    [InlineData("always", true, false, true)]
    [InlineData("always", false, true, true)]
    public void Fps_capture_is_wanted_by_the_games_rule_the_fps_row_or_the_graph(string show, bool fps, bool frametime, bool expected)
    {
        var s = new PerfOverlaySettings { Show = show, ShowFps = fps, ShowFrametime = frametime };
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
        var current = new PerfOverlaySettings { Enabled = true, Corner = "bottom-right", ShowRam = false, Hidden = true };
        var next = PerfOverlayRoutes.Apply(current, new PerfOverlaySettingsPatch { ScalePercent = 150 });
        Assert.True(next.Enabled);
        Assert.Equal("bottom-right", next.Corner);
        Assert.False(next.ShowRam);
        Assert.True(next.Hidden);
        Assert.Equal(150, next.ScalePercent);
    }

    [Fact]
    public void A_patch_is_normalized()
    {
        var next = PerfOverlayRoutes.Apply(new PerfOverlaySettings(), new PerfOverlaySettingsPatch { Corner = "nowhere", IntervalMs = 1000 });
        Assert.Equal("top-left", next.Corner);
        Assert.Equal(1000, next.IntervalMs);
    }

    [Fact]
    public void Turning_the_overlay_on_clears_a_shortcut_hide()
    {
        var next = PerfOverlayRoutes.Apply(new PerfOverlaySettings { Enabled = false, Hidden = true }, new PerfOverlaySettingsPatch { Enabled = true });
        Assert.True(next.Enabled);
        Assert.False(next.Hidden);
    }

    [Fact]
    public void A_patch_that_keeps_the_overlay_on_keeps_the_hide()
    {
        var next = PerfOverlayRoutes.Apply(new PerfOverlaySettings { Enabled = true, Hidden = true }, new PerfOverlaySettingsPatch { Enabled = true });
        Assert.True(next.Hidden);
    }

    [Fact]
    public void The_state_block_mirrors_the_normalized_settings_and_preview()
    {
        var state = PerfOverlayRoutes.State(new PerfOverlaySettings { Corner = "bottom-left", ScalePercent = 10, Hidden = true }, preview: true);
        Assert.True(state.Preview);
        Assert.True(state.Hidden);
        Assert.Equal("bottom-left", state.Corner);
        Assert.Equal(PerfOverlayRules.MinScalePercent, state.ScalePercent);
    }
}
