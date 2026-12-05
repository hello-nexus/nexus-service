using System;
using System.IO;
using System.Text.RegularExpressions;
using Nexus.Service.Update;
using Xunit;

namespace Nexus.Service.Tests.Update;

/// <summary>
/// A local build carries the csproj dev stamp. The updater must never read a staged
/// public release as an upgrade over it, or the release replaces the dev build.
/// </summary>
public sealed class DevBuildStampTests
{
    internal static string DevStamp()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Nexus.Service.csproj")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        var xml = File.ReadAllText(Path.Combine(dir!.FullName, "Nexus.Service.csproj"));
        var m = Regex.Match(xml, "<_NexusDevVersion>([^<]+)</_NexusDevVersion>");
        Assert.True(m.Success);
        return "v" + m.Groups[1].Value;
    }

    [Theory]
    [InlineData("v3.1.12-beta.1")]
    [InlineData("v3.1.12")]
    [InlineData("v4.0.0")]
    [InlineData("v10.20.30")]
    public void A_staged_public_release_is_never_newer_than_the_dev_stamp(string staged)
    {
        var dev = DevStamp();
        Assert.False(VersionCompare.IsNewer(staged, dev));
        Assert.True(VersionCompare.IsPrerelease(dev));
    }

    [Theory]
    [InlineData("v3.1.12-beta.1", false)]
    [InlineData("v3.1.12", false)]
    [InlineData("v3.1.12-beta.1", true)]
    public void A_staged_marker_reads_as_already_installed_on_a_dev_build(string staged, bool exact)
    {
        var marker = new StagedInstallMarker { Version = staged, ExactVersion = exact };
        var installed = UpdateService.InstallSucceeded(marker, DevStamp());
        Assert.Equal(!exact, installed);
    }

    [Theory]
    [InlineData("v3.1.12-beta.1", true)]
    [InlineData("v3.1.12", true)]
    public void A_dev_build_drops_a_staged_marker_without_announcing_it(string staged, bool dropped)
    {
        var marker = new StagedInstallMarker { Version = staged };
        Assert.Equal(dropped, UpdateService.DropsMarkerSilently(marker, DevStamp()));
    }

    [Theory]
    [InlineData("v3.1.12-beta.1", "v3.1.12-beta.1")]
    [InlineData("v3.1.12", "v3.2.0")]
    public void A_release_build_keeps_its_marker_flow(string staged, string running)
    {
        var marker = new StagedInstallMarker { Version = staged };
        Assert.False(UpdateService.DropsMarkerSilently(marker, running));
    }
}
