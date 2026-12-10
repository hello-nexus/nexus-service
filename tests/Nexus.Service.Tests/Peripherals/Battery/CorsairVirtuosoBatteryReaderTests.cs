using System;
using System.Linq;
using Nexus.Service.Peripherals.Battery;
using Nexus.Service.Peripherals.Hid;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

[Collection("ServiceTextGlobal")]
public class CorsairVirtuosoBatteryReaderTests
{
    private const string CommandPath = @"\\?\hid#vid_1b1c&pid_0a3e&mi_04#7&abc&0&0000#{guid}";
    private const string AudioPath = @"\\?\hid#vid_1b1c&pid_0a3e&mi_03#7&abc&0&0000#{guid}";

    private sealed class Rig
    {
        public FakeClock Clock { get; } = new();
        public FakeHidEnumerator Hid { get; } = new();
        public FakeHidDevice Device { get; }
        public PeripheralBatteryStore Store { get; } = new();
        public string LogDir { get; }
        public bool Present { get; set; } = true;
        // The dongle's 0A46 identity: plugged in, headset off.
        public bool Idle { get; set; }
        public CorsairVirtuosoBatteryReader Reader { get; }

        // What the headset answers: battery per-mille and charging value, or silence.
        public int? PerMille { get; set; } = 610;
        public int Charging { get; set; } = 2;
        public bool Silent { get; set; }

        public Rig()
        {
            Device = new FakeHidDevice(Clock);
            Hid.Device = Device;
            Hid.Infos.Add(new HidDeviceInfo { VendorId = 0x1B1C, ProductId = 0x0A3E, Path = AudioPath, UsagePage = 0x000C, OutputReportByteLength = 65 });
            Hid.Infos.Add(new HidDeviceInfo { VendorId = 0x1B1C, ProductId = 0x0A3E, Path = CommandPath, UsagePage = 0xFF42, OutputReportByteLength = 65, InputReportByteLength = 65 });
            Device.OnWrite = (request, device) =>
            {
                if (Silent || request[0] != 0x02)
                {
                    return;
                }
                var value = request[3] == 0x0F ? PerMille ?? 0 : Charging;
                device.Enqueue(new byte[] { 0x01, 0x01, 0x02, 0x00, (byte)(value & 0xFF), (byte)(value >> 8) });
            };
            var log = BatteryTestLog.Create(out var dir);
            LogDir = dir;
            Reader = new CorsairVirtuosoBatteryReader(Hid, Store, log, pid => pid == 0x0A3E ? Present : pid == 0x0A46 && Idle, () => Clock.Ms, ms => Clock.Ms += ms);
        }

        public string Log => BatteryTestLog.Read(LogDir);
    }

    private static HardwareComponentView Single(PeripheralBatteryStore store)
    {
        var component = Assert.Single(store.Components());
        return new HardwareComponentView(component);
    }

    private sealed class HardwareComponentView
    {
        private readonly Nexus.Service.Models.Sensors.HardwareComponent _c;

        public HardwareComponentView(Nexus.Service.Models.Sensors.HardwareComponent c)
        {
            _c = c;
        }

        public Nexus.Service.Models.Sensors.HardwareSensor? Sensor(string suffix) => _c.Sensors.FirstOrDefault(s => s.Id.EndsWith(suffix, StringComparison.Ordinal));
        public string Name => _c.Name;
    }

    [Fact]
    public void Attach_matches_only_the_command_interface_and_opens_nothing_else()
    {
        var rig = new Rig();

        rig.Reader.Step();

        Assert.Equal(new[] { CommandPath }, rig.Hid.OpenedPaths);
        Assert.Equal(new[] { "&mi_04" }, rig.Hid.Markers.Distinct());
    }

    [Fact]
    public void First_poll_reads_twice_and_publishes_the_exact_percent()
    {
        var rig = new Rig();

        rig.Reader.Step();

        var view = Single(rig.Store);
        Assert.Equal("Corsair Virtuoso SE", view.Name);
        Assert.Equal(61f, view.Sensor("/level")!.Value);
        Assert.False(view.Sensor("/level")!.Stale);
        Assert.Equal(0f, view.Sensor("/charging")!.Value);
        // Two battery reads and two charging reads, one request at a time.
        Assert.Equal(new byte[] { 0x0F, 0x0F, 0x10, 0x10 }, rig.Device.Writes.Select(w => w[3]).ToArray());
        Assert.All(rig.Device.Writes, w => Assert.Equal(new byte[] { 0x02, 0x09, 0x02 }, w[..3]));
    }

