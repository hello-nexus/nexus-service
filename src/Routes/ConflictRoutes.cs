using System;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Auth;
using Nexus.Service.Conflicts;
using Nexus.Service.Models.Conflicts;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sockets;

namespace Nexus.Service.Routes;

/// <summary>
/// REST surface for the sidebar conflict warning. The watcher running
/// in the background broadcasts changes over the multiplex hub on topic
/// <c>conflicts</c>; these endpoints exist for clients that prefer a
/// one-shot fetch and for the "End task" button.
/// </summary>
public static class ConflictRoutes
{
    public static void MapConflictEndpoints(this WebApplication app)
    {
        // Current set of detected conflicts. Cheap - backed by the
        // watcher's in-memory snapshot, no rescan.
        app.MapGet("/conflicts", (ConflictWatcher watcher) =>
        {
            var conflicts = watcher.GetConflicts();
#if DEV_TOOLS
            conflicts = Nexus.Service.Dev.DevSimEvents.Current?.ApplyConflicts(conflicts) ?? conflicts;
#endif
            var response = new GetConflictsResponse();
            foreach (var c in conflicts)
                response.Conflicts.Add(c);
            return Results.Ok(response);
        }).SupportNever();

        // Every app the catalog knows about, running or not - what the
        // settings modal lists so a user can opt an app out of the startup
        // shutdown before it has ever been detected. Names the app only;
        // the process/service names it resolves to stay server-side.
        app.MapGet("/conflicts/catalog", () =>
        {
            var response = new GetConflictCatalogResponse();
            foreach (var def in ConflictAppCatalog.All)
            {
                response.Apps.Add(new ConflictCatalogApp
                {
                    Id = def.Id,
                    DisplayName = def.DisplayName,
                    Category = def.Category,
                });
            }
            return Results.Ok(response);
        }).SupportView();

        // Read-only: what still launches each detected conflict at boot.
        // Separate from GET /conflicts so the watcher's poll stays cheap, and
        // so nothing is inspected until a user opens a surface that offers the
        // action. Apps with no verified recipe are absent from the response
        // entirely, which is how the SPA knows not to offer the button.
        app.MapGet("/conflicts/autostart", (ConflictWatcher watcher) =>
        {
            var response = new GetConflictAutostartResponse();
            foreach (var c in watcher.GetConflicts())
            {
                var def = ConflictWatcher.FindById(c.Id);
                if (def is null || !ConflictAutostart.IsSupported(def)) continue;
                response.Apps.Add(new ConflictAutostartStatus
                {
                    Id = c.Id,
                    Entries = ConflictAutostart.Find(def),
                });
            }
            return Results.Ok(response);
        }).SupportNever();

        // Disables everything the app's own recipe finds enabled. Only ever
        // reached from an explicit per-app user action; nothing here runs on
        // detection or on render. As with the kill route, the caller sends a
        // catalog id and never a registry path or service name.
        app.MapPost("/conflicts/autostart/disable", (DisableConflictAutostartBody body) =>
        {
            var def = ConflictWatcher.FindById(body?.Id ?? "");
            if (def is null)
            {
                return Results.BadRequest(new DisableConflictAutostartResponse { Error = true, Msg = "unknown conflict id" });
            }
            if (!ConflictAutostart.IsSupported(def))
            {
                return Results.BadRequest(new DisableConflictAutostartResponse { Error = true, Msg = "no verified autostart recipe" });
            }

            var entries = ConflictAutostart.Find(def);
            if (entries.Count == 0)
            {
                return Results.Ok(new DisableConflictAutostartResponse { Error = false, Msg = "already disabled" });
            }

            // Anything short of every entry leaves the app still starting with
            // Windows, so a partial result is reported as a failure.
            var disabled = ConflictAutostart.Disable(def, entries);
            return Results.Ok(new DisableConflictAutostartResponse
            {
                Error = disabled < entries.Count,
                Msg = disabled == entries.Count ? "Ok" : $"disabled {disabled} of {entries.Count}",
                Disabled = disabled,
            });
        }).LocalhostOnly().SupportNever();

        // Windows' own Dynamic Lighting - the conflicting "app" that ships with
        // the OS, driving the same LampArray devices. An unsupported platform
        // answers with the default state, whose Available false is what the SPA
        // reads to hide the section.
        // Loopback only, like the POST below: the read walks every HID
        // interface on the box. A LAN or relay browser renders the same modal,
        // so the row is absent there rather than never offered.
        app.MapGet("/conflicts/dynamic-lighting", () => Results.Ok(
            WindowsDynamicLighting.IsSupported() ? WindowsDynamicLighting.Read() : new WindowsDynamicLightingState()))
            .LocalhostOnly().SupportNever();

        // Answers with the state re-read from the registry, so the SPA renders
        // what Windows actually holds rather than what it asked for. Every path
        // answers 200: the client collapses a non-2xx to null, which would
        // reach the user as nothing happening.
        // This is the one control for Dynamic Lighting: turning it on also
        // whitelists the conflict entry (Nexus leaves it alone) and turning it
        // off removes that, in service-side steps so no client can leave the
        // setting and the policy split. On whitelists first so the watcher
        // cannot revert the user's own switch; off writes first and then
        // un-whitelists, and stays un-whitelisted when the write did not take,
        // so the conflict settings apply to it again (alert, or turn it off)
        // and the state returned shows it still on.
        app.MapPost("/conflicts/dynamic-lighting", (SetWindowsDynamicLightingBody? body, ConflictWatcher watcher, IConfigStore store, MultiplexHub hub) =>
        {
            if (!WindowsDynamicLighting.IsSupported()) return Results.Ok(new WindowsDynamicLightingState());
            if (body?.Enabled is null) return Results.Ok(WindowsDynamicLighting.Read());
            var want = body.Enabled.Value;
            WindowsDynamicLightingState state;
            if (want)
            {
                SetDynamicLightingWhitelisted(store, hub, true);
                state = WindowsDynamicLighting.Write(true);
                if (state.Available && !state.Enabled) SetDynamicLightingWhitelisted(store, hub, false);
            }
            else
            {
                state = WindowsDynamicLighting.Write(false);
                SetDynamicLightingWhitelisted(store, hub, false);
                if (state.Available && state.Enabled)
                {
                    ServiceLog.Warn("[conflicts] dynamic lighting: still on after a turn-off request; it is no longer whitelisted, so Nexus alerts or turns it off per the conflict settings");
                }
            }
            // The running list carries this setting as a conflict, so it is rescanned now instead of at the next poll.
            watcher.PillarsChanged();
            return Results.Ok(state);
        }).LocalhostOnly().SupportNever();

        // Adds or removes one app on the conflict whitelist in a single store
        // mutation, so it cannot clobber a concurrent server-side sync the way a
        // client-computed whole-list write would.
        app.MapPost("/conflicts/whitelist", (SetConflictWhitelistedBody body, IConfigStore store, MultiplexHub hub, ConflictWatcher watcher) =>
        {
            var def = ConflictWatcher.FindById(body?.Id ?? "");
            if (def is null)
            {
                return Results.BadRequest(new SetConflictWhitelistedResponse { Error = true, Msg = "unknown conflict id" });
            }
            store.Update(s =>
            {
                var others = s.Ui.ConflictAutoKillExclusions
                    .Where(id => !string.Equals(id, def.Id, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (body!.Whitelisted) others.Add(def.Id);
                s.Ui.ConflictAutoKillExclusions = others;
            });
            ServiceLog.Info($"[conflicts] whitelist: {def.DisplayName} {(body!.Whitelisted ? "added" : "removed")}");
            PanelTopics.BroadcastPrefs(hub);
            // Rescans so the filtered list reflects the change at once, as a pillar change does.
            watcher.PillarsChanged();
            return Results.Ok(new SetConflictWhitelistedResponse());
        }).SupportNever();

        // Also the "Turn off" action for a setting entry (Windows Dynamic
        // Lighting): ConflictKiller writes it off and answers from the re-read.
        // Terminate every running process matching the catalog entry for
        // <c>body.Id</c>, then stop any Windows services it lists (for apps
        // whose background service re-grabs the hardware). We never trust a
        // caller-supplied process/service name - the SPA only sends a catalog
        // id, and we resolve it to the names we have already vetted in
        // ConflictAppCatalog.
        app.MapPost("/conflicts/kill", async (KillConflictBody body, ConflictWatcher watcher, ConflictGracefulEnd ender, HttpContext http) =>
        {
            var def = ConflictWatcher.FindById(body?.Id ?? "");
            // The setting entry writes the console user's registry, so it is loopback only like /conflicts/dynamic-lighting.
            if (!KillAllowed(def, AuthRequestPolicy.IsLoopbackRemote(http))) return Results.NotFound();
            if (def is null)
            {
                return Results.BadRequest(new KillConflictResponse
                {
                    Error = true,
                    Msg = "unknown conflict id",
                });
            }

            // Measured, not inferred: ProcessKiller.Kill reports that it FOUND
            // processes, its own Kill being swallowed, and StopService counts an
            // already-stopped service as success.
            if (!def.IsSetting && ConflictKiller.AnyBackOffOnlyRunning(def, ConflictSignerGate.Default))
            {
                return Results.Ok(new KillConflictResponse { Error = true, Msg = "An installer is running" });
            }

            // A graceful close can wait seconds, so it runs off the request thread.
            var outcome = await Task.Run(() => ender.EndWithOutcome(def));
            ServiceLog.Info($"[conflicts] end task: {def.DisplayName} runningBefore={outcome.RunningBefore} runningAfter={outcome.RunningAfter}");
            // The list is rescanned now so a surface refetching after the write sees the new state, not the last scan's.
            if (def.IsSetting) watcher.PillarsChanged();

            return Results.Ok(new KillConflictResponse
            {
                Error = false,
                Msg = !outcome.RunningBefore ? "No matching process"
                    : outcome.RunningAfter ? "Still running"
                    : "Killed",
                Killed = outcome.Killed,
            });
        }).SupportNever();
    }

    /// <summary>App kills keep working from any authenticated caller; the setting entry writes the console user's registry and needs loopback.</summary>
    internal static bool KillAllowed(ConflictAppDefinition? def, bool loopback) => def is not { IsSetting: true } || loopback;

    /// <summary>Adds or removes <see cref="WindowsDynamicLighting.ConflictId"/> on the conflict whitelist in one store mutation, and republishes prefs when it changed.</summary>
    internal static void SetDynamicLightingWhitelisted(IConfigStore store, MultiplexHub? hub, bool whitelisted)
    {
        var changed = false;
        store.Update(s =>
        {
            var current = s.Ui.ConflictAutoKillExclusions;
            var listed = current.Exists(id => string.Equals(id, WindowsDynamicLighting.ConflictId, StringComparison.OrdinalIgnoreCase));
            if (listed == whitelisted) return;
            var others = current.Where(id => !string.Equals(id, WindowsDynamicLighting.ConflictId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (whitelisted) others.Add(WindowsDynamicLighting.ConflictId);
            s.Ui.ConflictAutoKillExclusions = others;
            changed = true;
        });
        if (changed && hub is not null) PanelTopics.BroadcastPrefs(hub);
    }
}
