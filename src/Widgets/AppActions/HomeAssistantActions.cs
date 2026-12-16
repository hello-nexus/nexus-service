using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Integrations.HomeAssistant;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for Home Assistant. The read is <c>GET /home-assistant/entities</c> and the write is
/// <c>POST /home-assistant/entity/set</c> (<see cref="HomeAssistantHub.SetEntityAsync"/>), so an app controls exactly the
/// domains and commands Nexus's own Home Assistant page does, with the connection the user already set up there.
/// </summary>
public static class HomeAssistantActions
{
    /// <summary>The action verbs, in the order messages list them.</summary>
    internal static readonly IReadOnlyList<string> Commands = new[] { "run", "open", "close", "stop", "lock", "unlock" };

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("homeAssistant.entities", (services, _, _) =>
        {
            var response = services.GetRequiredService<HomeAssistantHub>().GetEntitiesResponse();
            // The hub's error is the exception text of a failed connection, which can carry the user's Home Assistant address.
            if (response.Error.Length > 0)
            {
                response.Error = "Home Assistant could not be reached";
            }
            return Task.FromResult<JsonElement?>(ToElement(response, AppJsonContext.Default.HaEntitiesResponse));
        });

        registry.Register("homeAssistant.setEntity", async (services, args, ct) =>
        {
            if (!TryBuild(args, out var body, out var invalid))
            {
                return Result(false, invalid);
            }
            var hub = services.GetRequiredService<HomeAssistantHub>();
            // The route answers one message for every failure; an app needs to know which one it hit.
            var snapshot = hub.GetEntitiesResponse();
            if (!snapshot.Configured)
            {
                return Result(false, "Home Assistant is not set up in Nexus");
            }
            // Matched the way the hub's own cache is, ignoring case, and not gated on the live socket: the command and its
            // read-back go over REST, so it works whenever Home Assistant answers, as the route's does.
            var entity = snapshot.Entities.FirstOrDefault(e => string.Equals(e.Id, body.EntityId, StringComparison.OrdinalIgnoreCase));
            if (entity is null)
            {
                return Result(false, "unknown entity");
            }
            body.EntityId = entity.Id;
            if (!HomeAssistantHub.ResolveService(entity.Domain, body, entity.CodeRequired).Ok)
            {
                return Result(false, entity.CodeRequired
                    ? "this lock needs a code, which Nexus cannot supply"
                    : $"that command does not apply to a {entity.Domain}");
            }
            var updated = await hub.SetEntityAsync(body, ct);
            return updated is null
                ? Result(false, "Home Assistant did not accept the command")
                : Result(true, null, updated);
        });
    }

    private static JsonElement Result(bool ok, string? message, HaEntityDto? entity = null)
        => ToElement(new AppHomeAssistantSetDto { Ok = ok, Message = message, Entity = entity }, AppJsonContext.Default.AppHomeAssistantSetDto);

    /// <summary>Reads the arguments into the route's body, refusing a wrong type or a value outside what Home Assistant accepts rather than clamping it.</summary>
    internal static bool TryBuild(Dictionary<string, JsonElement>? args, out HaSetEntityBody body, out string message)
    {
        body = new HaSetEntityBody();
        message = "";
        var id = Str(args, "id")?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            message = "missing id";
            return false;
        }
        body.EntityId = id;
        if (Has(args, "on"))
        {
            if (Bool(args, "on") is not { } on)
            {
                message = "on must be true or false";
                return false;
            }
            body.On = on;
        }
        if (Has(args, "brightnessPct"))
        {
            if (Num(args, "brightnessPct") is not { } pct || !double.IsFinite(pct) || pct < 0 || pct > 100)
            {
                message = "brightnessPct must be a number from 0 to 100";
                return false;
            }
            body.BrightnessPct = (int)Math.Round(pct, MidpointRounding.AwayFromZero);
        }
        if (Has(args, "colorTempK"))
        {
            if (Num(args, "colorTempK") is not { } kelvin || !double.IsFinite(kelvin) || kelvin < 1000 || kelvin > 10000)
            {
                message = "colorTempK must be a number from 1000 to 10000";
                return false;
            }
            body.ColorTempK = (int)Math.Round(kelvin, MidpointRounding.AwayFromZero);
        }
        if (Has(args, "rgb"))
        {
            if (!TryRgb(args!["rgb"], out var rgb))
            {
                message = "rgb must be three whole numbers from 0 to 255";
                return false;
            }
            body.Rgb = rgb;
        }
        if (Has(args, "action"))
        {
            var action = Str(args, "action");
            if (action is null || !Commands.Contains(action))
            {
                message = "action must be one of run, open, close, stop, lock, unlock";
                return false;
            }
            body.Action = action;
        }
        return true;
    }

    private static bool Has(Dictionary<string, JsonElement>? args, string key) => args is not null && args.ContainsKey(key);

    private static bool TryRgb(JsonElement el, out int[] rgb)
    {
        rgb = Array.Empty<int>();
        if (el.ValueKind != JsonValueKind.Array || el.GetArrayLength() != 3)
        {
            return false;
        }
        var values = new int[3];
        var i = 0;
        foreach (var part in el.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Number || !part.TryGetDouble(out var d) || !double.IsFinite(d) || d < 0 || d > 255 || d != Math.Floor(d))
            {
                return false;
            }
            values[i++] = (int)d;
        }
        rgb = values;
        return true;
    }

    public static IReadOnlyList<string> AllActions => new[] { "homeAssistant.entities", "homeAssistant.setEntity" };
}
