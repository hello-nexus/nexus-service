using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Devices;
using Nexus.Service.Telemetry;
using Xunit;

public class FleetDeviceCollectorTests
{
    private static UsbDeviceEntry Entry(int vid, int pid, string name = "", string manufacturer = "") =>
        new() { VendorId = vid, ProductId = pid, Name = name, Manufacturer = manufacturer };

    [Fact]
    public void Keeps_peripherals_and_drops_bus_plumbing()
    {
        var devices = FleetDeviceCollector.Collect(new[]
        {
            Entry(0x1532, 0x0226, "Huntsman Elite", "Razer"),
            Entry(0x1d6b, 0x0002, "USB Root Hub"),          // Linux Foundation root hub
            Entry(0x8087, 0x0024, "Integrated Rate Matching Hub"),
            Entry(0x05e3, 0x0610, "Generic USB Hub"),        // dropped by name, vendor is not listed
            Entry(0x046d, 0xc52b, "USB Receiver", "Logitech"),
        });

        Assert.Equal(
            new[] { (0x046d, 0xc52b), (0x1532, 0x0226) },
            devices.Select(d => (d.Vid, d.Pid)).ToArray());
    }

    [Theory]
    [InlineData("USB2.0 Hub", false)]
    [InlineData("USB3.1 Hub", false)]
    [InlineData("Generic USB Hub", false)]
    [InlineData("Uni Hub", true)]
    [InlineData("Smart Hub", true)]
    public void Generic_usb_hubs_are_dropped_by_word_but_branded_hubs_are_kept(string name, bool kept) =>
        Assert.Equal(kept ? 1 : 0, FleetDeviceCollector.Collect(new[] { Entry(0x1111, 0x2222, name) }).Count);

    [Fact]
    public void Orders_by_id_so_enumeration_order_is_not_a_hardware_change()
    {
        var forward = FleetDeviceCollector.Collect(new[] { Entry(1, 2), Entry(3, 4), Entry(1, 1) });
        var reversed = FleetDeviceCollector.Collect(new[] { Entry(1, 1), Entry(3, 4), Entry(1, 2) });

        Assert.Equal(
            forward.Select(d => (d.Vid, d.Pid)),
            reversed.Select(d => (d.Vid, d.Pid)));
        Assert.Equal(new[] { (1, 1), (1, 2), (3, 4) }, forward.Select(d => (d.Vid, d.Pid)).ToArray());
    }

    [Fact]
    public void Composite_interfaces_collapse_to_the_row_carrying_a_real_name()
    {
        var devices = FleetDeviceCollector.Collect(new[]
        {
            Entry(0x1532, 0x0226),                              // interface row, no product string
            Entry(0x1532, 0x0226, "Huntsman Elite", "Razer"),
        });

        var only = Assert.Single(devices);
        Assert.Equal("Huntsman Elite", only.Name);
        Assert.Equal("Razer", only.Manufacturer);
    }

    [Fact]
    public void Rejects_out_of_range_ids()
    {
        var devices = FleetDeviceCollector.Collect(new[]
        {
            Entry(0, 0x1234, "no vendor"),
            Entry(0x1234, 0, "no product"),
            Entry(0x1_0000, 0x1234, "vid overflow"),
            Entry(0x1532, 0x0226, "real"),
        });

        Assert.Single(devices);
    }

    [Fact]
    public void Caps_the_reported_set()
    {
        var many = Enumerable.Range(1, 100).Select(i => Entry(0x1532, i)).ToList();
        Assert.Equal(FleetDeviceCollector.MaxDevices, FleetDeviceCollector.Collect(many).Count);
    }

    [Fact]
    public void Truncates_an_overlong_label_to_the_wire_cap()
    {
        var devices = FleetDeviceCollector.Collect(new[] { Entry(1, 1, new string('x', 200)) });
        Assert.Equal(64, devices[0].Name.Length);
    }

    [Fact]
    public void Device_fields_carry_only_descriptor_strings()
    {
        var device = Assert.Single(FleetDeviceCollector.Collect(new[]
        {
            new UsbDeviceEntry
            {
                VendorId = 1, ProductId = 2, Name = "Shown name", Manufacturer = "Shown maker",
                ManufacturerString = " Own maker ", ProductString = new string('p', 200),
            },
        }));

        Assert.Equal(("Shown name", "Shown maker", "Own maker"), (device.Name, device.Manufacturer, device.DeviceManufacturer));
        Assert.Equal(new string('p', 64), device.DeviceProduct);
    }

