using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Plugins;
using Nexus.Service.Telemetry;
using Xunit;

namespace Nexus.Service.Tests.Devices;

public class UsbDeviceStringsTests
{
    private static byte[] StringDescriptor(string text)
    {
        var body = Encoding.Unicode.GetBytes(text);
        return new byte[] { (byte)(body.Length + 2), 3 }.Concat(body).ToArray();
    }

    private static byte[] ConnectionInfo(int vid, int pid, byte iManufacturer, int status = 1)
    {
        var b = new byte[UsbDescriptorParser.ConnectionInfoExSize];
        b[4] = 18;
        b[5] = 1;
        b[12] = (byte)vid; b[13] = (byte)(vid >> 8);
        b[14] = (byte)pid; b[15] = (byte)(pid >> 8);
        b[18] = iManufacturer;
        b[19] = 2;
        b[20] = 3;
        BitConverter.TryWriteBytes(b.AsSpan(31, 4), status);
        return b;
    }

    [Fact]
    public void ParseString_reads_utf16_text()
        => Assert.Equal("iBUYPOWER", UsbDescriptorParser.ParseString(StringDescriptor("iBUYPOWER")));

    [Fact]
    public void ParseString_cuts_at_nul_and_trims_padding()
        => Assert.Equal("IBP LMK100", UsbDescriptorParser.ParseString(StringDescriptor(" IBP LMK100 \0junk")));

    [Fact]
    public void ParseString_stops_at_bLength()
    {
        var d = StringDescriptor("ABCD");
        d[0] = 6;
        Assert.Equal("AB", UsbDescriptorParser.ParseString(d));
    }

    [Theory]
    [InlineData(new byte[] { 4, 2, 0x41, 0 })]     // not a string descriptor
    [InlineData(new byte[] { 10, 3, 0x41, 0 })]    // bLength past the returned bytes
    [InlineData(new byte[] { 1, 3 })]              // bLength below the header
    [InlineData(new byte[] { 2 })]
    public void ParseString_rejects_malformed_descriptors(byte[] descriptor)
        => Assert.Null(UsbDescriptorParser.ParseString(descriptor));

    [Theory]
    [InlineData(new byte[] { 4, 3, 0x09, 0x04 }, 0x0409)]
    [InlineData(new byte[] { 6, 3, 0x07, 0x04, 0x09, 0x04 }, 0x0409)]
    [InlineData(new byte[] { 4, 3, 0x07, 0x04 }, 0x0407)]
    [InlineData(new byte[] { 2, 3 }, 0x0409)]
    [InlineData(new byte[] { 4, 2, 0x07, 0x04 }, 0x0409)]
    public void PickLanguage_prefers_en_us_then_the_first_listed(byte[] string0, int expected)
        => Assert.Equal((ushort)expected, UsbDescriptorParser.PickLanguage(string0));

    [Fact]
    public void ConnectionInfo_reads_ids_and_string_indexes()
    {
        Assert.True(UsbDescriptorParser.TryParseConnectionInfo(ConnectionInfo(0x3402, 0x0C07, 1), out var d));
        Assert.Equal((0x3402, 0x0C07, (byte)1), (d.VendorId, d.ProductId, d.ManufacturerIndex));
    }

    [Fact]
    public void ConnectionInfo_rejects_an_empty_port_and_a_short_buffer()
    {
        Assert.False(UsbDescriptorParser.TryParseConnectionInfo(ConnectionInfo(0x3402, 0x0C07, 1, status: 0), out _));
        Assert.False(UsbDescriptorParser.TryParseConnectionInfo(new byte[20], out _));
    }

    private static UsbDeviceEntry WinEntry(string manufacturer = "WinUsb Device", string driver = "winusb.inf",
        string instanceId = @"USB\VID_3402&PID_0C07\6&1b67ddb2&0&0000") => new()
    {
        VendorId = 0x3402,
        ProductId = 0x0C07,
        Name = "IBP LMK100",
        Manufacturer = manufacturer,
        Serial = instanceId[(instanceId.LastIndexOf('\\') + 1)..],
        Driver = driver,
        DeviceInstanceId = instanceId,
    };

