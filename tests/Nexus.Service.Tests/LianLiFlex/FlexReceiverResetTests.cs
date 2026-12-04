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
        discovery.Ports.Add(FakeFlexDiscovery.Tl(Link("0102", "inst1", "AAAA")));
        var hub = new FlexHub(discovery, _ => new FakeFlexTransport(Mac), new FlexClock().Func, null, _ => { });
        hub.Refresh();
        var resets = new List<string>();
        hub.ReceiverReset += resets.Add;

        discovery.Ports.Clear();
        discovery.Ports.Add(FakeFlexDiscovery.Tl(Link("0102", "inst1", "BBBB")));
        hub.Refresh();

        Assert.Equal(new[] { Mac, Mac }, resets);
        Assert.Equal(Mac, Assert.Single(hub.Units).Mac);
    }

    [Fact]
    public void A_steady_refresh_reports_no_reset()
    {
        var discovery = new FakeFlexDiscovery();
        discovery.Ports.Add(FakeFlexDiscovery.Tl(Link("0102", "inst1", "AAAA")));
        var hub = new FlexHub(discovery, _ => new FakeFlexTransport(Mac), new FlexClock().Func, null, _ => { });
        hub.Refresh();
        var resets = new List<string>();
        hub.ReceiverReset += resets.Add;

        hub.Refresh();

        Assert.Empty(resets);
    }

    private static string Link(string pid, string instance, string guid) => $"\\\\?\\USB#VID_43A8&PID_{pid}#{instance}#{{{guid}}}";

    [Theory]
    [InlineData("0102", "inst1", true)]
    [InlineData("0104", "inst1", false)]
    [InlineData("0105", "inst2", false)]
    [InlineData("0102", "inst2", false)]
    public void A_bus_event_reports_a_reset_only_for_the_receiver_it_names(string pid, string instance, bool expected)
    {
        var discovery = new FakeFlexDiscovery();
        discovery.Ports.Add(FakeFlexDiscovery.Tl(Link("0102", "inst1", "AAAA")));
        var hub = new FlexHub(discovery, _ => new FakeFlexTransport(Mac), new FlexClock().Func, null, _ => { });
        hub.Refresh();
        var resets = new List<string>();
        hub.ReceiverReset += resets.Add;

        hub.NoteUsbInterfaceChange(Link(pid, instance, "CCCC"));

        Assert.Equal(expected ? new[] { Mac } : System.Array.Empty<string>(), resets);
    }

    [Fact]
    public void A_disposed_hub_no_longer_hears_bus_events()
    {
        var discovery = new FakeFlexDiscovery();
        discovery.Ports.Add(FakeFlexDiscovery.Tl(Link("0102", "inst1", "AAAA")));
        var hub = new FlexHub(discovery, _ => new FakeFlexTransport(Mac), new FlexClock().Func, null, _ => { });
        hub.Refresh();
        var resets = new List<string>();
        hub.ReceiverReset += resets.Add;
        FlexUsbEvents.InterfaceChanged += hub.NoteUsbInterfaceChange;

        hub.Dispose();
        FlexUsbEvents.Dispatch(Link("0102", "inst1", "AAAA"));

        Assert.Empty(resets);
    }

    [Fact]
    public void A_throwing_subscriber_does_not_escape_the_dispatch()
    {
        static void Throw(string _) => throw new System.InvalidOperationException("boom");
        FlexUsbEvents.InterfaceChanged += Throw;
        try
        {
            FlexUsbEvents.Dispatch("x");
        }
        finally
        {
            FlexUsbEvents.InterfaceChanged -= Throw;
        }
    }
}