    [Fact]
    public void Device_fields_are_null_when_the_device_reported_no_strings()
    {
        var device = Assert.Single(FleetDeviceCollector.Collect(new[] { Entry(1, 2, "USB Input Device", "Microsoft") }));

        Assert.Null(device.DeviceManufacturer);
        Assert.Null(device.DeviceProduct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Device_strings_do_not_depend_on_which_row_names_the_device_or_on_order(bool reversed)
    {
        var rows = new[]
        {
            Entry(1, 2, "HID Interface"),
            new UsbDeviceEntry { VendorId = 1, ProductId = 2, Name = "Unit B", ProductString = "Unit B", ManufacturerString = "Maker B" },
            new UsbDeviceEntry { VendorId = 1, ProductId = 2, Name = "Unit A", ProductString = "Unit A", ManufacturerString = "Maker A" },
        };
        if (reversed)
            System.Array.Reverse(rows);

        var device = Assert.Single(FleetDeviceCollector.Collect(rows));

        Assert.Equal(("Maker A", "Unit A"), (device.DeviceManufacturer, device.DeviceProduct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Manufacturer_and_product_come_from_one_unit(bool reversed)
    {
        var rows = new[]
        {
            new UsbDeviceEntry { VendorId = 1, ProductId = 2, ProductString = "Alpha", ManufacturerString = "Zeta" },
            new UsbDeviceEntry { VendorId = 1, ProductId = 2, ProductString = "Zulu", ManufacturerString = "Acme" },
        };
        if (reversed)
            System.Array.Reverse(rows);

        var device = Assert.Single(FleetDeviceCollector.Collect(rows));

        Assert.Equal(("Zeta", "Alpha"), (device.DeviceManufacturer, device.DeviceProduct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interface_rows_join_their_device_nodes_unit(bool reversed)
    {
        var rows = new[]
        {
            new UsbDeviceEntry { VendorId = 1, ProductId = 2, DeviceInstanceId = "B", ManufacturerString = "Acme" },
            new UsbDeviceEntry { VendorId = 1, ProductId = 2, DeviceInstanceId = "b", ProductString = "Zulu" },
            new UsbDeviceEntry { VendorId = 1, ProductId = 2, DeviceInstanceId = "A", ProductString = "Zz", ManufacturerString = "Zeta" },
        };
        if (reversed)
            System.Array.Reverse(rows);

        var device = Assert.Single(FleetDeviceCollector.Collect(rows));

        Assert.Equal(("Acme", "Zulu"), (device.DeviceManufacturer, device.DeviceProduct));
    }

    [Fact]
    public void Payload_names_the_device_fields_and_omits_them_when_null()
    {
        var payload = new FleetEventPayload
        {
            Specs = new FleetEventSpecs
            {
                Devices =
                {
                    new FleetEventDevice { Vid = 1, Pid = 2, DeviceManufacturer = "Maker", DeviceProduct = "Product" },
                    new FleetEventDevice { Vid = 3, Pid = 4 },
                },
            },
        };

        var json = System.Text.Json.JsonSerializer.Serialize(payload, Nexus.Service.Serialization.AppJsonContext.Default.FleetEventPayload);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var devices = doc.RootElement.GetProperty("specs").GetProperty("devices");
        Assert.Equal("Maker", devices[0].GetProperty("deviceManufacturer").GetString());
        Assert.Equal("Product", devices[0].GetProperty("deviceProduct").GetString());
        Assert.Equal(new[] { "vid", "pid", "name", "manufacturer" }, devices[1].EnumerateObject().Select(p => p.Name).ToArray());
    }

    public static TheoryData<string, string> CappedStrings() => new()
    {
        { new string('N', 63) + "\U0001F600", new string('N', 63) },
        { new string('N', 62) + "\U0001F600", new string('N', 62) + "\U0001F600" },
        { new string('N', 63) + " tail", new string('N', 63) },
        { new string('N', 64), new string('N', 64) },
    };

    [Theory]
    [MemberData(nameof(CappedStrings))]
    public void Every_string_is_capped_in_its_final_form(string reported, string sent)
    {
        var device = Assert.Single(FleetDeviceCollector.Collect(new[]
        {
            new UsbDeviceEntry
            {
                VendorId = 1, ProductId = 2, Name = reported, Manufacturer = reported,
                ManufacturerString = reported, ProductString = reported,
            },
        }));

        Assert.Equal((sent, sent, sent, sent), (device.Name, device.Manufacturer, device.DeviceManufacturer, device.DeviceProduct));
    }

    [Fact]
    public void Never_carries_a_serial()
    {
        var props = typeof(FleetEventDevice).GetProperties().Select(p => p.Name).ToArray();
        Assert.DoesNotContain("Serial", props);
    }
}
