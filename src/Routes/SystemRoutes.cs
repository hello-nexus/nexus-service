using System.Linq;
using Nexus.Service.Activity;
using Nexus.Service.Auth;
using Nexus.Service.Cloud;
using Nexus.Service.Devices;
using Nexus.Service.Fps;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models;
using Nexus.Service.Models.Activity;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Monitoring;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;
using Nexus.Service.Sockets;
using Microsoft.AspNetCore.Mvc;

namespace Nexus.Service.Routes;

public static class SystemRoutes
{
    private const long MaxPreviewBytes = 2L * 1024 * 1024;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static bool HasPngSignature(byte[] bytes) => bytes.AsSpan().StartsWith(PngSignature);

    public static void MapSystemEndpoints(this WebApplication app)
    {
        // No REST sensor endpoints - all hardware sensor / model data is
        // delivered via the `/monitoring` topic over the multiplex WebSocket.
        // RAM capacity ships as `theoreticalMaximum` on the Memory Used sensor.

        // Compact, shareable rig identity for the Devices → System Specs tab.
        // Cached for the lifetime of the service (hardware specs don't change
        // at runtime); `SystemSpecsPrewarmService` populates the cache off
        // the boot critical path so the first request is in-memory.
        // Async so the first post-boot request waits for LHM's background open
        // to finish (~1-3 s) and returns fully-populated CPU/motherboard/GPU
        // names. Subsequent calls hit the cache and return in microseconds.
        app.MapGet("/system/specs", async (SystemSpecsCollector collector, HttpContext ctx) =>
        {
            var specs = await collector.GetAsync(ctx.RequestAborted).ConfigureAwait(false);
            if (!SupportSessionContext.TryGetPrincipal(ctx, out _))
                return specs;

            return new SystemSpecsResponse
            {
                PcName = "<pc>",
                OsBuild = specs.OsBuild,
                Processor = specs.Processor,
                Motherboard = specs.Motherboard,
                Memory = specs.Memory,
                Storage = specs.Storage,
                GraphicsCard = specs.GraphicsCard,
                PrimaryGpu = specs.PrimaryGpu,
                Monitor = specs.Monitor,
                SoundCard = specs.SoundCard,
                NetworkCard = specs.NetworkCard,
                HardwareIds = specs.HardwareIds,
            };
        }).AllowPanel().SupportView();

        // Installed font families of this PC for the panel font picker. Family names only, so panel sessions may read it.
        // Empty on failure or an unsupported OS. ?peek=true never enumerates and reports whether a
        // client has loaded the list since the service started.
        app.MapGet("/system/fonts", (bool? peek) =>
        {
            var catalog = Nexus.Service.Fonts.SystemFontCatalog.Shared;
            SystemFontsResponse response;
            if (peek == true)
            {
                var (cachedFamilies, loaded) = catalog.Peek();
                response = new SystemFontsResponse { Families = cachedFamilies, Loaded = loaded };
            }
            else
            {
                var loadedFamilies = catalog.Load();
                response = new SystemFontsResponse { Families = loadedFamilies, Loaded = catalog.Peek().Loaded };
            }
            return Results.Json(response, AppJsonContext.Default.SystemFontsResponse);
        }).AllowPanel().SupportView();

        // Detected coolers, fans and controllers from the hubs' cached state, for the Build page's
        // My Systems list. Desktop-token only; no device I/O.
        app.MapGet("/system/devices", (DeviceInventoryService inventory) =>
            Results.Json(inventory.Build(), AppJsonContext.Default.SystemDevicesResponse)).SupportView();

        // This machine's PC case (catalog part id), picked in the Build page's
        // My Systems frame. Desktop-token only: the pick is machine config.
        app.MapGet("/system/case", async (SystemCaseService cases, CancellationToken ct) =>
        {
            var (caseId, auto) = await cases.GetWithOriginAsync(ct).ConfigureAwait(false);
            return new SystemCaseResponse { CaseId = caseId, Auto = auto };
        }).SupportView();

        app.MapPut("/system/case", async (SetSystemCaseBody body, SystemCaseService cases, CancellationToken ct) =>
        {
            if (!SystemCaseService.IsValidCaseId(body.CaseId))
            {
                return Results.BadRequest(ApiResponse.Fail("caseId must be null or 1-64 characters of letters, digits, '.', '_', ':' or '-'."));
            }
            var saved = await cases.SetAsync(body.CaseId, ct).ConfigureAwait(false);
            return Results.Ok(new SystemCaseResponse { CaseId = saved });
        }).SupportChange();

        // Rendered image of this PC for the dashboard Build widget. Desktop-token only. The GET answers
        // only while the stored image was rendered for the current case (or for no case, while none is set), so a case changed elsewhere
        // drops the widget back to its placeholder.
        app.MapPut("/system/preview", async (HttpRequest req, string? caseId, SystemPreviewStore previews, CancellationToken ct) =>
        {
            // An absent caseId is a PC with no case chosen; a present one must be valid.
            if (caseId is not null && (caseId.Length == 0 || !SystemCaseService.IsValidCaseId(caseId)))
            {
                return Results.BadRequest(ApiResponse.Fail("caseId must be 1-64 characters of letters, digits, '.', '_', ':' or '-'."));
            }
            if (req.ContentLength is long declared && declared > MaxPreviewBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            var (bytes, tooLarge) = await CloudRoutes.ReadBoundedAsync(req.Body, MaxPreviewBytes, ct).ConfigureAwait(false);
            if (tooLarge)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            if (bytes is null || !HasPngSignature(bytes))
            {
                return Results.BadRequest(ApiResponse.Fail("Body must be a PNG image."));
            }
            if (!previews.Save(caseId, bytes))
            {
                return Results.Json(ApiResponse.Fail("The preview could not be saved."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status500InternalServerError);
            }
            return Results.NoContent();
        }).SupportNever();

        app.MapGet("/system/preview", async (HttpRequest req, HttpResponse res, SystemPreviewStore previews, SystemCaseService cases, CancellationToken ct) =>
        {
            var current = await cases.GetAsync(ct).ConfigureAwait(false);
            if (previews.TryGet(current) is not { } preview)
            {
                return Results.NotFound();
            }
            var etag = "\"" + preview.Sha256 + "\"";
            res.Headers.CacheControl = "no-cache";
            res.Headers.ETag = etag;
            if (req.Headers.IfNoneMatch.ToString() is { Length: > 0 } inm
                && inm.Split(',').Any(t => t.Trim() == etag || t.Trim() == "*"))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }
            return Results.Bytes(preview.Bytes, "image/png");
        }).SupportView();

        // Whether this machine is listed among the account's Systems. Turning it off removes it from the account.
        app.MapGet("/system/report", (CloudAccountService accounts, IConfigStore store) =>
            new SystemReportResponse { InstallId = accounts.ResolveStableInstallId(), Report = store.Load().ReportSystem }).SupportNever();

        app.MapPut("/system/report", async (SetSystemReportBody body, CloudDeviceReporter reporter, CloudAccountService accounts, IConfigStore store) =>
        {
            if (!await reporter.SetReportingAsync(body.Report).ConfigureAwait(false))
            {
                return Results.Json(ApiResponse.Fail("The account could not be updated."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status502BadGateway);
            }
            return Results.Ok(new SystemReportResponse { InstallId = accounts.ResolveStableInstallId(), Report = store.Load().ReportSystem });
        }).SupportNever();

        // OS accent for the web's "system" accent source. Windows/macOS push it
        // from their native shell; Linux has no shell (the dashboard is a
        // browser) so the service reads the XDG portal and serves it here.
        app.MapGet("/system/accent", (ISystemAccentProvider accent) =>
            new SystemAccentResponse { Accent = accent.GetAccentHex() ?? "" }).AllowPanel().SupportView();

        // Boot id for the web UI once-per-boot greeting check. Derived from OS
        // uptime (Environment.TickCount64), not process start, so it survives a
        // service restart within the same boot. Quantized so tick jitter does not
        // shift it; still wall-clock-derived, so a clock step mid-boot can change
        // it (at worst a repeat greeting).
        app.MapGet("/system/boot", () =>
        {
            var bootTime = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            var quantizedSeconds = (bootTime.ToUnixTimeSeconds() / 60) * 60;
            return new SystemBootResponse { BootId = quantizedSeconds.ToString() };
        }).AllowPanel().SupportView();

        // Volume (default render endpoint)
        app.MapGet("/system/volume", (IVolumeProvider v) => v.GetState()).AllowPanel().SupportNever();
        app.MapPost("/system/volume", (SetVolumeBody body, IVolumeProvider v, MultiplexHub hub) =>
        {
            v.SetVolume(body.Volume);
            PanelTopics.BroadcastVolume(hub);
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();
        app.MapPost("/system/volume/mute", (SetMutedBody body, IVolumeProvider v, MultiplexHub hub) =>
        {
            v.SetMuted(body.Muted);
            PanelTopics.BroadcastVolume(hub);
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();

        // Default capture endpoint, same state shape as /system/volume.
        app.MapGet("/system/mic", (IVolumeProvider v) => v.GetCaptureState()).AllowPanel().SupportNever();
        app.MapPost("/system/mic", (SetVolumeBody body, IVolumeProvider v) =>
        {
            v.SetCaptureVolume(body.Volume);
            return v.GetCaptureState();
        }).AllowPanel().SupportNever();
        app.MapPost("/system/mic/mute", (SetMutedBody body, IVolumeProvider v) =>
        {
            v.SetCaptureMuted(body.Muted);
            return v.GetCaptureState();
        }).AllowPanel().SupportNever();

        app.MapGet("/system/radios", (Nexus.Service.Platform.Radios.IRadioProvider radios, CancellationToken ct) =>
            radios.GetStateAsync(ct)).AllowPanel().SupportNever();
        app.MapPost("/system/radios", async (Nexus.Service.Models.Radios.SetRadioBody body,
            Nexus.Service.Platform.Radios.IRadioProvider radios, CancellationToken ct) =>
        {
            if (!Nexus.Service.Models.Radios.RadioKinds.IsKnown(body.Kind))
            {
                return Results.Json(ApiResponse.Fail("unknown radio kind"), AppJsonContext.Default.ApiResponse);
            }
            if (!await radios.SetAsync(body.Kind, body.On, ct).ConfigureAwait(false))
            {
                return Results.Json(ApiResponse.Fail("radio unavailable"), AppJsonContext.Default.ApiResponse);
            }
            return Results.Json(await radios.GetStateAsync(ct).ConfigureAwait(false), AppJsonContext.Default.RadiosState);
        }).AllowPanel().SupportNever();

        // Volume target: the media widget's per-widget auto/app/output slider mode.
        app.MapGet("/system/volume/target", (string? mode, string? source, string? deviceId, VolumeTargetResolver resolver) =>
            resolver.Resolve(mode ?? "", source ?? "", deviceId ?? "")).AllowPanel().SupportNever();

        app.MapPost("/system/volume/target", (SetVolumeTargetBody body, IVolumeProvider v, Nexus.Service.Audio.AudioMixerService mixer, MultiplexHub hub) =>
        {
            if (string.Equals(body.Kind, "app", StringComparison.OrdinalIgnoreCase))
            {
                mixer.SetVolume(body.Id, body.Volume, body.Commit ?? true, "volume-target");
            }
            else
            {
                v.SetVolume(body.Id, body.Volume);
                PanelTopics.BroadcastVolume(hub);
            }
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();

        app.MapPost("/system/volume/target/mute", (SetVolumeTargetMuteBody body, IVolumeProvider v, Nexus.Service.Audio.AudioMixerService mixer, MultiplexHub hub) =>
        {
            if (string.Equals(body.Kind, "app", StringComparison.OrdinalIgnoreCase))
            {
                mixer.SetMuted(body.Id, body.Muted, "volume-target");
            }
            else
            {
                v.SetMuted(body.Id, body.Muted);
                PanelTopics.BroadcastVolume(hub);
            }
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();

        // ── Keyboard / text injection (deck hotkey + type-text actions) ──
        // Desktop-token only: a free-form virtual keyboard into the console
        // session is code execution as the user. A paired panel triggers the
        // hotkey / text actions saved in its deck layout through
        // POST /panel/deck/dispatch instead (PanelDeckRoutes), which executes
        // the stored action server-side and never takes keys or text from the
        // panel request.
        app.MapPost("/system/input/keys", (SendKeysBody body, HttpContext ctx, Nexus.Service.Actions.SystemActions actions) =>
            actions.SendKeysAsync(body, PathAuthMiddleware.GetDesktopCaller(ctx))).SupportNever();

        app.MapPost("/system/input/text", (SendTextBody body, HttpContext ctx, Nexus.Service.Actions.SystemActions actions) =>
            actions.SendTextAsync(body.Text ?? "", PathAuthMiddleware.GetDesktopCaller(ctx))).SupportNever();

        // ── Open URL / file / folder / OS settings / task manager (deck launch actions) ──
        app.MapPost("/system/open-settings", (HttpContext ctx, Nexus.Service.Actions.SystemActions actions) =>
            actions.OpenSettingsAsync(PathAuthMiddleware.GetDesktopCaller(ctx))).AllowPanel().SupportNever();

        app.MapPost("/system/open-url", async (OpenUrlRequest body, HttpContext ctx, Nexus.Service.Actions.SystemActions actions,
            Nexus.Service.Widgets.AppRegistry apps, Nexus.Service.Telemetry.ITelemetry telemetry) =>
        {
            var result = await actions.OpenUrlAsync(body.Url ?? "", PathAuthMiddleware.GetDesktopCaller(ctx));
            // A failed open still counts: the host falls back to window.open.
            if (!string.IsNullOrEmpty(body.AppId)) Nexus.Service.Telemetry.AppLinkTelemetry.Capture(telemetry, apps, body.AppId, body.Url);
            return result;
        }).AllowPanel().SupportNever();

        // open-path opens any existing local file (or bare Windows command)
        // with its default handler in the user's session, so it is
        // desktop-token only (and relay-denied in RelayHttpAllowlist.cs). A
        // paired panel's deck "open file / folder" keys go through POST
        // /panel/deck/dispatch, which opens the path saved in the layout
        // rather than one named by the panel request.
        app.MapPost("/system/open-path", (OpenPathBody body, HttpContext ctx, Nexus.Service.Actions.SystemActions actions) =>
            actions.OpenPathAsync(body.Path ?? "", PathAuthMiddleware.GetDesktopCaller(ctx))).SupportNever();

        // Hands an http, https or steam URI to the user's session. Desktop-only
        // (no AllowPanel, denied on the relay): /system/open-url is panel-reachable
        // and stays http/https.
        app.MapPost("/system/launch-uri", (OpenUrlRequest body, HttpContext ctx, Nexus.Service.Actions.SystemActions actions) =>
            actions.LaunchUriAsync(body.Url ?? "", PathAuthMiddleware.GetDesktopCaller(ctx))).SupportNever();

        // Native OS file/folder picker for the deck action Browse button
        // (openFile/openFolder ActionFields). Desktop-tier only - no
        // AllowPanel, and deliberately absent from RelayHttpAllowlist.cs -
        // the dialog opens on the host's screen, so it must stay unreachable
        // from a paired panel session or a relayed remote connection.
        app.MapPost("/system/pick-path", async (PickPathBody body, IFileDialogPicker picker, HttpContext ctx) =>
        {
            var mode = body.Folder ? FileDialogPickMode.Folder : FileDialogPickMode.AnyFileSingle;
            var result = await picker.PickAsync(mode, ctx.RequestAborted, PathAuthMiddleware.GetDesktopCaller(ctx));
            var path = result.Cancelled || result.Error || result.Paths.Count == 0 ? null : result.Paths[0];
            return Results.Ok(new PickPathResponse { Path = path });
        }).SupportNever();

        app.MapPost("/system/open-task-manager", (HttpContext ctx, Nexus.Service.Actions.SystemActions actions) =>
            actions.OpenTaskManager(PathAuthMiddleware.GetDesktopCaller(ctx)) ? ApiResponse.Ok() : ApiResponse.Fail("failed to open task manager")).AllowPanel().SupportNever();

        // Host-side OS capture UI for the deck Screenshot / Screen Record keys
        // on a widget; a physical deck runs the same call from its own handler.
        app.MapPost("/system/screen-capture", async (bool? record, Nexus.Service.Actions.SystemActions actions) =>
            await actions.OpenScreenCaptureAsync(record == true))
            .AllowPanel()
            .RequirePhonePermission(PhoneSessionPermission.ScreenCapture).SupportNever();

        // ── Power / session. All five are panel-reachable: the deck widget's
        // power keys run on a paired panel session (enabled by default; can be
        // restricted per device on the PC). ──
        app.MapPost("/system/power/lock", (Nexus.Service.Actions.SystemActions actions) => actions.Lock() ? ApiResponse.Ok() : ApiResponse.Fail("lock failed"))
            .AllowPanel()
            .RequirePhonePermission(PhoneSessionPermission.Power).SupportNever();
        app.MapPost("/system/power/sleep", (Nexus.Service.Actions.SystemActions actions) => actions.Sleep() ? ApiResponse.Ok() : ApiResponse.Fail("sleep failed"))
            .AllowPanel()
            .RequirePhonePermission(PhoneSessionPermission.Power).SupportNever();
        app.MapPost("/system/power/shutdown", (Nexus.Service.Actions.SystemActions actions) => actions.Shutdown() ? ApiResponse.Ok() : ApiResponse.Fail("shutdown failed"))
            .AllowPanel()
            .RequirePhonePermission(PhoneSessionPermission.Power).SupportNever();
        app.MapPost("/system/power/restart", (Nexus.Service.Actions.SystemActions actions) => actions.Restart() ? ApiResponse.Ok() : ApiResponse.Fail("restart failed"))
            .AllowPanel()
            .RequirePhonePermission(PhoneSessionPermission.Power).SupportNever();
        app.MapPost("/system/power/logout", (Nexus.Service.Actions.SystemActions actions) => actions.Logout() ? ApiResponse.Ok() : ApiResponse.Fail("logout failed"))
            .AllowPanel()
            .RequirePhonePermission(PhoneSessionPermission.Power).SupportNever();

        // ── Audio device enumeration + default switching ──
        app.MapGet("/system/audio/devices", (Nexus.Service.Audio.AudioMixerService mixer) => mixer.ListDevices()).AllowPanel().SupportNever();
        // The order applies at once; the bump re-reads the list on every open mixer.
        app.MapPost("/system/audio/order", (SetAudioDeviceOrderBody body, Nexus.Service.Audio.AudioMixerService mixer) =>
            mixer.SetOrder(body.Direction ?? "", body.Ids) is { Length: > 0 } error ? ApiResponse.Fail(error) : ApiResponse.Ok()).AllowPanel().SupportNever();
        // The bump is what tells other open mixers to re-read the endpoints; the
        // caller's own view updates off its POST resolving.
        app.MapPost("/system/audio/default-output", (SetAudioDefaultBody body,
            Nexus.Service.Actions.SystemActions actions, Nexus.Service.Audio.AudioMixerService mixer) =>
        {
            if (!actions.SetDefaultOutput(body.DeviceId)) return ApiResponse.Fail("failed to set output device");
            mixer.NotifyEndpointsChanged();
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();
        app.MapPost("/system/audio/default-input", (SetAudioDefaultBody body,
            Nexus.Service.Actions.SystemActions actions, Nexus.Service.Audio.AudioMixerService mixer) =>
        {
            if (!actions.SetDefaultInput(body.DeviceId)) return ApiResponse.Fail("failed to set input device");
            mixer.NotifyEndpointsChanged();
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();
        // Spatial sound (Windows Sonic / Dolby Atmos / DTS:X) on one output; an
        // empty formatId turns it off. The provider reads the switch back from
        // audiosrv before reporting success.
        app.MapPost("/system/audio/spatial", (SetAudioSpatialBody body,
            IAudioDeviceProvider a, Nexus.Service.Audio.AudioMixerService mixer) =>
        {
            if (!a.SetSpatial(body.DeviceId ?? "", body.FormatId ?? "")) return ApiResponse.Fail("failed to set spatial sound");
            mixer.NotifyEndpointsChanged();
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();

        // Desktop-token only: the path is caller-named. A panel's playAudio deck
        // key plays the layout's saved path through POST /panel/deck/dispatch,
        // and the physical deck goes through DeckActionExecutor directly.
        app.MapPost("/system/audio/play", (PlayAudioBody body, Nexus.Service.Audio.AudioFilePlayer player) =>
        {
            player.Play(body.Path, body.Volume);
            return ApiResponse.Ok();
        }).SupportNever();

        app.MapGet("/system/soundpad/sounds", async (Nexus.Service.Soundpad.SoundpadService soundpad, CancellationToken ct) =>
            await soundpad.ListAsync(ct).ConfigureAwait(false)).AllowPanel().SupportNever();

        app.MapPost("/system/soundpad/play", async (Nexus.Service.Soundpad.SoundpadPlayBody body, Nexus.Service.Soundpad.SoundpadService soundpad, CancellationToken ct) =>
        {
            var result = await soundpad.PlayAsync(body.Index, body.Path, ct).ConfigureAwait(false);
            return result == "ok" ? ApiResponse.Ok() : ApiResponse.Fail(result);
        }).AllowPanel().SupportNever();

        app.MapPost("/system/soundpad/stop", async (Nexus.Service.Soundpad.SoundpadService soundpad, CancellationToken ct) =>
        {
            var result = await soundpad.StopAsync(ct).ConfigureAwait(false);
            return result == "ok" ? ApiResponse.Ok() : ApiResponse.Fail(result);
        }).AllowPanel().SupportNever();

        // ── Per-app volume mixer ──
        // Strips are pushed on the audio/mixer topic while a mixer is open; these
        // cover the first paint and every write.
        app.MapGet("/system/audio/mixer", (Nexus.Service.Audio.AudioMixerService mixer) =>
            mixer.GetState()).AllowPanel().SupportNever();

        app.MapPost("/system/audio/mixer/volume", (SetSessionVolumeBody body, Nexus.Service.Audio.AudioMixerService mixer) =>
        {
            mixer.SetVolume(body.Id, body.Volume, body.Commit ?? true, "mixer");
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();

        app.MapPost("/system/audio/mixer/mute", (SetSessionMutedBody body, Nexus.Service.Audio.AudioMixerService mixer) =>
        {
            mixer.SetMuted(body.Id, body.Muted, "mixer");
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();

        app.MapPost("/system/audio/mixer/sticky", (AudioMixerStickyBody body, Nexus.Service.Audio.AudioMixerService mixer) =>
        {
            mixer.SetSticky(body.Enabled);
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();

        app.MapPost("/system/audio/mixer/levels/clear", (Nexus.Service.Audio.AudioMixerService mixer) =>
        {
            mixer.ClearLevels();
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();

        app.MapPost("/system/audio/mixer/presets", (SaveAudioMixerPresetBody body, Nexus.Service.Audio.AudioMixerService mixer) =>
        {
            var result = mixer.SavePreset(body);
            return result.Preset is null
                ? Results.BadRequest(ApiResponse.Fail(result.Error))
                : Results.Ok(result.Preset);
        }).AllowPanel().SupportNever();

        app.MapPost("/system/audio/mixer/presets/rename", (RenameAudioMixerPresetBody body, Nexus.Service.Audio.AudioMixerService mixer) =>
        {
            var error = mixer.RenamePreset(body.Id, body.Name);
            return error.Length == 0 ? Results.Ok(ApiResponse.Ok()) : Results.BadRequest(ApiResponse.Fail(error));
        }).AllowPanel().SupportNever();

        app.MapPost("/system/audio/mixer/presets/delete", (AudioMixerPresetIdBody body, Nexus.Service.Audio.AudioMixerService mixer) =>
            mixer.DeletePreset(body.Id) ? ApiResponse.Ok() : ApiResponse.Fail("no such preset")).AllowPanel().SupportNever();

        app.MapPost("/system/audio/mixer/presets/apply", (AudioMixerPresetIdBody body, Nexus.Service.Audio.AudioMixerService mixer) =>
            mixer.ApplyPreset(body.Id) ? ApiResponse.Ok() : ApiResponse.Fail("no such preset")).AllowPanel().SupportNever();
    }
}