    [Fact]
    public void Resolve_shows_the_device_manufacturer_over_the_driver_provider()
        => Assert.Equal("iBUYPOWER", UsbDeviceLabelRules.Resolve(WinEntry(), "iBUYPOWER", serialIsUnique: false).Manufacturer);

    [Fact]
    public void Resolve_never_shows_an_inbox_driver_placeholder_or_a_generated_instance_id()
    {
        Assert.Equal(new UsbDeviceLabels("", "", null), UsbDeviceLabelRules.Resolve(WinEntry(), null, serialIsUnique: false));
        Assert.Equal(new UsbDeviceLabels("", "", ""), UsbDeviceLabelRules.Resolve(WinEntry("(Standard system devices)", "input.inf"), "", false));
    }

    [Fact]
    public void Resolve_keeps_a_third_party_driver_manufacturer_when_the_device_has_none()
    {
        var entry = WinEntry("Logitech", "oem42.inf");
        Assert.Equal("Logitech", UsbDeviceLabelRules.Resolve(entry, "", false).Manufacturer);
        Assert.Equal("Logitech", UsbDeviceLabelRules.Resolve(entry, null, false).Manufacturer);
        Assert.Equal("", UsbDeviceLabelRules.Resolve(entry, "", false).DeviceManufacturer);
        Assert.Null(UsbDeviceLabelRules.Resolve(entry, null, false).DeviceManufacturer);
    }

    [Fact]
    public void Resolve_shows_the_instance_id_serial_only_when_windows_marks_it_the_device_serial()
    {
        var entry = WinEntry(instanceId: @"USB\VID_3402&PID_0C07\A1B2C3");
        Assert.Equal("A1B2C3", UsbDeviceLabelRules.Resolve(entry, "iBUYPOWER", serialIsUnique: true).Serial);
        Assert.Equal("", UsbDeviceLabelRules.Resolve(entry, "iBUYPOWER", serialIsUnique: false).Serial);
    }

    [Theory]
    [InlineData("oem3.inf", true)]
    [InlineData("OEM42.INF", true)]
    [InlineData(@"C:\Windows\INF\oem7.inf", true)]
    [InlineData("oem.inf", false)]
    [InlineData("oemx.inf", false)]
    [InlineData("usb.inf", false)]
    [InlineData("winusb.inf", false)]
    [InlineData("", false)]
    public void Third_party_driver_package_is_an_oem_numbered_inf(string inf, bool expected)
        => Assert.Equal(expected, UsbDeviceLabelRules.IsThirdPartyDriverPackage(inf));

    [Fact]
    public void Entry_strings_pass_macos_and_linux_values_through()
    {
        var e = new UsbDeviceEntry { Manufacturer = "HYTE", ManufacturerString = "HYTE", Serial = "Q60-123" };
        Assert.Equal(new UsbDeviceLabels("HYTE", "Q60-123", "HYTE"), EntryUsbDeviceStrings.Instance.Read(e));
    }

    private sealed class FakeStrings : IUsbDeviceStrings
    {
        public readonly List<UsbDeviceEntry> Asked = new();
        public UsbDeviceLabels Read(UsbDeviceEntry entry)
        {
            Asked.Add(entry);
            return new UsbDeviceLabels("maker:" + entry.DeviceInstanceId, "sn:" + entry.DeviceInstanceId, "");
        }
    }

    private static UsbDeviceEntry Node(string instanceId, string deviceNodeId, string name, string className) => new()
    {
        VendorId = 0x046D,
        ProductId = 0xC08B,
        Name = name,
        Class = className,
        HardwareId = @"USB\" + instanceId.Split('\\')[1],
        DeviceInstanceId = deviceNodeId,
    };

