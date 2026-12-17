using Nexus.Service.Deck;
using Nexus.Service.Hotkeys;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Auth;

namespace Nexus.Service.Routes;

/// <summary>
/// Global hotkey bindings. Desktop token only: none of these routes is marked
/// AllowPanel, so a panel or phone session gets 403 from the auth middleware.
/// Every successful call returns the same body as GET /hotkeys, which is also
/// what the "hotkeys" WebSocket topic carries.
/// </summary>
public static class HotkeyRoutes
{
    public static void MapHotkeyEndpoints(this WebApplication app)
    {
        app.MapGet("/hotkeys", (HotkeyService hotkeys) =>
            Results.Json(hotkeys.BuildResponse(), AppJsonContext.Default.HotkeysResponse));

        app.MapPut("/hotkeys/{id}", async (string id, HotkeyBinding body, HotkeyService hotkeys, HttpContext ctx, IConfigStore store) =>
        {
            if (!string.IsNullOrEmpty(body.Id) && body.Id != id)
            {
                return Fail(HotkeyErrorCodes.IdMismatch, "id in body does not match path", 400);
            }
            body.Id = id;
            // A client does not set the fields kept for a newer build; the stored binding's are carried over on save. Only the
            // binding, its target and the target's action are cleared: the deck routes store an action tree as the client sent it,
            // unknown members included, and a hotkey target's nested steps follow that same policy.
            body.ExtensionData = null;
            body.Target?.ExtensionData = null;
            body.Target?.Action?.ExtensionData = null;
            if (HotkeyService.Validate(body) is { } error)
            {
                return Fail(error.Code, error.Msg, 400);
            }
            if (RemoteAssistRequest.IsRepMarked(ctx)
                && DeckActionPolicy.IntroducesOsTouching(body, store.Load().Hotkeys.Bindings.Find(b => b.Id == id)))
            {
                return RemoteAssistRequest.RefuseOsAction();
            }
            if (!await hotkeys.UpsertAsync(body).ConfigureAwait(false))
            {
                return Fail(HotkeyErrorCodes.TooMany, "too many hotkeys", 409);
            }
            return Results.Json(hotkeys.BuildResponse(), AppJsonContext.Default.HotkeysResponse);
        });

        app.MapDelete("/hotkeys/{id}", async (string id, HotkeyService hotkeys) =>
        {
            if (!await hotkeys.DeleteAsync(id).ConfigureAwait(false))
            {
                return Fail(HotkeyErrorCodes.NotFound, "hotkey not found", 404);
            }
            return Results.Json(hotkeys.BuildResponse(), AppJsonContext.Default.HotkeysResponse);
        });

        app.MapPost("/hotkeys/reset-defaults", async (HotkeyService hotkeys) =>
        {
            await hotkeys.ResetDefaultsAsync().ConfigureAwait(false);
            return Results.Json(hotkeys.BuildResponse(), AppJsonContext.Default.HotkeysResponse);
        });

        app.MapPost("/hotkeys/suspend", async (HotkeySuspendBody body, HotkeyService hotkeys) =>
        {
            await hotkeys.SetSuspendedAsync(body.Suspended).ConfigureAwait(false);
            return Results.Json(hotkeys.BuildResponse(), AppJsonContext.Default.HotkeysResponse);
        });
    }

    private static IResult Fail(string code, string message, int status)
        => Results.Json(new HotkeyErrorResponse { Msg = message, Code = code }, AppJsonContext.Default.HotkeyErrorResponse, statusCode: status);
}
