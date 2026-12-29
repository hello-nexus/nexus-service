using System;
using System.Linq;
using System.Collections.Generic;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;
using RgbColor = Nexus.Service.Peripherals.Hyte.Np50.RgbColor;

namespace Nexus.Service.Tests.LianLiWireless;

/// <summary>
/// Drives Slv3Hub against a fake TX/RX pair that models the RX device-list
/// report as a function of what the TX has been sent, so the bind/unbind
/// state machine converges (or fails to) exactly as it would against real
/// firmware: a bind/unbind frame takes effect on the fake network, and the
/// hub only sees it on its NEXT device-list refresh, matching the two-tick
/// convergence the fake network models.
/// </summary>
public partial class Slv3HubTests
{
    private static readonly byte[] FanMac = Convert.FromHexString("112233445566");

    // Slv3OpenException reads "held by another app" per OS: EBUSY on Linux, ERROR_ACCESS_DENIED elsewhere.
    private static readonly int BusyOpenError = OperatingSystem.IsLinux() ? 16 : 5;

    [Fact]
    public void EnsureConnected_learns_master_mac()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        Assert.True(hub.State.IsConnected);
        Assert.Equal(Convert.ToHexString(net.MasterMac), hub.State.MasterMac);
        Assert.Equal(Slv3LinkStatus.Ok, hub.State.LinkStatus);
    }

    [Fact]
    public void A_bound_screen_without_a_saved_setting_is_scaled_from_the_default_brightness()
    {
        var calls = new List<(string Key, int Slider)>();
        var hub = new Slv3Hub(new RoleDiscovery(), _ => new SilentTransport(Slv3DongleRole.Tx))
        {
            ScheduleScale = (key, slider) =>
            {
                calls.Add((key, slider));
                return slider / 2;
            },
        };
        var saved = new Dictionary<string, Slv3AioScreen> { ["AA"] = Slv3Protocol.AioScreenFrom(80, 0, "#FFFFFF", "#FFFFFF", "#FFFFFF", true, true, true, true, false) };

        var scaled = hub.ScaleAios(new[] { "AA", "BB" }, saved);

        Assert.Equal(new[] { "AA", "BB" }, calls.Select(c => c.Key));
        Assert.Equal(Slv3AioScreen.Default.Brightness, calls[1].Slider);
        Assert.Equal(40, scaled!["AA"]);
        Assert.Equal(Slv3AioScreen.Default.Brightness / 2, scaled["BB"]);
        Assert.DoesNotContain("CC", scaled.Keys);
    }

    // The device page renders the disconnected reason from LinkStatus, so each
    // way a connect attempt can fail has to leave its own value behind.
    [Fact]
    public void EnsureConnected_reports_none_when_neither_dongle_enumerates()
    {
        var hub = new Slv3Hub(new RoleDiscovery(), _ => new SilentTransport(Slv3DongleRole.Tx));

        Assert.False(hub.EnsureConnected());
        Assert.Equal(Slv3LinkStatus.None, hub.State.LinkStatus);
    }

    [Fact]
    public void EnsureConnected_reports_txMissing_when_only_the_receiver_enumerates()
    {
        var hub = new Slv3Hub(new RoleDiscovery(Slv3DongleRole.Rx), port => new SilentTransport(port.Role));

        Assert.False(hub.EnsureConnected());
        Assert.Equal(Slv3LinkStatus.TxMissing, hub.State.LinkStatus);
    }

    [Fact]
    public void EnsureConnected_reports_rxMissing_when_only_the_transmitter_enumerates()
    {
        var hub = new Slv3Hub(new RoleDiscovery(Slv3DongleRole.Tx), port => new SilentTransport(port.Role));

        Assert.False(hub.EnsureConnected());
        Assert.Equal(Slv3LinkStatus.RxMissing, hub.State.LinkStatus);
    }

    [Fact]
    public void EnsureConnected_reports_busy_when_another_app_holds_the_dongle()
    {
        var hub = new Slv3Hub(
            new RoleDiscovery(Slv3DongleRole.Tx, Slv3DongleRole.Rx),
            _ => throw new Slv3OpenException("open failed for fake-tx", BusyOpenError));

        Assert.False(hub.EnsureConnected());
        Assert.Equal(Slv3LinkStatus.Busy, hub.State.LinkStatus);
    }

    [Fact]
    public void EnsureConnected_reports_openFailed_on_any_other_open_error()
    {
        var hub = new Slv3Hub(
            new RoleDiscovery(Slv3DongleRole.Tx, Slv3DongleRole.Rx),
            _ => throw new Slv3OpenException("WinUsb_Initialize failed for fake-tx: 31", 31));

        Assert.False(hub.EnsureConnected());
        Assert.Equal(Slv3LinkStatus.OpenFailed, hub.State.LinkStatus);
    }

    [Fact]
    public void EnsureConnected_withholds_noResponse_until_the_channel_scan_is_exhausted()
    {
        var hub = new Slv3Hub(
            new RoleDiscovery(Slv3DongleRole.Tx, Slv3DongleRole.Rx),
            port => new SilentTransport(port.Role));

        // One attempt probes a slice of the ~39-channel order. A dongle parked
        // on a channel this attempt never reached is not an unresponsive one, so
        // the hardware-blaming reason waits for a full pass.
        Assert.False(hub.EnsureConnected());
        Assert.Equal(Slv3LinkStatus.Unknown, hub.State.LinkStatus);

        for (var attempt = 0; attempt < Slv3Protocol.ChannelScanOrder().Length; attempt++)
        {
            if (hub.State.LinkStatus == Slv3LinkStatus.NoResponse)
            {
                break;
            }
            Assert.False(hub.EnsureConnected());
        }

        Assert.Equal(Slv3LinkStatus.NoResponse, hub.State.LinkStatus);
    }

    [Fact]
    public void Disconnect_drops_the_ok_status_so_it_never_outlives_the_link()
    {
        var (hub, _, _, _) = CreateConnectedHub();
        Assert.Equal(Slv3LinkStatus.Ok, hub.State.LinkStatus);

        // The worker tears the link down without a connect attempt (control gate
        // turned off), so nothing would recompute a stale 'ok'.
        hub.Disconnect();

        Assert.False(hub.State.IsConnected);
        Assert.Equal(Slv3LinkStatus.Unknown, hub.State.LinkStatus);
    }

    [Fact]
    public void A_failed_connect_keeps_its_own_reason_through_teardown()
    {
        var hub = new Slv3Hub(
            new RoleDiscovery(Slv3DongleRole.Tx, Slv3DongleRole.Rx),
            _ => throw new Slv3OpenException("open failed for fake-tx", BusyOpenError));

        Assert.False(hub.EnsureConnected());
        Assert.Equal(Slv3LinkStatus.Busy, hub.State.LinkStatus);
    }

    [Fact]
    public void DriveTick_surfaces_discovered_fan_as_unbound()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });

        Assert.True(hub.DriveTick());

        var fan = Assert.Single(hub.State.Fans);
        Assert.Equal(Convert.ToHexString(FanMac), fan.Mac);
        Assert.False(fan.BoundToUs);
    }

    [Fact]
    public void DriveTick_surfaces_more_than_one_page_of_fans()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        // 12 bound chains > one 10-record device-list page. A single-page poll
        // truncates the overflow, so those chains vanish from the list and can't
        // be seen, paired, or confirm a bind (the "many sets" report). The poll
        // must request a second page.
        const int fanCount = 12;
        for (var i = 0; i < fanCount; i++)
        {
            var mac = new byte[6];
            mac[5] = (byte)(0x10 + i);
            net.Fans.Add(new SimulatedFan { Mac = mac, MasterMac = net.MasterMac, RxType = (byte)(i + 1) });
        }

        // First poll seeds pageCount from a zero count (one page, so it still sees
        // only 10); the reported count then tunes the next poll up to two pages.
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        Assert.Equal(fanCount, hub.State.Fans.Length);
        Assert.All(hub.State.Fans, f => Assert.True(f.BoundToUs));
    }

    [Fact]
    public void Transient_empty_poll_keeps_a_multi_page_fan_list_whole()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        const int fanCount = 12;
        for (var i = 0; i < fanCount; i++)
        {
            var mac = new byte[6];
            mac[5] = (byte)(0x10 + i);
            net.Fans.Add(new SimulatedFan { Mac = mac, MasterMac = net.MasterMac, RxType = (byte)(i + 1) });
        }
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Equal(fanCount, hub.State.Fans.Length);

        // A transient empty poll (RF hiccup) is debounced - it must not reset the
        // learned page count, or the recovery poll would request one page and
        // re-truncate the list back to 10.
        var saved = net.Fans.ToArray();
        net.Fans.Clear();
        Assert.True(hub.DriveTick());
        Assert.Equal(fanCount, hub.State.Fans.Length);   // debounce holds the list

        net.Fans.AddRange(saved);
        Assert.True(hub.DriveTick());
        Assert.Equal(fanCount, hub.State.Fans.Length);   // recovery poll stays 2 pages
    }

    [Fact]
    public void A_fan_connected_by_USB_is_listed_flagged_and_never_commanded_until_bound()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        hub.WiredOwned = mac => string.Equals(mac, Convert.ToHexString(FanMac), StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < 6; i++)
        {
            Assert.True(hub.DriveTick());
        }
        var fan = hub.State.Fans[0];
        Assert.True(fan.WiredOwned);
        Assert.True(fan.UsbConnected);
        Assert.False(fan.BoundToUs);
        var mac = Convert.ToHexString(FanMac);
        Assert.False(hub.SetPortDuty(mac, 0, 50));
        Assert.False(hub.Identify(mac));
        Assert.False(hub.ResetChain(mac));
        Assert.False(hub.SendRgbFrame(mac, new RgbColor[26], 100, 30, out _));
        Assert.False(hub.Unbind(mac, out _));
    }

    [Fact]
    public void A_wired_fan_that_is_bound_to_the_radio_is_driven_by_the_radio_and_can_be_released()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());
        Assert.True(hub.State.Fans[0].BoundToUs);

        var mac = Convert.ToHexString(FanMac);
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        Assert.True(hub.DriveTick());
        Assert.True(hub.State.Fans[0].RadioDrivesUsb);
        Assert.False(hub.State.Fans[0].WiredOwned);
        Assert.False(hub.State.Fans[0].UsbConnected);
        Assert.True(hub.SetPortDuty(mac, 0, 50));
        Assert.True(ManualBind(hub, mac, out _));
        hub.SetLockBoundDevices(false);
        Assert.True(hub.Unbind(mac, out var error), error);
        for (var i = 0; i < 4; i++)
        {
            Assert.True(hub.DriveTick());
        }
        Assert.False(hub.State.Fans[0].BoundToUs);
        Assert.True(hub.State.Fans[0].WiredOwned);
        Assert.False(hub.State.Fans[0].RadioDrivesUsb);
    }

    [Fact]
    public void A_release_of_a_wired_fan_whose_first_frame_was_lost_is_repeated_on_the_next_polls()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        var fan = new SimulatedFan { Mac = FanMac };
        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());
        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());
        Assert.True(hub.State.Fans[0].BoundToUs);

        var mac = Convert.ToHexString(FanMac);
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        hub.SetLockBoundDevices(false);
        net.Fans.Clear();
        Assert.True(hub.Unbind(mac, out var error), error);
        Assert.True(hub.DriveTick());
        Assert.True(hub.State.Fans[0].BoundToUs);

        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.False(hub.State.Fans[0].BoundToUs);
    }

    [Fact]
    public void A_release_of_a_wired_fan_that_never_lets_go_is_given_up_after_a_bounded_number_of_polls()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        var fan = new SimulatedFan { Mac = FanMac };
        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());
        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());

        var mac = Convert.ToHexString(FanMac);
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        hub.SetLockBoundDevices(false);
        net.Fans.Clear();
        Assert.True(hub.Unbind(mac, out _));
        for (var i = 0; i < Slv3Hub.WiredReleaseMaxSends + 5; i++)
        {
            Assert.True(hub.DriveTick());
        }

        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.True(hub.State.Fans[0].BoundToUs);
    }

    [Theory]
    [InlineData(Slv3Hub.WiredReleaseMaxSends - 2, false)]
    [InlineData(Slv3Hub.WiredReleaseMaxSends - 1, true)]
    public void A_wired_release_sends_exactly_the_cap_of_frames_the_first_one_included(int ticksAway, bool stillBound)
    {
        var (hub, net, _, _) = CreateConnectedHub();
        var fan = new SimulatedFan { Mac = FanMac };
        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());
        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        hub.SetLockBoundDevices(false);
        net.Fans.Clear();
        Assert.True(hub.Unbind(mac, out _));
        for (var i = 0; i < ticksAway; i++)
        {
            Assert.True(hub.DriveTick());
        }

        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Equal(stillBound, hub.State.Fans[0].BoundToUs);
    }

    [Fact]
    public void Bind_converges_on_the_first_tick_via_the_immediate_frame()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        // Bind() sends the first bind frame itself; the next poll confirms.
        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());
        Assert.True(hub.State.Fans[0].BoundToUs);
        Assert.Equal(1, hub.State.Fans[0].Slot);
    }

    [Fact]
    public void Bind_converges_via_tick_resend_when_the_immediate_frame_is_lost()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        var fan = new SimulatedFan { Mac = FanMac };
        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());

        // Fan drops off the RF network (beacon starved): the merged device list
        // still carries it, so Bind() is accepted, but the immediate frame is
        // lost (nothing on the fake network to apply it to).
        net.Fans.Clear();
        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());
        Assert.False(hub.State.Fans[0].BoundToUs);

        // Fan reappears; the pending op's per-tick re-send binds it.
        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.True(hub.State.Fans[0].BoundToUs);
        Assert.Equal(1, hub.State.Fans[0].Slot);
    }

    [Fact]
    public void Unbind_converges_once_device_list_confirms()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.State.Fans[0].BoundToUs);

        Assert.True(ManualUnbind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        Assert.False(hub.State.Fans[0].BoundToUs);
        Assert.Equal("", hub.State.Fans[0].MasterMac);
    }

    [Fact]
    public void Bind_on_already_bound_fan_does_not_reassign_slot()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 5 });
        Assert.True(hub.DriveTick());
        Assert.Equal(5, hub.State.Fans[0].Slot);

        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        Assert.Equal(5, hub.State.Fans[0].Slot);
    }

    [Fact]
    public void Bind_rejects_mac_never_seen_in_device_list()
    {
        var (hub, _, _, _) = CreateConnectedHub();
        Assert.False(ManualBind(hub, Convert.ToHexString(FanMac)));
    }

    private static readonly byte[] OtherMasterMac = Convert.FromHexString("0102030405FF");

    // Hub plus a saved owned list the test can inspect; the clock is injected for expiry.
    private static (Slv3Hub Hub, FakeSlv3Network Net, FakeTxTransport Tx, Dictionary<string, int> Saved, ManualClock Clock) CreateOwnershipHub(
        Dictionary<string, int>? initial = null)
    {
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs);
        var saved = new Dictionary<string, int>(initial ?? new());
        hub.OwnedDevicesLoad = () => new Dictionary<string, int>(saved);
        hub.OwnedDevicesSave = owned =>
        {
            saved.Clear();
            foreach (var (mac, slot) in owned)
            {
                saved[mac] = slot;
            }
        };
        return (hub, net, tx, saved, clock);
    }

    private const int SettledPolls = 20;

    private static void Ticks(Slv3Hub hub, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Assert.True(hub.DriveTick());
        }
    }

    [Fact]
    public void Devices_seen_bound_to_our_master_seed_the_owned_list_with_their_slot()
    {
        var (hub, net, _, saved, _) = CreateOwnershipHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 });
        net.Fans.Add(new SimulatedFan { Mac = Convert.FromHexString("A1A2A3A4A5A6"), MasterMac = OtherMasterMac, RxType = 2 });

        Ticks(hub, 1);

        Assert.Equal(new Dictionary<string, int> { [Convert.ToHexString(FanMac)] = 4 }, saved);
    }

    [Fact]
    public void Explicit_unbind_removes_the_device_and_it_is_not_rebound()
    {
        var (hub, net, tx, saved, _) = CreateOwnershipHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 2 });
        Ticks(hub, SettledPolls);
        Assert.Single(saved);

        Assert.True(ManualUnbind(hub, Convert.ToHexString(FanMac)));
        Ticks(hub, 3);
        tx.SentFrames.Clear();
        Ticks(hub, 3);

        Assert.Empty(saved);
        Assert.False(hub.State.Fans[0].BoundToUs);
        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void Unowned_unbound_device_is_not_bound()
    {
        var (hub, net, tx, _, _) = CreateOwnershipHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });

        Ticks(hub, 3);

        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void Owned_device_on_our_master_but_a_stale_channel_is_retargeted_keeping_its_slot()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, _, _, _) = CreateOwnershipHub(new() { [mac] = 4 });
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4, Channel = 11 });

        Ticks(hub, 2);

        Assert.Equal(Slv3Protocol.DefaultChannel, hub.State.Fans[0].Channel);
        Assert.Equal(4, hub.State.Fans[0].Slot);
    }

    [Fact]
    public void A_wired_fan_bound_to_us_is_steered_back_by_reconcile_with_the_lock_on()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, _, _, _) = CreateOwnershipHub(new() { [mac] = 4 });
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4, Channel = 11 });

        Ticks(hub, 2);

        Assert.True(hub.State.Fans[0].RadioDrivesUsb);
        Assert.Equal(Slv3Protocol.DefaultChannel, hub.State.Fans[0].Channel);
        Assert.Equal(4, hub.State.Fans[0].Slot);
    }

    [Fact]
    public void A_wired_fan_not_bound_to_us_is_left_alone_by_reconcile()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, _, _) = CreateOwnershipHub(new() { [mac] = 4 });
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, RxType = 254, Channel = 11 });
        tx.SentFrames.Clear();

        Ticks(hub, 3);

        Assert.Equal(0, CountBindFrames(tx));
        Assert.Equal(11, hub.State.Fans[0].Channel);
    }

    // A unit that was on the radio, then arrives on USB: the receiver reset the tests model.
    private static (Slv3Hub Hub, FakeSlv3Network Net, FakeTxTransport Tx, Dictionary<string, int> Saved, ManualClock Clock, SimulatedFan Fan, Action Arrive) BoundUnitThatCanArriveOnUsb()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, saved, clock) = CreateOwnershipHub(new() { [mac] = 4 });
        var wired = false;
        hub.WiredOwned = m => wired && string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 };
        net.Fans.Add(fan);
        Ticks(hub, 2);
        Assert.True(hub.State.Fans[0].BoundToUs);
        tx.SentFrames.Clear();
        return (hub, net, tx, saved, clock, fan, () =>
        {
            wired = true;
            fan.MasterMac = new byte[6];
            fan.RxType = 254;
        });
    }

    [Fact]
    public void A_usb_unit_that_was_ours_and_reports_no_master_after_a_receiver_reset_is_bound_again()
    {
        var (hub, net, tx, saved, _, _, arrive) = BoundUnitThatCanArriveOnUsb();
        arrive();
        Ticks(hub, 3);

        Assert.True(CountBindFrames(tx) >= 1);
        Assert.True(hub.State.Fans[0].BoundToUs);
        Assert.Equal(4, hub.State.Fans[0].Slot);
        Assert.Equal(4, saved[Convert.ToHexString(FanMac)]);
    }

    [Fact]
    public void A_usb_unit_that_reports_another_master_after_a_reset_is_left_alone()
    {
        var (hub, net, tx, _, _, fan, arrive) = BoundUnitThatCanArriveOnUsb();
        arrive();
        fan.MasterMac = OtherMasterMac;
        fan.RxType = 2;
        Ticks(hub, 5);

        Assert.Equal(0, CountBindFrames(tx));
        Assert.False(hub.State.Fans[0].BoundToUs);
    }

    [Fact]
    public void A_usb_unit_the_user_unbound_is_not_bound_again_by_a_reset()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, _, _, fan, arrive) = BoundUnitThatCanArriveOnUsb();
        hub.SetLockBoundDevices(false);
        Assert.True(hub.Unbind(mac, out var error), error);
        Ticks(hub, 4);
        Assert.False(hub.State.Fans[0].BoundToUs);
        tx.SentFrames.Clear();

        arrive();
        Ticks(hub, 5);

        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void A_usb_unit_unbound_from_lconnect_with_no_arrival_or_rx_reopen_is_not_bound_again()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, _, _) = CreateOwnershipHub(new() { [mac] = 4 });
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 };
        net.Fans.Add(fan);
        Ticks(hub, 2);
        Assert.True(hub.State.Fans[0].BoundToUs);
        tx.SentFrames.Clear();

        fan.MasterMac = new byte[6];
        fan.RxType = 254;
        Ticks(hub, 5);

        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void A_unit_released_elsewhere_before_a_later_usb_replug_is_not_bound_again()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, _, _) = CreateOwnershipHub(new() { [mac] = 4 });
        var wired = false;
        hub.WiredOwned = m => wired && string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 };
        net.Fans.Add(fan);
        Ticks(hub, 2);
        Assert.True(hub.State.Fans[0].BoundToUs);

        // Released from another app while still on the radio, then replugged by USB inside the reset window.
        fan.MasterMac = new byte[6];
        fan.RxType = 254;
        Ticks(hub, 3);
        tx.SentFrames.Clear();
        wired = true;
        Ticks(hub, 5);

        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void An_unbound_report_long_after_the_usb_arrival_is_not_tied_to_it()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, _, clock) = CreateOwnershipHub(new() { [mac] = 4 });
        var wired = false;
        hub.WiredOwned = m => wired && string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 };
        net.Fans.Add(fan);
        Ticks(hub, 2);
        // The unit arrives on USB still bound; the unbind comes well after the reset window.
        wired = true;
        Ticks(hub, 2);
        clock.AdvanceMs(Slv3Hub.RebindResetWindowMs + 1_000);
        tx.SentFrames.Clear();
        fan.MasterMac = new byte[6];
        fan.RxType = 254;
        Ticks(hub, 5);

        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void An_rx_reopen_from_a_busy_spell_is_not_a_reset_for_a_usb_unit_that_reports_unbound()
    {
        var mac = Convert.ToHexString(FanMac);
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var rxOpens = 0;
        var hub = new Slv3Hub(new FakeDiscovery(), port =>
        {
            if (port.Role == Slv3DongleRole.Tx) return tx;
            rxOpens++;
            return rx;
        }, clock.NowMs) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        hub.OwnedDevicesLoad = () => new Dictionary<string, int> { [mac] = 4 };
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 };
        net.Fans.Add(fan);
        Ticks(hub, 2);

        rx.BusyReads = true;
        for (var i = 0; i < 121; i++)
        {
            clock.AdvanceMs(5_000);
            Assert.True(hub.PollTick());
        }
        Assert.True(rxOpens >= 2);
        rx.BusyReads = false;
        tx.SentFrames.Clear();
        fan.MasterMac = new byte[6];
        fan.RxType = 254;
        Ticks(hub, 3);

        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void A_receiver_arrival_reported_from_the_usb_side_ties_an_unbound_report_to_a_reset()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, _, _) = CreateOwnershipHub(new() { [mac] = 4 });
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 };
        net.Fans.Add(fan);
        Ticks(hub, 2);
        tx.SentFrames.Clear();

        // Steadily USB-owned, so no record transition: only the USB side saw the replug.
        hub.NoteWiredArrival(mac);
        fan.MasterMac = new byte[6];
        fan.RxType = 254;
        Ticks(hub, 3);

        Assert.True(CountBindFrames(tx) >= 1);
    }

    [Fact]
    public void A_unit_whose_record_left_the_list_during_a_replug_and_returns_unbound_is_an_arrival()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, _, clock) = CreateOwnershipHub(new() { [mac] = 4 });
        var wired = false;
        hub.WiredOwned = m => wired && string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 };
        net.Fans.Add(fan);
        Ticks(hub, 2);
        wired = true;
        Ticks(hub, 2);

        // The unit vanishes long enough for its record to expire, then returns unbound, USB-owned throughout.
        net.Fans.Clear();
        for (var i = 0; i < 60; i++)
        {
            clock.AdvanceMs(1_000);
            Assert.True(hub.DriveTick());
        }
        Assert.Empty(hub.State.Fans);
        fan.MasterMac = new byte[6];
        fan.RxType = 254;
        net.Fans.Add(fan);
        tx.SentFrames.Clear();
        Ticks(hub, 4);

        Assert.True(CountBindFrames(tx) >= 1);
    }

    [Fact]
    public void A_usb_unit_that_keeps_losing_its_binding_is_rebound_three_times_an_hour_then_left_alone()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, _, clock) = CreateOwnershipHub(new() { [mac] = 4 });
        var wired = false;
        hub.WiredOwned = m => wired && string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 };
        net.Fans.Add(fan);
        Ticks(hub, 2);

        for (var cycle = 1; cycle <= 4; cycle++)
        {
            wired = false;
            Ticks(hub, 1);
            tx.SentFrames.Clear();
            wired = true;
            fan.MasterMac = new byte[6];
            fan.RxType = 254;
            Ticks(hub, 3);
            Assert.Equal(cycle <= 3, CountBindFrames(tx) >= 1);
            Assert.Equal(cycle <= 3, hub.State.Fans[0].BoundToUs);
            if (cycle > 3)
            {
                break;
            }
            clock.AdvanceMs(30_000);
        }
    }

    [Fact]
    public void A_usb_unit_this_hub_unbound_itself_is_not_bound_again_by_a_reset()
    {
        // Two wired units on one slot with the lock off: the hub unbinds the loser for the conflict.
        var macA = Convert.ToHexString(FanMac);
        var otherMac = Convert.FromHexString("A1A2A3A4A5A6");
        var macB = Convert.ToHexString(otherMac);
        var (hub, net, tx, _, _) = CreateOwnershipHub();
        var wired = false;
        hub.WiredOwned = m => wired;
        var a = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 };
        var b = new SimulatedFan { Mac = otherMac, MasterMac = net.MasterMac, RxType = 4 };
        net.Fans.Add(a);
        net.Fans.Add(b);
        hub.SetLockBoundDevices(false);
        Ticks(hub, 2);
        wired = true;
        Ticks(hub, 12);
        var unbound = net.Fans.Find(f => Slv3Protocol.MacIsZero(f.MasterMac));
        Assert.NotNull(unbound);
        tx.SentFrames.Clear();

        // A reset arrives for the unbound one; it must stay unbound.
        wired = false;
        Ticks(hub, 1);
        wired = true;
        Ticks(hub, 5);

        Assert.True(Slv3Protocol.MacIsZero(unbound!.MasterMac));
        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void A_rebind_a_usb_unit_never_takes_is_resent_every_three_seconds_and_given_up_after_the_pending_timeout()
    {
        var (hub, net, tx, _, clock, fan, arrive) = BoundUnitThatCanArriveOnUsb();
        arrive();
        fan.IgnoresBind = true;
        var elapsed = 0L;
        void Run(long ms)
        {
            for (var end = elapsed + ms; elapsed < end; elapsed += 1_000)
            {
                clock.AdvanceMs(1_000);
                Assert.True(hub.DriveTick());
            }
        }

        Run(10_000);
        var early = CountBindFrames(tx);
        // The first frame goes out at once, then one per resend period.
        Assert.InRange(early, 3, 5);

        Run(Slv3Hub.PendingOpTimeoutMs + 5_000);
        var atGiveUp = CountBindFrames(tx);
        Assert.True(atGiveUp > early);
        Run(60_000);
        Assert.Equal(atGiveUp, CountBindFrames(tx));
    }

    [Fact]
    public void A_usb_unit_not_seen_bound_to_us_in_this_session_is_not_rebound_from_the_saved_list_alone()
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, _, _) = CreateOwnershipHub(new() { [mac] = 4 });
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, RxType = 254 });
        tx.SentFrames.Clear();

        Ticks(hub, 5);

        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void Uploads_and_sequenced_commands_reach_a_wired_fan_bound_to_us_and_never_one_that_is_not()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        Assert.False(hub.SendRgbFrame(mac, new RgbColor[26], 100, 30, out _));
        Assert.False(hub.SetMotherboardArgb(mac, true));

        hub.WiredOwned = null;
        Assert.True(ManualBind(hub, mac));
        Assert.True(hub.DriveTick());
        hub.WiredOwned = m => string.Equals(m, mac, StringComparison.OrdinalIgnoreCase);
        Assert.True(hub.State.Fans[0].BoundToUs);
        Assert.True(hub.SendRgbFrame(mac, new RgbColor[26], 100, 30, out _));
        Assert.True(hub.SetMotherboardArgb(mac, true));
    }

    [Fact]
    public void SetChannel_retargets_every_bound_device_to_the_new_channel()
    {
        var (hub, net, _, _, _) = CreateOwnershipHub();
        var other = Convert.FromHexString("A1A2A3A4A5A6");
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1 });
        net.Fans.Add(new SimulatedFan { Mac = other, MasterMac = net.MasterMac, RxType = 2 });
        Ticks(hub, 1);

        Assert.True(hub.SetChannel(21));
        Ticks(hub, 3);

        Assert.All(hub.State.Fans, f => Assert.Equal(21, f.Channel));
        Assert.Equal(new[] { 1, 2 }, Array.ConvertAll(hub.State.Fans, f => f.Slot));
    }

    [Fact]
    public void Bind_persists_ownership_at_request_time()
    {
        var (hub, net, _, saved, _) = CreateOwnershipHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, IgnoresBind = true });
        Ticks(hub, 1);

        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));

        Assert.Equal(1, saved[Convert.ToHexString(FanMac)]);
    }

    [Fact]
    public void Phantom_zeroed_copy_of_a_real_strimer_is_never_listed_or_owned()
    {
        var real = Convert.FromHexString("64F271E566E1");
        var phantom = Convert.FromHexString("6400000066E1");
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var saved = new Dictionary<string, int>();
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx);
        hub.OwnedDevicesSave = owned =>
        {
            saved.Clear();
            foreach (var (mac, slot) in owned) saved[mac] = slot;
        };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = real, MasterMac = net.MasterMac, RxType = 1, DevType = 2, FanCount = 0 });
        Ticks(hub, SettledPolls);
        net.Fans.Add(new SimulatedFan { Mac = phantom, MasterMac = net.MasterMac, RxType = 1, DevType = 2, FanCount = 0 });
        tx.SentFrames.Clear();

        Ticks(hub, SettledPolls);

        Assert.Single(hub.State.Fans);
        Assert.Equal(new Dictionary<string, int> { [Convert.ToHexString(real)] = 1 }, saved);
        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void A_new_chain_needs_three_sightings_to_be_listed()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx);
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });

        Ticks(hub, 2);
        Assert.Empty(hub.State.Fans);
        Ticks(hub, 1);
        Assert.Single(hub.State.Fans);
    }

    private static int ResetFrames(FakeTxTransport tx) => tx.SentFrames.FindAll(f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother).Count;

    private static int ResetFrames(FakeRxTransport rx) => rx.SentFrames.FindAll(f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother).Count;

    [Fact]
    public void IsConnected_stays_true_through_an_rx_reset_and_reopen()
    {
        var (hub, net, tx, rx, rxOpens) = CreateConnectedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        rx.FailReads = true;
        for (var i = 0; i < 5; i++)
        {
            Assert.True(hub.DriveTick());
            Assert.True(hub.IsConnected);
        }
        Assert.Equal(1, ResetFrames(tx));

        rx.FailReads = false;
        Assert.True(hub.DriveTick());
        Assert.Equal(2, rxOpens());
        Assert.True(hub.IsConnected);
    }

    [Fact]
    public void IsConnected_stays_true_through_a_tx_reset_and_reopen()
    {
        var net = new FakeSlv3Network();
        var rx = new FakeRxTransport(net);
        var failTx = true;
        var opened = 0;
        FakeTxTransport? firstTx = null;
        var hub = new Slv3Hub(new FakeDiscovery(), port =>
        {
            if (port.Role != Slv3DongleRole.Tx) return rx;
            opened++;
            var tx = new FakeTxTransport(net) { MasterChannel = failTx && opened > 1 ? (byte)99 : Slv3Protocol.DefaultChannel };
            firstTx ??= tx;
            return tx;
        }) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        firstTx!.Dead = true;

        for (var i = 0; i < 6; i++)
        {
            Assert.True(hub.PollTick());
            Assert.True(hub.IsConnected);
        }
        Assert.Equal(1, ResetFrames(rx));
        failTx = false;
        Assert.True(hub.PollTick());
        Assert.True(hub.IsConnected);
    }

    [Fact]
    public void An_rx_that_never_re_enumerates_is_reset_again_on_backoff_then_surfaced_as_missing()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var discovery = new ToggleDiscovery();
        var hub = new Slv3Hub(discovery, port => port.Role == Slv3DongleRole.Tx ? tx : rx, clock.NowMs) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        rx.FailReads = true;
        for (var i = 0; i < 5; i++) Assert.True(hub.DriveTick());
        Assert.Equal(1, ResetFrames(tx));
        discovery.RxPresent = false;

        void Run(int seconds)
        {
            for (var i = 0; i < seconds; i++)
            {
                clock.AdvanceMs(1_000);
                Assert.True(hub.PollTick());
            }
        }

        Run(4);
        Assert.Equal(1, ResetFrames(tx));
        Run(2);
        Assert.Equal(2, ResetFrames(tx));
        Run(10);
        Assert.Equal(3, ResetFrames(tx));
        Assert.True(hub.IsConnected);
        Assert.NotEqual(Slv3LinkStatus.RxMissing, hub.State.LinkStatus);

        Run(16);
        Assert.Equal(Slv3LinkStatus.RxMissing, hub.State.LinkStatus);
        Assert.True(hub.IsConnected);
    }

    [Fact]
    public void A_tx_that_never_re_enumerates_is_reset_via_the_rx_on_backoff_then_surfaced_as_missing()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var discovery = new ToggleDiscovery();
        var hub = new Slv3Hub(discovery, port => port.Role == Slv3DongleRole.Tx ? tx : rx, clock.NowMs) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        tx.Dead = true;
        discovery.TxPresent = false;

        void Run(int seconds)
        {
            for (var i = 0; i < seconds; i++)
            {
                clock.AdvanceMs(1_000);
                Assert.True(hub.PollTick());
            }
        }

        Run(4);
        Assert.Equal(0, ResetFrames(rx));
        Run(1);
        Assert.Equal(1, ResetFrames(rx));
        Run(5);
        Assert.Equal(2, ResetFrames(rx));
        Assert.True(hub.IsConnected);

        Run(26);
        Assert.Equal(Slv3LinkStatus.TxMissing, hub.State.LinkStatus);
        Assert.True(hub.IsConnected);
    }

    [Fact]
    public void An_rx_that_enumerates_but_fails_to_open_is_retried_on_the_backoff_only()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var rxThrows = false;
        var rxAttempts = 0;
        var hub = new Slv3Hub(new FakeDiscovery(), port =>
        {
            if (port.Role == Slv3DongleRole.Tx) return tx;
            if (rxThrows)
            {
                rxAttempts++;
                throw new InvalidOperationException("open refused");
            }
            return rx;
        }, clock.NowMs) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        rxThrows = true;
        rx.FailReads = true;
        for (var i = 0; i < 5; i++) Assert.True(hub.DriveTick());

        for (var i = 0; i < 10; i++) Assert.True(hub.PollTick());
        Assert.Equal(1, rxAttempts);
        clock.AdvanceMs(5_000);
        for (var i = 0; i < 10; i++) Assert.True(hub.PollTick());
        Assert.Equal(2, rxAttempts);
        clock.AdvanceMs(5_000);
        for (var i = 0; i < 10; i++) Assert.True(hub.PollTick());
        Assert.Equal(2, rxAttempts);
        clock.AdvanceMs(5_000);
        for (var i = 0; i < 10; i++) Assert.True(hub.PollTick());
        Assert.Equal(3, rxAttempts);
        Assert.Single(hub.State.Fans);
    }

    private static void ZeroMasterFor(Slv3Hub hub, SimulatedFan fan, byte[] ours, int polls)
    {
        fan.MasterMac = new byte[6];
        Ticks(hub, polls);
        fan.MasterMac = ours;
    }

    [Fact]
    public async System.Threading.Tasks.Task Suspend_skips_a_send_while_the_hub_lock_is_held_elsewhere()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx)
        {
            ConfirmNewChains = false,
            SleepMs = _ => { },
            SuspendLockWaitMs = 20,
        };
        Assert.True(hub.EnsureConnected());
        using var entered = new System.Threading.ManualResetEventSlim();
        using var release = new System.Threading.ManualResetEventSlim();
        var armed = true;
        tx.OnSend = _ =>
        {
            if (armed)
            {
                armed = false;
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };
        var holder = System.Threading.Tasks.Task.Run(() => hub.DriveTick());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var before = tx.SentFrames.Count;

        await hub.OnSystemSuspending();
        var duringHold = tx.SentFrames.Count;
        release.Set();

        Assert.Equal(before, duringHold);
        Assert.True(await holder);
    }

    private static byte[] Corrupted(byte[] master, int index, byte xor)
    {
        var copy = (byte[])master.Clone();
        copy[index] ^= xor;
        return copy;
    }

    private static List<byte[]> BindFramesAt(FakeTxTransport tx, byte channel, byte rx) => tx.SentFrames.FindAll(f =>
        f.Length >= 25 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType
        && f[5] == Slv3Protocol.RfBind && f[2] == channel && f[3] == rx);


    private static int BindFramesFor(FakeTxTransport tx, byte[] mac) => tx.SentFrames.FindAll(f =>
        f.Length >= 12 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType
        && f[5] == Slv3Protocol.RfBind && f.AsSpan(6, 6).SequenceEqual(mac)).Count;


    [Fact]
    public async System.Threading.Tasks.Task A_stale_worker_save_cannot_overwrite_a_newer_unbind_save()
    {
        var mac = Convert.ToHexString(FanMac);
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs);
        var saves = new List<Dictionary<string, int>>();
        using var entered = new System.Threading.ManualResetEventSlim();
        using var release = new System.Threading.ManualResetEventSlim();
        var first = true;
        hub.OwnedDevicesSave = owned =>
        {
            var copy = new Dictionary<string, int>(owned);
            if (first)
            {
                first = false;
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
            lock (saves) saves.Add(copy);
        };
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 2 });
        var worker = System.Threading.Tasks.Task.Run(() => hub.DriveTick());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        var framesBefore = tx.SentFrames.Count;
        var unbind = System.Threading.Tasks.Task.Run(() => ManualUnbind(hub, mac));
        // The unbind frame goes out inside the hub lock, before Unbind reaches its save.
        Assert.True(System.Threading.SpinWait.SpinUntil(() => tx.SentFrames.Count > framesBefore, TimeSpan.FromSeconds(10)));
        Assert.False(unbind.IsCompleted);
        release.Set();
        Assert.True(await worker);
        Assert.True(await unbind);

        lock (saves)
        {
            Assert.Equal(2, saves.Count);
            Assert.Contains(mac, saves[0].Keys);
            Assert.DoesNotContain(mac, saves[^1].Keys);
        }
    }

    [Fact]
    public void A_failed_owned_list_read_is_retried_and_never_overwrites_the_persisted_list()
    {
        var persisted = Convert.ToHexString(Convert.FromHexString("A1A2A3A4A5A6"));
        var (hub, net, _, _, _) = CreateOwnershipHub();
        var failing = true;
        var saves = new List<Dictionary<string, int>>();
        hub.OwnedDevicesLoad = () => failing ? throw new InvalidOperationException("store busy") : new Dictionary<string, int> { [persisted] = 4 };
        hub.OwnedDevicesSave = owned => saves.Add(new Dictionary<string, int>(owned));
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 2 });

        Ticks(hub, SettledPolls + 2);
        Assert.Empty(saves);

        failing = false;
        Ticks(hub, 1);

        var merged = Assert.Single(saves);
        Assert.Contains(persisted, merged.Keys);
        Assert.Contains(Convert.ToHexString(FanMac), merged.Keys);
    }

    [Fact]
    public async System.Threading.Tasks.Task Suspend_never_holds_the_hub_lock_while_waiting_between_sends()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var lockFreeDuringWait = new List<bool>();
        Slv3Hub? hubRef = null;
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx)
        {
            ConfirmNewChains = false,
            SleepMs = _ => lockFreeDuringWait.Add(System.Threading.Tasks.Task.Run(() => hubRef!.DriveTick()).Wait(TimeSpan.FromSeconds(5))),
        };
        hubRef = hub;
        Assert.True(hub.EnsureConnected());

        await hub.OnSystemSuspending();

        Assert.Equal(new[] { true, true }, lockFreeDuringWait);
    }

    [Fact]
    public async System.Threading.Tasks.Task Suspend_sends_three_savecfg_frames_200ms_apart()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var sleeps = new List<int>();
        var framesAtFirstGap = -1;
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx)
        {
            ConfirmNewChains = false,
            SleepMs = gap =>
            {
                if (framesAtFirstGap < 0) framesAtFirstGap = tx.SentFrames.Count;
                sleeps.Add(gap);
            },
        };
        Assert.True(hub.EnsureConnected());
        tx.SentFrames.Clear();

        var rest = hub.OnSystemSuspending();
        await rest;

        // The first send is complete before the first gap begins.
        Assert.True(framesAtFirstGap > 0);
        Assert.Equal(3, tx.SentFrames.FindAll(f => f.Length >= 6 && f[1] == 0 && f[5] == Slv3Protocol.RfSaveCfg).Count);
        Assert.Equal(new[] { 200, 200 }, sleeps);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_failing_savecfg_frame_still_attempts_every_chunk()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var framesAtFirstGap = -1;
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx)
        {
            ConfirmNewChains = false,
            SleepMs = _ =>
            {
                if (framesAtFirstGap < 0) framesAtFirstGap = tx.SentFrames.Count;
            },
        };
        Assert.True(hub.EnsureConnected());
        tx.SentFrames.Clear();
        tx.FailSaveCfg = true;

        await hub.OnSystemSuspending();

        Assert.Equal(4, framesAtFirstGap);
        Assert.Equal(12, tx.SentFrames.Count);
    }

    [Fact]
    public async System.Threading.Tasks.Task Suspend_returns_at_the_cap_when_a_write_blocks_and_finishes_cleanly_after_release()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx)
        {
            ConfirmNewChains = false,
            SleepMs = _ => { },
            SuspendFirstSendCapMs = 50,
        };
        Assert.True(hub.EnsureConnected());
        using var entered = new System.Threading.ManualResetEventSlim();
        using var release = new System.Threading.ManualResetEventSlim();
        tx.OnSend = frame =>
        {
            if (frame.Length >= 6 && frame[0] == Slv3Protocol.UsbSendRf && frame[5] == Slv3Protocol.RfSaveCfg)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };

        var sequence = hub.OnSystemSuspending();

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(sequence.IsCompleted);
        tx.OnSend = null;
        release.Set();
        await sequence;
    }

    [Fact]
    public async System.Threading.Tasks.Task Suspend_does_nothing_with_the_link_down()
    {
        var sleeps = new List<int>();
        var hub = new Slv3Hub(new RoleDiscovery(), _ => new SilentTransport(Slv3DongleRole.Tx)) { SleepMs = sleeps.Add };

        await hub.OnSystemSuspending();

        Assert.Empty(sleeps);
    }

    [Fact]
    public void ResetChain_sends_one_reboot_frame_and_stops_once_the_chain_echoes_the_seq()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 2 });
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();

        Assert.True(hub.ResetChain(Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        var rebootFrames = tx.SentFrames.FindAll(f =>
            f.Length >= 12 && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRebootChain);
        var frame = Assert.Single(rebootFrames);
        Assert.Equal(FanMac, frame.AsSpan(6, 6).ToArray());
        Assert.Equal(2, frame[18]);      // target rx = the chain's slot
        Assert.Equal(0, frame[20]);
        Assert.Equal(1, frame[21]);      // cmd seq 0 -> 1
    }

    [Fact]
    public void Back_to_back_commands_issue_monotonic_seqs_before_the_chain_echoes()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 2 });
        net.EchoCmdSeq = false;
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();

        Assert.True(hub.Identify(Convert.ToHexString(FanMac)));
        Assert.True(hub.Identify(Convert.ToHexString(FanMac)));
        Assert.True(hub.ResetChain(Convert.ToHexString(FanMac)));

        var seqs = tx.SentFrames
            .FindAll(f => f.Length >= 22 && f[1] == 0 && (f[5] == Slv3Protocol.RfSelect || f[5] == Slv3Protocol.RfRebootChain))
            .ConvertAll(f => (int)f[21]);
        Assert.Equal(new[] { 1, 2, 3 }, seqs);
    }

    [Fact]
    public void Pending_command_spends_its_budget_while_the_chain_is_absent()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 2 };
        net.Fans.Add(fan);
        net.EchoCmdSeq = false;
        Assert.True(hub.DriveTick());
        Assert.True(hub.Identify(Convert.ToHexString(FanMac)));

        // The chain drops off the air (merged list keeps it; no record to send to).
        net.Fans.Clear();
        for (var i = 0; i < 40; i++)
        {
            Assert.True(hub.PollTick());
        }
        tx.SentFrames.Clear();

        net.Fans.Add(fan);
        Assert.True(hub.PollTick());
        Assert.True(hub.PollTick());
        Assert.DoesNotContain(tx.SentFrames, f => f.Length >= 12 && f[1] == 0 && f[5] == Slv3Protocol.RfSelect);
    }

    [Fact]
    public void Strimer_never_gets_a_pwm_sync_frame_even_with_a_port_duty_set()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 2, FanCount = 0 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Equal(0, CountBindFrames(tx));

        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 50));
        Assert.True(hub.DriveTick());
        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void HydroShift_never_gets_a_pwm_sync_frame_even_with_a_port_duty_set()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 11, FanCount = 0 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Equal(0, CountBindFrames(tx));

        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 3, 50));
        Assert.True(hub.DriveTick());
        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void HydroShift_radiator_fan_duty_rides_the_pwm_tuple_and_the_pump_slot_stays_on_the_follow_byte()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Equal(0, CountBindFrames(tx));
        var mac = Convert.ToHexString(FanMac);

        Assert.True(hub.SetPortDuty(mac, 1, 50));
        Assert.True(hub.SetPortDuty(mac, 3, 80));
        Assert.True(hub.DriveTick());

        var follow = Slv3Protocol.PwmFollowMotherboard;
        Assert.Equal(new byte[] { follow, 127, follow, follow }, LastBindFrame(tx, FanMac).AsSpan(21, 4).ToArray());

        net.HeaderPercent = 40;
        Assert.True(hub.SetPortDuty(mac, 1, null));
        Assert.True(hub.SetPortDuty(mac, 3, null));
        Assert.True(hub.DriveTick());
        Assert.All(LastBindFrame(tx, FanMac).AsSpan(21, 4).ToArray(), b => Assert.Equal(follow, b));
    }

    // origin/main behavior: a HydroShift II unbind frame is all follow bytes, whatever the fans were driven at.
    [Fact]
    public void HydroShift_unbind_frame_stays_all_follow_even_after_the_fans_were_driven()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        Assert.True(hub.SetPortDuty(mac, 0, 50));
        Assert.True(hub.SetPortDuty(mac, 3, 90));

        Assert.True(ManualUnbind(hub, mac));

        Assert.All(LastBindFrame(tx, FanMac).AsSpan(21, 4).ToArray(), b => Assert.Equal(Slv3Protocol.PwmFollowMotherboard, b));
    }

    // The pump must be untouched: slot 3 is the follow byte in every frame and the 0x21 params frame
    // is byte-identical to a run where no fan was ever driven, across drive, release, hand-back and unbind.
    [Fact]
    public void HydroShift_pump_slot_and_params_frame_never_change_across_drive_release_and_unbind()
    {
        List<byte[]> Run(bool driveFans, int headerPercent, out List<byte[]> binds)
        {
            var (hub, net, tx, _) = CreateConnectedHub();
            net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
            hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
            Assert.True(hub.DriveTick());
            var mac = Convert.ToHexString(FanMac);
            Assert.True(hub.SetPumpDuty(mac, 50));
            if (driveFans)
            {
                Assert.True(hub.SetPortDuty(mac, 0, 70));
                Assert.True(hub.SetPortDuty(mac, 3, 90));
            }
            Assert.True(hub.DriveTick());
            if (driveFans)
            {
                Assert.True(hub.SetPortDuty(mac, 0, null));
                net.HeaderPercent = headerPercent;
                Assert.True(hub.DriveTick());
            }
            Assert.True(ManualUnbind(hub, mac));
            binds = tx.SentFrames
                .Where(f => f.Length >= 25 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfBind)
                .ToList();
            return RfFrames(tx, Slv3Protocol.RfAioParams).ToList();
        }

        var baseline = Run(false, 0, out _);
        foreach (var header in new[] { 0, 40 })
        {
            var driven = Run(true, header, out var binds);
            // Every params frame, from the first tick on, matches the pump-only run's.
            Assert.NotEmpty(driven);
            Assert.All(driven, f => Assert.Equal(baseline[0], f));
            Assert.NotEmpty(binds);
            Assert.All(binds, f => Assert.Equal(Slv3Protocol.PwmFollowMotherboard, f[24]));
        }
    }

    // No live header signal: a hand-back would send the follow byte to fans that may then stop, so nothing is sent.
    [Fact]
    public void HydroShift_fan_hand_back_is_withheld_while_the_header_has_no_signal()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        Assert.True(hub.SetPortDuty(mac, 1, 50));
        Assert.True(hub.DriveTick());
        var sent = CountBindFrames(tx);
        Assert.True(sent > 0);

        net.HeaderPercent = 0;
        Assert.True(hub.SetPortDuty(mac, 1, null));
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        Assert.Equal(sent, CountBindFrames(tx));
    }

    [Fact]
    public void HydroShift_unbind_frame_never_carries_a_pump_slot_target_on_a_zero_fan_record()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 3, 50));

        Assert.True(ManualUnbind(hub, Convert.ToHexString(FanMac)));

        Assert.All(LastBindFrame(tx, FanMac).AsSpan(21, 4).ToArray(), b => Assert.Equal(Slv3Protocol.PwmFollowMotherboard, b));
    }

    [Fact]
    public void HydroShift_sync_ignores_the_echo_of_empty_slots_and_the_pump_slot()
    {
        var follow = (int)Slv3Protocol.PwmFollowMotherboard;
        var record = new Slv3DeviceRecord(
            new byte[6], new byte[6], 8, 1, 10, FanCount: 2, false, new byte[4], new byte[4],
            new int[4], new[] { 127, follow, 200, 99 }, 0);
        var tuple = Slv3Protocol.BuildHydroShiftPwmTuple(new int?[] { 50, null, null, null }, 2);

        Assert.False(Slv3Protocol.NeedSyncPwm(Slv3Hub.ReportedForSync(record, tuple), tuple));
        var drifted = record with { Pwm = new[] { 200, follow, 200, 99 } };
        Assert.True(Slv3Protocol.NeedSyncPwm(Slv3Hub.ReportedForSync(drifted, tuple), tuple));
    }

    [Fact]
    public void An_untouched_hydroshift_gets_no_bind_frame_when_the_fans_are_released()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);

        for (var port = 0; port < 3; port++)
        {
            Assert.True(hub.SetPortDuty(mac, port, null));
        }
        Assert.True(hub.SetPumpDuty(mac, null));
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        Assert.Equal(0, CountBindFrames(tx));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfAioParams));
    }

    [Fact]
    public void Driving_radiator_fans_leaves_the_pump_params_frame_unchanged()
    {
        byte[] ParamsWith(bool fansDriven)
        {
            var (hub, net, tx, _) = CreateConnectedHub();
            net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
            hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
            Assert.True(hub.DriveTick());
            var mac = Convert.ToHexString(FanMac);
            Assert.True(hub.SetPumpDuty(mac, 50));
            if (fansDriven)
            {
                Assert.True(hub.SetPortDuty(mac, 0, 70));
            }
            Assert.True(hub.DriveTick());
            return RfFrames(tx, Slv3Protocol.RfAioParams)[^1];
        }

        Assert.Equal(ParamsWith(false), ParamsWith(true));
    }

    [Fact]
    public void Driven_hydroshift_screen_follows_its_saved_settings()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 });
        hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FF0000", "#00FF00", "#0000FF", cpuTemp: false, cpuLoad: true, gpuTemp: false, gpuLoad: false, fanSpeed: false),
        };
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 50));

        Assert.True(hub.DriveTick());

        var paramsFrame = Assert.Single(RfFrames(tx, Slv3Protocol.RfAioParams));
        Assert.Equal(new byte[] { 0, 12, 0, 0 }, paramsFrame[22..26]);
        Assert.Equal(new byte[] { 0, 1, 0, 0 }, paramsFrame[30..34]);
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0x00, 0x00 }, paramsFrame[35..39]);
        Assert.Equal(30, paramsFrame[47]);
        Assert.Equal(4, paramsFrame[49]);
    }

    [Fact]
    public void Driven_hydroshift_pump_gets_the_switch_until_echoed_and_params_every_drive_tick()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 });
        hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
        Assert.True(hub.DriveTick());
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfAioParams));

        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 50));
        Assert.True(hub.DriveTick());

        var switchFrame = Assert.Single(RfFrames(tx, Slv3Protocol.RfAioSwitchWireless));
        Assert.Equal(1, switchFrame[20]); // [16] slot: the only bound chain
        var paramsFrame = Assert.Single(RfFrames(tx, Slv3Protocol.RfAioParams));
        // 50% of the LCD-C's 1600..2500 rpm span is 2050 rpm, timer 740.
        Assert.Equal(740, (paramsFrame[50] << 8) | paramsFrame[51]);
        Assert.Equal(new byte[] { 55, 12, 0, 0 }, paramsFrame[22..26]);
        Assert.Equal(new byte[] { 1, 1, 0, 0 }, paramsFrame[30..34]);

        Assert.True(hub.DriveTick());
        Assert.Single(RfFrames(tx, Slv3Protocol.RfAioSwitchWireless));
        Assert.Equal(2, RfFrames(tx, Slv3Protocol.RfAioParams).Count);
        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void Hydroshift_reports_each_acknowledged_switch_and_takes_it_again_on_request()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 11, FanCount = 0 });
        var switched = new List<string>();
        hub.AioSwitched += switched.Add;
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 50));
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Equal(new[] { Convert.ToHexString(FanMac) }, switched);
        Assert.Single(RfFrames(tx, Slv3Protocol.RfAioSwitchWireless));

        hub.ResendAioSwitch(Convert.ToHexString(FanMac).ToLowerInvariant());
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        Assert.Equal(2, RfFrames(tx, Slv3Protocol.RfAioSwitchWireless).Count);
        Assert.Equal(2, switched.Count);
    }

    [Fact]
    public void Hydroshift_switch_keeps_being_sent_while_the_aio_never_echoes()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 11, FanCount = 0 });
        net.EchoCmdSeq = false;
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 100));

        for (var i = 0; i < 2 * Slv3Hub.SequencedCommandBudget; i++)
        {
            Assert.True(hub.DriveTick());
        }

        Assert.True(RfFrames(tx, Slv3Protocol.RfAioSwitchWireless).Count > Slv3Hub.SequencedCommandBudget);
        // 100% of the LCD-S span is 3200 rpm, timer 0.
        Assert.All(RfFrames(tx, Slv3Protocol.RfAioParams), f => Assert.Equal(0, (f[50] << 8) | f[51]));
    }

    [Fact]
    public void Undriven_hydroshift_with_saved_screen_settings_gets_them_at_the_default_pump_speed()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 11, FanCount = 0 });
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FFFFFF", "#FFFFFF", "#FFFFFF", true, false, false, false, false, loopInterval: 7),
        };
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        Assert.Null(hub.GetPumpDuty(Convert.ToHexString(FanMac)));
        Assert.NotEmpty(RfFrames(tx, Slv3Protocol.RfAioSwitchWireless));
        var paramsFrame = RfFrames(tx, Slv3Protocol.RfAioParams)[^1];
        Assert.Equal(4, paramsFrame[49]);
        Assert.Equal(7, paramsFrame[28]);
        Assert.Equal(Slv3Protocol.HydroShiftPumpTimer(Slv3Protocol.HydroShiftDefaultPumpRpm, 11), (paramsFrame[50] << 8) | paramsFrame[51]);
    }

    [Fact]
    public void Released_hydroshift_pump_with_saved_screen_settings_keeps_its_screen_at_the_default_pump_speed()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 11, FanCount = 0 });
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FFFFFF", "#FFFFFF", "#FFFFFF", true, false, false, false, false),
        };
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 100));
        Assert.True(hub.DriveTick());
        Assert.Equal(0, (RfFrames(tx, Slv3Protocol.RfAioParams)[^1][50] << 8) | RfFrames(tx, Slv3Protocol.RfAioParams)[^1][51]);

        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), null));
        tx.SentFrames.Clear();
        Assert.True(hub.DriveTick());

        Assert.Null(hub.GetPumpDuty(Convert.ToHexString(FanMac)));
        var paramsFrame = Assert.Single(RfFrames(tx, Slv3Protocol.RfAioParams));
        Assert.Equal(Slv3Protocol.HydroShiftPumpTimer(Slv3Protocol.HydroShiftDefaultPumpRpm, 11), (paramsFrame[50] << 8) | paramsFrame[51]);
    }

    [Fact]
    public void Only_the_hydroshift_on_the_usb_link_is_marked_usb_connected()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        var other = Convert.FromHexString("102030405060");
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 11, FanCount = 0 });
        net.Fans.Add(new SimulatedFan { Mac = other, MasterMac = net.MasterMac, RxType = 2, DevType = 11, FanCount = 0 });
        hub.UsbAioMac = () => Convert.ToHexString(FanMac).ToLowerInvariant();

        Assert.True(hub.DriveTick());

        Assert.True(hub.State.Fans.Single(f => f.Mac == Convert.ToHexString(FanMac)).UsbConnected);
        Assert.False(hub.State.Fans.Single(f => f.Mac == Convert.ToHexString(other)).UsbConnected);
    }

    [Fact]
    public void Unbound_hydroshift_is_marked_usb_present_only_while_the_usb_unit_is_unread()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = new byte[6], RxType = 0, DevType = 11, FanCount = 0 });
        net.Fans.Add(new SimulatedFan { Mac = Convert.FromHexString("102030405060"), MasterMac = new byte[6], RxType = 0, DevType = 1, FanCount = 3 });
        hub.UsbAioPresent = () => true;

        Assert.True(hub.DriveTick());
        Assert.True(hub.State.Fans.Single(f => f.Mac == Convert.ToHexString(FanMac)).UsbPresent);
        Assert.False(hub.State.Fans.Single(f => f.Mac == "102030405060").UsbPresent);

        hub.UsbAioMac = () => "102030405060";
        Assert.True(hub.DriveTick());
        Assert.False(hub.State.Fans.Single(f => f.Mac == Convert.ToHexString(FanMac)).UsbPresent);
    }

    [Fact]
    public void Screen_held_hydroshift_is_switched_again_after_an_unbind_and_rebind()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        var aio = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 11, FanCount = 0 };
        net.Fans.Add(aio);
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FFFFFF", "#FFFFFF", "#FFFFFF", true, false, false, false, false),
        };
        for (var i = 0; i < 4; i++)
        {
            Assert.True(hub.DriveTick());
        }
        var switches = RfFrames(tx, Slv3Protocol.RfAioSwitchWireless).Count;

        aio.MasterMac = new byte[6];
        Assert.True(hub.DriveTick());
        aio.MasterMac = net.MasterMac;
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        Assert.True(RfFrames(tx, Slv3Protocol.RfAioSwitchWireless).Count > switches);
    }

    [Fact]
    public void Released_hydroshift_pump_gets_no_more_params()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 30));
        Assert.True(hub.DriveTick());
        Assert.Equal(30, hub.GetPumpDuty(Convert.ToHexString(FanMac)));

        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), null));
        tx.SentFrames.Clear();
        Assert.True(hub.DriveTick());

        Assert.Null(hub.GetPumpDuty(Convert.ToHexString(FanMac)));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfAioParams));
    }

    [Fact]
    public void Pump_duty_is_refused_for_a_fan_chain()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 3 });
        Assert.True(hub.DriveTick());

        Assert.False(hub.SetPumpDuty(Convert.ToHexString(FanMac), 50));
        Assert.True(hub.DriveTick());
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfAioParams));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfAioSwitchWireless));
    }

    [Fact]
    public void Zero_fan_chain_is_left_on_mobo_sync_until_a_port_duty_is_set()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 0 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Equal(0, CountBindFrames(tx));

        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 50));
        Assert.True(hub.DriveTick());
        Assert.Equal(1, CountBindFrames(tx));
        Assert.Equal(127, LastBindFrame(tx, FanMac)[21]);
    }

    [Fact]
    public void Sequenced_command_is_re_sent_each_poll_until_the_echo_and_gives_up_after_ten()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 2 });
        net.EchoCmdSeq = false;
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();

        Assert.True(hub.Identify(Convert.ToHexString(FanMac)));
        for (var i = 0; i < 15; i++)
        {
            Assert.True(hub.PollTick());
        }

        var selectFrames = tx.SentFrames.FindAll(f => f.Length >= 12 && f[1] == 0 && f[5] == Slv3Protocol.RfSelect);
        Assert.Equal(Slv3Hub.SequencedCommandBudget, selectFrames.Count);
        Assert.All(selectFrames, f => Assert.Equal(1, f[21]));
    }

    [Fact]
    public void ResetChain_fails_for_unknown_mac()
    {
        var (hub, _, _, _) = CreateConnectedHub();
        Assert.False(hub.ResetChain(Convert.ToHexString(FanMac)));
    }

    [Fact]
    public void Identify_sends_rf_select_frame_addressed_to_the_fan()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 2 });
        Assert.True(hub.DriveTick());

        Assert.True(hub.Identify(Convert.ToHexString(FanMac)));

        var selectFrame = Assert.Single(tx.SentFrames, f => f.Length >= 12 && f[5] == Slv3Protocol.RfSelect);
        Assert.Equal(FanMac, selectFrame.AsSpan(6, 6).ToArray());
    }

    [Fact]
    public void SendRgbFrame_sends_header_four_times_then_data_parts()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());

        var leds = new RgbColor[40];
        for (var i = 0; i < leds.Length; i++)
        {
            leds[i] = new RgbColor((byte)i, (byte)(i * 2), (byte)(i * 3));
        }

        var sent = hub.SendRgbFrame(Convert.ToHexString(FanMac), leds, 100, 100, out var effectIndexHex);

        Assert.True(sent);
        Assert.Equal(8, effectIndexHex.Length);

        var rgbFrames = tx.SentFrames.FindAll(f => f.Length >= 6 && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync);
        // Header packet (part 0) is sent 4 times; at least one more data part follows.
        Assert.True(rgbFrames.Count >= 5, $"expected at least 5 chunk-0 RF_RgbSync frames, got {rgbFrames.Count}");
        foreach (var frame in rgbFrames)
        {
            Assert.Equal(FanMac, frame.AsSpan(6, 6).ToArray());
        }
    }

    [Fact]
    public async Task SendRgbWindowAsync_sends_back_to_back_headers_and_every_data_part_four_times()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();

        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);
        Assert.True(await hub.SendRgbWindowAsync(Convert.ToHexString(FanMac), frames, 40, 30, 53, 100));

        // Chunk 0 of each RF payload carries the packet index at [22] and the count at [23].
        var parts = tx.SentFrames.FindAll(f => f.Length >= 24 && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync);
        Assert.Equal(8, parts.Count(f => f[22] == 0));
        var total = parts[0][23];
        Assert.True(total >= 2);
        for (var p = 1; p < total; p++)
        {
            Assert.Equal(4, parts.Count(f => f[22] == p));
        }
        Assert.All(parts, f => Assert.True(f.AsSpan(18, 4).SequenceEqual(parts[0].AsSpan(18, 4))));
        Assert.Equal(3, parts[0][18]);
    }

    [Fact]
    public async Task SendRgbWindowAsync_skips_late_passes_that_would_exceed_the_air_budget_once_the_wait_runs_out()
    {
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();

        // Incompressible 120-LED window: ~50 data parts, so two late passes would add ~100 payloads to the second.
        // The clock stands still, so the air never drains and the wait runs out.
        var frames = new byte[30 * 120 * 3];
        new Random(7).NextBytes(frames);
        Assert.True(await hub.SendRgbWindowAsync(Convert.ToHexString(FanMac), frames, 120, 30, 53, 100));

        var parts = tx.SentFrames.FindAll(f => f.Length >= 24 && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync);
        var total = parts[0][23];
        Assert.True(total > 40);
        for (var p = 1; p < total; p++)
        {
            Assert.Equal(2, parts.Count(f => f[22] == p));
        }
    }

    [Fact]
    public async Task SendRgbWindowAsync_never_repeats_the_previous_effect_index()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var frames = new byte[30 * 40 * 3];

        tx.SentFrames.Clear();
        Assert.True(await hub.SendRgbWindowAsync(Convert.ToHexString(FanMac), frames, 40, 30, 53, 100));
        var first = HeaderIndex(tx);
        tx.SentFrames.Clear();
        Assert.True(await hub.SendRgbWindowAsync(Convert.ToHexString(FanMac), frames, 40, 30, 53, 100));
        var second = HeaderIndex(tx);

        Assert.NotEqual(first, second);
        Assert.Equal(first[..6], second[..6]);

        static string HeaderIndex(FakeTxTransport tx) => Convert.ToHexString(tx.SentFrames.Find(
            f => f.Length >= 24 && f[1] == 0 && f[5] == Slv3Protocol.RfRgbSync && f[22] == 0)!.AsSpan(18, 4));
    }

    [Fact]
    public void SendRgbFrame_fails_for_unbound_fan()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        var sent = hub.SendRgbFrame(Convert.ToHexString(FanMac), new RgbColor[40], 100, 100, out var effectIndexHex);

        Assert.False(sent);
        Assert.Equal("", effectIndexHex);
    }

    [Fact]
    public void SendRgbFrame_fails_for_unknown_mac()
    {
        var (hub, _, _, _) = CreateConnectedHub();
        var sent = hub.SendRgbFrame(Convert.ToHexString(FanMac), new RgbColor[40], 100, 100, out var effectIndexHex);
        Assert.False(sent);
        Assert.Equal("", effectIndexHex);
    }

    [Fact]
    public void SetChannel_rejects_even_non_default_channel()
    {
        var (hub, _, _, _) = CreateConnectedHub();
        Assert.False(hub.SetChannel(10));
    }

    [Fact]
    public void SetChannel_accepts_default_and_odd_values()
    {
        var (hub, _, _, _) = CreateConnectedHub();
        Assert.True(hub.SetChannel(Slv3Protocol.DefaultChannel));
        Assert.True(hub.SetChannel(15));
        Assert.Equal(15, hub.State.Channel);
    }

    // ── SetPortDuty / bind-frame PWM tuple (Phase 3) ──

    [Fact]
    public void DriveTick_defaults_every_occupied_port_to_mobo_sync()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 3 });

        Assert.True(hub.DriveTick());

        var bind = LastBindFrame(tx, FanMac);
        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, bind[21]);
        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, bind[22]);
        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, bind[23]);
        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, bind[24]); // port 3 is beyond FanCount=3: mirrors its neighbour
    }

    [Fact]
    public void SetPortDuty_writes_a_floored_manual_duty_into_the_next_bind_frame()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 2 });
        Assert.True(hub.DriveTick());

        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 50));
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 1, 5)); // floors to 14

        Assert.True(hub.DriveTick());

        var bind = LastBindFrame(tx, FanMac);
        Assert.Equal(127, bind[21]);   // 50 % on the 0..255 scale
        Assert.Equal(35, bind[22]);    // 14 % floor
        Assert.Equal(35, bind[23]);    // unoccupied ports mirror the last occupied one
        Assert.Equal(35, bind[24]);
    }

    [Fact]
    public void SetPortDuty_null_restores_mobo_sync()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.HeaderPercent = 40;
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 80));
        Assert.True(hub.DriveTick());
        Assert.Equal(204, LastBindFrame(tx, FanMac)[21]);

        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, null));
        Assert.True(hub.DriveTick());

        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, LastBindFrame(tx, FanMac)[21]);
    }

    [Fact]
    public void SetPortDuty_rejects_out_of_range_port_and_malformed_mac()
    {
        var (hub, _, _, _) = CreateConnectedHub();
        Assert.False(hub.SetPortDuty(Convert.ToHexString(FanMac), -1, 50));
        Assert.False(hub.SetPortDuty(Convert.ToHexString(FanMac), 4, 50));
        Assert.False(hub.SetPortDuty("not-a-mac", 0, 50));
    }

    // ── Chain persistence / device-list merge (link-health) ──

    [Fact]
    public void Chain_persists_through_empty_polls_until_expiry()
    {
        var clock = new ManualClock();
        var (hub, net, _, _) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        Assert.Single(hub.State.Fans);

        // Chain drops off the RF network but the poll keeps succeeding
        // (empty reply); a merge-based list must not evict it immediately.
        net.Fans.Clear();
        for (var i = 0; i < 5; i++)
        {
            Assert.True(hub.DriveTick());
        }
        var fan = Assert.Single(hub.State.Fans);
        Assert.False(fan.Stale);

        clock.AdvanceMs(4_000); // past ChainStaleMs (3500 ms)
        Assert.True(hub.DriveTick());
        fan = Assert.Single(hub.State.Fans);
        Assert.True(fan.Stale);

        clock.AdvanceMs(31_000); // cumulative unseen time now past ChainExpiryMs (30000 ms)
        Assert.True(hub.DriveTick());
        Assert.Empty(hub.State.Fans);
    }

    [Fact]
    public void Time_the_link_was_down_is_blind_time_so_a_recovered_hub_keeps_its_chains()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var discovery = new ToggleDiscovery();
        var hub = new Slv3Hub(discovery, port => port.Role == Slv3DongleRole.Tx ? tx : rx, clock.NowMs) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        tx.Dead = true;
        discovery.TxPresent = false;
        discovery.RxPresent = false;

        // The poll stops entirely once both dongles have been absent past the disconnect limit.
        var failed = false;
        for (var i = 0; i < 40; i++)
        {
            clock.AdvanceMs(1_000);
            failed |= !hub.PollTick();
        }
        Assert.True(failed);

        net.Fans.Clear();
        tx.Dead = false;
        discovery.TxPresent = true;
        discovery.RxPresent = true;
        clock.AdvanceMs(1_000);
        Assert.True(hub.PollTick());

        Assert.Single(hub.State.Fans);
    }

    [Fact]
    public void Chain_seen_every_poll_never_goes_stale_despite_slow_clock_advance()
    {
        var clock = new ManualClock();
        var (hub, net, _, _) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        Assert.False(hub.State.Fans[0].Stale);

        clock.AdvanceMs(4_000); // would exceed ChainStaleMs if unseen, but the fan is re-reported below
        Assert.True(hub.DriveTick());

        Assert.False(hub.State.Fans[0].Stale);
    }

    // ── GetDev failure escalation / RX reset ──

    [Fact]
    public void Five_consecutive_getdev_failures_reset_the_rx_via_the_tx_and_keep_the_list()
    {
        var (hub, net, tx, rx) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        // A healthy handle that keeps returning an unreadable reply (wedged
        // RX MCU) drives the 5-consecutive-failure reset path.
        rx.FailReads = true;
        for (var i = 0; i < 5; i++)
        {
            Assert.True(hub.DriveTick());
        }
        rx.FailReads = false;

        var resetFrame = Assert.Single(tx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
        Assert.Equal(0x15, resetFrame[0]);
        Assert.DoesNotContain(rx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);

        Assert.True(hub.DriveTick());
        Assert.Single(hub.State.Fans);
    }

    [Fact]
    public void Getdev_failures_never_fail_the_tick_and_resets_back_off_5_10_20_seconds()
    {
        var clock = new ManualClock();
        var (hub, net, tx, rx) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        int Resets() => tx.SentFrames.FindAll(f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother).Count;

        rx.FailReads = true;
        for (var i = 0; i < 40; i++)
        {
            Assert.True(hub.DriveTick());
        }
        Assert.Equal(1, Resets());
        Assert.Single(hub.State.Fans);

        clock.AdvanceMs(5_000);
        for (var i = 0; i < 6; i++) Assert.True(hub.DriveTick());
        Assert.Equal(2, Resets());

        clock.AdvanceMs(9_000);
        for (var i = 0; i < 6; i++) Assert.True(hub.DriveTick());
        Assert.Equal(2, Resets());
        clock.AdvanceMs(1_000);
        for (var i = 0; i < 6; i++) Assert.True(hub.DriveTick());
        Assert.Equal(3, Resets());
        Assert.Single(hub.State.Fans);
    }

    [Fact]
    public void A_wedged_rx_is_reset_through_the_tx_then_reopened_in_place_without_clearing_the_list()
    {
        var (hub, net, tx, rx, rxOpens) = CreateConnectedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        rx.FailReads = true;
        for (var i = 0; i < 5; i++) Assert.True(hub.DriveTick());
        Assert.Single(tx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
        Assert.Equal(Slv3LinkStatus.Recovering, hub.State.LinkStatus);
        Assert.Equal(1, rxOpens());

        rx.FailReads = false;
        Assert.True(hub.DriveTick());

        Assert.Equal(2, rxOpens());
        Assert.Single(hub.State.Fans);
        Assert.True(hub.DriveTick());
        Assert.Equal(Slv3LinkStatus.Ok, hub.State.LinkStatus);
    }

    [Fact]
    public void An_rx_that_has_not_enumerated_yet_is_retried_every_tick()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var discovery = new ToggleDiscovery();
        var hub = new Slv3Hub(discovery, port => port.Role == Slv3DongleRole.Tx ? tx : rx) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        rx.FailReads = true;
        for (var i = 0; i < 5; i++) Assert.True(hub.DriveTick());

        discovery.RxPresent = false;
        for (var i = 0; i < 3; i++) Assert.True(hub.DriveTick());
        Assert.Single(hub.State.Fans);

        rx.FailReads = false;
        discovery.RxPresent = true;
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.False(hub.State.Fans[0].Stale);
    }

    [Fact]
    public void A_tx_that_keeps_failing_to_reopen_is_reset_through_the_rx_after_five_attempts()
    {
        var net = new FakeSlv3Network();
        var rx = new FakeRxTransport(net);
        var failTx = true;
        var opened = 0;
        FakeTxTransport? firstTx = null;
        var hub = new Slv3Hub(new FakeDiscovery(), port =>
        {
            if (port.Role != Slv3DongleRole.Tx) return rx;
            opened++;
            var tx = new FakeTxTransport(net) { MasterChannel = failTx && opened > 1 ? (byte)99 : Slv3Protocol.DefaultChannel };
            firstTx ??= tx;
            return tx;
        }) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        firstTx!.Dead = true;

        for (var i = 0; i < 4; i++) Assert.True(hub.PollTick());
        Assert.DoesNotContain(rx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
        Assert.True(hub.PollTick());
        Assert.Single(rx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
        Assert.Single(hub.State.Fans);

        failTx = false;
        Assert.True(hub.PollTick());
        Assert.True(hub.PollTick());
        Assert.True(hub.State.IsConnected);
        Assert.Single(hub.State.Fans);
    }

    private static (Slv3Hub Hub, FakeSlv3Network Net, FakeRxTransport Rx, List<FakeTxTransport> Txs) CreateConnectedHubKeepingTxs()
    {
        var net = new FakeSlv3Network();
        var rx = new FakeRxTransport(net);
        var txs = new List<FakeTxTransport>();
        var hub = new Slv3Hub(new FakeDiscovery(), port =>
        {
            if (port.Role != Slv3DongleRole.Tx) return rx;
            var tx = new FakeTxTransport(net);
            txs.Add(tx);
            return tx;
        }) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        return (hub, net, rx, txs);
    }

    [Fact]
    public void A_tx_that_times_out_every_write_is_closed_after_five_missed_probes_then_reset_through_the_rx()
    {
        var (hub, net, rx, txs) = CreateConnectedHubKeepingTxs();

        net.TxWedged = true;
        for (var i = 0; i < 4; i++) Assert.True(hub.DriveTick());
        Assert.Single(txs);
        Assert.True(hub.DriveTick());

        for (var i = 0; i < 4; i++) Assert.True(hub.PollTick());
        Assert.Equal(5, txs.Count);
        Assert.Equal(0, ResetFrames(rx));
        Assert.True(hub.PollTick());
        Assert.Equal(1, ResetFrames(rx));

        Assert.True(hub.PollTick());
        Assert.True(hub.IsConnected);
        Assert.Equal(Slv3LinkStatus.Ok, hub.State.LinkStatus);
        Assert.Single(hub.State.Fans);
        Assert.True(hub.DriveTick());
        Assert.Equal(7, txs.Count);
    }

    [Fact]
    public void Missed_getmac_probes_short_of_five_in_a_row_keep_the_tx_handle()
    {
        var (hub, net, rx, txs) = CreateConnectedHubKeepingTxs();

        net.TxWedged = true;
        for (var i = 0; i < 4; i++) Assert.True(hub.DriveTick());
        net.TxWedged = false;
        Assert.True(hub.DriveTick());
        net.TxWedged = true;
        for (var i = 0; i < 4; i++) Assert.True(hub.DriveTick());

        Assert.Single(txs);
        Assert.Equal(0, ResetFrames(rx));
    }

    [Fact]
    public void A_tx_that_answers_without_the_master_mac_keeps_its_handle()
    {
        var (hub, _, rx, txs) = CreateConnectedHubKeepingTxs();

        txs[0].MasterChannel = 99;
        for (var i = 0; i < 10; i++) Assert.True(hub.DriveTick());

        Assert.Single(txs);
        Assert.Equal(0, ResetFrames(rx));
    }

    [Fact]
    public void A_savecfg_due_when_the_probe_closes_the_tx_goes_out_on_the_reopened_tx()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var rx = new FakeRxTransport(net);
        var txs = new List<FakeTxTransport>();
        var hub = new Slv3Hub(new FakeDiscovery(), port =>
        {
            if (port.Role != Slv3DongleRole.Tx) return rx;
            var tx = new FakeTxTransport(net);
            txs.Add(tx);
            return tx;
        }, clock.NowMs) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.SendRgbFrame(Convert.ToHexString(FanMac), new[] { new RgbColor(1, 2, 3) }, 100, 100, out _));
        Assert.True(hub.DriveTick());

        net.TxWedged = true;
        for (var i = 0; i < 4; i++)
        {
            clock.AdvanceMs(1_000);
            Assert.True(hub.DriveTick());
        }
        clock.AdvanceMs(6_500);
        Assert.True(hub.DriveTick());
        Assert.Single(txs);

        net.TxWedged = false;
        Assert.True(hub.PollTick());
        Assert.True(hub.DriveTick());
        Assert.Equal(2, txs.Count);
        Assert.Single(SaveCfgFrames(txs[1]));
    }

    [Fact]
    public void A_master_on_the_last_scanned_channel_is_found_before_any_tx_reset()
    {
        var net = new FakeSlv3Network();
        var rx = new FakeRxTransport(net);
        var order = Slv3Protocol.ChannelScanOrder();
        var tx = new FakeTxTransport(net) { MasterChannel = order[^1] };
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx) { ConfirmNewChains = false };

        var attempts = 0;
        while (!hub.EnsureConnected() && ++attempts < order.Length) { }

        Assert.True(hub.IsConnected);
        Assert.Equal(0, ResetFrames(rx));
    }

    [Fact]
    public void A_replug_starts_the_tx_failure_streak_over()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var rx = new FakeRxTransport(net);
        var discovery = new ToggleDiscovery();
        var hub = new Slv3Hub(discovery, port => port.Role == Slv3DongleRole.Tx ? new FakeTxTransport(net) : rx, clock.NowMs) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        net.TxWedged = true;
        for (var i = 0; i < 5; i++) Assert.True(hub.DriveTick());
        rx.Dead = true;
        discovery.TxPresent = false;
        discovery.RxPresent = false;
        Assert.True(hub.PollTick());
        clock.AdvanceMs(9_000);
        Assert.True(hub.PollTick());
        clock.AdvanceMs(1_000);
        Assert.False(hub.PollTick());
        hub.Disconnect();
        Assert.Equal(0, ResetFrames(rx));

        rx.Dead = false;
        discovery.TxPresent = true;
        discovery.RxPresent = true;
        net.TxWedged = false;
        net.TxMute = true;
        for (var attempt = 0; attempt < 4; attempt++) Assert.False(hub.EnsureConnected());
        Assert.Equal(0, ResetFrames(rx));
        Assert.False(hub.EnsureConnected());
        Assert.Equal(1, ResetFrames(rx));
    }

    [Fact]
    public void A_tx_that_never_answers_on_connect_is_reset_through_the_rx_across_attempts()
    {
        var net = new FakeSlv3Network { TxMute = true };
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? new FakeTxTransport(net) : rx) { ConfirmNewChains = false };

        for (var attempt = 0; attempt < 4; attempt++) Assert.False(hub.EnsureConnected());
        Assert.Equal(0, ResetFrames(rx));
        Assert.False(hub.EnsureConnected());
        Assert.Equal(1, ResetFrames(rx));

        Assert.True(hub.EnsureConnected());
        Assert.Equal(Slv3LinkStatus.Ok, hub.State.LinkStatus);
    }

    [Fact]
    public void A_connect_that_reads_the_master_mac_clears_the_tx_failure_streak()
    {
        var net = new FakeSlv3Network { TxMute = true };
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? new FakeTxTransport(net) : rx) { ConfirmNewChains = false };

        for (var attempt = 0; attempt < 4; attempt++) Assert.False(hub.EnsureConnected());
        net.TxMute = false;
        Assert.True(hub.EnsureConnected());
        hub.Disconnect();

        net.TxMute = true;
        for (var attempt = 0; attempt < 4; attempt++) Assert.False(hub.EnsureConnected());
        Assert.Equal(0, ResetFrames(rx));
    }

    [Fact]
    public void A_tx_whose_every_connect_write_fails_is_reset_on_the_first_attempt()
    {
        var net = new FakeSlv3Network { TxWedged = true };
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? new FakeTxTransport(net) : rx) { ConfirmNewChains = false };

        Assert.False(hub.EnsureConnected());
        Assert.Equal(1, ResetFrames(rx));

        Assert.True(hub.EnsureConnected());
        Assert.Equal(Slv3LinkStatus.Ok, hub.State.LinkStatus);
    }

    [Fact]
    public void A_tx_still_hung_after_its_first_reset_waits_for_the_full_streak()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network { TxWedged = true };
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? new FakeTxTransport(net) : rx, clock.NowMs) { ConfirmNewChains = false };

        Assert.False(hub.EnsureConnected());
        Assert.Equal(1, ResetFrames(rx));
        net.TxWedged = true;

        for (var attempt = 0; attempt < 4; attempt++)
        {
            clock.AdvanceMs(10_000);
            Assert.False(hub.EnsureConnected());
        }
        Assert.Equal(1, ResetFrames(rx));
        clock.AdvanceMs(10_000);
        Assert.False(hub.EnsureConnected());
        Assert.Equal(2, ResetFrames(rx));
    }

    [Fact]
    public void A_re_enumerating_tx_whose_writes_fail_hard_waits_for_the_full_streak()
    {
        var net = new FakeSlv3Network { TxWedged = true };
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? new FakeTxTransport(net) { Dead = true } : rx) { ConfirmNewChains = false };

        for (var attempt = 0; attempt < 4; attempt++) Assert.False(hub.EnsureConnected());
        Assert.Equal(0, ResetFrames(rx));
        Assert.False(hub.EnsureConnected());
        Assert.Equal(1, ResetFrames(rx));
    }

    [Fact]
    public void A_tx_reset_the_rx_could_not_send_keeps_the_first_attempt_reset_available()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network { TxWedged = true };
        var rx = new FakeRxTransport(net) { Dead = true };
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? new FakeTxTransport(net) : rx, clock.NowMs) { ConfirmNewChains = false };

        Assert.False(hub.EnsureConnected());
        Assert.Equal(0, ResetFrames(rx));

        rx.Dead = false;
        Assert.False(hub.EnsureConnected());
        Assert.Equal(0, ResetFrames(rx));
        clock.AdvanceMs(10_000);
        Assert.False(hub.EnsureConnected());
        Assert.Equal(1, ResetFrames(rx));
    }

    [Fact]
    public void A_module_replugged_while_disconnected_gets_the_first_attempt_reset_again()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network { TxMute = true };
        var rx = new FakeRxTransport(net);
        var discovery = new ToggleDiscovery();
        var hub = new Slv3Hub(discovery, port => port.Role == Slv3DongleRole.Tx ? new FakeTxTransport(net) : rx, clock.NowMs) { ConfirmNewChains = false };

        for (var attempt = 0; attempt < 5; attempt++)
        {
            clock.AdvanceMs(10_000);
            Assert.False(hub.EnsureConnected());
        }
        Assert.Equal(1, ResetFrames(rx));

        net.TxWedged = true;
        clock.AdvanceMs(10_000);
        Assert.False(hub.EnsureConnected());
        Assert.Equal(1, ResetFrames(rx));

        discovery.TxPresent = false;
        discovery.RxPresent = false;
        Assert.False(hub.EnsureConnected());
        clock.AdvanceMs(5_000);
        Assert.False(hub.EnsureConnected());
        discovery.TxPresent = true;
        discovery.RxPresent = true;
        Assert.False(hub.EnsureConnected());
        Assert.Equal(1, ResetFrames(rx));

        discovery.TxPresent = false;
        discovery.RxPresent = false;
        Assert.False(hub.EnsureConnected());
        clock.AdvanceMs(10_000);
        Assert.False(hub.EnsureConnected());
        discovery.TxPresent = true;
        discovery.RxPresent = true;
        Assert.False(hub.EnsureConnected());
        Assert.Equal(2, ResetFrames(rx));
    }

    [Fact]
    public void An_absence_seen_before_connecting_does_not_shorten_the_live_links_grace()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var rx = new FakeRxTransport(net);
        var txs = new List<FakeTxTransport>();
        var discovery = new ToggleDiscovery { TxPresent = false, RxPresent = false };
        var hub = new Slv3Hub(discovery, port =>
        {
            if (port.Role != Slv3DongleRole.Tx) return rx;
            var tx = new FakeTxTransport(net);
            txs.Add(tx);
            return tx;
        }, clock.NowMs) { ConfirmNewChains = false };

        Assert.False(hub.EnsureConnected());
        clock.AdvanceMs(20_000);
        discovery.TxPresent = true;
        discovery.RxPresent = true;
        Assert.True(hub.EnsureConnected());

        txs[0].Dead = true;
        rx.Dead = true;
        discovery.TxPresent = false;
        discovery.RxPresent = false;
        Assert.True(hub.PollTick());
        Assert.True(hub.IsConnected);
    }

    [Fact]
    public void A_good_reply_between_failure_streaks_clears_the_reset_backoff()
    {
        var (hub, net, tx, rx) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        // Four streaks, each followed by a good reply: more resets than one
        // connection's budget, yet none of them fails the tick.
        for (var streak = 0; streak < 4; streak++)
        {
            rx.FailReads = true;
            for (var i = 0; i < 5; i++)
            {
                Assert.True(hub.DriveTick());
            }
            rx.FailReads = false;
            Assert.True(hub.DriveTick());
        }

        Assert.Equal(4, tx.SentFrames.FindAll(f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother).Count);
    }

    [Fact]
    public void Busy_replies_keep_the_device_list_and_never_reset_a_responsive_rx()
    {
        var (hub, net, _, rx) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        rx.BusyReads = true;
        for (var i = 0; i < 20; i++)
        {
            Assert.True(hub.DriveTick());
        }

        Assert.Single(hub.State.Fans);
        Assert.DoesNotContain(rx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
    }

    private static (Slv3Hub Hub, FakeSlv3Network Net, FakeTxTransport Tx, FakeRxTransport Rx, Func<int> RxOpens, ManualClock Clock) CreateClockedHubCountingRxOpens()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var rxOpens = 0;
        var hub = new Slv3Hub(new FakeDiscovery(), port =>
        {
            if (port.Role == Slv3DongleRole.Tx) return tx;
            rxOpens++;
            return rx;
        }, clock.NowMs) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        return (hub, net, tx, rx, () => rxOpens, clock);
    }

    [Fact]
    public void A_busy_spell_that_ends_requests_a_window_resend_for_every_known_chain_but_a_short_gap_does_not()
    {
        var (hub, net, _, rx, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        Assert.False(hub.DeviceWatch.TakeResend(mac));

        rx.BusyReads = true;
        Assert.True(hub.PollTick());
        clock.AdvanceMs(1_000);
        Assert.True(hub.PollTick());
        rx.BusyReads = false;
        Assert.True(hub.PollTick());
        Assert.False(hub.DeviceWatch.TakeResend(mac));

        rx.BusyReads = true;
        Assert.True(hub.PollTick());
        clock.AdvanceMs(Slv3Hub.RxBusyThrottleAfterMs + 1_000);
        Assert.True(hub.PollTick());
        Assert.False(hub.DeviceWatch.TakeResend(mac));
        rx.BusyReads = false;
        Assert.True(hub.PollTick());
        Assert.True(hub.DeviceWatch.TakeResend(mac));
        Assert.False(hub.DeviceWatch.TakeResend(mac));
    }

    [Fact]
    public void A_busy_spell_reopens_the_rx_only_once_it_has_run_ten_minutes_and_never_resets_the_tx()
    {
        var (hub, net, tx, rx, rxOpens, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        rx.BusyReads = true;
        // Far more than the old poll limit, but the spell is only minutes old.
        for (var i = 0; i < 100; i++)
        {
            clock.AdvanceMs(5_000);
            Assert.True(hub.PollTick());
        }
        Assert.Equal(1, rxOpens());
        Assert.True(hub.TxThrottled);

        for (var i = 0; i < 30; i++)
        {
            clock.AdvanceMs(5_000);
            Assert.True(hub.PollTick());
        }
        Assert.Equal(2, rxOpens());
        Assert.DoesNotContain(rx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
        Assert.DoesNotContain(tx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
        Assert.Single(hub.State.Fans);
        Assert.True(hub.IsConnected);

        rx.BusyReads = false;
        Assert.True(hub.PollTick());
        Assert.False(Assert.Single(hub.State.Fans).Stale);
        Assert.False(hub.TxThrottled);
    }

    [Fact]
    public void A_writer_holds_window_uploads_while_the_rx_is_busy_logs_once_per_spell_and_releases_after()
    {
        var (hub, net, _, rx, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Nexus.Service.Lighting.Np50IdentifyTracker();
        var writer = new Nexus.Service.Lighting.Slv3LightingFrameWriter(new Nexus.Service.Lighting.Engine.LightingEngine(), hub, store, identify, new Nexus.Service.Lighting.Slv3LightingDeviceProvider(hub, store, identify));
        var st = new Nexus.Service.Lighting.Slv3LightingFrameWriter.ChainRolling();
        var mac = Convert.ToHexString(FanMac);

        Assert.False(writer.HoldUploadForBusy(mac, st));
        rx.BusyReads = true;
        for (var i = 0; i < 5; i++)
        {
            clock.AdvanceMs(1_000);
            Assert.True(hub.PollTick());
        }
        Assert.True(hub.TxThrottled);
        Assert.True(writer.HoldUploadForBusy(mac, st));
        Assert.True(st.BusyHoldLogged);
        Assert.True(writer.HoldUploadForBusy(mac, st));

        rx.BusyReads = false;
        clock.AdvanceMs(1_000);
        Assert.True(hub.PollTick());
        Assert.False(writer.HoldUploadForBusy(mac, st));
    }

    [Fact]
    public void A_busy_rx_that_a_reopen_does_not_clear_reopens_once_per_ten_minute_spell_without_a_reset()
    {
        var (hub, net, tx, rx, rxOpens, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        rx.BusyReads = true;
        for (var round = 1; round <= 3; round++)
        {
            for (var i = 0; i < 121; i++)
            {
                clock.AdvanceMs(5_000);
                Assert.True(hub.PollTick());
            }
            Assert.Equal(1 + round, rxOpens());
        }
        Assert.DoesNotContain(tx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
        Assert.Single(hub.State.Fans);

        rx.BusyReads = false;
        Assert.True(hub.PollTick());
        Assert.False(Assert.Single(hub.State.Fans).Stale);
    }

    [Fact]
    public void A_good_reply_between_busy_spells_restarts_the_ten_minute_clock()
    {
        var (hub, net, tx, rx, rxOpens, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        for (var spell = 0; spell < 4; spell++)
        {
            rx.BusyReads = true;
            for (var i = 0; i < 100; i++)
            {
                clock.AdvanceMs(5_000);
                Assert.True(hub.PollTick());
            }
            rx.BusyReads = false;
            Assert.True(hub.PollTick());
        }

        Assert.Equal(1, rxOpens());
        Assert.DoesNotContain(tx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
    }

    [Fact]
    public void The_tx_is_throttled_once_a_busy_spell_outlasts_the_periodic_gap_and_released_by_a_good_reply()
    {
        var (hub, net, _, rx, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        Assert.False(hub.TxThrottled);

        rx.BusyReads = true;
        Assert.True(hub.PollTick());
        Assert.False(hub.TxThrottled);
        clock.AdvanceMs(Slv3Hub.RxBusyThrottleAfterMs - 1);
        Assert.True(hub.PollTick());
        Assert.False(hub.TxThrottled);
        clock.AdvanceMs(1);
        Assert.True(hub.PollTick());
        Assert.True(hub.TxThrottled);

        rx.BusyReads = false;
        Assert.True(hub.PollTick());
        Assert.False(hub.TxThrottled);
    }

    [Fact]
    public async Task A_throttled_window_upload_sends_half_the_header_repeats_and_no_late_passes()
    {
        var (hub, net, tx, rx, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);
        var mac = Convert.ToHexString(FanMac);

        bool IsRgbPart(byte[] f) => f.Length >= 24 && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync;

        tx.SentFrames.Clear();
        Assert.True(await hub.SendRgbWindowAsync(mac, frames, 40, 30, 53, 100));
        var calm = tx.SentFrames.FindAll(IsRgbPart);
        Assert.Equal(8, calm.Count(f => f[22] == 0));
        var total = calm[0][23];
        Assert.Equal(4, calm.Count(f => f[22] == 1));
        Assert.Equal((1, 0), hub.TakeLatePassCounts(mac));

        rx.BusyReads = true;
        Assert.True(hub.PollTick());
        clock.AdvanceMs(Slv3Hub.RxBusyThrottleAfterMs);
        Assert.True(hub.PollTick());
        Assert.True(hub.TxThrottled);

        // Deep into the spell the TX is still on and uploads are eased, not refused.
        clock.AdvanceMs(40_000);
        Assert.True(hub.PollTick());
        Assert.True(hub.TxThrottled);

        tx.SentFrames.Clear();
        Assert.True(await hub.SendRgbWindowAsync(mac, frames, 40, 30, 53, 100));
        var eased = tx.SentFrames.FindAll(IsRgbPart);
        Assert.Equal(4, eased.Count(f => f[22] == 0));
        for (var p = 1; p < total; p++)
        {
            Assert.Equal(2, eased.Count(f => f[22] == p));
        }
        Assert.Equal((0, 1), hub.TakeLatePassCounts(mac));
    }

    [Fact]
    public async Task A_lone_large_window_defers_its_late_passes_until_the_air_drains_and_stays_within_the_budget()
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var frames = new byte[30 * 120 * 3];
        new Random(7).NextBytes(frames);

        // The simulated clock runs 20 ms per 10 ms of real wait, so the first passes' payloads age out during the deferral.
        using var stop = new CancellationTokenSource();
        var ticker = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(10);
                clock.AdvanceMs(20);
            }
        });
        tx.SentFrames.Clear();
        var peak = 0;
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                peak = Math.Max(peak, hub.RecentAirSends());
                await Task.Delay(5);
            }
        });
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 120, 30, 53, 100));
        stop.Cancel();
        await Task.WhenAll(ticker, sampler);

        var parts = tx.SentFrames.FindAll(f => f.Length >= 24 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync);
        var total = parts[0][23];
        Assert.True(total > 44, $"window has {total} packets");
        Assert.Equal((1, 0), hub.TakeLatePassCounts(mac));
        for (var p = 1; p < total; p++)
        {
            Assert.Equal(4, parts.Count(f => f[22] == p));
        }
        Assert.True(peak <= 180, $"air peaked at {peak}");
    }

    [Fact]
    public async Task A_lone_media_chain_at_its_planned_cadence_sends_every_pass_without_waiting()
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var frames = new byte[30 * 96 * 3];
        new Random(7).NextBytes(frames);
        hub.TxBudget.TakeStats();

        // The Y70 Strimer chain's window size; a 60-frame window of it is over the firmware cap, so the writer uploads half the frames.
        var probe = await hub.SendRgbWindowResultAsync(mac, frames, 96, 30, 106, 100);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, probe);
        var plan = Nexus.Service.Lighting.Slv3LightingFrameWriter.WindowPlan(new[] { hub.WindowCompressedBytes(mac) / 30.0 });
        Assert.Equal((60, true), (plan.Frames, plan.LatePasses));
        clock.AdvanceMs(Slv3TxBudget.WindowMs + 1);
        hub.TakeLatePassCounts(mac);
        hub.TxBudget.TakeStats();

        // Late-pass gaps on the hub clock too, so a busy machine does not stretch them.
        hub.TxBudget.Wait = async (signal, ms) =>
        {
            for (var due = hub.NowMs + ms; hub.NowMs < due && signal is not { IsCompleted: true };) await Task.Delay(1);
        };
        var cycleMs = (int)Math.Ceiling(plan.CycleMs / 20) * 20;
        var uploads = new List<Task<Slv3Hub.WindowUploadResult>>();
        var peak = 0;
        for (var t = 0; t < 4 * cycleMs; t += 20)
        {
            if (t % cycleMs == 0)
            {
                uploads.Add(hub.SendRgbWindowResultAsync(mac, frames, 96, 30, 106, 100));
            }
            peak = Math.Max(peak, hub.RecentAirSends());
            clock.AdvanceMs(20);
            await Task.Delay(5);
        }
        var results = await Task.WhenAll(uploads);

        Assert.True(results.All(r => r == Slv3Hub.WindowUploadResult.Sent), string.Join(',', results));
        var stats = hub.TxBudget.TakeStats();
        Assert.Equal(0, stats.WaitMaxMs);
        Assert.Equal(0, stats.TimedOut);
        Assert.Equal((uploads.Count, 0), hub.TakeLatePassCounts(mac));
        Assert.True(peak <= Slv3TxBudget.PayloadsPerSecond, $"air peaked at {peak}");
    }

    [Fact]
    public async Task A_recovery_window_upload_waits_for_spent_air_instead_of_going_over_the_budget()
    {
        var (hub, net, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);
        var mac = Convert.ToHexString(FanMac);
        Slv3TestHub.FillAir(hub, Slv3TxBudget.PayloadsPerSecond - 10);

        var (peak, result) = await RunWithTickingClock(hub, clock, () => hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100, priority: Slv3UploadPriority.Recovery));

        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, result);
        Assert.True(peak <= Slv3TxBudget.PayloadsPerSecond, $"air peaked at {peak}");
        Assert.True(hub.TxBudget.TakeStats().RecoveryWaitMaxMs > 0);
    }

    [Fact]
    public async Task Seven_chains_recovering_at_once_queue_for_the_air_and_all_land_within_the_budget()
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        var macs = Enumerable.Range(0, 7).Select(i => Convert.FromHexString($"1122334455{0x60 + i:X2}")).ToArray();
        foreach (var m in macs) net.Fans.Add(new SimulatedFan { Mac = m, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var frames = new byte[30 * 120 * 3];
        new Random(7).NextBytes(frames);
        tx.SentFrames.Clear();

        var (peak, results) = await RunWithTickingClock(hub, clock, () => Task.WhenAll(macs.Select(m =>
            Task.Run(() => hub.SendRgbWindowResultAsync(Convert.ToHexString(m), frames, 120, 30, 53, 100, priority: Slv3UploadPriority.Recovery)))));

        Assert.All(results, r => Assert.Equal(Slv3Hub.WindowUploadResult.Sent, r));
        Assert.True(peak <= Slv3TxBudget.PayloadsPerSecond, $"air peaked at {peak}");
        var stats = hub.TxBudget.TakeStats();
        Assert.True(stats.AirMax <= Slv3TxBudget.PayloadsPerSecond, $"budget saw {stats.AirMax}");
        Assert.Equal(0, stats.TimedOut);
        Assert.True(stats.QueuedMax > 1);
        Assert.DoesNotContain(macs, m => hub.TxBudget.QueuedFor(Convert.ToHexString(m)));
    }

    [Fact]
    public async Task A_recovery_upload_is_sent_before_a_regular_one_that_queued_first()
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        net.Fans.Add(new SimulatedFan { Mac = SecondFanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);
        Slv3TestHub.FillAir(hub, Slv3TxBudget.PayloadsPerSecond);
        tx.SentFrames.Clear();

        var regular = Task.Run(() => hub.SendRgbWindowResultAsync(Convert.ToHexString(FanMac), frames, 40, 30, 53, 100));
        await WaitUntil(() => hub.TxBudget.QueuedFor(Convert.ToHexString(FanMac)));
        var recovery = Task.Run(() => hub.SendRgbWindowResultAsync(Convert.ToHexString(SecondFanMac), frames, 40, 30, 53, 100, priority: Slv3UploadPriority.Recovery));
        await WaitUntil(() => hub.TxBudget.QueuedFor(Convert.ToHexString(SecondFanMac)));
        Assert.Equal(0, hub.UploadsInFlight);

        clock.AdvanceMs(Slv3TxBudget.WindowMs + 1);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await recovery);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await regular);
        var firstHeader = tx.SentFrames.First(f => f.Length >= 12 && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync);
        Assert.True(firstHeader.AsSpan(6, 6).SequenceEqual(SecondFanMac));
    }

    [Fact]
    public async Task An_upload_not_admitted_by_its_deadline_sends_nothing_and_frees_the_queue()
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);
        Slv3TestHub.FillAir(hub, Slv3TxBudget.PayloadsPerSecond);
        tx.SentFrames.Clear();

        Assert.Equal(Slv3Hub.WindowUploadResult.NotAdmitted, await hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100, maxQueueMs: 100));
        Assert.DoesNotContain(tx.SentFrames, f => f.Length >= 6 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync);
        Assert.False(hub.TxBudget.QueuedFor(mac));
        Assert.Equal(0, hub.UploadsInFlight);
        Assert.Equal(1, hub.TxBudget.TakeStats().TimedOut);

        clock.AdvanceMs(Slv3TxBudget.WindowMs + 1);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100));
    }

    [Fact]
    public void A_live_frame_and_a_one_shot_frame_wait_while_the_air_is_spent_and_the_one_shot_frame_goes_first()
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var leds = new RgbColor[40];
        Slv3TestHub.FillAir(hub, Slv3TxBudget.PayloadsPerSecond);
        tx.SentFrames.Clear();

        Assert.False(hub.SendRgbFrame(mac, leds, 100, 53, out _, yieldToUploads: true));
        Assert.False(hub.SendRgbFrame(mac, leds, 100, 53, out _));
        Assert.Empty(tx.SentFrames);
        Assert.True(hub.TxBudget.HasClaim(mac));
        Assert.Equal(1, hub.TxBudget.TakeStats().FramesHeld);

        clock.AdvanceMs(Slv3TxBudget.WindowMs + 1);
        Assert.True(hub.SendRgbFrame(mac, leds, 100, 53, out _));
        Assert.False(hub.TxBudget.HasClaim(mac));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }
        Assert.True(condition());
    }

    // The simulated clock runs 20 ms per 10 ms of real wait, so payloads age out of the budget's second while uploads queue.
    private static async Task<(int Peak, T Result)> RunWithTickingClock<T>(Slv3Hub hub, ManualClock clock, Func<Task<T>> run)
    {
        using var stop = new CancellationTokenSource();
        var ticker = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(10);
                clock.AdvanceMs(20);
            }
        });
        var peak = 0;
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                peak = Math.Max(peak, hub.RecentAirSends());
                await Task.Delay(2);
            }
        });
        var result = await run();
        stop.Cancel();
        await Task.WhenAll(ticker, sampler);
        return (peak, result);
    }

    [Fact]
    public void Busy_spell_diagnostics_stay_quiet_for_short_spells_and_are_rate_limited_for_long_ones()
    {
        var (hub, net, _, rx, _, clock) = CreateClockedHubCountingRxOpens();
        var lines = new List<string>();
        hub.BusyLog = lines.Add;
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        // The RX's own gap: no lines at all.
        rx.BusyReads = true;
        for (var i = 0; i < 3; i++)
        {
            clock.AdvanceMs(1_000);
            Assert.True(hub.PollTick());
        }
        rx.BusyReads = false;
        Assert.True(hub.PollTick());
        Assert.Empty(lines);

        // A long spell: one start line, a poll count at most once a minute, one end line.
        rx.BusyReads = true;
        for (var i = 0; i < 130; i++)
        {
            clock.AdvanceMs(1_000);
            Assert.True(hub.PollTick());
        }
        Assert.Single(lines, l => l.Contains("rx busy spell start"));
        Assert.Equal(2, lines.Count(l => l.Contains("rx busy polls=")));
        Assert.DoesNotContain(lines, l => l.Contains("spell end"));

        rx.BusyReads = false;
        Assert.True(hub.PollTick());
        Assert.Single(lines, l => l.Contains("rx busy spell end"));
        Assert.Contains("polls=130", lines.Single(l => l.Contains("spell end")));
        Assert.Equal(4, lines.Count);

        // A later short spell stays quiet again.
        rx.BusyReads = true;
        clock.AdvanceMs(1_000);
        Assert.True(hub.PollTick());
        rx.BusyReads = false;
        Assert.True(hub.PollTick());
        Assert.Equal(4, lines.Count);
    }

    [Fact]
    public void An_rx_reopen_ends_the_busy_spell_with_its_end_line_and_a_fresh_counter()
    {
        var (hub, net, _, rx, rxOpens, clock) = CreateClockedHubCountingRxOpens();
        var lines = new List<string>();
        hub.BusyLog = lines.Add;
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        rx.BusyReads = true;
        for (var i = 0; i < 121; i++)
        {
            clock.AdvanceMs(5_000);
            Assert.True(hub.PollTick());
        }
        Assert.Equal(2, rxOpens());
        Assert.Single(lines, l => l.Contains("rx busy spell end"));
        Assert.False(hub.TxThrottled);
    }

    [Fact]
    public async Task A_long_busy_spell_never_silences_the_tx_and_uploads_and_live_frames_keep_going_without_echoes()
    {
        var (hub, net, tx, rx, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);

        bool IsRgbPart(byte[] f) => f.Length >= 24 && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync;

        rx.BusyReads = true;
        Assert.True(hub.PollTick());
        // Spell ages that spanned the old pause and TX-on phases, up to minutes in.
        foreach (var stepMs in new[] { 3_000, 10_000, 10_000, 20_000, 60_000, 120_000 })
        {
            clock.AdvanceMs(stepMs);
            Assert.True(hub.PollTick());
            Assert.True(hub.TxThrottled);

            tx.SentFrames.Clear();
            Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100));
            Assert.NotEmpty(tx.SentFrames.FindAll(IsRgbPart));
            tx.SentFrames.Clear();
            Assert.True(hub.SendRgbFrame(mac, new RgbColor[40], 100, 30, out _));
            Assert.NotEmpty(tx.SentFrames.FindAll(IsRgbPart));
        }
    }

    [Fact]
    public void The_tx_payload_history_sums_whole_seconds_and_forgets_old_ones()
    {
        var history = new Slv3Hub.TxPayloadHistory();
        history.Add(10_000);
        history.Add(10_500);
        history.Add(13_000);
        Assert.Equal(1, history.Sum(13_900, 1));
        Assert.Equal(3, history.Sum(13_900, 4));
        Assert.Equal(1, history.Sum(20_000, 8));
        Assert.Equal(0, history.Sum(100_000, 30));
    }

    private static (Slv3Hub Hub, FakeSlv3Network Net, FakeTxTransport Tx, FakeRxTransport Rx, Func<int> RxOpens) CreateConnectedHubCountingRxOpens()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var rxOpens = 0;
        var hub = new Slv3Hub(new FakeDiscovery(), port =>
        {
            if (port.Role == Slv3DongleRole.Tx)
            {
                return tx;
            }
            rxOpens++;
            return rx;
        }) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        return (hub, net, tx, rx, () => rxOpens);
    }

    [Fact]
    public void An_rx_alternating_between_no_reply_and_busy_still_gets_reset()
    {
        var (hub, net, tx, rx) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        for (var i = 0; i < 10; i++)
        {
            rx.FailReads = i % 2 == 0;
            rx.BusyReads = i % 2 == 1;
            Assert.True(hub.PollTick());
        }

        Assert.Single(tx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
    }

    [Fact]
    public void A_busy_spell_past_the_expiry_keeps_the_device_list()
    {
        var clock = new ManualClock();
        var (hub, net, _, rx) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        rx.BusyReads = true;
        for (var i = 0; i < 600; i++)
        {
            clock.AdvanceMs(500);
            Assert.True(hub.PollTick());
        }
        Assert.True(Assert.Single(hub.State.Fans).Stale);

        rx.BusyReads = false;
        Assert.True(hub.PollTick());
        Assert.False(Assert.Single(hub.State.Fans).Stale);
    }

    [Fact]
    public void A_chain_absent_after_a_busy_spell_expires_on_answered_time_only()
    {
        var clock = new ManualClock();
        var (hub, net, _, rx) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        rx.BusyReads = true;
        clock.AdvanceMs(500);
        Assert.True(hub.PollTick());
        clock.AdvanceMs(60_000);
        Assert.True(hub.PollTick());
        Assert.Single(hub.State.Fans);

        rx.BusyReads = false;
        net.Fans.Clear();
        clock.AdvanceMs(500);
        Assert.True(hub.PollTick());
        clock.AdvanceMs(28_000);
        Assert.True(hub.PollTick());
        Assert.Single(hub.State.Fans);

        clock.AdvanceMs(2_000);
        Assert.True(hub.PollTick());
        Assert.Empty(hub.State.Fans);
    }

    [Fact]
    public void A_busy_spell_repeats_a_pwm_target_only_every_few_seconds()
    {
        var clock = new ManualClock();
        var (hub, net, tx, rx) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        rx.BusyReads = true;
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 50));
        for (var i = 0; i < 4; i++)
        {
            clock.AdvanceMs(1_000);
            Assert.True(hub.DriveTick());
        }
        Assert.Equal(1, CountBindFrames(tx));

        clock.AdvanceMs(2_000);
        Assert.True(hub.DriveTick());
        Assert.Equal(2, CountBindFrames(tx));

        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 80));
        Assert.True(hub.DriveTick());
        Assert.Equal(3, CountBindFrames(tx));

        rx.BusyReads = false;
        Ticks(hub, 3);
        Assert.Equal(3, CountBindFrames(tx));
    }

    [Fact]
    public void A_chain_unseen_through_a_busy_spell_is_reported_stale()
    {
        var clock = new ManualClock();
        var (hub, net, _, rx) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        Assert.False(hub.State.Fans[0].Stale);

        rx.BusyReads = true;
        clock.AdvanceMs(4_000);
        Assert.True(hub.PollTick());

        Assert.True(Assert.Single(hub.State.Fans).Stale);
    }

    [Fact]
    public void Getdev_send_failures_count_toward_the_rx_reset_streak_without_failing_the_tick()
    {
        var (hub, net, tx, rx) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        rx.FailSend = true;
        for (var i = 0; i < 4; i++) Assert.True(hub.DriveTick());
        Assert.DoesNotContain(tx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
        Assert.True(hub.DriveTick());

        Assert.Single(tx.SentFrames, f => f.Length >= 1 && f[0] == Slv3Protocol.UsbResetAnother);
        Assert.Single(hub.State.Fans);
    }

    [Fact]
    public void A_tx_that_went_away_is_reopened_in_place_and_the_device_list_survives()
    {
        var net = new FakeSlv3Network();
        var rx = new FakeRxTransport(net);
        var txs = new List<FakeTxTransport>();
        var hub = new Slv3Hub(new FakeDiscovery(), port =>
        {
            if (port.Role != Slv3DongleRole.Tx) return rx;
            var tx = new FakeTxTransport(net);
            txs.Add(tx);
            return tx;
        }) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        txs[0].Dead = true;

        Assert.True(hub.IsConnected);
        Assert.True(hub.PollTick());
        Assert.Equal(2, txs.Count);
        Assert.Single(hub.State.Fans);
        Assert.True(hub.State.IsConnected);
    }

    [Fact]
    public void Chains_go_stale_then_the_link_drops_only_after_both_dongles_are_absent_for_ten_seconds()
    {
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var discovery = new ToggleDiscovery();
        var hub = new Slv3Hub(discovery, port => port.Role == Slv3DongleRole.Tx ? tx : rx, clock.NowMs) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());

        tx.Dead = true;
        rx.Dead = true;
        discovery.TxPresent = false;
        discovery.RxPresent = false;
        Assert.True(hub.PollTick());
        clock.AdvanceMs(9_000);
        Assert.True(hub.PollTick());
        Assert.True(Assert.Single(hub.State.Fans).Stale);

        discovery.TxPresent = true;
        clock.AdvanceMs(5_000);
        Assert.True(hub.PollTick());
        discovery.TxPresent = false;
        Assert.True(hub.PollTick());
        clock.AdvanceMs(9_999);
        Assert.True(hub.PollTick());
        clock.AdvanceMs(1);
        Assert.False(hub.PollTick());
    }

    private sealed class ToggleDiscovery : ISlv3Discovery
    {
        public bool TxPresent { get; set; } = true;
        public bool RxPresent { get; set; } = true;

        public IReadOnlyList<Slv3PortInfo> Discover()
        {
            var ports = new List<Slv3PortInfo>();
            if (TxPresent) ports.Add(new Slv3PortInfo { PortName = "fake-tx", Role = Slv3DongleRole.Tx });
            if (RxPresent) ports.Add(new Slv3PortInfo { PortName = "fake-rx", Role = Slv3DongleRole.Rx });
            return ports;
        }
    }


    // ── Channel scan (MasterInitLocked) ──

    [Fact]
    public void EnsureConnected_scans_channels_when_the_master_answers_off_default()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net) { MasterChannel = 15 };
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx) { ConfirmNewChains = false };

        // One attempt probes a bounded slice of the scan order (each dead
        // channel costs a full read timeout under the hub lock); the cursor
        // resumes across attempts, mirroring the worker's connect retries.
        var connected = false;
        for (var attempt = 0; attempt < 6 && !connected; attempt++)
        {
            connected = hub.EnsureConnected();
        }

        Assert.True(connected);
        Assert.Equal(15, hub.State.Channel);
    }

    [Fact]
    public void EnsureConnected_skips_the_scan_when_the_master_answers_on_the_default_channel()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net); // MasterChannel defaults to Slv3Protocol.DefaultChannel
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx) { ConfirmNewChains = false };

        Assert.True(hub.EnsureConnected());

        Assert.Equal(Slv3Protocol.DefaultChannel, hub.State.Channel);
        Assert.Single(tx.SentFrames, f => f.Length >= 2 && f[0] == Slv3Protocol.UsbGetMac);
    }

    // ── RF_SaveCfg after a confirmed bind/unbind ──

    private static List<byte[]> SaveCfgFrames(FakeTxTransport tx) => tx.SentFrames.FindAll(f =>
        f.Length >= 18 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0
        && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfSaveCfg);

    // ── Bind-save: SaveCfg after an automatic rebind ──

    private static readonly byte[] SecondFanMac = Convert.FromHexString("665544332211");
    private const int BindSaveTicks = Slv3Hub.BindSaveStablePolls + 6;

    // An owned chain that reports unbound, so the lock-on reconcile rebinds it on its own.
    private static (Slv3Hub Hub, FakeSlv3Network Net, FakeTxTransport Tx, ManualClock Clock, SimulatedFan Fan) CreateRebindHub(bool alreadyBound = false)
    {
        var mac = Convert.ToHexString(FanMac);
        var (hub, net, tx, _, clock) = CreateOwnershipHub(new() { [mac] = 4 });
        var fan = alreadyBound
            ? new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 4 }
            : new SimulatedFan { Mac = FanMac };
        net.Fans.Add(fan);
        return (hub, net, tx, clock, fan);
    }

    [Fact]
    public void An_automatic_rebind_is_followed_by_one_savecfg_once_the_chain_is_stable()
    {
        var (hub, _, tx, _, _) = CreateRebindHub();

        Ticks(hub, 3);
        Assert.True(hub.State.Fans[0].BoundToUs);
        Assert.Empty(SaveCfgFrames(tx));

        Ticks(hub, BindSaveTicks);
        Assert.Single(SaveCfgFrames(tx));

        Ticks(hub, BindSaveTicks * 3);
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public void No_savecfg_goes_out_without_a_rebind()
    {
        var (hub, _, tx, _, _) = CreateRebindHub(alreadyBound: true);

        Ticks(hub, BindSaveTicks * 3);

        Assert.Empty(SaveCfgFrames(tx));
    }

    [Fact]
    public void The_bind_save_waits_for_every_owned_chain_to_reach_its_target()
    {
        var (hub, net, tx, clock, _) = CreateRebindHub();
        var second = new SimulatedFan { Mac = SecondFanMac, IgnoresBind = true };
        net.Fans.Add(second);
        hub.OwnedDevicesLoad = () => new Dictionary<string, int> { [Convert.ToHexString(FanMac)] = 4, [Convert.ToHexString(SecondFanMac)] = 5 };

        Ticks(hub, BindSaveTicks * 3);
        Assert.Empty(SaveCfgFrames(tx));

        second.IgnoresBind = false;
        clock.AdvanceMs(15_000);
        Ticks(hub, BindSaveTicks * 2);
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public void A_misread_binding_blocks_the_bind_save_until_the_record_is_clean_again()
    {
        var (hub, _, tx, _, fan) = CreateRebindHub();
        Ticks(hub, 3);

        for (var i = 0; i < BindSaveTicks * 3; i++)
        {
            fan.ReportedRx = i % 2 == 0 ? (byte)54 : null;
            Assert.True(hub.DriveTick());
        }
        Assert.Empty(SaveCfgFrames(tx));

        fan.ReportedRx = null;
        Ticks(hub, BindSaveTicks * 2);
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public void Continuous_effect_uploads_do_not_starve_the_bind_save()
    {
        var (hub, _, tx, clock, _) = CreateRebindHub();
        var mac = Convert.ToHexString(FanMac);
        Ticks(hub, 3);

        for (var i = 0; i < BindSaveTicks * 2; i++)
        {
            hub.SendRgbFrame(mac, new RgbColor[26], 100, 30, out _);
            clock.AdvanceMs(1_000);
            Assert.True(hub.DriveTick());
        }

        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public async Task Late_passes_deferring_for_the_air_budget_do_not_starve_the_bind_save()
    {
        var (hub, _, tx, _, _) = CreateRebindHub();
        var mac = Convert.ToHexString(FanMac);
        Ticks(hub, 3);
        var frames = new byte[30 * 120 * 3];
        new Random(7).NextBytes(frames);

        // The clock stands still, so the late passes defer for their full wait while the polls run.
        var upload = hub.SendRgbWindowResultAsync(mac, frames, 120, 30, 53, 100);
        Assert.False(upload.IsCompleted);
        Ticks(hub, BindSaveTicks);
        Assert.False(upload.IsCompleted);
        Assert.Single(SaveCfgFrames(tx));
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await upload);
        Assert.Equal(0, hub.UploadsInFlight);
    }

    [Fact]
    public void A_second_rebind_inside_the_minimum_interval_defers_its_save_until_the_interval_passes()
    {
        var (hub, net, tx, clock, _) = CreateRebindHub();
        Ticks(hub, BindSaveTicks + 3);
        Assert.Single(SaveCfgFrames(tx));

        net.Fans.Clear();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Ticks(hub, BindSaveTicks * 3);
        Assert.Single(SaveCfgFrames(tx));

        clock.AdvanceMs(Slv3Hub.BindSaveMinIntervalMs);
        Ticks(hub, 2);
        Assert.Equal(2, SaveCfgFrames(tx).Count);
    }

    [Fact]
    public void One_rebind_yields_one_savecfg_however_long_the_clock_runs()
    {
        var (hub, _, tx, clock, _) = CreateRebindHub();
        Ticks(hub, BindSaveTicks);
        Assert.Single(SaveCfgFrames(tx));

        for (var i = 0; i < 5; i++)
        {
            clock.AdvanceMs(Slv3Hub.BindSaveMinIntervalMs + 1);
            Ticks(hub, BindSaveTicks);
        }

        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public void A_binding_change_on_any_chain_blocks_the_bind_save_even_when_no_owned_chain_is_involved()
    {
        var (hub, net, tx, _, _) = CreateRebindHub();
        var stranger = new SimulatedFan { Mac = SecondFanMac, MasterMac = OtherMasterMac, RxType = 3 };
        net.Fans.Add(stranger);
        Ticks(hub, 3);

        for (var i = 0; i < BindSaveTicks * 3; i++)
        {
            stranger.ReportedRx = i % 2 == 0 ? (byte)5 : (byte)3;
            Assert.True(hub.DriveTick());
        }
        Assert.Empty(SaveCfgFrames(tx));

        stranger.ReportedRx = 3;
        Ticks(hub, BindSaveTicks * 2);
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public void A_zeroed_copy_of_a_known_chain_blocks_the_bind_save_while_it_is_reported()
    {
        var (hub, net, tx, _, _) = CreateRebindHub();
        var phantomMac = (byte[])FanMac.Clone();
        phantomMac[1] = phantomMac[2] = phantomMac[3] = 0;
        var phantom = new SimulatedFan { Mac = phantomMac };
        Ticks(hub, 3);
        net.Fans.Add(phantom);

        Ticks(hub, BindSaveTicks * 3);
        Assert.Empty(SaveCfgFrames(tx));

        net.Fans.Remove(phantom);
        Ticks(hub, BindSaveTicks * 2);
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public void A_pending_unbind_blocks_the_armed_bind_save_and_one_save_follows_once_it_settles()
    {
        var (hub, _, tx, _, fan) = CreateRebindHub();
        Ticks(hub, 3);
        Assert.True(hub.State.Fans[0].BoundToUs);

        fan.IgnoresBind = true;
        Assert.True(ManualUnbind(hub, Convert.ToHexString(FanMac)));
        Ticks(hub, BindSaveTicks * 3);
        Assert.Empty(SaveCfgFrames(tx));

        fan.IgnoresBind = false;
        Ticks(hub, BindSaveTicks * 2);
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public void A_bind_save_is_held_back_by_any_recent_savecfg_and_clears_the_pending_config_change_save()
    {
        var (hub, _, tx, clock, _) = CreateRebindHub();
        var mac = Convert.ToHexString(FanMac);
        Ticks(hub, 3);
        hub.SendRgbFrame(mac, new RgbColor[26], 100, 30, out _);
        clock.AdvanceMs(15_000);
        Ticks(hub, 1);
        Assert.Single(SaveCfgFrames(tx)); // the debounced config-change save
        Ticks(hub, BindSaveTicks * 2);
        Assert.Single(SaveCfgFrames(tx)); // bind-save waits out the interval after it

        clock.AdvanceMs(Slv3Hub.BindSaveMinIntervalMs);
        Ticks(hub, 2);
        Assert.Equal(2, SaveCfgFrames(tx).Count);
    }

    [Fact]
    public void The_bind_save_replaces_a_pending_config_change_save()
    {
        var (hub, _, tx, clock, _) = CreateRebindHub();
        Ticks(hub, 3);
        hub.SendRgbFrame(Convert.ToHexString(FanMac), new RgbColor[26], 100, 30, out _);
        Ticks(hub, BindSaveTicks);
        Assert.Single(SaveCfgFrames(tx));

        clock.AdvanceMs(15_000);
        Ticks(hub, 2);

        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public void Bind_saves_are_capped_per_hour_and_the_capped_one_fires_when_the_window_allows()
    {
        var (hub, net, tx, clock, _) = CreateRebindHub();
        Ticks(hub, BindSaveTicks);
        for (var i = 1; i < Slv3Hub.BindSaveMaxPerWindow; i++)
        {
            net.Fans.Clear();
            net.Fans.Add(new SimulatedFan { Mac = FanMac });
            Ticks(hub, 1);
            clock.AdvanceMs(Slv3Hub.BindSaveMinIntervalMs + 1);
            Ticks(hub, BindSaveTicks - 1);
        }
        Assert.Equal(Slv3Hub.BindSaveMaxPerWindow, SaveCfgFrames(tx).Count);

        net.Fans.Clear();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Ticks(hub, 1);
        clock.AdvanceMs(Slv3Hub.BindSaveMinIntervalMs + 1);
        Ticks(hub, BindSaveTicks * 2 - 1);
        Assert.Equal(Slv3Hub.BindSaveMaxPerWindow, SaveCfgFrames(tx).Count);

        // Exactly one window after the first save and not past the periodic save's first due time.
        var elapsed = (Slv3Hub.BindSaveMaxPerWindow) * (Slv3Hub.BindSaveMinIntervalMs + 1);
        clock.AdvanceMs(Slv3Hub.BindSaveWindowMs - elapsed);
        Ticks(hub, 2);
        Assert.Equal(Slv3Hub.BindSaveMaxPerWindow + 1, SaveCfgFrames(tx).Count);
    }

    [Fact]
    public void A_failed_bind_save_send_stays_armed_keeps_the_config_change_save_and_retries_later()
    {
        var (hub, _, tx, clock, _) = CreateRebindHub();
        Ticks(hub, 3);
        hub.SendRgbFrame(Convert.ToHexString(FanMac), new RgbColor[26], 100, 30, out _);
        tx.FailSaveCfg = true;
        Ticks(hub, BindSaveTicks * 2);
        Assert.Single(SaveCfgFrames(tx)); // one failed attempt, no tight retry

        clock.AdvanceMs(15_000);
        Ticks(hub, 1);
        Assert.Equal(2, SaveCfgFrames(tx).Count); // the config-change save was still due

        tx.FailSaveCfg = false;
        clock.AdvanceMs(Slv3Hub.BindSaveRetryMs);
        Ticks(hub, 1);
        Assert.Equal(3, SaveCfgFrames(tx).Count);

        clock.AdvanceMs(Slv3Hub.BindSaveMinIntervalMs + 1);
        Ticks(hub, BindSaveTicks);
        Assert.Equal(3, SaveCfgFrames(tx).Count);
    }

    // Drives hub passes from inside every upload frame, on the sending thread that holds the hub lock.
    private static void DriveFromInsideUpload(Slv3Hub hub, FakeTxTransport tx, List<byte[]> saveFramesSeen)
    {
        var inside = false;
        tx.OnSend = frame =>
        {
            if (inside || frame.Length < 6 || frame[0] != Slv3Protocol.UsbSendRf || frame[5] != Slv3Protocol.RfRgbSync)
            {
                return;
            }
            inside = true;
            Ticks(hub, 3);
            inside = false;
            saveFramesSeen.AddRange(SaveCfgFrames(tx));
        };
    }

    [Fact]
    public void The_bind_save_never_goes_out_between_an_upload_header_and_its_data()
    {
        var (hub, _, tx, _, _) = CreateRebindHub();
        Ticks(hub, 4);
        Assert.Empty(SaveCfgFrames(tx));
        var seen = new List<byte[]>();
        DriveFromInsideUpload(hub, tx, seen);

        hub.SendRgbFrame(Convert.ToHexString(FanMac), new RgbColor[26], 100, 30, out _);
        tx.OnSend = null;

        Assert.Empty(seen);
        Ticks(hub, 2);
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public async Task The_bind_save_never_goes_out_during_a_window_upload_including_its_late_passes()
    {
        var (hub, _, tx, _, _) = CreateRebindHub();
        Ticks(hub, 4);
        var seen = new List<byte[]>();
        DriveFromInsideUpload(hub, tx, seen);

        Assert.True(await hub.SendRgbWindowAsync(Convert.ToHexString(FanMac), new byte[30 * 40 * 3], 40, 30, 53, 100));
        tx.OnSend = null;

        Assert.Empty(seen);
        Ticks(hub, 2);
        Assert.Single(SaveCfgFrames(tx));
    }

    // ── EnsureVideoMode ──

    [Fact]
    public void EnsureVideoMode_arms_once_then_rearms_only_after_reconnect()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();

        Assert.True(hub.EnsureVideoMode());

        Assert.Equal(2, tx.SentFrames.Count); // 1 video-start + 1 prep frame (one known chain)
        Assert.Equal(Slv3Protocol.UsbGetMac, tx.SentFrames[0][0]);
        Assert.Equal(0x01, tx.SentFrames[0][1]);
        Assert.Equal(Slv3Protocol.UsbSendRf, tx.SentFrames[1][0]);
        Assert.Equal(0xFF, tx.SentFrames[1][3]);

        tx.SentFrames.Clear();
        Assert.True(hub.EnsureVideoMode()); // idempotent until disconnect
        Assert.Empty(tx.SentFrames);

        hub.Disconnect();
        Assert.True(hub.EnsureConnected());
        tx.SentFrames.Clear();

        Assert.True(hub.EnsureVideoMode());
        Assert.NotEmpty(tx.SentFrames.FindAll(f => f.Length >= 2 && f[0] == Slv3Protocol.UsbGetMac && f[1] == 0x01));
    }

    // Finds the most recent RF_Bind USB frame (chunk 0) addressed to fanMac,
    // whose bytes [21..25) carry the 4-port PWM tuple (RF-payload [17..21),
    // shifted by the 4-byte USB-frame header).
    private static byte[] LastBindFrame(FakeTxTransport tx, byte[] fanMac)
    {
        byte[]? found = null;
        foreach (var frame in tx.SentFrames)
        {
            if (frame.Length < 25 || frame[0] != Slv3Protocol.UsbSendRf || frame[1] != 0
                || frame[4] != Slv3Protocol.RfFrameType || frame[5] != Slv3Protocol.RfBind)
            {
                continue;
            }
            if (!Slv3Protocol.MacEquals(frame.AsSpan(6, 6), fanMac)) continue;
            found = frame;
        }
        Assert.NotNull(found);
        return found!;
    }

    [Fact]
    public void DriveTick_stops_re_binding_a_converged_chain()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());
        Assert.True(hub.State.Fans[0].BoundToUs);

        // Nothing about the chain's duty has changed, so the keepalive has
        // nothing to say. Re-binding it every tick reboots the real chain
        // controller and drops the LCD screens wired behind it.
        var settled = CountBindFrames(tx);
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Equal(settled, CountBindFrames(tx));
    }

    [Fact]
    public void DriveTick_re_sends_the_pwm_frame_while_the_reported_duty_drifts()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());

        // The chain stops echoing the tuple (L-Connect NeedSyncPwm: a port
        // more than 5 off its target is re-sent every second until it is not).
        net.EchoPwm = false;
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 50));
        var settled = CountBindFrames(tx);
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Equal(settled + 3, CountBindFrames(tx));
    }

    private static (Slv3Hub Hub, FakeSlv3Network Net, FakeTxTransport Tx, SimulatedFan Fan) RunningChain(int percent, int headerPercent, byte devType = 25)
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        var duty = Slv3Protocol.EncodeDuty(percent);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = devType, FanCount = 3, Pwm = new[] { duty, duty, duty, duty } };
        net.HeaderPercent = headerPercent;
        net.Fans.Add(fan);
        return (hub, net, tx, fan);
    }

    // The header reading does not predict whether following it stops a fan, so it plays no part here.
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void A_running_chain_nothing_has_set_is_sent_no_fan_frame(int headerPercent)
    {
        var (hub, _, tx, _) = RunningChain(50, headerPercent);

        Ticks(hub, 10);

        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void A_garbled_echo_does_not_send_a_running_chain_a_fan_frame()
    {
        var (hub, _, tx, fan) = RunningChain(50, 0);
        Ticks(hub, 3);
        var held = fan.Pwm;

        fan.Pwm = new byte[] { 129, 0, 3, 0 };
        Ticks(hub, 1);
        fan.Pwm = held;
        Ticks(hub, 3);

        Assert.Equal(0, CountBindFrames(tx));
    }

    // A chain that restarts reports a zero tuple; one on Auto must follow the board again after every cold boot.
    [Theory]
    [InlineData(0)]
    [InlineData(1200)]
    public void A_chain_that_reports_no_duty_still_gets_the_follow_byte(int rpm)
    {
        var (hub, net, _, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 3, Rpm = rpm });

        Ticks(hub, 2);

        Assert.All(net.Fans[0].Pwm, b => Assert.Equal(Slv3Protocol.PwmFollowMotherboard, b));
    }

    [Fact]
    public void Driving_one_port_leaves_the_ports_nothing_has_set_at_the_duty_they_run()
    {
        var (hub, _, _, fan) = RunningChain(50, 0);
        Ticks(hub, 2);

        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 1, 80));
        Ticks(hub, 2);

        var held = Slv3Protocol.EncodeDuty(50);
        Assert.Equal(new[] { held, Slv3Protocol.EncodeDuty(80), held }, fan.Pwm.Take(3).ToArray());
    }

    [Fact]
    public void A_garbled_first_record_never_becomes_the_duty_of_a_port_nothing_has_set()
    {
        var (hub, _, _, fan) = RunningChain(50, 0);
        fan.Pwm = new byte[] { 3, 127, 127, 0 };
        Ticks(hub, 1);

        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 1, 80));
        Ticks(hub, 3);

        Assert.Equal(Slv3Protocol.EncodeDuty(50), fan.Pwm[0]);
    }

    [Theory]
    [InlineData(20, 0, 50)]
    [InlineData(0, 0, 50)]
    [InlineData(80, 0, 50)]
    [InlineData(20, 40, null)]
    [InlineData(80, 40, null)]
    public void A_released_port_follows_a_live_header_and_otherwise_runs_as_before_or_at_the_safe_duty(int driven, int headerPercent, int? expected)
    {
        var (hub, _, _, fan) = RunningChain(50, headerPercent);
        Ticks(hub, 2);
        var mac = Convert.ToHexString(FanMac);
        for (var port = 0; port < 3; port++) Assert.True(hub.SetPortDuty(mac, port, driven));
        Ticks(hub, 3);

        for (var port = 0; port < 3; port++) Assert.True(hub.SetPortDuty(mac, port, null));
        Ticks(hub, 3);

        var want = expected is { } percent ? Slv3Protocol.EncodeDuty(percent) : Slv3Protocol.PwmFollowMotherboard;
        Assert.All(fan.Pwm.Take(3), b => Assert.Equal(want, b));
    }

    // The thermal guard drives such a fan to full and releases it: it must not stay there because the header reads nothing.
    [Theory]
    [InlineData(900, 6)]
    [InlineData(0, 255)]
    public void A_released_port_follows_again_without_a_header_reading_only_if_its_fan_was_seen_turning_on_it(int rpm, int expected)
    {
        var (hub, net, _, _) = CreateConnectedHub();
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1, Rpm = rpm, Pwm = new byte[] { 6, 6, 6, 6 } };
        net.Fans.Add(fan);
        Ticks(hub, 30);
        var mac = Convert.ToHexString(FanMac);
        Assert.True(hub.SetPortDuty(mac, 0, 100));
        Ticks(hub, 3);
        Assert.Equal(255, fan.Pwm[0]);

        Assert.True(hub.SetPortDuty(mac, 0, null));
        Ticks(hub, 3);

        Assert.Equal(expected, fan.Pwm[0]);
    }

    [Fact]
    public void A_chain_another_controller_sped_up_is_not_slowed_when_it_comes_back()
    {
        var (hub, net, _, fan) = RunningChain(30, 0);
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 1, 60));
        Ticks(hub, 3);

        fan.MasterMac = Convert.FromHexString("010203040506");
        Ticks(hub, 1);
        var fast = Slv3Protocol.EncodeDuty(80);
        fan.Pwm = new[] { fast, fast, fast, fast };
        Ticks(hub, 2);
        fan.MasterMac = net.MasterMac;
        Ticks(hub, 3);

        Assert.Equal(fast, fan.Pwm[0]);
    }

    [Fact]
    public void A_following_chain_that_restarts_with_turning_fans_follows_again()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 3, Rpm = 1200, Pwm = new byte[] { 6, 6, 6, 6 } };
        net.Fans.Add(fan);
        Ticks(hub, 5);

        fan.Pwm = new byte[4];
        net.EchoPwm = false;
        Ticks(hub, 4);
        net.EchoPwm = true;
        Ticks(hub, 2);

        Assert.All(fan.Pwm, b => Assert.Equal(Slv3Protocol.PwmFollowMotherboard, b));
    }

    [Fact]
    public void One_garbled_fan_count_does_not_send_a_fan_the_low_duty_of_its_neighbor()
    {
        var (hub, _, _, fan) = RunningChain(50, 0);
        fan.FanCount = 2;
        Ticks(hub, 2);
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 20));
        Ticks(hub, 3);

        fan.FanCount = 1;
        Ticks(hub, 1);

        Assert.Equal(Slv3Protocol.EncodeDuty(50), fan.Pwm[1]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    public void A_brief_zero_fan_count_does_not_hand_the_ports_nothing_has_set_to_a_live_header(int zeroTicks)
    {
        var clock = new ManualClock();
        var (hub, net, fan) = ChainWithOneSetPort(clock);
        net.HeaderPercent = 40;

        fan.FanCount = 0;
        TicksOneSecondApart(hub, clock, zeroTicks);
        fan.FanCount = 3;
        TicksOneSecondApart(hub, clock, 3);

        AssertOnePortSet(fan);
    }

    // Two low counts with a zero between them are not a repeat.
    [Theory]
    [InlineData(new[] { 1, 0, 0, 0 })]
    [InlineData(new[] { 1, 0, 1 })]
    [InlineData(new[] { 1, 0, 0, 1 })]
    public void A_garbled_lower_count_around_a_brief_zero_leaves_every_fan_as_it_runs(int[] counts)
    {
        var clock = new ManualClock();
        var (hub, net, fan) = ChainWithOneSetPort(clock);
        net.HeaderPercent = 40;

        foreach (var count in counts)
        {
            fan.FanCount = (byte)count;
            TicksOneSecondApart(hub, clock, 1);
            AssertOnePortSet(fan);
        }
        fan.FanCount = 3;
        TicksOneSecondApart(hub, clock, 3);

        AssertOnePortSet(fan);
    }

    [Fact]
    public void A_fan_count_that_stays_zero_is_a_real_removal()
    {
        var clock = new ManualClock();
        var (hub, net, fan) = ChainWithOneSetPort(clock);
        net.HeaderPercent = 40;

        fan.FanCount = 0;
        TicksOneSecondApart(hub, clock, 15);
        fan.FanCount = 3;
        TicksOneSecondApart(hub, clock, 3);

        Assert.Equal(Slv3Protocol.EncodeDuty(20), fan.Pwm[0]);
        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, fan.Pwm[1]);
        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, fan.Pwm[2]);
    }

    [Fact]
    public void A_zero_fan_count_with_another_fan_type_is_not_held()
    {
        var clock = new ManualClock();
        var (hub, net, fan) = ChainWithOneSetPort(clock);
        net.HeaderPercent = 40;

        fan.FanCount = 0;
        fan.FansType = 0;
        TicksOneSecondApart(hub, clock, 3);
        fan.FanCount = 3;
        fan.FansType = 20;
        TicksOneSecondApart(hub, clock, 3);

        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, fan.Pwm[1]);
    }

    [Fact]
    public void A_chain_that_restarts_without_a_header_gives_the_ports_nothing_has_set_the_duty_they_ran()
    {
        var clock = new ManualClock();
        var (hub, net, _, _) = CreateConnectedHub(clock.NowMs);
        var ran = Slv3Protocol.EncodeDuty(70);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 3, FansType = 20, Rpm = 900, Pwm = new[] { ran, ran, ran, ran } };
        net.Fans.Add(fan);
        TicksOneSecondApart(hub, clock, 2);
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 20));
        TicksOneSecondApart(hub, clock, 3);

        fan.FanCount = 0;
        fan.Pwm = new byte[4];
        net.EchoPwm = false;
        TicksOneSecondApart(hub, clock, 2);
        fan.FanCount = 3;
        TicksOneSecondApart(hub, clock, 1);
        net.EchoPwm = true;
        TicksOneSecondApart(hub, clock, 3);

        Assert.Equal(new[] { Slv3Protocol.EncodeDuty(20), ran, ran }, fan.Pwm.Take(3).ToArray());
    }

    [Fact]
    public void A_port_seen_following_a_live_header_follows_again_after_its_chain_restarts()
    {
        var clock = new ManualClock();
        var (hub, net, _, _) = CreateConnectedHub(clock.NowMs);
        var ran = Slv3Protocol.EncodeDuty(70);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 3, FansType = 20, Rpm = 900, Pwm = new[] { ran, ran, ran, ran } };
        net.Fans.Add(fan);
        TicksOneSecondApart(hub, clock, 2);
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 20));
        TicksOneSecondApart(hub, clock, 3);
        net.HeaderPercent = 40;
        net.EchoPwm = false;
        fan.Pwm = new[] { Slv3Protocol.EncodeDuty(20), Slv3Protocol.PwmFollowMotherboard, Slv3Protocol.PwmFollowMotherboard, Slv3Protocol.PwmFollowMotherboard };
        TicksOneSecondApart(hub, clock, 3);
        net.EchoPwm = true;
        TicksOneSecondApart(hub, clock, 2);
        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, fan.Pwm[1]);
        net.HeaderPercent = 0;

        fan.FanCount = 0;
        fan.Pwm = new byte[4];
        net.EchoPwm = false;
        TicksOneSecondApart(hub, clock, 2);
        fan.FanCount = 3;
        TicksOneSecondApart(hub, clock, 1);
        net.EchoPwm = true;
        TicksOneSecondApart(hub, clock, 3);

        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, fan.Pwm[1]);
        Assert.Equal(Slv3Protocol.PwmFollowMotherboard, fan.Pwm[2]);
    }

    private static (Slv3Hub Hub, FakeSlv3Network Net, SimulatedFan Fan) ChainWithOneSetPort(ManualClock clock)
    {
        var (hub, net, _, _) = CreateConnectedHub(clock.NowMs);
        var duty = Slv3Protocol.EncodeDuty(50);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 25, FanCount = 3, FansType = 20, Pwm = new[] { duty, duty, duty, duty } };
        net.Fans.Add(fan);
        TicksOneSecondApart(hub, clock, 2);
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 20));
        TicksOneSecondApart(hub, clock, 3);
        AssertOnePortSet(fan);
        return (hub, net, fan);
    }

    private static void AssertOnePortSet(SimulatedFan fan)
    {
        var held = Slv3Protocol.EncodeDuty(50);
        Assert.Equal(new[] { Slv3Protocol.EncodeDuty(20), held, held }, fan.Pwm.Take(3).ToArray());
    }

    // While the header reads a signal the board may be what keeps the fan turning, so those polls prove nothing.
    [Fact]
    public void A_header_that_comes_and_goes_does_not_prove_that_a_fan_turns_without_it()
    {
        var (hub, net, _, _) = CreateConnectedHub();
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1, Rpm = 900, Pwm = new byte[] { 6, 6, 6, 6 } };
        net.Fans.Add(fan);
        Ticks(hub, 12);
        net.HeaderPercent = 40;
        Ticks(hub, 1);
        net.HeaderPercent = 0;
        Ticks(hub, 12);
        var mac = Convert.ToHexString(FanMac);
        Assert.True(hub.SetPortDuty(mac, 0, 100));
        Ticks(hub, 3);

        Assert.True(hub.SetPortDuty(mac, 0, null));
        Ticks(hub, 3);

        Assert.NotEqual(Slv3Protocol.PwmFollowMotherboard, fan.Pwm[0]);
    }

    [Fact]
    public void A_fan_reseated_on_a_driven_chain_does_not_keep_the_low_duty_of_its_neighbor()
    {
        var (hub, _, _, fan) = RunningChain(50, 0);
        fan.FanCount = 2;
        Ticks(hub, 2);
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 20));
        Ticks(hub, 3);

        fan.FanCount = 1;
        Ticks(hub, 4);
        Assert.Equal(Slv3Protocol.EncodeDuty(20), fan.Pwm[1]);
        fan.FanCount = 2;
        Ticks(hub, 3);

        Assert.Equal(Slv3Protocol.EncodeDuty(50), fan.Pwm[1]);
    }

    [Fact]
    public void A_fan_added_to_a_driven_chain_does_not_keep_the_low_duty_of_its_neighbor()
    {
        var (hub, _, _, fan) = RunningChain(50, 0);
        fan.FanCount = 1;
        Ticks(hub, 2);
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 20));
        Ticks(hub, 3);

        fan.FanCount = 2;
        Ticks(hub, 3);

        Assert.Equal(Slv3Protocol.EncodeDuty(20), fan.Pwm[0]);
        Assert.Equal(Slv3Protocol.EncodeDuty(50), fan.Pwm[1]);
    }

    [Fact]
    public void A_chain_already_following_the_header_stays_so_when_released()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 3, Pwm = new byte[] { 6, 6, 6, 6 } });
        Ticks(hub, 2);

        for (var port = 0; port < 3; port++) Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), port, null));
        Ticks(hub, 3);

        Assert.Equal(0, CountBindFrames(tx));
    }

    [Fact]
    public void Released_hydroshift_radiator_fans_run_at_the_safe_duty_without_a_header_and_follow_it_once_it_is_live()
    {
        var (hub, net, _, fan) = RunningChain(50, 0, devType: 10);
        var mac = Convert.ToHexString(FanMac);
        Assert.True(hub.SetRadiatorFanDuty(mac, 20));
        Ticks(hub, 2);

        Assert.True(hub.SetRadiatorFanDuty(mac, null));
        Ticks(hub, 3);
        Assert.All(fan.Pwm.Take(3), b => Assert.Equal(Slv3Protocol.EncodeDuty(50), b));

        net.HeaderPercent = 40;
        Ticks(hub, 2);
        Assert.All(fan.Pwm, b => Assert.Equal(Slv3Protocol.PwmFollowMotherboard, b));
    }

    [Fact]
    public void The_fan_card_of_a_chain_nothing_has_set_shows_the_duty_it_runs_and_no_nexus_control()
    {
        var (hub, _, _, _) = RunningChain(50, 100);
        Ticks(hub, 2);

        Assert.All(new Nexus.Service.Cooling.Slv3CoolingProvider(hub).GetFanChannels(), ch =>
        {
            Assert.Equal(50, ch.DutyPercent);
            Assert.Equal(Nexus.Service.Models.Cooling.FanModes.Auto, ch.Mode);
        });
    }

    [Fact]
    public void HydroShift_radiator_fans_get_a_lost_speed_increase_once_the_link_recovers()
    {
        var clock = new ManualClock();
        var (hub, net, _, _) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        Assert.True(hub.SetRadiatorFanDuty(mac, 30));
        Assert.True(hub.DriveTick());

        net.EchoPwm = false;
        Assert.True(hub.SetRadiatorFanDuty(mac, 100));
        for (var i = 0; i < 20; i++)
        {
            clock.AdvanceMs(1_000);
            Assert.True(hub.DriveTick());
        }
        net.EchoPwm = true;
        for (var i = 0; i < 300; i++)
        {
            clock.AdvanceMs(1_000);
            Assert.True(hub.DriveTick());
        }

        Assert.Equal(255, net.Fans[0].Pwm[0]);
    }

    private static (Slv3Hub Hub, FakeSlv3Network Net, FakeTxTransport Tx, ManualClock Clock) HydroShiftOnAStuckFanSpeed()
    {
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
        Assert.True(hub.DriveTick());
        net.EchoPwm = false;
        Assert.True(hub.SetRadiatorFanDuty(Convert.ToHexString(FanMac), 100));
        return (hub, net, tx, clock);
    }

    private static void Seconds(Slv3Hub hub, ManualClock clock, int count)
    {
        for (var i = 0; i < count; i++)
        {
            clock.AdvanceMs(1_000);
            Assert.True(hub.DriveTick());
        }
    }

    [Fact]
    public void HydroShift_fan_frame_is_repeated_at_most_once_a_minute_while_the_unit_reports_the_wrong_speed()
    {
        var (hub, _, tx, clock) = HydroShiftOnAStuckFanSpeed();
        Seconds(hub, clock, 20);
        Assert.Equal(3, CountBindFrames(tx));

        Seconds(hub, clock, 300);

        Assert.InRange(CountBindFrames(tx), 7, 8);
    }

    [Fact]
    public void HydroShift_late_fan_frame_waits_until_the_screen_is_not_being_written()
    {
        var (hub, _, tx, clock) = HydroShiftOnAStuckFanSpeed();
        var writing = true;
        hub.UsbAioWriting = () => writing;

        Seconds(hub, clock, 300);
        Assert.Equal(3, CountBindFrames(tx));

        writing = false;
        Seconds(hub, clock, 1);
        Assert.Equal(4, CountBindFrames(tx));
    }

    [Fact]
    public void HydroShift_late_fan_frame_is_not_sent_on_an_old_report()
    {
        var (hub, net, tx, clock) = HydroShiftOnAStuckFanSpeed();
        Seconds(hub, clock, 60);
        var sent = CountBindFrames(tx);

        net.Fans.Clear();
        for (var i = 0; i < 90; i++)
        {
            clock.AdvanceMs(1_000);
            hub.DriveTick();
        }

        Assert.Equal(sent, CountBindFrames(tx));
    }

    // The AIO's USB stream stalls while it is busy on RF, so its fan frame is sent on change, never once per poll.
    [Fact]
    public void HydroShift_fan_frame_is_sent_on_change_with_bounded_retries_never_per_poll()
    {
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
        Assert.True(hub.DriveTick());
        net.EchoPwm = false;
        var mac = Convert.ToHexString(FanMac);

        Assert.True(hub.SetPortDuty(mac, 0, 50));
        for (var i = 0; i < 40; i++)
        {
            clock.AdvanceMs(1_000);
            Assert.True(hub.DriveTick());
        }
        Assert.Equal(3, CountBindFrames(tx));

        Assert.True(hub.SetPortDuty(mac, 0, 70));
        clock.AdvanceMs(1_000);
        Assert.True(hub.DriveTick());
        Assert.Equal(4, CountBindFrames(tx));
        Assert.True(hub.DriveTick());
        Assert.Equal(4, CountBindFrames(tx));
    }

    [Fact]
    public void HydroShift_radiator_fan_duty_is_set_for_every_fan_slot_in_one_call_and_yields_one_frame()
    {
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);

        Assert.True(hub.SetRadiatorFanDuty(mac, 50));
        for (var port = 0; port < 3; port++)
        {
            Assert.Equal(50, hub.GetPortDuty(mac, port));
        }
        Assert.Null(hub.GetPortDuty(mac, 3));
        Assert.True(hub.DriveTick());

        Assert.Equal(1, CountBindFrames(tx));
        Assert.Equal(new byte[] { 127, 127, 127, Slv3Protocol.PwmFollowMotherboard }, LastBindFrame(tx, FanMac).AsSpan(21, 4).ToArray());
    }

    [Fact]
    public void HydroShift_fan_frame_is_not_repeated_once_the_echo_matches()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 3 });
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 50));

        for (var i = 0; i < 10; i++)
        {
            Assert.True(hub.DriveTick());
        }

        Assert.Equal(1, CountBindFrames(tx));
    }

    [Fact]
    public void Unbind_frame_clears_the_master_mac_and_the_chain_reports_no_master()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1 });
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();

        Assert.True(ManualUnbind(hub, Convert.ToHexString(FanMac)));

        var frame = LastBindFrame(tx, FanMac);
        Assert.Equal(new byte[6], frame.AsSpan(12, 6).ToArray());
        Assert.Equal(0, frame[18]);
        Assert.Equal(0, frame[20]);
        Assert.Equal(1, frame[3]);   // steered at the chain's current slot
        Assert.True(hub.DriveTick());
        Assert.Equal("", hub.State.Fans[0].MasterMac);
    }

    [Fact]
    public void Bind_frame_carries_the_ordinal_among_bound_chains_not_the_slot()
    {
        var first = Convert.FromHexString("111111111111");
        var second = Convert.FromHexString("222222222222");
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = first, MasterMac = net.MasterMac, RxType = 3 });
        net.Fans.Add(new SimulatedFan { Mac = second });
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();

        Assert.True(ManualBind(hub, Convert.ToHexString(second)));

        var frame = LastBindFrame(tx, second);
        Assert.Equal(4, frame[18]);   // next slot above the highest one held
        Assert.Equal(2, frame[20]);   // second bound chain in MAC order
        Assert.True(hub.DriveTick());
        Assert.Equal(4, hub.State.Fans[1].Slot);
    }

    [Fact]
    public void DriveTick_sends_the_lconnect_clock_heartbeat_and_a_getmac_every_second()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1 });
        tx.SentFrames.Clear();

        Assert.True(hub.DriveTick());
        Assert.True(hub.PollTick());
        Assert.True(hub.DriveTick());

        var clocks = tx.SentFrames.FindAll(f => f.Length >= 6 && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfClockSync);
        Assert.Equal(2, clocks.Count);
        var clock = clocks[0];
        Assert.Equal(0xFF, clock[3]);                                   // broadcast pipe
        Assert.Equal(new byte[6], clock.AsSpan(6, 6).ToArray());        // fan MAC zero
        Assert.Equal(net.MasterMac, clock.AsSpan(12, 6).ToArray());
        Assert.All(clock.AsSpan(18, 32).ToArray(), b => Assert.Equal(0x14, b));
        Assert.Equal(2, tx.SentFrames.FindAll(f => f.Length >= 2 && f[0] == Slv3Protocol.UsbGetMac).Count);
    }

    [Fact]
    public void DriveTick_re_binds_once_a_port_duty_changes()
    {
        var (hub, net, tx, _) = CreateConnectedHub();
        net.Fans.Add(new SimulatedFan { Mac = FanMac });
        Assert.True(hub.DriveTick());
        Assert.True(ManualBind(hub, Convert.ToHexString(FanMac)));
        Assert.True(hub.DriveTick());
        var settled = CountBindFrames(tx);

        Assert.True(hub.SetPortDuty(Convert.ToHexString(FanMac), 0, 50));
        Assert.True(hub.DriveTick());
        Assert.True(CountBindFrames(tx) > settled);
    }

    [Fact]
    public void BindingChanged_tracks_master_slot_and_channel_only()
    {
        var master = Convert.FromHexString("AABBCCDDEEFF");
        var bound = Record(master, rxType: 3, channel: 8);

        Assert.False(Slv3Hub.BindingChanged(bound, Record(master, rxType: 3, channel: 8, fanCount: 1)));
        Assert.True(Slv3Hub.BindingChanged(bound, Record(master, rxType: 1, channel: 8)));
        Assert.True(Slv3Hub.BindingChanged(bound, Record(master, rxType: 3, channel: 0)));
        Assert.True(Slv3Hub.BindingChanged(bound, Record(new byte[6], rxType: 3, channel: 8)));
    }

    [Fact]
    public void DescribeBinding_reports_bound_only_for_our_master_on_a_valid_slot()
    {
        var master = Convert.FromHexString("AABBCCDDEEFF");

        Assert.Equal("master AABBCCDDEEFF slot 3 ch 8 bound",
            Slv3Hub.DescribeBinding(Record(master, rxType: 3, channel: 8), master));
        Assert.Equal("master AABBCCDDEEFF slot 20 ch 8 unbound",
            Slv3Hub.DescribeBinding(Record(master, rxType: 20, channel: 8), master));
        Assert.Equal("master 000000000000 slot 0 ch 8 unbound",
            Slv3Hub.DescribeBinding(Record(new byte[6], rxType: 0, channel: 8), master));
    }

    [Fact]
    public void TraceBinding_rate_limits_a_flapping_chain_and_reports_its_current_state()
    {
        var (hub, _, _, _) = CreateConnectedHub();
        var master = Convert.FromHexString("AABBCCDDEEFF");
        var slot3 = Record(master, rxType: 3, channel: 8);
        var slot1 = Record(master, rxType: 1, channel: 8);
        var raw = new byte[Slv3Protocol.RecordLength];
        const long Interval = Slv3Hub.BindingLogIntervalMs;

        Assert.Null(hub.TraceBindingLocked("K", slot3, slot3, raw, 0, nowMs: 0));
        Assert.Contains("slot 3 ch 8", hub.TraceBindingLocked("K", slot3, slot1, raw, 0, nowMs: 0));
        Assert.Null(hub.TraceBindingLocked("K", slot1, slot3, raw, 0, nowMs: 500));
        Assert.Null(hub.TraceBindingLocked("K", slot3, slot1, raw, 0, nowMs: 1000));
        Assert.Null(hub.TraceBindingLocked("K", slot1, slot1, raw, 0, nowMs: Interval - 1));

        var settled = hub.TraceBindingLocked("K", slot1, slot1, raw, 0, nowMs: Interval);
        Assert.Contains("now at master AABBCCDDEEFF slot 1 ch 8", settled);
        Assert.Contains("after 2 unlogged change(s)", settled);
        Assert.Null(hub.TraceBindingLocked("K", slot1, slot1, raw, 0, nowMs: 2 * Interval));
        Assert.NotNull(hub.TraceBindingLocked("K", slot1, slot3, raw, 0, nowMs: 2 * Interval));
    }

    private static Slv3DeviceRecord IdentityRecord(byte rxType, byte[] fansType, int fanCount) =>
        new(FanMac, new byte[6], 8, rxType, DevType: 0, fanCount, RightAttach: false,
            new byte[4], fansType, new int[4], new int[4], CmdSeq: 0);

    [Theory]
    [InlineData(new byte[] { 36, 36, 0, 0 }, 2, "slot 3 dev_type 0 fans_type 24240000 effective 36 family SlInf fans 2 leds 88 (44 per fan)")]
    [InlineData(new byte[] { 0, 0, 0, 0 }, 2, "slot 3 dev_type 0 fans_type 00000000 effective 0 family Unknown fans 2 leds 80 (40 per fan, default for an unrecognized type)")]
    [InlineData(new byte[] { 99, 0, 0, 0 }, 1, "slot 3 dev_type 0 fans_type 63000000 effective 99 family Unknown fans 1 leds 40 (40 per fan, default for an unrecognized type)")]
    public void DescribeIdentity_reports_the_protocol_values_and_the_derived_led_count(byte[] fansType, int fans, string expected)
    {
        Assert.Equal(expected, Slv3Hub.DescribeIdentity(IdentityRecord(3, fansType, fans)));
    }

    [Fact]
    public void TraceIdentity_logs_once_per_chain_then_only_on_a_change_and_rate_limited()
    {
        var (hub, _, _, _) = CreateConnectedHub();
        var a = IdentityRecord(3, new byte[] { 36, 36, 0, 0 }, 2);
        var starved = IdentityRecord(3, new byte[4], 2);
        const long Interval = Slv3Hub.IdentityLogIntervalMs;

        Assert.Contains("chain K identity slot 3", hub.TraceIdentityLocked("K", a, nowMs: 0));
        Assert.Null(hub.TraceIdentityLocked("K", a, nowMs: 5 * Interval));
        Assert.Contains("family Unknown", hub.TraceIdentityLocked("K", starved, nowMs: 5 * Interval + 1));
        Assert.Null(hub.TraceIdentityLocked("K", a, nowMs: 6 * Interval));
        var settled = hub.TraceIdentityLocked("K", a, nowMs: 6 * Interval + 2);
        Assert.Contains("family SlInf", settled);
        Assert.DoesNotContain("suppressed", settled);
        Assert.NotNull(hub.TraceIdentityLocked("OTHER", a, nowMs: 6 * Interval + 2));

        // Two changes inside the window are counted and reported once it elapses.
        Assert.Null(hub.TraceIdentityLocked("K", starved, nowMs: 6 * Interval + 3));
        Assert.Null(hub.TraceIdentityLocked("K", a, nowMs: 6 * Interval + 4));
        Assert.Null(hub.TraceIdentityLocked("K", starved, nowMs: 6 * Interval + 5));
        Assert.Contains("after 2 suppressed change(s)", hub.TraceIdentityLocked("K", starved, nowMs: 7 * Interval + 2));
    }

    private static Slv3DeviceRecord Record(byte[] masterMac, byte rxType, byte channel, int fanCount = 3) =>
        new(FanMac, masterMac, channel, rxType, DevType: 0, fanCount, RightAttach: false,
            new byte[4], new byte[4], new int[4], new int[4], CmdSeq: 0);

    // Bind/PWM frames on the wire: a chunkSeq-0 USB frame carrying RF_Bind.
    // First USB chunk of every RF payload with this command; payload byte k sits at frame [4 + k].
    private static List<byte[]> RfFrames(FakeTxTransport tx, byte rfCmd) =>
        tx.SentFrames.FindAll(f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0
            && f[4] == Slv3Protocol.RfFrameType && f[5] == rfCmd);

    private static int CountBindFrames(FakeTxTransport tx)
    {
        var count = 0;
        foreach (var frame in tx.SentFrames)
        {
            if (frame.Length >= 6 && frame[0] == Slv3Protocol.UsbSendRf && frame[1] == 0
                && frame[4] == Slv3Protocol.RfFrameType && frame[5] == Slv3Protocol.RfBind)
            {
                count++;
            }
        }
        return count;
    }

    // ---- Sleep when locked (HydroShift II wireless screen) ----------------

    private static (Slv3Hub Hub, FakeTxTransport Tx, Nexus.Service.Lighting.LcdLockState Lock, ManualClock Clock) LockedAioHub(bool sleepWhenLocked = true, bool nexusWidgets = true, bool usbConnected = false)
    {
        var state = new Nexus.Service.Lighting.LcdLockState();
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs, state);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 });
        hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
        var sleep = sleepWhenLocked;
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: sleep, nexusWidgets: nexusWidgets),
        };
        if (usbConnected)
        {
            hub.UsbAioMac = () => Convert.ToHexString(FanMac);
        }
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 50));
        // The screen has been seen once before any lock, as it is on a running service.
        Assert.True(hub.DriveTick());
        return (hub, tx, state, clock);
    }

    private static int LastAioBrightness(FakeTxTransport tx) => RfFrames(tx, Slv3Protocol.RfAioParams)[^1][47];

    private static int LastAioBrightnessFor(FakeTxTransport tx, byte[] mac) =>
        RfFrames(tx, Slv3Protocol.RfAioParams).FindLast(f => f.AsSpan(6, Slv3Protocol.MacLength).SequenceEqual(mac))![47];

    // The first tick after a lock starts the ramp (still the user's level); a later one past its
    // end shows the settled state.
    private static void LockAndSettle(Slv3Hub hub, Nexus.Service.Lighting.LcdLockState state, ManualClock clock)
    {
        state.Set(true);
        Assert.True(hub.DriveTick());
        clock.AdvanceMs(5000);
        Assert.True(hub.DriveTick());
    }

    private static void UnlockAndSettle(Slv3Hub hub, Nexus.Service.Lighting.LcdLockState state, ManualClock clock)
    {
        state.Set(false);
        Assert.True(hub.DriveTick());
        clock.AdvanceMs(5000);
        Assert.True(hub.DriveTick());
    }

    [Fact]
    public void Lock_fades_the_brightness_byte_to_zero_and_unlock_restores_the_saved_one()
    {
        var (hub, tx, state, clock) = LockedAioHub();
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));

        state.Set(true);
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
        clock.AdvanceMs(750);
        Assert.True(hub.DriveTick());
        Assert.InRange(LastAioBrightness(tx), 1, 29);
        clock.AdvanceMs(2000);
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));

        state.Set(false);
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));
        clock.AdvanceMs(450);
        Assert.True(hub.DriveTick());
        Assert.InRange(LastAioBrightness(tx), 1, 29);
        clock.AdvanceMs(2000);
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public void An_unlock_mid_fade_down_reverses_to_the_saved_level_not_the_step_it_caught()
    {
        var (hub, tx, state, clock) = LockedAioHub();
        state.Set(true);
        Assert.True(hub.DriveTick());
        clock.AdvanceMs(750);
        Assert.True(hub.DriveTick());
        Assert.InRange(LastAioBrightness(tx), 1, 29);

        UnlockAndSettle(hub, state, clock);

        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public void A_lock_mid_fade_up_reverses_down_and_the_next_unlock_still_restores_the_saved_level()
    {
        var (hub, tx, state, clock) = LockedAioHub();
        LockAndSettle(hub, state, clock);
        state.Set(false);
        Assert.True(hub.DriveTick());
        clock.AdvanceMs(450);
        Assert.True(hub.DriveTick());
        Assert.InRange(LastAioBrightness(tx), 1, 29);

        LockAndSettle(hub, state, clock);
        Assert.Equal(0, LastAioBrightness(tx));

        UnlockAndSettle(hub, state, clock);
        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public void The_fade_adds_no_frames_and_leaves_every_other_block_byte_alone()
    {
        var (hub, tx, state, clock) = LockedAioHub();
        Assert.True(hub.DriveTick());
        var lit = RfFrames(tx, Slv3Protocol.RfAioParams)[^1].ToArray();

        state.Set(true);
        Assert.True(hub.DriveTick());
        var before = RfFrames(tx, Slv3Protocol.RfAioParams).Count;
        clock.AdvanceMs(5000);
        Assert.True(hub.DriveTick());

        var frames = RfFrames(tx, Slv3Protocol.RfAioParams);
        Assert.Equal(before + 1, frames.Count);
        var dark = frames[^1].ToArray();
        Assert.Equal(0, dark[47]);
        dark[47] = lit[47];
        Assert.Equal(lit, dark);
    }

    [Fact]
    public void A_screen_with_the_setting_off_stays_lit()
    {
        var (hub, tx, state, clock) = LockedAioHub(sleepWhenLocked: false);

        LockAndSettle(hub, state, clock);

        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public void A_usb_connected_aio_with_nexus_widgets_keeps_its_brightness_byte_on_lock_when_panel_is_not_lock_dark()
    {
        var (hub, tx, state, clock) = LockedAioHub(usbConnected: true, nexusWidgets: true);

        LockAndSettle(hub, state, clock);

        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public void A_usb_connected_aio_drops_rf_brightness_to_zero_immediately_on_lock_resends_zero_and_steps_up_on_unlock()
    {
        var (hub, tx, state, clock) = LockedAioHub(sleepWhenLocked: false, nexusWidgets: true, usbConnected: true);
        var panelLockSleeping = false;
        hub.UsbAioLockDark = () => panelLockSleeping;

        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));

        // Lock starts: USB panel enters IsLockSleeping immediately, so RF brightness drops to 0 on the first tick (no second fade).
        state.Set(true);
        panelLockSleeping = true;
        var beforeLockCount = RfFrames(tx, Slv3Protocol.RfAioParams).Count;
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));

        // Each subsequent tick while locked resends brightness 0.
        clock.AdvanceMs(1000);
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));
        Assert.Equal(beforeLockCount + 2, RfFrames(tx, Slv3Protocol.RfAioParams).Count);

        // Unlock clears lock-sleeping: RF brightness steps up through the unlock fade back to the user's level.
        state.Set(false);
        panelLockSleeping = false;
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));
        clock.AdvanceMs(450);
        Assert.True(hub.DriveTick());
        Assert.InRange(LastAioBrightness(tx), 1, 29);
        clock.AdvanceMs(2000);
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public void A_usb_connected_aio_stays_dark_across_transient_usb_detach_while_locked()
    {
        var (hub, tx, state, clock) = LockedAioHub(sleepWhenLocked: false, nexusWidgets: true, usbConnected: true);
        string? usbMac = Convert.ToHexString(FanMac);
        var panelLockSleeping = false;
        hub.UsbAioMac = () => usbMac;
        hub.UsbAioLockDark = () => panelLockSleeping;

        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));

        state.Set(true);
        panelLockSleeping = true;
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));

        // Transient USB detach clears _params so UsbAioMac returns null while still locked.
        usbMac = null;
        clock.AdvanceMs(1000);
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));

        // Unlocking after detach restores the user's brightness.
        state.Set(false);
        panelLockSleeping = false;
        UnlockAndSettle(hub, state, clock);
        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public async System.Threading.Tasks.Task OnSystemSuspending_zeroes_aio_rf_brightness_when_sleep_blackout_is_on_and_skips_when_off()
    {
        var (hub, tx, _, _) = LockedAioHub(sleepWhenLocked: false, nexusWidgets: true, usbConnected: true);
        var sleepBlackout = false;
        hub.SleepBlackoutEnabled = () => sleepBlackout;

        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));

        // Sleep blackout off: OnSystemSuspending does not send an RfAioParams frame.
        tx.SentFrames.Clear();
        await hub.OnSystemSuspending();
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfAioParams));

        // Sleep blackout on: OnSystemSuspending sends RfAioParams with brightness 0 AFTER the last SaveCfg
        // and latches the suspend flag so subsequent ticks stay at 0 until OnSystemResumed.
        sleepBlackout = true;
        tx.SentFrames.Clear();
        await hub.OnSystemSuspending();
        var aioFrames = RfFrames(tx, Slv3Protocol.RfAioParams);
        Assert.Single(aioFrames);
        Assert.Equal(0, aioFrames[0][47]);
        var firstAio = tx.SentFrames.FindIndex(f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[5] == Slv3Protocol.RfAioParams);
        var lastSave = tx.SentFrames.FindLastIndex(f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[5] == Slv3Protocol.RfSaveCfg);
        Assert.True(lastSave >= 0 && firstAio > lastSave);

        // Next drive tick while still suspended keeps brightness at 0 even when unlocked.
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));

        // Resume clears the suspend flag and restores the user's brightness.
        hub.OnSystemResumed();
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public async System.Threading.Tasks.Task Resume_before_suspend_tail_runs_skips_remaining_savecfg_and_leaves_aio_brightness_clear()
    {
        var state = new Nexus.Service.Lighting.LcdLockState();
        var clock = new ManualClock();
        using var enteredSleep = new System.Threading.ManualResetEventSlim();
        using var releaseSleep = new System.Threading.ManualResetEventSlim();
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx, clock.NowMs, state)
        {
            ConfirmNewChains = false,
            SleepMs = _ =>
            {
                enteredSleep.Set();
                releaseSleep.Wait(TimeSpan.FromSeconds(5));
            },
        };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 });
        hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: false, nexusWidgets: true),
        };
        hub.UsbAioMac = () => Convert.ToHexString(FanMac);
        hub.SleepBlackoutEnabled = () => true;

        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 50));
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));

        tx.SentFrames.Clear();
        var suspendTask = hub.OnSystemSuspending();
        Assert.True(enteredSleep.Wait(TimeSpan.FromSeconds(5)));

        // System resumes before the suspend tail (SaveCfg #2/#3 + zeroing) runs.
        hub.OnSystemResumed();
        releaseSleep.Set();
        await suspendTask;

        // Only SaveCfg #1 ran; SaveCfg #2/#3 and brightness zeroing were skipped.
        Assert.Single(RfFrames(tx, Slv3Protocol.RfSaveCfg));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfAioParams));

        // Next drive tick sends the user's brightness (flag stayed clear).
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public void A_usb_connected_aio_with_nexus_widgets_goes_dark_while_its_streamed_panel_is_lock_dark_and_restores_on_unlock()
    {
        var (hub, tx, state, clock) = LockedAioHub(sleepWhenLocked: false, nexusWidgets: true, usbConnected: true);
        var panelLockDark = false;
        hub.UsbAioLockDark = () => panelLockDark;

        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));

        // Streamed panel enters lock-dark: RF brightness must drop to 0 even though the AIO record's SleepWhenLocked is false.
        panelLockDark = true;
        LockAndSettle(hub, state, clock);
        Assert.Equal(0, LastAioBrightness(tx));

        // Unlock clears lock-dark: RF brightness returns to the user's level.
        panelLockDark = false;
        UnlockAndSettle(hub, state, clock);
        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public void A_wireless_only_aio_ignores_usb_panel_lock_dark_for_both_sleep_settings()
    {
        var (hubOff, txOff, stateOff, clockOff) = LockedAioHub(sleepWhenLocked: false, nexusWidgets: true, usbConnected: false);
        hubOff.UsbAioLockDark = () => true;
        LockAndSettle(hubOff, stateOff, clockOff);
        Assert.Equal(30, LastAioBrightness(txOff));

        var (hubOn, txOn, stateOn, clockOn) = LockedAioHub(sleepWhenLocked: true, nexusWidgets: true, usbConnected: false);
        hubOn.UsbAioLockDark = () => true;
        Assert.True(hubOn.DriveTick());
        clockOn.AdvanceMs(5000);
        Assert.True(hubOn.DriveTick());
        Assert.Equal(30, LastAioBrightness(txOn));

        LockAndSettle(hubOn, stateOn, clockOn);
        Assert.Equal(0, LastAioBrightness(txOn));
        UnlockAndSettle(hubOn, stateOn, clockOn);
        Assert.Equal(30, LastAioBrightness(txOn));
    }

    [Fact]
    public void A_usb_connected_aio_with_nexus_widgets_off_follows_its_own_sleep_setting_not_usb_panel_lock_dark()
    {
        var (hub, tx, state, clock) = LockedAioHub(sleepWhenLocked: false, nexusWidgets: false, usbConnected: true);
        hub.UsbAioLockDark = () => true;

        LockAndSettle(hub, state, clock);

        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public void Usb_panel_lock_dark_only_affects_the_matching_usb_aio_not_other_wireless_devices()
    {
        var otherAioMac = Convert.FromHexString("223344556677");
        var regularFanMac = Convert.FromHexString("334455667788");
        var state = new Nexus.Service.Lighting.LcdLockState();
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs, state);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 });
        net.Fans.Add(new SimulatedFan { Mac = otherAioMac, MasterMac = net.MasterMac, RxType = 2, DevType = 10, FanCount = 0 });
        net.Fans.Add(new SimulatedFan { Mac = regularFanMac, MasterMac = net.MasterMac, RxType = 3, DevType = 0, FanCount = 3 });
        hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: false, nexusWidgets: true),
            [Convert.ToHexString(otherAioMac)] = Slv3Protocol.AioScreenFrom(70, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: false, nexusWidgets: true),
        };
        var panelLockDark = false;
        hub.UsbAioMac = () => Convert.ToHexString(FanMac);
        hub.UsbAioLockDark = () => panelLockDark;

        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 50));
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(otherAioMac), 50));
        Assert.True(hub.SetPortDuty(Convert.ToHexString(regularFanMac), 0, 60));
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightnessFor(tx, FanMac));
        Assert.Equal(70, LastAioBrightnessFor(tx, otherAioMac));

        panelLockDark = true;
        LockAndSettle(hub, state, clock);

        Assert.Equal(0, LastAioBrightnessFor(tx, FanMac));
        Assert.Equal(70, LastAioBrightnessFor(tx, otherAioMac));
        Assert.Contains(hub.State.Fans, f => f.Mac == Convert.ToHexString(regularFanMac) && f.BoundToUs);

        panelLockDark = false;
        UnlockAndSettle(hub, state, clock);

        Assert.Equal(30, LastAioBrightnessFor(tx, FanMac));
        Assert.Equal(70, LastAioBrightnessFor(tx, otherAioMac));
    }

    private static int IndexOfLastRf(FakeTxTransport tx, byte rfCmd) =>
        tx.SentFrames.FindLastIndex(f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == rfCmd);

    private static void PassPeriodicSaveDue(Slv3Hub hub, ManualClock clock)
    {
        clock.AdvanceMs(Slv3Hub.PeriodicFirstSaveMs + Slv3Hub.PeriodicEffectQuietMs + 1000);
        Assert.True(hub.DriveTick());
    }

    [Fact]
    public void A_periodic_savecfg_is_held_while_the_usb_panel_is_lock_dark_and_sent_after_unlock_restores_brightness()
    {
        var (hub, tx, state, clock) = LockedAioHub(sleepWhenLocked: false, nexusWidgets: true, usbConnected: true);
        var panelLockDark = true;
        hub.UsbAioLockDark = () => panelLockDark;
        LockAndSettle(hub, state, clock);
        Assert.Equal(0, LastAioBrightness(tx));

        tx.SentFrames.Clear();
        PassPeriodicSaveDue(hub, clock);
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfSaveCfg));

        panelLockDark = false;
        UnlockAndSettle(hub, state, clock);
        Assert.Equal(30, LastAioBrightness(tx));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfSaveCfg));
        Assert.True(hub.DriveTick());
        var save = IndexOfLastRf(tx, Slv3Protocol.RfSaveCfg);
        Assert.True(save >= 0);
        var lastFullBrightness = tx.SentFrames.FindLastIndex(save, f => f.Length > 47 && f[0] == Slv3Protocol.UsbSendRf && f[5] == Slv3Protocol.RfAioParams && f[47] == 30);
        Assert.True(lastFullBrightness >= 0 && lastFullBrightness < save);
    }

    [Fact]
    public void A_periodic_savecfg_is_held_while_a_wireless_aio_sleeps_on_lock_including_its_fade()
    {
        var (hub, tx, state, clock) = LockedAioHub(sleepWhenLocked: true);
        state.Set(true);
        Assert.True(hub.DriveTick());
        clock.AdvanceMs(450);
        tx.SentFrames.Clear();
        Assert.True(hub.DriveTick());
        Assert.InRange(LastAioBrightness(tx), 0, 29);

        PassPeriodicSaveDue(hub, clock);
        Assert.Equal(0, LastAioBrightness(tx));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfSaveCfg));

        UnlockAndSettle(hub, state, clock);
        Assert.Equal(30, LastAioBrightness(tx));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfSaveCfg));
        Assert.True(hub.DriveTick());
        Assert.Single(RfFrames(tx, Slv3Protocol.RfSaveCfg));
    }

    [Fact]
    public void A_user_brightness_of_zero_does_not_hold_savecfg()
    {
        var state = new Nexus.Service.Lighting.LcdLockState();
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs, state);
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 });
        hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(0, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: false, nexusWidgets: false),
        };
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();

        PassPeriodicSaveDue(hub, clock);

        Assert.Equal(0, LastAioBrightness(tx));
        Assert.Single(RfFrames(tx, Slv3Protocol.RfSaveCfg));
    }


    // A rebinding plain fan (config-change and bind-save source) next to a HydroShift II whose USB panel is lock-dark.
    private static (Slv3Hub Hub, FakeSlv3Network Net, FakeTxTransport Tx, ManualClock Clock, Func<bool> Dark, Action<bool> SetDark) RebindHubWithDarkAio()
    {
        var aioMac = Convert.FromHexString("223344556677");
        var (hub, net, tx, clock, _) = CreateRebindHub();
        net.Fans.Add(new SimulatedFan { Mac = aioMac, MasterMac = net.MasterMac, RxType = 2, DevType = 10, FanCount = 0 });
        hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(aioMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: false, nexusWidgets: true),
        };
        var dark = true;
        hub.UsbAioMac = () => Convert.ToHexString(aioMac);
        hub.UsbAioLockDark = () => dark;
        return (hub, net, tx, clock, () => dark, v => dark = v);
    }

    [Fact]
    public void Bind_save_and_config_change_saves_are_held_while_an_aio_is_forced_dark_and_flush_once_the_pass_after_release()
    {
        var (hub, _, tx, clock, _, setDark) = RebindHubWithDarkAio();
        Ticks(hub, 3);
        Assert.True(hub.State.Fans.First(f => f.Mac == Convert.ToHexString(FanMac)).BoundToUs);
        hub.SendRgbFrame(Convert.ToHexString(FanMac), new RgbColor[26], 100, 30, out _);
        clock.AdvanceMs(15_000);
        Ticks(hub, BindSaveTicks * 2);
        Assert.Equal(0, LastAioBrightness(tx));
        Assert.Empty(SaveCfgFrames(tx));

        setDark(false);
        Assert.True(hub.DriveTick());
        clock.AdvanceMs(5000);
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
        Assert.Empty(SaveCfgFrames(tx));

        Assert.True(hub.DriveTick());
        Assert.Single(SaveCfgFrames(tx));
        clock.AdvanceMs(Slv3Hub.BindSaveMinIntervalMs + 1);
        Ticks(hub, BindSaveTicks);
        Assert.InRange(SaveCfgFrames(tx).Count, 1, 2);
    }

    [Fact]
    public void A_post_bind_manual_save_held_while_forced_dark_stays_due_past_its_window()
    {
        var plainMac = Convert.FromHexString("334455667788");
        var (hub, net, tx, clock, _, setDark) = RebindHubWithDarkAio();
        Ticks(hub, BindSaveTicks * 2);
        net.Fans.Add(new SimulatedFan { Mac = plainMac, FanCount = 3 });
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));
        hub.SetLockBoundDevices(false);
        tx.SentFrames.Clear();
        Assert.True(hub.Bind(Convert.ToHexString(plainMac), out var error), error);
        Ticks(hub, 2);
        clock.AdvanceMs(Slv3Hub.PostBindSaveCfgMs + 1000);
        Assert.True(hub.DriveTick());
        Assert.DoesNotContain(tx.SentFrames, f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[5] == Slv3Protocol.RfSaveCfg);

        setDark(false);
        Assert.True(hub.DriveTick());
        clock.AdvanceMs(5000);
        Ticks(hub, 2);
        Assert.Contains(tx.SentFrames, f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[5] == Slv3Protocol.RfSaveCfg);
    }

    [Fact]
    public void A_dark_aio_that_loses_screen_and_pump_control_is_lit_before_the_next_save_and_then_let_go()
    {
        var otherMac = Convert.FromHexString("223344556677");
        var (hub, tx, state, clock) = LockedAioHub(sleepWhenLocked: true);
        var screens = new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: true, nexusWidgets: true),
            [Convert.ToHexString(otherMac)] = Slv3Protocol.AioScreenFrom(70, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: false, nexusWidgets: true),
        };
        hub.AioScreens = () => screens;
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), null));
        LockAndSettle(hub, state, clock);
        Assert.Equal(0, LastAioBrightnessFor(tx, FanMac));

        // The sleeping AIO drops out of Nexus control (no screen, no pump); the other stays driven.
        screens.Remove(Convert.ToHexString(FanMac));
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();
        PassPeriodicSaveDue(hub, clock);
        Assert.True(hub.DriveTick());
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfSaveCfg));

        state.Set(false);
        TicksThroughUnlockFade(hub, clock, 3);
        Assert.NotEmpty(RfFrames(tx, Slv3Protocol.RfSaveCfg));
        AssertEverySaveFollowsTheUserLevel(tx, Slv3AioScreen.Default.Brightness);
        tx.SentFrames.Clear();
        Ticks(hub, 3);
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfAioParams));
    }

    [Fact]
    public void The_held_save_flushes_one_pass_after_the_restoring_brightness_frame_not_in_the_same_pass()
    {
        var (hub, tx, state, clock) = LockedAioHub(sleepWhenLocked: true);
        LockAndSettle(hub, state, clock);
        PassPeriodicSaveDue(hub, clock);
        state.Set(false);
        clock.AdvanceMs(5000);
        Assert.True(hub.DriveTick());
        clock.AdvanceMs(5000);
        tx.SentFrames.Clear();

        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfSaveCfg));

        Assert.True(hub.DriveTick());
        Assert.Single(RfFrames(tx, Slv3Protocol.RfSaveCfg));
        Assert.Equal(2, RfFrames(tx, Slv3Protocol.RfAioParams).FindAll(f => f[47] == 30).Count);
    }

    private static (Slv3Hub Hub, FakeTxTransport Tx, ManualClock Clock) SuspendAioHub(int suspendLockWaitMs = 300, Action<int>? sleepMs = null)
    {
        var state = new Nexus.Service.Lighting.LcdLockState();
        var clock = new ManualClock();
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx, clock.NowMs, state)
        {
            ConfirmNewChains = false,
            SleepMs = sleepMs ?? (_ => { }),
            SuspendLockWaitMs = suspendLockWaitMs,
        };
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 });
        hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: false, nexusWidgets: true),
        };
        hub.UsbAioMac = () => Convert.ToHexString(FanMac);
        hub.SleepBlackoutEnabled = () => true;
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 50));
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
        return (hub, tx, clock);
    }

    [Fact]
    public async System.Threading.Tasks.Task The_suspend_latch_holds_periodic_savecfg_and_resume_sends_brightness_before_the_held_save()
    {
        var (hub, tx, clock) = SuspendAioHub();
        hub.OnDisplayState(Slv3Hub.DisplayOn);
        await hub.OnSystemSuspending();
        hub.OnDisplayState(Slv3Hub.DisplayOff);
        tx.SentFrames.Clear();

        PassPeriodicSaveDue(hub, clock);
        Assert.Equal(0, LastAioBrightness(tx));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfSaveCfg));

        // Resume lands between ticks: the next tick restores brightness, the one after re-sends it and then saves.
        hub.OnSystemResumed();
        tx.SentFrames.Clear();
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfSaveCfg));
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
        var save = IndexOfLastRf(tx, Slv3Protocol.RfSaveCfg);
        Assert.True(save > IndexOfLastRf(tx, Slv3Protocol.RfAioParams));
    }

    [Fact]
    public async System.Threading.Tasks.Task The_suspend_latch_expires_after_its_timeout_while_the_display_is_not_off()
    {
        var (hub, tx, clock) = SuspendAioHub();
        await hub.OnSystemSuspending();

        clock.AdvanceMs(Slv3Hub.SuspendLatchTimeoutMs - 1000);
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));

        clock.AdvanceMs(1000);
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public async System.Threading.Tasks.Task The_suspend_latch_does_not_expire_while_the_display_is_off()
    {
        var (hub, tx, clock) = SuspendAioHub();
        hub.OnDisplayState(Slv3Hub.DisplayOn);
        await hub.OnSystemSuspending();
        hub.OnDisplayState(Slv3Hub.DisplayOff);

        clock.AdvanceMs(Slv3Hub.SuspendLatchTimeoutMs * 10);
        Assert.True(hub.DriveTick());

        Assert.Equal(0, LastAioBrightness(tx));
    }

    [Fact]
    public async System.Threading.Tasks.Task The_display_turning_on_clears_the_suspend_latch()
    {
        var (hub, tx, _) = SuspendAioHub();
        hub.OnDisplayState(Slv3Hub.DisplayOn);
        await hub.OnSystemSuspending();
        hub.OnDisplayState(Slv3Hub.DisplayOff);
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));

        hub.OnDisplayState(Slv3Hub.DisplayOn);
        Assert.True(hub.DriveTick());

        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public async System.Threading.Tasks.Task A_second_suspend_without_resume_saves_nothing_while_the_last_brightness_sent_is_zero()
    {
        var (hub, tx, _) = SuspendAioHub();
        await hub.OnSystemSuspending();
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));

        tx.SentFrames.Clear();
        await hub.OnSystemSuspending();

        Assert.Empty(RfFrames(tx, Slv3Protocol.RfSaveCfg));
        Assert.Equal(0, LastAioBrightness(tx));

        hub.OnSystemResumed();
        Ticks(hub, 4);
        Assert.Single(RfFrames(tx, Slv3Protocol.RfSaveCfg));
        AssertEverySaveFollowsTheUserLevel(tx);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_tick_between_suspend_savecfgs_after_a_stale_latch_sends_the_user_brightness()
    {
        var gapTicks = new List<int>();
        Slv3Hub? target = null;
        FakeTxTransport? sent = null;
        var armed = false;
        var (hub, tx, _) = SuspendAioHub(sleepMs: _ =>
        {
            if (armed)
            {
                armed = false;
                Assert.True(target!.DriveTick());
                gapTicks.Add(LastAioBrightness(sent!));
            }
        });
        target = hub;
        sent = tx;
        await hub.OnSystemSuspending();
        Assert.True(hub.DriveTick());
        Assert.Equal(0, LastAioBrightness(tx));

        armed = true;
        await hub.OnSystemSuspending();

        Assert.Equal(new[] { 30 }, gapTicks);
        Assert.Equal(0, LastAioBrightness(tx));
    }

    [Fact]
    public async System.Threading.Tasks.Task A_busy_hub_at_the_suspend_brightness_zero_logs_one_warning_and_sends_nothing()
    {
        const string busy = "[lianli-wireless] suspend AIO brightness zero skipped, hub busy";
        var (hub, tx, _) = SuspendAioHub(suspendLockWaitMs: 20);
        using var entered = new System.Threading.ManualResetEventSlim();
        using var release = new System.Threading.ManualResetEventSlim();
        var armed = true;
        tx.OnSend = _ =>
        {
            if (armed)
            {
                armed = false;
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };
        var holder = System.Threading.Tasks.Task.Run(() => hub.DriveTick());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var sentBefore = tx.SentFrames.Count;

        await hub.OnSystemSuspending();
        var sentDuring = tx.SentFrames.Count;
        var log = Nexus.Service.Platform.ServiceLog.RecentLines();
        release.Set();
        Assert.True(await holder);

        Assert.Equal(sentBefore, sentDuring);
        Assert.Contains(busy, log, StringComparison.Ordinal);
    }

    // The last brightness the AIO was sent before each SaveCfg is what that save stores.
    private static void AssertEverySaveFollowsTheUserLevel(FakeTxTransport tx, int level = 30)
    {
        int? last = null;
        foreach (var f in tx.SentFrames)
        {
            if (f.Length <= 47 || f[0] != Slv3Protocol.UsbSendRf || f[1] != 0 || f[4] != Slv3Protocol.RfFrameType)
            {
                continue;
            }
            if (f[5] == Slv3Protocol.RfAioParams)
            {
                last = f[47];
            }
            else if (f[5] == Slv3Protocol.RfSaveCfg)
            {
                Assert.Equal(level, last);
            }
        }
    }

    // The unlock ramp needs time to land on the user's level.
    private static void TicksThroughUnlockFade(Slv3Hub hub, ManualClock clock, int ticks)
    {
        Assert.True(hub.DriveTick());
        clock.AdvanceMs(5000);
        Ticks(hub, ticks);
    }

    [Fact]
    public async System.Threading.Tasks.Task Lock_and_sleep_together_skips_every_suspend_save_after_the_dark_send()
    {
        var dark = false;
        Slv3Hub? target = null;
        var (hub, tx, clock) = SuspendAioHub(sleepMs: _ =>
        {
            dark = true;
            Assert.True(target!.DriveTick());
        });
        target = hub;
        hub.UsbAioLockDark = () => dark;

        await hub.OnSystemSuspending();

        // Save 1 beat the dark send; 2 and 3 came after it.
        Assert.Single(SaveCfgFrames(tx));
        Assert.Equal(0, LastAioBrightness(tx));

        hub.OnSystemResumed();
        dark = false;
        TicksThroughUnlockFade(hub, clock, 4);
        Assert.Equal(30, LastAioBrightness(tx));
        Assert.Single(SaveCfgFrames(tx));
        AssertEverySaveFollowsTheUserLevel(tx);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_suspend_save_waiting_on_an_in_flight_dark_send_is_skipped()
    {
        var dark = false;
        var (hub, tx, _) = SuspendAioHub(suspendLockWaitMs: 10_000);
        hub.UsbAioLockDark = () => dark;
        using var entered = new System.Threading.ManualResetEventSlim();
        using var release = new System.Threading.ManualResetEventSlim();
        tx.OnSend = f =>
        {
            if (f.Length > 47 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[5] == Slv3Protocol.RfAioParams && f[47] == 0 && !entered.IsSet)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };
        dark = true;
        var tick = System.Threading.Tasks.Task.Run(() => hub.DriveTick());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        // The burst starts while the 0 is on its way out and the pass has not recorded the hold yet.
        var suspend = hub.OnSystemSuspending();
        Assert.Empty(SaveCfgFrames(tx));
        release.Set();
        Assert.True(await tick);
        await suspend;

        Assert.Empty(SaveCfgFrames(tx));
    }

    [Fact]
    public async System.Threading.Tasks.Task Lock_then_sleep_later_saves_nothing_while_dark_and_unlock_pays_one_save()
    {
        var dark = true;
        var (hub, tx, clock) = SuspendAioHub();
        hub.UsbAioLockDark = () => dark;
        Ticks(hub, 3);
        clock.AdvanceMs(60_000);

        await hub.OnSystemSuspending();
        hub.OnSystemResumed();
        Ticks(hub, 5);
        Assert.Empty(SaveCfgFrames(tx));

        dark = false;
        TicksThroughUnlockFade(hub, clock, 20);
        Assert.Single(SaveCfgFrames(tx));
        clock.AdvanceMs(Slv3Hub.BindSaveMinIntervalMs + 1);
        Ticks(hub, 20);
        Assert.Single(SaveCfgFrames(tx));
        AssertEverySaveFollowsTheUserLevel(tx);
    }

    [Fact]
    public async System.Threading.Tasks.Task Sleep_without_a_lock_still_sends_three_saves_before_the_dark_send_and_owes_none()
    {
        var (hub, tx, _) = SuspendAioHub();

        await hub.OnSystemSuspending();

        Assert.Equal(3, SaveCfgFrames(tx).Count);
        Assert.True(IndexOfLastRf(tx, Slv3Protocol.RfAioParams) > IndexOfLastRf(tx, Slv3Protocol.RfSaveCfg));
        Assert.Equal(0, LastAioBrightness(tx));

        hub.OnSystemResumed();
        Ticks(hub, 20);
        Assert.Equal(3, SaveCfgFrames(tx).Count);
        AssertEverySaveFollowsTheUserLevel(tx);
    }

    [Fact]
    public void A_lock_saves_an_unsaved_binding_before_going_dark_and_a_lock_with_nothing_unsaved_does_not()
    {
        var (hub, _, tx, clock, _, setDark) = RebindHubWithDarkAio();
        setDark(false);
        Ticks(hub, 4);
        Assert.True(hub.State.Fans.First(f => f.Mac == Convert.ToHexString(FanMac)).BoundToUs);
        Assert.Equal(30, LastAioBrightness(tx));
        Assert.Empty(SaveCfgFrames(tx));

        setDark(true);
        Assert.True(hub.DriveTick());

        // One pass: the save, then the dark frame.
        Assert.Single(SaveCfgFrames(tx));
        Assert.Equal(0, LastAioBrightness(tx));
        Ticks(hub, 5);
        Assert.Single(SaveCfgFrames(tx));

        setDark(false);
        TicksThroughUnlockFade(hub, clock, 3);
        Assert.Equal(30, LastAioBrightness(tx));
        clock.AdvanceMs(Slv3Hub.BindSaveMinIntervalMs + 1);
        Ticks(hub, BindSaveTicks * 2);
        // The save before the dark carried the binding, so no bind-save repeats it.
        Assert.Single(SaveCfgFrames(tx));
        setDark(true);
        Ticks(hub, 5);
        Assert.Single(SaveCfgFrames(tx));
        AssertEverySaveFollowsTheUserLevel(tx);
    }

    [Fact]
    public void A_failed_save_before_dark_stays_owed_until_unlock()
    {
        var (hub, _, tx, clock, _, setDark) = RebindHubWithDarkAio();
        setDark(false);
        Ticks(hub, 4);
        tx.FailSaveCfg = true;
        setDark(true);
        Ticks(hub, 3);
        Assert.Equal(0, LastAioBrightness(tx));

        tx.FailSaveCfg = false;
        tx.SentFrames.Clear();
        Ticks(hub, 5);
        Assert.Empty(SaveCfgFrames(tx));
        setDark(false);
        TicksThroughUnlockFade(hub, clock, 3);
        Assert.Single(SaveCfgFrames(tx));
        AssertEverySaveFollowsTheUserLevel(tx);
    }

    [Fact]
    public void A_binding_changed_while_dark_is_saved_exactly_once_after_unlock()
    {
        var (hub, _, tx, clock, _, setDark) = RebindHubWithDarkAio();
        Ticks(hub, BindSaveTicks * 2);
        Assert.True(hub.State.Fans.First(f => f.Mac == Convert.ToHexString(FanMac)).BoundToUs);
        Assert.Equal(0, LastAioBrightness(tx));
        Assert.Empty(SaveCfgFrames(tx));

        setDark(false);
        TicksThroughUnlockFade(hub, clock, 3);
        Assert.Single(SaveCfgFrames(tx));

        clock.AdvanceMs(Slv3Hub.BindSaveMinIntervalMs + 1);
        Ticks(hub, BindSaveTicks * 3);
        Assert.Single(SaveCfgFrames(tx));
        AssertEverySaveFollowsTheUserLevel(tx);
    }

    [Fact]
    public void An_aio_that_drops_off_the_list_while_dark_keeps_the_owed_save_held()
    {
        var (hub, net, tx, clock, _, setDark) = RebindHubWithDarkAio();
        Ticks(hub, BindSaveTicks);
        var aio = net.Fans.Single(f => f.DevType == 10);
        net.Fans.Remove(aio);
        for (var i = 0; i < 60; i++)
        {
            clock.AdvanceMs(1000);
            Assert.True(hub.DriveTick());
        }
        Assert.DoesNotContain(hub.State.Fans, f => f.Mac == Convert.ToHexString(aio.Mac));
        Assert.Empty(SaveCfgFrames(tx));

        net.Fans.Add(aio);
        Ticks(hub, 5);
        Assert.Empty(SaveCfgFrames(tx));
        setDark(false);
        TicksThroughUnlockFade(hub, clock, 3);
        Assert.Single(SaveCfgFrames(tx));
        AssertEverySaveFollowsTheUserLevel(tx);
    }

    private static void TicksOneSecondApart(Slv3Hub hub, ManualClock clock, int ticks)
    {
        for (var i = 0; i < ticks; i++)
        {
            clock.AdvanceMs(1000);
            Assert.True(hub.DriveTick());
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task An_aio_missing_after_a_resume_to_lock_still_goes_dark_when_it_returns()
    {
        var state = new Nexus.Service.Lighting.LcdLockState();
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs, state);
        var aio = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 };
        net.Fans.Add(aio);
        hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: true, nexusWidgets: false),
        };
        hub.SleepBlackoutEnabled = () => true;
        Ticks(hub, 2);
        Assert.Equal(30, LastAioBrightness(tx));

        await hub.OnSystemSuspending();
        Assert.Equal(0, LastAioBrightness(tx));
        // Off the list before the lock is first read for it.
        net.Fans.Clear();
        TicksOneSecondApart(hub, clock, 50);
        Assert.Empty(hub.State.Fans);
        state.Set(true);
        hub.OnSystemResumed();
        Ticks(hub, 3);

        net.Fans.Add(aio);
        tx.SentFrames.Clear();
        Ticks(hub, 3);
        Assert.NotEmpty(RfFrames(tx, Slv3Protocol.RfAioParams));
        Assert.All(RfFrames(tx, Slv3Protocol.RfAioParams), f => Assert.Equal(0, f[47]));

        state.Set(false);
        TicksThroughUnlockFade(hub, clock, 3);
        Assert.Equal(30, LastAioBrightness(tx));
    }

    [Fact]
    public void An_aio_missing_at_unlock_holds_the_owed_save_until_it_is_sent_its_level_again()
    {
        var (hub, net, tx, clock, _, setDark) = RebindHubWithDarkAio();
        Ticks(hub, BindSaveTicks);
        var aio = net.Fans.Single(f => f.DevType == 10);
        net.Fans.Remove(aio);
        TicksOneSecondApart(hub, clock, 60);
        setDark(false);
        TicksOneSecondApart(hub, clock, 60);
        Assert.DoesNotContain(hub.State.Fans, f => f.Mac == Convert.ToHexString(aio.Mac));
        Assert.Equal(0, LastAioBrightness(tx));
        Assert.Empty(SaveCfgFrames(tx));

        net.Fans.Add(aio);
        TicksThroughUnlockFade(hub, clock, 3);
        Assert.Equal(30, LastAioBrightness(tx));
        Assert.Single(SaveCfgFrames(tx));
        AssertEverySaveFollowsTheUserLevel(tx);
    }

    [Fact]
    public void An_aio_gone_for_good_stops_holding_the_owed_save_after_the_pass_limit()
    {
        var (hub, net, tx, clock, _, setDark) = RebindHubWithDarkAio();
        Ticks(hub, BindSaveTicks);
        net.Fans.Remove(net.Fans.Single(f => f.DevType == 10));

        // The limit does not run while the PC is still locked.
        TicksOneSecondApart(hub, clock, Slv3Hub.DarkUnreachedMaxPasses + 60);
        Assert.Empty(SaveCfgFrames(tx));

        setDark(false);
        TicksOneSecondApart(hub, clock, Slv3Hub.DarkUnreachedMaxPasses - 1);
        Assert.Empty(SaveCfgFrames(tx));
        TicksOneSecondApart(hub, clock, 3);
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public void A_failing_screen_settings_read_while_dark_never_lets_a_save_carry_the_zero()
    {
        var (hub, _, tx, clock, _, setDark) = RebindHubWithDarkAio();
        var good = hub.AioScreens!;
        var failing = false;
        hub.AioScreens = () => failing ? throw new System.IO.IOException("settings locked") : good();
        Ticks(hub, BindSaveTicks);
        Assert.Equal(0, LastAioBrightness(tx));

        failing = true;
        Ticks(hub, BindSaveTicks);
        Assert.Empty(SaveCfgFrames(tx));

        // Unlocked with the read still failing: the last good settings bring the level back.
        setDark(false);
        TicksThroughUnlockFade(hub, clock, 3);
        Assert.Equal(30, LastAioBrightness(tx));
        Assert.Single(SaveCfgFrames(tx));
        AssertEverySaveFollowsTheUserLevel(tx);
    }

    [Fact]
    public void An_aio_whose_screen_settings_go_away_while_dark_is_lit_again_before_any_save()
    {
        var (hub, _, tx, clock, _, setDark) = RebindHubWithDarkAio();
        Ticks(hub, BindSaveTicks);
        Assert.Equal(0, LastAioBrightness(tx));

        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>();
        Ticks(hub, BindSaveTicks);
        Assert.Empty(SaveCfgFrames(tx));

        setDark(false);
        TicksThroughUnlockFade(hub, clock, 3);
        Assert.Single(SaveCfgFrames(tx));
        AssertEverySaveFollowsTheUserLevel(tx, Slv3AioScreen.Default.Brightness);

        // Lit again, so it is let go.
        tx.SentFrames.Clear();
        Ticks(hub, 3);
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfAioParams));
    }

    [Fact]
    public async System.Threading.Tasks.Task A_hub_with_no_hydroshift_keeps_its_suspend_burst_and_writes_nothing_on_lock()
    {
        var (hub, _, tx, _, _) = CreateRebindHub();
        hub.UsbAioLockDark = () => true;
        hub.SleepBlackoutEnabled = () => true;
        Ticks(hub, 4);
        Assert.True(hub.State.Fans[0].BoundToUs);
        Assert.Empty(SaveCfgFrames(tx));

        await hub.OnSystemSuspending();

        Assert.Equal(3, SaveCfgFrames(tx).Count);
        Assert.Empty(RfFrames(tx, Slv3Protocol.RfAioParams));
    }

    [Fact]
    public void A_usb_connected_aio_showing_its_own_screen_still_goes_dark_on_lock()
    {
        var (hub, tx, state, clock) = LockedAioHub(usbConnected: true, nexusWidgets: false);

        LockAndSettle(hub, state, clock);

        Assert.Equal(0, LastAioBrightness(tx));
    }

    [Fact]
    public void An_aio_with_no_usb_cable_goes_dark_even_with_nexus_widgets_on()
    {
        var (hub, tx, state, clock) = LockedAioHub(usbConnected: false, nexusWidgets: true);

        LockAndSettle(hub, state, clock);

        Assert.Equal(0, LastAioBrightness(tx));
    }

    [Fact]
    public void A_screen_that_comes_back_mid_lock_goes_dark_at_once_instead_of_fading_from_the_saved_level()
    {
        var state = new Nexus.Service.Lighting.LcdLockState();
        var clock = new ManualClock();
        var (hub, net, tx, _) = CreateConnectedHub(clock.NowMs, state);
        var fan = new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 10, FanCount = 0 };
        net.Fans.Add(fan);
        hub.AioSensors = () => new Slv3AioSensors(55f, 12f, null, null);
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(FanMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false),
        };
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 50));
        Assert.True(hub.DriveTick());
        Assert.Equal(30, LastAioBrightness(tx));

        // The AIO drops off the controller's list long enough to expire, and the PC locks while it is gone.
        net.Fans.Clear();
        clock.AdvanceMs(40_000);
        Assert.True(hub.DriveTick());
        Assert.Empty(hub.State.Fans);
        state.Set(true);
        Assert.True(hub.DriveTick());

        // It returns mid-lock: a first sight, so it goes straight to dark.
        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());
        Assert.True(hub.SetPumpDuty(Convert.ToHexString(FanMac), 50));
        Assert.True(hub.DriveTick());

        Assert.Equal(0, LastAioBrightness(tx));
    }

    private static (Slv3Hub Hub, FakeSlv3Network Net, FakeTxTransport Tx, FakeRxTransport Rx) CreateConnectedHub(Func<long>? nowMs = null, Nexus.Service.Lighting.LcdLockState? lockState = null)
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx, nowMs, lockState) { ConfirmNewChains = false };
        Assert.True(hub.EnsureConnected());
        return (hub, net, tx, rx);
    }

    // Injectable monotonic clock for chain last-seen/expiry tests.
    private sealed class ManualClock
    {
        private long _nowMs = 1_000_000;
        public long NowMs() => _nowMs;
        public void AdvanceMs(long delta) => _nowMs += delta;
    }

    private sealed class FakeDiscovery : ISlv3Discovery
    {
        public IReadOnlyList<Slv3PortInfo> Discover() => new[]
        {
            new Slv3PortInfo { PortName = "fake-tx", Role = Slv3DongleRole.Tx },
            new Slv3PortInfo { PortName = "fake-rx", Role = Slv3DongleRole.Rx },
        };
    }

    // Discovery of an arbitrary subset of the module's two WinUSB devices.
    private sealed class RoleDiscovery : ISlv3Discovery
    {
        private readonly Slv3DongleRole[] _roles;

        public RoleDiscovery(params Slv3DongleRole[] roles) => _roles = roles;

        public IReadOnlyList<Slv3PortInfo> Discover() =>
            Array.ConvertAll(_roles, role => new Slv3PortInfo { PortName = $"fake-{role}", Role = role });
    }

    // Opens, then answers nothing: the GetMac probe runs its channel slice dry.
    private sealed class SilentTransport : ISlv3Transport
    {
        public SilentTransport(Slv3DongleRole role) => Role = role;

        public bool IsOpen => true;
        public Slv3DongleRole Role { get; }
        public string PortName => "fake-silent";

        public bool RfSend(ReadOnlySpan<byte> frame) => true;
        public byte[] RfRead(int expectedLen) => Array.Empty<byte>();
        public void Dispose() { }
    }

    private sealed class SimulatedFan
    {
        public required byte[] Mac { get; init; }
        /// <summary>A fan that never applies a bind frame.</summary>
        public bool IgnoresBind { get; set; }
        /// <summary>A fan that only hears a bind frame addressed at its current channel and rx pipe.</summary>
        public bool ListensOnItsPipeOnly { get; set; }
        public byte[] MasterMac { get; set; } = new byte[6];
        public byte Channel { get; set; } = Slv3Protocol.DefaultChannel;
        public byte RxType { get; set; }
        /// <summary>A garbled record: the slot the poll reports in place of the one the fan holds.</summary>
        public byte? ReportedRx { get; set; }
        public byte DevType { get; set; } = 25;
        public byte FanCount { get; set; } = 1;
        public byte FansType { get; set; }
        public int Rpm { get; set; }
        // The chain echoes the last bind-frame duty tuple (fans_pwm) and the
        // last sequenced command's seq (cmd_seq), as the Y70 firmware does.
        public byte[] Pwm { get; set; } = new byte[4];
        public byte CmdSeq { get; set; }
    }

    private sealed class FakeSlv3Network
    {
        public byte[] MasterMac { get; } = Convert.FromHexString("AABBCCDDEEFF");
        public List<SimulatedFan> Fans { get; } = new();
        // Off = a chain that never echoes (drift / lost-command tests).
        public bool EchoPwm { get; set; } = true;
        /// <summary>Motherboard header duty in the device-list header; 0 reports no signal.</summary>
        public int HeaderPercent { get; set; }
        public bool EchoCmdSeq { get; set; } = true;
        // A hung TX: every write on any of its handles times out while the handle
        // stays open. The RX's UsbResetAnother restarts it.
        public bool TxWedged { get; set; }
        // A TX that takes writes and never replies; the RX's reset restarts it too.
        public bool TxMute { get; set; }
        /// <summary>A hung TX the RX reset does not revive.</summary>
        public bool TxIgnoresReset { get; set; }
        // Every TX write fails at once, with no timeout.
        public bool TxFailFast { get; set; }
    }

    // Models the TX dongle: records every USB frame sent, and applies an
    // RF_Bind frame's target slot/master/channel to the addressed fan
    // immediately (no RF latency simulated), so the next GetDev report
    // reflects it.
    private sealed class FakeTxTransport : ISlv3Transport
    {
        private readonly FakeSlv3Network _net;
        private byte _lastGetMacChannel;

        public FakeTxTransport(FakeSlv3Network net)
        {
            _net = net;
        }

        /// <summary>The device behind the handle is gone (it re-enumerated).</summary>
        public bool Dead { get; set; }

        public bool IsOpen => !Dead;
        public bool LastWriteTimedOut => _net.TxWedged;
        public Slv3DongleRole Role => Slv3DongleRole.Tx;
        public string PortName => "fake-tx";
        public List<byte[]> SentFrames { get; } = new();

        // Channel the fake master answers GetMac on. Defaults to the protocol
        // default so a hub that never scans still connects on the first probe.
        public byte MasterChannel { get; set; } = Slv3Protocol.DefaultChannel;

        /// <summary>Runs inside every send; lets a test hold the hub lock from the sending thread.</summary>
        public Action<byte[]>? OnSend { get; set; }

        /// <summary>SaveCfg frames are recorded, then reported as failed writes.</summary>
        public bool FailSaveCfg { get; set; }

        public bool RfSend(ReadOnlySpan<byte> frame)
        {
            var copy = frame.ToArray();
            SentFrames.Add(copy);
            OnSend?.Invoke(copy);
            if (_net.TxWedged || _net.TxFailFast)
            {
                return false;
            }
            if (FailSaveCfg && copy.Length >= 6 && copy[0] == Slv3Protocol.UsbSendRf && copy[5] == Slv3Protocol.RfSaveCfg)
            {
                return false;
            }
            if (copy.Length >= 2 && copy[0] == Slv3Protocol.UsbGetMac)
            {
                // GetMac and video-start share USB_CMD 0x11; byte [1] is the
                // requested channel for GetMac and a fixed 0x01 for video-start.
                // Only MasterInitLocked's probe/scan reads the reply that follows,
                // so a video-start's byte [1] never gets mistaken for a channel.
                _lastGetMacChannel = copy[1];
            }
            if (copy.Length >= 25 && copy[0] == Slv3Protocol.UsbSendRf && copy[1] == 0 && copy[5] == Slv3Protocol.RfBind)
            {
                var fanMac = copy.AsSpan(6, 6).ToArray();
                var masterMac = copy.AsSpan(12, 6).ToArray();
                var targetRx = copy[18];
                var targetChannel = copy[19];
                foreach (var fan in _net.Fans)
                {
                    if (!Slv3Protocol.MacEquals(fan.Mac, fanMac))
                    {
                        continue;
                    }
                    if (fan.IgnoresBind || (fan.ListensOnItsPipeOnly && (copy[2] != fan.Channel || copy[3] != fan.RxType)))
                    {
                        break;
                    }
                    fan.RxType = targetRx;
                    fan.Channel = targetChannel;
                    fan.MasterMac = masterMac;
                    if (_net.EchoPwm)
                    {
                        fan.Pwm = copy.AsSpan(21, 4).ToArray();
                    }
                    break;
                }
            }
            if (copy.Length >= 22 && copy[0] == Slv3Protocol.UsbSendRf && copy[1] == 0
                && (copy[5] == Slv3Protocol.RfSelect || copy[5] == Slv3Protocol.RfRebootChain || copy[5] == Slv3Protocol.RfAioSwitchWireless)
                && _net.EchoCmdSeq)
            {
                var fanMac = copy.AsSpan(6, 6).ToArray();
                foreach (var fan in _net.Fans)
                {
                    if (Slv3Protocol.MacEquals(fan.Mac, fanMac))
                    {
                        fan.CmdSeq = copy[21];
                        break;
                    }
                }
            }
            return true;
        }

        public byte[] RfRead(int expectedLen)
        {
            if (_net.TxMute)
            {
                return Array.Empty<byte>();
            }
            var reply = new byte[64];
            reply[0] = Slv3Protocol.UsbGetMac;
            if (_lastGetMacChannel == MasterChannel)
            {
                _net.MasterMac.CopyTo(reply, 1);
            }
            return reply;
        }

        public void Dispose()
        {
        }
    }

    // Models the RX dongle: GetDev replies are generated live from the fake
    // network's current fan states, so a bind/unbind the TX fake just applied
    // is visible on the following RfRead.
    private sealed class FakeRxTransport : ISlv3Transport
    {
        private readonly FakeSlv3Network _net;

        public FakeRxTransport(FakeSlv3Network net)
        {
            _net = net;
        }

        public bool Dead { get; set; }

        public bool IsOpen => !Dead;
        public Slv3DongleRole Role => Slv3DongleRole.Rx;
        public string PortName => "fake-rx";
        public List<byte[]> SentFrames { get; } = new();

        // Simulates a wedged RX MCU: the GetDev write succeeds but the reply
        // carries no valid echo, driving the 5-consecutive-failure reset path.
        public bool FailReads { get; set; }

        // Simulates a dead USB handle: the GetDev write itself fails, which
        // DriveTick treats as fatal (no reset streak, immediate false).
        public bool FailSend { get; set; }

        public bool RfSend(ReadOnlySpan<byte> frame)
        {
            var copy = frame.ToArray();
            SentFrames.Add(copy);
            if (FailSend && copy.Length >= 1 && copy[0] == Slv3Protocol.UsbSendRf)
            {
                return false;
            }
            if (copy.Length >= 1 && copy[0] == Slv3Protocol.UsbResetAnother)
            {
                if (!_net.TxIgnoresReset)
                {
                    _net.TxWedged = false;
                    _net.TxMute = false;
                }
            }
            return true;
        }

        // Simulates the RX answering "no device list this cycle": one frame
        // opening with 0, which the transport hands back as-is.
        public bool BusyReads { get; set; }

        public byte[] RfRead(int expectedLen)
        {
            if (FailReads)
            {
                return Array.Empty<byte>();
            }
            if (BusyReads)
            {
                var busy = new byte[Slv3Protocol.UsbPacketSize];
                busy[1] = 0x03;
                return busy;
            }
            var buf = new byte[Slv3Protocol.RecordHeaderLength + _net.Fans.Count * Slv3Protocol.RecordLength];
            buf[0] = Slv3Protocol.UsbSendRf;
            buf[1] = (byte)_net.Fans.Count;
            buf[2] = (byte)(100 - _net.HeaderPercent);
            buf[3] = (byte)_net.HeaderPercent;
            for (var i = 0; i < _net.Fans.Count; i++)
            {
                var offset = Slv3Protocol.RecordHeaderLength + i * Slv3Protocol.RecordLength;
                var rec = buf.AsSpan(offset);
                var fan = _net.Fans[i];
                fan.Mac.CopyTo(rec);
                fan.MasterMac.CopyTo(rec.Slice(6));
                rec[12] = fan.Channel;
                rec[13] = fan.ReportedRx ?? fan.RxType;
                rec[18] = fan.DevType;
                rec[19] = fan.FanCount;
                rec.Slice(24, 4).Fill(fan.FansType);
                for (var p = 0; p < Slv3Protocol.PortsPerRecord; p++)
                {
                    rec[28 + p * 2] = (byte)(fan.Rpm >> 8);
                    rec[29 + p * 2] = (byte)fan.Rpm;
                }
                fan.Pwm.CopyTo(rec.Slice(36, 4));
                rec[40] = fan.CmdSeq;
                rec[41] = Slv3Protocol.RecordValidator;
            }
            // Firmware sends only the requested pages: the header still reports the
            // true device count, but records past PageLength * pageCount bytes are
            // truncated. A one-page poll of >10 fans therefore drops the overflow.
            return buf.Length <= expectedLen ? buf : buf[..expectedLen];
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void A_new_chain_is_listed_only_once_the_third_poll_confirms_it()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx);
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new SimulatedFan { Mac = FanMac });

        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Empty(hub.State.Fans);

        Assert.True(hub.DriveTick());
        Assert.Single(hub.State.Fans);
    }

    [Fact]
    public void A_chain_missed_by_one_poll_under_rf_load_is_still_listed()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx);
        Assert.True(hub.EnsureConnected());
        var fan = new SimulatedFan { Mac = FanMac };
        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());
        net.Fans.Remove(fan);
        Assert.True(hub.DriveTick());
        net.Fans.Add(fan);

        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());

        Assert.Single(hub.State.Fans);
    }

    [Fact]
    public void A_sighting_outside_the_confirm_window_starts_over()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx);
        Assert.True(hub.EnsureConnected());
        var fan = new SimulatedFan { Mac = FanMac };
        net.Fans.Add(fan);
        Assert.True(hub.DriveTick());
        net.Fans.Remove(fan);
        for (var i = 0; i < Slv3Hub.ChainConfirmWindowPolls; i++) Assert.True(hub.DriveTick());
        net.Fans.Add(fan);

        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        Assert.Empty(hub.State.Fans);

        Assert.True(hub.DriveTick());
        Assert.Single(hub.State.Fans);
    }

    [Fact]
    public void A_mac_read_in_one_poll_only_never_appears()
    {
        var net = new FakeSlv3Network();
        var tx = new FakeTxTransport(net);
        var rx = new FakeRxTransport(net);
        var hub = new Slv3Hub(new FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx);
        Assert.True(hub.EnsureConnected());
        var phantom = new SimulatedFan { Mac = Convert.FromHexString("64F2710066E1"), DevType = 2 };
        net.Fans.Add(phantom);
        Assert.True(hub.DriveTick());
        net.Fans.Remove(phantom);

        for (var i = 0; i < 3; i++) Assert.True(hub.DriveTick());

        Assert.Empty(hub.State.Fans);
    }
}
