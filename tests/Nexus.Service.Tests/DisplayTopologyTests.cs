using System;
using System.Collections.Generic;
using System.IO;
using Nexus.Service.Models.Displays;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform.Displays;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>
/// Topology merge-layer stamping (Y70 detection, bounds mapping, assignment
/// join) plus the Linux EDID/mode parsing vectors. Hardware-free.
/// </summary>
public sealed class DisplayTopologyTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "nexus-displaytopo-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly JsonConfigStore _store;
    private readonly PanelDeviceRegistry _registry;

    public DisplayTopologyTests()
    {
        _store = new JsonConfigStore(_path);
        _registry = new PanelDeviceRegistry(_store);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { File.Delete(_path); } catch { }
    }

    private sealed class FakeProvider : IDisplayTopologyProvider
    {
        public List<RawDisplayInfo>? Displays = new();
        public bool Positions = true;
        public bool PositionsAvailable => Positions;
        public IReadOnlyList<RawDisplayInfo>? Enumerate() => Displays;
    }

    private static RawDisplayInfo Monitor(string id, int x = 0, int y = 0, string rawHw = "")
        => new()
        {
            Id = id,
            Name = "DEL 41B7",
            Manufacturer = "DEL",
            Model = "41B7",
            X = x,
            Y = y,
            Width = 2560,
            Height = 1440,
            ResolutionWidth = 3840,
            ResolutionHeight = 2160,
            Scale = 1.5,
            IsPrimary = x == 0 && y == 0,
            RawHardwareId = rawHw,
        };

    private static RawDisplayInfo Shared(string id, DisplayNativeFacts? native, string manufacturer = "DEL", string model = "D0E6", int width = 1920)
    {
        var display = Monitor(id);
        display.Manufacturer = manufacturer;
        display.Model = model;
        // A model-only relink never targets the primary display.
        display.IsPrimary = false;
        display.ResolutionWidth = width;
        display.ResolutionHeight = 440;
        display.Fingerprint = new DisplayFingerprint { Manufacturer = manufacturer, Product = model };
        display.Native = native;
        return display;
    }

    private static DisplayNativeFacts MeridianFacts => new() { Width = 1920, Height = 440 };

    private PanelDeviceRecord PromotedByHand(string displayId, bool hosted)
    {
        var (record, _) = _registry.AllocateForDisplay(displayId, null, new PanelDeviceCapabilities { Surface = PanelSurfaces.Monitor },
            new DisplayFingerprint { Manufacturer = "DEL", Product = "D0E6" });
        if (!hosted) _registry.DisablePanelForDisplay(displayId);
        return record;
    }

    [Fact]
    public void A_meridian_promoted_by_hand_gets_its_family_with_hosting_off_and_then_relinks()
    {
        var record = PromotedByHand("old", hosted: false);
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { Shared("old", MeridianFacts) } };
        using var service = new DisplayTopologyService(provider, _registry);

        service.GetTopology();

        Assert.Equal(KnownPanelDisplays.MeridianFamily, _registry.Get(record.Id)!.Capabilities!.Family);
        Assert.False(PanelHosting.IsOn(_registry.Get(record.Id)!));
        service.GetTopology();
        provider.Displays = new List<RawDisplayInfo> { Shared("new", MeridianFacts) };
        var clock = 0L;
        var registry = new PanelDeviceRegistry(_store) { ClockMs = () => clock };
        using var later = new DisplayTopologyService(provider, registry);
        later.GetTopology();
        clock = PanelDeviceRegistry.WeakRelinkConfirmMs;
        later.GetTopology();

        Assert.Equal("new", registry.Get(record.Id)!.DisplayId);
    }

    [Theory]
    [InlineData(1280, false, true)]
    [InlineData(1280, true, false)]
    [InlineData(0, false, false)]
    public void A_record_with_no_family_on_an_lmk100_or_unknown_display_gets_no_family(int nativeWidth, bool noFacts, bool marked)
    {
        var record = PromotedByHand("old", hosted: false);
        var native = noFacts ? null : nativeWidth == 0 ? new DisplayNativeFacts() : new DisplayNativeFacts { Width = nativeWidth, Height = 440 };
        var before = _registry.Get(record.Id)!.Capabilities!;
        using var service = new DisplayTopologyService(new FakeProvider { Displays = new List<RawDisplayInfo> { Shared("old", native) } }, _registry);

        service.GetTopology();

        var after = _registry.Get(record.Id)!.Capabilities!;
        Assert.Null(after.Family);
        Assert.Equal(before.CssWidth, after.CssWidth);
        Assert.Equal(marked ? true : null, _store.Load().PanelDevices[record.Id].Lmk100Monitor);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_hand_promoted_meridian_beside_an_unrecorded_lmk100_stays_and_gets_its_family(bool hosted)
    {
        var record = PromotedByHand("meridian", hosted);
        var clock = 0L;
        var registry = new PanelDeviceRegistry(_store) { ClockMs = () => clock };
        var provider = new FakeProvider
        {
            Displays = new List<RawDisplayInfo>
            {
                Shared("meridian", MeridianFacts),
                Shared("lmk100", new() { Width = 1280, Height = 440 }, width: 1280),
            },
        };
        using var service = new DisplayTopologyService(provider, registry);

        service.GetTopology();
        service.GetTopology();
        clock = PanelDeviceRegistry.WeakRelinkConfirmMs + 1;
        service.GetTopology();

        var after = registry.Get(record.Id)!;
        Assert.Equal("meridian", after.DisplayId);
        Assert.Equal(KnownPanelDisplays.MeridianFamily, after.Capabilities!.Family);
        Assert.False(registry.RelinkPending(record.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_unreadable_edid_never_takes_a_meridians_family_away(bool noFacts)
    {
        var record = PromotedByHand("old", hosted: true);
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { Shared("old", MeridianFacts) } };
        using var service = new DisplayTopologyService(provider, _registry);
        service.GetTopology();
        var before = _registry.Get(record.Id)!.Capabilities!;

        provider.Displays = new List<RawDisplayInfo> { Shared("old", noFacts ? null : new DisplayNativeFacts(), width: 1280) };
        service.GetTopology();

        var after = _registry.Get(record.Id)!.Capabilities!;
        Assert.Equal(KnownPanelDisplays.MeridianFamily, after.Family);
        Assert.Equal((before.CssWidth, before.Touch, before.Dpi), (after.CssWidth, after.Touch, after.Dpi));
    }

    [Fact]
    public void A_hosting_off_lmk100_record_is_not_made_a_meridian()
    {
        var record = PromotedByHand("port", hosted: false);
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { Shared("port", new() { Width = 1280, Height = 440 }, width: 1280) } };
        using var service = new DisplayTopologyService(provider, _registry);
        service.GetTopology();

        provider.Displays = new List<RawDisplayInfo> { Shared("port", MeridianFacts) };
        service.GetTopology();

        Assert.False(_registry.RelinkPending(record.Id));
        Assert.Null(_registry.Get(record.Id)!.Capabilities!.Family);
        Assert.True(_store.Load().PanelDevices[record.Id].Lmk100Monitor);
    }

    [Fact]
    public void Capability_sync_skips_a_record_awaiting_relink_and_syncs_it_once_applied()
    {
        static RawDisplayInfo Horizon(string id) => Shared(id, new() { Width = 1920, Height = 440 }, "IPA", "0100");
        PanelDeviceRecord Promote(string displayId)
        {
            var (record, _) = _registry.AllocateForDisplay(displayId, null,
                new PanelDeviceCapabilities { Surface = PanelSurfaces.Monitor, Family = KnownPanelDisplays.HorizonFamily },
                new DisplayFingerprint { Manufacturer = "IPA", Product = "0100" });
            return record;
        }
        var clock = 0L;
        var registry = new PanelDeviceRegistry(_store) { ClockMs = () => clock };
        var moving = Promote("reused");
        var staying = Promote("steady");
        var provider = new FakeProvider
        {
            Displays = new List<RawDisplayInfo> { Shared("reused", MeridianFacts), Horizon("moved"), Horizon("steady") },
        };
        using var service = new DisplayTopologyService(provider, registry);

        service.GetTopology();

        Assert.True(registry.RelinkPending(moving.Id));
        Assert.Equal(KnownPanelDisplays.HorizonFamily, registry.Get(moving.Id)!.Capabilities!.Family);
        Assert.Null(registry.Get(moving.Id)!.Capabilities!.CssWidth);
        Assert.False(registry.RelinkPending(staying.Id));
        Assert.NotNull(registry.Get(staying.Id)!.Capabilities!.CssWidth);

        clock = PanelDeviceRegistry.WeakRelinkConfirmMs;
        service.GetTopology();

        var moved = registry.Get(moving.Id)!;
        Assert.Equal("moved", moved.DisplayId);
        Assert.Equal(KnownPanelDisplays.HorizonFamily, moved.Capabilities!.Family);
        Assert.NotNull(moved.Capabilities.CssWidth);
    }

    [Fact]
    public void Y70_display_is_flagged_and_not_hostable()
    {
        var provider = new FakeProvider
        {
            Displays = new List<RawDisplayInfo>
            {
                Monitor("DEL41B7-1", rawHw: @"\\?\DISPLAY#DEL41B7#5&abc#{guid}"),
                Monitor("RTK0004-2", x: 2560, rawHw: @"\\?\DISPLAY#RTK0004#5&def#{guid}"),
            },
        };
        var service = new DisplayTopologyService(provider, _registry);

        var topo = service.GetTopology();

        Assert.Equal(2, topo.Displays.Count);
        Assert.False(topo.Displays[0].IsY70);
        Assert.True(topo.Displays[1].IsY70);
        Assert.False(topo.Displays[1].HostingSupported);
    }

    [Fact]
    public void Null_positions_produce_null_bounds()
    {
        var entry = Monitor("a");
        entry.X = null;
        entry.Y = null;
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { entry }, Positions = false };
        var service = new DisplayTopologyService(provider, _registry);

        var topo = service.GetTopology();

        Assert.False(topo.PositionsAvailable);
        Assert.Null(topo.Displays[0].Bounds);
        Assert.Equal(3840, topo.Displays[0].Resolution.Width);
    }

    [Fact]
    public void Unavailable_provider_yields_hint_and_unknown_attached_ids()
    {
        var provider = new FakeProvider { Displays = null };
        var service = new DisplayTopologyService(provider, _registry);

        var topo = service.GetTopology();

        Assert.Empty(topo.Displays);
        Assert.NotEqual("", topo.Hint);
        Assert.Null(service.GetAttachedIds());
        Assert.Null(service.HasY70DisplayIfKnown());
        Assert.False(service.HasY70Display());
    }

    [Fact]
    public void Known_topology_answers_the_y70_question()
    {
        var withY70 = new DisplayTopologyService(new FakeProvider
        {
            Displays = new List<RawDisplayInfo> { Monitor("RTK0004-2", rawHw: @"\\?\DISPLAY#RTK0004#5&def#{guid}") },
        }, _registry);
        var without = new DisplayTopologyService(new FakeProvider { Displays = new List<RawDisplayInfo>() }, _registry);

        Assert.True(withY70.HasY70DisplayIfKnown());
        Assert.False(without.HasY70DisplayIfKnown());
    }

    [Fact]
    public void Assignment_is_stamped_onto_the_entry()
    {
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { Monitor("DEL41B7-1") } };
        var service = new DisplayTopologyService(provider, _registry);
        var (record, _) = _registry.AllocateForDisplay("DEL41B7-1", "Desk monitor", new PanelDeviceCapabilities
        {
            Surface = PanelSurfaces.Monitor,
        });

        var entry = service.FindDisplay("DEL41B7-1");

        Assert.NotNull(entry);
        Assert.Equal(record.Id, entry!.AssignedPanelDeviceId);
        Assert.Equal("Desk monitor", entry.AssignedPanelName);
    }

    [Fact]
    public void Registry_round_trips_display_binding()
    {
        var (record, created) = _registry.AllocateForDisplay("DEL41B7-1", "Desk monitor", null);

        Assert.True(created);
        Assert.Equal("DEL41B7-1", _registry.Get(record.Id)?.DisplayId);
        Assert.Equal(record.Id, _registry.FindByDisplayId("DEL41B7-1")?.Id);
        Assert.Contains(_registry.ListAssignments(), a => a.DisplayId == "DEL41B7-1" && a.PanelDeviceId == record.Id);

        _registry.Remove(record.Id);
        Assert.Null(_registry.FindByDisplayId("DEL41B7-1"));
    }

    [Fact]
    public void Registry_refuses_a_second_binding_for_the_same_display()
    {
        var (first, firstCreated) = _registry.AllocateForDisplay("DEL41B7-1", "Desk monitor", null);
        var (second, secondCreated) = _registry.AllocateForDisplay("DEL41B7-1", "Desk monitor", null);

        Assert.True(firstCreated);
        Assert.False(secondCreated);
        Assert.Equal(first.Id, second.Id);
        Assert.Single(_registry.ListAssignments());
    }

    [Fact]
    public void Attached_ids_reflect_current_enumeration()
    {
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { Monitor("a"), Monitor("b", x: 2560) } };
        var service = new DisplayTopologyService(provider, _registry);

        var ids = service.GetAttachedIds();

        Assert.NotNull(ids);
        Assert.Contains("a", ids!);
        Assert.Contains("b", ids);
    }

    // -- Linux parsing vectors ----------------------------------------------

    [Theory]
    [InlineData("2560x1440", 2560, 1440)]
    [InlineData("3840x2160i", 3840, 2160)]
    [InlineData("", 0, 0)]
    [InlineData("garbage", 0, 0)]
    public void Linux_mode_parsing(string mode, int width, int height)
    {
        Assert.Equal((width, height), LinuxDisplayTopologyProvider.ParseMode(mode));
    }

    [Fact]
    public void Linux_edid_identity_parses_vendor_product_and_size()
    {
        var edid = BuildEdid(mfg: "DEL", product: 0x41B7, serial: 0x12345678,
            widthCm: 60, heightCm: 34, modelName: "U2723QE");

        var identity = LinuxDisplayTopologyProvider.ParseEdidIdentity(edid);

        Assert.Equal("DEL", identity.Mfg);
        Assert.Equal(0x41B7, identity.Product);
        Assert.Equal(0x12345678u, identity.Serial);
        Assert.Equal(60, identity.WidthCm);
        Assert.Equal("U2723QE", identity.ModelName);
    }

    [Fact]
    public void Linux_edid_identity_rejects_invalid_blocks()
    {
        Assert.Equal("", LinuxDisplayTopologyProvider.ParseEdidIdentity(ReadOnlySpan<byte>.Empty).Mfg);
        Assert.Equal("", LinuxDisplayTopologyProvider.ParseEdidIdentity(new byte[128]).Mfg);
    }

    // The shape WindowsDisplayIdentity reports: Name composed from the PnP
    // DeviceID segment "CRXED00"; the EDID product-name string never surfaces.
    private static RawDisplayInfo XeneonEdge(string id = "CRXED00-2") => new()
    {
        Id = id,
        Name = "CRX ED00",
        Manufacturer = "CRX",
        Model = "ED00",
        X = 3840,
        Y = 0,
        Width = 2560,
        Height = 720,
        ResolutionWidth = 2560,
        ResolutionHeight = 720,
        Scale = 1.0,
        IsTouch = true,
        Orientation = "Landscape",
    };

    [Fact]
    public void Known_display_match_reads_pnp_identity_or_edid_name()
    {
        // Windows: PnP identity from the DeviceID, no EDID name available.
        Assert.Equal("xeneon-edge", KnownPanelDisplays.Match("CRX", "ED00", "CRX ED00")?.Family);
        Assert.Equal("xeneon-edge", KnownPanelDisplays.Match("crx", "ed00", null)?.Family);
        // macOS/Linux: EDID product name in Name or Model.
        Assert.Equal("xeneon-edge", KnownPanelDisplays.Match(null, null, "XENEON EDGE")?.Family);
        Assert.Equal("xeneon-edge", KnownPanelDisplays.Match(null, null, "Corsair Xeneon Edge")?.Family);
        Assert.Equal("xeneon-edge", KnownPanelDisplays.Match(null, "xeneon edge", null)?.Family);
        Assert.Null(KnownPanelDisplays.Match("DEL", "41B7", "DEL 41B7"));
        Assert.Null(KnownPanelDisplays.Match("CRX", "1234", "CRX 1234"));
        Assert.Null(KnownPanelDisplays.Match(null, null, null));
    }

    [Theory]
    [InlineData(1920, 515, true)]
    [InlineData(515, 1920, true)]
    [InlineData(1920, 1080, false)]
    [InlineData(null, null, false)]
    public void HyteY60_matches_only_at_native_resolution(int? width, int? height, bool expected)
    {
        Assert.Equal(expected, KnownPanelDisplays.Match("RTK", "BC32", "RTK BC32", width, height)?.Family == "hyte-y60");
        Assert.Equal(expected, KnownPanelDisplays.Match(null, null, "RTK FHD HDR", width, height)?.Family == "hyte-y60");
    }

    [Fact]
    public void Known_display_match_finds_icue_link_5_inch_lcd()
    {
        Assert.Equal("icue-link-lcd5", KnownPanelDisplays.Match("XMD", "00EA", "XMD 00EA")?.Family);
        Assert.Equal("icue-link-lcd5", KnownPanelDisplays.Match(null, null, "iCUE LINK 5''")?.Family);
        Assert.Null(KnownPanelDisplays.Match("XMD", "0001", "XMD 0001"));

        var caps = DisplayTopologyService.BuildPromotedCapabilities(
            "XMD", "00EA", "XMD 00EA", 720, 1280, 1.0, isTouch: false, orientation: "LandscapeFlipped", measuredDpi: null);
        Assert.Equal(294, caps.Dpi);
        Assert.Equal("icue-link-lcd5", caps.Family);
        Assert.False(caps.Touch);
    }

    [Fact]
    public void Promoted_capabilities_carry_density_for_known_displays()
    {
        var caps = DisplayTopologyService.BuildPromotedCapabilities(
            "CRX", "ED00", "CRX ED00", 2560, 720, 1.5, isTouch: true, orientation: "Landscape", measuredDpi: null);

        Assert.Equal(PanelSurfaces.Monitor, caps.Surface);
        Assert.Equal(183, caps.Dpi);
        Assert.Equal("xeneon-edge", caps.Family);
        Assert.Equal(1707, caps.CssWidth);
        Assert.Equal(480, caps.CssHeight);
        Assert.Equal(1.5, caps.Dpr);
        Assert.True(caps.Touch);

        var generic = DisplayTopologyService.BuildPromotedCapabilities(
            "DEL", "41B7", "DEL 41B7", 3840, 2160, null, isTouch: false, orientation: "", measuredDpi: null);
        Assert.Null(generic.Dpi);
        Assert.Null(generic.Family);
        Assert.Equal(3840, generic.CssWidth);
        Assert.Null(generic.Orientation);
        Assert.False(generic.Touch);
    }

    [Fact]
    public void Known_touch_display_is_touch_even_when_os_reports_no_digitizer()
    {
        // The Windows pointer-device association misses some panels; a curated
        // touch strip stays interactive regardless.
        var caps = DisplayTopologyService.BuildPromotedCapabilities(
            "CRX", "ED00", "CRX ED00", 2560, 720, 1.5, isTouch: false, orientation: "Landscape", measuredDpi: null);

        Assert.True(caps.Touch);
    }

    [Fact]
    public void Plain_monitor_without_a_digitizer_is_no_touch_and_a_curated_touch_entry_wins()
    {
        // The macOS provider always reports no digitizer: a plain monitor there keeps the keyboard path.
        var plain = DisplayTopologyService.BuildPromotedCapabilities(
            "DEL", "41B7", "DEL 41B7", 3840, 2160, null, isTouch: false, orientation: "", measuredDpi: null);
        Assert.False(plain.Touch);

        var curated = DisplayTopologyService.BuildPromotedCapabilities(
            "CRX", "ED00", "CRX ED00", 2560, 720, 1.0, isTouch: false, orientation: "Landscape", measuredDpi: null);
        Assert.True(curated.Touch);
    }

    [Fact]
    public void Touch_is_unknown_on_the_lmk100_monitor_unless_the_os_associates_a_digitizer()
    {
        // The Meridian's EDID id without a Meridian's native size is the LMK100's monitor.
        var lmk100 = DisplayTopologyService.BuildPromotedCapabilities(
            "DEL", "D0E6", "LMK100", 1280, 440, 1.0, isTouch: false, orientation: "Landscape", measuredDpi: null);
        Assert.Null(lmk100.Touch);

        var associated = DisplayTopologyService.BuildPromotedCapabilities(
            "DEL", "D0E6", "LMK100", 1280, 440, 1.0, isTouch: true, orientation: "Landscape", measuredDpi: null);
        Assert.True(associated.Touch);
    }

    [Fact]
    public void Topology_read_refreshes_stale_promoted_record_capabilities()
    {
        var display = XeneonEdge();
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { display } };
        var service = new DisplayTopologyService(provider, _registry);
        // A record promoted by an older build: no dpi/family stamped.
        var (record, _) = _registry.AllocateForDisplay(display.Id, display.Name, new PanelDeviceCapabilities
        {
            Surface = PanelSurfaces.Monitor,
            Touch = true,
            CssWidth = 2560,
            CssHeight = 720,
            Dpr = 1.0,
        });
        var changedBatches = new List<IReadOnlyList<string>>();
        service.PromotedPanelCapabilitiesChanged += ids => changedBatches.Add(ids);

        service.GetTopology();

        var synced = _registry.FindByDisplayId(display.Id)!;
        Assert.Equal(183, synced.Capabilities?.Dpi);
        Assert.Equal("xeneon-edge", synced.Capabilities?.Family);
        Assert.Equal("Landscape", synced.Capabilities?.Orientation);
        Assert.Equal(new[] { record.Id }, Assert.Single(changedBatches));

        // Same facts again: no write, no event.
        service.GetTopology();
        Assert.Single(changedBatches);

        // Rotation to portrait swaps the reported mode; the record follows.
        display.ResolutionWidth = 720;
        display.ResolutionHeight = 2560;
        display.Orientation = "Portrait";
        service.GetTopology();
        var rotated = _registry.FindByDisplayId(display.Id)!;
        Assert.Equal(720, rotated.Capabilities?.CssWidth);
        Assert.Equal(2560, rotated.Capabilities?.CssHeight);
        Assert.Equal("Portrait", rotated.Capabilities?.Orientation);
        Assert.Equal(2, changedBatches.Count);
    }

    [Fact]
    public void Disabled_promoted_records_are_not_synced()
    {
        var display = XeneonEdge();
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { display } };
        var service = new DisplayTopologyService(provider, _registry);
        _registry.AllocateForDisplay(display.Id, display.Name, new PanelDeviceCapabilities
        {
            Surface = PanelSurfaces.Monitor,
        });
        _registry.DisablePanelForDisplay(display.Id);

        service.GetTopology();

        Assert.Null(_registry.FindByDisplayId(display.Id)!.Capabilities?.Dpi);
    }

    private sealed class FakeVirtualHost : Nexus.Service.Panel.Streams.IVirtualMonitorHost
    {
        public double? Owned;
        public bool IsAvailable => true;
        public event Action? OwnedDisplayClaimed;
        public void RaiseClaimed() => OwnedDisplayClaimed?.Invoke();
        public Nexus.Service.Panel.Streams.IVirtualMonitor? Create(int width, int height, double? dpi, System.Threading.CancellationToken ct, out string failureState)
        {
            failureState = "";
            return null;
        }
        public double? OwnedDisplayDpi(string adapterName) => adapterName == "Owned Adapter" ? Owned : null;
    }

    private static RawDisplayInfo VirtualDisplay()
    {
        var d = Monitor("NXS0001-9");
        d.AdapterName = "Owned Adapter";
        d.ResolutionWidth = 1920;
        d.ResolutionHeight = 480;
        d.Scale = 1.0;
        d.Dpi = 96;
        return d;
    }

    [Fact]
    public void Owned_virtual_display_reports_the_device_dpi_and_other_monitors_keep_theirs()
    {
        var other = Monitor("DEL41B7-1");
        other.Dpi = 140;
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { VirtualDisplay(), other } };
        var service = new DisplayTopologyService(provider, _registry, null, new FakeVirtualHost { Owned = 225 });

        var topo = service.GetTopology();

        Assert.Equal(225, topo.Displays[0].Dpi);
        Assert.Equal(140, topo.Displays[1].Dpi);
    }

    [Fact]
    public void Owned_virtual_display_without_a_device_dpi_keeps_the_edid_dpi()
    {
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { VirtualDisplay() } };
        var service = new DisplayTopologyService(provider, _registry, null, new FakeVirtualHost { Owned = null });

        Assert.Equal(96, service.GetTopology().Displays[0].Dpi);
    }

    [Fact]
    public void Promoted_virtual_display_record_follows_the_claim()
    {
        var display = VirtualDisplay();
        var host = new FakeVirtualHost { Owned = null };
        var service = new DisplayTopologyService(new FakeProvider { Displays = new List<RawDisplayInfo> { display } }, _registry, null, host);
        _registry.AllocateForDisplay(display.Id, display.Name, new PanelDeviceCapabilities { Surface = PanelSurfaces.Monitor, Dpi = 96 });
        var changed = new List<IReadOnlyList<string>>();
        service.PromotedPanelCapabilitiesChanged += ids => changed.Add(ids);

        host.Owned = 225;
        service.GetTopology();

        Assert.Equal(225, _registry.FindByDisplayId(display.Id)!.Capabilities?.Dpi);
        Assert.Single(changed);
    }

    [Fact]
    public void A_claim_set_after_the_arrival_scan_triggers_a_rescan_that_corrects_the_record()
    {
        var display = VirtualDisplay();
        var host = new FakeVirtualHost { Owned = null };
        var service = new DisplayTopologyService(new FakeProvider { Displays = new List<RawDisplayInfo> { display } }, _registry, null, host);
        _registry.AllocateForDisplay(display.Id, display.Name, new PanelDeviceCapabilities { Surface = PanelSurfaces.Monitor, Dpi = 96 });
        service.GetTopology();
        Assert.Equal(96, _registry.FindByDisplayId(display.Id)!.Capabilities?.Dpi);

        host.Owned = 225;
        host.RaiseClaimed();

        Assert.True(System.Threading.SpinWait.SpinUntil(() => _registry.FindByDisplayId(display.Id)!.Capabilities?.Dpi == 225, 5000));
    }

    [Fact]
    public void Virtual_display_claim_is_cleared_only_by_the_monitor_that_set_it()
    {
        var claim = new VirtualDisplayClaim();
        var older = new object();
        var newer = new object();
        int raised = 0;
        claim.Claimed += () => raised++;

        claim.Set(older, 225);
        Assert.Equal(225, claim.Dpi);
        claim.Set(newer, 300);
        claim.Clear(older);
        Assert.Equal(300, claim.Dpi);
        claim.Clear(newer);
        Assert.Null(claim.Dpi);
        Assert.Equal(2, raised);
    }

    // A Dell U2415 EDID with its detailed timing descriptor filled in.
    private static byte[] U2415Edid()
    {
        var edid = BuildEdid("DEL", 0xA0B8, 1, 52, 32, "DELL U2415");
        edid[54] = 0x28;
        edid[55] = 0x3C;
        edid[56] = 1920 & 0xFF;
        edid[58] = (1920 >> 8) << 4;
        edid[59] = 1200 & 0xFF;
        edid[61] = (1200 >> 8) << 4;
        edid[66] = 518 & 0xFF;
        edid[67] = 324 & 0xFF;
        edid[68] = ((518 >> 8) << 4) | (324 >> 8);
        return edid;
    }

    [Fact]
    public void Edid_density_reads_the_timing_size_in_either_orientation()
    {
        Assert.Equal(94.1, DisplayDensity.FromEdid(U2415Edid(), 1920, 1200));
        Assert.Equal(94.1, DisplayDensity.FromEdid(U2415Edid(), 1200, 1920));
        // No timing descriptor: the base block's cm.
        Assert.Equal(94.2, DisplayDensity.FromEdid(BuildEdid("DEL", 1, 1, 52, 32, "X"), 1920, 1200));
    }

    [Fact]
    public void Edid_density_is_null_for_a_missing_or_implausible_size()
    {
        Assert.Null(DisplayDensity.FromEdid(BuildEdid("DEL", 1, 1, 0, 0, "X"), 1920, 1200));
        Assert.Null(DisplayDensity.FromEdid(new byte[128], 1920, 1200));
        Assert.Null(DisplayDensity.FromEdid(ReadOnlySpan<byte>.Empty, 1920, 1200));
        // A 16:9 TV size on a 4:1 bar.
        Assert.Null(DisplayDensity.FromEdid(BuildEdid("XXX", 1, 1, 160, 90, "X"), 1920, 480));
        // An aspect-ratio code read as mm.
        Assert.Null(DisplayDensity.FromPhysicalMm(16, 9, 1920, 1080));
        Assert.Equal(188.0, DisplayDensity.FromPhysicalMm(108, 65, 800, 480));
    }

    [Fact]
    public void Promoted_capabilities_take_the_measured_density_unless_the_model_is_curated()
    {
        var generic = DisplayTopologyService.BuildPromotedCapabilities(
            "DEL", "A0B8", "DEL A0B8", 1920, 1200, 1.0, isTouch: false, orientation: "Landscape", measuredDpi: 94.1);
        Assert.Equal(94.1, generic.Dpi);

        var known = DisplayTopologyService.BuildPromotedCapabilities(
            "CRX", "ED00", "CRX ED00", 2560, 720, 1.0, isTouch: true, orientation: "Landscape", measuredDpi: 177);
        Assert.Equal(183, known.Dpi);
    }

    [Fact]
    public void Topology_read_gives_a_promoted_monitor_its_measured_density()
    {
        var display = Monitor("DELA0B8-1");
        display.Dpi = 94.1;
        var provider = new FakeProvider { Displays = new List<RawDisplayInfo> { display } };
        var service = new DisplayTopologyService(provider, _registry);
        _registry.AllocateForDisplay(display.Id, display.Name, new PanelDeviceCapabilities { Surface = PanelSurfaces.Monitor });

        service.GetTopology();

        Assert.Equal(94.1, _registry.FindByDisplayId(display.Id)!.Capabilities?.Dpi);

        display.Dpi = null;
        service.GetTopology();
        Assert.Equal(94.1, _registry.FindByDisplayId(display.Id)!.Capabilities?.Dpi);
    }

    private static byte[] BuildEdid(string mfg, ushort product, uint serial, int widthCm, int heightCm, string modelName)
    {
        var edid = new byte[128];
        // Header 00 FF FF FF FF FF FF 00
        edid[0] = 0x00;
        for (var i = 1; i <= 6; i++) edid[i] = 0xFF;
        edid[7] = 0x00;
        // PNP id: 3 x 5-bit letters, big-endian 16-bit at bytes 8-9.
        var id = ((mfg[0] - 'A' + 1) << 10) | ((mfg[1] - 'A' + 1) << 5) | (mfg[2] - 'A' + 1);
        edid[8] = (byte)(id >> 8);
        edid[9] = (byte)(id & 0xFF);
        edid[10] = (byte)(product & 0xFF);
        edid[11] = (byte)(product >> 8);
        edid[12] = (byte)(serial & 0xFF);
        edid[13] = (byte)((serial >> 8) & 0xFF);
        edid[14] = (byte)((serial >> 16) & 0xFF);
        edid[15] = (byte)((serial >> 24) & 0xFF);
        edid[21] = (byte)widthCm;
        edid[22] = (byte)heightCm;
        // Descriptor block at 54: 00 00 ?? FC 00 then 13 bytes of name, LF-terminated.
        edid[54] = 0x00;
        edid[55] = 0x00;
        edid[57] = 0xFC;
        for (var i = 0; i < modelName.Length && i < 13; i++)
            edid[59 + i] = (byte)modelName[i];
        if (modelName.Length < 13)
            edid[59 + modelName.Length] = 0x0A;
        return edid;
    }
}
