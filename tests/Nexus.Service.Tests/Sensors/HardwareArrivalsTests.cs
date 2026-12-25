using Nexus.Service.Sensors;

namespace Nexus.Service.Tests.Sensors;

public class HardwareArrivalsTests
{
    [Fact]
    public void New_hardware_and_more_sensors_raise_the_revision_and_a_return_or_a_flapping_sensor_does_not()
    {
        var arrivals = new HardwareArrivals();
        arrivals.Observe("/psu/msi/0", 0);
        var added = arrivals.Revision;
        Assert.True(added > 0);

        arrivals.Observe("/psu/msi/0", 12);
        var filled = arrivals.Revision;
        Assert.True(filled > added);

        for (var i = 0; i < 10; i++)
        {
            arrivals.Observe("/psu/msi/0", 11);
            arrivals.Observe("/psu/msi/0", 12);
        }
        Assert.Equal(filled, arrivals.Revision);

        arrivals.Observe("/memory/dimm/2", 1);
        Assert.True(arrivals.Revision > filled);
    }

    [Fact]
    public void Hardware_hidden_for_a_while_raises_the_revision_once_when_it_is_back()
    {
        var arrivals = new HardwareArrivals();
        arrivals.Observe("/memory/dimm/2", 1);
        var before = arrivals.Revision;
        arrivals.Forget("/memory/dimm/2");
        arrivals.Forget("/memory/dimm/2");
        Assert.Equal(before, arrivals.Revision);

        arrivals.Observe("/memory/dimm/2", 1);
        arrivals.Observe("/memory/dimm/2", 1);
        Assert.Equal(before + 1, arrivals.Revision);
    }
}
