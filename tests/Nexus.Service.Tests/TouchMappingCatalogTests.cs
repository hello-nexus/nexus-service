using System.Collections.Generic;
using Nexus.Service.Models.Displays;
using Nexus.Service.Platform.Displays;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>
/// Pure logic for the touch-mapping guard: the Digimon registry value
/// format, the panel/digitizer catalog match, and the decision matrix.
/// Golden values are the exact strings captured on the Y70 bench.
/// </summary>
public sealed class TouchMappingCatalogTests
{
    private const string Y70MonitorPath =
        @"\\?\DISPLAY#RTK0004#5&1264575b&0&UID4353#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
    private const string Y70DigitizerPath =
        @"\\?\HID#VID_27C0&PID_0859&MI_00&Col01#a&2d89150c&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    private const string OtherMonitorPath =
        @"\\?\DISPLAY#DEL41B7#5&abc12345&0&UID1#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
    private const string ThirdPartyDigitizerPath =
        @"\\?\HID#VID_046D&PID_C52B&MI_00#7&1234abcd&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";

    // -- DigimonRegistryFormat ------------------------------------------

    [Fact]
    public void ValueName_matches_the_bench_captured_format()
    {
        Assert.Equal("20-" + Y70DigitizerPath, DigimonRegistryFormat.ValueName(Y70DigitizerPath));
    }

    // -- TouchPanelCatalog ------------------------------------------------

    [Fact]
    public void MatchDisplay_finds_y70_by_edid_fragment()
    {
        var entry = TouchPanelCatalog.MatchDisplay(Y70MonitorPath);

        Assert.NotNull(entry);
        Assert.Equal("y70", entry!.Family);
    }

    [Fact]
    public void MatchDisplay_finds_horizon_by_its_edid_and_scopes_it_to_its_digitizer()
    {
        var entry = TouchPanelCatalog.MatchDisplay(@"\\?\DISPLAY#IPA0100#5&00000000&0&UID0#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}", 1920, 440);

        Assert.NotNull(entry);
        Assert.Equal("horizon", entry!.Family);
        Assert.True(TouchPanelCatalog.MatchesDigitizer(entry, @"\\?\HID#VID_A108&PID_AD11&MI_02#a&00000000&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}"));
        Assert.False(TouchPanelCatalog.MatchesDigitizer(entry, Y70DigitizerPath));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(1920, 1080)]
    [InlineData(1280, 480)]
    public void MatchDisplay_ignores_the_horizon_edid_at_another_resolution(int? width, int? height)
    {
        Assert.Null(TouchPanelCatalog.MatchDisplay(@"\\?\DISPLAY#IPA0100#5&00000000&0&UID0#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}", width, height));
    }

    private const string MeridianMonitorPath =
        @"\\?\DISPLAY#DELD0E6#5&00000000&0&UID0#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
    private const string MeridianDigitizerPath =
        @"\\?\HID#VID_3402&PID_0C09&Col01#a&00000000&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";

    [Theory]
    [InlineData(null, null)]
    [InlineData(1920, 440)]
    [InlineData(440, 1920)]
    [InlineData(1280, 720)]
    public void MatchDisplay_finds_meridian_at_any_size_and_scopes_it_to_its_digitizer(int? width, int? height)
    {
        var entry = TouchPanelCatalog.MatchDisplay(MeridianMonitorPath, width, height, MeridianNative);

        Assert.Equal("meridian", entry!.Family);
        Assert.True(TouchPanelCatalog.MatchesDigitizer(entry, MeridianDigitizerPath));
        Assert.False(TouchPanelCatalog.MatchesDigitizer(entry, Y70DigitizerPath));
        Assert.False(TouchPanelCatalog.MatchesDigitizer(entry, MeridianDigitizerPath.Replace("PID_0C09", "PID_0C08")));
    }

    private static DisplayNativeFacts MeridianNative => new() { Width = 1920, Height = 440 };

