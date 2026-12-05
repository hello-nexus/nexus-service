using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Helper;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for settings profiles. A switch is the one POST /profiles/{id}/switch runs
/// (<see cref="Nexus.Service.Routes.ProfileRoutes.SwitchAndAnnounce"/>), so fans, lighting and every
/// other per-profile setting change together exactly as they do from the app. The switch restarts
/// every app that keeps profile data, the caller included, so it runs after the dispatch reply has
/// been written (<see cref="AppDispatchFollowUp"/>), through <see cref="ProfileSwitcher"/> so
/// overlapping requests run one at a time with the last winning.
/// </summary>
public static class ProfileActions
{
    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("profiles.list", (services, args, _) =>
        {
            var manifest = services.GetRequiredService<ProfileManager>().GetManifest();
            var dto = new AppProfilesDto
            {
                Profiles = manifest.Profiles.Select(p => new AppProfileDto { Id = p.Id, Name = p.Name }).ToList(),
                ActiveId = manifest.ActiveProfileId,
                SwitchError = services.GetService<ProfileSwitcher>()?.LastErrorFor(Str(args, "__appId")),
            };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppProfilesDto));
        });

        registry.Register("profiles.switch", (services, args, _) =>
        {
            var id = Str(args, "id");
            if (string.IsNullOrEmpty(id))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing id"));
            }
            if (!services.GetRequiredService<ProfileManager>().GetManifest().Profiles.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal)))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown profile"));
            }
            // Refused up front, as the route refuses it, so the app is not told ok for a switch that cannot happen. The switcher checks again when it runs, since assignments can change in between.
            if (services.GetService<Nexus.Service.Profiles.Sessions.ProfileSwitchGuard>() is { } guard && !guard.Authorize(id).Allowed)
            {
                return Task.FromResult<JsonElement?>(Ack(false, ProfileSwitcher.AssignedToOtherMessage));
            }
            var switcher = services.GetRequiredService<ProfileSwitcher>();
            var appId = Str(args, "__appId") ?? "";
            // Queued, not awaited: the follow-up runs inside the finished request and must not hold its connection.
            services.GetRequiredService<AppDispatchFollowUp>().Add(() =>
            {
                switcher.Request(appId, id!).ObserveFaults();
                return Task.CompletedTask;
            });
            return Task.FromResult<JsonElement?>(Ack(true, applied: id));
        });
    }

    public static IReadOnlyList<string> AllActions => new[] { "profiles.list", "profiles.switch" };
}
