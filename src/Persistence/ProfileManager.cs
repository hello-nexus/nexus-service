using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Persistence;

/// <summary>Thrown by SwitchProfile when the target's file cannot be read at all; nothing is changed, so the file stays as it is.</summary>
public sealed class ProfileUnreadableException : InvalidOperationException
{
    public ProfileUnreadableException(string profileId)
        : base($"The file of profile '{profileId}' could not be read.")
    {
    }
}

/// <summary>Thrown by CreateProfile/RenameProfile/ImportProfile when the target name (trimmed, case-insensitive) collides with a different profile.</summary>
public sealed class ProfileNameConflictException : Exception
{
    public ProfileNameConflictException(string name)
        : base($"A profile named '{name}' already exists.")
    {
    }
}

/// <summary>What an import does with the file's Deck keys and keyboard settings while Device is shared; Unchanged writes them as they are.</summary>
public enum SharedDeviceImport
{
    Unchanged,
    TakeShared,
    MakePerProfile,
}

public sealed partial class ProfileManager : IDisposable
{

    internal const int MaxProfiles = 5;
    private readonly IConfigStore _store;
    private readonly string _dataDir;
    private readonly object _lock = new();
    private ProfileManifest _manifest = new();
    private bool _dirty;
    private bool _flushFailing;

    // The account whose edits are held back from the owner's saved profile; set under _lock.
    private string? _heldFor;
    // The owner's profile-scoped state when the hold began; also in a sidecar file next to its profile.
    private NexusSettings? _ownerSnapshot;
    // The sidecar write failed; the flush tick retries it.
    private bool _sidecarUnwritten;
    // A restore has not reached the owner's file yet, so the sidecar stays until a flush does.
    private bool _sidecarCleanupPending;
    private DateTimeOffset _lastSidecarErrorAt = DateTimeOffset.MinValue;
    // Boot seeds that copy live state into other profile files, postponed because a hold was active.
    private bool _bootSeedsDeferred;
    // True when profiles.json could not be opened: the list in memory is a rebuild, and writing it would replace a file never seen.
    private bool _manifestUnreadable;
    private JitteredPeriodicTimer? _flushTimer;

    public event Action? OnProfileSwitched;

    /// <summary>Fires outside the lock after a reset changed the live panel looks without a profile switch; the reset routes already re-engage fans and lighting themselves.</summary>
    public event Action? PanelsChanged;

    /// <summary>Fires (profileId) after a profile is deleted, outside the lock.</summary>
    public event Action<string>? ProfileDeleted;

    /// <summary>Fires (newActiveProfileId) when the active profile id changed: a switch, deleting the active profile, or a library replace.</summary>
    public event Action<string>? ActiveProfileChanged;

    /// <summary>Fires after a library replace (cloud account switch), outside the lock; the surviving ids are in the manifest.</summary>
    public event Action? LibraryReplaced;

    /// <summary>Fires after a profile file was applied over the live settings, still under the manager's lock: subscribers must not block.</summary>
    public event Action? ProfileLoaded;

    // False only in tests that drive the flush tick by hand, so a real tick cannot mask what they assert.
    private readonly bool _autosave;

    public ProfileManager(IConfigStore store, bool autosave = true)
    {
        _autosave = autosave;
        _store = store;
        _dataDir = Path.GetDirectoryName(store.SettingsPath)!;
    }

    public void Initialize()
    {
        lock (_lock)
        {
            // A swap whose intent was recorded finishes before anything reads the library: the owner already changed, so the files must follow.
            var redoneSwap = false;
            if (SwapMarkerSet)
            {
                // A failure leaves the marker set: the library stays hidden and the flush tick retries, instead of running on the previous owner's files.
                try
                {
                    redoneSwap = SwapStagedFiles() is not null;
                    if (!redoneSwap)
                    {
                        ServiceLog.Error("[profiles] a library swap is pending but its staging directory is missing; the library stays hidden");
                    }
                    else if (!StagedAppDataPresent())
                    {
                        FinishSwap();
                    }
                }
                catch (Exception ex)
                {
                    ServiceLog.Error($"[profiles] could not finish the pending library swap at boot, will retry: {ex.GetType().Name}: {ex.Message}");
                }
            }
            _manifest = LoadManifest(ManifestPath(), out var manifestProblem);
            var bootNotes = manifestProblem is null ? string.Empty : $" note=manifest {manifestProblem}, list rebuilt";

            if (_manifest.Profiles.Count == 0)
            {
                bootNotes += " note=no profiles, default created";
                var entry = CreateDefaultProfile();
                _manifest.Profiles.Add(entry);
                _manifest.ActiveProfileId = entry.Id;
                SaveManifest();
                SaveProfileFile(entry.Id);
            }
            else if (string.IsNullOrEmpty(_manifest.ActiveProfileId) ||
                     _manifest.Profiles.All(p => p.Id != _manifest.ActiveProfileId))
            {
                bootNotes += $" note=active id '{_manifest.ActiveProfileId}' missing or invalid, fell back to first profile";
                _manifest.ActiveProfileId = _manifest.Profiles[0].Id;
                SaveManifest();
            }
            else if (manifestProblem is not null)
            {
                SaveManifest();
                if (!File.Exists(ProfileFilePath(_manifest.ActiveProfileId)))
                {
                    SaveProfileFile(_manifest.ActiveProfileId);
                }
            }

            // PrimaryProfileId defaults to the active profile so the
            // day-one default-Shared category (device, per the
            // NexusSettings.SharedCategories field initializer) resolves to a
            // valid source. Repaired on every boot in case the Primary was
            // deleted while the service was off.
            _store.Update(s =>
            {
                if (string.IsNullOrEmpty(s.PrimaryProfileId) ||
                    _manifest.Profiles.All(p => p.Id != s.PrimaryProfileId))
                {
                    s.PrimaryProfileId = _manifest.ActiveProfileId;
                }
                s.SharedCategories ??= new List<string>();
                // Drop unrecognised category ids. Old settings.json files may
                // carry "keeb"/"y70"/"devices", which are workstation-root and
                // invalid in this list.
                s.SharedCategories = s.SharedCategories
                    .Select(c => ProfileSharing.Normalize(c))
                    .Where(c => c != null)
                    .Select(c => c!)
                    .Distinct()
                    .ToList();
            });

            if (redoneSwap)
            {
                LoadProfileIntoSettings(_manifest.ActiveProfileId);
                var surviving = SurvivingSharedCategories(_store.Load().SharedCategories.ToList(), ReadLibraryFiles(_manifest));
                _store.Update(s =>
                {
                    s.PrimaryProfileId = _manifest.ActiveProfileId;
                    s.SharedCategories = surviving;
                    s.ProfileAssignments = new List<ProfileAssignment>();
                    s.LastUnassignedProfileId = null;
                });
            }
            SettleHoldAtBoot();
            if (_heldFor is not null || SwapMarkerSet)
            {
                // Migrations rewrite profile files, and the owner's are not touched during a hold or an unfinished swap.
                _bootSeedsDeferred = true;
            }
            else
            {
                // A file that cannot be written must never leave profile persistence unwired.
                RunSeedStep("boot seeds", RunBootSeeds);
            }

            var bootActive = ActiveEntryForLog();
            if (redoneSwap)
            {
                bootNotes += " note=library swap finished at boot";
            }
            ServiceLog.Info(FormatBootLine(bootActive?.Name, bootActive?.Id, _manifest.Profiles.Count,
                DescribeLighting(_store.Load().Lighting), bootNotes));

            // Every settings mutation marks the active profile dirty so the
            // background flush picks it up. Without this, lighting/cooling/
            // panel/etc. routes that call _store.Update never propagate to the
            // per-profile JSON, and a service restart loads the stale profile
            // state and clobbers in-memory mutations the user thought were saved.
            _store.OnChanged += MarkDirty;

            if (_autosave)
            {
                _flushTimer = new JitteredPeriodicTimer(
                    periodMs: ProfileFlushIntervalMs,
                    jitterMs: ProfileFlushJitterMs,
                    FlushIfDirty);
            }
        }
    }

