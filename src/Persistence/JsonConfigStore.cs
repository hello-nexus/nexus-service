using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Persistence;

/// <summary>
/// File-backed NexusSettings store. Path is
/// <see cref="NexusDataPaths.NexusRoot"/>/settings.json, which resolves the
/// per-OS default or the NEXUS_DATA_ROOT override.
///
/// Concurrency: one lock guards the in-memory doc, a second serializes disk writes. Updates mutate the in-memory
/// doc synchronously, but the disk write is coalesced to a short debounce window so
/// lighting slider drags (10-20 Hz) don't serialize and fsync the whole settings
/// JSON on every frame. Dispose() flushes any pending write.
///
/// Atomic write: serialize -> write to settings.json.tmp -> File.Replace into place.
/// If the destination doesn't exist yet (first run), File.Move handles that path.
/// </summary>
public sealed class JsonConfigStore : IConfigStore, IDisposable
{
    private const int FlushDebounceMs = 300;

    private readonly object _lock = new();
    private readonly object _writeLock = new();
    private readonly object _fileLock = new();
    private NexusSettings? _cached;
    private Timer? _flushTimer;
    private bool _dirty;
    private bool _disposed;
    // True after a load that read less than the whole file: the previous version AtomicJsonFile kept is the last good
    // one, so no write replaces it until a clean load, or until every section that failed to read has been replaced.
    private volatile bool _freezeBackup;
    private volatile bool _freezeEndsWithUnread;
    // True after a load that could neither read settings.json nor move it aside: nothing is written over it until the next start.
    private volatile bool _keepUnreadableFile;

    public JsonConfigStore()
    {
        SettingsPath = ResolveSettingsPath();
    }

    // Test-only ctor: lets unit tests point the store at a throwaway path
    // instead of clobbering the user's real settings.json. Prod wiring uses
    // the parameterless ctor registered in DI.
    internal JsonConfigStore(string settingsPath)
    {
        SettingsPath = settingsPath;
    }

    public string SettingsPath { get; }

    public NexusSettings Load()
    {
        lock (_lock)
        {
            if (_cached is not null)
            {
                return _cached;
            }

            _freezeBackup = false;
            _freezeEndsWithUnread = false;
            _keepUnreadableFile = false;
            if (!File.Exists(SettingsPath))
            {
                // A failed Replace can leave only the .bak behind; a fresh install has none and a factory reset deletes it before settings.json.
                if (TryRecoverFromBackup(null))
                {
                    return _cached!;
                }
                // Fresh install only: anonymous telemetry defaults on here
                // (opt-out model). Every other path (existing file, migrated
                // file, corrupt-file fallback) keeps the field's own default
                // of false until the user explicitly opts in.
                _cached = new NexusSettings();
                _cached.Telemetry.CollectAnonymousData = true;
                // Written in the free-rotation layout convention from the start;
                // only a document from before it needs the v17 unswap.
                _cached.Lighting.FreeRotationLayouts = true;
                _cached.MaximizedCanvasDefaults = true;
                Nexus.Service.Diagnostics.Alerts.BuiltInSensorRules.Ensure(_cached.Diagnostics, newInstall: true);
                Persist(_cached);
                return _cached;
            }

            string? json = null;
            try
            {
                json = ReadSettingsFile();
                ParseAndMigrate(json);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[nexus-service] settings.json unreadable: {ex.Message}");
                // The last good .bak stays as it is while the defaults below are written over the file.
                _freezeBackup = true;
                // Preserve the unreadable file before overwriting it with
                // defaults, so a single bad byte doesn't silently destroy the
                // user's config with no recovery copy.
                if (json is not null)
                {
                    LoadProblems.Report(SettingsPath, json, []);
                }
                else
                {
                    KeepUnreadableFile(ex);
                }
                // Only a document that failed to parse is replaced from the backup; an IO or migration failure may leave a valid newer file.
                if (ex is UnparseableSettingsException && TryRecoverFromBackup(json))
                {
                    // The backup's content is now the file's, so only a section it could not read keeps the freeze.
                    _freezeBackup = _freezeEndsWithUnread;
                    return _cached!;
                }
                Console.Error.WriteLine("[nexus-service] starting fresh");
                // The file existed but couldn't be read: not a fresh install
                // for the v8 OnboardingCompleted migration, so route through
                // Migrate() the same as any other pre-v8 document.
                _cached = new NexusSettings { SchemaVersion = 0 };
                _cached.Diagnostics.Notifications.Enabled = false;
                _cached.Devices.AsiahorseUmbra.V1KeepMbOnConnect = true;
                Migrate(_cached, storedFile: false);
                Nexus.Service.Diagnostics.Alerts.BuiltInSensorRules.Ensure(_cached.Diagnostics, newInstall: false);
                // Sign-ins and paired devices survive a reset of the rest of the file.
                if (TryReadAuth(json ?? ReadBackupText()) is { } auth)
                {
                    _cached.Auth = auth;
                }
                if (!_keepUnreadableFile)
                {
                    Persist(_cached);
                }
            }

            return _cached!;
        }
    }

