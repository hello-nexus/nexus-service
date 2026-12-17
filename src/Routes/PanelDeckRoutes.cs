using System.Collections.Generic;
using Nexus.Service.Auth;
using Nexus.Service.Deck;
using Nexus.Service.Models;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>
/// A panel deck key press, executed server-side from the action stored in the
/// widget's deck instance/preset. The request names a slot, never an action:
/// a paired panel triggers the file, hotkey, text and audio keys the desktop
/// app configured (DeckLayoutPolicy keeps a panel session from authoring
/// them), while <c>/system/open-path</c>, <c>/system/input/*</c> and
/// <c>/system/audio/play</c> stay desktop-token only.
/// </summary>
public static class PanelDeckRoutes
{
    public static void MapPanelDeckEndpoints(this WebApplication app)
    {
        app.MapPost("/panel/deck/dispatch", async (HttpContext ctx, PanelDeckDispatchBody body, PanelDeviceRegistry registry, IConfigStore store, IDeckActionExecutor executor, PanelPhonePairingService pairing, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.DeviceId) || string.IsNullOrWhiteSpace(body.WidgetId))
            {
                return Results.BadRequest(ApiResponse.Fail("deviceId and widgetId are required"));
            }
            var action = ResolveAction(registry.Get(body.DeviceId)?.Layout, store.Load().StreamDeck, body);
            if (action is null)
            {
                return Results.NotFound(ApiResponse.Fail("deck slot not found"));
            }
            if (ctx.Items.TryGetValue(PathAuthMiddleware.PhoneSessionIdItem, out var rawSession)
                && rawSession is string sessionId
                && !string.IsNullOrEmpty(sessionId))
            {
                var (needsPower, needsScreenCapture) = InspectRequiredPhonePermissions(action);
                if ((needsPower && !pairing.HasSessionPermission(sessionId, PhoneSessionPermission.Power))
                    || (needsScreenCapture && !pairing.HasSessionPermission(sessionId, PhoneSessionPermission.ScreenCapture)))
                {
                    return Results.Json(
                        ApiResponse.Fail("This device does not have permission for this action."),
                        AppJsonContext.Default.ApiResponse,
                        statusCode: StatusCodes.Status403Forbidden);
                }
            }
            var folderPath = body.FolderPath ?? new List<int>();
            var latchKey = $"panel:{body.DeviceId}:{body.WidgetId}:{body.Page}:{string.Join('.', folderPath)}:{body.Slot}";
            await executor.ExecuteAsync(action, $"panel:{body.DeviceId}", body.Slot, latchKey, ct);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();
    }

    /// <summary>
    /// Recursively inspects a deck action (including <c>sequence</c> steps and
    /// <c>toggle</c> branches) to determine whether a paired phone session needs
    /// per-device <see cref="PhoneSessionPermission.Power"/> or
    /// <see cref="PhoneSessionPermission.ScreenCapture"/> permission.
    /// </summary>
    internal static (bool NeedsPower, bool NeedsScreenCapture) InspectRequiredPhonePermissions(DeckAction? action, int depth = 0)
    {
        if (action is null || depth > 16)
            return (false, false);

        if (string.Equals(action.Type, "power", StringComparison.OrdinalIgnoreCase))
            return (true, false);

        if (string.Equals(action.Type, "system", StringComparison.OrdinalIgnoreCase)
            && action.SystemAction?.Op is { } op
            && (string.Equals(op, "screenshot", StringComparison.OrdinalIgnoreCase)
                || string.Equals(op, "screenRecord", StringComparison.OrdinalIgnoreCase)))
        {
            return (false, true);
        }

        var needsPower = false;
        var needsScreen = false;
        if (string.Equals(action.Type, "sequence", StringComparison.OrdinalIgnoreCase) && action.Steps is not null)
        {
            foreach (var step in action.Steps)
            {
                var (p, s) = InspectRequiredPhonePermissions(step?.Action, depth + 1);
                needsPower |= p;
                needsScreen |= s;
            }
        }
        else if (string.Equals(action.Type, "toggle", StringComparison.OrdinalIgnoreCase))
        {
            var (p1, s1) = InspectRequiredPhonePermissions(action.On, depth + 1);
            var (p2, s2) = InspectRequiredPhonePermissions(action.Off, depth + 1);
            needsPower |= p1 || p2;
            needsScreen |= s1 || s2;
        }

        return (needsPower, needsScreen);
    }

    /// <summary>
    /// The stored action the press names, or null when the widget is not a deck
    /// widget in this layout, its instance has no resolvable preset, or the
    /// fitted slot holds no action. A toggle resolves to the requested branch
    /// when the panel supplied one.
    /// </summary>
    internal static DeckAction? ResolveAction(PanelLayoutDto? layout, StreamDeckSettings settings, PanelDeckDispatchBody body)
    {
        var widget = FindWidget(layout, body.WidgetId);
        if (widget is null || !string.Equals(widget.Type, DeckLayoutPolicy.DeckWidgetType, StringComparison.Ordinal))
        {
            return null;
        }
        var instanceId = DeckInstanceResolver.WidgetInstanceId(body.WidgetId);
        DeckConfig config;
        if (DeckInstanceResolver.ResolveMode(settings, instanceId) == "pageSwitcher")
        {
            config = settings.Instances.TryGetValue(instanceId, out var inst) && inst.PageSwitcherDeck is not null
                ? inst.PageSwitcherDeck
                : new DeckConfig();
        }
        else
        {
            var grid = DeckConfigNavigation.InnerGridForSize(widget.Size);
            config = DeckInstanceResolver.ResolveFittedConfig(
                settings, instanceId, grid.Cols, grid.Rows, DeckTargetKind.Widget);
        }

        var indices = new List<int>(body.FolderPath ?? new List<int>()) { body.Slot };
        var action = DeckConfigNavigation.ResolveSlot(config, body.Page, indices)?.Action;
        if (action is null)
        {
            return null;
        }
        if (action.Type == "toggle" && body.Branch is "on" or "off")
        {
            return body.Branch == "on" ? action.On : action.Off;
        }
        return action;
    }

    private static PanelWidgetDto? FindWidget(PanelLayoutDto? layout, string widgetId)
    {
        if (layout is null)
        {
            return null;
        }
        foreach (var page in layout.Pages)
        {
            foreach (var widget in page.Widgets)
            {
                if (string.Equals(widget.Id, widgetId, StringComparison.Ordinal))
                {
                    return widget;
                }
            }
        }
        if (layout.Docked is not null)
        {
            foreach (var widget in layout.Docked)
            {
                if (string.Equals(widget.Id, widgetId, StringComparison.Ordinal))
                {
                    return widget;
                }
            }
        }
        return null;
    }
}
