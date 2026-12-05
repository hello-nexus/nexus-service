using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.FocusModes;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for focus modes. The read is the status <c>GET /api/focus</c> serves (<see cref="FocusRoutes.BuildStatus"/>)
/// without the triggering games, and the write is the manual on/off <c>POST /api/focus/active</c> runs
/// (<see cref="FocusRoutes.SetActive"/>), so the top bar chip, the Stream Deck and every panel follow the same change.
/// </summary>
public static class FocusActions
{
    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("focus.state", (services, _, _) =>
        {
            var status = FocusRoutes.BuildStatus(services.GetRequiredService<FocusModeState>(), services.GetRequiredService<IConfigStore>());
            var dto = new AppFocusStateDto
            {
                ActiveId = status.ActiveModeId,
                Reason = status.Reason,
                Modes = status.Modes.Select(m => new AppFocusModeDto
                {
                    Id = m.Id,
                    Name = m.Name,
                    Icon = m.Icon,
                    BuiltIn = m.BuiltIn,
                    Trigger = m.Trigger,
                }).ToList(),
            };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppFocusStateDto));
        });

        registry.Register("focus.setActive", (services, args, _) =>
        {
            // A mode id turns that mode on and null turns focus off; a missing key is a mistake, not an off switch.
            if (args is null || !args.TryGetValue("id", out var idEl) || idEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "id must be a mode id, or null to turn focus off"));
            }
            var id = idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            if (idEl.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(id))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "id must be a mode id, or null to turn focus off"));
            }
            var applied = FocusRoutes.SetActive(id, services.GetRequiredService<FocusModeState>(),
                services.GetRequiredService<IConfigStore>(), services.GetRequiredService<MultiplexHub>());
            return Task.FromResult<JsonElement?>(applied ? Ack(true, applied: id ?? "off") : Ack(false, "unknown mode"));
        });
    }

    public static IReadOnlyList<string> AllActions => new[] { "focus.state", "focus.setActive" };
}
