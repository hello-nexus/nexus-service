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
        var line = ProfileManager.FormatBootLine("Default", "d1", 3, "animate/rainbow", " note=manifest unreadable, list rebuilt");

        Assert.Equal("[profiles] boot active=Default (d1) profiles=3 lighting=animate/rainbow note=manifest unreadable, list rebuilt", line);
    }
}
