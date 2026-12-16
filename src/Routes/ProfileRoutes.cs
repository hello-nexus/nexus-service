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
    /// <summary>
    /// Switches the active profile and tells every open view. A switch swaps the entire prefs block,
    /// so everyone refetches via the broadcasts. The switch route and the app action share this.
    /// </summary>
    public static void SwitchAndAnnounce(ProfileManager pm, MultiplexHub hub, string id, string source = "unspecified")
    {
        pm.SwitchProfile(id, source);
        PanelTopics.BroadcastPrefs(hub);
        PanelTopics.BroadcastLighting(hub);
        PanelTopics.BroadcastCooling(hub);
    }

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
            return BuildList(pm, assignments, isDesktop, store);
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

        app.MapPost("/profiles/{id}/switch", (string id, ProfileManager pm, IConfigStore store, MultiplexHub hub, ProfileSwitchGuard guard) =>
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
                SwitchAndAnnounce(pm, hub, id, "route");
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

        app.MapGet("/profiles/{id}/export", (string id, ProfileManager pm, AppDataStore appDataStore, Nexus.Service.Lighting.Scene.LightingSceneStore scene, Nexus.Service.Cloud.CloudAccountService accounts) =>
        {
            // The PC setup rides in the app-data bundle; the file names this machine so an import can tell it from another's.
            var json = AppDataStore.IsValidProfileId(id)
                ? pm.ExportProfileJson(id, Nexus.Service.Cloud.CoolingLayoutBackup.Attach(Nexus.Service.Cloud.PcSetupBackup.Attach(appDataStore.ReadProfile(id), scene.Setup, out _), scene.Cooling, out _), Nexus.Service.Cloud.PcSetupBackup.MachineDigest(accounts.ResolveStableInstallId()))
                : null;
            return json == null
                ? Results.NotFound(ApiResponse.Fail("Profile not found."))
                : Results.Text(json, "application/json");
        });

        app.MapPost("/profiles/import/inspect", async (HttpRequest req) =>
        {
            var parsed = ProfileBundle.Parse(await ReadBodyAsync(req));
            if (!parsed.Ok)
            {
                return Results.BadRequest(ApiResponse.Fail(parsed.Error!));
            }
            return Results.Json(
                new ProfileInspectResponse { Name = parsed.Name, AppIds = ProfileBundle.AppIdsOf(parsed.AppData), Format = parsed.Format },
                AppJsonContext.Default.ProfileInspectResponse);
        });

        app.MapPost("/profiles/import", async (HttpRequest req, ProfileManager pm, MultiplexHub hub,
            AppDataStore appDataStore, Nexus.Service.Lighting.Scene.LightingSceneStore scene, Nexus.Service.Cloud.CloudAccountService accounts, bool? replace, string? appData) =>
        {
            var parsed = ProfileBundle.Parse(await ReadBodyAsync(req));
            if (!parsed.Ok)
            {
                return Results.BadRequest(ApiResponse.Fail(parsed.Error!));
            }
            var skipAppData = string.Equals(appData, "skip", StringComparison.OrdinalIgnoreCase);

            try
            {
                var entry = pm.ImportProfileJson(parsed.ProfileJson, replace == true);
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

                if (replace == true)
                {
                    // A replace can overwrite the active profile; refetch the
                    // same way /profiles/{id}/switch does.
                    PanelTopics.BroadcastPrefs(hub);
                    PanelTopics.BroadcastLighting(hub);
                    PanelTopics.BroadcastCooling(hub);
                }
                return Results.Ok(new ProfileResponse { Profile = entry, PcSetup = setupOutcome });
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
        });

        app.MapGet("/preferences", (IConfigStore store, Nexus.Service.Panel.DashboardLayoutRevision? revision = null) =>
        {
            var s = store.Load();
            // Read under the lock the layout writers bump under, so the revision matches the layout.
            long dashboardRevision = 0;
            store.Read(_ => dashboardRevision = revision?.Current ?? 0);
            return new Preferences
            {
                Theme = s.Theme,
                Panel = s.Panel,
                DashboardRevision = dashboardRevision,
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

        app.MapPut("/profiles/sharing/categories", (SetCategorySharedBody body, ProfileManager pm, MultiplexHub hub) =>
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
        app.MapPost("/profiles/{id}/reset/{category}", (string id, string category, ProfileManager pm, ILightingProvider lp, IFanControlProvider fans, MultiplexHub hub, IConfigStore store, Nexus.Service.Lifecycle.FeatureGates gates) =>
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

        app.MapPost("/preferences", (PreferencesPatch body, ProfileManager pm, MultiplexHub hub, Nexus.Service.Lifecycle.FeatureReconciler reconciler, Nexus.Service.Telemetry.ITelemetry telemetry, Nexus.Service.Lighting.Rgb.RgbBridge? bridge, Nexus.Service.Widgets.Wingman.WingmanWidgetPlacer? placer = null, Nexus.Service.Panel.DashboardLayoutRevision? revision = null) =>
        {
            PreferencesApplier.Apply(body, pm, hub, reconciler, telemetry, bridge, placer, revision);
            return ApiResponse.Ok();
        }).AllowPanel();
    }

    private static async Task<byte[]> ReadBodyAsync(HttpRequest req)
    {
        using var buffer = new MemoryStream();
        await req.Body.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