    [Fact]
    public void The_meridian_digitizer_is_mapped_past_an_lmk100_monitor()
    {
        var lmk100 = new TouchMapDisplayInfo
        {
            Id = "lmk100", MonitorInterfacePath = MeridianMonitorPath.Replace("UID0", "UID1"), Manufacturer = "DEL", Model = "D0E6",
            Width = 1280, Height = 440, Native = new() { Width = 1280, Height = 440, ProductName = "IBP LMK100" },
        };
        var snapshot = new TouchMapSnapshot
        {
            PointerQueryOk = true,
            Displays = { lmk100 },
            Digitizers = { new TouchMapDigitizerInfo { InterfacePath = MeridianDigitizerPath, AssociatedDisplayId = "lmk100", IsUsbAttached = true } },
        };
        Assert.Equal(TouchMappingOutcome.NoPanel, TouchMappingDecision.Decide(snapshot).Outcome);
        Assert.False(TouchMappingDecision.HasTouchExpectedDisplay(snapshot));

        snapshot.Displays.Add(new TouchMapDisplayInfo { Id = "panel", MonitorInterfacePath = MeridianMonitorPath, Manufacturer = "DEL", Model = "D0E6", Width = 1280, Height = 720, Native = MeridianNative });

        Assert.Equal("panel", Assert.Single(TouchMappingDecision.Decide(snapshot).Plans).PanelDisplayId);
    }

    [Fact]
    public void An_lmk100_monitor_with_an_unread_edid_is_not_taken_for_the_meridian_beside_it()
    {
        var snapshot = new TouchMapSnapshot
        {
            PointerQueryOk = true,
            Displays =
            {
                new TouchMapDisplayInfo { Id = "lmk100", MonitorInterfacePath = MeridianMonitorPath.Replace("UID0", "UID1"), Manufacturer = "DEL", Model = "D0E6", Width = 1280, Height = 440, Native = new() },
                new TouchMapDisplayInfo { Id = "panel", MonitorInterfacePath = MeridianMonitorPath, Manufacturer = "DEL", Model = "D0E6", Width = 1920, Height = 440, Native = MeridianNative },
            },
            Digitizers = { new TouchMapDigitizerInfo { InterfacePath = MeridianDigitizerPath, AssociatedDisplayId = "lmk100", IsUsbAttached = true } },
        };

        Assert.Equal("panel", Assert.Single(TouchMappingDecision.Decide(snapshot).Plans).PanelDisplayId);
    }

    [Theory]
    [InlineData("DELD0E5")]
    [InlineData("DELD0E7")]
    [InlineData("DEMD0E6")]
    public void MatchDisplay_ignores_an_id_similar_to_meridian(string pnpId)
    {
        Assert.Null(TouchPanelCatalog.MatchDisplay(MeridianMonitorPath.Replace("DELD0E6", pnpId), 1920, 440, MeridianNative));
    }

    [Fact]
    public void No_other_panel_claims_the_meridian_display_or_digitizer()
    {
        Assert.False(DisplayTopologyService.IsY70Display(MeridianMonitorPath));
        foreach (var path in new[] { Y70MonitorPath, @"\\?\DISPLAY#CRXED00#1#{x}", @"\\?\DISPLAY#IPA0100#1#{x}" })
            Assert.False(TouchPanelCatalog.MatchesDigitizer(TouchPanelCatalog.MatchDisplay(path, 1920, 440)!, MeridianDigitizerPath));
    }

