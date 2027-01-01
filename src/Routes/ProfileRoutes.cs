using System;
using System.IO;
using System.Linq;
using System.Text;
using Nexus.Service.Auth;
using Nexus.Service.Cloud;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Models;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Nexus.Service.Profiles.Sessions;
using Nexus.Service.Serialization;
using Nexus.Service.Sensors;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;

namespace Nexus.Service.Routes;

public static class ProfileRoutes
{
    /// <summary>Logins (SIDs, account names) are for the desktop app only; relayed and panel or phone sessions never see them.</summary>
    internal static ListProfilesResponse BuildList(ProfileManager pm, ProfileAssignmentService assignments, bool isDesktop, IConfigStore store)
    {
        // One snapshot, so the pending marker and the account it names always agree.
        var auth = store.Load().Auth;
        var pending = CloudLibraryOwnership.PendingAccount(auth);
        var swapPending = CloudLibraryOwnership.SwapPending(store);
        if (pending is not null || swapPending)
        {
            // Nothing of the library is listed while it is hidden: no profiles, and no assignments naming their ids.
            var hidden = new ListProfilesResponse { LibraryDecisionAccountId = pending, LibraryRestorePending = swapPending, ForAccountId = auth?.ActiveCloudAccountId };
            if (isDesktop)
            {
                hidden.Session = assignments.SessionDto();
            }
            return hidden;
        }
        var manifest = pm.GetManifest();
        var list = new ListProfilesResponse
        {
            Profiles = manifest.Profiles,
            ActiveId = manifest.ActiveProfileId,
            ForAccountId = auth?.ActiveCloudAccountId,
        };
        if (isDesktop)
        {
            list.Assignments = assignments.AssignmentDtos();
            list.Session = assignments.SessionDto();
        }
        return list;
    }

