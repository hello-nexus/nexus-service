using System.Threading.Tasks;
using Nexus.Service.Models.Displays;
using Nexus.Service.Panel;
using Nexus.Service.Tests.Corsair;
using Nexus.Service.Platform.Displays;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>
/// Auto-promotion of curated always-a-panel displays (KnownPanelDisplays):
/// a Xeneon Edge must become a panel with no manual promote, at most once
/// per EDID model per machine, without fighting user-managed or deleted
/// records.
/// </summary>
public class PanelAutoPromotionTests
{
    private const string XeneonDisplayId = "DISPLAY\\CRXED00\\5&1a2b3c4d&0&UID4353";

    private static DisplayTopologyEntryDto Display(
        string id = XeneonDisplayId,
        string name = "Xeneon Edge",
        string manufacturer = "CRX",
        string model = "ED00",
        bool isY70 = false,
        bool hostingSupported = true,
        string? assignedId = null) => new()
    {
        Id = id,
        Name = name,
        Manufacturer = manufacturer,
        Model = model,
        Resolution = new DisplaySizeDto { Width = 2560, Height = 720 },
        ScaleFactor = 1.0,
        IsTouch = false,
        IsY70 = isY70,
        HostingSupported = hostingSupported,
        AssignedPanelDeviceId = assignedId,
    };

    private static DisplayTopologyEntryDto Xeneon(string? assignedId = null) => Display(assignedId: assignedId);

    private static DisplayTopologyResponse Topology(params DisplayTopologyEntryDto[] displays)
    {
        var response = new DisplayTopologyResponse();
        foreach (var d in displays) response.Displays.Add(d);
        return response;
    }

    private static (PanelAutoPromotion Promotion, PanelDeviceRegistry Registry, InMemoryConfigStore Store) Build()
    {
        var store = new InMemoryConfigStore();
        var registry = new PanelDeviceRegistry(store);
        return (new PanelAutoPromotion(registry, store), registry, store);
    }

    [Fact]
    public void Curated_display_is_promoted_once_with_known_capabilities()
    {
        var (promotion, registry, store) = Build();

        var created = promotion.Reconcile(Topology(Xeneon()));

        Assert.Single(created);
        var record = registry.FindByDisplayId(XeneonDisplayId);
        Assert.NotNull(record);
        Assert.Equal("monitor", record!.Capabilities?.Surface);
        Assert.Equal("xeneon-edge", record.Capabilities?.Family);
        Assert.True(record.Capabilities?.Touch);
        Assert.Contains("CRX:ED00", store.Load().AutoPromotedPanelModels);

        Assert.Empty(promotion.Reconcile(Topology(Xeneon(assignedId: record.Id))));
        Assert.Single(store.Load().PanelDevices);
    }

    [Fact]
    public void Deleted_auto_record_is_not_recreated()
    {
        var (promotion, registry, store) = Build();
        var created = promotion.Reconcile(Topology(Xeneon()));
        var recordId = Assert.Single(created);

        store.Update(s => s.PanelDevices.Remove(recordId));

        Assert.Empty(promotion.Reconcile(Topology(Xeneon())));
        // A port change mints a fresh displayId; the model-keyed seen set
        // must still suppress re-promotion of the deleted panel.
        Assert.Empty(promotion.Reconcile(Topology(Display(id: "DISPLAY\\CRXED00\\9&other&0&UID9999"))));
        Assert.Empty(store.Load().PanelDevices);
    }

    [Fact]
    public void User_managed_record_is_marked_seen_and_untouched()
    {
        var (promotion, registry, store) = Build();
        var (manual, _) = registry.AllocateForDisplay(XeneonDisplayId, "My Edge", null);
        registry.DisablePanelForDisplay(XeneonDisplayId);

        var created = promotion.Reconcile(Topology(Xeneon()));

        Assert.Empty(created);
        var record = registry.FindByDisplayId(XeneonDisplayId);
        Assert.Equal(manual.Id, record!.Id);
        Assert.False(record.Enabled ?? true);
        Assert.Contains("CRX:ED00", store.Load().AutoPromotedPanelModels);
    }