    private static DeviceManager Manager(IUsbDeviceStrings strings, params UsbDeviceEntry[] entries)
        => new(Array.Empty<IDeviceHandler>(), new FixedUsbEnumerator(entries), new PluginProviderRegistry(),
            new DeviceControlGate(new InMemoryConfigStore()), usbStrings: strings);

    [Fact]
    public void Composite_device_is_one_row_from_its_device_node()
    {
        const string device = @"USB\VID_046D&PID_C08B\0123456789AB";
        var strings = new FakeStrings();
        var rows = Manager(strings,
            Node(@"USB\VID_046D&PID_C08B&MI_01\7&1&0&0001", device, "G502 HERO", "HIDClass"),
            Node(device, device, "G502 HERO Gaming Mouse", "USB")).GetUsbDevices();

        var row = Assert.Single(rows);
        Assert.Equal(("G502 HERO Gaming Mouse", "USB", @"USB\VID_046D&PID_C08B"), (row.Name, row.Class, row.HardwareId));
        Assert.Equal(("maker:" + device, "sn:" + device), (row.Manufacturer, row.Serial));
    }

    [Fact]
    public void Two_physical_devices_with_one_vid_pid_stay_two_rows()
    {
        var rows = Manager(new FakeStrings(),
            Node(@"USB\VID_046D&PID_C08B\AAA", @"USB\VID_046D&PID_C08B\AAA", "G502", "USB"),
            Node(@"USB\VID_046D&PID_C08B\BBB", @"USB\VID_046D&PID_C08B\BBB", "G502", "USB")).GetUsbDevices();
        Assert.Equal(new[] { "sn:" + @"USB\VID_046D&PID_C08B\AAA", "sn:" + @"USB\VID_046D&PID_C08B\BBB" }, rows.Select(r => r.Serial).ToArray());
    }

    [Fact]
    public void Without_device_instance_ids_rows_keep_the_name_dedupe()
    {
        var a = new UsbDeviceEntry { VendorId = 0x3402, ProductId = 0x0C01, Name = "Q60", Manufacturer = "HYTE", Serial = "1" };
        var b = new UsbDeviceEntry { VendorId = 0x3402, ProductId = 0x0C01, Name = "Q60", Manufacturer = "HYTE", Serial = "2" };
        var rows = Manager(EntryUsbDeviceStrings.Instance, a, b).GetUsbDevices();
        Assert.Equal(("HYTE", "1"), (Assert.Single(rows).Manufacturer, rows[0].Serial));
    }

    [Fact]
    public void Fleet_devices_report_the_device_manufacturer_string()
    {
        var entry = new UsbDeviceEntry { VendorId = 0x3402, ProductId = 0x0C07, Name = "IBP LMK100", Manufacturer = "WinUsb Device", DeviceInstanceId = "X" };
        var device = Assert.Single(FleetDeviceCollector.Collect(new[] { entry }, new FakeStrings()));
        Assert.Equal(("IBP LMK100", "maker:X"), (device.Name, device.Manufacturer));
    }

    [Fact]
    public void Fleet_device_fields_never_take_the_driver_package_manufacturer()
    {
        var strings = new UsbDeviceStringCache((_, _, _) => new UsbHubRead("", false), _ => 1, () => 0);
        var device = Assert.Single(FleetDeviceCollector.Collect(new[] { WinEntry("Logitech", "oem42.inf") }, strings));
        Assert.Equal("Logitech", device.Manufacturer);
        Assert.Null(device.DeviceManufacturer);
        Assert.Null(device.DeviceProduct);
    }

    private sealed class CacheHarness
    {
        public long Arrival = 1;
        public long Now;
        public int Reads;
        public Func<UsbHubRead> Next = () => new UsbHubRead("iBUYPOWER", true);
        public readonly UsbDeviceStringCache Cache;

        public CacheHarness()
        {
            Cache = new UsbDeviceStringCache(
                (_, _, _) => { System.Threading.Interlocked.Increment(ref Reads); return Next(); },
                _ => Arrival,
                () => Now);
        }
    }

