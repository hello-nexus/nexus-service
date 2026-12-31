using System;
using System.Collections.Generic;
using System.IO;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class OpenRgbGamepadDefaultsTests
{
    private static readonly string DualSenseKey = OpenRgbGamepadDefaults.KeyOf("Sony DualSense");

    private static HashSet<string> Present(params string[] detectors) => new(detectors, StringComparer.Ordinal);

    [Fact]
    public void Every_controller_detector_is_held_off_on_a_fresh_install()
    {
        var held = OpenRgbGamepadDefaults.HeldOffDetectors(new NexusSettings());

        Assert.Equal(new[] { "Corsair Dark Core RGB Pro (Wired)", "Corsair K70 Core SE RGB", "Corsair Katar Pro", "Corsair Katar Pro V2", "Corsair Katar Pro XT", "Corsair M55 RGB PRO", "Corsair M65 RGB Ultra Wired", "Corsair Scimitar PRO RGB", "GameSir Nova 2 Lite", "HyperX Pulsefire Haste", "MSI Mystic Light X870", "Sony DualSense", "Sony DualSense Edge", "Sony DualShock 4" }, held);
    }

    [Fact]
    public void An_allowed_detector_is_no_longer_held_off()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed.Add("Sony DualSense");

        Assert.DoesNotContain("Sony DualSense", OpenRgbGamepadDefaults.HeldOffDetectors(settings));
        Assert.False(OpenRgbGamepadDefaults.IsHeldOff(settings, 0x054C, 0x0CE6));
        Assert.True(OpenRgbGamepadDefaults.IsHeldOff(settings, 0x054C, 0x0DF2));
    }

    [Fact]
    public void Present_controller_gets_an_uncontrolled_excluded_card()
    {
        var settings = new NexusSettings();

        Assert.True(OpenRgbGamepadDefaults.PresenceChanges(settings, Present("Sony DualSense")));
        Assert.True(OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Sony DualSense")));

        var snap = settings.Devices.OpenRgbDetectorExclusions[DualSenseKey];
        Assert.Equal("Sony DualSense", snap.DetectorName);
        Assert.Equal(10u, snap.Type);
        Assert.Contains(DualSenseKey, settings.Devices.UncontrolledLightingDevices);
        Assert.False(OpenRgbGamepadDefaults.PresenceChanges(settings, Present("Sony DualSense")));
    }

    [Fact]
    public void Unplugged_controller_card_is_dropped()
    {
        var settings = new NexusSettings();
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Sony DualSense"));

        Assert.True(OpenRgbGamepadDefaults.ApplyPresence(settings, Present()));

        Assert.Empty(settings.Devices.OpenRgbDetectorExclusions);
        Assert.Empty(settings.Devices.UncontrolledLightingDevices);
    }

    [Fact]
    public void Allowed_controller_gets_no_card()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed.Add("Sony DualSense");

        Assert.False(OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Sony DualSense")));
        Assert.Empty(settings.Devices.OpenRgbDetectorExclusions);
    }

    [Fact]
    public void Turning_the_card_on_allows_the_detector_and_lifts_the_exclusion()
    {
        var settings = new NexusSettings();
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Sony DualSense"));
        // What the /controlled route does on a click.
        OpenRgbGamepadDefaults.AllowFor(settings, DualSenseKey);
        settings.Devices.UncontrolledLightingDevices.Remove(DualSenseKey);

        OpenRgbDetectorExclusions.Apply(settings, OpenRgbDetectorExclusions.Compute(Array.Empty<RgbDevice>(), settings));

        Assert.Empty(settings.Devices.OpenRgbDetectorExclusions);
        Assert.Equal(new[] { "Sony DualSense" }, settings.Devices.OpenRgbGamepadDetectorsAllowed);
        Assert.False(OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Sony DualSense")));
    }

    [Fact]
    public void Preset_switch_dropping_the_key_never_allows_the_detector()
    {
        var settings = new NexusSettings();
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Sony DualSense"));
        // A layout preset replaces the uncontrolled list wholesale.
        settings.Devices.UncontrolledLightingDevices = new List<string>();

        var delta = OpenRgbDetectorExclusions.Compute(Array.Empty<RgbDevice>(), settings);

        Assert.True(delta.IsEmpty);
        Assert.Empty(settings.Devices.OpenRgbGamepadDetectorsAllowed);
        Assert.True(OpenRgbGamepadDefaults.PresenceChanges(settings, Present("Sony DualSense")));
        Assert.True(OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Sony DualSense")));
        Assert.Contains(DualSenseKey, settings.Devices.UncontrolledLightingDevices);
    }

    [Fact]
    public void Earlier_user_exclusion_keeps_its_own_card_and_allows_on_turn_on()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbDetectorExclusions["openrgb-s-DS5"] = new OpenRgbDetectorExclusion { DetectorName = "Sony DualSense", Type = 10, LedCount = 1 };
        settings.Devices.UncontrolledLightingDevices.Add("openrgb-s-DS5");

        Assert.False(OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Sony DualSense")));
        OpenRgbGamepadDefaults.AllowFor(settings, "openrgb-s-DS5");

        Assert.Equal(new[] { "Sony DualSense" }, settings.Devices.OpenRgbGamepadDetectorsAllowed);
    }

    [Fact]
    public void Turning_on_another_device_allows_no_controller()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbDetectorExclusions["openrgb-s-K70A"] = new OpenRgbDetectorExclusion { DetectorName = "Corsair K70 RGB" };

        OpenRgbGamepadDefaults.AllowFor(settings, "openrgb-s-K70A");

        Assert.Empty(settings.Devices.OpenRgbGamepadDetectorsAllowed);
    }

    [Fact]
    public void Card_renders_as_an_off_gamepad()
    {
        var settings = new NexusSettings();
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Sony DualSense"));

        var card = Assert.Single(OpenRgbZoneSupport.BuildCards(Array.Empty<RgbDevice>(), settings, isInit: false).Devices);

        Assert.Equal(DualSenseKey, card.Id);
        Assert.Equal("Sony DualSense", card.Name);
        Assert.Equal("gamepad", card.Type);
    }

    [Fact]
    public void Held_off_arrival_parses_from_a_usb_key()
    {
        Assert.True(UsbTopologyFilter.TryParseVidPid("054C:0CE6:serial", out var vid, out var pid));
        Assert.True(OpenRgbGamepadDefaults.IsHeldOff(new NexusSettings(), vid, pid));
    }

    [Theory]
    [InlineData("Corsair Dark Core RGB Pro (Wired)", 0x1B80)]
    [InlineData("Corsair Katar Pro", 0x1B93)]
    [InlineData("Corsair Katar Pro V2", 0x1BBA)]
    [InlineData("Corsair Katar Pro XT", 0x1BAC)]
    [InlineData("Corsair M55 RGB PRO", 0x1B70)]
    [InlineData("Corsair M65 RGB Ultra Wired", 0x1B9E)]
    [InlineData("Corsair Scimitar PRO RGB", 0x1B3E)]
    public void Mouse_is_held_off_for_a_settings_file_that_never_opted_in(string detector, int pid)
    {
        var settings = new NexusSettings();

        Assert.Contains(detector, OpenRgbGamepadDefaults.HeldOffDetectors(settings));
        Assert.True(OpenRgbGamepadDefaults.IsHeldOff(settings, 0x1B1C, pid));
    }

    [Fact]
    public void Katar_card_renders_as_an_off_mouse_and_opt_in_survives_a_reload()
    {
        var settings = new NexusSettings();
        var key = OpenRgbGamepadDefaults.KeyOf("Corsair Katar Pro XT");
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Corsair Katar Pro XT"));

        var card = Assert.Single(OpenRgbZoneSupport.BuildCards(Array.Empty<RgbDevice>(), settings, isInit: false).Devices);
        Assert.Equal("mouse", card.Type);
        Assert.Contains(key, settings.Devices.UncontrolledLightingDevices);

        OpenRgbGamepadDefaults.AllowFor(settings, key);
        Assert.DoesNotContain("Corsair Katar Pro XT", OpenRgbGamepadDefaults.HeldOffDetectors(settings));
        Assert.False(OpenRgbGamepadDefaults.IsHeldOff(settings, 0x1B1C, 0x1BAC));
        Assert.False(OpenRgbGamepadDefaults.ApplyPresence(settings, Present("Corsair Katar Pro XT")));
    }

    [Theory]
    [InlineData(0x0951, 0x1727)]
    [InlineData(0x03F0, 0x0F8F)]
    public void Haste_is_held_off_under_either_vid_pid(int vid, int pid)
    {
        Assert.True(OpenRgbGamepadDefaults.IsHeldOff(new NexusSettings(), vid, pid));
    }

    [Theory]
    [InlineData("Corsair Dark Core RGB Pro (Wired)")]
    [InlineData("Corsair M55 RGB PRO")]
    [InlineData("Corsair M65 RGB Ultra Wired")]
    [InlineData("Corsair Scimitar PRO RGB")]
    [InlineData("HyperX Pulsefire Haste")]
    public void Held_off_mouse_card_is_an_uncontrolled_mouse(string detector)
    {
        var settings = new NexusSettings();
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present(detector));

        var card = Assert.Single(OpenRgbZoneSupport.BuildCards(Array.Empty<RgbDevice>(), settings, isInit: false).Devices);
        Assert.Equal("mouse", card.Type);
        Assert.Contains(OpenRgbGamepadDefaults.KeyOf(detector), settings.Devices.UncontrolledLightingDevices);
    }

    [Fact]
    public void Dark_core_pro_on_an_existing_install_shows_a_card_and_turning_it_on_allows_the_detector()
    {
        // An install past the KeepMiceOn migration already lists the older mice as allowed; the new detector is not in that list.
        var settings = new NexusSettings { SchemaVersion = NexusSettings.CurrentSchemaVersion };
        settings.Devices.OpenRgbGamepadDetectorsAllowed = new List<string> { "Corsair Katar Pro", "Corsair M55 RGB PRO" };
        const string detector = "Corsair Dark Core RGB Pro (Wired)";
        var key = OpenRgbGamepadDefaults.KeyOf(detector);

        Assert.True(OpenRgbGamepadDefaults.IsHeldOff(settings, 0x1B1C, 0x1B80));
        Assert.True(OpenRgbGamepadDefaults.ApplyPresence(settings, Present(detector)));
        Assert.True(settings.Devices.OpenRgbDetectorExclusions.ContainsKey(key));

        OpenRgbGamepadDefaults.AllowFor(settings, key);

        Assert.False(OpenRgbGamepadDefaults.IsHeldOff(settings, 0x1B1C, 0x1B80));
        Assert.DoesNotContain(detector, OpenRgbGamepadDefaults.HeldOffDetectors(settings));
        Assert.Contains("Corsair Katar Pro", settings.Devices.OpenRgbGamepadDetectorsAllowed);
    }

    private const string K70Se = "Corsair K70 Core SE RGB";
    private static readonly string K70SeKey = OpenRgbGamepadDefaults.KeyOf(K70Se);

    [Fact]
    public void K70_core_se_is_the_only_keyboard_held_off()
    {
        var keyboards = OpenRgbGamepadDefaults.Entries.Where(e => e.Type == 5).ToList();

        var only = Assert.Single(keyboards);
        Assert.Equal((K70Se, 0x1B1C, 0x2B09), (only.Detector, only.VendorId, only.ProductId));
    }

    [Theory]
    [InlineData("Corsair K70 Core RGB", 0x1BFD)]
    [InlineData("Corsair K70 Core RGB TKL", 0x2B01)]
    public void Other_k70_core_keyboards_keep_their_default(string detector, int pid)
    {
        var settings = new NexusSettings();

        Assert.DoesNotContain(detector, OpenRgbGamepadDefaults.HeldOffDetectors(settings));
        Assert.False(OpenRgbGamepadDefaults.IsHeldOff(settings, 0x1B1C, pid));
        Assert.False(OpenRgbGamepadDefaults.ApplyPresence(settings, Present(detector)));
        Assert.Empty(settings.Devices.UncontrolledLightingDevices);
    }

    [Fact]
    public void K70_core_se_is_held_off_on_an_existing_install_and_the_mouse_opt_in_never_allows_it()
    {
        var settings = new NexusSettings { SchemaVersion = 21 };
        OpenRgbGamepadDefaults.KeepMiceOn(settings);

        Assert.True(OpenRgbGamepadDefaults.IsHeldOff(settings, 0x1B1C, 0x2B09));
        Assert.True(OpenRgbGamepadDefaults.ApplyPresence(settings, Present(K70Se)));

        var card = Assert.Single(OpenRgbZoneSupport.BuildCards(Array.Empty<RgbDevice>(), settings, isInit: false).Devices);
        Assert.Equal("keyboard", card.Type);
        Assert.Equal(K70Se, card.Name);
        Assert.True(card.LightingStopsVolumeDial);
        Assert.Contains(K70SeKey, settings.Devices.UncontrolledLightingDevices);
    }

    [Fact]
    public void K70_core_se_choice_survives_a_reload_and_a_replug_in_both_directions()
    {
        var settings = new NexusSettings();
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present(K70Se));

        // On, from the held-off card.
        OpenRgbGamepadDefaults.AllowFor(settings, K70SeKey);
        settings.Devices.UncontrolledLightingDevices = new List<string>();
        OpenRgbDetectorExclusions.Apply(settings, OpenRgbDetectorExclusions.Compute(Array.Empty<RgbDevice>(), settings));
        settings = Reload(settings);
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present());
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present(K70Se));
        Assert.Empty(settings.Devices.OpenRgbDetectorExclusions);
        Assert.Empty(settings.Devices.UncontrolledLightingDevices);

        // Off again, from the live card.
        var live = new RgbDevice { Index = 0, Name = K70Se, Vendor = "Corsair", Type = 5, Serial = "K70A", Location = "HID: k70", LedCount = 105 };
        settings.Devices.UncontrolledLightingDevices = new List<string> { live.StableId };
        OpenRgbDetectorExclusions.Apply(settings, OpenRgbDetectorExclusions.Compute(new[] { live }, settings));
        settings = Reload(settings);
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present());
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present(K70Se));
        var exclusion = Assert.Single(settings.Devices.OpenRgbDetectorExclusions);
        Assert.Equal((live.StableId, K70Se), (exclusion.Key, exclusion.Value.DetectorName));
        Assert.Contains(live.StableId, settings.Devices.UncontrolledLightingDevices);
        Assert.True(Assert.Single(OpenRgbZoneSupport.BuildCards(Array.Empty<RgbDevice>(), settings, isInit: false).Devices).LightingStopsVolumeDial);
    }

    private static RgbDevice LiveKeyboard(string name) =>
        new() { Index = 0, Name = name, Vendor = "Corsair", Type = 5, Serial = "K70A", Location = "HID: k70", LedCount = 105 };

    private static void Reconcile(NexusSettings s, params RgbDevice[] live) =>
        OpenRgbDetectorExclusions.Apply(s, OpenRgbDetectorExclusions.Compute(live, s));

    [Fact]
    public void K70_core_se_turned_off_stays_off_through_a_preset_switch_until_its_card_is_turned_on()
    {
        var live = LiveKeyboard(K70Se);
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed = new List<string> { K70Se, "Corsair Katar Pro" };

        settings.Devices.UncontrolledLightingDevices = new List<string> { live.StableId };
        OpenRgbGamepadDefaults.HoldOffAgain(settings, new[] { live }, live.StableId);
        Reconcile(settings, live);
        Assert.Equal(new[] { "Corsair Katar Pro" }, settings.Devices.OpenRgbGamepadDetectorsAllowed);

        // A preset saved while the keyboard was on drops its id from the uncontrolled list.
        settings.Devices.UncontrolledLightingDevices = new List<string>();
        Reconcile(settings);
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present(K70Se));
        Assert.Contains(K70Se, OpenRgbGamepadDefaults.HeldOffDetectors(settings));
        var card = Assert.Single(OpenRgbZoneSupport.BuildCards(Array.Empty<RgbDevice>(), settings, isInit: false).Devices);
        Assert.Contains(card.Id, settings.Devices.UncontrolledLightingDevices);
        Assert.True(OpenRgbDetectorExclusions.Compute(Array.Empty<RgbDevice>(), settings).IsEmpty);

        // Back to the preset saved while it was off, then one click turns it on and it stays on once detected.
        settings.Devices.UncontrolledLightingDevices = new List<string> { live.StableId };
        Reconcile(settings);
        OpenRgbGamepadDefaults.AllowFor(settings, card.Id);
        settings.Devices.UncontrolledLightingDevices.Remove(card.Id);
        Reconcile(settings);
        Reconcile(settings, live);
        Assert.DoesNotContain(K70Se, OpenRgbGamepadDefaults.HeldOffDetectors(settings));
        Assert.Empty(settings.Devices.OpenRgbDetectorExclusions);
        Assert.Empty(settings.Devices.UncontrolledLightingDevices);
    }

    [Fact]
    public void K70_core_se_turned_off_and_on_before_the_redetect_stays_on()
    {
        var live = LiveKeyboard(K70Se);
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed = new List<string> { K70Se };

        settings.Devices.UncontrolledLightingDevices = new List<string> { live.StableId };
        OpenRgbGamepadDefaults.HoldOffAgain(settings, new[] { live }, live.StableId);
        settings.Devices.UncontrolledLightingDevices = new List<string>();
        OpenRgbGamepadDefaults.AllowLive(settings, new[] { live }, live.StableId);
        Reconcile(settings, live);

        Assert.Equal(new[] { K70Se }, settings.Devices.OpenRgbGamepadDetectorsAllowed);
        Assert.Empty(settings.Devices.OpenRgbDetectorExclusions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void K70_core_se_turned_back_on_leaves_no_held_off_card_behind(bool reconciledBeforeOn)
    {
        var live = LiveKeyboard(K70Se);
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed = new List<string> { K70Se };
        settings.Devices.UncontrolledLightingDevices = new List<string> { live.StableId };
        OpenRgbGamepadDefaults.HoldOffAgain(settings, new[] { live }, live.StableId);
        OpenRgbGamepadDefaults.ApplyPresence(settings, Present(K70Se));
        Assert.Contains(K70SeKey, settings.Devices.OpenRgbDetectorExclusions.Keys);
        if (reconciledBeforeOn)
        {
            Reconcile(settings, live);
            OpenRgbGamepadDefaults.AllowFor(settings, live.StableId);
        }

        OpenRgbGamepadDefaults.AllowLive(settings, new[] { live }, live.StableId);
        settings.Devices.UncontrolledLightingDevices = settings.Devices.UncontrolledLightingDevices.Where(id => id != live.StableId).ToList();
        Reconcile(settings, live);
        Reconcile(settings, live);

        Assert.Empty(settings.Devices.OpenRgbDetectorExclusions);
        Assert.Empty(settings.Devices.UncontrolledLightingDevices);
        Assert.DoesNotContain(K70Se, OpenRgbGamepadDefaults.HeldOffDetectors(settings));
    }

    [Fact]
    public void Turning_off_one_of_two_k70_core_se_keyboards_leaves_the_other_on()
    {
        var first = LiveKeyboard(K70Se);
        var second = new RgbDevice { Index = 1, Name = K70Se, Vendor = "Corsair", Type = 5, Serial = "K70B", Location = "HID: k70b", LedCount = 105 };
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed = new List<string> { K70Se };
        settings.Devices.UncontrolledLightingDevices = new List<string> { first.StableId };

        OpenRgbGamepadDefaults.HoldOffAgain(settings, new[] { first, second }, first.StableId);
        Assert.Contains(K70Se, settings.Devices.OpenRgbGamepadDetectorsAllowed);

        settings.Devices.UncontrolledLightingDevices.Add(second.StableId);
        OpenRgbGamepadDefaults.HoldOffAgain(settings, new[] { second }, second.StableId);
        Assert.DoesNotContain(K70Se, settings.Devices.OpenRgbGamepadDetectorsAllowed);
    }

    [Fact]
    public void Turning_on_another_live_device_allows_no_detector()
    {
        var mouse = new RgbDevice { Index = 1, Name = "Corsair Katar Pro", Vendor = "Corsair", Type = 6, Serial = "M1", Location = "HID: m1", LedCount = 1 };
        var settings = new NexusSettings();

        OpenRgbGamepadDefaults.AllowLive(settings, new[] { LiveKeyboard(K70Se), mouse }, mouse.StableId);

        Assert.Empty(settings.Devices.OpenRgbGamepadDetectorsAllowed);
    }

    [Fact]
    public void K70_core_se_turned_off_turns_on_again_from_the_card_it_left()
    {
        var live = LiveKeyboard(K70Se);
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed = new List<string> { K70Se };
        settings.Devices.UncontrolledLightingDevices = new List<string> { live.StableId };
        OpenRgbGamepadDefaults.HoldOffAgain(settings, new[] { live }, live.StableId);
        Reconcile(settings, live);

        OpenRgbGamepadDefaults.AllowFor(settings, live.StableId);
        settings.Devices.UncontrolledLightingDevices = new List<string>();
        Reconcile(settings);

        Assert.Empty(settings.Devices.OpenRgbDetectorExclusions);
        Assert.DoesNotContain(K70Se, OpenRgbGamepadDefaults.HeldOffDetectors(settings));
    }

    [Fact]
    public void Turning_off_another_device_never_holds_a_detector_off_again()
    {
        var keyboard = LiveKeyboard(K70Se);
        var mouse = new RgbDevice { Index = 1, Name = "Corsair Katar Pro", Vendor = "Corsair", Type = 6, Serial = "M1", Location = "HID: m1", LedCount = 1 };
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed = new List<string> { K70Se, "Corsair Katar Pro" };
        settings.Devices.UncontrolledLightingDevices = new List<string> { mouse.StableId };

        OpenRgbGamepadDefaults.HoldOffAgain(settings, new[] { keyboard, mouse }, mouse.StableId);
        OpenRgbGamepadDefaults.HoldOffAgain(settings, new[] { keyboard, mouse }, keyboard.StableId);

        Assert.Equal(new[] { K70Se, "Corsair Katar Pro" }, settings.Devices.OpenRgbGamepadDetectorsAllowed);
    }

    [Fact]
    public void Volume_dial_flag_is_on_the_live_k70_core_se_card_only()
    {
        RgbDevice Keyboard(int index, string name) => new() { Index = index, Name = name, Vendor = "Corsair", Type = 5, Serial = $"S{index}", Location = $"HID: {index}", LedCount = 105 };
        var devices = new[] { Keyboard(0, K70Se), Keyboard(1, "Corsair K70 Core RGB"), Keyboard(2, "Corsair K70 Core RGB TKL") };

        var cards = OpenRgbZoneSupport.BuildCards(devices, new NexusSettings(), isInit: false).Devices;

        Assert.Equal(3, cards.Count);
        Assert.Equal(K70Se, Assert.Single(cards, c => c.LightingStopsVolumeDial).Name);
    }

    private static NexusSettings Reload(NexusSettings s)
    {
        var typeInfo = Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings;
        return System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(s, typeInfo), typeInfo)!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task K70_core_se_turns_on_only_for_a_client_that_showed_its_volume_dial_notice(bool noticeShown)
    {
        using var factory = new Nexus.Service.Tests.Integration.NexusAppFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Nexus.Service.Auth.TokenService>(factory.Services).Token);
        var store = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<IConfigStore>(factory.Services);
        store.Update(s => OpenRgbGamepadDefaults.ApplyPresence(s, Present(K70Se, "Sony DualSense")));
        var cards = OpenRgbZoneSupport.BuildCards(Array.Empty<RgbDevice>(), store.Load(), isInit: false).Devices;

        var response = await Send(client, cards.Single(c => c.Name == K70Se).Id, noticeShown ? ",\"volumeDialNoticeShown\":true" : "");

        Assert.Equal(noticeShown, response.IsSuccessStatusCode);
        Assert.Equal(!noticeShown, OpenRgbGamepadDefaults.IsHeldOff(store.Load(), 0x1B1C, 0x2B09));

        // Every other held-off device still turns on from any client.
        Assert.True((await Send(client, cards.Single(c => c.Name != K70Se).Id, "")).IsSuccessStatusCode);
        Assert.DoesNotContain("Sony DualSense", OpenRgbGamepadDefaults.HeldOffDetectors(store.Load()));

        // Turning it off never needs the notice.
        Assert.True((await Send(client, cards.Single(c => c.Name == K70Se).Id, "", on: false)).IsSuccessStatusCode);
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, string id, string extra, bool on = true)
    {
        using var body = new StringContent($$"""{"id":"{{id}}","controlled":{{(on ? "true" : "false")}}{{extra}}}""", System.Text.Encoding.UTF8, "application/json");
        return await client.PostAsync("/devices/lighting-devices/controlled", body);
    }

    [Fact]
    public void K70_core_se_turned_off_from_its_live_card_needs_the_notice_again()
    {
        var live = LiveKeyboard(K70Se);
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed = new List<string> { K70Se };
        Assert.False(OpenRgbGamepadDefaults.IsHeldOffKeyboardCard(settings, new[] { live }, live.StableId));

        settings.Devices.UncontrolledLightingDevices = new List<string> { live.StableId };
        OpenRgbGamepadDefaults.HoldOffAgain(settings, new[] { live }, live.StableId);

        Assert.True(OpenRgbGamepadDefaults.IsHeldOffKeyboardCard(settings, new[] { live }, live.StableId));
        Assert.False(OpenRgbGamepadDefaults.IsHeldOffKeyboardCard(settings, new[] { live }, "openrgb-other"));
    }

    [Fact]
    public void Msi761_usage_disambiguation_never_matches_185_byte_boards()
    {
        var settings = new NexusSettings();

        // USB topology (VID/PID only, no HID usage) must never suppress 0DB0:0076 arrivals for 185-byte boards.
        Assert.False(OpenRgbGamepadDefaults.IsHeldOff(settings, 0x0DB0, 0x0076));

        var msiEntry = Assert.Single(OpenRgbGamepadDefaults.Entries, e => e.Detector == OpenRgbGamepadDefaults.Msi761Detector);
        Assert.True(OpenRgbGamepadDefaults.MatchesHid(msiEntry, new HidDeviceInfo { VendorId = 0x0DB0, ProductId = 0x0076, UsagePage = 0xFF00, Usage = 0x01 }));
        Assert.False(OpenRgbGamepadDefaults.MatchesHid(msiEntry, new HidDeviceInfo { VendorId = 0x0DB0, ProductId = 0x0076, UsagePage = 0x0001, Usage = 0x00 }));
    }

    [Fact]
    public void KeepMsi761On_opts_existing_install_in_and_preserves_existing_exclusions()
    {
        var upgrading = new NexusSettings();
        OpenRgbGamepadDefaults.KeepMsi761On(upgrading);
        Assert.Contains(OpenRgbGamepadDefaults.Msi761Detector, upgrading.Devices.OpenRgbGamepadDetectorsAllowed);
        Assert.DoesNotContain(OpenRgbGamepadDefaults.Msi761Detector, OpenRgbGamepadDefaults.HeldOffDetectors(upgrading));

        var alreadyExcluded = new NexusSettings();
        alreadyExcluded.Devices.OpenRgbDetectorExclusions["openrgb-s-MSI761"] = new OpenRgbDetectorExclusion
        {
            DetectorName = OpenRgbGamepadDefaults.Msi761Detector,
        };
        OpenRgbGamepadDefaults.KeepMsi761On(alreadyExcluded);
        Assert.DoesNotContain(OpenRgbGamepadDefaults.Msi761Detector, alreadyExcluded.Devices.OpenRgbGamepadDetectorsAllowed);
    }

    [Theory]
    // 3.1.14 install, board under Nexus Control (the common upgrade).
    [InlineData("""{"schemaVersion":34,"devices":{"openRgbGamepadDetectorsAllowed":[],"openRgbDetectorExclusions":{},"uncontrolledLightingDevices":[],"nexusControlDisabled":[],"msi761JafRemovedRemapped":[]}}""", true, 0)]
    // Nexus Control turned off on the board: the off cards stay off, the detector stays on.
    [InlineData("""{"schemaVersion":34,"devices":{"openRgbGamepadDetectorsAllowed":["Corsair Katar Pro"],"openRgbDetectorExclusions":{},"uncontrolledLightingDevices":["openrgb-s-7E5600000001-0","openrgb-s-7E5600000001-1","openrgb-s-7E5600000001-2"],"nexusControlDisabled":["msi-mystic-light"]}}""", true, 3)]
    // A build that already stamped the opt-in keeps exactly one entry.
    [InlineData("""{"schemaVersion":34,"devices":{"openRgbGamepadDetectorsAllowed":["MSI Mystic Light X870"],"uncontrolledLightingDevices":[]}}""", true, 0)]
    // A board the user excluded from detection stays excluded.
    [InlineData("""{"schemaVersion":34,"devices":{"openRgbGamepadDetectorsAllowed":[],"openRgbDetectorExclusions":{"openrgb-s-7E5600000001":{"detectorName":"MSI Mystic Light X870"}},"uncontrolledLightingDevices":["openrgb-s-7E5600000001"]}}""", false, 1)]
    public void Upgrading_saved_settings_keep_the_msi761_board_as_it_was(string json, bool allowed, int uncontrolled)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nexus-msi761-upg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, json);
            using var store = new JsonConfigStore(path);
            var loaded = store.Load();

            Assert.Equal(NexusSettings.CurrentSchemaVersion, loaded.SchemaVersion);
            Assert.Equal(allowed ? 1 : 0, loaded.Devices.OpenRgbGamepadDetectorsAllowed.Count(d => d == OpenRgbGamepadDefaults.Msi761Detector));
            Assert.Equal(!allowed, OpenRgbGamepadDefaults.HeldOffDetectors(loaded).Contains(OpenRgbGamepadDefaults.Msi761Detector));
            Assert.Equal(uncontrolled, loaded.Devices.UncontrolledLightingDevices.Count);
            Assert.False(loaded.Devices.MsiMysticLightLighting.HardwareModeActive);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void JsonConfigStore_v35_migration_keeps_existing_and_schemaless_msi761_on_while_fresh_holds_off()
    {
        var fresh = new NexusSettings();
        Assert.Contains(OpenRgbGamepadDefaults.Msi761Detector, OpenRgbGamepadDefaults.HeldOffDetectors(fresh));

        var dir = Path.Combine(Path.GetTempPath(), $"nexus-msi761-mig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var v34Path = Path.Combine(dir, "v34-settings.json");
            File.WriteAllText(v34Path, """{"schemaVersion":34}""");
            using (var store = new JsonConfigStore(v34Path))
            {
                var loaded = store.Load();
                Assert.Equal(NexusSettings.CurrentSchemaVersion, loaded.SchemaVersion);
                Assert.Contains(OpenRgbGamepadDefaults.Msi761Detector, loaded.Devices.OpenRgbGamepadDetectorsAllowed);
            }

            var schemalessPath = Path.Combine(dir, "schemaless-settings.json");
            File.WriteAllText(schemalessPath, """{"devices":{}}""");
            using (var store = new JsonConfigStore(schemalessPath))
            {
                var loaded = store.Load();
                Assert.Contains(OpenRgbGamepadDefaults.Msi761Detector, loaded.Devices.OpenRgbGamepadDetectorsAllowed);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