    [Fact]
    public void Non_curated_y70_and_unhosted_displays_are_ignored()
    {
        var (promotion, _, store) = Build();
        var plain = Display(id: "DISPLAY\\SAM71AA\\1", manufacturer: "SAM", model: "71AA", name: "Odyssey G9");
        var y70 = Display(id: "DISPLAY\\RTK0004\\1", isY70: true);
        var unhosted = Display(id: XeneonDisplayId + "-b", hostingSupported: false);

        Assert.Empty(promotion.Reconcile(Topology(plain, y70, unhosted)));
        Assert.Empty(store.Load().PanelDevices);
        Assert.Empty(store.Load().AutoPromotedPanelModels);
    }

    private const string Y60DisplayId = "DISPLAY\\RTKBC32\\5&2b3c4d5e&0&UID256";

    private static DisplayTopologyEntryDto Y60(int width = 1920, int height = 515, string id = Y60DisplayId) => new()
    {
        Id = id,
        Name = "RTK BC32",
        Manufacturer = "RTK",
        Model = "BC32",
        Resolution = new DisplaySizeDto { Width = width, Height = height },
        ScaleFactor = 1.0,
        IsTouch = false,
        HostingSupported = true,
    };

    private const string HorizonDisplayId = "IPA0100-a-00000000-1-UID0";

    private static DisplayTopologyEntryDto HorizonDisplay(int width = 1920, int height = 440, string manufacturer = "IPA", string model = "0100") => new()
    {
        Id = HorizonDisplayId,
        Name = manufacturer + " " + model,
        Manufacturer = manufacturer,
        Model = model,
        Resolution = new DisplaySizeDto { Width = width, Height = height },
        ScaleFactor = 1.0,
        IsTouch = false,
        HostingSupported = true,
    };

    [Fact]
    public async Task Horizon_is_promoted_with_family_touch_and_rotated_once_to_the_default_orientation()
    {
        var (promotion, registry, store, orientation) = BuildWithOrientation();

        Assert.Single(promotion.Reconcile(Topology(HorizonDisplay())));
        await promotion.RotationsIdle;

        var record = registry.FindByDisplayId(HorizonDisplayId)!;
        Assert.Equal("horizon", record.Capabilities?.Family);
        Assert.True(record.Capabilities?.Touch);
        Assert.Null(record.Capabilities?.Dpi);
        Assert.Contains("IPA:0100", store.Load().AutoPromotedPanelModels);
        var call = Assert.Single(orientation.Calls);
        Assert.Equal((HorizonDisplayId, KnownPanelDisplays.HorizonDefaultOrientation), (call.DisplayId, call.Orientation));
    }

    [Fact]
    public void A_matching_edid_at_another_resolution_is_not_horizon()
    {
        var (promotion, registry, _, _) = BuildWithOrientation();

        Assert.Empty(promotion.Reconcile(Topology(HorizonDisplay(1280, 480))));
        Assert.Null(registry.FindByDisplayId(HorizonDisplayId));
    }

    [Fact]
    public async Task Horizon_already_portrait_is_promoted_without_rotating()
    {
        var (promotion, _, _, orientation) = BuildWithOrientation();

        Assert.Single(promotion.Reconcile(Topology(HorizonDisplay(440, 1920))));
        await promotion.RotationsIdle;

        Assert.Empty(orientation.Calls);
    }

    private const string MeridianDisplayId = "DELD0E6-a-00000000-1-UID0";

    private static DisplayTopologyEntryDto MeridianDisplay(int width, int height, string model = "D0E6", double? dpi = null, string orientation = "") => new()
    {
        Id = MeridianDisplayId,
        Name = "DEL " + model,
        Manufacturer = "DEL",
        Model = model,
        Resolution = new DisplaySizeDto { Width = width, Height = height },
        ScaleFactor = 1.0,
        Dpi = dpi,
        Orientation = orientation,
        IsTouch = false,
        HostingSupported = true,
        Native = Native(1920, 440),
    };

    private const string Lmk100DisplayId = "DELD0E6-b-00000000-1-UID0";

    private static DisplayNativeFacts Native(int width, int height, string name = "") =>
        new() { Width = width, Height = height, ProductName = name };

    private static DisplayTopologyEntryDto Lmk100Display(DisplayNativeFacts? native = null, int width = 1280, int height = 440)
    {
        var display = MeridianDisplay(width, height);
        display.Id = Lmk100DisplayId;
        display.Native = native ?? Native(1280, 440, "IBP LMK100");
        return display;
    }

