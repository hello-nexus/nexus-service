using Nexus.Service.Auth;
using Nexus.Service.Models.Clipboard;
using Nexus.Service.Platform.Clipboard.History;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>
/// Clipboard history for the built-in Clipboard widget. In-memory only; the
/// widget lists items, taps one to re-copy it, and can remove, clear or pause.
/// Desktop dashboard only: loopback plus the desktop token. No AllowPanel, so a
/// paired phone session gets 403; LocalhostOnly, so any LAN caller gets 404.
/// </summary>
public static class ClipboardHistoryRoutes
{
    public static void MapClipboardHistoryEndpoints(this WebApplication app)
    {
        app.MapGet("/clipboard/history", async (IClipboardHistory history) =>
            Results.Json(await history.GetAsync(), AppJsonContext.Default.ClipboardHistoryPayload)).LocalhostOnly();

        app.MapGet("/clipboard/history/{id}/thumbnail", async (string id, IClipboardHistory history) =>
        {
            var png = await history.GetThumbnailAsync(id);
            return png is null ? Results.NotFound() : Results.File(png, "image/png");
        }).LocalhostOnly();

        app.MapPost("/clipboard/history/{id}/copy", async (string id, IClipboardHistory history)
            => ToResult(await history.CopyAsync(id))).LocalhostOnly();

        app.MapDelete("/clipboard/history/{id}", async (string id, IClipboardHistory history)
            => ToResult(await history.RemoveAsync(id))).LocalhostOnly();

        app.MapDelete("/clipboard/history", async (IClipboardHistory history)
            => ToResult(await history.ClearAsync())).LocalhostOnly();

        app.MapPut("/clipboard/history/paused", async (ClipboardPausedBody body, IClipboardHistory history)
            => ToResult(await history.SetPausedAsync(body.Paused))).LocalhostOnly();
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
