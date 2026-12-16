using System.Text.Json.Nodes;
using Nexus.Service.Devices;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

[CollectionDefinition("DetectorMap", DisableParallelization = true)]
public class DetectorMapCollection;

/// <summary>
/// An OpenRGB detector is held off only while a Nexus native driver is enabled for the same
/// hardware; every other detector keeps OpenRGB's own default (enabled).
/// </summary>
[Collection("DetectorMap")]
public class OpenRgbNativeDetectorPolicyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("openrgb-native-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private JsonObject Map() => (JsonObject)((JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "OpenRGB.json")))!)["Detectors"]!["detectors"]!;

    private static bool IsOff(JsonObject map, string name) =>
        map[name] is JsonValue v && v.TryGetValue<bool>(out var b) && !b;

    private static readonly string[] AllClaimed = NativeDetectorClaims.All.SelectMany(c => c.Detectors).ToArray();

    private static List<string> Resolve(Func<string, bool> controlOn, bool macOS = false)
        => NativeDetectorClaims.ResolveDisabled(controlOn, macOS);

    [Fact]
    public void Control_off_holds_every_claimed_detector_off_on_every_os()
    {
        foreach (var macOS in new[] { false, true })
        {
            var held = Resolve(_ => false, macOS);
            foreach (var detector in AllClaimed)
            {
                Assert.Contains(detector, held);
            }
        }
    }

    [Fact]
    public void Control_on_with_a_native_driver_holds_the_detector_off()
    {
        var held = Resolve(_ => true);
        foreach (var detector in AllClaimed)
        {
            Assert.Contains(detector, held);
        }
    }

    [Fact]
    public void Only_the_handlers_that_are_on_matter_to_a_claim()
    {
        var held = Resolve(h => h == "keeb", macOS: true);
        Assert.Contains("HYTE Keeb TKL", held);
        Assert.Contains("Corsair iCUE Link System Hub", held);
    }

    [Theory]
    [InlineData("np50", "HYTE THICC Q60")]
    [InlineData("np50", "HYTE Nexus Portal NP50")]
    [InlineData("qseries", "HYTE THICC Q60")]
    [InlineData("qseries", "HYTE Nexus Portal NP50")]
    public void Hyte_nexus_detector_is_on_only_where_control_is_on_and_no_native_driver_exists(string handler, string detector)
    {
        Assert.Contains(detector, Resolve(h => h == handler, macOS: false));
        Assert.DoesNotContain(detector, Resolve(h => h == handler, macOS: true));
        Assert.Contains(detector, Resolve(_ => false, macOS: true));
    }

    [Theory]
    [InlineData("HYTE THICC Q60")]
    [InlineData("HYTE Nexus Portal NP50")]
    public void Every_current_hyte_detector_is_held_off_then_released_in_the_openrgb_config(string detector)
    {
        Assert.Contains(detector, OpenRgbProcessManager.BuildDisabledDetectors(macOS: false));

        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, Array.Empty<string>(), null, Resolve(h => h == "qseries", macOS: false));
        Assert.True(IsOff(Map(), detector));

        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, Array.Empty<string>(), null, Resolve(h => h == "qseries", macOS: true));
        Assert.False(Map().ContainsKey(detector));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_legacy_hyte_nexus_detector_is_never_held_but_a_stale_false_is_cleared(bool macOS)
    {
        Assert.DoesNotContain("HYTE Nexus", Resolve(_ => true, macOS));
        Assert.DoesNotContain("HYTE Nexus", Resolve(_ => false, macOS));
        Assert.DoesNotContain("HYTE Nexus", OpenRgbProcessManager.BuildDisabledDetectors(macOS));

        File.WriteAllText(Path.Combine(_dir, "OpenRGB.json"),
            """{"Detectors":{"detectors":{"HYTE Nexus":false,"Unrelated":false}}}""");
        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, Array.Empty<string>(), null, Resolve(h => h == "qseries", macOS));

        var map = Map();
        Assert.False(map.ContainsKey("HYTE Nexus"));
        Assert.True(IsOff(map, "Unrelated"));
    }

    [Fact]
    public void The_original_uni_hub_detector_is_never_claimed()
    {
        Assert.DoesNotContain("Lian Li Uni Hub", Resolve(_ => false));
        Assert.DoesNotContain("Lian Li Uni Hub", Resolve(_ => true));
    }

    [Fact]
    public void Lamp_array_detector_is_always_held_off()
    {
        Assert.Contains("HID LampArray Device", Resolve(_ => true));
        Assert.Contains("HID LampArray Device", Resolve(_ => false));
        Assert.Contains("HID LampArray Device", Resolve(_ => true, macOS: true));
        Assert.Contains("HID LampArray Device", OpenRgbProcessManager.BuildDisabledDetectors(macOS: false));
    }

    [Fact]
    public void Turning_a_native_driver_off_returns_its_detector_to_the_openrgb_default()
    {
        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, Array.Empty<string>(), null, new[] { "HYTE Keeb TKL" });
        Assert.True(IsOff(Map(), "HYTE Keeb TKL"));

        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, Array.Empty<string>(), null, Array.Empty<string>());
        Assert.False(Map().ContainsKey("HYTE Keeb TKL"));

        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, Array.Empty<string>(), null, new[] { "HYTE Keeb TKL" });
        Assert.True(IsOff(Map(), "HYTE Keeb TKL"));
    }

    [Fact]
    public void A_config_written_by_an_older_build_is_released_for_detectors_no_longer_held()
    {
        File.WriteAllText(Path.Combine(_dir, "OpenRGB.json"),
            """{"Detectors":{"detectors":{"Nollie 8CH":false,"Unrelated":false}}}""");

        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, Array.Empty<string>(), null, Array.Empty<string>());

        var map = Map();
        Assert.False(map.ContainsKey("Nollie 8CH"));
        Assert.True(IsOff(map, "Unrelated"));
    }

    [Fact]
    public void A_user_exclusion_keeps_its_detector_off_when_the_native_driver_is_off()
    {
        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, new[] { "Elgato Stream Deck MK.2" }, null, Array.Empty<string>());
        Assert.True(IsOff(Map(), "Elgato Stream Deck MK.2"));
    }

    [Fact]
    public void Unreadable_exclusions_leave_existing_overrides_alone()
    {
        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, Array.Empty<string>(), null, new[] { "HYTE Keeb TKL" });
        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, null, null, Array.Empty<string>());
        Assert.True(IsOff(Map(), "HYTE Keeb TKL"));
    }

    [Fact]
    public void Held_off_mouse_defaults_are_not_released_by_the_native_cleanup()
    {
        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, new[] { "Corsair Katar Pro" }, null, Array.Empty<string>());
        Assert.True(IsOff(Map(), "Corsair Katar Pro"));
    }

    [Fact]
    public void Process_manager_holds_amd_gpu_i2c_detectors_off_only_on_linux()
    {
        var held = new OpenRgbProcessManager("missing-exe").ResolveNativeDisabledDetectors();

        foreach (var name in OpenRgbAmdGpuI2cDetectors.Names)
        {
            Assert.Equal(OperatingSystem.IsLinux(), held.Contains(name));
        }
    }

    [Theory]
    [InlineData("ASUS ROG STRIX GeForce RTX 4090 Gaming OC")]
    [InlineData("Gigabyte GeForce RTX 3080 Gaming OC")]
    [InlineData("MSI GeForce RTX 3070 Gaming Trio")]
    public void Process_manager_never_holds_nvidia_gpu_i2c_detectors(string name)
    {
        var held = new OpenRgbProcessManager("missing-exe").ResolveNativeDisabledDetectors();

        Assert.DoesNotContain(name, held);
    }

    [Fact]
    public void Process_manager_holds_the_detector_off_with_control_on_or_off()
    {
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var proc = new OpenRgbProcessManager("missing-exe", store, gate);

        Assert.Contains("HYTE Keeb TKL", proc.ResolveNativeDisabledDetectors());
        gate.SetEnabled("keeb", false);
        Assert.Contains("HYTE Keeb TKL", proc.ResolveNativeDisabledDetectors());
    }

    [Fact]
    public void Without_a_gate_every_claimed_detector_stays_off()
    {
        var held = new OpenRgbProcessManager("missing-exe").ResolveNativeDisabledDetectors();
        foreach (var detector in AllClaimed)
        {
            Assert.Contains(detector, held);
        }
    }

    [Fact]
    public void A_locked_native_driver_keeps_its_detector_off_even_with_control_chosen_on_and_the_app_whitelisted()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Devices.NexusControlEnabled = new List<string> { "lianli", "corsair" };
            s.Ui.ConflictAutoKillExclusions = new List<string> { "lian-li-l-connect", "icue" };
        });
        var gate = new DeviceControlGate(store);
        var proc = new OpenRgbProcessManager("missing-exe", store, gate);
        Nexus.Service.Devices.DeviceControlPolicy.ExperimentalUnlocked = false;
        try
        {
            var held = proc.ResolveNativeDisabledDetectors();
            Assert.Contains("Corsair iCUE Link System Hub", held);
            Assert.Contains("Lian Li Uni Hub - SL V2", held);
        }
        finally
        {
            Nexus.Service.Devices.DeviceControlPolicy.ExperimentalUnlocked = true;
        }
    }

    [Fact]
    public void A_vendor_app_pause_does_not_move_the_detector_set()
    {
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var proc = new OpenRgbProcessManager("missing-exe", store, gate);
        gate.SetEnabled("corsair", true);
        var before = proc.ResolveNativeDisabledDetectors();

        gate.SetPausedByApp(new Dictionary<string, string> { ["corsair"] = "icue" });

        Assert.Equal(before, proc.ResolveNativeDisabledDetectors());
    }

    [Fact]
    public void Native_handlers_are_the_ones_that_can_move_a_detector()
    {
        Assert.True(NativeDetectorClaims.AffectsDetectors("streamdeck"));
        Assert.True(NativeDetectorClaims.AffectsDetectors("lianli3"));
        Assert.False(NativeDetectorClaims.AffectsDetectors("cnvs"));
    }

    private static RgbDevice Row(string name) => new() { Name = name, Serial = "S" };

    [Fact]
    public void A_row_is_claimed_only_when_its_detector_belongs_to_the_native_driver()
    {
        var map = new Dictionary<string, string>
        {
            ["Lian Li Uni Hub SL V2"] = "Lian Li Uni Hub - SL V2",
            ["Lian Li Uni Hub"] = "Lian Li Uni Hub",
        };

        Assert.True(NativeDetectorClaims.Owns(NativeDetectorClaims.LianLi, Row("Lian Li Uni Hub SL V2"), map));
        Assert.False(NativeDetectorClaims.Owns(NativeDetectorClaims.LianLi, Row("Lian Li Uni Hub"), map));
    }

    [Fact]
    public void A_row_the_detector_map_does_not_name_is_never_claimed()
    {
        Assert.False(NativeDetectorClaims.Owns(NativeDetectorClaims.Kraken, Row("NZXT Kraken X63"), new Dictionary<string, string>()));
    }

    [Fact]
    public void Another_kraken_detector_is_not_claimed_by_the_2024_elite_driver()
    {
        var map = new Dictionary<string, string> { ["NZXT Kraken X3"] = "NZXT Kraken X3" };
        Assert.False(NativeDetectorClaims.Owns(NativeDetectorClaims.Kraken, Row("NZXT Kraken X3"), map));
    }

    // OpenRGB detectors that share a PID with a natively driven Kraken (NZXTHue2ControllerDetect.cpp).
    // A null detector: OpenRGB has none for that PID.
    private static readonly Dictionary<int, string?> KrakenDetectors = new()
    {
        [0x3012] = "NZXT Kraken 2024 ELITE Series RGB",
        [0x2007] = "NZXT Kraken X3 Series",
        [0x2014] = "NZXT Kraken X3 Series RGB",
        [0x3008] = null,
    };

    public static TheoryData<int, string> ClaimedKrakenDetectors()
    {
        var data = new TheoryData<int, string>();
        foreach (var (pid, detector) in KrakenDetectors)
            if (detector != null) data.Add(pid, detector);
        return data;
    }

    [Fact]
    public void Every_natively_lit_kraken_is_listed_with_its_openrgb_detector()
    {
        foreach (var model in Nexus.Service.Peripherals.Nzxt.KrakenModel.All)
        {
            if (model.Lighting == Nexus.Service.Peripherals.Nzxt.KrakenLightingProtocol.None) continue;
            Assert.True(KrakenDetectors.ContainsKey(model.ProductId), $"0x{model.ProductId:X4} is lit natively but has no row here");
        }
    }

    /// <summary>Unlit models count too: their LCD stream shares the HID device an OpenRGB detector would open.</summary>
    [Fact]
    public void Every_openrgb_detector_on_a_native_kraken_pid_is_claimed()
    {
        var claimed = NativeDetectorClaims.All.Single(c => c.Key == NativeDetectorClaims.Kraken).Detectors;
        var resolved = Resolve(_ => true);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "openrgb-supported-devices.json")));
        var checkedRows = 0;
        foreach (var row in doc.RootElement.GetProperty("devices").EnumerateArray())
        {
            if (!string.Equals(row.GetProperty("vid").GetString(), "0x1E71", StringComparison.OrdinalIgnoreCase)) continue;
            var pid = Convert.ToInt32(row.GetProperty("pid").GetString(), 16);
            if (Nexus.Service.Peripherals.Nzxt.KrakenModel.Find(pid) is null) continue;
            var name = row.GetProperty("name").GetString()!;
            Assert.Contains(name, claimed);
            Assert.Contains(name, resolved);
            checkedRows++;
        }
        Assert.True(checkedRows > 0);
    }

    /// <summary>
    /// Every VID:PID-keyed OpenRGB detector in the bundled catalog whose VID:PID overlaps a natively
    /// driven Nexus device (except the original 0x0CF2:0x7750 Lian Li Uni Hub, which only OpenRGB
    /// drives) must be blocked at the OpenRGB.json detector level so OpenRGB skips it completely.
    /// </summary>
    [Fact]
    public void Every_openrgb_detector_overlapping_a_native_device_is_blocked_at_detector_level()
    {
        var nativeIds = Nexus.Service.Peripherals.AllSupportedDevices.All
            .Where(d => d.Source == "nexus" && d.VendorId.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && d.ProductId.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            .Select(d => (d.VendorId.ToUpperInvariant(), d.ProductId.ToUpperInvariant()))
            .ToHashSet();

        var disabledOn = Resolve(_ => true);
        var disabledOff = Resolve(_ => false);
        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, Array.Empty<string>(), null, disabledOn);
        var configMapOn = Map();
        OpenRgbProcessManager.EnsureDetectorOverrides(_dir, Array.Empty<string>(), null, disabledOff);
        var configMapOff = Map();

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "openrgb-supported-devices.json")));
        var checkedRows = 0;
        foreach (var row in doc.RootElement.GetProperty("devices").EnumerateArray())
        {
            var vid = row.GetProperty("vid").GetString();
            var pid = row.GetProperty("pid").GetString();
            if (string.IsNullOrEmpty(vid) || string.IsNullOrEmpty(pid)) continue;
            var key = (vid.ToUpperInvariant(), pid.ToUpperInvariant());
            if (!nativeIds.Contains(key)) continue;
            // Original Lian Li Uni Hub (0x0CF2:0x7750) is intentionally OpenRGB-only.
            if (key == ("0X0CF2", "0X7750")) continue;

            var name = row.GetProperty("name").GetString()!;
            Assert.Contains(name, AllClaimed);
            Assert.Contains(name, disabledOn);
            Assert.Contains(name, disabledOff);
            Assert.True(IsOff(configMapOn, name), $"Detector '{name}' ({vid}:{pid}) was not written as false in OpenRGB.json (control on)");
            Assert.True(IsOff(configMapOff, name), $"Detector '{name}' ({vid}:{pid}) was not written as false in OpenRGB.json (control off)");
            checkedRows++;
        }

        Assert.True(checkedRows >= 31, $"Expected at least 31 overlapping native detectors, checked {checkedRows}");
        Assert.True(IsOff(configMapOn, "NZXT Kraken 2024 Plus"));
        Assert.True(IsOff(configMapOff, "NZXT Kraken 2024 Plus"));
        Assert.True(IsOff(configMapOn, "Elgato Stream Deck MK.2"));
    }

    // Detectors whose RGB is intentionally left to OpenRGB (no native RGB driver; for NZXT RGB & Fan
    // Controller Nexus drives fan channels only and deliberately leaves lighting to OpenRGB).
    [Theory]
    [InlineData("NZXT Hue 2")]
    [InlineData("NZXT RGB & Fan Controller")]
    [InlineData("Nollie 8 Plus")]
    [InlineData("Akko 3068B Plus / PC75B Plus")]
    [InlineData("Akko 3068B Plus / Dukharo VN66 (Vendor)")]
    public void Upstream_non_native_detectors_are_not_blocked(string detector)
    {
        Assert.DoesNotContain(detector, Resolve(_ => true));
        Assert.DoesNotContain(detector, Resolve(_ => false));
    }

    [Theory]
    [MemberData(nameof(ClaimedKrakenDetectors))]
    public void A_listed_kraken_detector_is_claimed(int pid, string detector)
    {
        Assert.NotEqual(Nexus.Service.Peripherals.Nzxt.KrakenLightingProtocol.None, Nexus.Service.Peripherals.Nzxt.KrakenModel.Find(pid)!.Lighting);
        var map = new Dictionary<string, string> { ["Unit"] = detector };
        Assert.True(NativeDetectorClaims.Owns(NativeDetectorClaims.Kraken, Row("Unit"), map));
        Assert.Contains(detector, Resolve(_ => true));
    }

    [Fact]
    public void Detection_holds_through_a_long_silent_detector_only_after_a_seen_start()
    {
        var silent = TimeSpan.FromSeconds(20);
        Assert.True(RgbBridge.DetectionHolds(silent, startedSeen: true, connected: true));
        Assert.False(RgbBridge.DetectionHolds(silent, startedSeen: false, connected: true));
        Assert.False(RgbBridge.DetectionHolds(silent, startedSeen: true, connected: false));
        Assert.False(RgbBridge.DetectionHolds(TimeSpan.FromMinutes(5), startedSeen: true, connected: true));
        Assert.True(RgbBridge.DetectionHolds(TimeSpan.FromSeconds(1), startedSeen: false, connected: true));
    }

    private static RgbMode Mode(int index, string name, uint colorMode) => new() { Index = index, Name = name, ColorMode = colorMode };

    [Fact]
    public void Custom_mode_follows_upstream_name_priority_and_color_mode()
    {
        var d = new RgbDevice();
        d.Modes.Add(Mode(0, "Static", 1));
        d.Modes.Add(Mode(1, "Custom", 2));
        d.Modes.Add(Mode(2, "Direct", 1));
        Assert.Equal("Direct", d.FindCustomMode()!.Name);

        d.Modes.RemoveAt(2);
        Assert.Equal("Custom", d.FindCustomMode()!.Name);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(3u)]
    public void A_direct_mode_without_per_led_or_mode_specific_colors_is_skipped(uint colorMode)
    {
        var d = new RgbDevice();
        d.Modes.Add(Mode(0, "Direct", colorMode));
        d.Modes.Add(Mode(1, "Static", 2));
        Assert.Equal("Static", d.FindCustomMode()!.Name);
    }

    [Fact]
    public void No_custom_mode_yields_null()
    {
        var d = new RgbDevice();
        d.Modes.Add(Mode(0, "Rainbow", 3));
        Assert.Null(d.FindCustomMode());
    }

    private static RgbZone Zone(uint flags, uint min = 0, uint max = 34, int leds = 0) =>
        new() { Flags = flags, LedsMin = min, LedsMax = max, LedCount = leds };

    [Theory]
    [InlineData(1u << 1, true)]
    [InlineData(1u << 0, true)]
    [InlineData((1u << 1) | (1u << 12), false)]
    [InlineData(1u << 12, false)]
    [InlineData(0u, false)]
    public void Needs_size_mirrors_the_zone_initialization_rule(uint flags, bool needs)
    {
        Assert.Equal(needs, Zone(flags).NeedsSize);
    }

    [Fact]
    public void Needs_size_ignores_led_count_and_range()
    {
        Assert.True(Zone(1u << 1, min: 5, max: 5, leds: 12).NeedsSize);
    }

    [Fact]
    public void An_inverted_range_is_not_resizable()
    {
        Assert.False(Zone(1u << 1, min: 40, max: 34).IsResizable);
    }

    [Fact]
    public void A_remembered_detector_keeps_the_row_claimed_while_a_rescan_empties_the_map()
    {
        OpenRgbDetectorMap.OverrideForTests = null;
        OpenRgbDetectorMap.Remember(new Dictionary<string, string> { ["Held Kraken Unit"] = "NZXT Kraken 2024 ELITE Series RGB" });

        OpenRgbDetectorMap.EndHold();
        Assert.False(NativeDetectorClaims.Owns(NativeDetectorClaims.Kraken, Row("Held Kraken Unit")));

        OpenRgbDetectorMap.Remember(new Dictionary<string, string> { ["Held Kraken Unit"] = "NZXT Kraken 2024 ELITE Series RGB" });
        OpenRgbDetectorMap.BeginHold();
        try
        {
            Assert.True(NativeDetectorClaims.Owns(NativeDetectorClaims.Kraken, Row("Held Kraken Unit")));
            Assert.False(NativeDetectorClaims.Owns(NativeDetectorClaims.Kraken, Row("Never Mapped Unit")));
        }
        finally
        {
            OpenRgbDetectorMap.EndHold();
        }
    }

    [Fact]
    public void Resizes_wait_for_their_device_then_expire()
    {
        var now = DateTime.UtcNow.Ticks;
        var devices = new List<RgbDevice> { CommanderCore(3, "SERIAL-A") };
        var pending = new[]
        {
            new RgbBridge.PendingIdResize(devices[0].StableId, 1, 12, now),
            new RgbBridge.PendingIdResize("openrgb-s-SERIAL-B", 2, 12, now),
            new RgbBridge.PendingIdResize("openrgb-s-SERIAL-C", 2, 12, now - RgbBridge.PendingResizeLifetime.Ticks - 1),
        };
        var resolved = new List<(int physIdx, int zoneIdx, int newSize)>();
        var waiting = new List<RgbBridge.PendingIdResize>();
        var expired = new List<RgbBridge.PendingIdResize>();

        RgbBridge.PartitionPendingResizes(devices, pending, now, resolved, waiting, expired);

        Assert.Equal((3, 1, 12), Assert.Single(resolved));
        Assert.Equal("openrgb-s-SERIAL-B", Assert.Single(waiting).DeviceId);
        Assert.Equal("openrgb-s-SERIAL-C", Assert.Single(expired).DeviceId);
    }

    [Fact]
    public void Queued_resizes_for_one_zone_coalesce_to_the_newest()
    {
        var now = DateTime.UtcNow.Ticks;
        var devices = new List<RgbDevice> { CommanderCore(3, "SERIAL-A") };
        var id = devices[0].StableId;
        var pending = new[]
        {
            new RgbBridge.PendingIdResize(id, 1, 12, now),
            new RgbBridge.PendingIdResize(id, 1, 34, now + 5),
            new RgbBridge.PendingIdResize(id, 2, 8, now + 1),
        };
        var resolved = new List<(int physIdx, int zoneIdx, int newSize)>();

        RgbBridge.PartitionPendingResizes(devices, pending, now, resolved, new(), new());

        Assert.Equal(2, resolved.Count);
        Assert.Contains((3, 1, 34), resolved);
        Assert.Contains((3, 2, 8), resolved);
    }

    [Fact]
    public void Resizable_needs_the_flag_and_a_range()
    {
        Assert.True(Zone(1u << 1, 0, 34).IsResizable);
        Assert.False(Zone(1u << 1, 29, 29, 29).IsResizable);
        Assert.False(Zone(0, 0, 34).IsResizable);
    }

    private static RgbDevice CommanderCore(int address, string serial) => new()
    {
        Address = address,
        Name = "Corsair Commander Core",
        Serial = serial,
        Location = "HID: " + serial,
    };

    [Fact]
    public void Two_same_model_units_keep_distinct_ids_and_a_resize_finds_only_its_own_unit()
    {
        var a = CommanderCore(0, "SERIAL-A");
        var b = CommanderCore(1, "SERIAL-B");
        Assert.NotEqual(a.StableId, b.StableId);

        var list = new List<RgbDevice> { a, b };
        Assert.Equal(1, RgbBridge.AddressOfDevice(list, b.StableId));

        // A restart reorders and renumbers the daemon's list; the id still finds the same unit.
        var restarted = new List<RgbDevice> { CommanderCore(0, "SERIAL-B"), CommanderCore(1, "SERIAL-A") };
        Assert.Equal(0, RgbBridge.AddressOfDevice(restarted, b.StableId));
        Assert.Equal(-1, RgbBridge.AddressOfDevice(new List<RgbDevice> { CommanderCore(0, "SERIAL-A") }, b.StableId));
    }

    [Fact]
    public void A_resize_counts_as_applied_only_when_the_reread_shows_the_new_count()
    {
        var d = CommanderCore(3, "SERIAL-A");
        d.Zones.Add(new RgbZone { Name = "Fan 1", LedCount = 12 });
        var devices = new List<RgbDevice> { d };

        var took = new[] { new RgbBridge.ZoneResizeAttempt(3, 0, "Fan 1", 0, 12, "queued") };
        var missed = new[] { new RgbBridge.ZoneResizeAttempt(3, 0, "Fan 1", 0, 20, "queued") };

        Assert.True(RgbBridge.AnyResizeTook(took, devices));
        Assert.False(RgbBridge.AnyResizeTook(missed, devices));
        Assert.False(RgbBridge.AnyResizeTook(Array.Empty<RgbBridge.ZoneResizeAttempt>(), devices));
    }

    [Fact]
    public void A_stale_end_does_not_clear_a_newer_hold()
    {
        var observed = OpenRgbDetectorMap.HoldGeneration;
        OpenRgbDetectorMap.BeginHold();
        try
        {
            OpenRgbDetectorMap.EndHold(observed);
            Assert.True(OpenRgbDetectorMap.HoldActive);
            OpenRgbDetectorMap.EndHold(OpenRgbDetectorMap.HoldGeneration);
            Assert.False(OpenRgbDetectorMap.HoldActive);

            var second = OpenRgbDetectorMap.BeginHold();
            Assert.True(second > observed);
            Assert.True(OpenRgbDetectorMap.HoldActive);
        }
        finally
        {
            OpenRgbDetectorMap.EndHold();
        }
    }
}