    [Theory]
    [InlineData(1920, 440, "VID_3402&PID_0C09", TouchMappingTier.Catalog)]
    [InlineData(440, 1920, "VID_3402&PID_0C09", TouchMappingTier.Catalog)]
    [InlineData(1920, 440, "VID_1234&PID_5678", TouchMappingTier.Generic)]
    public void Decide_maps_the_meridian_digitizer_onto_its_panel(int width, int height, string usbId, TouchMappingTier tier)
    {
        var snapshot = new TouchMapSnapshot
        {
            Displays =
            {
                new TouchMapDisplayInfo { Id = "main", MonitorInterfacePath = OtherMonitorPath, Manufacturer = "DEL", Model = "41B7" },
                new TouchMapDisplayInfo { Id = "panel", MonitorInterfacePath = MeridianMonitorPath, Manufacturer = "DEL", Model = "D0E6", Width = width, Height = height, Native = MeridianNative },
            },
            Digitizers = { new TouchMapDigitizerInfo { InterfacePath = MeridianDigitizerPath.Replace("VID_3402&PID_0C09", usbId), AssociatedDisplayId = "main", IsUsbAttached = true } },
        };

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        var plan = Assert.Single(plans);
        Assert.Equal(("panel", tier), (plan.PanelDisplayId, plan.Tier));
    }

    [Fact]
    public void Unconfirmed_panel_facts_list_every_digitizer_and_are_empty_for_other_panels()
    {
        var snapshot = new TouchMapSnapshot
        {
            PointerQueryOk = true,
            Displays = { new TouchMapDisplayInfo { Id = "panel", MonitorInterfacePath = MeridianMonitorPath, Width = 1920, Height = 440, Native = MeridianNative } },
            Digitizers = { new TouchMapDigitizerInfo { InterfacePath = ThirdPartyDigitizerPath, AssociatedDisplayId = "main", IsUsbAttached = true } },
        };

        var facts = TouchMappingGuard.DescribeUnconfirmedPanels(snapshot, TouchMappingOutcome.NoDigitizer);
        Assert.Contains("meridian touch: display 'panel' 1920x440, outcome NoDigitizer, expected digitizer NOT FOUND", facts);
        Assert.Contains(ThirdPartyDigitizerPath, facts);

        snapshot.Displays[0].MonitorInterfacePath = Y70MonitorPath;
        Assert.Equal("", TouchMappingGuard.DescribeUnconfirmedPanels(snapshot, TouchMappingOutcome.NoDigitizer));
    }

    [Fact]
    public void MatchDisplay_returns_null_for_an_unknown_display()
    {
        Assert.Null(TouchPanelCatalog.MatchDisplay(OtherMonitorPath));
        Assert.Null(TouchPanelCatalog.MatchDisplay(""));
    }

    [Fact]
    public void MatchesDigitizer_matches_catalog_vid_pid_case_insensitively()
    {
        var entry = TouchPanelCatalog.MatchDisplay(Y70MonitorPath)!;

        Assert.True(TouchPanelCatalog.MatchesDigitizer(entry, Y70DigitizerPath));
        Assert.True(TouchPanelCatalog.MatchesDigitizer(entry,
            @"\\?\HID#VID_222a&PID_0001&MI_00&Col02#a&1234abcd&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}"));
        Assert.False(TouchPanelCatalog.MatchesDigitizer(entry, ThirdPartyDigitizerPath));
        Assert.False(TouchPanelCatalog.MatchesDigitizer(entry, ""));
    }

    // -- TouchMappingDecision ----------------------------------------------

    private static TouchMapSnapshot Snapshot(
        List<TouchMapDisplayInfo> displays, List<TouchMapDigitizerInfo> digitizers) =>
        new() { Displays = displays, Digitizers = digitizers };