    [Fact]
    public void A_headset_that_does_not_answer_is_listed_asleep_without_a_level()
    {
        var rig = new Rig { Silent = true };

        rig.Reader.Step();

        var view = Single(rig.Store);
        Assert.Equal("Asleep", view.Sensor("/status")!.Formatted);
        Assert.Null(view.Sensor("/level"));
        Assert.Contains("store: headset created as Asleep", rig.Log);
    }

    [Fact]
    public void A_known_headset_that_goes_quiet_is_marked_asleep_and_keeps_its_last_level()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Silent = true;
        rig.Clock.Ms += (long)CorsairVirtuosoBatteryReader.PollInterval.TotalMilliseconds;

        rig.Reader.Step();

        var view = Single(rig.Store);
        Assert.Equal(61f, view.Sensor("/level")!.Value);
        Assert.True(view.Sensor("/level")!.Stale);
        Assert.Equal("Asleep", view.Sensor("/status")!.Formatted);
    }

    [Fact]
    public void Polling_waits_for_the_five_minute_cadence()
    {
        var rig = new Rig();
        rig.Reader.Step();
        var writes = rig.Device.Writes.Count;

        rig.Clock.Ms += 60_000;
        rig.Reader.Step();

        Assert.Equal(writes, rig.Device.Writes.Count);
    }

    [Fact]
    public void A_stray_reply_that_slipped_past_the_window_does_not_change_the_value()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.PerMille = 1000;
        rig.Clock.Ms += (long)CorsairVirtuosoBatteryReader.PollInterval.TotalMilliseconds;

        // One read of the new value, then back to the real one: never two agreeing reads of 1000.
        var calls = 0;
        rig.Device.OnWrite = (request, device) =>
        {
            var value = request[3] == 0x0F ? (calls++ == 0 ? 1000 : 610) : 2;
            device.Enqueue(new byte[] { 0x01, 0x01, 0x02, 0x00, (byte)(value & 0xFF), (byte)(value >> 8) });
        };
        rig.Reader.Step();

        Assert.Equal(61f, Single(rig.Store).Sensor("/level")!.Value);
    }

    [Fact]
    public void A_second_get_reply_in_the_window_is_dropped_as_ambiguous()
    {
        var rig = new Rig();
        rig.Device.OnWrite = (request, device) =>
        {
            device.Enqueue(
                new byte[] { 0x01, 0x01, 0x02, 0x00, 0x62, 0x02 },
                new byte[] { 0x01, 0x01, 0x02, 0x00, 0x02, 0x00 });
        };

        rig.Reader.Step();

        Assert.Empty(rig.Store.Components());
        Assert.Contains("Ambiguous", rig.Log);
    }

    [Fact]
    public void A_charging_event_updates_the_state_without_a_poll()
    {
        var rig = new Rig();
        rig.Reader.Step();
        var writes = rig.Device.Writes.Count;

        rig.Device.Enqueue(new byte[] { 0x03, 0x01, 0x01, 0x10, 0x00, 0x01 });
        rig.Reader.Step();

        Assert.Equal(1f, Single(rig.Store).Sensor("/charging")!.Value);
        Assert.Equal(writes, rig.Device.Writes.Count);
        Assert.Contains("event charging value 1", rig.Log);
    }

    [Fact]
    public void An_unchanged_reading_after_a_quiet_spell_restores_connected_and_clears_stale()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Silent = true;
        rig.Clock.Ms += (long)CorsairVirtuosoBatteryReader.PollInterval.TotalMilliseconds;
        rig.Reader.Step();
        Assert.True(Single(rig.Store).Sensor("/level")!.Stale);

        rig.Silent = false;
        rig.Clock.Ms += (long)CorsairVirtuosoBatteryReader.PollInterval.TotalMilliseconds;
        rig.Reader.Step();

        var view = Single(rig.Store);
        Assert.False(view.Sensor("/level")!.Stale);
        Assert.Equal("Connected", view.Sensor("/status")!.Formatted);
        Assert.Equal(61f, view.Sensor("/level")!.Value);
    }

    [Fact]
    public void A_bad_status_reply_marks_a_known_headset_asleep_like_silence()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Device.OnWrite = (request, device) => device.Enqueue(new byte[] { 0x01, 0x01, 0x02, 0x01, 0x62, 0x02 });
        rig.Clock.Ms += (long)CorsairVirtuosoBatteryReader.PollInterval.TotalMilliseconds;

        rig.Reader.Step();

        var view = Single(rig.Store);
        Assert.True(view.Sensor("/level")!.Stale);
        Assert.Equal("Asleep", view.Sensor("/status")!.Formatted);
    }

    [Fact]
    public void A_zero_battery_reply_is_never_published()
    {
        var rig = new Rig { PerMille = 0 };

        rig.Reader.Step();

        Assert.Empty(rig.Store.Components());
        Assert.Contains("OutOfRange", rig.Log);
    }

    [Fact]
    public void A_handle_that_keeps_failing_backs_off_then_gives_up_until_the_dongle_returns()
    {
        var rig = new Rig();
        rig.Hid.Device = null;
        for (var i = 0; i < 12; i++)
        {
            rig.Clock.Ms += 31 * 60_000;
            rig.Reader.Step();
        }

        Assert.Equal(FailureBackoff.MaxFailures, rig.Hid.OpenedPaths.Count);
        Assert.Contains("giving up", rig.Log);

        // The dongle leaves and comes back: attempts resume.
        rig.Present = false;
        rig.Reader.Step();
        rig.Present = true;
        rig.Hid.Device = rig.Device;
        rig.Reader.Step();

        Assert.True(rig.Reader.IsOpen);
    }

    [Fact]
    public void Retries_after_a_failed_open_wait_for_the_backoff()
    {
        var rig = new Rig();
        rig.Hid.Device = null;
        rig.Reader.Step();
        var opens = rig.Hid.OpenedPaths.Count;

        rig.Clock.Ms += 10_000;
        rig.Reader.Step();

        Assert.Equal(opens, rig.Hid.OpenedPaths.Count);
    }

    [Fact]
    public void Toggling_the_switch_gives_a_gave_up_reader_a_fresh_start()
    {
        var rig = new Rig();
        rig.Hid.Device = null;
        for (var i = 0; i < FailureBackoff.MaxFailures; i++)
        {
            rig.Clock.Ms += 31 * 60_000;
            rig.Reader.Step();
        }
        rig.Hid.Device = rig.Device;
        rig.Clock.Ms += 31 * 60_000;
        rig.Reader.Step();
        Assert.False(rig.Reader.IsOpen);

        rig.Reader.Shutdown();
        rig.Reader.Step();

        Assert.True(rig.Reader.IsOpen);
    }

    [Fact]
    public void Shutdown_closes_the_handle_and_clears_the_reading()
    {
        var rig = new Rig();
        rig.Reader.Step();

        rig.Reader.Shutdown();

        Assert.True(rig.Device.Closed);
        Assert.Empty(rig.Store.Components());
    }

    [Fact]
    public void An_absent_dongle_opens_nothing()
    {
        var rig = new Rig { Present = false };

        rig.Reader.Step();

        Assert.Empty(rig.Hid.OpenedPaths);
        Assert.Empty(rig.Hid.Markers);
    }

    [Fact]
    public void An_unplugged_dongle_closes_the_handle_and_keeps_the_headset_listed_as_off()
    {
        var rig = new Rig();
        rig.Reader.Step();

        rig.Present = false;
        rig.Reader.Step();

        Assert.True(rig.Device.Closed);
        var view = Single(rig.Store);
        Assert.Equal("Off", view.Sensor("/status")!.Formatted);
        Assert.Equal(61f, view.Sensor("/level")!.Value);
        Assert.True(view.Sensor("/level")!.Stale);
    }

    [Fact]
    public void A_failing_read_closes_the_handle_and_keeps_the_headset_listed_as_unavailable()
    {
        var rig = new Rig();
        rig.Reader.Step();

        rig.Device.FailReads = true;
        rig.Reader.Step();

        Assert.False(rig.Reader.IsOpen);
        Assert.Equal("Unavailable", Single(rig.Store).Sensor("/status")!.Formatted);
        Assert.Contains("store: headset Connected -> Unavailable (read failed)", rig.Log);
    }

    [Fact]
    public void An_idle_dongle_at_start_lists_the_headset_as_off()
    {
        var rig = new Rig { Present = false, Idle = true };

        rig.Reader.Step();

        Assert.Empty(rig.Hid.OpenedPaths);
        Assert.Equal("Off", Single(rig.Store).Sensor("/status")!.Formatted);
    }

    [Fact]
    public void No_dongle_at_all_lists_nothing()
    {
        var rig = new Rig { Present = false };

        rig.Reader.Step();

        Assert.Empty(rig.Store.Components());
    }

    // Linked, idle, linked again: the read fails mid-flip and the reopen gets no reply before the headset answers.
    [Fact]
    public void Re_enumeration_keeps_the_headset_listed_and_retries_fast_after_the_reopen()
    {
        var rig = new Rig();
        rig.Reader.Step();
        Assert.Equal("Connected", Single(rig.Store).Sensor("/status")!.Formatted);

        // Poll due while the dongle is mid re-enumeration: the read fails.
        rig.Clock.Ms += (long)CorsairVirtuosoBatteryReader.PollInterval.TotalMilliseconds;
        rig.Device.FailReads = true;
        rig.Reader.Step();
        Assert.Equal("Unavailable", Single(rig.Store).Sensor("/status")!.Formatted);

        // The dongle shows up as 0A46 for a moment.
        rig.Present = false;
        rig.Idle = true;
        rig.Reader.Step();
        Assert.Equal("Off", Single(rig.Store).Sensor("/status")!.Formatted);

        // Back as 0A3E: reopen, but the headset does not answer yet.
        rig.Present = true;
        rig.Idle = false;
        rig.Device.FailReads = false;
        rig.Silent = true;
        rig.Clock.Ms += 4_000;
        rig.Reader.Step();
        Assert.True(rig.Reader.IsOpen);
        var asleep = Single(rig.Store);
        Assert.Equal("Asleep", asleep.Sensor("/status")!.Formatted);
        Assert.Equal(61f, asleep.Sensor("/level")!.Value);

        // The headset answers; the retry comes 30 s later, not on the five-minute cadence.
        rig.Silent = false;
        rig.PerMille = 990;
        var writes = rig.Device.Writes.Count;
        rig.Clock.Ms += 29_000;
        rig.Reader.Step();
        Assert.Equal(writes, rig.Device.Writes.Count);
        rig.Clock.Ms += 1_000;
        rig.Reader.Step();

        var view = Single(rig.Store);
        Assert.Equal("Connected", view.Sensor("/status")!.Formatted);
        Assert.Equal(99f, view.Sensor("/level")!.Value);
        Assert.Contains("get 0x0F: Accepted value 990, replies 01010200DE03", rig.Log);
    }

    [Fact]
    public void Fast_retries_stop_after_the_first_minutes_and_fall_back_to_the_cadence()
    {
        var rig = new Rig { Silent = true };
        rig.Reader.Step();
        for (var i = 0; i < 12; i++)
        {
            rig.Clock.Ms += 30_000;
            rig.Reader.Step();
        }
        // About ten retries inside the window, then none until the cadence.
        Assert.InRange(rig.Device.Writes.Count, 9, 12);
        var writes = rig.Device.Writes.Count;

        rig.Clock.Ms += 60_000;
        rig.Reader.Step();

        Assert.Equal(writes, rig.Device.Writes.Count);
    }

    [Fact]
    public void A_missing_entry_is_recreated_as_asleep_on_no_reply()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Store.Remove("corsair-1b1c-0a3e");
        rig.Silent = true;
        rig.Clock.Ms += (long)CorsairVirtuosoBatteryReader.PollInterval.TotalMilliseconds;

        rig.Reader.Step();

        Assert.Equal("Asleep", Single(rig.Store).Sensor("/status")!.Formatted);
    }

    [Fact]
    public void Shutdown_removes_a_headset_listed_while_the_handle_is_closed()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Present = false;
        rig.Reader.Step();

        rig.Reader.Shutdown();

        Assert.Empty(rig.Store.Components());
        Assert.Contains("store: headset removed", rig.Log);
    }
}