    /// <summary>
    /// Reads profiles.json. A file that does not read in full keeps its original aside, and the manifest is rebuilt from
    /// the entries that did read plus every profile file found on disk, so a bad or missing manifest never orphans a
    /// profile. <paramref name="problem"/> is null for a clean read and for a list that is absent on purpose.
    /// </summary>
    private ProfileManifest LoadManifest(string manifestPath, out string? problem)
    {
        string? json = null;
        TolerantParse<ProfileManifest>? parsed = null;
        ProfileManifest? interrupted = null;
        problem = "damaged";
        try
        {
            // Every boot stores a primary id, so settings without one are a first run or a factory reset. A pending swap brings its own list.
            if (!File.Exists(manifestPath) && (string.IsNullOrEmpty(_store.Load().PrimaryProfileId) || SwapMarkerSet))
            {
                problem = null;
                return new ProfileManifest();
            }
            json = SafeJsonFile.ReadText(manifestPath, null, out var source, missingMeansDeleted: false) ?? throw new FileNotFoundException(null, manifestPath);
            parsed = TolerantJson.Parse(json, PersistenceJsonContext.Default.ProfileManifest);
            if (source != SafeJsonFile.Source.Current)
            {
                // A list finished from its temp file or restored from its last good copy can miss a profile made since, so it only seeds the rebuild.
                interrupted = parsed is { Failures.Count: 0 } ? parsed.Value : null;
                if (source == SafeJsonFile.Source.LastGood && interrupted is not null)
                {
                    // One write old, it can name the profile active before the last switch, whose file the live state must not overwrite.
                    interrupted.ActiveProfileId = "";
                }
                parsed = null;
                json = null;
                problem = "restored";
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            problem = "missing";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file that cannot be opened is not shown to be bad: the rebuilt list serves this run and the file is left as it is.
            problem = "unreadable";
            _manifestUnreadable = true;
        }

        if (parsed is { Failures.Count: 0 })
        {
            problem = null;
            return parsed.Value;
        }

        if (json is not null)
        {
            LoadProblems.Report(manifestPath, json, parsed?.Failures.Select(f => f.Name).Order(StringComparer.Ordinal).ToList() ?? []);
        }
        var manifest = parsed?.Value ?? interrupted ?? new ProfileManifest();
        if (parsed?.Failures.FirstOrDefault(f => f.Name == "profiles") is { } badList)
        {
            SalvageEntries(manifest, badList.Raw);
        }
        // A rebuilt list can be older than the profiles on disk; an entry whose file is gone was deleted since. A list finished
        // from its temp file is the newest, so its active entry stays and gets its file written at boot.
        var keep = problem == "restored" && !string.IsNullOrEmpty(interrupted?.ActiveProfileId) ? interrupted.ActiveProfileId : null;
        manifest.Profiles.RemoveAll(p => p.Id != keep && !SafeJsonFile.Exists(ProfileFilePath(p.Id)));
        AddProfilesFoundOnDisk(manifest);
        if (manifest.Profiles.Count > 0 && manifest.Profiles.All(p => p.Id != manifest.ActiveProfileId))
        {
            // The primary is always a listed profile and the active one always has a file, so a primary that owns the only file was active.
            if (manifest.Profiles.Count == 1 && manifest.Profiles[0].Id == _store.Load().PrimaryProfileId
                && File.Exists(ProfileFilePath(manifest.Profiles[0].Id)))
            {
                manifest.ActiveProfileId = manifest.Profiles[0].Id;
            }
            // Otherwise which profile was active is not recorded anywhere else, and guessing would flush the live state into
            // another profile's file. The live state gets a profile of its own and every file found stays as it is.
            else if (manifest.Profiles.Count >= MaxProfiles)
            {
                // No room for another entry: the profile whose file was written last carries the live state.
                manifest.ActiveProfileId = manifest.Profiles
                    .OrderByDescending(p => File.GetLastWriteTimeUtc(ProfileFilePath(p.Id))).First().Id;
            }
            else
            {
                var live = CreateDefaultProfile();
                live.Name = "Recovered";
                manifest.Profiles.Add(live);
                manifest.ActiveProfileId = live.Id;
            }
        }
        return manifest;
    }

    /// <summary>Adds the entries of a profile list that did not deserialize as a whole, each read on its own.</summary>
    private static void SalvageEntries(ProfileManifest manifest, string rawList)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawList);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                try
                {
                    if (element.Deserialize(PersistenceJsonContext.Default.ProfileEntry) is { Id.Length: > 0 } entry
                        && manifest.Profiles.All(p => p.Id != entry.Id))
                    {
                        manifest.Profiles.Add(entry);
                    }
                }
                catch (Exception)
                {
                    // An entry that does not read is found again from its file below.
                }
            }
        }
        catch (JsonException) { }
    }

    private void AddProfilesFoundOnDisk(ProfileManifest manifest)
    {
        const string Prefix = "profile-";
        const string Suffix = ".json";
        foreach (var file in Directory.GetFiles(_dataDir, Prefix + "*" + Suffix).OrderBy(File.GetLastWriteTimeUtc))
        {
            var name = Path.GetFileName(file);
            var id = name[Prefix.Length..^Suffix.Length];
            if (id.Length == 0 || manifest.Profiles.Any(p => p.Id == id))
            {
                continue;
            }
            var stamp = File.GetLastWriteTimeUtc(file).ToString("o");
            manifest.Profiles.Add(new ProfileEntry { Id = id, Name = "Recovered " + id, CreatedAt = stamp, UpdatedAt = stamp });
        }
    }

    /// <summary>One-time boot seeds and migrations over the profile files. Best effort per step and per file: a failed write is logged, the markers are still set, and the next shared flush fills the file.</summary>
    private void RunBootSeeds()
    {
        if (_store.SavingStopped)
        {
            return;
        }
        RunLiveSeeds();
        RunFileMigrations();
    }

    /// <summary>The seeds that copy the live Device and Panels state into every profile file.</summary>
    private void RunLiveSeeds()
    {
        // Pre-device profile files carry default StreamDeck+Keeb blocks
        // (Device predates both); this seeds root's live values into
        // every profile file exactly once so the first switch after
        // upgrade does not wipe them. The marker gates only this initial
        // seed - blocks added to the device category later are not covered.
        var root = _store.Load();
        RunSeedStep("device seed", () =>
        {
            if (!root.DeviceCategorySeeded)
            {
                foreach (var p in _manifest.Profiles)
                {
                    TryWriteProfile(p.Id, "device seed", () => UpdateProfileFile(p.Id, new[] { ProfileSharing.Device }, root));
                }
                _store.Update(s => s.DeviceCategorySeeded = true);
            }
        });

        // Same one-time seed for the Panels category: profile files written
        // before it existed hold no panel looks, so root's live looks go into
        // each of them and the first switch after upgrade changes nothing.
        // With no live panel records, a file that already carries panel data
        // (HasPanelsData) is the only copy of the looks (settings.json was lost):
        // it is never overwritten, and the active profile's saved looks go back
        // onto the live panels instead.
        var seededAtBoot = root.PanelsCategorySeeded;
        var panelsDefaultApplied = root.PanelsPerProfileDefaultApplied;
        RunSeedStep("panels seed", () =>
        {
            if (!seededAtBoot)
            {
                var liveLost = root.PanelDevices.Count == 0;
                _store.Update(s => PanelProfileData.BackfillPresetWidgetSize(s));
                foreach (var p in _manifest.Profiles)
                {
                    if (liveLost && ReadProfileFile(p.Id) is { HasPanelsData: true })
                    {
                        continue;
                    }
                    TryWriteProfile(p.Id, "panels seed", () =>
                    {
                        UpdateProfileFile(p.Id, new[] { ProfileSharing.Panels }, root);
                        if (ReadProfileFile(p.Id) is { } file)
                        {
                            // Presets saved before WidgetSize joined them take the record's, so loading one
                            // keeps the size its layout was built for.
                            PanelProfileData.BackfillPresetWidgetSize(file);
                            WriteProfile(ProfileFilePath(p.Id), file);
                        }
                    });
                }
                if (liveLost && ReadProfileFile(_manifest.ActiveProfileId) is { HasPanelsData: true } saved)
                {
                    _store.Update(s => PanelProfileData.ApplyToLive(s, saved, restoreScreens: true));
                }
                _store.Update(s =>
                {
                    PanelProfileData.BackfillPresetWidgetSize(s);
                    s.PanelsCategorySeeded = true;
                });
            }
        });

        // Panels defaults to Per-profile. An install that still has Panels shared (the
        // previous default) flushes first, while the category is still shared, so every
        // profile file holds the current live looks, and only then drops the linkage.
        // Files are written before the marker so a crash in between re-runs the step.
        // The old marker is set too so a downgrade does not re-add Panels.
        RunSeedStep("panels per-profile default", () =>
        {
            if (!panelsDefaultApplied)
            {
                if (_store.Load().SharedCategories.Contains(ProfileSharing.Panels))
                {
                    FlushActiveProfile();
                }
                _store.Update(s =>
                {
                    s.SharedCategories.Remove(ProfileSharing.Panels);
                    s.PanelsSharedByDefaultApplied = true;
                    s.PanelsPerProfileDefaultApplied = true;
                });
            }
        });

    }

    /// <summary>Per-file transforms that read no live state.</summary>
    private void RunFileMigrations()
    {
        var root = _store.Load();
        // Profile files were seeded with the old keeb brightness default, and a profile
        // switch copies the Device category from the primary file over the workstation
        // settings, so the old default would come back after the settings migration.
        // Same marker shape as the seed above; files that arrive later (cloud restore,
        // import) cannot be told apart from a level the user chose and are left alone.
        // One shot and best effort: a file that cannot be written (a sharing violation,
        // say) is logged and keeps its old value, and the marker is set regardless, so a
        // later boot never touches a level the user chose afterwards.
        RunSeedStep("keeb brightness migration", () =>
        {
            if (!root.KeebBrightnessProfilesMigrated)
            {
                foreach (var p in _manifest.Profiles)
                {
                    TryWriteProfile(p.Id, "keeb brightness migration", () => MigrateProfileKeebBrightness(p.Id));
                }
                _store.Update(s => s.KeebBrightnessProfilesMigrated = true);
            }
        });

        // Files below the fold schema fold once and files that arrive later (import, older export) are not folded; the marker waits for every file so a failed write retries.
        RunSeedStep("keeb shared brightness migration", () =>
        {
            if (!root.KeebSharedBrightnessProfilesMigrated)
            {
                var factor = _store.Load().KeebSharedBrightnessFoldPercent;
                var allWritten = true;
                foreach (var p in _manifest.Profiles)
                {
                    allWritten &= TryWriteProfile(p.Id, "keeb shared brightness migration", () => MigrateProfileKeebSharedBrightness(p.Id, factor));
                }
                if (allWritten)
                {
                    _store.Update(s =>
                    {
                        s.KeebSharedBrightnessProfilesMigrated = true;
                        s.KeebSharedBrightnessFoldPercent = 100;
                    });
                }
            }
        });
    }

    private static void RunSeedStep(string what, Action step)
    {
        try
        {
            step();
        }
        catch (Exception ex)
        {
            Nexus.Service.Platform.ServiceLog.Error($"[profiles] {what} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool TryWriteProfile(string profileId, string what, Action write)
    {
        try
        {
            write();
            return true;
        }
        catch (Exception ex)
        {
            Nexus.Service.Platform.ServiceLog.Error($"[profiles] {what} failed for {profileId}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private const int ProfileFlushIntervalMs = 2000;
    private const int ProfileFlushJitterMs = 250;

    public ProfileManifest GetManifest()
    {
        lock (_lock)
        { return _manifest; }
    }

    public ProfileEntry? GetActiveEntry()
    {
        lock (_lock)
        {
            return _manifest.Profiles.FirstOrDefault(p => p.Id == _manifest.ActiveProfileId);
        }
    }

    public ProfileEntry CreateProfile(string name)
    {
        ProfileEntry entry;
        lock (_lock)
        {
            ThrowIfHeld();
            if (_manifest.Profiles.Count >= MaxProfiles)
            {
                throw new InvalidOperationException("Maximum number of profiles reached.");
            }

            var trimmed = name.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                throw new InvalidOperationException("Name is required.");
            }
            EnsureNameAvailable(trimmed, excludeProfileId: null);

            FlushActiveProfile();

            var id = Guid.NewGuid().ToString("N")[..8];
            var now = DateTimeOffset.UtcNow.ToString("o");
            entry = new ProfileEntry { Id = id, Name = trimmed, CreatedAt = now, UpdatedAt = now };

            SaveProfileFile(id);

            var from = ActiveEntryForLog();
            _manifest.Profiles.Add(entry);
            _manifest.ActiveProfileId = id;
            LogSwitch(from, entry, "create");
            SaveManifest();
            _dirty = false;
        }

        ActiveProfileChanged?.Invoke(entry.Id);
        return entry;
    }

    public void RenameProfile(string profileId, string newName)
    {
        lock (_lock)
        {
            ThrowIfHeld();
            var entry = _manifest.Profiles.FirstOrDefault(p => p.Id == profileId)
                        ?? throw new KeyNotFoundException("Profile not found.");

            var trimmed = newName.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                throw new InvalidOperationException("Name is required.");
            }
            // Excludes the profile's own id, so renaming to its current name
            // (any casing) never conflicts with itself.
            EnsureNameAvailable(trimmed, profileId);

            entry.Name = trimmed;
            entry.UpdatedAt = DateTimeOffset.UtcNow.ToString("o");
            SaveManifest();
        }
    }

    public void DeleteProfile(string profileId)
    {
        using var ownProfiles = Nexus.Service.Auth.RepWriteScope.AllowCustomerData();
        bool switched;
        string activeAfter;
        lock (_lock)
        {
            ThrowIfHeld();
            if (_manifest.Profiles.Count <= 1)
            {
                throw new InvalidOperationException("Cannot delete the last profile.");
            }

            var entry = _manifest.Profiles.FirstOrDefault(p => p.Id == profileId)
                        ?? throw new KeyNotFoundException("Profile not found.");

            // Block deletion of the Primary profile. The user has to mark
            // another profile Primary first. The web side disables the
            // delete button on the Primary; this is the server-side guard.
            var settings = _store.Load();
            if (!string.IsNullOrEmpty(settings.PrimaryProfileId) && settings.PrimaryProfileId == profileId)
            {
                throw new InvalidOperationException("Cannot delete the Primary profile. Mark another profile as Primary first.");
            }

            _manifest.Profiles.Remove(entry);
            _store.Update(s =>
            {
                s.ProfileAssignments = s.ProfileAssignments.Where(a => a.ProfileId != profileId).ToList();
                if (s.LastUnassignedProfileId == profileId)
                {
                    s.LastUnassignedProfileId = null;
                }
            });

            try
            { SafeJsonFile.Delete(ProfileFilePath(profileId)); }
            catch { }

            switched = _manifest.ActiveProfileId == profileId;
            if (switched)
            {
                _manifest.ActiveProfileId = FallbackProfileId();
                LogSwitch(entry, _manifest.Profiles.FirstOrDefault(p => p.Id == _manifest.ActiveProfileId), "delete-active");
                LoadProfileIntoSettings(_manifest.ActiveProfileId);
            }
            SaveManifest();
            activeAfter = _manifest.ActiveProfileId;
        }

        try { ProfileDeleted?.Invoke(profileId); }
        catch (Exception ex) { Console.Error.WriteLine($"[profiles] delete handler failed: {ex.Message}"); }

        // Fire OUTSIDE the lock; the handler does hardware I/O (fan
        // enumeration, lighting engine reapply via LiveEngineSync) that
        // would otherwise block every other ProfileManager call for
        // potentially seconds. Matches SwitchProfile's pattern.
        if (switched)
        {
            ActiveProfileChanged?.Invoke(activeAfter);
            OnProfileSwitched?.Invoke();
        }
    }

    /// <summary>The console user's login id while one is known; set by the session follower. Null means nobody or unsupported.</summary>
    internal Func<string?>? ConsoleUserId { get; set; }

    /// <summary>Where the active profile lands when it disappears: the console user's profile, else an unassigned one, never someone else's. Caller holds the lock.</summary>
    private string FallbackProfileId()
    {
        var settings = _store.Load();
        var assignments = settings.ProfileAssignments;
        if (assignments.Count == 0)
        {
            return _manifest.Profiles[0].Id;
        }
        var userId = ConsoleUserId?.Invoke();
        var user = userId is null ? null : new Nexus.Service.Profiles.Sessions.SessionUser(userId, "", false);
        return Nexus.Service.Profiles.Sessions.ProfileSessionFollower.ChooseTarget(assignments, _manifest.Profiles, settings.LastUnassignedProfileId, user)
            ?? _manifest.Profiles.FirstOrDefault(p => Nexus.Service.Profiles.Sessions.ProfileAssignmentRules.ForProfile(assignments, p.Id) is null)?.Id
            ?? _manifest.Profiles[0].Id;
    }

    /// <summary>Binds a profile to a login under the manifest lock, so a concurrent delete cannot leave an orphan. Assignments for profiles that no longer exist are dropped on the way.</summary>
    internal Nexus.Service.Profiles.Sessions.AssignmentOutcome AssignProfile(
        string profileId, string userId, string displayName, bool move, out string? holderProfileId, out List<string> affectedUserIds)
    {
        holderProfileId = null;
        affectedUserIds = new List<string>();
        lock (_lock)
        {
            ThrowIfHeld();
            if (_manifest.Profiles.All(p => p.Id != profileId))
            {
                return Nexus.Service.Profiles.Sessions.AssignmentOutcome.ProfileNotFound;
            }
            var list = _store.Load().ProfileAssignments.Where(a => _manifest.Profiles.Any(p => p.Id == a.ProfileId)).ToList();
            var replaced = Nexus.Service.Profiles.Sessions.ProfileAssignmentRules.ForProfile(list, profileId);
            var result = Nexus.Service.Profiles.Sessions.ProfileAssignmentRules.Assign(list, profileId, userId, displayName, move, out holderProfileId);
            if (result != Nexus.Service.Profiles.Sessions.AssignResult.Ok)
            {
                return Nexus.Service.Profiles.Sessions.AssignmentOutcome.UserAlreadyAssigned;
            }
            affectedUserIds.Add(userId);
            if (replaced is not null)
            {
                affectedUserIds.Add(replaced.UserId);
            }
            _store.Update(s => s.ProfileAssignments = list);
            return Nexus.Service.Profiles.Sessions.AssignmentOutcome.Ok;
        }
    }

    /// <summary>Removes the profile's assignment by id, whether or not the profile still exists. False when neither the profile nor an assignment exists.</summary>
    internal bool ClearAssignment(string profileId, out string? formerUserId)
    {
        lock (_lock)
        {
            ThrowIfHeld();
            var existing = Nexus.Service.Profiles.Sessions.ProfileAssignmentRules.ForProfile(_store.Load().ProfileAssignments, profileId);
            formerUserId = existing?.UserId;
            if (existing is not null)
            {
                _store.Update(s => s.ProfileAssignments = s.ProfileAssignments.Where(a => a.ProfileId != profileId).ToList());
            }
            return existing is not null || _manifest.Profiles.Any(p => p.Id == profileId);
        }
    }

    /// <summary>Caller holds _lock.</summary>
    private ProfileEntry? ActiveEntryForLog() => _manifest.Profiles.FirstOrDefault(p => p.Id == _manifest.ActiveProfileId);

    /// <summary>Same dispatch as AutoRestoreOnStart: Sync is the mode, and in animate mode it is the effect name. Never throws.</summary>
    internal static string DescribeLighting(LightingSettings? l)
    {
        try
        {
            var sync = l?.Sync ?? "";
            return sync.ToLowerInvariant() switch
            {
                "" => "none",
                "static" => $"static/{l!.Static?.Effect ?? "none"}",
                "media" => $"media/{l!.LastMediaId}",
                "music" or "screen" or "none" or "gif" => sync.ToLowerInvariant(),
                _ => $"animate/{sync}",
            };
        }
        catch (Exception)
        {
            return "none";
        }
    }

    private static string LogName(string? name) =>
        name is null ? "none" : new string(name.Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private static void LogSwitch(ProfileEntry? from, ProfileEntry? to, string source) =>
        ServiceLog.Info(FormatSwitchLine(from?.Name, from?.Id, to?.Name, to?.Id, source));

    internal static string FormatSwitchLine(string? fromName, string? fromId, string? toName, string? toId, string source) =>
        $"[profiles] switch {LogName(fromName)} ({fromId ?? "none"}) -> {LogName(toName)} ({toId ?? "none"}) source={source}";

    internal static string FormatBootLine(string? name, string? id, int count, string lighting, string notes) =>
        $"[profiles] boot active={LogName(name)} ({id ?? "none"}) profiles={count} lighting={lighting}{notes}";

    public void SwitchProfile(string profileId, string source = "unspecified")
    {
        using var ownProfiles = Nexus.Service.Auth.RepWriteScope.AllowCustomerData();
        using var cause = Cooling.CoolingChangeCause.Begin(Cooling.CoolingChangeCause.ForProfileSwitch(source));
        lock (_lock)
        {
            ThrowIfHeld();
            if (profileId == _manifest.ActiveProfileId)
            {
                return;
            }

            var entry = _manifest.Profiles.FirstOrDefault(p => p.Id == profileId)
                        ?? throw new KeyNotFoundException("Profile not found.");

            // A file that cannot be read at all is left as it is and the active profile stays, instead of being replaced by defaults.
            if (TryReadProfile(ProfileFilePath(profileId), out _) == ProfileRead.Unreadable)
            {
                throw new ProfileUnreadableException(profileId);
            }

            var from = ActiveEntryForLog();
            FlushActiveProfile();
            LoadProfileIntoSettings(profileId);

            _manifest.ActiveProfileId = profileId;
            LogSwitch(from, entry, source);
            entry.UpdatedAt = DateTimeOffset.UtcNow.ToString("o");
            SaveManifest();
            _dirty = false;
        }

        ActiveProfileChanged?.Invoke(profileId);
        OnProfileSwitched?.Invoke();
    }

    /// <summary>The account whose edits are being held back from the saved profile; null when none are.</summary>
    internal string? HeldFor
    {
        get { lock (_lock) { return _heldFor; } }
    }

    /// <summary>Starts holding edits made for <paramref name="accountId"/> out of the owner's saved profile. The owner's earlier edits are flushed first, or parked in memory if that fails; the marker in settings.json is set only after that. No-op while a hold is active.</summary>
    internal void BeginHold(string accountId)
    {
        lock (_lock)
        {
            if (_heldFor is not null)
            {
                return;
            }
            // Best effort: the sidecar, not this flush, is what the hold relies on.
            if (_dirty)
            {
                TryFlushActiveProfile();
            }
            _store.Read(s => _ownerSnapshot = JsonSerializer.Deserialize(
                JsonSerializer.Serialize(ProfileSharing.ExtractShareable(s), PersistenceJsonContext.Default.NexusSettings),
                PersistenceJsonContext.Default.NexusSettings));
            _lastSidecarErrorAt = DateTimeOffset.MinValue;
            TryWriteSidecar();
            SetHeldMarker(accountId);
            _heldFor = accountId;
        }
    }

    /// <summary>The marker rides in settings.json with the live edits it covers, so no write can carry a held edit without it.</summary>
    private void SetHeldMarker(string? accountId)
    {
        // A commit that handed the library over already cleared it; only the flush is left.
        if (!string.Equals(_store.Load().Auth?.LibraryHeldFor, accountId, StringComparison.Ordinal))
        {
            _store.Update(s =>
            {
                s.Auth ??= new AuthSettings();
                s.Auth.LibraryHeldFor = accountId;
            });
        }
        _store.FlushNow();
    }

    /// <summary>Ends the hold because the account kept the library or it was replaced. Clears the marker (a commit may already have), persists the store, then drops the snapshot.</summary>
    internal void ReleaseHold()
    {
        lock (_lock)
        {
            if (_heldFor is null)
            {
                return;
            }
            SetHeldMarker(null);
            _heldFor = null;
            _ownerSnapshot = null;
            DeleteSidecars();
            RunDeferredBootSeeds();
        }
    }

    /// <summary>Ends the hold by restoring the owner's snapshot over the live settings and writing it back to the owner's file. A failed write-back does not keep the hold: the flush tick retries it. Returns the notification to run after the caller's locks are released.</summary>
    internal Action? DiscardHeldEdits()
    {
        lock (_lock)
        {
            if (_heldFor is null)
            {
                return null;
            }
            var activeId = DiscardLocked();
            return () => NotifyProfileChanged(activeId);
        }
    }

    /// <summary>Caller holds _lock.</summary>
    private string DiscardLocked()
    {
        var activeId = _manifest.ActiveProfileId;
        var data = _ownerSnapshot ?? ReadSidecar(activeId) ?? ReadOwnerFileOrQuarantine(activeId);
        try
        {
            LoadProfileIntoSettings(activeId, data);
        }
        catch (Exception ex)
        {
            // The store update ran; applying it again would only repeat the partial effect.
            ServiceLog.Error($"[profiles] restoring the owner's profile hit an error after applying it: {ex.GetType().Name}: {ex.Message}");
        }
        _heldFor = null;
        _ownerSnapshot = null;
        SetAsideCorruptOwnerFile(activeId);
        // Restored live state and the cleared marker reach settings.json together.
        SetHeldMarker(null);
        // The next flush writes the restored state into the owner's file and then drops the sidecar.
        _dirty = true;
        _sidecarCleanupPending = true;
        TryFlushActiveProfile();
        RunDeferredBootSeeds();
        return activeId;
    }

    /// <summary>Caller holds _lock. The restore knows the owner's whole state, so a file that is not a JSON object is moved aside (kept as .corrupt) and rewritten instead of being skipped; a file that merely cannot be opened stays where it is.</summary>
    private void SetAsideCorruptOwnerFile(string profileId)
    {
        var path = ProfileFilePath(profileId);
        try
        {
            if (SafeJsonFile.ReadText(path) is { } text)
            {
                if (TolerantJson.Parse(text, PersistenceJsonContext.Default.NexusSettings) is null)
                {
                    SetAsideUnreadable(path, text);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Caller holds _lock. Fallback when neither the memory copy nor the sidecar is usable, which a marker should make practically unreachable. A transient read failure (IO, access) throws so the hold is retried; a file that cannot be parsed or migrated is moved aside and read as missing, as the settings store does.</summary>
    private NexusSettings ReadOwnerFileOrQuarantine(string profileId)
    {
        ServiceLog.Error("[profiles] no usable hold snapshot, restoring the owner's profile from its file");
        var path = ProfileFilePath(profileId);
        // A file that cannot be opened throws, so the hold is retried; a file with some bad sections keeps what did read.
        var text = SafeJsonFile.ReadText(path);
        if (text is null)
        {
            return new NexusSettings();
        }
        // Decided from the text already read: only a file that is not a JSON object is set aside. A well-formed file whose migration fails throws, so the hold retries and the file stays.
        if (ParseProfileText(path, text, out var data) != ProfileRead.Ok)
        {
            SetAsideUnreadable(path, text);
            return new NexusSettings();
        }
        ApplyProfileMigrations(data);
        return data!;
    }

    /// <summary>Keeps a stamped copy of a file that is not a JSON object (never replacing an earlier copy) and only then removes it, so a rewrite can take its place.</summary>
    private static void SetAsideUnreadable(string path, string text)
    {
        if (LoadProblems.KeepCopy(path, text) is { } kept)
        {
            File.Delete(path);
            ServiceLog.Warn($"[profiles] {Path.GetFileName(path)} was not readable; kept at {kept} and restoring from the hold snapshot or defaults");
        }
    }

    private string SidecarPath(string profileId) => Path.Combine(_dataDir, $"profile-{profileId}.json.parked");

    /// <summary>Caller holds _lock. A failed write is retried by the flush tick; the memory copy covers meanwhile.</summary>
    private void TryWriteSidecar()
    {
        if (_ownerSnapshot is null)
        {
            return;
        }
        var profileId = _manifest.ActiveProfileId;
        try
        {
            var record = new HeldOwnerSnapshot
            {
                OwnerAccountId = Nexus.Service.Cloud.CloudLibraryOwnership.Owner(_store) ?? "",
                ProfileId = profileId,
                Snapshot = _ownerSnapshot,
            };
            WriteAtomic(SidecarPath(profileId), JsonSerializer.Serialize(record, PersistenceJsonContext.Default.HeldOwnerSnapshot));
            _sidecarUnwritten = false;
        }
        catch (Exception ex)
        {
            _sidecarUnwritten = true;
            var now = DateTimeOffset.UtcNow;
            if (now - _lastSidecarErrorAt >= TimeSpan.FromMinutes(1))
            {
                _lastSidecarErrorAt = now;
                ServiceLog.Error($"[profiles] the hold snapshot could not be written, keeping it in memory and retrying: {ex.GetType().Name}");
            }
        }
    }

    /// <summary>Caller holds _lock. The sidecar for the active profile, only if it names the persisted owner and this profile; null (logged) otherwise.</summary>
    private NexusSettings? ReadSidecar(string profileId)
    {
        try
        {
            var path = SidecarPath(profileId);
            if (!File.Exists(path))
            {
                ServiceLog.Error("[profiles] a hold is marked but its snapshot file is missing");
                return null;
            }
            var record = JsonSerializer.Deserialize(File.ReadAllText(path), PersistenceJsonContext.Default.HeldOwnerSnapshot);
            if (record is null
                || !string.Equals(record.ProfileId, profileId, StringComparison.Ordinal)
                || !string.Equals(record.OwnerAccountId, Nexus.Service.Cloud.CloudLibraryOwnership.Owner(_store), StringComparison.Ordinal))
            {
                ServiceLog.Error("[profiles] the hold snapshot does not belong to this owner and profile, ignoring it");
                return null;
            }
            return record.Snapshot;
        }
        catch (Exception ex)
        {
            ServiceLog.Error($"[profiles] the hold snapshot could not be read: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Caller holds _lock.</summary>
    private void DeleteSidecars()
    {
        _sidecarUnwritten = false;
        _sidecarCleanupPending = false;
        try
        {
            foreach (var sidecar in Directory.GetFiles(_dataDir, "profile-*.json.parked"))
            {
                File.Delete(sidecar);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[profiles] the hold snapshot file could not be removed: {ex.GetType().Name}");
        }
    }

    /// <summary>Caller holds _lock, at boot before anything can flush. A marker means live settings are untrusted and the snapshot file is the owner's state: a marker that is not the pending account is discarded from it. A pending account with no marker never got its hold started, so live is still the owner's and is saved first.</summary>
    private void SettleHoldAtBoot()
    {
        var auth = _store.Load().Auth;
        var pending = Nexus.Service.Cloud.CloudLibraryOwnership.PendingAccount(auth);
        var marker = auth?.LibraryHeldFor;
        if (marker is not null)
        {
            _ownerSnapshot = ReadSidecar(_manifest.ActiveProfileId);
            _heldFor = marker;
            if (!string.Equals(marker, pending, StringComparison.Ordinal))
            {
                try
                {
                    DiscardLocked();
                }
                catch (Exception ex)
                {
                    ServiceLog.Error($"[profiles] could not restore the owner's profile at boot, will retry: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        else if (File.Exists(SidecarPath(_manifest.ActiveProfileId)))
        {
            // An earlier restore finished in settings.json but may not have reached the owner's file.
            _dirty = true;
            _sidecarCleanupPending = true;
        }
        if (_heldFor is null && pending is not null)
        {
            _dirty = true;
            BeginHold(pending);
        }
    }

    /// <summary>Caller holds _lock.</summary>
    private void RunDeferredBootSeeds()
    {
        if (!_bootSeedsDeferred || SwapMarkerSet)
        {
            return;
        }
        _bootSeedsDeferred = false;
        RunSeedStep("deferred boot seeds", RunBootSeeds);
    }

    /// <summary>Each handler runs on its own, so one that throws cannot keep the others from hearing of the change.</summary>
    private void NotifyProfileChanged(string activeId)
    {
        foreach (var handler in ActiveProfileChanged?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try { ((Action<string>)handler)(activeId); }
            catch (Exception ex) { ServiceLog.Warn($"[profiles] active-profile handler failed: {ex.Message}"); }
        }
        foreach (var handler in OnProfileSwitched?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try { ((Action)handler)(); }
            catch (Exception ex) { ServiceLog.Warn($"[profiles] switch handler failed: {ex.Message}"); }
        }
    }

    /// <summary>Caller holds _lock.</summary>
    private void ThrowIfHeld()
    {
        // The files and live settings may still be the previous owner's until the swap finishes.
        if (SwapMarkerSet)
        {
            throw new LibraryDecisionPendingException("library_restore_pending");
        }
        // The derived check closes the window between an account change and the sync service starting the hold.
        if (Nexus.Service.Cloud.CloudLibraryOwnership.IsHidden(_store))
        {
            throw new LibraryDecisionPendingException();
        }
        // Held with nothing pending: a restore of the owner's profile has not finished yet.
        if (_heldFor is not null)
        {
            throw new LibraryDecisionPendingException("library_restore_pending");
        }
    }

    /// <summary>Throws the library-hold exception when a library change would be refused; for routes that act before they reach a mutator.</summary>
    internal void EnsureNotHeld()
    {
        lock (_lock)
        { ThrowIfHeld(); }
    }

    public void SaveActiveProfile()
    {
        lock (_lock)
        { FlushActiveProfile(); }
    }

    public void MarkDirty()
    {
        _dirty = true;
    }

    public NexusSettings? ExportProfile(string profileId)
    {
        lock (_lock)
        {
            ThrowIfHeld();
            var entry = _manifest.Profiles.FirstOrDefault(p => p.Id == profileId);
            if (entry is null)
            {
                return null;
            }

            if (profileId == _manifest.ActiveProfileId)
            {
                return ProfileSharing.ExtractShareable(_store.Load(), ReadProfileFile(profileId));
            }

            var filePath = ProfileFilePath(profileId);
            if (TryReadProfile(filePath, out var settings, out var text) != ProfileRead.Ok)
            {
                return null;
            }

            try
            {
                Nexus.Service.Lighting.PinMigration.Apply(settings);
                Nexus.Service.Lighting.SimplePatternMigration.ApplyProfile(settings);
                Nexus.Service.Panel.UsbMonitorPanelMigration.ApplyProfile(settings, _store.Load().UsbMonitorPanelPairs);
                Nexus.Service.Lighting.AnimateSimpleMigration.ApplyProfile(settings, _store.Load().Ui.LightingDashboardMode);
                if (settings is not null)
                {
                    HealSmbusIds(filePath, settings, text);
                }
                return settings is null ? null : ProfileSharing.ExtractShareable(settings);
            }
            catch { return null; }
        }
    }

    public string? ExportProfileJson(string profileId, Dictionary<string, Dictionary<string, JsonElement>>? appData = null, string? installDigest = null, DeviceWiring? deviceWiring = null)
    {
        var data = ExportProfile(profileId);
        if (data is null)
        {
            return null;
        }

        string name;
        lock (_lock)
        {
            name = _manifest.Profiles.FirstOrDefault(p => p.Id == profileId)?.Name ?? "Default";
        }

        var wrapper = new ProfileExport { Name = name, Settings = data, AppData = appData, InstallDigest = installDigest, DeviceWiring = deviceWiring };
        return JsonSerializer.Serialize(wrapper, PersistenceJsonContext.Default.ProfileExport);
    }

    /// <summary>Same payload ExportProfileJson serializes, returned as an object so callers (CloudProfileSyncService) can hash/transmit it without a round-trip through JSON text.</summary>
    public ProfileExport? ExportProfileForSync(string profileId)
    {
        // Settings and sections that could not be read hold defaults; pushing them would replace the good copy in the cloud.
        lock (_lock)
        {
            // A non-active profile's payload is its own file; only the active one also reads the live settings.
            if ((profileId == _manifest.ActiveProfileId && (_store.SavingStopped || _store.Load().Unread is { Count: > 0 }))
                || ReadProfileFile(profileId)?.Unread is { Count: > 0 })
            {
                return null;
            }
        }
        var data = ExportProfile(profileId);
        if (data is null)
        {
            return null;
        }

        string name;
        lock (_lock)
        {
            name = _manifest.Profiles.FirstOrDefault(p => p.Id == profileId)?.Name ?? "Default";
        }

        return new ProfileExport { Name = name, Settings = data };
    }

    /// <summary>
    /// Create-or-overwrite a profile under a caller-supplied id (the cloud
    /// profileId), instead of generating a new one. Used only by the cloud
    /// profile-sync pull path so a profile pulled from the account keeps the
    /// same id on every machine. Throws when creating would exceed
    /// <see cref="MaxProfiles"/>; overwriting an existing id never counts
    /// against the cap. If the overwritten id is the active profile, the
    /// in-memory settings and engines are re-baselined the same way a profile
    /// switch is, so a stale in-memory copy can't clobber the pulled file on
    /// the next flush. A name colliding with a different local profile is
    /// auto-suffixed ("(2)", "(3)", ...) rather than rejected, since a sync
    /// pull must not fail the sync loop; the suffixed name pushes back on the
    /// profile's next sync.
    /// </summary>
    internal ProfileEntry ImportProfileWithId(string id, string name, NexusSettings data, bool absorbPanelLooks = false,
        Action<NexusSettings>? beforeWrite = null)
    {
        Nexus.Service.Lighting.PinMigration.Apply(data);
        Nexus.Service.Lighting.SimplePatternMigration.ApplyProfile(data);
        Nexus.Service.Panel.UsbMonitorPanelMigration.ApplyProfile(data, _store.Load().UsbMonitorPanelPairs);
        Nexus.Service.Lighting.AnimateSimpleMigration.ApplyProfile(data, _store.Load().Ui.LightingDashboardMode);
        var trimmedName = string.IsNullOrWhiteSpace(name) ? "Imported" : name.Trim();
        bool reactivate;
        var panelsAdded = false;
        ProfileEntry entry;
        lock (_lock)
        {
            ThrowIfHeld();
            data.Auth = null;
            data.PrimaryProfileId = null;
            data.SharedCategories = new List<string>();
            data.AiIntegration = new AiIntegrationSettings();

            var existing = _manifest.Profiles.FirstOrDefault(p => p.Id == id);
            var now = DateTimeOffset.UtcNow.ToString("o");
            var uniqueName = NextAvailableName(trimmedName, candidate =>
                _manifest.Profiles.Any(p => p.Id != id && string.Equals(p.Name, candidate, StringComparison.OrdinalIgnoreCase)));

            if (existing is null)
            {
                if (_manifest.Profiles.Count >= MaxProfiles)
                {
                    throw new InvalidOperationException("Maximum number of profiles reached.");
                }
                entry = new ProfileEntry { Id = id, Name = uniqueName, CreatedAt = now, UpdatedAt = now };
                _manifest.Profiles.Add(entry);
            }
            else
            {
                existing.Name = uniqueName;
                existing.UpdatedAt = now;
                entry = existing;
            }

            beforeWrite?.Invoke(data);
            var importedPanels = absorbPanelLooks ? ShareImportedPanels(data) : null;
            var json = JsonSerializer.Serialize(data, PersistenceJsonContext.Default.NexusSettings);
            SafeJsonFile.Write(ProfileFilePath(id), json);
            SaveManifest();

            reactivate = id == _manifest.ActiveProfileId;
            if (reactivate)
            {
                LoadProfileIntoSettings(id);
                _dirty = false;
            }
            panelsAdded = MergeImportedPanels(importedPanels, entry.Name);
        }

        if (reactivate)
        {
            OnProfileSwitched?.Invoke();
        }
        else if (panelsAdded)
        {
            PanelsChanged?.Invoke();
        }

        return entry;
    }

    /// <summary>
    /// Copies profiles.json and every profile-*.json into a fresh timestamped
    /// directory under profiles-archive/, without touching the live library.
    /// Safety net before <see cref="ReplaceLibrary"/> discards the current
    /// library on a cloud account switch. Flushes the active profile first so
    /// the archive reflects the latest in-memory edits.
    /// </summary>
    internal string ArchiveLibrary()
    {
        lock (_lock)
        {
            FlushActiveProfile();

            var archiveDir = Path.Combine(_dataDir, "profiles-archive", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(archiveDir);

            var manifestPath = ManifestPath();
            if (File.Exists(manifestPath))
            {
                File.Copy(manifestPath, Path.Combine(archiveDir, Path.GetFileName(manifestPath)), overwrite: true);
            }
            foreach (var entry in _manifest.Profiles)
            {
                var src = ProfileFilePath(entry.Id);
                if (File.Exists(src))
                {
                    File.Copy(src, Path.Combine(archiveDir, Path.GetFileName(src)), overwrite: true);
                }
            }
            // The owner's edits that only a hold parked are newer than its file: archive them as that profile.
            if (_heldFor is not null && _ownerSnapshot is { } parked)
            {
                File.WriteAllText(
                    Path.Combine(archiveDir, Path.GetFileName(ProfileFilePath(_manifest.ActiveProfileId))),
                    JsonSerializer.Serialize(parked, PersistenceJsonContext.Default.NexusSettings));
            }
            return archiveDir;
        }
    }

    /// <summary>
    /// Wholesale library replace: deletes every current profile file and
    /// manifest entry, then writes the given set (ids preserved) as the new
    /// library. Used only for a cloud account switch pulling in the incoming
    /// account's profiles - callers must archive first via
    /// <see cref="ArchiveLibrary"/>. An empty set falls back to a fresh
    /// Default profile so the service never ends up with zero profiles.
    /// PrimaryProfileId is reset since it may reference a profile id that no
    /// longer exists, and every assignment is cleared for the same reason.
    /// A shared category stays shared only when every incoming profile already
    /// holds an identical value for it (see <see cref="SurvivingSharedCategories"/>),
    /// so no incoming data is overwritten.
    /// </summary>
    internal void ReplaceLibrary(IReadOnlyList<(string Id, string Name, NexusSettings Data)> profiles)
    {
        StageLibrary(profiles);
        ApplyStagedLibrary();
    }

    /// <summary>Applies one staged profile's app data; set by the sync service, so a swap that staged app data cannot finish without it.</summary>
    internal Action<string, Dictionary<string, Dictionary<string, JsonElement>>>? StagedAppDataApplier { get; set; }

    private bool SwapMarkerSet => _store.Load().Auth?.LibrarySwapPending is not null;

    private bool StagedAppDataPresent() => File.Exists(Path.Combine(StagingDir(), "app-data.json"));

    private DateTimeOffset _lastSwapErrorAt = DateTimeOffset.MinValue;

    private void LogSwapError(string message)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastSwapErrorAt >= TimeSpan.FromMinutes(1))
        {
            _lastSwapErrorAt = now;
            ServiceLog.Error(message);
        }
    }

    internal bool LockHeldByCurrentThread => Monitor.IsEntered(_lock);

    /// <summary>Runs <paramref name="action"/> under the manager's lock, so the flush tick cannot act on a half-made owner change.</summary>
    internal void RunLocked(Action action)
    {
        lock (_lock)
        {
            action();
        }
    }

    /// <summary>Retries an unfinished swap; true once none is pending. Does nothing without the marker, so it cannot swap a library whose owner change was never stored.</summary>
    internal bool TryCompleteStagedSwap()
    {
        if (!SwapMarkerSet)
        {
            return true;
        }
        try
        {
            ApplyStagedLibrary(onlyWithMarker: true);
            return !SwapMarkerSet;
        }
        catch (Exception ex)
        {
            LogSwapError($"[profiles] the pending library swap could not finish, will retry: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    internal const string StagingDirName = "profiles-staging";

    private string StagingDir() => Path.Combine(_dataDir, StagingDirName);

    /// <summary>
    /// Writes the incoming library, fully normalized, into the staging directory (atomic, fsynced
    /// files plus its manifest) without touching the live library, so a caller can record its
    /// intent before <see cref="ApplyStagedLibrary"/> swaps the files in. An empty set stages a
    /// fresh Default profile; names are deduped in ascending profileId order so the lower id keeps
    /// the plain name.
    /// </summary>
    internal void StageLibrary(IReadOnlyList<(string Id, string Name, NexusSettings Data)> profiles, IReadOnlyDictionary<string, Dictionary<string, Dictionary<string, JsonElement>>>? appData = null)
    {
        lock (_lock)
        {
            var dir = StagingDir();
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
            Directory.CreateDirectory(dir);
            var manifest = new ProfileManifest();
            if (profiles.Count == 0)
            {
                var def = CreateDefaultProfile();
                manifest.Profiles.Add(def);
                WriteAtomic(Path.Combine(dir, $"profile-{def.Id}.json"), JsonSerializer.Serialize(new NexusSettings(), PersistenceJsonContext.Default.NexusSettings));
            }
            else
            {
                var limited = profiles.Take(MaxProfiles).ToList();
                var uniqueNames = new Dictionary<string, string>();
                var takenNames = new List<string>();
                foreach (var p in limited.OrderBy(p => p.Id, StringComparer.Ordinal))
                {
                    var trimmed = string.IsNullOrWhiteSpace(p.Name) ? "Imported" : p.Name.Trim();
                    var unique = NextAvailableName(trimmed, name =>
                        takenNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)));
                    takenNames.Add(unique);
                    uniqueNames[p.Id] = unique;
                }

                foreach (var (id, _, data) in limited)
                {
                    Nexus.Service.Lighting.PinMigration.Apply(data);
                    Nexus.Service.Lighting.SimplePatternMigration.ApplyProfile(data);
                    Nexus.Service.Panel.UsbMonitorPanelMigration.ApplyProfile(data, _store.Load().UsbMonitorPanelPairs);
                    Nexus.Service.Lighting.AnimateSimpleMigration.ApplyProfile(data, _store.Load().Ui.LightingDashboardMode);
                    data.Auth = null;
                    data.PrimaryProfileId = null;
                    data.SharedCategories = new List<string>();
                    data.AiIntegration = new AiIntegrationSettings();
                    var now = DateTimeOffset.UtcNow.ToString("o");
                    manifest.Profiles.Add(new ProfileEntry { Id = id, Name = uniqueNames[id], CreatedAt = now, UpdatedAt = now });
                    WriteAtomic(Path.Combine(dir, $"profile-{id}.json"), JsonSerializer.Serialize(data, PersistenceJsonContext.Default.NexusSettings));
                }
            }
            manifest.ActiveProfileId = manifest.Profiles[0].Id;
            if (appData is { Count: > 0 })
            {
                WriteAtomic(Path.Combine(dir, "app-data.json"), JsonSerializer.Serialize(
                    new Dictionary<string, Dictionary<string, Dictionary<string, JsonElement>>>(appData),
                    PersistenceJsonContext.Default.DictionaryStringDictionaryStringDictionaryStringJsonElement));
            }
            WriteAtomic(Path.Combine(dir, "profiles.json"), JsonSerializer.Serialize(manifest, PersistenceJsonContext.Default.ProfileManifest));
        }
    }

    private static void WriteStagedText(string path, string text)
    {
        SafeJsonFile.Write(path, text);
        LoadProblems.NoteWritten(path, text);
    }

    /// <summary>Caller holds _lock. Replaces the library files with the staged ones; safe to run again after a crash at any point. Null when nothing is staged.</summary>
    private ProfileManifest? SwapStagedFiles()
    {
        var dir = StagingDir();
        var stagedManifest = Path.Combine(dir, "profiles.json");
        if (!File.Exists(stagedManifest))
        {
            return null;
        }
        var manifest = JsonSerializer.Deserialize(File.ReadAllText(stagedManifest), PersistenceJsonContext.Default.ProfileManifest) ?? new ProfileManifest();
        // With their last good copies and temp files, so none of the outgoing library comes back as an incoming profile's.
        foreach (var old in Directory.GetFiles(_dataDir, "profile-*"))
        {
            if (old.EndsWith(".json", StringComparison.Ordinal))
            {
                SafeJsonFile.Delete(old);
            }
            else if (old.EndsWith(".json.bak", StringComparison.Ordinal) || old.EndsWith(".json.tmp", StringComparison.Ordinal))
            {
                SafeJsonFile.Delete(old[..^4]);
            }
        }
        foreach (var staged in Directory.GetFiles(dir, "profile-*.json"))
        {
            WriteStagedText(Path.Combine(_dataDir, Path.GetFileName(staged)), File.ReadAllText(staged));
        }
        WriteManifest(File.ReadAllText(stagedManifest));
        // The write kept the outgoing list as the last good copy; restored, it would list the outgoing library again.
        try
        {
            SafeJsonFile.DeleteLastGood(ManifestPath());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServiceLog.Warn($"[profiles] the outgoing list's last good copy could not be removed after a library swap ({ex.GetType().Name}); it stays until a later list write can replace it");
        }
        // The manifest on disk is the staged one now, so it is known and safe to write again.
        _manifestUnreadable = false;
        return manifest;
    }

    /// <summary>Caller holds _lock. True when the staged app data (if any) is applied; false while no applier is set yet. A throw leaves the marker for the retry.</summary>
    private bool ApplyStagedAppData()
    {
        var path = Path.Combine(StagingDir(), "app-data.json");
        if (!File.Exists(path))
        {
            return true;
        }
        if (StagedAppDataApplier is not { } applier)
        {
            return false;
        }
        var staged = JsonSerializer.Deserialize(File.ReadAllText(path), PersistenceJsonContext.Default.DictionaryStringDictionaryStringDictionaryStringJsonElement) ?? new();
        foreach (var (profileId, bundle) in staged)
        {
            applier(profileId, bundle);
        }
        return true;
    }

    /// <summary>Caller holds _lock. The swap is done: the intent marker goes first, then the staging directory.</summary>
    private void FinishSwap()
    {
        if (_store.Load().Auth?.LibrarySwapPending is not null)
        {
            _store.Update(s => s.Auth!.LibrarySwapPending = null);
        }
        // Staging stays until the cleared marker is durable, even if another path cleared it in memory first: a crash before then redoes the swap, which is safe, instead of hiding the library for good.
        if (!_store.TryFlushNow())
        {
            return;
        }
        try
        {
            if (Directory.Exists(StagingDir()))
            {
                Directory.Delete(StagingDir(), recursive: true);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[profiles] the staging directory could not be removed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Swaps the staged library in as the live one: archive first (the caller's job), then files,
    /// live settings and events. A second call after the swap finished does nothing.
    /// </summary>
    internal void ApplyStagedLibrary(bool onlyWithMarker = false)
    {
        using var cause = Cooling.CoolingChangeCause.Begin(Cooling.CoolingChangeCause.CloudSync);
        string activeAfter;
        lock (_lock)
        {
            // A retry must not swap a library whose owner change was never stored or has been undone since it looked.
            if (onlyWithMarker && !SwapMarkerSet)
            {
                return;
            }
            if (SwapStagedFiles() is not { } manifest)
            {
                // Marker set with no staging is not a finished swap: stay hidden rather than guess whose files these are.
                if (SwapMarkerSet)
                {
                    LogSwapError("[profiles] a library swap is pending but its staging directory is missing; the library stays hidden");
                }
                return;
            }
            var fromLibrary = ActiveEntryForLog();
            _manifest = manifest;
            LogSwitch(fromLibrary, ActiveEntryForLog(), "cloud-library");
            LoadProfileIntoSettings(_manifest.ActiveProfileId);
            var surviving = SurvivingSharedCategories(_store.Load().SharedCategories.ToList(), ReadLibraryFiles(_manifest));
            _store.Update(s =>
            {
                s.PrimaryProfileId = _manifest.ActiveProfileId;
                s.SharedCategories = surviving;
                s.ProfileAssignments = new List<ProfileAssignment>();
                s.LastUnassignedProfileId = null;
            });
            _dirty = false;
            // The snapshot was archived with the old library; the marker stays until the answer commits.
            _ownerSnapshot = null;
            DeleteSidecars();
            if (ApplyStagedAppData())
            {
                FinishSwap();
                RunDeferredBootSeeds();
            }
            activeAfter = _manifest.ActiveProfileId;
        }

        try { LibraryReplaced?.Invoke(); }
        catch (Exception ex) { Console.Error.WriteLine($"[profiles] library handler failed: {ex.Message}"); }
        ActiveProfileChanged?.Invoke(activeAfter);
        OnProfileSwitched?.Invoke();
    }

    /// <summary>Caller holds _lock. The profile files now on disk for <paramref name="manifest"/>, as the incoming library the shared-category check compares.</summary>
    private IReadOnlyList<NexusSettings> ReadLibraryFiles(ProfileManifest manifest) =>
        manifest.Profiles.Select(p => ReadProfileFile(p.Id)).OfType<NexusSettings>().ToList();

    /// <summary>
    /// The categories of <paramref name="wanted"/> that every incoming profile already holds an
    /// identical value for. When none survive, Device is kept if its values are identical.
    /// </summary>
    private static List<string> SurvivingSharedCategories(IReadOnlyList<string> wanted, IReadOnlyList<NexusSettings> incoming)
    {
        bool Identical(string category)
        {
            string? first = null;
            foreach (var data in incoming)
            {
                var json = CategoryJson(data, category);
                first ??= json;
                if (json != first)
                {
                    return false;
                }
            }
            return true;
        }

        var kept = ProfileSharing.InAllOrder(wanted).Where(Identical).ToList();
        if (kept.Count == 0 && Identical(ProfileSharing.Device))
        {
            kept.Add(ProfileSharing.Device);
        }
        return kept;
    }

    private static string CategoryJson(NexusSettings data, string category)
    {
        var probe = new NexusSettings();
        ProfileSharing.WriteCategory(probe, data, category);
        return JsonSerializer.Serialize(probe, PersistenceJsonContext.Default.NexusSettings);
    }

    public bool IsCategoryShared(string category) => _store.Load().SharedCategories.Contains(category);

    /// <summary>True when Device is shared and <paramref name="data"/> holds other Deck keys or keyboard settings than the live shared value.</summary>
    public bool DeviceDiffersFromShared(NexusSettings data)
    {
        var live = _store.Load();
        return live.SharedCategories.Contains(ProfileSharing.Device)
            && CategoryJson(data, ProfileSharing.Device) != CategoryJson(live, ProfileSharing.Device);
    }

    /// <summary>Caller holds the lock. Per-profile first flushes so every profile file keeps the shared value it holds, then stops sharing Device when the file's value differs.</summary>
    private void ApplySharedDevice(NexusSettings data, SharedDeviceImport device)
    {
        var live = _store.Load();
        if (device == SharedDeviceImport.TakeShared)
        {
            ProfileSharing.WriteCategory(data, live, ProfileSharing.Device);
        }
        else if (device == SharedDeviceImport.MakePerProfile && DeviceDiffersFromShared(data))
        {
            FlushActiveProfile();
            _store.Update(s => s.SharedCategories.Remove(ProfileSharing.Device));
            ServiceLog.Info("[profiles] import keeps the file's Deck keys, Device is now per-profile");
        }
    }

    /// <summary>With Panels shared the imported file takes the live shared copy and the imported looks are returned for <see cref="MergeImportedPanels"/>; null when Panels is per-profile. Caller holds the lock.</summary>
    private NexusSettings? ShareImportedPanels(NexusSettings data)
    {
        var live = _store.Load();
        if (!live.SharedCategories.Contains(ProfileSharing.Panels))
        {
            return null;
        }
        var imported = new NexusSettings { PanelDevices = new Dictionary<string, Nexus.Service.Models.Panel.PanelDeviceRecord>(data.PanelDevices), HasPanelsData = data.HasPanelsData };
        // Entries for live panels would read as predecessors of the live records; the rest stay as absent-panel records.
        PanelProfileData.DropMatched(data, live);
        ProfileSharing.WriteCategory(data, live, ProfileSharing.Panels);
        return imported;
    }

    /// <summary>Adds the imported looks as presets on the matching live panels once the profile file is written, and flushes so every profile file holds them. Caller holds the lock.</summary>
    private bool MergeImportedPanels(NexusSettings? imported, string profileName)
    {
        if (imported is null)
        {
            return false;
        }
        var added = false;
        var skipped = 0;
        _store.Update(s => added = PanelProfileData.MergeImportedLooks(s, imported, profileName, out skipped));
        if (skipped > 0)
        {
            Nexus.Service.Platform.ServiceLog.Warn($"[profiles] imported panel looks over the preset cap were skipped: {skipped}");
        }
        if (added)
        {
            FlushActiveProfile();
        }
        return added;
    }

    /// <param name="beforeWrite">Runs on <paramref name="data"/> under the lock, once nothing can refuse the import and before anything is written.</param>
    public ProfileEntry ImportProfile(string name, NexusSettings data, bool replaceExisting = false, Action<NexusSettings>? beforeWrite = null,
        SharedDeviceImport device = SharedDeviceImport.Unchanged)
    {
        Nexus.Service.Lighting.PinMigration.Apply(data);
        Nexus.Service.Lighting.SimplePatternMigration.ApplyProfile(data);
        Nexus.Service.Panel.UsbMonitorPanelMigration.ApplyProfile(data, _store.Load().UsbMonitorPanelPairs);
        Nexus.Service.Lighting.AnimateSimpleMigration.ApplyProfile(data, _store.Load().Ui.LightingDashboardMode);
        bool reactivate = false;
        var panelsAdded = false;
        NexusSettings? importedPanels = null;
        ProfileEntry entry;
        lock (_lock)
        {
            ThrowIfHeld();
            data.Auth = null;
            data.PrimaryProfileId = null;
            data.SharedCategories = new List<string>();
            data.AiIntegration = new AiIntegrationSettings();

            var trimmed = (name ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                trimmed = "Imported";
            }

            var existing = _manifest.Profiles.FirstOrDefault(p =>
                string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            var now = DateTimeOffset.UtcNow.ToString("o");

            if (existing is not null)
            {
                if (!replaceExisting)
                {
                    throw new ProfileNameConflictException(trimmed);
                }

                ApplySharedDevice(data, device);
                beforeWrite?.Invoke(data);

                // Overwrite in place: keep the id, manifest position and
                // CreatedAt so active/Primary references and the reorder
                // list stay valid; adopt the imported name's casing.
                existing.Name = trimmed;
                existing.UpdatedAt = now;
                importedPanels = ShareImportedPanels(data);
                var replaceJson = JsonSerializer.Serialize(data, PersistenceJsonContext.Default.NexusSettings);
                SafeJsonFile.Write(ProfileFilePath(existing.Id), replaceJson);
                SaveManifest();

                // Overwriting the active profile: re-baseline in-memory
                // settings from the imported file so the next flush can't
                // clobber it, then let the caller re-apply the engines.
                reactivate = existing.Id == _manifest.ActiveProfileId;
                if (reactivate)
                {
                    LoadProfileIntoSettings(existing.Id);
                    _dirty = false;
                }
                entry = existing;
                panelsAdded = MergeImportedPanels(importedPanels, trimmed);
            }
            else
            {
                if (_manifest.Profiles.Count >= MaxProfiles)
                {
                    throw new InvalidOperationException("Maximum number of profiles reached.");
                }

                ApplySharedDevice(data, device);
                beforeWrite?.Invoke(data);

                var id = Guid.NewGuid().ToString("N")[..8];
                entry = new ProfileEntry { Id = id, Name = trimmed, CreatedAt = now, UpdatedAt = now };

                importedPanels = ShareImportedPanels(data);
                var json = JsonSerializer.Serialize(data, PersistenceJsonContext.Default.NexusSettings);
                SafeJsonFile.Write(ProfileFilePath(id), json);

                _manifest.Profiles.Add(entry);
                SaveManifest();
                panelsAdded = MergeImportedPanels(importedPanels, trimmed);
            }
        }

        if (reactivate)
        {
            OnProfileSwitched?.Invoke();
        }
        else if (panelsAdded)
        {
            PanelsChanged?.Invoke();
        }

        return entry;
    }

    public ProfileEntry ImportProfileJson(string json, bool replaceExisting = false)
    {
        var (name, data) = ParseProfileJson(json);
        return ImportSettings(name, data, replaceExisting);
    }

    /// <summary>The name and settings of a profile file, wrapped or bare.</summary>
    internal static (string Name, NexusSettings Data) ParseProfileJson(string json)
    {
        // Imported profile JSON could be v1 shape from an older export.
        var wrapper = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.ProfileExport);
        if (wrapper?.Settings is not null)
        {
            DropNullPanelEntries(wrapper.Settings);
            return (wrapper.Name ?? "Imported", wrapper.Settings);
        }

        var data = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings)
                   ?? throw new InvalidOperationException("Invalid profile data.");
        DropNullPanelEntries(data);
        return ("Imported", data);
    }

    /// <summary>Imports parsed file settings: <see cref="ImportProfile"/> after the untrusted-value clamps.</summary>
    internal ProfileEntry ImportSettings(string name, NexusSettings data, bool replaceExisting, Action<NexusSettings>? beforeWrite = null,
        SharedDeviceImport device = SharedDeviceImport.Unchanged)
    {
        SanitizeShaderParams(data);
        return ImportProfile(name, data, replaceExisting, beforeWrite, device);
    }

    // A hand-edited file can null these, and every panel walk, a later profile switch included, reads them.
    private static void DropNullPanelEntries(NexusSettings data)
    {
        data.PanelDevices ??= new();
        foreach (var id in data.PanelDevices.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList())
        {
            data.PanelDevices.Remove(id);
        }
        foreach (var record in data.PanelDevices.Values)
        {
            record.Presets?.RemoveAll(p => p is null);
        }
    }

    /// <summary>
    /// Clamp every stored animate/static state's shader params against the
    /// effect's authored spec, so a hand-edited profile export can't carry a
    /// value that renders outside the range the shader was built for.
    /// </summary>
    private static void SanitizeShaderParams(NexusSettings data)
    {
        var lighting = data.Lighting;
        if (lighting is null)
        {
            return;
        }
        if (lighting.Animate is { } animate)
        {
            foreach (var (effect, state) in animate.States)
            {
                if (state is not null)
                {
                    Nexus.Service.Lighting.Engine.Gpu.ShaderParamSpec.Sanitize(effect, state);
                }
            }
            foreach (var (effect, bundle) in animate.Templates)
            {
                if (bundle?.Slots is null)
                {
                    continue;
                }
                foreach (var slot in bundle.Slots)
                {
                    if (slot is not null)
                    {
                        Nexus.Service.Lighting.Engine.Gpu.ShaderParamSpec.Sanitize(effect, slot);
                    }
                }
            }
        }
        if (lighting.Static is { } staticSettings)
        {
            foreach (var (effect, state) in staticSettings.States)
            {
                if (state is not null)
                {
                    Nexus.Service.Lighting.Engine.Gpu.ShaderParamSpec.Sanitize(effect, state);
                }
            }
        }
    }

    internal void FlushNow()
    {
        lock (_lock)
        { TryFlushActiveProfile(); }
    }

    public void Dispose()
    {
        _flushTimer?.Dispose();
        lock (_lock)
        { TryFlushActiveProfile(); }
    }

    /// <summary>Throws <see cref="ProfileNameConflictException"/> when trimmedName (case-insensitive) is already used by a profile other than excludeProfileId.</summary>
    private void EnsureNameAvailable(string trimmedName, string? excludeProfileId)
    {
        if (_manifest.Profiles.Any(p => p.Id != excludeProfileId
            && string.Equals(p.Name, trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ProfileNameConflictException(trimmedName);
        }
    }

    /// <summary>Returns baseName, or the first "baseName (N)" variant (N starting at 2) for which isTaken returns false.</summary>
    /// <summary>
    /// First free "<c>name</c>", "<c>name (2)</c>", "<c>name (3)</c>"... An
    /// existing trailing "(n)" on the input is PARSED, not appended to: a name
    /// that already reads "Default (2)" becomes "Default (3)". Appending blindly
    /// is what produced "Default (2) (2)" when two machines round-tripped a
    /// renamed profile through cloud sync.
    /// </summary>
    private static string NextAvailableName(string baseName, Func<string, bool> isTaken)
    {
        if (!isTaken(baseName))
        {
            return baseName;
        }

        var stem = baseName;
        var suffix = 2;
        var match = TrailingCounter().Match(baseName);
        if (match.Success && int.TryParse(match.Groups[2].Value, out var parsed) && parsed >= 2)
        {
            stem = match.Groups[1].Value;
            suffix = parsed + 1;
        }

        string candidate;
        do
        {
            candidate = $"{stem} ({suffix})";
            suffix++;
        } while (isTaken(candidate));
        return candidate;
    }

    [GeneratedRegex(@"^(.*?)\s*\((\d+)\)$")]
    private static partial Regex TrailingCounter();

    private ProfileEntry CreateDefaultProfile()
    {
        var now = DateTimeOffset.UtcNow.ToString("o");
        return new ProfileEntry
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = "Default",
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private void FlushActiveProfile()
    {
        // Held edits stay live and unsaved; Keep saves them, DiscardHeldEdits drops them. While a swap is unfinished live settings may be the previous owner's and reach no profile file.
        if (_heldFor is not null || SwapMarkerSet)
        {
            return;
        }
        // Live settings are defaults then, not what the user saved.
        if (string.IsNullOrEmpty(_manifest.ActiveProfileId) || _store.SavingStopped)
        {
            return;
        }

        SaveProfileFile(_manifest.ActiveProfileId);

        // Eager-copy model: every profile's JSON physically holds the same
        // value for shared categories. After flushing the active profile,
        // propagate shared sections to every other profile's JSON so they
        // stay in sync. No routing layer on load - whatever's on disk is
        // the truth for every profile.
        var settings = _store.Load();
        if (settings.SharedCategories.Count > 0)
        {
            foreach (var entry in _manifest.Profiles)
            {
                if (entry.Id == _manifest.ActiveProfileId)
                {
                    continue;
                }
                UpdateProfileFile(entry.Id, settings.SharedCategories, settings);
            }
        }

        var activeEntry = _manifest.Profiles.FirstOrDefault(p => p.Id == _manifest.ActiveProfileId);
        if (activeEntry != null)
        {
            activeEntry.UpdatedAt = DateTimeOffset.UtcNow.ToString("o");
            SaveManifest();
        }

        _dirty = false;
        if (_sidecarCleanupPending)
        {
            DeleteSidecars();
        }
    }

    internal void FlushIfDirty()
    {
        if (SwapMarkerSet)
        {
            TryCompleteStagedSwap();
        }
        if (!_dirty && !_sidecarUnwritten)
        {
            return;
        }

        lock (_lock)
        {
            if (_sidecarUnwritten && _heldFor is not null)
            {
                TryWriteSidecar();
            }
            TryFlushActiveProfile();
        }
    }

    // A profile file held open without delete sharing past AtomicJsonFile's
    // short retry fails the write; _dirty stays set, so the next tick retries.
    private void TryFlushActiveProfile()
    {
        try
        {
            FlushActiveProfile();
            _flushFailing = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_flushFailing)
                ServiceLog.Warn($"[profiles] flush failed, retrying: {ex.GetType().Name}: {ex.Message}");
            _flushFailing = true;
        }
    }

    private void SaveProfileFile(string profileId)
    {
        // Eager-copy model: every profile's JSON holds the full state. Shared
        // sections happen to be identical across profiles because the flush +
        // propagate step keeps them in sync, but each file is a complete
        // standalone snapshot.
        UpdateProfileFile(profileId, ProfileSharing.All, _store.Load());
    }

    private void LoadProfileIntoSettings(string profileId, NexusSettings? preRead = null)
    {
        // Profile JSONs only carry per-profile data (Lighting, Cooling,
        // Device, Theme, Dashboard and Panels). Hardware-bound state (Y70,
        // Devices apart from the cooler display content Panels carries, panel
        // identity and hardware settings, every Panel* field on Ui, the OS
        // tray/status toggles) lives at NexusSettings root and follows the
        // device, not the active profile - so we do not copy those sections
        // from the profile file. They keep whatever the canonical
        // settings.json already loaded into in-memory.
        var data = preRead ?? ReadProfileFile(profileId);
        if (data == null)
        {
            return;
        }

        _store.Update(s =>
        {
            // The record id, not the marker: an empty-layout profile sets the marker without handing anything over.
            var overlayWasMigrated = s.Overlay.MigratedRecordId is not null;
            Nexus.Service.Lighting.PinMigration.Apply(data);
            s.Lighting = data.Lighting ?? new LightingSettings { FreeRotationLayouts = true };
            Nexus.Service.Lighting.Rgb.Msi761JafRemovedMigration.ApplyLightingForMigratedDevices(
                s.Lighting, s.Devices.Msi761JafRemovedRemapped);
            // Pre-v10 profile files (local, imported, or cloud-synced) carry
            // fully materialized template dicts and dense activation states;
            // re-prune both on apply so they don't re-inflate settings.json
            // and shadow future default-look changes.
            if (s.Lighting.Animate is { } animate)
            {
                animate.Templates = Nexus.Service.Lighting.AnimateTemplateDefaults.Prune(animate.Templates);
                Nexus.Service.Lighting.AnimateTemplateDefaults.PruneStates(animate);
            }
            // Profile files never pass through JsonConfigStore.Migrate, so a
            // profile saved before free rotation unswaps its quarter-turned
            // layouts here, under the store lock (idempotent).
            Nexus.Service.Lighting.LayoutRotationMigration.Apply(s.Lighting);
            Nexus.Service.Lighting.RemovedSyncModes.Apply(s.Lighting);
            Nexus.Service.Lighting.SimplePatternMigration.Apply(s.Lighting, shiftSlots: false);
            s.Cooling = data.Cooling ?? new CoolingSettings();

            // Theme + Dashboard categories now live in dedicated top-level
            // blocks (Theme, Monitoring, Overlay, Panel.DashboardLayout +
            // Panel.DashboardGaugeGradient) - no
            // need to gate on `data.Ui` since that block is now reduced to
            // residual flags. Always copy both categories.
            ProfileSharing.ApplyCategory(s, data, ProfileSharing.Theme);
            ProfileSharing.ApplyCategory(s, data, ProfileSharing.Dashboard);
            Nexus.Service.Panel.DesktopWidgetsMigration.MarkLaterProfile(s, overlayWasMigrated);
            ProfileSharing.ApplyCategory(s, data, ProfileSharing.Device);
            // Panels copies looks onto the matching LIVE panel records only, never
            // adding or removing one, so the file's stripped entries cannot replace
            // identity or hardware settings. Before the layout migrations below, so
            // they walk the copied layouts.
            ProfileSharing.ApplyCategory(s, data, ProfileSharing.Panels);

            // Pre-v11 profiles carry widget types under the legacy
            // marketplace: prefix; rewrite after the category copies so the
            // applied layout keeps resolving (idempotent).
            Nexus.Service.Widgets.AppPrefixMigration.Apply(s);

            // Profile files never pass through JsonConfigStore.Migrate either
            // (see the LayoutRotationMigration call above): a pre-v18 profile's
            // Device category carries per-serial LegacyDeck/LegacyPresets, and
            // its Dashboard category can carry deck widgets with inline
            // config.deck. Idempotent - a no-op on an already-migrated profile.
            Nexus.Service.Deck.DeckModesMigration.Apply(s);
            Nexus.Service.Deck.DeckPanelPageTargets.ClearDuplicates(s);
        });
        ProfileLoaded?.Invoke();
    }

    /// <summary>
    /// A panel record's display fingerprint was just recorded or changed: every other profile file holding
    /// that record id gets its match key (and nothing else), so the record can be re-matched by fingerprint
    /// after it is recreated. The active profile re-saves itself on the store change.
    /// </summary>
    public void StampFingerprintKeys(IReadOnlyList<string> recordIds)
    {
        lock (_lock)
        {
            // The owner's profile files are not written during a hold or an unfinished swap.
            if (_heldFor is not null || SwapMarkerSet)
            {
                return;
            }
            var live = _store.Load().PanelDevices;
            foreach (var entry in _manifest.Profiles)
            {
                if (entry.Id == _manifest.ActiveProfileId || ReadProfileFile(entry.Id) is not { } file)
                {
                    continue;
                }
                var changed = false;
                foreach (var id in recordIds)
                {
                    if (live.TryGetValue(id, out var record)
                        && file.PanelDevices.TryGetValue(id, out var saved)
                        && PanelProfileData.FingerprintKey(record.DisplayFingerprint) is { } key
                        && saved.FingerprintKey != key)
                    {
                        saved.FingerprintKey = key;
                        PanelProfileData.CollapseKey(file, id);
                        changed = true;
                    }
                }
                if (changed)
                {
                    WriteProfile(ProfileFilePath(entry.Id), file);
                }
            }
        }
    }

    /// <summary>
    /// A display-bound record was just allocated or re-enabled. When its look is still the default and the
    /// active profile holds a saved entry for the same monitor, that look applies to the live record now.
    /// </summary>
    public bool AdoptSavedLook(string recordId)
    {
        // Read and apply under the lock a switch holds, so the file read is the active profile's when it lands.
        var adopted = false;
        if (!_store.Load().PanelDevices.TryGetValue(recordId, out var created) || PanelProfileData.IsPhone(created))
        {
            return false;
        }
        lock (_lock)
        {
            var file = ReadProfileFile(_manifest.ActiveProfileId);
            if (file is null || !file.HasPanelsData)
            {
                return false;
            }
            _store.Update(s =>
            {
                if (s.PanelDevices.TryGetValue(recordId, out var record) && PanelProfileData.IsDefaultLook(record))
                {
                    // Saved entries that belong to other live records are not candidates, except
                    // the same monitor's entry under a stale record that has not relinked yet.
                    var key = record.FingerprintKey ?? PanelProfileData.FingerprintKey(record.DisplayFingerprint);
                    foreach (var other in file.PanelDevices
                        .Where(kv => kv.Key != recordId && s.PanelDevices.ContainsKey(kv.Key)
                            && (key is null || kv.Value.FingerprintKey != key))
                        .Select(kv => kv.Key).ToList())
                    {
                        file.PanelDevices.Remove(other);
                    }
                    var only = new NexusSettings { PanelDevices = { [recordId] = record } };
                    PanelProfileData.ApplyToLive(only, file);
                    adopted = !PanelProfileData.IsDefaultLook(record);
                }
            });
        }
        return adopted;
    }

    /// <summary>The id of the profile currently active, for callers that default an import target to it.</summary>
    public string ActiveProfileId
    {
        get { lock (_lock) { return _manifest.ActiveProfileId; } }
    }

    /// <summary>Returns the raw deserialized contents of a profile file, or null if missing/corrupt. Used by sharing-aware load and copy paths.</summary>
    private NexusSettings? ReadProfileFile(string profileId)
    {
        var path = ProfileFilePath(profileId);
        if (TryReadProfile(path, out var data, out var text) != ProfileRead.Ok)
        {
            return null;
        }
        try
        {
            ApplyProfileMigrations(data);
        }
        catch
        {
            return null;
        }
        HealSmbusIds(path, data!, text);
        return data;
    }

    /// <summary>Moved pairs seen on several devices this run whose keys are not copied out yet; a heal leaves them numbered.</summary>
    internal IReadOnlySet<string> SmbusPending { get; set; } = new HashSet<string>();

    /// <summary>Moves the Linux i2c ids of a file the move missed (unreadable then, restored since, or edited by an older build), only once the file has a copy.</summary>
    private void HealSmbusIds(string path, NexusSettings data, string? text)
    {
        var map = Nexus.Service.Lighting.Rgb.SmbusIdMap.Heal(Nexus.Service.Lighting.Rgb.SmbusIdState.Of(_store.Load().Devices)).Without(SmbusPending);
        if (map.IsEmpty || text is null || !map.MightMatch(text) || data.Unread is not null)
        {
            return;
        }
        var probe = JsonSerializer.SerializeToNode(data, PersistenceJsonContext.Default.NexusSettings);
        Nexus.Service.Lighting.Rgb.SmbusIdMigration.DropState(probe);
        if (!Nexus.Service.Lighting.Rgb.SmbusIdMigration.Rewrite(probe, Nexus.Service.Lighting.Rgb.SmbusIdMigration.Unambiguous(map, probe)))
        {
            return;
        }
        if (Nexus.Service.Lighting.Rgb.SmbusIdMigration.TryKeepFirstBackup(path))
        {
            Nexus.Service.Lighting.Rgb.SmbusIdMigration.Apply(data, map);
        }
    }

    /// <summary>Profile files never pass through JsonConfigStore.Load, so a pre-pin file is folded into pins here (a no-op once migrated). Throws when a migration cannot run.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void ApplyProfileMigrations(NexusSettings? data)
    {
        Nexus.Service.Lighting.PinMigration.Apply(data);
        Nexus.Service.Lighting.SimplePatternMigration.ApplyProfile(data);
        Nexus.Service.Panel.UsbMonitorPanelMigration.ApplyProfile(data, _store.Load().UsbMonitorPanelPairs);
        Nexus.Service.Lighting.AnimateSimpleMigration.ApplyProfile(data, _store.Load().Ui.LightingDashboardMode);
        data!.Unread?.EnsureBaselines(data);
    }

    /// <summary>Null only when the file does not exist; any read or parse failure throws.</summary>
    private NexusSettings? ReadProfileFileOrThrow(string profileId)
    {
        var json = SafeJsonFile.ReadText(ProfileFilePath(profileId));
        if (json is null)
        {
            return null;
        }
        var data = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings);
        // Profile files never pass through JsonConfigStore.Load, so a
        // pre-pin file is folded into pins here (a no-op once migrated).
        Nexus.Service.Lighting.PinMigration.Apply(data);
        Nexus.Service.Lighting.SimplePatternMigration.ApplyProfile(data);
        Nexus.Service.Panel.UsbMonitorPanelMigration.ApplyProfile(data, _store.Load().UsbMonitorPanelPairs);
        Nexus.Service.Lighting.AnimateSimpleMigration.ApplyProfile(data, _store.Load().Ui.LightingDashboardMode);
        return data;
    }

    private enum ProfileRead { Missing, Unreadable, Ok }

    /// <summary>
    /// Reads a profile file section by section. <see cref="ProfileRead.Unreadable"/> is a file that exists but is not a
    /// JSON object (or cannot be opened): callers must not write it, since the write would replace what is there. A file
    /// with some bad sections is <see cref="ProfileRead.Ok"/> with those sections kept in <see cref="NexusSettings.Unread"/>.
    /// </summary>
    private static ProfileRead TryReadProfile(string path, out NexusSettings? data) => TryReadProfile(path, out data, out _);

    private static ProfileRead TryReadProfile(string path, out NexusSettings? data, out string? json)
    {
        data = null;
        json = null;
        try
        {
            json = SafeJsonFile.ReadText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ProfileRead.Unreadable;
        }
        if (json is null)
        {
            return ProfileRead.Missing;
        }
        return ParseProfileText(path, json, out data);
    }

    /// <summary>The parse half of <see cref="TryReadProfile"/>, for a caller that already holds the text.</summary>
    private static ProfileRead ParseProfileText(string path, string json, out NexusSettings? data)
    {
        data = null;
        var parsed = TolerantJson.Parse(json, PersistenceJsonContext.Default.NexusSettings);
        if (parsed is null)
        {
            LoadProblems.Report(path, json, []);
            return ProfileRead.Unreadable;
        }
        data = parsed.Value;
        if (parsed.Failures.Count > 0)
        {
            data.Unread = UnreadSections.From(parsed.Failures);
            LoadProblems.Report(path, json, parsed.Failures.Select(f => f.Name).Order(StringComparer.Ordinal).ToList());
        }
        return ProfileRead.Ok;
    }

    /// <summary>Writes a profile document, keeping the sections of it that could not be read exactly as the file had them.</summary>
    private static void WriteProfile(string path, NexusSettings data)
    {
        var json = PersistedJson.Serialize(data);
        SafeJsonFile.Write(path, json);
        LoadProblems.NoteWritten(path, json);
    }

    /// <summary>False before <see cref="Initialize"/>, during an account hold or an unfinished swap, or while nothing is saved: profile files are not rewritten then.</summary>
    internal bool CanMigrateSmbusIds
    {
        get
        {
            lock (_lock)
            {
                return !string.IsNullOrEmpty(_manifest.ActiveProfileId) && _heldFor is null && !SwapMarkerSet && !_store.SavingStopped;
            }
        }
    }

    /// <summary>The lock profile reads and writes take; the Linux i2c id move holds it from reading the files to rewriting them.</summary>
    internal object SyncRoot => _lock;

    /// <summary>Every profile file holding ids <paramref name="map"/> moves, read whole; a file that does not read whole is left and heals when it is next read.</summary>
    internal List<(string Path, NexusSettings Data)> ReadSmbusProfiles(Nexus.Service.Lighting.Rgb.SmbusIdMap map)
    {
        lock (_lock)
        {
            var files = new List<(string Path, NexusSettings Data)>();
            foreach (var entry in _manifest.Profiles)
            {
                if (ReadWholeForSmbusIds(entry.Id, map) is { } data)
                {
                    files.Add((ProfileFilePath(entry.Id), data));
                }
            }
            return files;
        }
    }

    /// <summary>Writes a profile file the Linux i2c id move rewrote; false (logged) when the write failed.</summary>
    internal bool WriteSmbusProfile(string path, NexusSettings data)
    {
        lock (_lock)
        {
            try
            {
                WriteProfile(path, data);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServiceLog.Warn($"[profiles] could not write {Path.GetFileName(path)} with moved i2c device ids ({ex.Message}); it heals when next read");
                return false;
            }
        }
    }

    /// <summary>A profile file holding mappable ids, read whole; null when it holds none, does not parse or has sections that did not read.</summary>
    private NexusSettings? ReadWholeForSmbusIds(string profileId, Nexus.Service.Lighting.Rgb.SmbusIdMap map)
    {
        var path = ProfileFilePath(profileId);
        try
        {
            if (!File.Exists(path) || !map.MightMatch(File.ReadAllText(path)))
            {
                return null;
            }
            // Checked on the raw bytes: SafeJsonFile.ReadText puts a last good copy over a damaged file.
            if (!ParsesAsJson(File.ReadAllBytes(path))
                || SafeJsonFile.ReadText(path) is not { } json
                || ParseProfileText(path, json, out var data) != ProfileRead.Ok
                || data!.Unread is not null)
            {
                ServiceLog.Warn($"[profiles] profile {profileId} did not read whole; its i2c device ids stay bus-numbered");
                return null;
            }
            return data;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServiceLog.Warn($"[profiles] could not read profile {profileId} for the i2c id move: {ex.Message}");
            return null;
        }
    }

    private static bool ParsesAsJson(byte[] bytes)
    {
        try
        {
            using var _ = JsonDocument.Parse(bytes);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Moves a profile file's stored keeb brightness from the old default to the new one, rewriting the file only when it changed.</summary>
    private void MigrateProfileKeebBrightness(string profileId)
    {
        var data = ReadProfileFile(profileId);
        if (data is null || !KeebBrightnessMigration.Apply(data.Keeb?.FirmwareLighting))
        {
            return;
        }
        WriteProfile(ProfileFilePath(profileId), data);
    }

    /// <summary>Folds the workstation's recorded keys zone factor into a profile file's keeb firmware level, rewriting the file only when it changed.</summary>
    private void MigrateProfileKeebSharedBrightness(string profileId, int factorPercent)
    {
        var data = ReadProfileFile(profileId);
        if (data is null || !KeebSharedBrightness.ApplyProfile(data, factorPercent))
        {
            return;
        }
        WriteProfile(ProfileFilePath(profileId), data);
    }

    /// <summary>Reads the on-disk profile file, applies the named categories from <paramref name="source"/> via <see cref="ProfileSharing.ApplyCategory"/>, and writes it back atomically. Used to mirror shared-category writes to the Primary, and to propagate values when sharing is turned off.</summary>
    private void UpdateProfileFile(string profileId, IEnumerable<string> categories, NexusSettings source)
    {
        var path = ProfileFilePath(profileId);
        NexusSettings target;
        switch (TryReadProfile(path, out var existing))
        {
            // A file that cannot be read is never replaced by defaults plus the categories.
            case ProfileRead.Unreadable:
                return;
            case ProfileRead.Ok:
                target = existing!;
                break;
            default:
                target = new NexusSettings();
                break;
        }
        // The file is rewritten stamped current, so its untouched categories must be shifted first.
        Nexus.Service.Lighting.SimplePatternMigration.ApplyProfile(target);
        Nexus.Service.Panel.UsbMonitorPanelMigration.ApplyProfile(target, _store.Load().UsbMonitorPanelPairs);
        Nexus.Service.Lighting.AnimateSimpleMigration.ApplyProfile(target, _store.Load().Ui.LightingDashboardMode);
        KeebSharedBrightness.ApplyProfile(target, _store.Load().KeebSharedBrightnessFoldPercent);
        target.Unread?.EnsureBaselines(target);

        foreach (var cat in ProfileSharing.InAllOrder(categories))
        {
            ProfileSharing.WriteCategory(target, source, cat);
        }

        // Per-profile JSONs do not carry top-level non-profile fields. The stamp marks
        // the content as already past the slot shift, which a re-read must not repeat.
        target.SchemaVersion = NexusSettings.CurrentSchemaVersion;
        target.Auth = null;
        target.PrimaryProfileId = null;
        target.SharedCategories = new List<string>();
        target.AiIntegration = new AiIntegrationSettings();

        WriteProfile(path, target);
    }


    private NexusSettings CloneSettings(NexusSettings source)
    {
        return new NexusSettings
        {
            SchemaVersion = source.SchemaVersion,
            Auth = source.Auth,
            Lighting = source.Lighting,
            Cooling = source.Cooling,
            StreamDeck = source.StreamDeck,
            Keeb = source.Keeb,
            Y70 = source.Y70,
            Devices = source.Devices,
            Ui = source.Ui,
            Units = source.Units,
            PanelDevices = source.PanelDevices,
            PrimaryProfileId = source.PrimaryProfileId,
            SharedCategories = source.SharedCategories,
            ExtensionData = UnknownFields.Clone(source.ExtensionData),
        };
    }

    private void SaveManifest()
    {
        // A switch saved while settings.json is not would pair its live state with another profile at the next start.
        if (_manifestUnreadable || _store.SavingStopped)
        {
            return;
        }
        WriteManifest(JsonSerializer.Serialize(_manifest, PersistenceJsonContext.Default.ProfileManifest));
    }

    /// <summary>The one writer of the live profiles.json.</summary>
    private void WriteManifest(string json)
    {
        var path = ManifestPath();
        // Nothing deletes the list on purpose, so a missing one keeps its last good copy.
        SafeJsonFile.Write(path, json, missingMeansDeleted: false);
        LoadProblems.NoteWritten(path, json);
    }

    private static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        AtomicJsonFile.Write(path, content);
    }

    private string ManifestPath() => Path.Combine(_dataDir, "profiles.json");
    private string ProfileFilePath(string id) => Path.Combine(_dataDir, $"profile-{id}.json");

    // ------------------------------------------------------------------
    // Sharing operations (Primary picker + per-category Shared/Per-profile)
    // ------------------------------------------------------------------

    /// <summary>Set the Primary profile. Under the eager-copy sharing model every profile's JSON already holds the same value for shared categories, so changing the Primary is purely metadata - we don't touch any category data. Primary only matters going forward as the seed-source when a category is next toggled from Per-profile to Shared.</summary>
    public void SetPrimary(string profileId)
    {
        lock (_lock)
        {
            ThrowIfHeld();
            if (_manifest.Profiles.All(p => p.Id != profileId))
            {
                throw new KeyNotFoundException("Profile not found.");
            }
            _store.Update(s => s.PrimaryProfileId = profileId);
        }
        // No engine reapply needed - data is identical across profiles under
        // eager-copy, so the swap is purely the badge moving.
    }

    /// <summary>Toggle a category's Shared/Per-profile state. Returns true when the state actually changed. Throws on unknown category.</summary>
    public bool SetCategoryShared(string category, bool shared)
    {
        using var ownProfiles = Nexus.Service.Auth.RepWriteScope.AllowCustomerData();
        lock (_lock)
        {
            ThrowIfHeld();
            var normalized = ProfileSharing.Normalize(category)
                ?? throw new ArgumentException($"Unknown category '{category}'.");

            FlushActiveProfile();

            var current = _store.Load();
            var isShared = current.SharedCategories.Contains(normalized);
            if (isShared == shared)
            {
                return false;
            }

            if (shared)
            {
                // Per-profile -> Shared (eager-copy, destructive). Read the
                // Primary's current value for this category and physically
                // copy it into every other profile's JSON, then update the
                // active profile's in-memory state to match. Each profile's
                // existing per-profile value for this category is overwritten
                // - the user accepted that loss via the confirm dialog on the
                // web side. After this, every profile's stored data is in
                // sync, and edits during shared mode keep them in sync via
                // the propagation step in FlushActiveProfile.
                _store.Update(s =>
                {
                    if (!s.SharedCategories.Contains(normalized))
                    {
                        s.SharedCategories.Add(normalized);
                    }
                    if (string.IsNullOrEmpty(s.PrimaryProfileId) ||
                        _manifest.Profiles.All(p => p.Id != s.PrimaryProfileId))
                    {
                        s.PrimaryProfileId = _manifest.ActiveProfileId;
                    }
                });

                var settings = _store.Load();
                var primaryId = settings.PrimaryProfileId!;
                var primaryData = primaryId == _manifest.ActiveProfileId
                    ? settings
                    : ReadProfileFile(primaryId);

                if (primaryData != null)
                {
                    foreach (var entry in _manifest.Profiles)
                    {
                        if (entry.Id == primaryId)
                        {
                            continue;
                        }
                        UpdateProfileFile(entry.Id, new[] { normalized }, primaryData);
                    }

                    if (_manifest.ActiveProfileId != primaryId)
                    {
                        _store.Update(s =>
                        {
                            ProfileSharing.ApplyCategory(s, primaryData, normalized);
                            if (normalized == ProfileSharing.Lighting)
                            {
                                Nexus.Service.Lighting.Rgb.Msi761JafRemovedMigration.ApplyLightingForMigratedDevices(
                                    s.Lighting, s.Devices.Msi761JafRemovedRemapped);
                            }
                            Nexus.Service.Lighting.RemovedSyncModes.Apply(s.Lighting);
                            Nexus.Service.Lighting.SimplePatternMigration.Apply(s.Lighting, shiftSlots: false);
                            // ReadProfileFile bypasses JsonConfigStore.Migrate, so a
                            // pre-v11 primary can carry legacy marketplace: widget
                            // types into live settings; rewrite them (idempotent).
                            Nexus.Service.Widgets.AppPrefixMigration.Apply(s);
                        });
                    }
                }
            }
            else
            {
                // Shared -> Per-profile. Every profile's JSON already holds
                // an identical, current value for this category (kept in
                // sync by the propagation step), so all we do is drop the
                // entry from SharedCategories. From here, each profile is
                // free to diverge by editing.
                _store.Update(s => s.SharedCategories.Remove(normalized));
            }
        }

        // Treat sharing toggles as a partial profile reapply: fans, cooling
        // smoothing and the lighting engine all need to be re-baselined the
        // same way they are on /profiles/{id}/switch, so the user sees the
        // newly-shared (or newly-per-profile) data take effect immediately
        // instead of needing to switch profiles to force a reload.
        OnProfileSwitched?.Invoke();
        return true;
    }

    /// <summary>Reset one category. If shared, the reset is redirected to the Primary's JSON regardless of the named profileId, and the in-memory state is updated so the active profile reflects defaults immediately. If per-profile, the named profile's JSON is reset for that category; if the named profile is the active one, in-memory is also cleared.</summary>
    public void ResetCategory(string profileId, string category)
    {
        var panelsReset = false;
        lock (_lock)
        {
            ThrowIfHeld();
            if (_manifest.Profiles.All(p => p.Id != profileId))
            {
                throw new KeyNotFoundException("Profile not found.");
            }
            var normalized = ProfileSharing.Normalize(category)
                ?? throw new ArgumentException($"Unknown category '{category}'.");

            FlushActiveProfile();

            var settings = _store.Load();
            var isShared = settings.SharedCategories.Contains(normalized);

            if (isShared)
            {
                // Shared category reset clears the value on every profile.
                // Update in-memory and immediately flush so the propagation
                // step in FlushActiveProfile writes the reset to every
                // profile's JSON. Effectively a global reset for that
                // category.
                _store.Update(s => ProfileSharing.ResetCategory(s, normalized));
                FlushActiveProfile();
            }
            else
            {
                if (profileId == _manifest.ActiveProfileId)
                {
                    _store.Update(s => ProfileSharing.ResetCategory(s, normalized));
                }
                else
                {
                    var data = ReadProfileFile(profileId) ?? new NexusSettings();
                    ProfileSharing.ResetCategory(data, normalized);
                    UpdateProfileFile(profileId, new[] { normalized }, data);
                }
            }
            panelsReset = normalized == ProfileSharing.Panels && (isShared || profileId == _manifest.ActiveProfileId);
        }

        if (panelsReset)
        {
            PanelsChanged?.Invoke();
        }
    }

    /// <summary>Reset the per-profile (non-shared) categories on the named profile. Shared categories are identical across every profile under the eager-copy model and are NOT touched by this operation - if the user wants to reset a shared category they use the per-category reset on the Categories list, which clears it everywhere.</summary>
    public void ResetProfile(string profileId)
    {
        var panelsReset = false;
        lock (_lock)
        {
            ThrowIfHeld();
            if (_manifest.Profiles.All(p => p.Id != profileId))
            {
                throw new KeyNotFoundException("Profile not found.");
            }

            FlushActiveProfile();

            var settings = _store.Load();
            var perProfileCats = ProfileSharing.All
                .Where(c => !settings.SharedCategories.Contains(c))
                .ToList();

            if (perProfileCats.Count == 0)
            {
                return;
            }

            if (profileId == _manifest.ActiveProfileId)
            {
                _store.Update(s =>
                {
                    foreach (var cat in perProfileCats)
                    {
                        ProfileSharing.ResetCategory(s, cat);
                    }
                });
                panelsReset = perProfileCats.Contains(ProfileSharing.Panels);
            }
            else
            {
                var data = ReadProfileFile(profileId) ?? new NexusSettings();
                foreach (var cat in perProfileCats)
                {
                    ProfileSharing.ResetCategory(data, cat);
                }
                UpdateProfileFile(profileId, perProfileCats, data);
            }
        }

        if (panelsReset)
        {
            PanelsChanged?.Invoke();
        }
    }
}