    public bool SavingStopped => _keepUnreadableFile;

    /// <summary>Waits between reads of a settings.json that cannot be opened.</summary>
    private static readonly int[] ReadRetryDelaysMs = [100, 200, 300, 400, 500];

    /// <summary>Reads settings.json, trying again while another process holds it.</summary>
    private string ReadSettingsFile()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllText(SettingsPath);
            }
            catch (Exception ex) when (attempt < ReadRetryDelaysMs.Length && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(ReadRetryDelaysMs[attempt]);
            }
        }
    }

    /// <summary>Moves a settings.json that could not be read aside, so the defaults never replace it; when that fails too, nothing is saved until the next start.</summary>
    private void KeepUnreadableFile(Exception cause)
    {
        string? kept = SettingsPath + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            File.Move(SettingsPath, kept, overwrite: false);
        }
        catch (Exception ex)
        {
            kept = null;
            _keepUnreadableFile = true;
            ServiceLog.Error($"[persistence] settings.json could not be read ({cause.GetType().Name}: {cause.Message}) or moved aside ({ex.GetType().Name}: {ex.Message}); it stays as it is and NO setting is saved until the next start");
        }
        LoadProblems.ReportKept(SettingsPath, "", [], kept);
    }

    private string? ReadBackupText()
    {
        try
        {
            return File.ReadAllText(AtomicJsonFile.BackupPathFor(SettingsPath));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Deserializes and migrates <paramref name="json"/> into <c>_cached</c>, persisting when a migration changed it. Throws on unreadable JSON.</summary>
    private void ParseAndMigrate(string json, bool report = true)
    {
        var parsed = TolerantJson.Parse(json, PersistenceJsonContext.Default.NexusSettings)
            ?? throw new UnparseableSettingsException(null);
        _cached = parsed.Value;
        if (parsed.Failures.Count > 0)
        {
            // Sections that did not read hold their defaults in memory and stay in the file as written until changed.
            parsed.Value.Unread = UnreadSections.From(parsed.Failures);
            _freezeBackup = true;
            _freezeEndsWithUnread = parsed.Value.Unread is not null;
            if (report)
            {
                LoadProblems.Report(SettingsPath, json, parsed.Failures.Select(f => f.Name).Order(StringComparer.Ordinal).ToList());
            }
            if (parsed.Failures.Any(f => f.Name == "diagnostics") && StoredNotificationsEnabled(json) is { } enabled)
            {
                parsed.Value.Diagnostics.Notifications.Enabled = enabled;
            }
        }
        var doc = parsed.Value;
        try
        {
            ApplyMigrations(doc, json, parsed.KeptJson);
        }
        finally
        {
            doc.Unread?.EnsureBaselines(doc);
        }
    }

    private void ApplyMigrations(NexusSettings doc, string json, string keptJson)
    {
        // Pre-pin per-device locks and fan locks fold into pins before
        // anything reads the document; a no-op once migrated.
        var pinsMigrated = Nexus.Service.Lighting.PinMigration.Apply(doc);
        // The master switch defaults on for a new install only; a stored file without the key was written when it defaulted off.
        if (!HasStoredNotificationsEnabled(json))
        {
            doc.Diagnostics.Notifications.Enabled = false;
            pinsMigrated = true;
        }
        // RAM temperature reading defaults off for a new install only; a stored file without the key was written when it defaulted on.
        if (!HasStoredReadRamTemperatures(json))
        {
            doc.ReadRamTemperatures = true;
            pinsMigrated = true;
        }
        // A file without the key predates V1 fan control, whose V1 fans followed the motherboard header.
        if (!HasStoredUmbraV1KeepMb(json))
        {
            doc.Devices.AsiahorseUmbra.V1KeepMbOnConnect = true;
            pinsMigrated = true;
        }
        // Keyed on the file's own content rather than the schema version, so it runs once on any build.
        if (Nexus.Service.Lighting.StrimerEffectsMigration.Apply(doc, keptJson))
        {
            pinsMigrated = true;
        }
        if (Nexus.Service.PerfOverlay.PerfOverlayNetworkMigration.Apply(doc.PerfOverlay))
        {
            pinsMigrated = true;
        }
        // A file with no schemaVersion key deserializes to the current
        // version and would skip Migrate(), yet it is not a fresh install.
        if (!HasTopLevelSchemaVersion(json))
        {
            doc.FeaturesOnboardingCompleted = true;
            Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.KeepMiceOn(doc);
            Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.KeepMsi761On(doc);
            pinsMigrated = true;
        }
        if (doc.SchemaVersion < NexusSettings.CurrentSchemaVersion)
        {
            var preUsbMonitor = doc.SchemaVersion < Nexus.Service.Panel.UsbMonitorPanelMigration.SchemaVersion;
            // Read before the fold: the rotation takes a stored legacy flag into account too.
            var movesLayout = doc.SchemaVersion < Nexus.Service.Panel.PanelLayoutSlotsMigration.SchemaVersion
                && Nexus.Service.Panel.PanelLayoutSlotsMigration.WouldMove(doc);
            Migrate(doc);
            Nexus.Service.Conflicts.ConflictWhitelistMigration.ReconcileBetaLock(doc);
            Nexus.Service.Deck.DeckPanelPageTargets.ClearDuplicates(doc);
            if (preUsbMonitor && doc.UsbMonitorPanelPairs is not null)
            {
                // The v29 copy overwrites a USB device's look; keep the file it was read from, once.
                try
                {
                    var backup = SettingsPath + ".pre-v29";
                    if (!File.Exists(backup))
                    {
                        File.WriteAllText(backup, json);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[nexus-service] could not keep the pre-v29 settings: {ex.Message}");
                }
            }
            if (movesLayout)
            {
                // The v32 pass rewrites layouts and rotations in place; keep the file it was read from, once.
                try
                {
                    var backup = SettingsPath + ".pre-v32";
                    if (!File.Exists(backup))
                    {
                        File.WriteAllText(backup, json);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[nexus-service] could not keep the pre-v32 settings: {ex.Message}");
                }
            }
            Nexus.Service.Diagnostics.Alerts.BuiltInSensorRules.Ensure(doc.Diagnostics, newInstall: false);
            PersistMigrated(doc);
        }
        else
        {
            var recovered = pinsMigrated;
            // Every load, not only on a version bump: a build without sensor alerts drops the list and keeps the schema version.
            if (Nexus.Service.Diagnostics.Alerts.BuiltInSensorRules.Ensure(doc.Diagnostics, newInstall: false))
            {
                recovered = true;
            }
            if (NeedsDeckModesRecovery(doc))
            {
                // A downgrade to a pre-deck-modes build (then a re-upgrade)
                // leaves SchemaVersion already at 18 - the schema-gated
                // migration above never runs again - while the old build's
                // own writes repopulated PhysicalDeckSettings.Legacy* with
                // nothing hoisted into Presets/Instances. Recover
                // independently of SchemaVersion whenever that exact
                // stranded shape shows up.
                Nexus.Service.Deck.DeckModesMigration.Apply(doc);
                recovered = true;
            }
            if (NormalizeDeckInstanceModes(doc))
            {
                recovered = true;
            }
            // Every load: a build without the one-key-per-page rule can save two keys on the same panel page.
            if (Nexus.Service.Deck.DeckPanelPageTargets.ClearDuplicates(doc))
            {
                recovered = true;
            }
            // A downgrade to an older build can write the removed mode back at the current schema version.
            if (Nexus.Service.Lighting.RemovedSyncModes.Apply(doc.Lighting))
            {
                recovered = true;
            }
            // Same for a retired simple-mode tile key; the slot shift is schema-gated and never repeats.
            if (Nexus.Service.Lighting.SimplePatternMigration.Apply(doc, shiftSlots: false))
            {
                recovered = true;
            }
            if (Nexus.Service.Conflicts.ConflictWhitelistMigration.ReconcileBetaLock(doc))
            {
                recovered = true;
            }
            // A downgrade to a pre-rotation build writes the flags back at the current schema version.
            if (Nexus.Service.Panel.PanelRotationMigration.Apply(doc))
            {
                recovered = true;
            }
            // Same for a build that stored the strip's layout as one and dropped the marker.
            if (Nexus.Service.Panel.PanelLayoutSlotsMigration.Apply(doc))
            {
                recovered = true;
            }
            if (recovered)
            {
                PersistMigrated(doc);
            }
        }
    }

    private sealed class UnparseableSettingsException(Exception? inner) : Exception("settings.json did not parse", inner);

    /// <summary>Restores the previous version AtomicJsonFile kept, once it parses in memory. <paramref name="primaryJson"/> is the unparseable settings.json text, whose sign-ins win over the backup's possibly rotated ones.</summary>
    private bool TryRecoverFromBackup(string? primaryJson)
    {
        var backup = AtomicJsonFile.BackupPathFor(SettingsPath);
        try
        {
            if (!File.Exists(backup))
            {
                return false;
            }
            var json = File.ReadAllText(backup);
            if (TolerantJson.Parse(json, PersistenceJsonContext.Default.NexusSettings) is null)
            {
                return false;
            }
            // No backup kept here: the Replace would otherwise overwrite the good .bak with the corrupt file.
            WriteAtomic(json, keepBackup: false);
            // The failure that sent the load here is already reported against settings.json; the backup's own bad sections are not a second one.
            ParseAndMigrate(json, report: false);
            if (TryReadAuth(primaryJson) is { } auth)
            {
                _cached!.Auth = auth;
                Persist(_cached);
            }
            Console.Error.WriteLine($"[nexus-service] ERR settings.json was unusable; recovered from {backup}");
            return true;
        }
        catch (Exception ex)
        {
            _cached = null;
            Console.Error.WriteLine($"[nexus-service] settings backup unusable: {ex.Message}");
            return false;
        }
    }

    /// <summary>The stored diagnostics.notifications.enabled when it is a boolean, read from the file's own text for a diagnostics section that did not deserialize.</summary>
    private static bool? StoredNotificationsEnabled(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return TryGetIgnoreCase(doc.RootElement, "diagnostics", out var d)
            && TryGetIgnoreCase(d, "notifications", out var n)
            && TryGetIgnoreCase(n, "enabled", out var e)
            && e.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? e.GetBoolean()
                : null;
    }

    /// <summary>True when the document is not an object, or it stores diagnostics.notifications.enabled.</summary>
    private static bool HasStoredNotificationsEnabled(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind != JsonValueKind.Object
            || (TryGetIgnoreCase(doc.RootElement, "diagnostics", out var d)
                && TryGetIgnoreCase(d, "notifications", out var n)
                && TryGetIgnoreCase(n, "enabled", out _));
    }

    /// <summary>True when the document is not an object, or its top level carries a readRamTemperatures property.</summary>
    private static bool HasStoredReadRamTemperatures(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind != JsonValueKind.Object
            || TryGetIgnoreCase(doc.RootElement, "readRamTemperatures", out _);
    }

    /// <summary>True when the document is not an object, or it stores devices.asiahorseUmbra.v1KeepMbOnConnect.</summary>
    private static bool HasStoredUmbraV1KeepMb(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind != JsonValueKind.Object
            || (TryGetIgnoreCase(doc.RootElement, "devices", out var d)
                && TryGetIgnoreCase(d, "asiahorseUmbra", out var u)
                && TryGetIgnoreCase(u, "v1KeepMbOnConnect", out _));
    }

    private static bool TryGetIgnoreCase(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in parent.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    /// <summary>True when the document is not an object, or its top level carries a schemaVersion property; a nested one does not count.</summary>
    private static bool HasTopLevelSchemaVersion(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return true;
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(prop.Name, "schemaVersion", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static AuthSettings? TryReadAuth(string? json)
    {
        if (json is null)
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("auth", out var auth)
                ? auth.Deserialize(PersistenceJsonContext.Default.AuthSettings)
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// In-place schema migrations, applied once at load and persisted
    /// immediately. v8: any settings.json that already existed predates the first-run
    /// welcome screen, so it is marked already-onboarded; only an install
    /// with no settings.json at all (Load's !File.Exists branch, which never
    /// calls Migrate) sees OnboardingCompleted default to false.
    /// v9: animate templates shrink to user deltas - slots equal to the
    /// canonical defaults (previously materialized in full by the web client)
    /// are pruned; readers resolve missing slots via AnimateTemplateDefaults.
    /// v10: animate activation states shrink to deltas from the resolved
    /// selected-slot look; absent entries resolve through the templates.
    /// v12: the "device" sharing category (Stream Deck bindings) is added to
    /// SharedCategories so an upgrading install keeps today's
    /// workstation-global behavior instead of defaulting to per-profile.
    /// v13: any pre-existing settings.json predates the lighting
    /// device-selection onboarding, so it is marked already-complete; only a
    /// fresh install (no settings.json) sees LightingOnboardingCompleted
    /// default to false. Same shape as v8.
    /// v15: any pre-existing settings.json predates the dashboard density
    /// mode, so it is pinned to "advanced"; only a fresh install keeps the
    /// "simple" default. Same shape as v8/v13.
    /// v16: any pre-existing settings.json predates the feature-pillars
    /// onboarding screen, so it is marked already-complete; only a fresh
    /// install sees the screen. Same shape as v8/v13/v15.
    /// v17: quarter-turned lighting layouts stored their turned footprint;
    /// they now store the unturned frame, so 90/270 records swap sides back.
    /// Profiles carry their own lighting document and migrate in
    /// ProfileManager.LoadProfileIntoSettings as they are applied.
    /// v18: per-serial Stream Deck presets/live config hoist into the
    /// host-wide StreamDeckSettings.Presets/Instances, and every deck
    /// widget's inline layout config does the same (DeckModesMigration).
    /// v19: ConflictWhitelistMigration.
    /// v20: ConflictWhitelistMigration.KeepThirdPartyDevicesOn.
    /// v23: the removed Game Sync mode becomes static.
    /// v24: Lighting.RenderBackend "wgl" (the old default, always persisted) becomes "angle".
    /// v25: a stored Keeb.FirmwareLighting.Brightness equal to the old default (always persisted) moves to the new default. Profile files are covered by ProfileManager.
    /// v31: panel records' Flip180/Portrait fold into one clockwise Rotation (PanelRotationMigration).
    /// v32: the 8.8 inch strip's single layout moves to the slot of its mounted orientation (PanelLayoutSlotsMigration).
    /// v33: the keeb's keys zone level and firmware level fold into the one shared Keeb.FirmwareLighting.Brightness (KeebSharedBrightness). Profile files are covered by ProfileManager.
    /// </summary>
    /// <param name="storedFile">False for the reset that replaces an unreadable file: it carries no source build, so it starts from today's defaults.</param>
    private static void Migrate(NexusSettings doc, bool storedFile = true)
    {
        if (doc.SchemaVersion < 8)
        {
            doc.OnboardingCompleted = true;
        }
        // Explicit JSON nulls can leave Lighting/Animate null despite the
        // non-nullable initializers; a throw here would send Load down the
        // corrupt-file path and reset every user setting.
        if (doc.SchemaVersion < 9 && doc.Lighting?.Animate is { } animate)
        {
            animate.Templates = Nexus.Service.Lighting.AnimateTemplateDefaults.Prune(animate.Templates);
        }
        // v10: activation states shrink to deltas - an entry equal to the
        // effect's resolved selected-slot look is redundant (StartAnimate no
        // longer writes those; readers resolve absent entries the same way).
        // Runs after v9 so resolution sees the pruned sparse templates.
        if (doc.SchemaVersion < 10 && doc.Lighting?.Animate is { } a10)
        {
            Nexus.Service.Lighting.AnimateTemplateDefaults.PruneStates(a10);
        }
        // v11: the app-placement prefix renamed marketplace: -> app: with no
        // runtime alias; rewrite every persisted widget type so existing
        // placements keep resolving.
        if (doc.SchemaVersion < 11)
        {
            Nexus.Service.Widgets.AppPrefixMigration.Apply(doc);
        }
        if (doc.SchemaVersion < 12)
        {
            doc.SharedCategories ??= new List<string>();
            if (!doc.SharedCategories.Contains(ProfileSharing.Device))
            {
                doc.SharedCategories.Add(ProfileSharing.Device);
            }
        }
        if (doc.SchemaVersion < 13)
        {
            doc.LightingOnboardingCompleted = true;
        }
        if (doc.SchemaVersion < 15)
        {
            // An explicit JSON null survives the non-nullable initializer, and
            // every upgrading install takes this arm - an NRE here is caught by
            // Load() as a corrupt file and replaces the whole settings.json.
            doc.Ui ??= new UiSettings();
            doc.Ui.LightingDashboardMode = "advanced";
            doc.Ui.CoolingDashboardMode = "advanced";
        }
        if (doc.SchemaVersion < 16)
        {
            doc.FeaturesOnboardingCompleted = true;
            // Predates Ui.AutoKillConflictsAtStartup (shipped at v16), whose
            // default is now on: an upgrade keeps the off it ran with, and the
            // onboarding flags set above would otherwise let the first start
            // sweep vendor apps the user never saw listed.
            doc.Ui.AutoKillConflictsAtStartup = false;
        }
        if (doc.SchemaVersion < 17)
        {
            Nexus.Service.Lighting.LayoutRotationMigration.Apply(doc.Lighting);
        }
        if (doc.SchemaVersion < 18)
        {
            Nexus.Service.Deck.DeckModesMigration.Apply(doc);
        }
        if (doc.SchemaVersion < 19)
        {
            Nexus.Service.Conflicts.ConflictWhitelistMigration.Apply(doc);
        }
        if (doc.SchemaVersion < 20)
        {
            Nexus.Service.Conflicts.ConflictWhitelistMigration.KeepThirdPartyDevicesOn(doc);
        }
        if (doc.SchemaVersion < 21)
        {
            // Lighting and Cooling read off until this flag is set; no existing install may lose control on update.
            doc.FeaturesOnboardingCompleted = true;
        }
        if (doc.SchemaVersion < 22)
        {
            Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.KeepMiceOn(doc);
        }
        if (doc.SchemaVersion < 23)
        {
            Nexus.Service.Lighting.RemovedSyncModes.Apply(doc.Lighting);
        }
        if (doc.SchemaVersion < 24 && doc.Lighting is { } lighting
            && string.Equals(lighting.RenderBackend, "wgl", StringComparison.OrdinalIgnoreCase))
        {
            lighting.RenderBackend = "angle";
        }
        if (doc.SchemaVersion < 25)
        {
            KeebBrightnessMigration.Apply(doc.Keeb?.FirmwareLighting);
        }
        if (doc.SchemaVersion < 27)
        {
            Nexus.Service.Conflicts.ConflictWhitelistMigration.WhitelistDeepCool(doc);
        }
        if (doc.SchemaVersion < 27 && !(doc.Overlay?.HasWidgets ?? false))
        {
            doc.Overlay?.ClearLegacy();
        }
        if (doc.SchemaVersion < 28)
        {
            Nexus.Service.Lighting.SimplePatternMigration.Apply(doc, shiftSlots: true);
        }
        if (doc.SchemaVersion < 29)
        {
            Nexus.Service.Panel.UsbMonitorPanelMigration.Apply(doc);
        }
        if (doc.SchemaVersion < 30)
        {
            Nexus.Service.Lighting.AnimateSimpleMigration.Apply(doc);
        }
        if (doc.SchemaVersion < Nexus.Service.Panel.PanelRotationMigration.SchemaVersion)
        {
            Nexus.Service.Panel.PanelRotationMigration.Apply(doc);
        }
        if (doc.SchemaVersion < Nexus.Service.Panel.PanelLayoutSlotsMigration.SchemaVersion)
        {
            Nexus.Service.Panel.PanelLayoutSlotsMigration.ClampRectangular(doc);
            Nexus.Service.Panel.PanelLayoutSlotsMigration.Apply(doc);
        }
        if (doc.SchemaVersion < KeebSharedBrightness.SchemaVersion)
        {
            KeebSharedBrightness.Apply(doc);
        }
        if (storedFile && doc.SchemaVersion < Nexus.Service.Devices.LianLiStableMigration.SchemaVersion)
        {
            Nexus.Service.Devices.LianLiStableMigration.Apply(doc);
        }
        if (doc.SchemaVersion < Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.Msi761SchemaVersion)
        {
            Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.KeepMsi761On(doc);
        }
        doc.SchemaVersion = NexusSettings.CurrentSchemaVersion;
    }

    /// <summary>Rewrites any persisted "fixed" instance mode (the pre-rename name) to "custom"; true when it changed anything. Runs on every load, independently of SchemaVersion, since this is a value rename rather than a structural migration.</summary>
    private static bool NormalizeDeckInstanceModes(NexusSettings doc)
    {
        var changed = false;
        foreach (var instance in doc.StreamDeck.Instances.Values)
        {
            if (instance.Mode == "fixed")
            {
                instance.Mode = "custom";
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>True when every deck preset/instance is empty (nothing hoisted yet) while at least one deck still carries pre-v18 Legacy* content - the shape a downgrade-then-re-upgrade round trip leaves behind with SchemaVersion already at 18.</summary>
    private static bool NeedsDeckModesRecovery(NexusSettings doc)
    {
        if (doc.StreamDeck.Presets.Count > 0 || doc.StreamDeck.Instances.Count > 0)
        {
            return false;
        }
        foreach (var deck in doc.StreamDeck.Decks.Values)
        {
            if (deck.LegacyDeck is not null || deck.LegacyImageRefs is not null
                || deck.LegacyPresets is not null || deck.LegacyActivePresetId is not null)
            {
                return true;
            }
        }
        return false;
    }

    public event Action? OnChanged;

    public event Action<NexusSettings>? OnMutated;

    private void RaiseMutatedLocked(NexusSettings doc)
    {
        try
        { OnMutated?.Invoke(doc); }
        catch (Exception ex) { Console.Error.WriteLine($"[config-store] OnMutated handler threw: {ex.Message}"); }
    }

    public void Update(Action<NexusSettings> mutator)
    {
        lock (_lock)
        {
            var doc = _cached ?? Load();
            var guard = BeginRepWriteLocked(doc);
            mutator(doc);
            RefuseRepWriteLocked(doc, guard);
            _dirty = true;
            ScheduleFlushLocked();
            RaiseMutatedLocked(doc);
        }
        try
        { OnChanged?.Invoke(); }
        catch (Exception ex) { Console.Error.WriteLine($"[config-store] OnChanged handler threw: {ex.Message}"); }
    }

    public bool TryUpdate(Func<NexusSettings, bool> mutator)
    {
        lock (_lock)
        {
            var doc = _cached ?? Load();
            var guard = BeginRepWriteLocked(doc);
            if (!mutator(doc)) return false;
            RefuseRepWriteLocked(doc, guard);
            _dirty = true;
            ScheduleFlushLocked();
            RaiseMutatedLocked(doc);
        }
        try
        { OnChanged?.Invoke(); }
        catch (Exception ex) { Console.Error.WriteLine($"[config-store] OnChanged handler threw: {ex.Message}"); }
        return true;
    }

    private static (string Json, HashSet<string> Known)? BeginRepWriteLocked(NexusSettings doc) =>
        Nexus.Service.Auth.RepWriteScope.IsActive
            ? (JsonSerializer.Serialize(doc, PersistenceJsonContext.Default.NexusSettings), Nexus.Service.Deck.DeckActionPolicy.RepGuardedState(doc))
            : null;

    /// <summary>Puts the previous document back and throws when a rep-marked write added something a rep may not save.</summary>
    private void RefuseRepWriteLocked(NexusSettings doc, (string Json, HashSet<string> Known)? guard)
    {
        if (guard is not { } before || Nexus.Service.Deck.DeckActionPolicy.RepGuardedState(doc).IsSubsetOf(before.Known))
        {
            return;
        }
        var restored = JsonSerializer.Deserialize(before.Json, PersistenceJsonContext.Default.NexusSettings)!;
        restored.Unread = doc.Unread;
        _cached = restored;
        throw new Nexus.Service.Auth.RepWriteRefusedException();
    }

    public void Read(Action<NexusSettings> reader)
    {
        lock (_lock)
        {
            reader(_cached ?? Load());
        }
    }

    public void Reload()
    {
        lock (_lock)
        { _cached = null; _dirty = false; _freezeBackup = false; _freezeEndsWithUnread = false; }
    }

    /// <summary>Force any pending debounced write to run now. Safe from any thread, but never from inside an Update mutator: it takes the write lock before the doc lock.</summary>
    public void FlushNow() => FlushPending();

    public bool TryFlushNow() => FlushPending();

    private void ScheduleFlushLocked()
    {
        if (_disposed)
        {
            return;
        }
        _flushTimer ??= new Timer(_ => FlushPending(), null, Timeout.Infinite, Timeout.Infinite);
        _flushTimer.Change(FlushDebounceMs, Timeout.Infinite);
    }

    /// <summary>True when nothing was left to write or the write landed.</summary>
    private bool FlushPending()
    {
        // _writeLock admits one flusher at a time (they share settings.json.tmp)
        // and is taken BEFORE serializing, so a slower writer never lands an
        // older snapshot over a newer one. Updates take only _lock, so sliders
        // aren't blocked on fsync.
        lock (_writeLock)
        {
            string? json;
            lock (_lock)
            {
                if (!_dirty || _cached is null)
                {
                    return true;
                }
                json = Serialize(_cached);
                _dirty = false;
            }

            try
            { WriteAtomic(json); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[config-store] flush failed: {ex.Message}");
                // The next Update, FlushNow or Dispose retries the write.
                lock (_lock)
                { _dirty = true; }
                return false;
            }
            return true;
        }
    }

    /// <summary>A migrated document whose write fails stays in use and is written by a later flush; the file keeps the old version, which migrates again at the next start.</summary>
    private void PersistMigrated(NexusSettings doc)
    {
        try
        {
            Persist(doc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServiceLog.Warn($"[persistence] the migrated settings could not be written, will retry: {ex.GetType().Name}: {ex.Message}");
            _dirty = true;
            ScheduleFlushLocked();
        }
    }

    private void Persist(NexusSettings doc)
    {
        // Synchronous write for Load-time defaults, migrations and recovery; runtime updates go through the debounced flush path.
        WriteAtomic(Serialize(doc));
    }

    /// <summary>The document as file text, with sections this build could not read kept as they were; once the last one has been replaced the backup is free to rotate again.</summary>
    private string Serialize(NexusSettings doc)
    {
        var json = PersistedJson.Serialize(doc);
        if (_freezeEndsWithUnread && (doc.Unread?.Count ?? 0) == 0)
        {
            _freezeBackup = false;
            _freezeEndsWithUnread = false;
        }
        return json;
    }

    private void WriteAtomic(string json, bool keepBackup = true)
    {
        // Innermost lock, never held while waiting on another: Load-time Persist runs under _lock
        // and cannot take _writeLock, yet it shares the temp file with the debounced flusher.
        lock (_fileLock)
        {
            if (_keepUnreadableFile)
            {
                throw new IOException("settings.json could not be read at start and is not overwritten");
            }
            var dir = Path.GetDirectoryName(SettingsPath)!;
            Directory.CreateDirectory(dir);
            // Restrict the temp file BEFORE the token-bearing JSON goes into it; the
            // rename then carries 0600 onto settings.json every write.
            NexusDataPaths.CreateRestricted(AtomicJsonFile.TempPathFor(SettingsPath));
            AtomicJsonFile.Write(SettingsPath, json, keepBackup && !_freezeBackup);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _flushTimer?.Dispose();
            _flushTimer = null;
        }
        // Ensure the last in-memory update hits disk on shutdown.
        FlushPending();
    }

    /// <summary>Per-OS Nexus data directory (the settings.json parent). Shared by auxiliary stores like the mapping registry disk cache.</summary>
    public static string ResolveDataDirectory()
        => Path.GetDirectoryName(ResolveSettingsPath())!;

    // Delegates the root to NexusDataPaths so NEXUS_DATA_ROOT is read in one
    // place; an active override lands settings.json directly under it, with
    // no ProgramData/legacy-path branching (that logic only applies to a real
    // per-OS install, which an override is standing in for).
    private static string ResolveSettingsPath()
        => Path.Combine(NexusDataPaths.NexusRoot(), "settings.json");

    /// <summary>Test seam: composes the settings path from an explicit root
    /// instead of reading the environment.</summary>
    internal static string ResolveSettingsPath(string? overrideRoot)
        => Path.Combine(NexusDataPaths.ResolveRoot(overrideRoot), "settings.json");
}
