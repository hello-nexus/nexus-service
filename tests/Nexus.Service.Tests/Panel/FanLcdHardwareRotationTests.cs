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
    public void A_record_with_no_known_screen_drops_the_stored_turn_and_changes_no_screen()
    {
        var family = JpegPanelModel.TlLcd.HandlerId;
        var doc = Prior(family, 1, 180);

        Assert.True(FanLcdHardwareRotationMigration.Apply(doc, new Dictionary<string, StreamedPanelRecord>()));

        Assert.Null(doc.PanelDevices["panel-1"].Rotation);
        Assert.Equal(1, doc.Devices.TlLcdScreens["serial-1"].Rotation);
    }

    [Fact]
    public void Lookups_use_firmware_keys_only_and_the_first_in_ordinal_order()
    {
        var streamed = new Dictionary<string, StreamedPanelRecord>
        {
            ["zz-kraken:1"] = new StreamedPanelRecord { PanelDeviceId = "panel-1" },
            [$"{Slv3LcdScreens.PanelFamilyId}:b"] = new StreamedPanelRecord { PanelDeviceId = "panel-1" },
            [$"{Slv3LcdScreens.PanelFamilyId}:a"] = new StreamedPanelRecord { PanelDeviceId = "panel-1" },
        };

        Assert.Equal($"{Slv3LcdScreens.PanelFamilyId}:a", FanLcdPanelRotation.IndexFirmwareKeys(streamed)["panel-1"]);
    }

    [Fact]
    public void A_hand_edit_of_the_streamed_file_is_picked_up_and_loads_return_copies()
    {
        var path = Path.Combine(_dir, "edit.json");
        var store = new StreamedPanelStore(path) { RecheckMs = 0 };
        store.Save(new Dictionary<string, StreamedPanelRecord> { ["k"] = new StreamedPanelRecord { PanelDeviceId = "p", Fps = 30 } });

        store.Load()["k"].Fps = 99;
        Assert.Equal(30, store.Load()["k"].Fps);

        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(
            new Dictionary<string, StreamedPanelRecord> { ["k"] = new StreamedPanelRecord { PanelDeviceId = "p", Fps = 45 } },
            Nexus.Service.Serialization.PersistenceJsonContext.Default.DictionaryStringStreamedPanelRecord) + "  ");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(45, store.Load()["k"].Fps);
    }

    // The real config store loading a settings.json an older build wrote, then the startup fold over it.
    [Theory]
    [InlineData(30, true, null)]
    [InlineData(31, false, 180)]
    public void The_startup_fold_runs_over_a_settings_file_written_by_the_previous_build(int schema, bool legacyFlip, int? rotation)
    {
        var family = JpegPanelModel.TlLcd.HandlerId;
        var pre = new NexusSettings { SchemaVersion = schema };
        var record = Record(family);
        record.Flip180 = legacyFlip ? true : null;
        record.Rotation = rotation;
        pre.PanelDevices["panel-1"] = record;
        pre.Devices.TlLcdScreens["serial-1"] = new LianLiWirelessScreenSettings { Rotation = 1, NexusPanel = true };
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(pre, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings));
        using var store = new JsonConfigStore(path);
        var streamed = new StreamedPanelStore(Path.Combine(_dir, "streamed.json"));
        streamed.Save(Streamed(family));

        new FanLcdPanelRotation(store, streamed).FoldStoredHalfTurns();

        Assert.Equal(3, store.Load().Devices.TlLcdScreens["serial-1"].Rotation);
        Assert.Null(store.Load().PanelDevices["panel-1"].Rotation);
        var registry = new PanelDeviceRegistry(store, new FanLcdPanelRotation(store, streamed));
        Assert.Equal(270, registry.Get("panel-1")!.Rotation);
    }

    [Fact]
    public void The_startup_fold_does_not_write_settings_when_there_is_nothing_to_fold()
    {
        var store = new InMemoryConfigStore();
        var changes = 0;
        store.OnChanged += () => changes++;
        var streamed = new StreamedPanelStore(Path.Combine(_dir, "quiet.json"));
        streamed.Save(Streamed(JpegPanelModel.TlLcd.HandlerId));

        new FanLcdPanelRotation(store, streamed).FoldStoredHalfTurns();

        Assert.Equal(0, changes);
    }

    [Fact]
    public void Setting_a_rotation_for_a_screen_with_no_settings_entry_is_refused()
    {
        var store = new InMemoryConfigStore();
        var streamed = new StreamedPanelStore(Path.Combine(_dir, "noentry.json"));
        streamed.Save(Streamed(JpegPanelModel.TlLcd.HandlerId));

        Assert.False(new FanLcdPanelRotation(store, streamed).Set("panel-1", 90));
        Assert.Empty(store.Load().Devices.TlLcdScreens);
    }

    [Fact]
    public void A_firmware_record_never_reports_a_stored_rotation_for_an_unknown_screen()
    {
        var store = new InMemoryConfigStore();
        var registry = new PanelDeviceRegistry(store, new FanLcdPanelRotation(store, new StreamedPanelStore(Path.Combine(_dir, "none.json"))));
        var allocated = registry.Allocate("Fan", Record(JpegPanelModel.TlLcd.HandlerId).Capabilities);
        store.Update(s => s.PanelDevices[allocated.Id].Rotation = 180);

        Assert.Equal(0, registry.Get(allocated.Id)!.Rotation);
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
        var registry = new PanelDeviceRegistry(store, rotation);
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