    public static void MapProfileEndpoints(this WebApplication app)
    {
        app.MapGet("/profiles", (HttpContext ctx, ProfileManager pm, ProfileAssignmentService assignments, IConfigStore store) =>
        {
            var isDesktop = ctx.Items.TryGetValue(PathAuthMiddleware.DesktopCallerItem, out var desktop) && desktop is true;
            var list = BuildList(pm, assignments, isDesktop, store);
            return list;
        });

        app.MapGet("/session/user", (ProfileAssignmentService assignments) => assignments.SessionDto());

        app.MapGet("/session/accounts", (ProfileAssignmentService assignments) =>
        {
            if (!assignments.Supported)
            {
                return Results.Json(ApiResponse.Fail("session_unsupported"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status501NotImplemented);
            }
            if (assignments.Current is not { IsAdmin: true })
            {
                return Results.Json(ApiResponse.Fail("admin_required"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            return Results.Json(new SessionAccountsResponse { Accounts = assignments.AccountDtos() }, AppJsonContext.Default.SessionAccountsResponse);
        });

        app.MapPut("/profiles/{id}/assignment", (string id, SetAssignmentBody body, ProfileAssignmentService assignments) =>
        {
            if (!assignments.Supported)
            {
                return Results.Json(ApiResponse.Fail("session_unsupported"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status501NotImplemented);
            }
            if (assignments.Current is not { IsAdmin: true })
            {
                return Results.Json(ApiResponse.Fail("admin_required"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            switch (assignments.Assign(id, body.UserId, body.Move, out var holder))
            {
                case AssignmentOutcome.ProfileNotFound:
                    return Results.NotFound(ApiResponse.Fail("Profile not found."));
                case AssignmentOutcome.AccountNotFound:
                    return Results.Json(ApiResponse.Fail("account_not_found"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status404NotFound);
                case AssignmentOutcome.UserAlreadyAssigned:
                    return Results.Json(
                        new UserAlreadyAssignedResponse { Error = true, Msg = "user_already_assigned", ProfileId = holder ?? "" },
                        AppJsonContext.Default.UserAlreadyAssignedResponse,
                        statusCode: StatusCodes.Status409Conflict);
                default:
                    return Results.Ok(ApiResponse.Ok());
            }
        });

        app.MapDelete("/profiles/{id}/assignment", (string id, ProfileAssignmentService assignments) =>
        {
            if (!assignments.Supported)
            {
                return Results.Json(ApiResponse.Fail("session_unsupported"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status501NotImplemented);
            }
            if (assignments.Current is not { IsAdmin: true })
            {
                return Results.Json(ApiResponse.Fail("admin_required"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status403Forbidden);
            }
            return assignments.Clear(id) == AssignmentOutcome.ProfileNotFound
                ? Results.NotFound(ApiResponse.Fail("Profile not found."))
                : Results.Ok(ApiResponse.Ok());
        });

        app.MapPost("/profiles/create", (CreateProfileBody body, ProfileManager pm) =>
        {
            if (string.IsNullOrWhiteSpace(body.Name))
            {
                return Results.BadRequest(ApiResponse.Fail("Name is required."));
            }

            try
            {
                var entry = pm.CreateProfile(body.Name);
                return Results.Ok(new ProfileResponse { Profile = entry });
            }
            catch (ProfileNameConflictException)
            {
                return Results.Conflict(ApiResponse.Fail("profile_name_taken"));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponse.Fail(ex.Message));
            }
        });

        app.MapPost("/profiles/{id}/switch", (string id, HttpContext ctx, ProfileManager pm, IConfigStore store, MultiplexHub hub, ProfileSwitchGuard guard) =>
        {
            try
            {
                // Before the guard: a hidden library must not even say whose profile an id is.
                pm.EnsureNotHeld();
                var decision = guard.Authorize(id);
                if (!decision.Allowed)
                {
                    return Results.Json(
                        new ProfileAssignedToOtherResponse
                        {
                            Error = true,
                            Msg = "profile_assigned_to_other",
                            AssignedTo = new AssignedToDto { UserId = decision.Owner!.UserId, DisplayName = decision.Owner.DisplayName },
                        },
                        AppJsonContext.Default.ProfileAssignedToOtherResponse,
                        statusCode: StatusCodes.Status403Forbidden);
                }
                pm.SwitchProfile(id, "route");
                var s = store.Load();
                var prefs = new Preferences
                {
                    Theme = s.Theme,
                    Panel = s.Panel,
                    Monitoring = s.Monitoring,
                    Cooling = new CoolingPrefs
                    {
                        FanChannelOrder = s.Cooling.FanChannelOrder,
                        PreferredCpuTempSensorId = s.Cooling.PreferredCpuTempSensorId,
                        PreferredGpuTempSensorId = s.Cooling.PreferredGpuTempSensorId,
                        PreferredGpuId = s.Cooling.PreferredGpuId,
                    },
                    Ui = s.Ui,
                    Units = s.Units,
                    Update = new UpdatePrefs
                    {
                        UpdateMode = s.Update.UpdateMode,
                        UpdateChannel = s.Update.UpdateChannel,
                        LastDismissedUpdateVersion = s.Update.LastDismissedUpdateVersion,
                    },
                    Diagnostics = s.Diagnostics,
                };
                // Profile switches swap the entire prefs block - everyone refetches via the broadcast.
                PanelTopics.BroadcastPrefs(hub);
                PanelTopics.BroadcastLighting(hub);
                PanelTopics.BroadcastCooling(hub);
                return Results.Ok(new SwitchProfileResponse { Switched = id, Prefs = prefs });
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(ApiResponse.Fail("Profile not found."));
            }
            catch (ProfileUnreadableException)
            {
                return Results.Conflict(ApiResponse.Fail("profile_unreadable"));
            }
        });

        app.MapPost("/profiles/{id}/rename", (string id, RenameProfileBody body, ProfileManager pm) =>
        {
            if (string.IsNullOrWhiteSpace(body.Name))
            {
                return Results.BadRequest(ApiResponse.Fail("Name is required."));
            }

            try
            {
                pm.RenameProfile(id, body.Name);
                var manifest = pm.GetManifest();
                var entry = manifest.Profiles.Find(p => p.Id == id);
                return Results.Ok(new ProfileResponse { Profile = entry });
            }
            catch (ProfileNameConflictException)
            {
                return Results.Conflict(ApiResponse.Fail("profile_name_taken"));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponse.Fail(ex.Message));
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(ApiResponse.Fail("Profile not found."));
            }
        });

        app.MapPost("/profiles/{id}/save", (string id, ProfileManager pm) =>
        {
            pm.SaveActiveProfile();
            return ApiResponse.Ok();
        });

        app.MapDelete("/profiles/{id}", (string id, ProfileManager pm) =>
        {
            try
            {
                pm.DeleteProfile(id);
                return Results.Ok(ApiResponse.Ok());
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponse.Fail(ex.Message));
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(ApiResponse.Fail("Profile not found."));
            }
        });

        app.MapGet("/profiles/{id}/export", (string id, HttpContext ctx, ProfileManager pm, IConfigStore store, AppDataStore appDataStore, Nexus.Service.Lighting.Scene.LightingSceneStore scene, Nexus.Service.Cloud.CloudAccountService accounts,
            Nexus.Service.Panel.PanelBgLibrary bgLibrary, Nexus.Service.Media.MediaLibrary mediaLibrary, Nexus.Service.Deck.DeckImageStore deckImages,
            Nexus.Service.Peripherals.LianLiWireless.Slv3LcdMediaLibrary slv3Media, Nexus.Service.Peripherals.CorsairLink.CorsairLinkLcdMediaLibrary corsairMedia) =>
        {
            // The PC setup rides in the app-data bundle; the file names this machine so an import can tell it from another's.
            string? json;
            bool rep;
            try
            {
                // Marketplace apps store their own keys and tokens in app data, device ids can name serials and uploads are personal, so a rep's export leaves all three out.
                rep = Nexus.Service.Auth.RemoteAssistRequest.IsRepMarked(ctx);
                json = AppDataStore.IsValidProfileId(id)
                    ? pm.ExportProfileJson(id, Nexus.Service.Cloud.CoolingLayoutBackup.Attach(Nexus.Service.Cloud.PcSetupBackup.Attach(rep ? new() : appDataStore.ReadProfile(id), scene.Setup, out _), scene.Cooling, out _), Nexus.Service.Cloud.PcSetupBackup.MachineDigest(accounts.ResolveStableInstallId()),
                        rep ? null : DeviceWiringBackup.Capture(store))
                    : null;
            }
            catch (AppDataUnreadableException)
            {
                // An export without a save it could not read would look complete.
                return Results.Json(ApiResponse.Fail("app data could not be read, retry"), AppJsonContext.Default.ApiResponse, statusCode: 503);
            }
            if (json is null)
            {
                return Results.NotFound(ApiResponse.Fail("Profile not found."));
            }
            var package = CreateSpoolFile();
            var handedOff = false;
            try
            {
                ProfilePackage.Write(package, json, rep ? null : new ProfileAssetLibraries(bgLibrary, mediaLibrary, deckImages, slv3Media, corsairMedia));
                package.Position = 0;
                var result = Results.Stream(package, "application/zip");
                handedOff = true;
                return result;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Json(ApiResponse.Fail("data store busy, retry"), AppJsonContext.Default.ApiResponse, statusCode: 503);
            }
            finally
            {
                if (!handedOff)
                {
                    package.Dispose();
                }
            }
        });

        app.MapPost("/profiles/import/inspect", async (HttpRequest req) =>
        {
            using var body = await ReadBodyAsync(req);
            if (body is null)
            {
                return Results.BadRequest(ApiResponse.Fail("profile file is too large"));
            }
            var parsed = ProfileBundle.Parse(body);
            if (!parsed.Ok)
            {
                return Results.BadRequest(ApiResponse.Fail(parsed.Error!));
            }
            return Results.Json(
                new ProfileInspectResponse { Name = parsed.Name, AppIds = ProfileBundle.AppIdsOf(parsed.AppData), Format = parsed.Format },
                AppJsonContext.Default.ProfileInspectResponse);
        });

        app.MapPost("/profiles/import", async (HttpRequest req, ProfileManager pm, MultiplexHub hub, IConfigStore store,
            AppDataStore appDataStore, Nexus.Service.Lighting.Scene.LightingSceneStore scene, Nexus.Service.Cloud.CloudAccountService accounts,
            Nexus.Service.Devices.ILightingDeviceProvider lightingDevices, Nexus.Service.Lighting.Zones.ZoneTopology topology, Nexus.Service.Lighting.Rgb.RgbBridge? bridge,
            Nexus.Service.Lighting.NollieLightingDeviceProvider nollie, bool? replace, string? appData,
            Nexus.Service.Panel.PanelBgLibrary bgLibrary, Nexus.Service.Media.MediaLibrary mediaLibrary, Nexus.Service.Deck.DeckImageStore deckImages,
            Nexus.Service.Peripherals.LianLiWireless.Slv3LcdMediaLibrary slv3Media, Nexus.Service.Peripherals.CorsairLink.CorsairLinkLcdMediaLibrary corsairMedia,
            Nexus.Service.Deck.ListedAppIds listed, TokenService tokens, Nexus.Service.Cooling.IFanControlProvider fans) =>
        {
            using var body = await ReadBodyAsync(req);
            if (body is null)
            {
                return Results.BadRequest(ApiResponse.Fail("profile file is too large"));
            }
            var parsed = ProfileBundle.Parse(body);
            if (!parsed.Ok)
            {
                return Results.BadRequest(ApiResponse.Fail(parsed.Error!));
            }
            var skipAppData = string.Equals(appData, "skip", StringComparison.OrdinalIgnoreCase);

            try
            {
                // A file saved under bus-numbered Linux i2c ids takes the ids this PC's devices carry.
                var smbusIds = Nexus.Service.Lighting.Rgb.SmbusIdSettlement.ImportMap(store.Load(), bridge?.Devices ?? []);
                var (profileJson, fileWiring) = Nexus.Service.Lighting.Rgb.SmbusIdMigration.ApplyImport(parsed.ProfileJson, parsed.DeviceWiring, smbusIds);
                var (name, settings) = ProfileManager.ParseProfileJson(profileJson);
                // deviceKeys=keep|drop|ask decides the file's Deck keys while Device is shared and they differ; absent means drop.
                var deviceKeys = req.Query["deviceKeys"].ToString();
                var deviceDiffers = pm.DeviceDiffersFromShared(settings);
                if (deviceDiffers && deviceKeys == "ask")
                {
                    return Results.Conflict(ApiResponse.Fail("device_keys_shared"));
                }
                var device = SharedDeviceImport.Unchanged;
                if (deviceDiffers && deviceKeys == "keep")
                {
                    device = SharedDeviceImport.MakePerProfile;
                }
                else if (pm.IsCategoryShared(ProfileSharing.Device))
                {
                    // The profile takes the live shared value, so the file's keys reach neither the privileged question nor the restore.
                    device = SharedDeviceImport.TakeShared;
                    settings.StreamDeck = new StreamDeckSettings();
                    settings.Keeb = new KeebSettings();
                }
                var isListed = listed.Snapshot();
                if (DeckImportPrivilege.Check(req.HttpContext, tokens, ProfilePackage.PrivilegedActions(settings, isListed), out var dropPrivileged) is { } refusal)
                {
                    return refusal;
                }
                if (dropPrivileged)
                {
                    ProfilePackage.StripPrivileged(settings, isListed);
                }
                var lightingMediaAdded = false;
                Action<NexusSettings>? restoreAssets = parsed.Assets is { } assets
                    ? data => lightingMediaAdded = ProfilePackage.Restore(data, assets,
                        new ProfileAssetLibraries(bgLibrary, mediaLibrary, deckImages, slv3Media, corsairMedia), store.Load()).LightingMediaAdded
                    : null;
                // Read before the import takes the profile lock: a sensor read can wait on hardware.
                var sources = Nexus.Service.Cooling.ImportedCurveInputs.ReadSources(fans);
                Action<NexusSettings> beforeWrite = data =>
                {
                    Nexus.Service.Cooling.ImportedCurveInputs.RebindProfile(data, sources);
                    restoreAssets?.Invoke(data);
                };
                var entry = pm.ImportSettings(name, settings, replace == true, beforeWrite, device);
                if (lightingMediaAdded)
                {
                    PanelTopics.BroadcastMediaLibrary(hub);
                }
                string? setupOutcome = null;
                if (!skipAppData)
                {
                    var rest = Nexus.Service.Cloud.PcSetupBackup.Detach(parsed.AppData, out var setup);
                    rest = Nexus.Service.Cloud.CoolingLayoutBackup.Detach(rest, out var coolingLayout);
                    appDataStore.ReplaceApps(entry.Id, rest);
                    if (setup is not null || coolingLayout is not null)
                    {
                        // Machine scope: only a replace of a profile from a file this machine exported (or one naming no machine) may replace this machine's setup and cooling layout; a new profile never touches them.
                        string outcome;
                        if (replace != true)
                        {
                            outcome = "skipped_new_profile";
                        }
                        else if (parsed.InstallDigest is not null
                            && !string.Equals(parsed.InstallDigest, Nexus.Service.Cloud.PcSetupBackup.MachineDigest(accounts.ResolveStableInstallId()), StringComparison.Ordinal))
                        {
                            outcome = "skipped_other_machine";
                        }
                        else
                        {
                            if (setup is not null)
                            {
                                scene.Setup.Replace(setup);
                            }
                            if (coolingLayout is not null)
                            {
                                scene.Cooling.Replace(coolingLayout);
                            }
                            outcome = parsed.InstallDigest is null ? "applied_unknown_machine" : "applied";
                        }
                        if (setup is not null)
                        {
                            setupOutcome = outcome;
                        }
                    }
                }

                // Wiring goes only onto devices this PC shows: a replace restores it, a new profile only fills devices with none. The file's install digest is not checked, since a reinstall changes the install id.
                // Wiring is this PC's, not the profile's, so replacing an inactive profile restores it too; only replacing the active one loaded the file's layouts.
                WiringImportOutcome? wiringOutcome = null;
                if (fileWiring is { } wiring)
                {
                    wiringOutcome = RestoreWiring(wiring, store, lightingDevices, topology, bridge, nollie,
                        layoutsFromFile: replace == true && entry.Id == pm.ActiveProfileId, onlyUnwired: replace != true);
                }

                if (replace == true)
                {
                    // A replace can overwrite the active profile; refetch the
                    // same way /profiles/{id}/switch does.
                    PanelTopics.BroadcastPrefs(hub);
                    PanelTopics.BroadcastLighting(hub);
                    PanelTopics.BroadcastCooling(hub);
                }
                return Results.Ok(new ProfileResponse { Profile = entry, PcSetup = setupOutcome, Wiring = wiringOutcome });
            }
            catch (ProfileNameConflictException)
            {
                return Results.Conflict(ApiResponse.Fail("profile_name_taken"));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(ApiResponse.Fail(ex.Message));
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest(ApiResponse.Fail("Invalid profile JSON."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A save that could not be read is left as it is; importing again with replace finishes the job.
                return Results.Json(ApiResponse.Fail("data store busy, retry"), AppJsonContext.Default.ApiResponse, statusCode: 503);
            }
        });

        app.MapGet("/preferences", (IConfigStore store) =>
        {
            var s = store.Load();
            return new Preferences
            {
                Theme = s.Theme,
                Panel = s.Panel,
                Monitoring = s.Monitoring,
                Cooling = new CoolingPrefs
                {
                    FanChannelOrder = s.Cooling.FanChannelOrder,
                    PreferredCpuTempSensorId = s.Cooling.PreferredCpuTempSensorId,
                    PreferredGpuTempSensorId = s.Cooling.PreferredGpuTempSensorId,
                    PreferredGpuId = s.Cooling.PreferredGpuId,
                },
                Ui = s.Ui,
                Units = s.Units,
                Update = new UpdatePrefs
                {
                    UpdateMode = s.Update.UpdateMode,
                    UpdateChannel = s.Update.UpdateChannel,
                    LastDismissedUpdateVersion = s.Update.LastDismissedUpdateVersion,
                },
                Diagnostics = s.Diagnostics,
                StartupDelaySeconds = s.StartupDelaySeconds,
                DisableGpuMonitoring = s.DisableGpuMonitoring,
                ReadRamTemperatures = s.ReadRamTemperatures,
                PowerMonitorsEnabled = s.PowerMonitorsEnabled,
                AmdGpuLighting = OperatingSystem.IsLinux() && s.AmdGpuLighting,
                AmdGpuLightingApplicable = OperatingSystem.IsLinux(),
                Features = s.Features,
            };
        }).AllowPanel();

        // Read current sharing config: which profile is the Primary, which
        // categories are Shared, and the full list of category ids the UI
        // can render.
        app.MapGet("/profiles/sharing", (IConfigStore store) =>
        {
            if (CloudLibraryOwnership.IsHidden(store))
            {
                return Results.Conflict(ApiResponse.Fail("library_decision_pending"));
            }
            var s = store.Load();
            var counts = new Dictionary<string, int>();
            foreach (var category in ProfileSharing.All)
            {
                counts[category] = category switch
                {
                    ProfileSharing.Lighting => s.Lighting.LayoutPresets.Count,
                    ProfileSharing.Device => CountDeckPresets(s.StreamDeck),
                    _ => 0,
                };
            }
            return Results.Ok(new SharingResponse
            {
                PrimaryProfileId = s.PrimaryProfileId,
                SharedCategories = new List<string>(s.SharedCategories),
                AllCategories = new List<string>(ProfileSharing.All),
                Counts = counts,
            });

            // Presets are host-wide since schema v18 (StreamDeckSettings.Presets),
            // a plain List no longer touched by the per-deck hotplug path that
            // motivated the old per-Decks-dictionary retry loop here.
            static int CountDeckPresets(StreamDeckSettings streamDeck) => streamDeck.Presets.Count;
        });

        app.MapPut("/profiles/sharing/primary", (SetPrimaryBody body, ProfileManager pm, MultiplexHub hub) =>
        {
            if (string.IsNullOrWhiteSpace(body.ProfileId))
            {
                return Results.BadRequest(ApiResponse.Fail("profileId is required."));
            }
            try
            {
                pm.SetPrimary(body.ProfileId);
                PanelTopics.BroadcastPrefs(hub);
                PanelTopics.BroadcastLighting(hub);
                PanelTopics.BroadcastCooling(hub);
                return Results.Ok(ApiResponse.Ok());
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(ApiResponse.Fail("Profile not found."));
            }
        });

        app.MapPut("/profiles/sharing/categories", (SetCategorySharedBody body, HttpContext ctx, ProfileManager pm, MultiplexHub hub) =>
        {
            if (string.IsNullOrWhiteSpace(body.Category))
            {
                return Results.BadRequest(ApiResponse.Fail("category is required."));
            }
            try
            {
                var changed = pm.SetCategoryShared(body.Category, body.Shared);
                if (changed)
                {
                    // Toggling a category preserves its data (we never wipe to
                    // defaults here), so the lighting engine MUST keep running
                    // - calling StopAll without a follow-up start request kills
                    // the live effect. Profile switch uses the same machinery:
                    // just broadcast, let the client refetch and resync.
                    PanelTopics.BroadcastPrefs(hub);
                    PanelTopics.BroadcastLighting(hub);
                    PanelTopics.BroadcastCooling(hub);
                }
                return Results.Ok(ApiResponse.Ok());
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(ApiResponse.Fail(ex.Message));
            }
        });

        // Reset every per-profile (non-shared) category on the named profile.
        // Shared categories are untouched. If the named profile is the active
        // one, in-memory state is updated and a broadcast fires; otherwise the
        // reset only touches that profile's JSON on disk.
        app.MapPost("/profiles/{id}/reset", (string id, ProfileManager pm, ILightingProvider lp, IFanControlProvider fans, MultiplexHub hub, IConfigStore store, Nexus.Service.Lifecycle.FeatureGates gates) =>
        {
            try
            {
                // A refused reset must not stop the engine first.
                pm.EnsureNotHeld();
                // Halt the live lighting engine when the reset clears in-memory
                // lighting state: the named profile is the active one (reset
                // touches ALL categories on active), or the named profile is
                // the Primary and lighting is shared (the active profile's
                // in-memory shared lighting also clears to reflect the reset).
                var settings = store.Load();
                var isActive = id == pm.GetManifest().ActiveProfileId;
                var isPrimary = settings.PrimaryProfileId == id;
                var lightingShared = settings.SharedCategories.Contains(ProfileSharing.Lighting);
                if (isActive || (isPrimary && lightingShared))
                {
                    try
                    { lp.StopAll(); }
                    catch { }
                }
                var coolingShared = settings.SharedCategories.Contains(ProfileSharing.Cooling);
                pm.ResetProfile(id);
                // Re-engage engines from the freshly-defaulted settings so the
                // "on by default" cooling preset + lighting sync mode run
                // instead of leaving the engines idle.
                if (isActive)
                {
                    // Cooling's default preset is "off", which LiveEngineSync
                    // does not apply (its arms all drive fans). Shared cooling
                    // is not among the categories ResetProfile touches.
                    if (!coolingShared)
                    {
                        // The same first-run seed a clean install gets, so a
                        // reset lands on the four preset curves, not on none.
                        FanProfiles.SeedDefaultPresetCurves(fans, store);
                        LiveEngineSync.ReleaseCoolingAfterReset(fans, gates);
                    }
                    LiveEngineSync.Apply(store, fans, lp, gates);
                }
                PanelTopics.BroadcastPrefs(hub);
                PanelTopics.BroadcastLighting(hub);
                PanelTopics.BroadcastCooling(hub);
                return Results.Ok(ApiResponse.Ok());
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(ApiResponse.Fail("Profile not found."));
            }
        });

        // Reset a single category. If the category is shared, the reset is
        // redirected to the Primary's data and affects every profile. If the
        // category is per-profile, only the named profile's JSON is touched
        // (and in-memory state if the named profile is active).
        app.MapPost("/profiles/{id}/reset/{category}", (string id, string category, HttpContext ctx, ProfileManager pm, ILightingProvider lp, IFanControlProvider fans, MultiplexHub hub, IConfigStore store, Nexus.Service.Lifecycle.FeatureGates gates) =>
        {
            try
            {
                pm.EnsureNotHeld();
                var normalized = ProfileSharing.Normalize(category);
                var settings = store.Load();
                var isActive = id == pm.GetManifest().ActiveProfileId;
                // Capture the shared flag for the reset category BEFORE the
                // reset runs, so the post-reset re-engage decision reads the
                // value that was in force at request time.
                var categoryIsShared = normalized != null
                    && settings.SharedCategories.Contains(normalized);
                if (normalized == ProfileSharing.Lighting)
                {
                    // StopAll only when the reset flips the live engine: shared
                    // category writes through to in-memory active state (always
                    // changes), or per-profile reset on the active profile.
                    // Per-profile reset on a different profile only touches a
                    // stored JSON, so leave the live engine alone.
                    if (categoryIsShared || isActive)
                    {
                        try
                        { lp.StopAll(); }
                        catch { }
                    }
                }
                pm.ResetCategory(id, category);
                // Re-engage engines from the freshly-defaulted settings when
                // the live state changed (active profile, or shared category
                // that writes through to active).
                if ((isActive || categoryIsShared) && normalized != ProfileSharing.Panels)
                {
                    if (normalized == ProfileSharing.Cooling)
                    {
                        FanProfiles.SeedDefaultPresetCurves(fans, store);
                        LiveEngineSync.ReleaseCoolingAfterReset(fans, gates);
                    }
                    LiveEngineSync.Apply(store, fans, lp, gates);
                }
                PanelTopics.BroadcastPrefs(hub);
                PanelTopics.BroadcastLighting(hub);
                PanelTopics.BroadcastCooling(hub);
                return Results.Ok(ApiResponse.Ok());
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(ApiResponse.Fail("Profile not found."));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(ApiResponse.Fail(ex.Message));
            }
        });

        app.MapPost("/preferences", (PreferencesPatch body, HttpContext ctx, IConfigStore prefStore, ProfileManager pm, MultiplexHub hub, Nexus.Service.Lifecycle.FeatureReconciler reconciler, Nexus.Service.Telemetry.ITelemetry telemetry, Nexus.Service.Lighting.Rgb.RgbBridge? bridge) =>
        {
            // Update mode and channel decide what code this PC installs; they are not the rep's to change.
            if (RemoteAssistRequest.IsRepMarked(ctx) && (body.Update?.UpdateMode is not null || body.Update?.UpdateChannel is not null))
            {
                return RemoteAssistRequest.RefuseOsAction();
            }
            // Ending other programs reaches outside Nexus. A patch that repeats the stored value stays allowed.
            if (RemoteAssistRequest.IsRepMarked(ctx)
                && ((body.Ui?.AutoKillConflictsAtStartup is { } autoKill && autoKill != prefStore.Load().Ui.AutoKillConflictsAtStartup)
                    || (body.Ui?.EndConflictsOnLaunch is { } endOnLaunch && endOnLaunch != prefStore.Load().Ui.EndConflictsOnLaunch)))
            {
                return RemoteAssistRequest.RefuseOsAction();
            }
            if (RemoteAssistRequest.IsRepMarked(ctx)
                && Nexus.Service.Deck.DeckActionPolicy.IntroducesOsTouching(body.Panel?.DashboardLayout, prefStore.Load().Panel.DashboardLayout))
            {
                return RemoteAssistRequest.RefuseOsAction();
            }
            var amdGpuLightingChanged = false;
            // Captured inside the patch, emitted after it: the current mode
            // also rides the telemetry person profile, but only a recorded
            // transition separates a deliberate switch from the v15 migration
            // that seeded every pre-existing install to "advanced".
            (string From, string To)? lightingModeChange = null;
            (string From, string To)? coolingModeChange = null;
            Nexus.Service.Models.Panel.PanelLayoutDto? dashboardBefore = null;
            Nexus.Service.Models.Panel.PanelLayoutDto? dashboardAfter = null;
            // ApplyPatch runs the mutation and the Features before/after
            // transition under the reconciler's own lock, so a concurrent
            // PATCH /preferences cannot interleave its own before-snapshot
            // or mutation with this one.
            reconciler.ApplyPatch(s =>
            {
                if (body.Theme is { } theme)
                {
                    if (theme.Language is not null)    s.Theme.Language    = theme.Language;
                    if (theme.ThemeMode is not null)   s.Theme.ThemeMode   = theme.ThemeMode;
                    if (theme.AccentColor is not null) s.Theme.AccentColor = theme.AccentColor;
                    // ResolvedThemeMode is host-owned (HostThemeSync); a client value is dropped.
                    if (theme.BackgroundMode is not null) s.Theme.BackgroundMode = theme.BackgroundMode;
                    if (theme.AccentSource is not null) s.Theme.AccentSource = theme.AccentSource;
                    if (theme.CustomAccentColor is not null) s.Theme.CustomAccentColor = theme.CustomAccentColor;
                }
                if (body.Panel is { } panel)
                {
                    if (panel.AutoLaunch.HasValue)               s.Panel.AutoLaunch            = panel.AutoLaunch.Value;
                    if (panel.ReserveMonitor.HasValue)           s.Panel.ReserveMonitor        = panel.ReserveMonitor.Value;
                    if (panel.AlwaysOnTop.HasValue)              s.Panel.AlwaysOnTop           = panel.AlwaysOnTop.Value;
                    if (panel.ThemeSyncWithDesktop.HasValue)     s.Panel.ThemeSyncWithDesktop  = panel.ThemeSyncWithDesktop.Value;
                    if (panel.ThemeMode is not null)             s.Panel.ThemeMode             = panel.ThemeMode;
                    if (panel.AccentSyncWithDesktop.HasValue)    s.Panel.AccentSyncWithDesktop = panel.AccentSyncWithDesktop.Value;
                    if (panel.AccentColor is not null)           s.Panel.AccentColor           = panel.AccentColor;
                    if (panel.BackgroundColor is not null)       s.Panel.BackgroundColor       = panel.BackgroundColor;
                    if (panel.BackgroundColorLight is not null)  s.Panel.BackgroundColorLight  = panel.BackgroundColorLight;
                    if (panel.BackgroundMode is not null)        s.Panel.BackgroundMode        = panel.BackgroundMode;
                    if (panel.BackgroundEffect is not null)      s.Panel.BackgroundEffect      = Nexus.Service.Lighting.SimplePatternMigration.Normalize(panel.BackgroundEffect);
                    if (panel.BackgroundTemplate.HasValue)       s.Panel.BackgroundTemplate    = panel.BackgroundTemplate.Value;
                    if (panel.BackgroundOpacity.HasValue)        s.Panel.BackgroundOpacity     = panel.BackgroundOpacity.Value;
                    if (panel.PanelOpacity.HasValue)             s.Panel.PanelOpacity          = Math.Clamp(panel.PanelOpacity.Value, 0.0, 1.0);
                    if (panel.WidgetOpacity.HasValue)            s.Panel.WidgetOpacity         = panel.WidgetOpacity.Value;
                    if (panel.WidgetLabels.HasValue)             s.Panel.WidgetLabels          = panel.WidgetLabels.Value;
                    if (panel.DashboardLayout is not null)
                    {
                        dashboardBefore = s.Panel.DashboardLayout;
                        dashboardAfter = panel.DashboardLayout;
                        s.Panel.DashboardLayout = panel.DashboardLayout;
                    }
                    if (panel.DashboardGaugeGradient is not null) s.Panel.DashboardGaugeGradient = panel.DashboardGaugeGradient;
                }
                if (body.Monitoring is { } monitoring)
                {
                    if (monitoring.ShowMacStatusBarIcon.HasValue) s.Monitoring.ShowMacStatusBarIcon = monitoring.ShowMacStatusBarIcon.Value;
                    if (monitoring.ShowWindowsTrayIcon.HasValue)  s.Monitoring.ShowWindowsTrayIcon  = monitoring.ShowWindowsTrayIcon.Value;
                    if (monitoring.DetailedCollapsed is not null) s.Monitoring.DetailedCollapsed   = monitoring.DetailedCollapsed;
                    if (monitoring.EventsEnabled.HasValue)        s.Monitoring.EventsEnabled        = monitoring.EventsEnabled.Value;
                    if (monitoring.FpsOverlayEnabled.HasValue)    s.Monitoring.FpsOverlayEnabled    = monitoring.FpsOverlayEnabled.Value;
                    if (monitoring.EventKindsHidden is not null)  s.Monitoring.EventKindsHidden     = monitoring.EventKindsHidden;
                    if (monitoring.SmartPollSeconds is not null)  s.Monitoring.SmartPollSeconds     = SmartPollPolicy.Sanitize(monitoring.SmartPollSeconds);
                    if (monitoring.SmartPollDefaultSeconds.HasValue)
                        s.Monitoring.SmartPollDefaultSeconds = SmartPollPolicy.ClampSeconds(monitoring.SmartPollDefaultSeconds.Value);
                    if (monitoring.SmartPollPerDrive.HasValue) s.Monitoring.SmartPollPerDrive = monitoring.SmartPollPerDrive.Value;
                    if (monitoring.LiveDriveActivity.HasValue) s.Monitoring.LiveDriveActivity = monitoring.LiveDriveActivity.Value;
                    if (monitoring.HistoryRetentionDays.HasValue)
                        s.Monitoring.HistoryRetentionDays = Nexus.Service.Monitoring.History.MetricsHistory.NormalizeRetentionDays(monitoring.HistoryRetentionDays.Value);
                }
                if (body.Cooling is { } cooling)
                {
                    if (cooling.FanChannelOrder is not null) s.Cooling.FanChannelOrder = cooling.FanChannelOrder;
                    // Empty string is a meaningful "clear back to auto" value, distinct
                    // from null which means "client didn't send this field".
                    if (cooling.PreferredCpuTempSensorId is not null)
                        s.Cooling.PreferredCpuTempSensorId = cooling.PreferredCpuTempSensorId.Length == 0 ? null : cooling.PreferredCpuTempSensorId;
                    if (cooling.PreferredGpuTempSensorId is not null)
                        s.Cooling.PreferredGpuTempSensorId = cooling.PreferredGpuTempSensorId.Length == 0 ? null : cooling.PreferredGpuTempSensorId;
                    if (cooling.PreferredGpuId is not null)
                        s.Cooling.PreferredGpuId = cooling.PreferredGpuId.Length == 0 ? null : cooling.PreferredGpuId;
                }
                if (body.Ui is { } ui)
                {
                    if (ui.ShowConflictAlerts.HasValue) s.Ui.ShowConflictAlerts = ui.ShowConflictAlerts.Value;
                    if (ui.AutoKillConflictsAtStartup.HasValue) s.Ui.AutoKillConflictsAtStartup = ui.AutoKillConflictsAtStartup.Value;
                    if (ui.NotifyConflictLaunches.HasValue) s.Ui.NotifyConflictLaunches = ui.NotifyConflictLaunches.Value;
                    if (ui.EndConflictsOnLaunch.HasValue) s.Ui.EndConflictsOnLaunch = ui.EndConflictsOnLaunch.Value;
                    if (ui.OemAppSeeded.HasValue) s.Ui.OemAppSeeded = ui.OemAppSeeded.Value;
                    if (ui.PinnedSidebarApps is not null) s.Ui.PinnedSidebarApps = ui.PinnedSidebarApps;
                    if (ui.SidebarAppOrder is not null) s.Ui.SidebarAppOrder = ui.SidebarAppOrder;
                    if (ui.SidebarCollapsed.HasValue) s.Ui.SidebarCollapsed = ui.SidebarCollapsed.Value;
                    if (ui.DashboardAutoArrange.HasValue) s.Ui.DashboardAutoArrange = ui.DashboardAutoArrange.Value;
                    if (ui.ShowUncontrolledDevices.HasValue) s.Ui.ShowUncontrolledDevices = ui.ShowUncontrolledDevices.Value;
                    if (ui.ShowUncontrolledLightingDevices.HasValue) s.Ui.ShowUncontrolledLightingDevices = ui.ShowUncontrolledLightingDevices.Value;
                    if (ui.ShowUncontrolledCoolingDevices.HasValue) s.Ui.ShowUncontrolledCoolingDevices = ui.ShowUncontrolledCoolingDevices.Value;
                    if (ui.LightingView3d.HasValue) s.Ui.LightingView3d = ui.LightingView3d.Value;
                    if (ui.CoolingView3d.HasValue) s.Ui.CoolingView3d = ui.CoolingView3d.Value;
                    if (ui.CoolingCollisionShapes.HasValue) s.Ui.CoolingCollisionShapes = ui.CoolingCollisionShapes.Value;
                    if (ui.CoolingFlowMode is "both" or "case" or "airflow")
                    {
                        s.Ui.CoolingFlowMode = ui.CoolingFlowMode;
                    }
                    if (ui.HiddenSidebarDevices is not null)
                    {
                        s.Ui.HiddenSidebarDevices = ui.HiddenSidebarDevices
                            .Where(id => !string.IsNullOrWhiteSpace(id))
                            .Distinct(StringComparer.Ordinal)
                            .ToList();
                    }
                    if (ui.RecentStaticColors is not null) s.Ui.RecentStaticColors = UiRecents.SanitizeColors(ui.RecentStaticColors);
                    if (ui.RecentAnimations is not null) s.Ui.RecentAnimations = UiRecents.SanitizeKeys(ui.RecentAnimations.Select(Nexus.Service.Lighting.SimplePatternMigration.Normalize));
                    if (ui.LightingDashboardMode is "simple" or "advanced")
                    {
                        if (!string.Equals(s.Ui.LightingDashboardMode, ui.LightingDashboardMode, StringComparison.Ordinal))
                            lightingModeChange = (s.Ui.LightingDashboardMode, ui.LightingDashboardMode);
                        s.Ui.LightingDashboardMode = ui.LightingDashboardMode;
                    }
                    if (ui.CoolingDashboardMode is "simple" or "advanced")
                    {
                        if (!string.Equals(s.Ui.CoolingDashboardMode, ui.CoolingDashboardMode, StringComparison.Ordinal))
                            coolingModeChange = (s.Ui.CoolingDashboardMode, ui.CoolingDashboardMode);
                        s.Ui.CoolingDashboardMode = ui.CoolingDashboardMode;
                    }
                }
                if (body.Units is { } units)
                {
                    if (units.MonitoringTempUnit is { } v1) s.Units.MonitoringTempUnit = v1;
                    if (units.TimeFormat is { } v2) s.Units.TimeFormat = v2;
                    if (units.NumberFormat is { } v3) s.Units.NumberFormat = v3;
                    if (units.DateFormat is { } v4) s.Units.DateFormat = v4;
                    if (units.MonitoringWholeNumbers is { } v5) s.Units.MonitoringWholeNumbers = v5;
                }
                if (body.Update is { } update)
                {
                    if (update.UpdateMode is "notify" or "download" or "always") s.Update.UpdateMode = update.UpdateMode;
                    if (Nexus.Service.Update.UpdateService.IsValidChannel(update.UpdateChannel)) s.Update.UpdateChannel = update.UpdateChannel!;
                    if (update.LastDismissedUpdateVersion is not null) s.Update.LastDismissedUpdateVersion = update.LastDismissedUpdateVersion;
                }
                // Read once at service start; a change takes effect next boot.
                if (body.StartupDelaySeconds is { } startupDelay)
                {
                    s.StartupDelaySeconds = Math.Clamp(startupDelay, 0, Nexus.Service.Lifecycle.StartupDelayGate.MaxSeconds);
                }
                // Read once at service start; a change takes effect next boot.
                if (body.DisableGpuMonitoring is { } disableGpu)
                {
                    s.DisableGpuMonitoring = disableGpu;
                }
                if (body.ReadRamTemperatures is { } readRam)
                {
                    s.ReadRamTemperatures = readRam;
                }
                if (body.PowerMonitorsEnabled is { } powerMonitors)
                {
                    s.PowerMonitorsEnabled = powerMonitors;
                }
                if (body.AmdGpuLighting is { } amdGpu && OperatingSystem.IsLinux() && amdGpu != s.AmdGpuLighting)
                {
                    s.AmdGpuLighting = amdGpu;
                    amdGpuLightingChanged = true;
                }
                if (body.Features is { } features)
                {
                    if (features.Lighting.HasValue) s.Features.Lighting = features.Lighting.Value;
                    if (features.Cooling.HasValue) s.Features.Cooling = features.Cooling.Value;
                    if (features.Monitoring.HasValue) s.Features.Monitoring = features.Monitoring.Value;
                    if (features.Diagnostics.HasValue) s.Features.Diagnostics = features.Diagnostics.Value;
                }
                if (body.Diagnostics is { } diagnostics)
                {
                    // Thresholds and the GPU, storage and cooling toggles are retired: older clients may still send them, so they are accepted and dropped.
                    if (diagnostics.WarningLingerMinutes.HasValue)
                        s.Diagnostics.WarningLingerMinutes = Math.Max(0, diagnostics.WarningLingerMinutes.Value);
                    if (diagnostics.Notifications is { } notifications)
                    {
                        if (notifications.Enabled.HasValue)        s.Diagnostics.Notifications.Enabled        = notifications.Enabled.Value;
                        if (notifications.HighTemp.HasValue)       s.Diagnostics.Notifications.HighTemp       = notifications.HighTemp.Value;
                        if (notifications.StorageHealth.HasValue)  s.Diagnostics.Notifications.StorageHealth  = notifications.StorageHealth.Value;
                        if (notifications.Cooling.HasValue)        s.Diagnostics.Notifications.Cooling        = notifications.Cooling.Value;
                        if (notifications.MemoryTest.HasValue)     s.Diagnostics.Notifications.MemoryTest     = notifications.MemoryTest.Value;
                        if (notifications.SystemDevices.HasValue)  s.Diagnostics.Notifications.SystemDevices  = notifications.SystemDevices.Value;
                        if (notifications.GpuThrottle.HasValue)    s.Diagnostics.Notifications.GpuThrottle    = notifications.GpuThrottle.Value;
                        if (notifications.CooldownMinutes.HasValue)
                            s.Diagnostics.Notifications.CooldownMinutes = Math.Max(0, notifications.CooldownMinutes.Value);
                    }
                    if (diagnostics.Components is { } components)
                    {
                        if (components.Cpu.HasValue)     s.Diagnostics.Components.Cpu     = components.Cpu.Value;
                        if (components.Ram.HasValue)     s.Diagnostics.Components.Ram     = components.Ram.Value;
                        if (components.System.HasValue)  s.Diagnostics.Components.System  = components.System.Value;
                    }
                    if (diagnostics.IgnoredComponents is { } ignored)
                    {
                        s.Diagnostics.IgnoredComponents = ignored
                            .Where(id => !string.IsNullOrWhiteSpace(id))
                            .Select(id => id.Trim())
                            .Distinct(StringComparer.Ordinal)
                            .ToList();
                    }
                }
            }, lightingPatchValue: body.Features?.Lighting);
            if (lightingModeChange is { } lm)
            {
                telemetry.Capture(Nexus.Service.Telemetry.TelemetryEvents.DashboardModeChanged,
                    ("surface", "lighting"), ("from", lm.From), ("to", lm.To));
            }
            if (coolingModeChange is { } cm)
            {
                telemetry.Capture(Nexus.Service.Telemetry.TelemetryEvents.DashboardModeChanged,
                    ("surface", "cooling"), ("from", cm.From), ("to", cm.To));
            }
            pm.MarkDirty();
            PanelTopics.BroadcastPrefs(hub);
            if (amdGpuLightingChanged)
            {
                bridge?.OnAmdGpuLightingChanged();
            }
            if (dashboardAfter is not null)
                Nexus.Service.Telemetry.AppLifecycleTelemetry.LayoutChanged(telemetry, dashboardBefore, dashboardAfter, "desktop");
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();
    }

    /// <summary>Restores a file's wiring onto the devices this PC shows, then runs the follow-up the chain route runs after writing counts directly.</summary>
    private static WiringImportOutcome RestoreWiring(DeviceWiring wiring, IConfigStore store, Nexus.Service.Devices.ILightingDeviceProvider lightingDevices,
        Nexus.Service.Lighting.Zones.ZoneTopology topology, Nexus.Service.Lighting.Rgb.RgbBridge? bridge, Nexus.Service.Lighting.NollieLightingDeviceProvider nollie,
        bool layoutsFromFile, bool onlyUnwired)
    {
        // Device lists are read before the store lock is taken, as the chain route does.
        var cardIds = lightingDevices.GetAll().Devices.Select(d => d.Id).ToList();
        var structures = topology.AllStructures().ToList();
        var result = new WiringRestoreResult();
        WiringPresence? presence = null;
        var changed = store.TryUpdate(s =>
        {
            presence = WiringPresence.From(structures, s, cardIds);
            return (result = DeviceWiringBackup.Restore(s, wiring, presence, layoutsFromFile, onlyUnwired)).Restored > 0;
        });
        var outcome = new WiringImportOutcome
        {
            Outcome = onlyUnwired ? "filled" : "applied",
            Restored = result.Restored,
            Absent = result.Absent,
            Invalid = result.Invalid,
            Kept = result.Kept,
        };
        if (!changed || presence is null)
        {
            return outcome;
        }
        foreach (var id in (wiring.ZoneLedCounts ?? new()).Keys.Where(k => result.RestoredIds.Contains(presence.OwnerOf(k))))
        {
            nollie.PushLedCountHandshakeFor(id);
        }
        bridge?.RequestTopologyRefresh();
        return outcome;
    }

    /// <summary>The upload spooled to a temp file, or null past <see cref="ProfilePackage.MaxUploadBytes"/>.</summary>
    private static async Task<FileStream?> ReadBodyAsync(HttpRequest req)
    {
        if (req.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = ProfilePackage.MaxUploadBytes;
        }
        var spool = CreateSpoolFile();
        try
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await req.Body.ReadAsync(buffer, req.HttpContext.RequestAborted)) > 0)
            {
                if (spool.Length + read > ProfilePackage.MaxUploadBytes)
                {
                    spool.Dispose();
                    return null;
                }
                spool.Write(buffer, 0, read);
            }
            spool.Position = 0;
            return spool;
        }
        catch
        {
            spool.Dispose();
            throw;
        }
    }

    // GetTempFileName creates the file readable by this account only on Unix; a profile carries app data.
    private static FileStream CreateSpoolFile() =>
        new(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
}
