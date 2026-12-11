using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Nexus.Service.Serialization;
using Nexus.Service.Wingman;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>Host action that asks the Nexus window the app runs in to open a place, with the same whitelist Wingman's
/// open options use. The service only validates; the web host that dispatched the call performs the navigation.</summary>
public static class OpenPlaceActions
{
    public const string ActionName = "nexus.open";

    // A navigation pulls the user off what they were doing, so an app gets a few a minute.
    private static readonly OpenUrlActions.LaunchLimiter Opens = new(6, TimeSpan.FromMinutes(1));

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register(ActionName, (services, args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var place = WingmanOpenTargets.ResolvePlace(Str(args, "place"));
            if (place is null)
            {
                return Task.FromResult<JsonElement?>(Refuse("unknown place"));
            }
            if (!Opens.TryAcquire(Str(args, "__appId") ?? "", DateTime.UtcNow))
            {
                return Task.FromResult<JsonElement?>(Refuse("rate limit exceeded"));
            }
            Dictionary<string, string>? with = null;
            if (args is not null && args.TryGetValue("with", out var raw))
            {
                with = WingmanOpenTargets.Sanitize(place, raw);
            }
            var dto = new Nexus.Service.Models.Widgets.AppOpenAckDto { Ok = true, Place = place, With = with };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppOpenAckDto));
        }, AppActionTier.DesktopOnly);
    }

    public static IReadOnlyList<string> AllActions => new[] { ActionName };

    private static JsonElement Refuse(string message) =>
        ToElement(new Nexus.Service.Models.Widgets.AppOpenAckDto { Ok = false, Message = message }, AppJsonContext.Default.AppOpenAckDto);
}
