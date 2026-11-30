using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// Profile files were seeded with the old keeb brightness default, and a profile switch copies the
/// Device category (Keeb included) from the primary file over the workstation settings. The settings
/// migration alone would therefore be undone by the first switch; ProfileManager.Initialize moves the
/// old default in every local profile file once, gated by a marker so a level chosen later is kept.
/// </summary>
public class ProfileManagerKeebBrightnessTests : IDisposable
{
    private readonly string _dir;
    private readonly string _settingsPath;

    public ProfileManagerKeebBrightnessTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexus-keeb-bright-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _settingsPath = Path.Combine(_dir, "settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void WriteProfiles(int brightnessP1, int brightnessP2)
    {
        File.WriteAllText(Path.Combine(_dir, "profiles.json"), """
        { "activeProfileId": "p1", "profiles": [
          { "id": "p1", "name": "p1", "createdAt": "2026-01-01T00:00:00Z", "updatedAt": "2026-01-01T00:00:00Z" },
          { "id": "p2", "name": "p2", "createdAt": "2026-01-01T00:00:00Z", "updatedAt": "2026-01-01T00:00:00Z" } ] }
        """);
        File.WriteAllText(Path.Combine(_dir, "profile-p1.json"), $$"""{ "keeb": { "firmwareLighting": { "brightness": {{brightnessP1}} } } }""");
        File.WriteAllText(Path.Combine(_dir, "profile-p2.json"), $$"""{ "keeb": { "firmwareLighting": { "brightness": {{brightnessP2}} } } }""");
    }

    private static int BrightnessIn(string file)
    {
        var json = File.ReadAllText(file);
        var doc = System.Text.Json.JsonSerializer.Deserialize(json, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings)!;
        return doc.Keeb.FirmwareLighting.Brightness;
    }

    [Fact]
    public void An_upgrade_moves_the_old_default_in_every_profile_file_and_a_switch_keeps_it()
    {
        WriteProfiles(80, 80);
        File.WriteAllText(_settingsPath,
            """{ "schemaVersion": 24, "deviceCategorySeeded": true, "keeb": { "firmwareLighting": { "brightness": 80 } } }""");

        var store = new JsonConfigStore(_settingsPath);
        var pm = new ProfileManager(store);
        try
        {
            pm.Initialize();

            Assert.Equal(100, BrightnessIn(Path.Combine(_dir, "profile-p1.json")));
            Assert.Equal(100, BrightnessIn(Path.Combine(_dir, "profile-p2.json")));
            Assert.True(store.Load().KeebBrightnessProfilesMigrated);

            pm.SwitchProfile("p2");
            Assert.Equal(100, store.Load().Keeb.FirmwareLighting.Brightness);
            pm.SwitchProfile("p1");
            Assert.Equal(100, store.Load().Keeb.FirmwareLighting.Brightness);
        }
        finally
        {
            pm.Dispose();
            store.Dispose();
        }
    }

    [Fact]
    public void A_level_other_than_the_old_default_is_left_alone()
    {
        WriteProfiles(60, 100);
        File.WriteAllText(_settingsPath, """{ "schemaVersion": 24, "deviceCategorySeeded": true }""");

        var store = new JsonConfigStore(_settingsPath);
        var pm = new ProfileManager(store);
        try
        {
            pm.Initialize();
            Assert.Equal(60, BrightnessIn(Path.Combine(_dir, "profile-p1.json")));
            Assert.Equal(100, BrightnessIn(Path.Combine(_dir, "profile-p2.json")));
        }
        finally
        {
            pm.Dispose();
            store.Dispose();
        }
    }

    [Fact]
    public void Once_migrated_a_level_of_80_chosen_later_survives_a_restart_and_a_switch()
    {
        WriteProfiles(100, 100);
        File.WriteAllText(_settingsPath,
            """{ "schemaVersion": 25, "deviceCategorySeeded": true, "keebBrightnessProfilesMigrated": true, "keeb": { "firmwareLighting": { "brightness": 80 } } }""");
        // The user picked 80 afterwards; the profile file holds it.
        File.WriteAllText(Path.Combine(_dir, "profile-p1.json"), """{ "keeb": { "firmwareLighting": { "brightness": 80 } } }""");

        var store = new JsonConfigStore(_settingsPath);
        var pm = new ProfileManager(store);
        try
        {
            pm.Initialize();
            Assert.Equal(80, BrightnessIn(Path.Combine(_dir, "profile-p1.json")));

            pm.SwitchProfile("p2");
            pm.SwitchProfile("p1");
            Assert.Equal(80, store.Load().Keeb.FirmwareLighting.Brightness);
        }
        finally
        {
            pm.Dispose();
            store.Dispose();
        }
    }

    [Fact]
    public void A_profile_file_that_cannot_be_written_is_skipped_and_the_migration_is_still_one_shot()
    {
        WriteProfiles(80, 80);
        File.WriteAllText(_settingsPath,
            """{ "schemaVersion": 25, "deviceCategorySeeded": true, "panelsCategorySeeded": true, "panelsSharedByDefaultApplied": true }""");
        // A directory where the atomic write's temp file goes makes p2's write throw.
        var obstacle = Path.Combine(_dir, "profile-p2.json.tmp");
        Directory.CreateDirectory(obstacle);

        var store = new JsonConfigStore(_settingsPath);
        var pm = new ProfileManager(store);
        try
        {
            pm.Initialize();

            Assert.Equal(100, BrightnessIn(Path.Combine(_dir, "profile-p1.json")));
            Assert.Equal(80, BrightnessIn(Path.Combine(_dir, "profile-p2.json")));
            Assert.True(store.Load().KeebBrightnessProfilesMigrated);
        }
        finally
        {
            pm.Dispose();
        }

        // A later boot touches nothing: p2 keeps its value even once it could be written.
        Directory.Delete(obstacle);
        var second = new ProfileManager(store);
        try
        {
            second.Initialize();
            Assert.Equal(80, BrightnessIn(Path.Combine(_dir, "profile-p2.json")));
        }
        finally
        {
            second.Dispose();
            store.Dispose();
        }
    }

    /// <summary>
    /// The shared keeb brightness fold also reaches profile files: zone levels are workstation settings,
    /// not profile data, so each file folds the workstation's keys zone level into its own firmware level
    /// once, and a profile that does not share Device lands the value the user saw, not the raw byte.
    /// </summary>
    [Fact]
    public void An_upgrade_folds_each_profile_files_keys_level_into_its_firmware_level_once()
    {
        File.WriteAllText(Path.Combine(_dir, "profiles.json"), """
        { "activeProfileId": "p1", "profiles": [
          { "id": "p1", "name": "p1", "createdAt": "2026-01-01T00:00:00Z", "updatedAt": "2026-01-01T00:00:00Z" },
          { "id": "p2", "name": "p2", "createdAt": "2026-01-01T00:00:00Z", "updatedAt": "2026-01-01T00:00:00Z" } ] }
        """);
        File.WriteAllText(Path.Combine(_dir, "profile-p1.json"),
            """{ "schemaVersion": 32, "keeb": { "firmwareLighting": { "brightness": 4 } } }""");
        File.WriteAllText(Path.Combine(_dir, "profile-p2.json"),
            """{ "schemaVersion": 32, "keeb": { "firmwareLighting": { "brightness": 80 } } }""");
        File.WriteAllText(_settingsPath,
            """{ "schemaVersion": 32, "featuresOnboardingCompleted": true, "deviceCategorySeeded": true, "keebBrightnessProfilesMigrated": true, "keeb": { "firmwareLighting": { "brightness": 4 } }, "devices": { "lightingDevicePrefs": { "keeb:K1:keys": { "brightness": 50 } } } }""");

        var store = new JsonConfigStore(_settingsPath);
        var pm = new ProfileManager(store);
        try
        {
            pm.Initialize();

            Assert.Equal(2, BrightnessIn(Path.Combine(_dir, "profile-p1.json")));
            Assert.Equal(40, BrightnessIn(Path.Combine(_dir, "profile-p2.json")));
            Assert.True(store.Load().KeebSharedBrightnessProfilesMigrated);

            // Device is a shared category by default, so a switch takes the primary's folded value.
            pm.SwitchProfile("p2");
            Assert.Equal(2, store.Load().Keeb.FirmwareLighting.Brightness);
            pm.SwitchProfile("p1");
            Assert.Equal(2, store.Load().Keeb.FirmwareLighting.Brightness);

            // A second boot never folds again.
            pm.Initialize();
            Assert.Equal(2, BrightnessIn(Path.Combine(_dir, "profile-p1.json")));
        }
        finally
        {
            pm.Dispose();
            store.Dispose();
        }
    }

    private void WriteTwoProfilesForFold()
    {
        File.WriteAllText(Path.Combine(_dir, "profiles.json"), """
        { "activeProfileId": "p1", "profiles": [
          { "id": "p1", "name": "p1", "createdAt": "2026-01-01T00:00:00Z", "updatedAt": "2026-01-01T00:00:00Z" },
          { "id": "p2", "name": "p2", "createdAt": "2026-01-01T00:00:00Z", "updatedAt": "2026-01-01T00:00:00Z" } ] }
        """);
        File.WriteAllText(Path.Combine(_dir, "profile-p1.json"),
            """{ "schemaVersion": 32, "keeb": { "firmwareLighting": { "brightness": 80 } } }""");
        File.WriteAllText(Path.Combine(_dir, "profile-p2.json"),
            """{ "schemaVersion": 32, "keeb": { "firmwareLighting": { "brightness": 80 } } }""");
    }

    /// <summary>A restored backup can bring the one-shot marker back as false; the stamped files must not fold again.</summary>
    [Fact]
    public void A_restored_marker_does_not_fold_the_profile_files_a_second_time()
    {
        WriteTwoProfilesForFold();
        File.WriteAllText(_settingsPath,
            """{ "schemaVersion": 32, "featuresOnboardingCompleted": true, "deviceCategorySeeded": true, "keebBrightnessProfilesMigrated": true, "keeb": { "firmwareLighting": { "brightness": 80 } }, "devices": { "lightingDevicePrefs": { "keeb:K1:keys": { "brightness": 50 } } } }""");

        var store = new JsonConfigStore(_settingsPath);
        var pm = new ProfileManager(store);
        try
        {
            pm.Initialize();
            Assert.Equal(40, BrightnessIn(Path.Combine(_dir, "profile-p2.json")));

            store.Update(s =>
            {
                s.KeebSharedBrightnessProfilesMigrated = false;
                s.KeebSharedBrightnessFoldPercent = 50;
            });
            pm.Initialize();

            Assert.Equal(40, BrightnessIn(Path.Combine(_dir, "profile-p1.json")));
            Assert.Equal(40, BrightnessIn(Path.Combine(_dir, "profile-p2.json")));
        }
        finally
        {
            pm.Dispose();
            store.Dispose();
        }
    }

    /// <summary>The device seed copies the already folded workstation value into the files before the fold pass runs.</summary>
    [Fact]
    public void A_device_seed_that_copies_the_folded_value_is_not_folded_again()
    {
        WriteTwoProfilesForFold();
        File.WriteAllText(_settingsPath,
            """{ "schemaVersion": 32, "featuresOnboardingCompleted": true, "keebBrightnessProfilesMigrated": true, "keeb": { "firmwareLighting": { "brightness": 80 } }, "devices": { "lightingDevicePrefs": { "keeb:K1:keys": { "brightness": 50 } } } }""");

        var store = new JsonConfigStore(_settingsPath);
        var pm = new ProfileManager(store);
        try
        {
            pm.Initialize();

            Assert.Equal(40, store.Load().Keeb.FirmwareLighting.Brightness);
            Assert.Equal(40, BrightnessIn(Path.Combine(_dir, "profile-p1.json")));
            Assert.Equal(40, BrightnessIn(Path.Combine(_dir, "profile-p2.json")));
        }
        finally
        {
            pm.Dispose();
            store.Dispose();
        }
    }

    /// <summary>A failed file write keeps the factor and the marker unset, so the next boot folds only the file still below the fold schema.</summary>
    [Fact]
    public void A_failed_profile_write_is_retried_on_the_next_boot_with_the_same_factor()
    {
        WriteTwoProfilesForFold();
        File.WriteAllText(_settingsPath,
            """{ "schemaVersion": 32, "featuresOnboardingCompleted": true, "deviceCategorySeeded": true, "panelsCategorySeeded": true, "panelsSharedByDefaultApplied": true, "keebBrightnessProfilesMigrated": true, "keeb": { "firmwareLighting": { "brightness": 80 } }, "devices": { "lightingDevicePrefs": { "keeb:K1:keys": { "brightness": 50 } } } }""");
        var obstacle = Path.Combine(_dir, "profile-p2.json.tmp");
        Directory.CreateDirectory(obstacle);

        var store = new JsonConfigStore(_settingsPath);
        var pm = new ProfileManager(store);
        try
        {
            pm.Initialize();

            Assert.Equal(40, BrightnessIn(Path.Combine(_dir, "profile-p1.json")));
            Assert.Equal(80, BrightnessIn(Path.Combine(_dir, "profile-p2.json")));
            Assert.False(store.Load().KeebSharedBrightnessProfilesMigrated);
            Assert.Equal(50, store.Load().KeebSharedBrightnessFoldPercent);
        }
        finally
        {
            pm.Dispose();
        }

        Directory.Delete(obstacle);
        var second = new ProfileManager(store);
        try
        {
            second.Initialize();

            Assert.Equal(40, BrightnessIn(Path.Combine(_dir, "profile-p1.json")));
            Assert.Equal(40, BrightnessIn(Path.Combine(_dir, "profile-p2.json")));
            Assert.True(store.Load().KeebSharedBrightnessProfilesMigrated);
            Assert.Equal(100, store.Load().KeebSharedBrightnessFoldPercent);
        }
        finally
        {
            second.Dispose();
            store.Dispose();
        }
    }
}
