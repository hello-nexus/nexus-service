using System.Linq;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Peripherals.LianLiFlex;
using Xunit;

namespace Nexus.Service.Tests.LianLiFlex;

public class FlexCoolingProviderTests
{
    private static (FlexCoolingProvider Provider, FlexHub Hub, FakeFlexTransport Tx, FlexClock Clock) Create(FakeFlexTransport? tx = null)
    {
        tx ??= new FakeFlexTransport();
        var discovery = new FakeFlexDiscovery();
        discovery.Ports.Add(FakeFlexDiscovery.Tl());
        var clock = new FlexClock();
        var hub = new FlexHub(discovery, _ => tx, clock.Func, null, _ => { });
        hub.Refresh();
        return (new FlexCoolingProvider(hub), hub, tx, clock);
    }

    [Fact]
    public void IsFlexId_matches_only_the_flex_prefix()
    {
        Assert.True(FlexCoolingProvider.IsFlexId("lianli-flex:6D1007F517E1:port0"));
        Assert.False(FlexCoolingProvider.IsFlexId("lianli-wireless:6D1007F517E1:port0"));
    }

    [Fact]
    public void One_channel_per_unit_with_rpm_floor_and_manual_mode()
    {
        var (provider, _, _, _) = Create(new FakeFlexTransport(pwm: 0x3B));
        var ch = Assert.Single(provider.GetFanChannels());
        Assert.Equal("lianli-flex:6D1007F517E1:port0", ch.Id);
        Assert.Equal(661, ch.Rpm);
        Assert.Equal(11, ch.MinDuty);
        Assert.Equal(FanModes.Manual, ch.Mode);
        Assert.Equal(23, ch.DutyPercent);
    }

    [Fact]
    public void A_receiver_echoing_the_follow_value_reads_as_auto()
    {
        var (provider, _, _, _) = Create(new FakeFlexTransport(pwm: FlexProtocol.PwmFollowMotherboard));
        Assert.Equal(FanModes.Auto, provider.GetFanChannels().Single().Mode);
    }

    [Fact]
    public void Set_and_release_drive_the_hub_duty()
    {
        var (provider, hub, tx, clock) = Create();
        provider.SetFanSpeed("lianli-flex:6D1007F517E1:port0", 60);
        clock.Now += 1000;
        hub.Tick();
        Assert.Equal(153, tx.Of(FlexProtocol.CmdSetPwm).Single()[1]);
        provider.ReleaseFan("lianli-flex:6D1007F517E1:port0");
        clock.Now += 1000;
        hub.Tick();
        Assert.Equal(6, tx.Of(FlexProtocol.CmdSetPwm).Last()[1]);
    }

    [Fact]
    public void An_rf_bound_unit_exposes_no_channel()
    {
        var (provider, _, _, _) = Create(new FakeFlexTransport(rxType: 4));
        Assert.Empty(provider.GetFanChannels());
        Assert.Empty(provider.GetAll());
    }

    [Fact]
    public void Unknown_ids_are_ignored()
    {
        var (provider, hub, tx, clock) = Create();
        provider.SetFanSpeed("lianli-flex:nonsense", 50);
        provider.SetFanSpeed("lianli-wireless:6D1007F517E1:port0", 50);
        clock.Now += 1000;
        hub.Tick();
        Assert.Empty(tx.Of(FlexProtocol.CmdSetPwm));
    }

    [Fact]
    public void Stop_hand_back_returns_a_driven_unit_to_the_header_while_its_pwm_line_is_present()
    {
        var (provider, hub, tx, clock) = Create();
        provider.SetFanSpeed("lianli-flex:6D1007F517E1:port0", 60);
        clock.Now += 1000;
        hub.Tick();
        var before = tx.Of(FlexProtocol.CmdSetPwm).Count();

        provider.HandBackForShutdown(System.TimeSpan.FromSeconds(1));

        var sent = tx.Of(FlexProtocol.CmdSetPwm).ToList();
        Assert.Equal(before + 1, sent.Count);
        Assert.Equal(FlexProtocol.BuildFollowMotherboard(), sent.Last());
    }

    [Fact]
    public void Stop_hand_back_gives_a_driven_unit_with_no_header_signal_the_safe_duty()
    {
        var (provider, hub, tx, clock) = Create();
        provider.SetFanSpeed("lianli-flex:6D1007F517E1:port0", 20);
        clock.Now += 1000;
        hub.Tick();
        tx.Info[29] = (byte)(tx.Info[29] & 0x0F);
        clock.Now += 10_000;
        hub.Tick();
        var family = hub.Units.Single().Family;

        provider.HandBackForShutdown(System.TimeSpan.FromSeconds(1));

        Assert.Equal(
            FlexProtocol.BuildSetPwm(FlexProtocol.EncodeDuty(family, ShutdownHandBack.SafeFanDuty), 4),
            tx.Of(FlexProtocol.CmdSetPwm).Last());
    }

    [Fact]
    public void Stop_hand_back_writes_nothing_to_a_unit_nexus_never_drove()
    {
        var (provider, hub, tx, clock) = Create();
        clock.Now += 1000;
        hub.Tick();

        provider.HandBackForShutdown(System.TimeSpan.FromSeconds(1));

        Assert.Empty(tx.Of(FlexProtocol.CmdSetPwm));
    }

    [Fact]
    public void Stop_hand_back_does_not_resend_a_follow_frame_already_applied()
    {
        var (provider, hub, tx, clock) = Create();
        provider.SetFanSpeed("lianli-flex:6D1007F517E1:port0", 60);
        clock.Now += 1000;
        hub.Tick();
        provider.ReleaseFan("lianli-flex:6D1007F517E1:port0");
        clock.Now += 1000;
        hub.Tick();
        var before = tx.Of(FlexProtocol.CmdSetPwm).Count();

        provider.HandBackForShutdown(System.TimeSpan.FromSeconds(1));

        Assert.Equal(before, tx.Of(FlexProtocol.CmdSetPwm).Count());
    }

    [Fact]
    public void Stop_hand_back_counts_a_duty_wanted_but_not_yet_applied_as_driven()
    {
        var (provider, hub, tx, clock) = Create();
        clock.Now += 1000;
        hub.Tick();
        // Wanted, never sent: what a receiver that rebooted its screen or a reopened link holds.
        provider.SetFanSpeed("lianli-flex:6D1007F517E1:port0", 60);

        provider.HandBackForShutdown(System.TimeSpan.FromSeconds(1));

        Assert.Equal(FlexProtocol.BuildFollowMotherboard(), tx.Of(FlexProtocol.CmdSetPwm).Single());
    }
}
