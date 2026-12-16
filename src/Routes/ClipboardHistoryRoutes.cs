using Nexus.Service.Auth;
using Nexus.Service.Models.Clipboard;
using Nexus.Service.Platform.Clipboard.History;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>
/// Clipboard history for the built-in Clipboard widget. In-memory only; the
/// widget lists items, taps one to re-copy it, and can remove, clear or pause.
/// Same panel access as the /transfer routes (LAN panel sessions, not relayed).
/// </summary>
public static class ClipboardHistoryRoutes
{
    public static void MapClipboardHistoryEndpoints(this WebApplication app)
    {
        app.MapGet("/clipboard/history", async (IClipboardHistory history) =>
            Results.Json(await history.GetAsync(), AppJsonContext.Default.ClipboardHistoryPayload)).AllowPanel();

        app.MapGet("/clipboard/history/{id}/thumbnail", async (string id, IClipboardHistory history) =>
        {
            var png = await history.GetThumbnailAsync(id);
            return png is null ? Results.NotFound() : Results.File(png, "image/png");
        }).AllowPanel();

        app.MapPost("/clipboard/history/{id}/copy", async (string id, IClipboardHistory history)
            => ToResult(await history.CopyAsync(id))).AllowPanel();

        app.MapDelete("/clipboard/history/{id}", async (string id, IClipboardHistory history)
            => ToResult(await history.RemoveAsync(id))).AllowPanel();

        app.MapDelete("/clipboard/history", async (IClipboardHistory history)
            => ToResult(await history.ClearAsync())).AllowPanel();

        app.MapPut("/clipboard/history/paused", async (ClipboardPausedBody body, IClipboardHistory history)
            => ToResult(await history.SetPausedAsync(body.Paused))).AllowPanel();
    }

    /// <summary>The updated payload on success, else <c>{ error, msg }</c> with the outcome's status.</summary>
    internal static IResult ToResult(ClipboardHistoryOutcome outcome)
        => outcome.Ok
            ? Results.Json(outcome.Payload, AppJsonContext.Default.ClipboardHistoryPayload)
            : Results.Json(
                new ClipboardHistoryError { Error = outcome.Error ?? "", Msg = outcome.Msg ?? "" },
                AppJsonContext.Default.ClipboardHistoryError,
                statusCode: outcome.Status);
}
