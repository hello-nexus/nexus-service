using System;
using System.Linq;
using Nexus.Service.Peripherals.Battery;
using Nexus.Service.Peripherals.Hid;
using Xunit;
using static Nexus.Service.Peripherals.Battery.LogitechHidppBatteryProtocol;

namespace Nexus.Service.Tests.Peripherals.Battery;

public class LogitechHidppBatteryProtocolTests
{
    // Captured on a G903 behind receiver C539: voltage feature at index 6, 4089 mV.
    private static readonly byte[] G903Voltage = { 0x11, 0x01, 0x06, 0x0D, 0x0F, 0xF9, 0x00 };
    // Captured on a G915 behind receiver C541: voltage feature at index 7, 4114 mV.
    private static readonly byte[] G915Voltage = { 0x11, 0x01, 0x07, 0x0E, 0x10, 0x12 };

    [Fact]
    public void Captured_g903_voltage_reply_is_4089_millivolts()
    {
        Assert.True(TryParseVoltage(G903Voltage, out var mv, out var flags));
        Assert.Equal(4089, mv);
        Assert.Equal(0, flags);
    }

    [Fact]
    public void Captured_g915_voltage_reply_is_4114_millivolts()
    {
        var padded = G915Voltage.Concat(new byte[] { 0x00 }).ToArray();

        Assert.True(TryParseVoltage(padded, out var mv, out _));
        Assert.Equal(4114, mv);
    }

    [Fact]
    public void Requests_use_software_id_0A_and_the_paired_device_index()
    {
        var request = Request(6, 0x08, FnUnifiedStatus, ReadOnlySpan<byte>.Empty);

        Assert.Equal(20, request.Length);
        Assert.Equal(new byte[] { 0x11, 0x06, 0x08, 0x1A }, request[..4]);
    }

    [Fact]
    public void GetFeature_asks_the_root_feature_for_the_id_big_endian()
    {
        var request = GetFeature(1, FeatureUnifiedBattery);

        Assert.Equal(new byte[] { 0x11, 0x01, 0x00, 0x0A, 0x10, 0x04 }, request[..6]);
    }

    [Fact]
    public void Matching_reply_is_paired_by_device_feature_function_and_software_id()
    {
        var request = Request(1, 0x06, FnVoltage, ReadOnlySpan<byte>.Empty);

        Assert.Equal(ReplyKind.Answer, Classify(request, new byte[] { 0x11, 0x01, 0x06, 0x0A, 0x0F, 0xF9, 0x00 }));
        // G HUB's software id, another device, another feature: someone else's traffic.
        Assert.Equal(ReplyKind.Unrelated, Classify(request, new byte[] { 0x11, 0x01, 0x06, 0x0D, 0x0F, 0xF9, 0x00 }));
        Assert.Equal(ReplyKind.Unrelated, Classify(request, new byte[] { 0x11, 0x02, 0x06, 0x0A, 0x0F, 0xF9, 0x00 }));
        Assert.Equal(ReplyKind.Unrelated, Classify(request, new byte[] { 0x11, 0x01, 0x07, 0x0A, 0x0F, 0xF9, 0x00 }));
    }

    [Fact]
    public void Hidpp10_8F_error_is_recognised_for_our_request()
    {
        var request = Request(3, 0x06, FnVoltage, ReadOnlySpan<byte>.Empty);

        Assert.Equal(ReplyKind.Error10, Classify(request, new byte[] { 0x10, 0x03, 0x8F, 0x06, 0x0A, 0x02, 0x00 }));
        // An 8F answering another app's request is not ours.
        Assert.Equal(ReplyKind.Unrelated, Classify(request, new byte[] { 0x10, 0x03, 0x8F, 0x06, 0x0D, 0x02, 0x00 }));
    }

    [Fact]
    public void Hidpp20_error_is_recognised_for_our_request()
    {
        var request = Request(1, 0x08, FnUnifiedStatus, ReadOnlySpan<byte>.Empty);

        Assert.Equal(ReplyKind.Error20, Classify(request, new byte[] { 0x11, 0x01, 0xFF, 0x08, 0x1A, 0x02, 0x00 }));
    }

    [Fact]
    public void Unified_status_layout_is_percent_then_charging_status_then_external_power()
    {
        var report = new byte[20];
        report[0] = 0x11;
        report[4] = 60;
        report[5] = 0x08;
        report[6] = 1;
        report[7] = 1;

        Assert.True(TryParseUnifiedStatus(report, out var percent, out var status, out var external));
        Assert.Equal(60, percent);
        Assert.Equal(1, status);
        Assert.Equal(1, external);
    }