    private static readonly UsbDeviceEntry CachedEntry = WinEntry(instanceId: @"USB\VID_3402&PID_0C07\SN1");

    [Fact]
    public void Cache_reads_a_device_once_per_arrival()
    {
        var h = new CacheHarness();
        Assert.Equal(new UsbDeviceLabels("iBUYPOWER", "SN1", "iBUYPOWER"), h.Cache.Read(CachedEntry));
        h.Cache.Read(CachedEntry);
        Assert.Equal(1, h.Reads);
        h.Arrival = 2;
        h.Cache.Read(CachedEntry);
        Assert.Equal(2, h.Reads);
    }

    [Fact]
    public void Cache_retries_a_failed_read_spaced_out_and_bounded()
    {
        var h = new CacheHarness { Next = () => new UsbHubRead(null, false) };
        Assert.Equal("", h.Cache.Read(CachedEntry).Manufacturer);
        h.Now = UsbDeviceStringCache.RetryAfterMs - 1;
        h.Cache.Read(CachedEntry);
        Assert.Equal(1, h.Reads);
        for (var i = 1; i <= UsbDeviceStringCache.MaxAttempts + 2; i++)
        {
            h.Now = i * UsbDeviceStringCache.RetryAfterMs;
            h.Cache.Read(CachedEntry);
        }
        Assert.Equal(UsbDeviceStringCache.MaxAttempts, h.Reads);
    }

    [Fact]
    public void Cache_keeps_a_successful_read_and_a_known_empty_string()
    {
        var h = new CacheHarness { Next = () => new UsbHubRead("", false) };
        h.Cache.Read(CachedEntry);
        h.Now = 10 * UsbDeviceStringCache.RetryAfterMs;
        h.Cache.Read(CachedEntry);
        Assert.Equal(1, h.Reads);
    }

    [Fact]
    public void Cache_treats_a_throwing_read_as_failed()
    {
        var h = new CacheHarness { Next = () => throw new InvalidOperationException("hub gone") };
        Assert.Equal(new UsbDeviceLabels("", "", null), h.Cache.Read(CachedEntry));
        h.Next = () => new UsbHubRead("iBUYPOWER", true);
        h.Now = UsbDeviceStringCache.RetryAfterMs;
        Assert.Equal("iBUYPOWER", h.Cache.Read(CachedEntry).Manufacturer);
    }

    [Fact]
    public void Cache_never_reads_an_entry_without_a_device_instance_id()
    {
        var h = new CacheHarness();
        Assert.Equal("", h.Cache.Read(new UsbDeviceEntry { Manufacturer = "x", Driver = "usb.inf" }).DeviceManufacturer);
        Assert.Equal(0, h.Reads);
    }

    [Fact]
    public async System.Threading.Tasks.Task Concurrent_callers_for_one_device_share_one_read()
    {
        var h = new CacheHarness();
        using var gate = new System.Threading.ManualResetEventSlim();
        h.Next = () => { gate.Wait(TimeSpan.FromSeconds(5)); return new UsbHubRead("iBUYPOWER", true); };
        var callers = Enumerable.Range(0, 4).Select(_ => System.Threading.Tasks.Task.Run(() => h.Cache.Read(CachedEntry))).ToArray();
        gate.Set();
        var results = await System.Threading.Tasks.Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(results, r => Assert.Equal("iBUYPOWER", r.Manufacturer));
        Assert.Equal(1, h.Reads);
    }

    [Fact]
    public void Pollers_get_rows_without_device_string_reads()
    {
        var strings = new FakeStrings();
        var rows = Manager(strings, Node(@"USB\VID_046D&PID_C08B\AAA", @"USB\VID_046D&PID_C08B\AAA", "G502", "USB"))
            .GetUsbDevices(withDeviceStrings: false);
        Assert.Equal(("G502", "", ""), (Assert.Single(rows).Name, rows[0].Manufacturer, rows[0].Serial));
        Assert.Empty(strings.Asked);
    }
}