    [Theory]
    [InlineData(1280, 440)]
    [InlineData(1920, 440)]
    [InlineData(1920, 1080)]
    public void An_lmk100_monitor_is_not_a_meridian_in_any_windows_mode(int width, int height)
    {
        var (promotion, registry, store) = Build();

        Assert.Empty(promotion.Reconcile(Topology(Lmk100Display(width: width, height: height))));
        Assert.Null(registry.FindByDisplayId(Lmk100DisplayId));
        Assert.Empty(store.Load().AutoPromotedPanelModels);
    }

    [Fact]
    public void Meridian_beside_an_lmk100_is_the_only_one_promoted()
    {
        var (promotion, registry, _) = Build();

        Assert.Single(promotion.Reconcile(Topology(Lmk100Display(), MeridianDisplay(1920, 440))));
        Assert.Equal("meridian", registry.FindByDisplayId(MeridianDisplayId)!.Capabilities!.Family);
        Assert.Null(registry.FindByDisplayId(Lmk100DisplayId));
    }

    [Fact]
    public void Meridian_attached_after_an_lmk100_is_promoted()
    {
        var (promotion, registry, _) = Build();

        Assert.Empty(promotion.Reconcile(Topology(Lmk100Display())));
        Assert.Single(promotion.Reconcile(Topology(Lmk100Display(), MeridianDisplay(1920, 440))));
        Assert.NotNull(registry.FindByDisplayId(MeridianDisplayId));
    }

    [Theory]
    [InlineData(1920, 440, "", true)]
    [InlineData(440, 1920, "", true)]
    [InlineData(1280, 440, "", false)]
    [InlineData(1920, 1080, "", false)]
    [InlineData(0, 0, "", false)]
    [InlineData(0, 0, "IBP LMK100", false)]
    public void Meridian_needs_its_own_native_size(int width, int height, string name, bool expected)
    {
        Assert.Equal(expected, KnownPanelDisplays.Match("DEL", "D0E6", "DEL D0E6", 1280, 720, Native(width, height, name))?.Family == "meridian");
    }

    [Fact]
    public void A_display_with_no_native_facts_is_not_a_meridian()
    {
        Assert.Null(KnownPanelDisplays.Match("DEL", "D0E6", "DEL D0E6", 1920, 440));
    }

    [Fact]
    public void Two_displays_with_unread_edids_are_not_promoted()
    {
        var (promotion, registry, store) = Build();
        var first = MeridianDisplay(1920, 440);
        first.Native = Native(0, 0);
        var second = Lmk100Display(Native(0, 0), 1920, 440);

        Assert.Empty(promotion.Reconcile(Topology(first, second)));
        Assert.Null(registry.FindByDisplayId(MeridianDisplayId));
        Assert.Null(registry.FindByDisplayId(Lmk100DisplayId));
        Assert.Empty(store.Load().AutoPromotedPanelModels);
    }

    [Fact]
    public void Native_facts_come_from_the_preferred_timing_and_name_of_the_edid()
    {
        var edid = new byte[128];
        for (var i = 1; i <= 6; i++) edid[i] = 0xFF;
        (edid[54], edid[56], edid[58], edid[59], edid[61]) = (1, 0x80, 0x70, 0xB8, 0x10);
        edid[75] = 0xFC;
        System.Text.Encoding.ASCII.GetBytes("IBP LMK100\n  ").CopyTo(edid, 77);

        var facts = DisplayNativeFacts.FromEdid(edid);
        Assert.Equal((1920, 440, "IBP LMK100"), (facts.Width, facts.Height, facts.ProductName));

        edid[54] = 0;
        Assert.False(DisplayNativeFacts.FromEdid(edid).HasSize);
        Assert.Equal("IBP LMK100", DisplayNativeFacts.FromEdid(edid).ProductName);
        Assert.False(DisplayNativeFacts.FromEdid(System.Array.Empty<byte>()).HasSize);
    }

