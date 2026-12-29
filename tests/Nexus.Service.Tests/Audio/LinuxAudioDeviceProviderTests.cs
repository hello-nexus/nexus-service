using System.Linq;
using Nexus.Service.Activity;
using Xunit;

namespace Nexus.Service.Tests.Audio;

public sealed class LinuxAudioDeviceProviderTests
{
    private const string Sources = """
        Source #1
          Name: alsa_output.usb-speakers.monitor
          Description: Monitor of Speakers
        Source #2
          Name: alsa_input.usb-headset
          Description: Headset Mic
        """;

    [Fact]
    public void OutputMonitorsAreNotListedAsInputs()
    {
        var input = Assert.Single(LinuxAudioDeviceProvider.Parse(Sources, "input", "alsa_input.usb-headset"));
        Assert.Equal("Headset Mic", input.Name);
        Assert.True(input.IsDefault);
    }

    [Fact]
    public void AMonitorThatIsTheDefaultStaysVisible()
    {
        var inputs = LinuxAudioDeviceProvider.Parse(Sources, "input", "alsa_output.usb-speakers.monitor").ToList();
        Assert.Equal(2, inputs.Count);
        Assert.True(inputs[0].IsDefault);
    }
}
