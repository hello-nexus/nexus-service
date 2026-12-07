using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.Integration;

public class ProfileLogLineTests
{
    [Theory]
    [InlineData("route")]
    [InlineData("tray")]
    [InlineData("helper")]
    [InlineData("mcp")]
    [InlineData("follow")]
    [InlineData("cloud-library")]
    public void Switch_line_names_both_profiles_and_the_source(string source)
    {
        var line = ProfileManager.FormatSwitchLine("Work", "a1", "Gaming", "b2", source);

        Assert.Equal($"[profiles] switch Work (a1) -> Gaming (b2) source={source}", line);
    }

    [Fact]
    public void Switch_line_reads_none_for_a_missing_side()
    {
        var line = ProfileManager.FormatSwitchLine(null, null, "Default", "d1", "delete-active");

        Assert.Equal("[profiles] switch none (none) -> Default (d1) source=delete-active", line);
    }

    [Fact]
    public void Boot_line_carries_active_count_lighting_and_notes()
    {
        var line = ProfileManager.FormatBootLine("Default", "d1", 3, "animate/rainbowWave", " note=manifest unreadable, list rebuilt");

        Assert.Equal("[profiles] boot active=Default (d1) profiles=3 lighting=animate/rainbowWave note=manifest unreadable, list rebuilt", line);
    }

    [Fact]
    public void Names_with_control_characters_stay_on_one_line()
    {
        var line = ProfileManager.FormatSwitchLine("A\nB", "a1", "C\r\nD", "b2", "route");

        Assert.Equal("[profiles] switch A B (a1) -> C  D (b2) source=route", line);
    }

    [Fact]
    public void Lighting_description_follows_the_restore_dispatch()
    {
        Assert.Equal("static/fixed", ProfileManager.DescribeLighting(new LightingSettings { Sync = "static", Static = new StaticSettings { Effect = "fixed" } }));
        Assert.Equal("media/m1", ProfileManager.DescribeLighting(new LightingSettings { Sync = "media", LastMediaId = "m1" }));
        Assert.Equal("music", ProfileManager.DescribeLighting(new LightingSettings { Sync = "music" }));
        Assert.Equal("animate/rainbowWave", ProfileManager.DescribeLighting(new LightingSettings { Sync = "rainbowWave" }));
    }

    [Fact]
    public void Lighting_description_never_throws_on_missing_sections()
    {
        Assert.Equal("none", ProfileManager.DescribeLighting(null));
        Assert.Equal("static/none", ProfileManager.DescribeLighting(new LightingSettings { Sync = "static", Static = null! }));
    }
}