    [Theory]
    [InlineData(1920, 440, "Landscape")]
    [InlineData(1920, 440, "LandscapeFlipped")]
    [InlineData(440, 1920, "Portrait")]
    [InlineData(1280, 720, "")]
    public async Task Meridian_is_promoted_as_the_os_reports_it_and_never_rotated(int width, int height, string reported)
    {
        var (promotion, registry, store, orientation) = BuildWithOrientation();

        Assert.Single(promotion.Reconcile(Topology(MeridianDisplay(width, height, orientation: reported))));
        await promotion.RotationsIdle;

        var caps = registry.FindByDisplayId(MeridianDisplayId)!.Capabilities!;
        Assert.Equal("meridian", caps.Family);
        Assert.True(caps.Touch);
        Assert.Equal((width, height), (caps.CssWidth, caps.CssHeight));
        Assert.Equal(reported.Length == 0 ? null : reported, caps.Orientation);
        Assert.Equal(195, caps.Dpi);
        Assert.Contains("DEL:D0E6", store.Load().AutoPromotedPanelModels);
        Assert.Empty(orientation.Calls);
    }

    [Fact]
    public async Task Meridian_and_horizon_together_rotate_only_horizon()
    {
        var (promotion, registry, _, orientation) = BuildWithOrientation();

        Assert.Equal(2, promotion.Reconcile(Topology(MeridianDisplay(1920, 440), HorizonDisplay())).Count);
        await promotion.RotationsIdle;

        Assert.Equal((HorizonDisplayId, "PortraitFlipped"), (Assert.Single(orientation.Calls).DisplayId, orientation.Calls[0].Orientation));
        Assert.Null(registry.FindByDisplayId(HorizonDisplayId)!.Capabilities!.Dpi);
    }

    [Theory]
    [InlineData("D0E5")]
    [InlineData("D0E7")]
    [InlineData("D0E60")]
    [InlineData("0E6")]
    public void A_similar_monitor_id_is_not_meridian(string model)
    {
        var (promotion, registry, _, _) = BuildWithOrientation();

        Assert.Empty(promotion.Reconcile(Topology(MeridianDisplay(1920, 440, model))));
        Assert.Null(registry.FindByDisplayId(MeridianDisplayId));
        Assert.Null(KnownPanelDisplays.Match("DEM", "D0E6", "DEM D0E6", 1920, 440));
    }

    [Fact]
    public void Meridian_facts_name_the_mode_orientation_and_edid_size()
    {
        var facts = PanelAutoPromotion.DescribeFacts("meridian", MeridianDisplay(1920, 440, dpi: 194.8, orientation: "Landscape"));
        Assert.Contains("mode 1920x440, native 1920x440 name '', orientation Landscape", facts);
        Assert.Contains("EDID size 194.8 dpi", facts);
        Assert.Contains("orientation not reported, scale 1, EDID size missing", PanelAutoPromotion.DescribeFacts("meridian", MeridianDisplay(1920, 440)));
    }

    [Fact]
    public void Only_meridian_logs_its_facts()
    {
        foreach (var known in new[]
        {
            KnownPanelDisplays.Match("IPA", "0100", null, 1920, 440)!,
            KnownPanelDisplays.Match("RTK", "BC32", null, 1920, 515)!,
            KnownPanelDisplays.Match("CRX", "ED00", null)!,
            KnownPanelDisplays.Match("XMD", "00EA", null)!,
        })
        {
            Assert.False(known.LogFacts);
        }
    }

    private static (PanelAutoPromotion Promotion, PanelDeviceRegistry Registry, InMemoryConfigStore Store, FakeDisplayOrientationProvider Orientation) BuildWithOrientation()
    {
        var store = new InMemoryConfigStore();
        var registry = new PanelDeviceRegistry(store);
        var orientation = new FakeDisplayOrientationProvider();
        return (new PanelAutoPromotion(registry, store, orientation) { QueueFailedRotations = true }, registry, store, orientation);
    }

    [Fact]
    public void Y60_kit_is_promoted_with_family_dpi_and_no_touch()
    {
        var (promotion, registry, store, _) = BuildWithOrientation();

        Assert.Single(promotion.Reconcile(Topology(Y60())));

        var record = registry.FindByDisplayId(Y60DisplayId);
        Assert.Equal("hyte-y60", record!.Capabilities?.Family);
        Assert.Equal(158, record.Capabilities?.Dpi);
        Assert.False(record.Capabilities?.Touch);
        Assert.Contains("RTK:BC32", store.Load().AutoPromotedPanelModels);
    }

