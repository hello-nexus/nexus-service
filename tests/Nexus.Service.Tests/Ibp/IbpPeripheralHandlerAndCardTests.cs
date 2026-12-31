using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Lighting;
using Nexus.Service.Peripherals;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Ibp;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Ibp;

/// <summary>
/// The NEX-81 regression bar: an iBUYPOWER keyboard must show up as an
/// iBUYPOWER keyboard, not as the Keeb, plus the card / structure the
/// lighting page gets for each unit and the supported-devices catalog rows.
/// </summary>
public class IbpPeripheralHandlerAndCardTests
{
    private static UsbDeviceEntry Entry(int vid, int pid) => new() { VendorId = vid, ProductId = pid };

    private static IbpPeripheralHub EmptyHub() => new(new StubHidEnumerator());

    [Theory]
    [InlineData(0x0301)]
    [InlineData(0x0302)]
    [InlineData(0x0303)]
    [InlineData(0x0304)]
    [InlineData(0x0305)]
    [InlineData(0x0306)]
    public void Keeb_handler_no_longer_claims_the_ibuypower_keyboards(int pid)
    {
        var keeb = new KeebHandler();
        var ibp = new IbpKeyboardHandler(EmptyHub());
        var bus = new List<UsbDeviceEntry> { Entry(0x3402, pid) };
        Assert.False(keeb.IsConnected(bus));
        Assert.True(ibp.IsConnected(bus));
        Assert.False(new IbpMouseHandler(EmptyHub()).IsConnected(bus));
    }

    [Fact]
    public void Keeb_handler_still_owns_the_tkl()
    {
        var bus = new List<UsbDeviceEntry> { Entry(0x3402, 0x0300) };
        Assert.True(new KeebHandler().IsConnected(bus));
        Assert.False(new IbpKeyboardHandler(EmptyHub()).IsConnected(bus));
        Assert.Single(new KeebHandler().Identifiers);
    }

    [Theory]
    [InlineData(0x0200)]
    [InlineData(0x0201)]
    public void Mouse_handler_claims_the_ibuypower_mice(int pid)
    {
        var bus = new List<UsbDeviceEntry> { Entry(0x3402, pid) };
        Assert.True(new IbpMouseHandler(EmptyHub()).IsConnected(bus));
        Assert.False(new IbpKeyboardHandler(EmptyHub()).IsConnected(bus));
        Assert.False(new KeebHandler().IsConnected(bus));
    }

    [Fact]
    public void Handlers_are_first_party_gated_and_pageless()
    {
        IDeviceHandler kb = new IbpKeyboardHandler(EmptyHub());
        IDeviceHandler mouse = new IbpMouseHandler(EmptyHub());
        Assert.Equal("ibp-keyboard", kb.Id);
        Assert.Equal("ibp-mouse", mouse.Id);
        Assert.Equal("keyboard", kb.Category);
        Assert.Equal("mouse", mouse.Category);
        Assert.False(kb.HasPage);
        Assert.False(mouse.HasPage);
        Assert.True(kb.SupportsNexusControl);
        Assert.True(mouse.SupportsNexusControl);
        Assert.False(DeviceControlPolicy.IsExperimental(kb.Id));
        Assert.False(DeviceControlPolicy.IsExperimental(mouse.Id));
        Assert.True(DeviceControlPolicy.DefaultOn(kb.Id));
        Assert.True(DeviceControlPolicy.DefaultOn(mouse.Id));
        Assert.Null(DeviceControlPolicy.ConflictAppFor(kb.Id));
        Assert.Equal(6, kb.Identifiers.Count);
        Assert.Equal(2, mouse.Identifiers.Count);
        Assert.Empty(kb.Identifiers.Select(i => i.ProductId).Intersect(mouse.Identifiers.Select(i => i.ProductId)));
    }

    [Fact]
    public void Handler_name_follows_the_attached_model()
    {
        var hub = EmptyHub();
        var kb = new IbpKeyboardHandler(hub);
        var mouse = new IbpMouseHandler(hub);
        Assert.Equal("iBUYPOWER Keyboard", kb.Name);
        Assert.Equal("iBUYPOWER Mouse", mouse.Name);

        var hid = new OneUnitEnumerator(IbpPeripheralProtocol.Mk9ProKeyboard);
        using var live = new IbpPeripheralHub(hid, matchOnLinux: true);
        live.Reconcile(new HashSet<IbpPeripheralModel>(IbpPeripheralProtocol.Models));
        Assert.Equal("iBUYPOWER MK9 Pro Keyboard", new IbpKeyboardHandler(live).Name);
        Assert.Equal("iBUYPOWER Mouse", new IbpMouseHandler(live).Name);
    }