    // OpenRGB's HID++ 2.0 controller documents the status byte: 0 discharging, 1 charging, 2 charging slowly, 3 complete, 4 error, 5 wireless charging.
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(5, true)]
    public void Charging_status_follows_the_documented_codes(int status, bool expected)
    {
        Assert.Equal(expected, Charging(status));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(255)]
    public void An_error_or_unknown_charging_status_says_nothing(int status)
    {
        Assert.Null(Charging(status));
    }

    [Theory]
    [InlineData(0xFF00, 2, 20, true)]
    [InlineData(0xFF00, 1, 7, false)]
    [InlineData(0xFF00, 2, 7, false)]
    [InlineData(0xFF00, 1, 20, false)]
    [InlineData(0x0001, 2, 20, false)]
    [InlineData(0xFF00, 2, 64, false)]
    public void Only_the_long_hidpp_collection_matches(int page, int usage, int outLength, bool expected)
    {
        Assert.Equal(expected, IsLongCollection(page, usage, outLength));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(255)]
    public void An_implausible_percent_is_not_a_reading(int percent)
    {
        var report = new byte[20];
        report[4] = (byte)percent;

        Assert.False(TryParseUnifiedStatus(report, out _, out _, out _));
    }

    [Fact]
    public void Device_key_follows_the_receiver_and_name_not_the_slot()
    {
        var a = DeviceKey(0xC541, "G915 LIGHTSPEED", null);
        var b = DeviceKey(0xC541, "G915 LIGHTSPEED", null);

        Assert.Equal(a, b);
        Assert.StartsWith("logitech-c541-", a);
        Assert.NotEqual(a, DeviceKey(0xC539, "G915 LIGHTSPEED", null));
        Assert.NotEqual(a, DeviceKey(0xC541, "G903 LIGHTSPEED", null));
        Assert.NotEqual(a, DeviceKey(0xC541, "G915 LIGHTSPEED", "serial"));
        Assert.DoesNotContain("serial", DeviceKey(0xC541, "G915 LIGHTSPEED", "serial"));
    }

    [Theory]
    [InlineData("G915 LIGHTSPEED", "Logitech G915 LIGHTSPEED")]
    [InlineData("Logitech G903", "Logitech G903")]
    [InlineData("  ", "Logitech wireless device")]
    public void Display_name_carries_the_brand_once(string device, string expected)
    {
        Assert.Equal(expected, DisplayName(device));
    }
}

public class LogitechHidppBatteryReaderTests
{
    private const string Path = @"\\?\hid#vid_046d&pid_c541&mi_02#7&1&0&0000#{guid}";
    private const string ShortPath = @"\\?\hid#vid_046d&pid_c541&mi_01#7&1&0&0000#{guid}";

    private sealed class Rig
    {
        public FakeClock Clock { get; } = new();
        public FakeHidEnumerator Hid { get; } = new();
        public FakeHidDevice Device { get; }
        public PeripheralBatteryStore Store { get; } = new();
        public string LogDir { get; }
        public LogitechHidppBatteryReader Reader { get; }

        // Slot 1 hosts the device under test; every other slot never answers (empty or asleep).
        public bool UnifiedBattery { get; set; } = true;
        public bool VoltageBattery { get; set; }
        public bool Asleep { get; set; }
        public int Percent { get; set; } = 60;
        public int ChargingStatus { get; set; }
        public string Name { get; set; } = "G915 LIGHTSPEED";

        public Rig()
        {
            Device = new FakeHidDevice(Clock);
            Hid.Device = Device;
            Hid.Infos.Add(new HidDeviceInfo { VendorId = 0x046D, ProductId = 0xC541, Path = Path, UsagePage = 0xFF00, Usage = 2, OutputReportByteLength = 20, InputReportByteLength = 20, Serial = "RX-SERIAL" });
            // The short collection of the same receiver must never be opened.
            Hid.Infos.Add(new HidDeviceInfo { VendorId = 0x046D, ProductId = 0xC541, Path = ShortPath, UsagePage = 0xFF00, Usage = 1, OutputReportByteLength = 7, InputReportByteLength = 7 });
            Device.OnWrite = Respond;
            var log = BatteryTestLog.Create(out var dir);
            LogDir = dir;
            Reader = new LogitechHidppBatteryReader(0xC541, Hid, Store, log, pid => pid == 0xC541, () => Clock.Ms);
        }

        public string Log => BatteryTestLog.Read(LogDir);

