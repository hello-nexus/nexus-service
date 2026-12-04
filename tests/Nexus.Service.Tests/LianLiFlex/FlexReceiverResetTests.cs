using System.Collections.Generic;
using Nexus.Service.Peripherals.LianLiFlex;
using Xunit;

namespace Nexus.Service.Tests.LianLiFlex;

public class FlexReceiverResetTests
{
    private const string Mac = "A41F07F517E1";

    [Fact]
    public void A_receiver_that_reopens_inside_one_refresh_reports_a_reset_though_the_unit_list_is_unchanged()
    {
        var discovery = new FakeFlexDiscovery();
        discovery.Ports.Add(FakeFlexDiscovery.Tl("before"));
        var hub = new FlexHub(discovery, _ => new FakeFlexTransport(Mac), new FlexClock().Func, null, _ => { });
        hub.Refresh();
        var resets = new List<string>();
        hub.ReceiverReset += resets.Add;

        discovery.Ports.Clear();
        discovery.Ports.Add(FakeFlexDiscovery.Tl("after"));
        hub.Refresh();

        Assert.Equal(new[] { Mac, Mac }, resets);
        Assert.Equal(Mac, Assert.Single(hub.Units).Mac);
    }

    [Fact]
    public void A_steady_refresh_reports_no_reset()
    {
        var discovery = new FakeFlexDiscovery();
        discovery.Ports.Add(FakeFlexDiscovery.Tl());
        var hub = new FlexHub(discovery, _ => new FakeFlexTransport(Mac), new FlexClock().Func, null, _ => { });
        hub.Refresh();
        var resets = new List<string>();
        hub.ReceiverReset += resets.Add;

        hub.Refresh();

        Assert.Empty(resets);
    }

    [Theory]
    [InlineData("\\\\?\\USB#VID_43A8&PID_0102#a&26b4f73e&0&4#{a5dcbf10-6530-11d2-901f-00c04fb951ed}", true)]
    [InlineData("\\\\?\\USB#VID_1A86&PID_8091#9&6B7196C&0&4#{a5dcbf10-6530-11d2-901f-00c04fb951ed}", false)]
    public void A_bus_event_for_the_receiver_vendor_reports_a_reset_for_every_unit_it_serves(string link, bool expected)
    {
        var discovery = new FakeFlexDiscovery();
        discovery.Ports.Add(FakeFlexDiscovery.Tl());
        var hub = new FlexHub(discovery, _ => new FakeFlexTransport(Mac), new FlexClock().Func, null, _ => { });
        hub.Refresh();
        var resets = new List<string>();
        hub.ReceiverReset += resets.Add;

        hub.NoteUsbInterfaceChange(link);

        Assert.Equal(expected ? new[] { Mac } : System.Array.Empty<string>(), resets);
    }
}