    [Fact]
    public void Default_partition_emits_one_card_per_unit()
    {
        var unit = new IbpAttachedPeripheral(IbpPeripheralProtocol.Km7Keyboard, "KB1", "path");
        var cards = IbpPeripheralLightingDeviceProvider.BuildCards(unit, new NexusSettings());
        var card = Assert.Single(cards);
        Assert.Equal("ibp:km7-keyboard:KB1:leds", card.Id);
        Assert.Equal("iBUYPOWER Chimera KM7 Keyboard", card.Name);
        Assert.Equal("ledstrip", card.Type);
        Assert.Equal("keyboard", card.IconType);
        Assert.Equal(24, card.LedCount);
        Assert.Equal(24, card.EnabledLedCount);
        Assert.Equal("usb:3402:0301", card.DeviceKey);
        Assert.True(card.LedsOn);
        Assert.Equal(100, card.Brightness);
        Assert.Equal("ibp:km7-keyboard:KB1", card.ParentDeviceId);
        Assert.Equal("ibp:km7-keyboard:KB1", card.DeviceId);
        Assert.Equal(0, card.ZoneIndex);
        Assert.Equal("linear", card.ZoneType);
        Assert.False(card.ZoneResizable);
        Assert.True(card.ZoneCustomizable);

        var mouse = new IbpAttachedPeripheral(IbpPeripheralProtocol.Km10Mouse, "MS1", "path");
        var mc = Assert.Single(IbpPeripheralLightingDeviceProvider.BuildCards(mouse, new NexusSettings()));
        Assert.Equal("mouse", mc.IconType);
        Assert.Equal(3, mc.LedCount);
        Assert.Equal("usb:3402:0201", mc.DeviceKey);
    }

    [Fact]
    public void The_mek4_and_mk11_cards_offer_a_rate_cap_and_none_is_static_only()
    {
        var settings = new NexusSettings();
        var mek4 = new IbpAttachedPeripheral(IbpPeripheralProtocol.Mek4Keyboard, "MEK1", "path");
        var mekCard = Assert.Single(IbpPeripheralLightingDeviceProvider.BuildCards(mek4, settings));
        Assert.False(mekCard.StaticOnly);
        Assert.True(mekCard.RateCapSupported);
        Assert.Equal(30, mekCard.MaxRateHz);
        Assert.Equal(30, mekCard.DefaultMaxRateHz);
        Assert.Equal(30, mekCard.MaxRateCeilingHz);
        Assert.Equal(30, IbpPeripheralLightingDeviceProvider.RateCapHz(mek4, settings));
        foreach (var hz in new[] { 20, 15, 10, 5, 3, 2, 1 })
        {
            settings.Devices.LightingMaxRates["ibp:mek4-keyboard:MEK1"] = hz;
            Assert.Equal(hz, Assert.Single(IbpPeripheralLightingDeviceProvider.BuildCards(mek4, settings)).MaxRateHz);
            Assert.Equal(hz, IbpPeripheralLightingDeviceProvider.RateCapHz(mek4, settings));
        }

        var mk11 = new IbpAttachedPeripheral(IbpPeripheralProtocol.Mk11Keyboard, "M11", "path");
        var mk11Card = Assert.Single(IbpPeripheralLightingDeviceProvider.BuildCards(mk11, settings));
        Assert.False(mk11Card.StaticOnly);
        Assert.True(mk11Card.RateCapSupported);
        Assert.Equal(30, mk11Card.MaxRateHz);
        Assert.Equal(30, mk11Card.DefaultMaxRateHz);
        Assert.Equal(30, mk11Card.MaxRateCeilingHz);
        settings.Devices.LightingMaxRates["ibp:mk11-keyboard:M11"] = 3;
        Assert.Equal(3, Assert.Single(IbpPeripheralLightingDeviceProvider.BuildCards(mk11, settings)).MaxRateHz);
        Assert.Equal(3, IbpPeripheralLightingDeviceProvider.RateCapHz(mk11, settings));
        settings.Devices.LightingMaxRates["ibp:mk11-keyboard:M11"] = 15;
        Assert.Equal(15, IbpPeripheralLightingDeviceProvider.RateCapHz(mk11, settings));
        settings.Devices.LightingMaxRates["ibp:mk11-keyboard:M11"] = 60;
        Assert.Equal(30, IbpPeripheralLightingDeviceProvider.RateCapHz(mk11, settings));

        var km7 = new IbpAttachedPeripheral(IbpPeripheralProtocol.Km7Keyboard, "KB1", "path");
        settings.Devices.LightingMaxRates["ibp:km7-keyboard:KB1"] = 5;
        var km7Card = Assert.Single(IbpPeripheralLightingDeviceProvider.BuildCards(km7, settings));
        Assert.False(km7Card.StaticOnly);
        Assert.False(km7Card.RateCapSupported);
        Assert.Null(km7Card.MaxRateHz);
        Assert.Null(km7Card.DefaultMaxRateHz);
        Assert.Equal(0, IbpPeripheralLightingDeviceProvider.RateCapHz(km7, settings));

        Assert.DoesNotContain(IbpPeripheralProtocol.Models, m => m.StaticOnly);
        Assert.Equal(new[] { IbpPeripheralProtocol.Mek4Keyboard, IbpPeripheralProtocol.Mk11Keyboard }, IbpPeripheralProtocol.Models.Where(m => m.RateCapPicker));
    }