        private void Respond(byte[] request, FakeHidDevice device)
        {
            if (Asleep || request[1] != 1)
            {
                return;
            }
            var reply = new byte[20];
            reply[0] = 0x11;
            reply[1] = 1;
            reply[2] = request[2];
            reply[3] = request[3];
            if (request[2] == 0x00)
            {
                var id = (request[4] << 8) | request[5];
                reply[4] = id switch
                {
                    0x1004 => UnifiedBattery ? (byte)8 : (byte)0,
                    0x1001 => VoltageBattery ? (byte)6 : (byte)0,
                    0x0005 => 2,
                    _ => 0,
                };
            }
            else if (request[2] == 2 && request[3] >> 4 == 0)
            {
                reply[4] = (byte)Name.Length;
            }
            else if (request[2] == 2)
            {
                var offset = request[4];
                var chars = System.Text.Encoding.ASCII.GetBytes(Name).Skip(offset).Take(16).ToArray();
                chars.CopyTo(reply, 4);
            }
            else if (request[2] == 8)
            {
                reply[4] = (byte)Percent;
                reply[5] = 0x08;
                reply[6] = (byte)ChargingStatus;
            }
            else if (request[2] == 6)
            {
                reply[4] = 0x0F;
                reply[5] = 0xF9;
                reply[6] = 0x00;
            }
            device.Enqueue(reply);
        }
    }

    [Fact]
    public void A_unified_battery_device_publishes_percent_and_charging_under_a_stable_id()
    {
        var rig = new Rig { ChargingStatus = 1 };

        rig.Reader.Step();
        rig.Reader.Step();

        var component = Assert.Single(rig.Store.Components());
        Assert.StartsWith("battery/peripheral/logitech-c541-", component.Id);
        Assert.Equal("Logitech G915 LIGHTSPEED", component.Name);
        Assert.Equal(60f, component.Sensors.Single(s => s.Id.EndsWith("/level", StringComparison.Ordinal)).Value);
        Assert.Equal(1f, component.Sensors.Single(s => s.Id.EndsWith("/charging", StringComparison.Ordinal)).Value);
    }

    [Fact]
    public void A_voltage_only_device_publishes_nothing_but_logs_the_millivolts()
    {
        var rig = new Rig { UnifiedBattery = false, VoltageBattery = true };

        rig.Reader.Step();
        rig.Reader.Step();

        Assert.Empty(rig.Store.Components());
        Assert.Contains("4089 mV flags 00", rig.Log);
    }

    [Fact]
    public void Requests_only_go_to_paired_device_slots_under_the_long_collection()
    {
        var rig = new Rig();

        rig.Reader.Step();

        Assert.Equal(new[] { Path }, rig.Hid.OpenedPaths);
        Assert.All(rig.Device.Writes, w =>
        {
            Assert.Equal(20, w.Length);
            Assert.Equal(0x0A, w[3] & 0x0F);
            Assert.InRange(w[1], 1, 6);
        });
    }

    [Fact]
    public void A_device_without_a_battery_never_makes_a_step_return_without_waiting_after_the_retry_window()
    {
        var rig = new Rig { UnifiedBattery = false, VoltageBattery = false };
        rig.Reader.Step();
        rig.Clock.Ms += (long)TimeSpan.FromHours(1).TotalMilliseconds;

        for (var i = 0; i < 3; i++)
        {
            var before = rig.Clock.Ms;
            var wait = rig.Reader.Step();
            Assert.True(wait > TimeSpan.Zero || rig.Clock.Ms > before);
        }
    }

    [Fact]
    public void Empty_slots_are_asked_once_at_open_then_only_every_half_hour()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Reader.Step();
        var emptySlotWrites = rig.Device.Writes.Count(w => w[1] != 1);
        Assert.Equal(5, emptySlotWrites);

        // Five minute polls come and go; the empty slots are left alone.
        for (var i = 0; i < 5; i++)
        {
            rig.Clock.Ms += (long)LogitechHidppBatteryReader.PollInterval.TotalMilliseconds;
            rig.Reader.Step();
        }
        Assert.Equal(emptySlotWrites, rig.Device.Writes.Count(w => w[1] != 1));

