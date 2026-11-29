using System;
using System.Collections.Generic;
using System.IO;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Peripherals.JpegPanels;
using Nexus.Service.Peripherals.LianLiFlex;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Panel;

public class FanLcdHardwareRotationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fan-hw-rotation-" + Guid.NewGuid().ToString("N")[..8]);

    public FanLcdHardwareRotationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    public static IEnumerable<object[]> Families()
    {
        yield return new object[] { JpegPanelModel.TlLcd.HandlerId };
        yield return new object[] { FlexScreens.PanelFamilyId };
        yield return new object[] { Slv3LcdScreens.PanelFamilyId };
    }

    // Every stored hardware rotation against every panel rotation the old build could hold for these screens.
    public static IEnumerable<object[]> Stored()
    {
        foreach (var family in new[] { JpegPanelModel.TlLcd.HandlerId, FlexScreens.PanelFamilyId, Slv3LcdScreens.PanelFamilyId })
        {
            for (var hardware = 0; hardware < 4; hardware++)
            {
                foreach (var panel in new int?[] { null, 0, 180 })
                {
                    yield return new object[] { family, hardware, panel! };
                }
            }
        }
    }

    private static PanelDeviceRecord Record(string family) => new()
    {
        Id = "panel-1",
        Capabilities = new PanelDeviceCapabilities { Surface = PanelSurfaces.LcdRound, Family = family, CssWidth = 400, CssHeight = 400 },
    };

    private static Dictionary<string, StreamedPanelRecord> Streamed(string family) => new()
    {
        [$"{family}:serial-1"] = new StreamedPanelRecord { PanelDeviceId = "panel-1", MultiInstance = true },
    };

    private static NexusSettings Prior(string family, int hardware, int? panel, bool panelMode = true)
    {
        var doc = new NexusSettings();
        var record = Record(family);
        record.Rotation = panel == 0 ? null : panel;
        doc.PanelDevices["panel-1"] = record;
        FanLcdPanelRotation.SettingsOf(family, doc.Devices)!["serial-1"] = new LianLiWirelessScreenSettings
        {
            Rotation = (byte)hardware,
            NexusPanel = panelMode,
        };
        return doc;
    }

    [Theory]
    [MemberData(nameof(Stored))]
    public void A_stored_half_turn_folds_into_the_firmware_rotation_so_the_screen_looks_the_same(string family, int hardware, int? panel)
    {
        var doc = Prior(family, hardware, panel);

        FanLcdHardwareRotationMigration.Apply(doc, Streamed(family));

        var expected = panel == 180 ? (hardware + 2) % 4 : hardware;
        Assert.Equal(expected, FanLcdPanelRotation.SettingsOf(family, doc.Devices)!["serial-1"].Rotation);
        Assert.Null(doc.PanelDevices["panel-1"].Rotation);
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void The_fold_runs_once(string family)
    {
        var doc = Prior(family, 1, 180);

        Assert.True(FanLcdHardwareRotationMigration.Apply(doc, Streamed(family)));
        Assert.False(FanLcdHardwareRotationMigration.Apply(doc, Streamed(family)));

        Assert.Equal(3, FanLcdPanelRotation.SettingsOf(family, doc.Devices)!["serial-1"].Rotation);
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void A_legacy_flip_folds_through_the_schema_31_rotation(string family)
    {
        var doc = Prior(family, 3, null);
        doc.PanelDevices["panel-1"].Flip180 = true;

        PanelRotationMigration.Apply(doc);
        FanLcdHardwareRotationMigration.Apply(doc, Streamed(family));

        Assert.Equal(1, FanLcdPanelRotation.SettingsOf(family, doc.Devices)!["serial-1"].Rotation);
        Assert.Null(doc.PanelDevices["panel-1"].Rotation);
        Assert.Null(doc.PanelDevices["panel-1"].Flip180);
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void A_screen_outside_panel_mode_keeps_what_it_shows_and_drops_the_stored_half_turn(string family)
    {
        var doc = Prior(family, 1, 180, panelMode: false);

        FanLcdHardwareRotationMigration.Apply(doc, Streamed(family));

        Assert.Equal(1, FanLcdPanelRotation.SettingsOf(family, doc.Devices)!["serial-1"].Rotation);
        Assert.Null(doc.PanelDevices["panel-1"].Rotation);
    }

    [Fact]
    public void A_record_with_no_known_screen_is_left_alone()
    {
        var family = JpegPanelModel.TlLcd.HandlerId;
        var doc = Prior(family, 1, 180);

        Assert.False(FanLcdHardwareRotationMigration.Apply(doc, new Dictionary<string, StreamedPanelRecord>()));

        Assert.Equal(180, doc.PanelDevices["panel-1"].Rotation);
        Assert.Equal(1, doc.Devices.TlLcdScreens["serial-1"].Rotation);
    }

    [Fact]
    public void Other_families_keep_their_software_half_turn()
    {
        var doc = new NexusSettings();
        var record = Record(Nexus.Service.Peripherals.CorsairLink.CorsairLinkLcd.DeviceId);
        record.Rotation = 180;
        doc.PanelDevices["panel-1"] = record;

        Assert.False(FanLcdHardwareRotationMigration.Apply(doc, Streamed(record.Capabilities!.Family!)));

        Assert.Equal(180, record.Rotation);
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void Every_registry_reader_sees_the_screens_firmware_rotation_in_degrees(string family)
    {
        var store = new InMemoryConfigStore();
        FanLcdPanelRotation.SettingsOf(family, store.Load().Devices)!["serial-1"] = new LianLiWirelessScreenSettings { Rotation = 3, NexusPanel = true };
        var streamedStore = new StreamedPanelStore(Path.Combine(_dir, "streamed.json"));
        var rotation = new FanLcdPanelRotation(store, streamedStore);
        var registry = new PanelDeviceRegistry(store) { FirmwareRotation = rotation.DegreesOf };
        var allocated = registry.Allocate("Fan", Record(family).Capabilities);
        streamedStore.Save(new Dictionary<string, StreamedPanelRecord>
        {
            [$"{family}:serial-1"] = new StreamedPanelRecord { PanelDeviceId = allocated.Id, MultiInstance = true },
        });

        Assert.Equal(270, registry.Get(allocated.Id)!.Rotation);
        Assert.Equal(270, Assert.Single(registry.List()).Rotation);

        Assert.True(rotation.Set(allocated.Id, 90));
        Assert.Equal(1, FanLcdPanelRotation.SettingsOf(family, store.Load().Devices)!["serial-1"].Rotation);
        Assert.Equal(90, registry.Get(allocated.Id)!.Rotation);

        // A patch through the registry never stores the turn on the record; the screen stays the one value.
        var patched = registry.Patch(allocated.Id, new PanelDevicePatch { Rotation = 180 })!;
        Assert.Equal(90, patched.Rotation);
        Assert.False(rotation.Set("unknown", 90));
        Assert.Null(rotation.DegreesOf("unknown"));
    }

    [Fact]
    public void The_streamed_store_serves_lookups_from_memory_after_the_first_read()
    {
        var path = Path.Combine(_dir, "mem.json");
        var store = new StreamedPanelStore(path);
        store.Save(Streamed(JpegPanelModel.TlLcd.HandlerId));
        File.Delete(path);

        Assert.True(store.TryFindKey("panel-1", out var key));
        Assert.Equal($"{JpegPanelModel.TlLcd.HandlerId}:serial-1", key);
        Assert.Single(store.Load());
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void The_registry_does_not_store_the_rotation_of_a_firmware_rotated_screen(string family)
    {
        var registry = new PanelDeviceRegistry(new InMemoryConfigStore());
        var allocated = registry.Allocate("Fan", Record(family).Capabilities);

        var patched = registry.Patch(allocated.Id, new PanelDevicePatch { Rotation = 90 })!;

        Assert.Equal(0, patched.Rotation);
        Assert.Equal(new[] { 0, 90, 180, 270 }, patched.SupportedRotations);
        Assert.Equal((400, 400), (patched.RenderWidth, patched.RenderHeight));
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void A_quarter_turn_keeps_the_square_screen_in_the_landscape_slot_at_the_same_size(string family)
    {
        var record = Record(family);
        record.Rotation = 90;

        Assert.False(PanelRotation.SwapsRenderSize(record.Capabilities));
        Assert.False(PanelLayoutSlots.UsesPortraitSlot(record));
    }
}