    [Fact]
    public void Listing_cards_drops_a_saved_cap_of_a_model_without_the_picker_and_keeps_the_mek4_and_mk11_ones()
    {
        var hid = new IbpPeripheralHubTests.ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Km7Keyboard, "KB1");
        hid.AddUnit(IbpPeripheralProtocol.Mek4Keyboard, "MEK1");
        hid.AddUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.True(hub.Reconcile(IbpPeripheralHubTests.AllowAll));
        var km7Id = hub.Attached.Single(a => a.Model == IbpPeripheralProtocol.Km7Keyboard).DeviceId;
        var mekId = hub.Attached.Single(a => a.Model == IbpPeripheralProtocol.Mek4Keyboard).DeviceId;
        var mk11Id = hub.Attached.Single(a => a.Model == IbpPeripheralProtocol.Mk11Keyboard).DeviceId;
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.LightingMaxRates = new Dictionary<string, int> { [km7Id] = 10, [mekId] = 2, [mk11Id] = 5, ["openrgb:x"] = 20 });
        var provider = new IbpPeripheralLightingDeviceProvider(hub, store, new Np50IdentifyTracker());

        var cards = provider.GetAll().Devices;

        Assert.Equal(new Dictionary<string, int> { [mekId] = 2, [mk11Id] = 5, ["openrgb:x"] = 20 }, store.Load().Devices.LightingMaxRates);
        Assert.Equal(2, cards.Single(c => c.DeviceId == mekId).MaxRateHz);
        Assert.Equal(5, cards.Single(c => c.DeviceId == mk11Id).MaxRateHz);
    }

    [Fact]
    public void Mek4_takes_key_reactions_and_a_stored_one_is_kept()
    {
        var hid = new IbpPeripheralHubTests.ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mek4Keyboard, "MEK1");
        hid.AddUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.True(hub.Reconcile(IbpPeripheralHubTests.AllowAll));
        var mekId = hub.Attached.Single(a => a.Model == IbpPeripheralProtocol.Mek4Keyboard).DeviceId;
        var mk11Id = hub.Attached.Single(a => a.Model == IbpPeripheralProtocol.Mk11Keyboard).DeviceId;
        var store = new InMemoryConfigStore();
        store.Update(s => s.Lighting.KeyReactions = new Dictionary<string, KeyReaction>
        {
            [mekId] = new() { Enabled = true },
            [mk11Id] = new() { Enabled = true },
        });
        var provider = new IbpPeripheralLightingDeviceProvider(hub, store, new Np50IdentifyTracker());

        provider.GetAll();
        Assert.Equal(new[] { mekId, mk11Id }, store.Load().Lighting.KeyReactions.Keys.OrderBy(k => k == mk11Id));

        var frames = provider.BuildFrames(0).ToArray();
        foreach (var f in frames)
        {
            f.LedU = new float[f.LedCount];
            f.LedV = new float[f.LedCount];
        }
        var mek = frames.Single(f => f.DeviceId == mekId);
        var mk11 = frames.Single(f => f.DeviceId == mk11Id);
        Assert.Equal("keyboard", mek.Archetype);
        Assert.False(mek.KeyReactionsBlocked);
        Assert.False(mk11.KeyReactionsBlocked);
        Assert.True(Nexus.Service.Lighting.KeyReactive.KeyReactiveOverlay.IsKeyboard(mek));
        Assert.True(Nexus.Service.Lighting.KeyReactive.KeyReactiveOverlay.IsKeyboard(mk11));
        Assert.Contains(Nexus.Service.Lighting.KeyReactive.KeyReactiveOverlay.Keyboards(frames), k => k.Id == mek.Id);
    }

    [Fact]
    public void A_restored_Mek4_reaction_arms_the_key_watcher_while_detached()
    {
        var mekId = $"{IbpPeripheralProtocol.DeviceIdPrefix}{IbpPeripheralProtocol.Mek4Keyboard.Id}:MEK1";
        var mk11Id = $"{IbpPeripheralProtocol.DeviceIdPrefix}{IbpPeripheralProtocol.Mk11Keyboard.Id}:M11";
        var store = new InMemoryConfigStore();
        var live = new Nexus.Service.Lighting.KeyReactive.KeyReactiveOverlay(store);

        store.Update(s => s.Lighting.KeyReactions = new Dictionary<string, KeyReaction>
        {
            [mekId] = new() { Enabled = true },
            [mk11Id] = new() { Enabled = true },
        });

        var restored = new Nexus.Service.Lighting.KeyReactive.KeyReactiveOverlay(store);
        foreach (var overlay in new[] { live, restored })
        {
            Assert.True(overlay.Armed);
            Assert.True(overlay.IsEnabled(mk11Id));
            Assert.True(overlay.IsEnabled(mekId));
        }
    }

    [Fact]
    public void Card_honours_persisted_prefs_and_power()
    {
        var unit = new IbpAttachedPeripheral(IbpPeripheralProtocol.Mk9Keyboard, "MK1", "path");
        var settings = new NexusSettings();
        settings.Devices.DisabledLightingDevices.Add("ibp:mk9-keyboard:MK1:leds");
        settings.Devices.LightingDevicePrefs["ibp:mk9-keyboard:MK1:leds"] = new LightingDevicePreference { Brightness = 42 };
        var card = Assert.Single(IbpPeripheralLightingDeviceProvider.BuildCards(unit, settings));
        Assert.False(card.LedsOn);
        Assert.Equal(42, card.Brightness);
        Assert.Equal(103, card.LedCount);
    }

    [Fact]
    public void Structure_carries_the_stock_led_positions()
    {
        var unit = new IbpAttachedPeripheral(IbpPeripheralProtocol.Mek4Keyboard, "MEK1", "path");
        var s = IbpPeripheralLightingDeviceProvider.BuildStructure(unit);
        Assert.Equal("ibp:mek4-keyboard:MEK1", s.DeviceId);
        Assert.Equal("usb:3402:0302", s.DeviceKey);
        Assert.True(s.Partitionable);
        var seg = Assert.Single(s.Segments);
        Assert.Equal(126, seg.LedCount);
        Assert.Equal(126, seg.FrameLedCount);
        Assert.False(seg.Resizable);
        Assert.Equal(126, seg.DefaultU!.Length);
        Assert.Equal(126, seg.DefaultV!.Length);
        Assert.Equal(0f, seg.DefaultU[0]);
        Assert.Equal(1f, seg.DefaultU[125]);
        var zone = Assert.Single(s.DefaultZones);
        Assert.Equal("ibp:mek4-keyboard:MEK1:leds", zone.Id);
        Assert.Equal(-1, zone.LegacyZoneIndex);
        Assert.Equal(126, Assert.Single(zone.Slices).Count);
    }

    [Fact]
    public void Supported_devices_catalog_lists_every_model_once_under_ibuypower()
    {
        var rows = LightingDevicesCatalog.All
            .Where(d => d.Source == "nexus" && d.VendorId == "0x3402")
            .ToList();
        foreach (var model in IbpPeripheralProtocol.Models)
        {
            var pid = $"0x{model.ProductId:X4}";
            var row = Assert.Single(rows, r => r.ProductId == pid);
            Assert.Equal("iBUYPOWER", row.Vendor);
            Assert.Equal(model.Kind == IbpPeripheralKind.Keyboard ? "keyboard" : "mouse", row.Category);
            Assert.Equal(new[] { "rgb" }, row.Capabilities);
            Assert.Equal(model.Name, "iBUYPOWER " + row.Model);
        }
    }

    private sealed class OneUnitEnumerator : IHidEnumerator
    {
        private readonly HidDeviceInfo _info;
        public OneUnitEnumerator(IbpPeripheralModel model)
        {
            _info = new HidDeviceInfo
            {
                VendorId = IbpPeripheralProtocol.VendorId, ProductId = model.ProductId,
                Path = model.Id, Serial = "S1", FeatureReportByteLength = model.ReportLength,
            };
        }
        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => FindAll();
        public IReadOnlyList<HidDeviceInfo> FindAll() => new[] { _info };
        public IHidDevice? Open(string path, bool forInput = false) => new NullDevice(_info);

        private sealed class NullDevice : IHidDevice
        {
            private readonly HidDeviceInfo _i;
            public NullDevice(HidDeviceInfo i) { _i = i; }
            public int VendorId => _i.VendorId;
            public int ProductId => _i.ProductId;
            public string Path => _i.Path;
            public string? Serial => _i.Serial;
            public int UsagePage => 0;
            public int Usage => 0;
            public bool SetFeature(System.ReadOnlySpan<byte> report) => true;
            public bool GetFeature(System.Span<byte> buffer) => false;
            public bool GetInputReport(System.Span<byte> buffer) => false;
            public bool Write(System.ReadOnlySpan<byte> report) => true;
            public bool SetOutputReport(System.ReadOnlySpan<byte> report) => true;
            public int Read(System.Span<byte> buffer, int timeoutMs) => 0;
            public void Dispose() { }
        }
    }
}
