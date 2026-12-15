using System.Text.Json;
using Nexus.Service.Activity;
using Xunit;

namespace Nexus.Service.Tests;

public sealed class LinuxScreenTimeKWinMetadataTests
{
    [Fact]
    public void Focus_script_metadata_uses_the_plasma6_package_structure_like_the_panel_script()
    {
        using var focus = JsonDocument.Parse(LinuxScreenTimeProvider.MetadataJson);
        using var panel = JsonDocument.Parse(Nexus.Service.Platform.Linux.LinuxKWinPanelPlacement.MetadataJson);
        var root = focus.RootElement;

        Assert.Equal("KWin/Script", root.GetProperty("KPackageStructure").GetString());
        Assert.False(root.GetProperty("KPlugin").TryGetProperty("ServiceTypes", out _));
        Assert.Equal("nexus-focus", root.GetProperty("KPlugin").GetProperty("Id").GetString());
        Assert.True(root.GetProperty("KPlugin").GetProperty("EnabledByDefault").GetBoolean());
        foreach (var key in new[] { "KPackageStructure", "X-Plasma-API", "X-Plasma-MainScript" })
        {
            Assert.Equal(panel.RootElement.GetProperty(key).GetString(), root.GetProperty(key).GetString());
        }
    }
}