        rig.Clock.Ms += 31 * 60_000;
        rig.Reader.Step();
        Assert.Equal(emptySlotWrites * 2, rig.Device.Writes.Count(w => w[1] != 1));
    }

    [Fact]
    public void An_empty_slot_is_logged_once_not_every_pass()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Clock.Ms += 31 * 60_000;
        rig.Reader.Step();
        rig.Clock.Ms += 31 * 60_000;
        rig.Reader.Step();

        var lines = rig.Log.Split('\n').Count(l => l.Contains("dev 3: no answer"));
        Assert.Equal(1, lines);
    }

    [Fact]
    public void The_voltage_feature_is_still_read_every_five_minutes_and_logged()
    {
        var rig = new Rig { UnifiedBattery = false, VoltageBattery = true };
        rig.Reader.Step();
        rig.Reader.Step();

        rig.Clock.Ms += (long)LogitechHidppBatteryReader.PollInterval.TotalMilliseconds;
        rig.Reader.Step();

        Assert.Equal(2, rig.Log.Split('\n').Count(l => l.Contains("4089 mV")));
    }

    [Fact]
    public void A_device_that_errors_is_looked_up_again_and_follows_a_moved_feature_index()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Reader.Step();
        rig.Asleep = true;
        rig.Clock.Ms += (long)LogitechHidppBatteryReader.PollInterval.TotalMilliseconds;
        rig.Reader.Step();

        // It comes back after a re-pair with a different battery name.
        rig.Asleep = false;
        rig.Name = "G915 TKL LIGHTSPEED";
        rig.Clock.Ms += (long)LogitechHidppBatteryReader.PollInterval.TotalMilliseconds;
        rig.Reader.Step();
        rig.Reader.Step();

        var component = Assert.Single(rig.Store.Components());
        Assert.Equal("Logitech G915 TKL LIGHTSPEED", component.Name);
        Assert.False(component.Sensors.Single(s => s.Id.EndsWith("/level", StringComparison.Ordinal)).Stale);
    }

    [Fact]
    public void An_implausible_percent_triggers_a_lookup_and_publishes_nothing()
    {
        var rig = new Rig { Percent = 0 };
        rig.Reader.Step();
        rig.Reader.Step();

        Assert.Empty(rig.Store.Components());
        Assert.Contains("looked up again", rig.Log);
    }

    [Fact]
    public void The_short_collection_is_never_opened()
    {
        var rig = new Rig();
        rig.Reader.Step();

        Assert.DoesNotContain(ShortPath, rig.Hid.OpenedPaths);
    }

    [Fact]
    public void A_receiver_that_cannot_be_opened_is_retried_with_backoff_then_given_up_on()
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
    }

    [Fact]
    public void A_device_that_does_not_answer_is_not_asked_again_before_the_cadence_and_never_gets_a_zero()
    {
        var rig = new Rig { Asleep = true };
        rig.Reader.Step();
        var writes = rig.Device.Writes.Count;

        rig.Clock.Ms += 60_000;
        rig.Reader.Step();

        Assert.Equal(writes, rig.Device.Writes.Count);
        Assert.Empty(rig.Store.Components());
        Assert.Contains("no answer", rig.Log);
    }

    [Fact]
    public void A_polled_device_that_falls_asleep_is_marked_stale_not_zeroed()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Reader.Step();
        rig.Asleep = true;
        rig.Clock.Ms += (long)LogitechHidppBatteryReader.PollInterval.TotalMilliseconds;

        rig.Reader.Step();

        var level = rig.Store.Components().Single().Sensors.Single(s => s.Id.EndsWith("/level", StringComparison.Ordinal));
        Assert.Equal(60f, level.Value);
        Assert.True(level.Stale);
    }

    [Fact]
    public void A_battery_broadcast_updates_the_percent()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Reader.Step();

        var broadcast = new byte[20];
        broadcast[0] = 0x11;
        broadcast[1] = 1;
        broadcast[2] = 8;
        broadcast[3] = 0x00;
        broadcast[4] = 55;
        rig.Device.Enqueue(broadcast);
        rig.Reader.Step();

        Assert.Equal(55f, rig.Store.Components().Single().Sensors.Single(s => s.Id.EndsWith("/level", StringComparison.Ordinal)).Value);
    }

    [Fact]
    public void Another_apps_reply_is_ignored()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Reader.Step();

        var foreign = new byte[20];
        foreign[0] = 0x11;
        foreign[1] = 1;
        foreign[2] = 8;
        foreign[3] = 0x1D;
        foreign[4] = 5;
        rig.Device.Enqueue(foreign);
        rig.Reader.Step();

        Assert.Equal(60f, rig.Store.Components().Single().Sensors.Single(s => s.Id.EndsWith("/level", StringComparison.Ordinal)).Value);
    }

    [Fact]
    public void Shutdown_closes_the_receiver_and_removes_its_devices()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Reader.Step();

        rig.Reader.Shutdown();

        Assert.True(rig.Device.Closed);
        Assert.Empty(rig.Store.Components());
    }

    [Fact]
    public void Log_names_no_serial_or_path()
    {
        var rig = new Rig();
        rig.Reader.Step();
        rig.Reader.Step();

        Assert.DoesNotContain("RX-SERIAL", rig.Log);
        Assert.DoesNotContain("hid#", rig.Log);
    }
}