    [Fact]
    public async Task Y60_first_promotion_rotates_to_portrait_flipped_and_persists_once()
    {
        var (promotion, registry, _, orientation) = BuildWithOrientation();

        promotion.Reconcile(Topology(Y60()));
        await promotion.RotationsIdle;

        var call = Assert.Single(orientation.Calls);
        Assert.Equal((Y60DisplayId, "PortraitFlipped"), (call.DisplayId, call.Orientation));
        Assert.Equal("PortraitFlipped", registry.FindByDisplayId(Y60DisplayId)!.Capabilities?.Orientation);

        // Rotated: resolution swaps; later passes and a user-picked orientation are left alone.
        var record = registry.FindByDisplayId(Y60DisplayId)!;
        promotion.Reconcile(Topology(Y60(515, 1920)));
        registry.UpdateDisplayOrientation(Y60DisplayId, "Portrait");
        promotion.Reconcile(Topology(Y60()));
        await promotion.RotationsIdle;
        Assert.Single(orientation.Calls);
        Assert.Equal("Portrait", registry.FindByDisplayId(Y60DisplayId)!.Capabilities?.Orientation);
        Assert.Equal(record.Id, registry.FindByDisplayId(Y60DisplayId)!.Id);
    }

    [Fact]
    public async Task Y60_already_portrait_is_promoted_without_rotating()
    {
        var (promotion, _, _, orientation) = BuildWithOrientation();

        Assert.Single(promotion.Reconcile(Topology(Y60(515, 1920))));
        await promotion.RotationsIdle;

        Assert.Empty(orientation.Calls);
    }

    [Fact]
    public async Task Y60_rotation_that_fails_is_replayed_and_then_persisted()
    {
        var (promotion, registry, _, orientation) = BuildWithOrientation();
        orientation.NextOk = false;
        orientation.NextError = "no helper connected";

        promotion.Reconcile(Topology(Y60()));
        await promotion.RotationsIdle;
        Assert.NotEqual("PortraitFlipped", registry.FindByDisplayId(Y60DisplayId)!.Capabilities?.Orientation);

        orientation.NextOk = true;
        await promotion.ReplayPendingAsync();

        Assert.Equal(2, orientation.Calls.Count);
        Assert.Equal("PortraitFlipped", registry.FindByDisplayId(Y60DisplayId)!.Capabilities?.Orientation);
        await promotion.ReplayPendingAsync();
        Assert.Equal(2, orientation.Calls.Count);
    }

    [Fact]
    public async Task Y60_pending_rotation_is_dropped_when_user_rotates_by_hand()
    {
        var (promotion, registry, _, orientation) = BuildWithOrientation();
        orientation.NextOk = false;
        promotion.Reconcile(Topology(Y60()));
        await promotion.RotationsIdle;

        // Manual rotation route persists the user's choice, then the helper reconnects.
        registry.UpdateDisplayOrientation(Y60DisplayId, "Landscape");
        orientation.NextOk = true;
        await promotion.ReplayPendingAsync();

        Assert.Single(orientation.Calls);
        Assert.Equal("Landscape", registry.FindByDisplayId(Y60DisplayId)!.Capabilities?.Orientation);
    }

    [Fact]
    public async Task Y60_failed_rotation_is_not_queued_without_a_replay_path()
    {
        var store = new InMemoryConfigStore();
        var registry = new PanelDeviceRegistry(store);
        var orientation = new FakeDisplayOrientationProvider { NextOk = false };
        var promotion = new PanelAutoPromotion(registry, store, orientation) { QueueFailedRotations = false };

        promotion.Reconcile(Topology(Y60()));
        await promotion.RotationsIdle;
        orientation.NextOk = true;
        await promotion.ReplayPendingAsync();

        Assert.Single(orientation.Calls);
    }

    [Fact]
    public void Generic_rtk_bc32_monitor_at_other_resolution_is_not_promoted()
    {
        var (promotion, _, store, orientation) = BuildWithOrientation();
        var generic = Y60(1920, 1080, id: "DISPLAY\\RTKBC32\\generic");
        generic.Name = "RTK FHD HDR";

        Assert.Empty(promotion.Reconcile(Topology(generic)));
        Assert.Empty(store.Load().PanelDevices);
        Assert.Empty(orientation.Calls);
    }
}
