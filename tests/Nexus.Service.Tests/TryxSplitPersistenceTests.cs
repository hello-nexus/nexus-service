using System.Linq;
using System.Text.Json;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Xunit;

namespace Nexus.Service.Tests;

public class TryxSplitPersistenceTests
{
    [Fact]
    public void An_install_that_never_used_split_writes_no_split_block()
    {
        var json = JsonSerializer.Serialize(new NexusSettings(), PersistenceJsonContext.Default.NexusSettings);

        Assert.DoesNotContain("\"split\": {", json);
        Assert.Contains("\"tryx\"", json);
    }

    [Fact]
    public void A_used_split_round_trips_and_a_file_without_it_loads_defaults()
    {
        var settings = new NexusSettings();
        settings.Tryx.Split.Enabled = true;
        settings.Tryx.Split.Left.Overlay.Items = [new TryxOverlaySensorItemSettings { Device = "cpu", SensorId = "cpu-temp", Label = "CPU", X = 0.1, Y = 0.2 }];
        settings.Tryx.Split.Right.SlideshowEnabled = true;
        settings.Tryx.Split.MediaAreas["a.gif.h264_1120x1080"] = "left";

        var json = JsonSerializer.Serialize(settings, PersistenceJsonContext.Default.NexusSettings);
        var back = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings)!;

        Assert.True(back.Tryx.Split.Enabled);
        Assert.Equal(["cpu-temp"], back.Tryx.Split.Left.Overlay.Items.Select(i => i.SensorId));
        Assert.True(back.Tryx.Split.Right.SlideshowEnabled);
        Assert.Equal("left", back.Tryx.Split.MediaAreas["a.gif.h264_1120x1080"]);

        var bare = JsonSerializer.Deserialize("{}", PersistenceJsonContext.Default.NexusSettings)!;
        Assert.True(bare.Tryx.Split.IsUntouched);
    }
}
