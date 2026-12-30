using System.Collections.Generic;
using Nexus.Service.Lighting;
using Nexus.Service.Peripherals.LianLiTl;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.LianLiTl;

public class TlLightingCardTests
{
    private static TlHubSnapshot Fans(params int[] fanCountsPerPort)
    {
        var ports = new List<int>();
        var indexes = new List<int>();
        var byAddress = new Dictionary<int, int>();
        for (var p = 0; p < fanCountsPerPort.Length; p++)
        {
            for (var f = 0; f < fanCountsPerPort[p]; f++)
            {
                byAddress[TlFanProtocol.Address(p, f)] = ports.Count;
                ports.Add(p);
                indexes.Add(f);
            }
        }
        return new TlHubSnapshot(ports.ToArray(), indexes.ToArray(), byAddress);
    }

    [Fact]
    public void Connected_hub_gets_a_firmware_card_sized_by_fan_count()
    {
        var card = CompositeLightingDeviceProvider.BuildTlCard(true, Fans(3, 2), new NexusSettings());

        Assert.NotNull(card);
        Assert.Equal("lianli-tl", card!.Id);
        Assert.Equal("lianli-tl", card.DeviceId);
        Assert.Equal("lianli-tl", card.ParentDeviceId);
        Assert.Equal("lianli-tl", card.ControlHandlerId);
        Assert.Equal("fan", card.IconType);
        Assert.Equal(5, card.LedCount);
        Assert.Equal("firmware", card.DevicePageReason);
    }

    [Fact]
    public void Argb_sync_marks_the_card_as_argb_input()
    {
        var settings = new NexusSettings();
        settings.Devices.TlLighting.ArgbSync = true;

        var card = CompositeLightingDeviceProvider.BuildTlCard(true, Fans(1), settings);

        Assert.Equal("argbInput", card!.DevicePageReason);
    }

    [Fact]
    public void An_empty_snapshot_still_reports_a_positive_led_count()
    {
        var card = CompositeLightingDeviceProvider.BuildTlCard(true, TlHubSnapshot.Empty, new NexusSettings());

        Assert.Equal(1, card!.LedCount);
    }

    [Fact]
    public void Saved_layout_positions_the_card()
    {
        var settings = new NexusSettings();
        settings.Lighting.DeviceLayouts["lianli-tl"] = new DeviceLayout { X = 10, Y = 20, W = 30, H = 40, Rotation = 90 };

        var card = CompositeLightingDeviceProvider.BuildTlCard(true, Fans(1), settings)!;

        Assert.Equal((10f, 20f, 30f, 40f, 90), (card.CanvasX, card.CanvasY, card.CanvasW, card.CanvasH, card.CanvasRotation));
    }

    [Fact]
    public void Saved_power_and_prefs_show_on_the_card()
    {
        var settings = new NexusSettings();
        settings.Devices.DisabledLightingDevices.Add("lianli-tl");
        settings.Devices.LightingDevicePrefs["lianli-tl"] = new LightingDevicePreference { Brightness = 40 };

        var card = CompositeLightingDeviceProvider.BuildTlCard(true, Fans(1), settings)!;

        Assert.False(card.LedsOn);
        Assert.Equal(40, card.Brightness);
    }

    [Fact]
    public void Disconnected_hub_has_no_card()
    {
        Assert.Null(CompositeLightingDeviceProvider.BuildTlCard(false, Fans(2), new NexusSettings()));
    }

    private const string TlHeader = "openrgb-s-1-2";

    private static NexusSettings HeaderChains(bool sync, params (string Header, string Key)[] links)
    {
        var settings = new NexusSettings();
        settings.Devices.TlLighting.ArgbSync = sync;
        foreach (var (header, key) in links)
        {
            var chainKey = Nexus.Service.Lighting.Zones.ZoneResolution.ChainKey(header, 0);
            if (!settings.Devices.PortChains.TryGetValue(chainKey, out var chain))
            {
                settings.Devices.PortChains[chainKey] = chain = new List<ChainEntry>();
            }
            chain.Add(new ChainEntry { Key = key, LedCount = 26 });
        }
        return settings;
    }

    private static List<Nexus.Service.Models.Devices.LightingDevice> Cards(params (string Id, string DeviceId, string? Reason)[] cards)
    {
        var list = new List<Nexus.Service.Models.Devices.LightingDevice>();
        foreach (var (id, deviceId, reason) in cards)
        {
            list.Add(new Nexus.Service.Models.Devices.LightingDevice { Id = id, DeviceId = deviceId, ParentDeviceId = "openrgb-s-1", DevicePageReason = reason });
        }
        return list;
    }

    [Fact]
    public void A_tl_header_chain_points_at_the_tl_page_while_the_fans_play_their_own_effect()
    {
        var cards = Cards(($"{TlHeader}:z0", TlHeader, null), ($"{TlHeader}:z1", TlHeader, null), ("openrgb-s-1-1", "openrgb-s-1-1", null));
        var settings = HeaderChains(false, (TlHeader, TlArgbSyncSizer.TlFanProduct), (TlHeader, TlArgbSyncSizer.TlFanProduct));

        CompositeLightingDeviceProvider.MarkIdleTlHeaderChains(cards, tlConnected: true, settings);

        Assert.All(cards.GetRange(0, 2), c => Assert.Equal(("firmware", "lianli-tl"), (c.DevicePageReason, c.DevicePageId)));
        Assert.Null(cards[2].DevicePageReason);
        Assert.Null(cards[2].DevicePageId);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void A_tl_header_chain_stays_an_engine_target_with_sync_on_or_the_hub_absent(bool sync, bool connected)
    {
        var cards = Cards(($"{TlHeader}:z0", TlHeader, null));
        var settings = HeaderChains(sync, (TlHeader, TlArgbSyncSizer.TlFanProduct));

        CompositeLightingDeviceProvider.MarkIdleTlHeaderChains(cards, connected, settings);

        Assert.Null(cards[0].DevicePageReason);
        Assert.Null(cards[0].DevicePageId);
    }

    [Theory]
    [InlineData("product:lianli-lian-li-sl120-infinity")]
    [InlineData("product:lianli-lian-li-tl-lcd-flex")]
    [InlineData("generic:fan")]
    public void Header_chains_of_other_products_are_untouched(string key)
    {
        var cards = Cards(($"{TlHeader}:z0", TlHeader, null), ($"{TlHeader}:z1", TlHeader, null));
        var mixed = HeaderChains(false, (TlHeader, TlArgbSyncSizer.TlFanProduct), (TlHeader, key));
        var other = HeaderChains(false, (TlHeader, key));

        CompositeLightingDeviceProvider.MarkIdleTlHeaderChains(cards, tlConnected: true, mixed);
        CompositeLightingDeviceProvider.MarkIdleTlHeaderChains(cards, tlConnected: true, other);

        Assert.All(cards, c => Assert.Null(c.DevicePageReason));
    }

    [Fact]
    public void Cards_that_already_go_to_a_device_page_keep_their_reason()
    {
        var cards = Cards(("lianli-flex:AA:z0", "lianli-flex:AA", "argbInput"), ("lianli-tl", "lianli-tl", "firmware"));
        var settings = HeaderChains(false, ("lianli-flex:AA", TlArgbSyncSizer.TlFanProduct));

        CompositeLightingDeviceProvider.MarkIdleTlHeaderChains(cards, tlConnected: true, settings);

        Assert.Equal("argbInput", cards[0].DevicePageReason);
        Assert.Equal("firmware", cards[1].DevicePageReason);
        Assert.All(cards, c => Assert.Null(c.DevicePageId));
    }
}
