using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for settings profiles. A switch goes through <see cref="Nexus.Service.Routes.ProfileRoutes.SwitchAndAnnounce"/>,
/// the call behind POST /profiles/{id}/switch, so fans, lighting and every other per-profile setting
/// change together exactly as they do from the app.
/// </summary>
public static class ProfileActions
{
    /// <summary>
    /// A profile switch makes every open view refetch, and that remounts the app that asked: its worker
    /// is terminated, so a reply sent after the switch never reaches it. The switch therefore runs
    /// after this delay, long enough for the acknowledgement to arrive first.
    /// </summary>
    internal static TimeSpan SwitchDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>The most recent scheduled switch, for tests to await.</summary>
    internal static Task PendingSwitch = Task.CompletedTask;

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("profiles.list", (services, _, _) =>
        {
            var manifest = services.GetRequiredService<ProfileManager>().GetManifest();
            var dto = new AppProfilesDto
            {
                Profiles = manifest.Profiles.Select(p => new AppProfileDto { Id = p.Id, Name = p.Name }).ToList(),
                ActiveId = manifest.ActiveProfileId,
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
            var profiles = services.GetRequiredService<ProfileManager>();
            if (!profiles.GetManifest().Profiles.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal)))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown profile"));
            }
            var hub = services.GetRequiredService<MultiplexHub>();
            var delay = SwitchDelay;
            PendingSwitch = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    Nexus.Service.Routes.ProfileRoutes.SwitchAndAnnounce(profiles, hub, id!);
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[apps] profile switch to {id} failed: {ex.Message}");
                }
            });
            return Task.FromResult<JsonElement?>(Ack(true, applied: id));
        });
    }

    public static IReadOnlyList<string> AllActions => new[] { "profiles.list", "profiles.switch" };
}