    [Fact]
    public void Decide_returns_NoPanel_when_no_catalog_display_is_present()
    {
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "d1", MonitorInterfacePath = OtherMonitorPath } },
            new List<TouchMapDigitizerInfo>());

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NoPanel, outcome);
        Assert.Empty(plans);
    }

    [Fact]
    public void Decide_returns_NoDigitizer_when_the_panel_display_has_no_matching_digitizer()
    {
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>());

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NoDigitizer, outcome);
        Assert.Empty(plans);
    }

    [Fact]
    public void Decide_ignores_a_digitizer_outside_the_catalog()
    {
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = ThirdPartyDigitizerPath, AssociatedDisplayId = "y70-1" },
            });

        var (outcome, _) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NoDigitizer, outcome);
    }

    [Fact]
    public void Decide_returns_AlreadyCorrect_when_the_association_matches()
    {
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = Y70DigitizerPath, AssociatedDisplayId = "y70-1" },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.AlreadyCorrect, outcome);
        Assert.Empty(plans);
    }

    [Fact]
    public void Decide_returns_NeedsRepair_when_associated_to_the_wrong_display()
    {
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = Y70DigitizerPath, AssociatedDisplayId = "primary-monitor" },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        var plan = Assert.Single(plans);
        Assert.Equal(Y70DigitizerPath, plan.DigitizerInterfacePath);
        Assert.Equal("y70-1", plan.PanelDisplayId);
        Assert.Equal(Y70MonitorPath, plan.PanelMonitorInterfacePath);
    }

    [Fact]
    public void Decide_returns_NeedsRepair_when_the_digitizer_has_no_association_at_all()
    {
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = Y70DigitizerPath, AssociatedDisplayId = "" },
            });

        var (outcome, _) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
    }

    [Fact]
    public void Decide_evaluates_every_matching_digitizer_independently()
    {
        const string secondCollectionPath =
            @"\\?\HID#VID_27C0&PID_0859&MI_00&Col02#a&2d89150c&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = Y70DigitizerPath, AssociatedDisplayId = "y70-1" },
                new() { InterfacePath = secondCollectionPath, AssociatedDisplayId = "primary-monitor" },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        var plan = Assert.Single(plans);
        Assert.Equal(secondCollectionPath, plan.DigitizerInterfacePath);
    }

    [Fact]
    public void Decide_repairs_every_mismatched_digitizer_when_none_are_already_correct()
    {
        const string secondCollectionPath =
            @"\\?\HID#VID_27C0&PID_0859&MI_00&Col02#a&2d89150c&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = Y70DigitizerPath, AssociatedDisplayId = "primary-monitor" },
                new() { InterfacePath = secondCollectionPath, AssociatedDisplayId = "primary-monitor" },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        Assert.Equal(2, plans.Count);
        Assert.Contains(plans, p => p.DigitizerInterfacePath == Y70DigitizerPath);
        Assert.Contains(plans, p => p.DigitizerInterfacePath == secondCollectionPath);
    }

    // -- Xeneon Edge companion-hub disambiguation ---------------------------
    //
    // The Edge's touch digitizer is descriptor-identical to the Y70's: same
    // VID_27C0&PID_0859, same BusReportedDeviceDesc/productString, no
    // ContainerId difference. Ground truth captured live on the Y70 box:
    // both digitizers reported the same (Y70's) HMONITOR, so the naive fix
    // (a bare VID/PID catalog row for the Edge) would drag the Y70's own
    // digitizer onto the Edge and vice versa. CompanionUsbIds/CompanionHardwareIds
    // disambiguate via what else shares the digitizer's internal USB hub.

    private const string XeneonEdgeMonitorPath =
        @"\\?\DISPLAY#CRXED00#5&1a2b3c4d&0&UID1#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
    private const string XeneonEdgeDigitizerPath =
        @"\\?\HID#VID_27C0&PID_0859&MI_00&Col01#8&7d3660c&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    private const string XeneonEdgeCompanionHardwareId = @"USB\VID_1B1C&PID_1D0D\002125375656";

    [Fact]
    public void MatchDisplay_finds_xeneon_edge_by_edid_fragment()
    {
        var entry = TouchPanelCatalog.MatchDisplay(XeneonEdgeMonitorPath);

        Assert.NotNull(entry);
        Assert.Equal(KnownPanelDisplays.XeneonEdgeFamily, entry!.Family);
        Assert.True(entry.IsCompanionScoped);
    }

    [Fact]
    public void MatchesDigitizer_requires_the_companion_sibling_for_a_companion_scoped_entry()
    {
        var entry = TouchPanelCatalog.MatchDisplay(XeneonEdgeMonitorPath)!;
        var withSibling = new TouchMapDigitizerInfo
        {
            InterfacePath = XeneonEdgeDigitizerPath,
            CompanionHardwareIds = { XeneonEdgeCompanionHardwareId },
        };
        var withoutSibling = new TouchMapDigitizerInfo { InterfacePath = XeneonEdgeDigitizerPath };

        Assert.True(TouchPanelCatalog.MatchesDigitizer(entry, withSibling));
        Assert.False(TouchPanelCatalog.MatchesDigitizer(entry, withoutSibling));
    }

    [Fact]
    public void Decide_binds_the_edge_digitizer_to_the_edge_display_given_its_companion_sibling()
    {
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "edge-1", MonitorInterfacePath = XeneonEdgeMonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new()
                {
                    InterfacePath = XeneonEdgeDigitizerPath,
                    AssociatedDisplayId = "primary-monitor",
                    CompanionHardwareIds = { XeneonEdgeCompanionHardwareId },
                },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        var plan = Assert.Single(plans);
        Assert.Equal(XeneonEdgeDigitizerPath, plan.DigitizerInterfacePath);
        Assert.Equal("edge-1", plan.PanelDisplayId);
        Assert.Equal(XeneonEdgeMonitorPath, plan.PanelMonitorInterfacePath);
        Assert.Equal(TouchMappingTier.Catalog, plan.Tier);
    }

    [Fact]
    public void Decide_never_plans_the_y70_digitizer_onto_the_edge_display()
    {
        // The Y70's digitizer carries no companion sibling (its hub has no
        // Corsair control endpoint), so it must never match the Edge's
        // companion-scoped catalog entry despite the identical VID/PID, even
        // when Windows misreports it as associated with the Edge's display.
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "edge-1", MonitorInterfacePath = XeneonEdgeMonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = Y70DigitizerPath, AssociatedDisplayId = "primary-monitor" },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NoDigitizer, outcome);
        Assert.Empty(plans);
    }

    [Fact]
    public void Decide_produces_exactly_one_plan_for_the_live_box_snapshot()
    {
        // Ground truth captured live on the Y70 box: GetPointerDevices
        // reported both digitizers associated with the Y70's HMONITOR. Only
        // the Edge's digitizer should move; the Y70's is already correct.
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo>
            {
                new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath },
                new() { Id = "edge-1", MonitorInterfacePath = XeneonEdgeMonitorPath },
            },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = Y70DigitizerPath, AssociatedDisplayId = "y70-1" },
                new()
                {
                    InterfacePath = XeneonEdgeDigitizerPath,
                    AssociatedDisplayId = "y70-1",
                    CompanionHardwareIds = { XeneonEdgeCompanionHardwareId },
                },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        var plan = Assert.Single(plans);
        Assert.Equal(XeneonEdgeDigitizerPath, plan.DigitizerInterfacePath);
        Assert.Equal("edge-1", plan.PanelDisplayId);
        Assert.Equal(XeneonEdgeMonitorPath, plan.PanelMonitorInterfacePath);
    }

    [Fact]
    public void Decide_on_a_y70_only_box_is_unaffected_by_the_xeneon_catalog_entry()
    {
        // Regression guard: a box with only a Y70 attached, no Edge display
        // and no companion hardware ids recorded, must produce the same plan
        // it did before the Xeneon Edge catalog entry existed.
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = Y70DigitizerPath, AssociatedDisplayId = "primary-monitor" },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        var plan = Assert.Single(plans);
        Assert.Equal(Y70DigitizerPath, plan.DigitizerInterfacePath);
        Assert.Equal("y70-1", plan.PanelDisplayId);
        Assert.Equal(Y70MonitorPath, plan.PanelMonitorInterfacePath);
        Assert.Equal(TouchMappingTier.Catalog, plan.Tier);
    }

    // -- Duplicate VID/PID digitizers (third-party monitor sharing the Y70ti ID) --

    private const string IlitekY70Path =
        @"\\?\HID#VID_222A&PID_0001&MI_00#a&11111111&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    private const string IlitekExternalPath =
        @"\\?\HID#VID_222A&PID_0001&MI_00#9&32ea340d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";

    private static TouchMapSnapshot DuplicateIlitek(string y70Display, string externalDisplay) =>
        Snapshot(
            new List<TouchMapDisplayInfo>
            {
                new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath },
                new() { Id = "ext-1", MonitorInterfacePath = OtherMonitorPath },
            },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = IlitekY70Path, AssociatedDisplayId = y70Display },
                new() { InterfacePath = IlitekExternalPath, AssociatedDisplayId = externalDisplay },
            });

    [Fact]
    public void Decide_does_not_steal_a_same_vid_pid_digitizer_when_one_is_already_on_the_panel()
    {
        var (outcome, plans) = TouchMappingDecision.Decide(DuplicateIlitek("y70-1", "ext-1"));

        Assert.Equal(TouchMappingOutcome.AlreadyCorrect, outcome);
        Assert.Empty(plans);
    }

    [Fact]
    public void Decide_does_not_auto_remap_when_same_vid_pid_digitizers_are_all_off_the_panel()
    {
        var (outcome, plans) = TouchMappingDecision.Decide(DuplicateIlitek("primary-monitor", "ext-1"));

        Assert.Equal(TouchMappingOutcome.Ambiguous, outcome);
        Assert.Empty(plans);
    }

    [Fact]
    public void Decide_still_heals_a_sibling_collection_of_the_digitizer_already_on_the_panel()
    {
        const string siblingCollection =
            @"\\?\HID#VID_222A&PID_0001&MI_00#a&11111111&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        var snapshot = DuplicateIlitek("y70-1", "ext-1");
        snapshot.Digitizers.Add(new TouchMapDigitizerInfo
        {
            InterfacePath = siblingCollection,
            AssociatedDisplayId = "primary-monitor",
        });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        var plan = Assert.Single(plans);
        Assert.Equal(siblingCollection, plan.DigitizerInterfacePath);
    }

    [Fact]
    public void Decide_still_repairs_a_single_mismapped_ilitek_digitizer()
    {
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = IlitekY70Path, AssociatedDisplayId = "primary-monitor" },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        var plan = Assert.Single(plans);
        Assert.Equal(IlitekY70Path, plan.DigitizerInterfacePath);
        Assert.Equal("y70-1", plan.PanelDisplayId);
    }

    private const string Guid = "{4d1e55b2-f16f-11cf-88cb-001111000030}";

    [Fact]
    public void Decide_treats_col01_and_col02_of_a_non_composite_device_as_one_device()
    {
        // No USB instance id (walk failed): the HID-path fallback must merge
        // the collections of one device. Single Y70, one collection on the
        // panel and one mis-mapped: the sibling is healed, nothing is ambiguous.
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = @"\\?\HID#VID_222A&PID_0001&Col01#7&2a3b4c5d&0&0000#" + Guid, AssociatedDisplayId = "y70-1" },
                new() { InterfacePath = @"\\?\HID#VID_222A&PID_0001&Col02#7&2a3b4c5d&0&0001#" + Guid, AssociatedDisplayId = "primary-monitor" },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        var plan = Assert.Single(plans);
        Assert.Contains("&Col02#", plan.DigitizerInterfacePath);
    }

    [Fact]
    public void Decide_with_no_collection_on_the_panel_repairs_a_single_non_composite_device()
    {
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new() { InterfacePath = @"\\?\HID#VID_222A&PID_0001&Col01#7&2a3b4c5d&0&0000#" + Guid, AssociatedDisplayId = "primary-monitor" },
                new() { InterfacePath = @"\\?\HID#VID_222A&PID_0001&Col02#7&2a3b4c5d&0&0001#" + Guid, AssociatedDisplayId = "primary-monitor" },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        Assert.Equal(2, plans.Count);
    }

    [Fact]
    public void Decide_keys_devices_by_usb_instance_id_when_the_walk_succeeds()
    {
        // Composite external monitor: its MI_00 and MI_01 HID children have
        // different parent hashes but one USB device. Y70ti is a separate one.
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo>
            {
                new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath },
                new() { Id = "ext-1", MonitorInterfacePath = OtherMonitorPath },
            },
            new List<TouchMapDigitizerInfo>
            {
                new()
                {
                    InterfacePath = @"\\?\HID#VID_222A&PID_0001#a&238c6783&0&0000#" + Guid,
                    UsbDeviceInstanceId = @"USB\VID_222A&PID_0001\a&238c6783&0&2",
                    AssociatedDisplayId = "y70-1",
                },
                new()
                {
                    InterfacePath = @"\\?\HID#VID_222A&PID_0001&MI_00#9&32ea340d&0&0000#" + Guid,
                    UsbDeviceInstanceId = @"USB\VID_222A&PID_0001\7&3529fcfe&0&3",
                    AssociatedDisplayId = "ext-1",
                },
                new()
                {
                    InterfacePath = @"\\?\HID#VID_222A&PID_0001&MI_01#9&1f2e3d4c&0&0000#" + Guid,
                    UsbDeviceInstanceId = @"USB\VID_222A&PID_0001\7&3529fcfe&0&3",
                    AssociatedDisplayId = "ext-1",
                },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.AlreadyCorrect, outcome);
        Assert.Empty(plans);
    }

    [Fact]
    public void Decide_two_usb_devices_neither_on_the_panel_is_ambiguous_by_parent_key()
    {
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new()
                {
                    InterfacePath = @"\\?\HID#VID_222A&PID_0001#a&238c6783&0&0000#" + Guid,
                    UsbDeviceInstanceId = @"USB\VID_222A&PID_0001\a&238c6783&0&2",
                    AssociatedDisplayId = "primary-monitor",
                },
                new()
                {
                    InterfacePath = @"\\?\HID#VID_222A&PID_0001&MI_00#9&32ea340d&0&0000#" + Guid,
                    UsbDeviceInstanceId = @"USB\VID_222A&PID_0001\7&3529fcfe&0&3",
                    AssociatedDisplayId = "ext-1",
                },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.Ambiguous, outcome);
        Assert.Empty(plans);
    }

    [Fact]
    public void Decide_uses_the_path_fallback_for_all_when_only_some_digitizers_have_a_usb_id()
    {
        // Collections of one device, one with a USB id and one whose walk
        // failed: mixed keys must not split the device into two.
        var snapshot = Snapshot(
            new List<TouchMapDisplayInfo> { new() { Id = "y70-1", MonitorInterfacePath = Y70MonitorPath } },
            new List<TouchMapDigitizerInfo>
            {
                new()
                {
                    InterfacePath = @"\\?\HID#VID_222A&PID_0001&Col01#7&2a3b4c5d&0&0000#" + Guid,
                    UsbDeviceInstanceId = @"USB\VID_222A&PID_0001\a&238c6783&0&2",
                    AssociatedDisplayId = "y70-1",
                },
                new()
                {
                    InterfacePath = @"\\?\HID#VID_222A&PID_0001&Col02#7&2a3b4c5d&0&0001#" + Guid,
                    AssociatedDisplayId = "primary-monitor",
                },
            });

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);

        Assert.Equal(TouchMappingOutcome.NeedsRepair, outcome);
        Assert.Single(plans);
    }
}
