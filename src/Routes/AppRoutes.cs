using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
#if DEV_TOOLS
using Microsoft.Extensions.DependencyInjection;
#endif
using Nexus.Service.Auth;
using Nexus.Service.Models;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;

namespace Nexus.Service.Routes;

/// <summary>
/// Widget marketplace endpoints. The runtime is declarative now (the host
/// renders the widget from its manifest's view tree) so there is no
/// per-widget iframe origin and no bundled HTML/JS to serve as a page.
/// What this exposes:
///
/// <list type="bullet">
/// <item><c>GET /apps-api/installed</c> - everything the registry sees.</item>
/// <item><c>GET /apps-api/installed/{id}</c> - one widget, including manifest view tree.</item>
/// <item><c>GET /apps-api/installed/{id}/asset/{**path}</c> - static assets
///   (icons, SVGs, and encrypted <c>.nxpack</c> asset containers with their
///   <c>.key</c> dev sidecar) under the widget bundle. Restricted to image
///   extensions (PNG/JPG/WEBP/GIF/ICO/SVG) plus nxpack/key; no manifest-tree
///   binding enforced.</item>
/// <item><c>GET / PATCH /apps-api/installed/{id}/settings</c> - per-widget user settings.</item>
/// <item><c>GET /apps-api/code/{sessionId}/worker.js</c> + sibling module
///   files - the Tier 2 worker source, served behind a per-spawn session
///   token rather than a Bearer-authed installed-route. Only widgets that
///   declared <c>code: worker</c> can mint a session.</item>
/// </list>
///
/// Install, uninstall, available list, and fetch-proxy endpoints are
/// registered below alongside the asset / settings routes.
/// </summary>
public static class AppRoutes
{
    /// <summary>True when the caller is a phone session and the action is desktop only: the dispatch gate's tier rule.</summary>
    internal static bool RefusesPhone(AppActionRegistry actions, string action, HttpContext ctx)
        => actions.TierOf(action) == AppActionTier.DesktopOnly && AuthRequestPolicy.IsPhoneCaller(ctx);

    /// <summary>
    /// The args a handler receives: the body's own, then <c>__appId</c> after them so an app cannot claim another's. It lets
    /// self-referential actions (e.g. app.*) find their own manifest block without a second argument channel; AppIds.IsValid
    /// has already verified the id contains only [a-z0-9.-], so wrapping it in quotes is valid JSON without escaping.
    /// </summary>
    internal static Dictionary<string, System.Text.Json.JsonElement> EnrichArgs(
        Dictionary<string, System.Text.Json.JsonElement>? bodyArgs, string appId)
    {
        var enriched = new Dictionary<string, System.Text.Json.JsonElement>(
            bodyArgs ?? new Dictionary<string, System.Text.Json.JsonElement>(), StringComparer.Ordinal);
        using var appIdDoc = System.Text.Json.JsonDocument.Parse($"\"{appId}\"");
        enriched["__appId"] = appIdDoc.RootElement.Clone();
        return enriched;
    }

    public const string ApiPrefix = "/apps-api/";

    /// <summary>How many key presses or typed texts one app may run per window on a standing grant.</summary>
    internal const int GrantedInputPerWindow = 10;

    internal static readonly TimeSpan GrantedInputWindow = TimeSpan.FromSeconds(10);

    private static readonly Nexus.Service.Widgets.AppActions.OpenUrlActions.LaunchLimiter GrantedInputLimiter = new(GrantedInputPerWindow, GrantedInputWindow);

    /// <summary>The refusal for an action that acts on the user's machine and arrived without the user's confirmation of that call.</summary>
    internal const string ConfirmationRequired = "this action needs the user's confirmation";

    /// <summary>
    /// The gates a confirmation passes before anything is asked or issued, worded as dispatch words them: installed, approved by
    /// the user, in the manifest allowlist, approved for a Wingman widget, and arguments the handler would accept.
    /// </summary>
    private static (string Error, int Status)? ConfirmRefusal(AppConfirmRequest body, AppRegistry registry, AppActionRegistry actions,
        Nexus.Service.Widgets.Wingman.WingmanWidgetApprovals approvals, AppSideLoadConsent consent, out AppEntry? entry)
    {
        entry = null;
        if (!AppIds.IsValid(body.AppId) || !registry.TryGet(body.AppId, out entry))
        {
            return ("widget not installed", 404);
        }
        if (consent.IsPending(entry))
        {
            return (ConsentRequired, 403);
        }
        if (!actions.TryGet(body.Action, out _))
        {
            return ($"action '{body.Action}' is not registered", 404);
        }
        if (!actions.RequiresConfirmation(body.Action))
        {
            return ($"action '{body.Action}' does not need confirmation", 400);
        }
        // One gate, worded as dispatch words it: in the manifest and, for a Wingman widget, inside the action ceiling.
        if (!approvals.IsActionAllowed(entry, body.Action))
        {
            return ($"action '{body.Action}' not in manifest allowlist", 403);
        }
        if (Nexus.Service.Widgets.AppActions.SystemControlActions.Precheck(body.Action, body.Args) is { } invalid)
        {
            return (invalid, 400);
        }
        return null;
    }

    private static IResult PreviewResult()
    {
        using var preview = System.Text.Json.JsonDocument.Parse("{\"preview\":true}");
        return Results.Json(new AppDispatchResponse { Ok = true, Result = preview.RootElement.Clone() }, AppJsonContext.Default.AppDispatchResponse);
    }

    private static readonly HashSet<string> AllowedAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".ico",
        ".svg", ".nxpack", ".key",
    };

    // Tier 2 widget worker source files. Restricted to JS modules and JSON
    // sidecar data; CSS/HTML/anything-else isn't useful inside a worker and
    // would widen the exfil surface.
    private static readonly HashSet<string> AllowedCodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".mjs", ".json",
    };

    public static void MapAppEndpoints(this WebApplication app)
    {
#if DEV_TOOLS
        app.MapAppTelemetryEndpoints();
#endif
        app.MapGet("/apps-api/installed", (AppRegistry registry, OemInfo oemInfo, IConfigStore store, AppSideLoadConsent consent, AppSourceMigration migration,
                   Nexus.Service.Widgets.Wingman.WingmanWidgetApprovals approvals) =>
        {
            var response = new AppInstalledListingResponse();
            response.Moved.AddRange(migration.Status().Moved);
            var autoInstalled = store.Load().AutoInstalledApps;
            foreach (var entry in registry.All())
            {
                if (IsOemHidden(entry, oemInfo)) continue;
                response.Apps.Add(BuildListing(entry, oemInfo, autoInstalled, consent, approvals));
            }
            foreach (var off in registry.Off())
            {
                response.Off.Add(ToOffListing(off));
            }
            foreach (var refused in registry.Refused())
            {
                response.Refused.Add(ToOffListing(refused));
            }
            return Results.Json(response, AppJsonContext.Default.AppInstalledListingResponse);
        }).AllowPanel();

        app.MapGet("/apps-api/installed/{id}", (string id, AppRegistry registry, OemInfo oemInfo, IConfigStore store, AppSideLoadConsent consent,
             Nexus.Service.Widgets.Wingman.WingmanWidgetApprovals approvals) =>
        {
            if (!AppIds.IsValid(id)) return Results.NotFound();
            if (!registry.TryGet(id, out var entry)) return Results.NotFound();
            if (IsOemHidden(entry, oemInfo)) return Results.NotFound();
            return Results.Json(BuildListing(entry, oemInfo, store.Load().AutoInstalledApps, consent, approvals), AppJsonContext.Default.AppInstalledListing);
        }).AllowPanel();

        app.MapGet("/apps-api/instance/{instanceId}/settings",
            (string instanceId, string? appId, WidgetSettingsService settings) =>
        {
            // Instance ids are GUIDs assigned at widget-placement time, so we
            // don't apply the marketplace-id charset whitelist. The service
            // returns an empty doc when the id doesn't resolve to a known
            // placement - the SPA renders that as "no settings".
            return Results.Json(settings.Get(instanceId, appId), AppJsonContext.Default.WidgetSettingsDocument);
        }).AllowPanel();

        // The widget host posts this when an app widget mounts and hourly while it stays mounted; the settings
        // editor does not, so editing a widget is not counted as use. The per-day dedupe lives in the tracker.
        app.MapPost("/apps-api/instance/{instanceId}/used",
            (string instanceId, WidgetSettingsService settings, Nexus.Service.Telemetry.AppUsageTracker usage) =>
        {
            if (settings.TryGetApp(instanceId, out var appId, out var appVersion))
                usage.Note(appId, appVersion);
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        }).AllowPanel();

        app.MapPatch("/apps-api/instance/{instanceId}/settings",
            (string instanceId, WidgetSettingsPatch body, WidgetSettingsService settings) =>
        {
            var updated = settings.Apply(instanceId, body);
            return Results.Json(updated, AppJsonContext.Default.WidgetSettingsDocument);
        }).AllowPanel();

        app.MapGet("/apps-api/installed/{id}/asset/{**path}",
            (string id, string? path, HttpContext ctx, AppRegistry registry) =>
            ServeAsset(id, path, ctx, registry, requireImage: true)).AllowPanel();

        app.MapGet("/apps-api/available", (AppInstaller installer) =>
        {
            return Results.Json(installer.Catalogue(), AppJsonContext.Default.AppCatalogResponse);
        }).AllowPanel();

        app.MapPost("/apps-api/install", (AppInstallRequest body, AppInstaller installer, MultiplexHub hub) =>
        {
            var result = installer.Install(body.Id ?? "");
            if (result.Error is null) PanelTopics.BroadcastAppsChanged(hub);
            return Results.Json(result, AppJsonContext.Default.AppInstallResponse);
        }).AllowPanel();

        // Catalog passthrough. The dashboard is served under connect-src 'self',
        // so it cannot reach the cloud API itself; these hand back its JSON
        // verbatim rather than widening the CSP.
        app.MapGet("/apps-api/store/apps",
            async (Nexus.Service.Store.StoreCatalogProxy proxy, Nexus.Service.Store.HardwareAppCatalog hardware, HttpContext http, CancellationToken ct) =>
        {
            var body = await proxy.ListAsync(
                http.Request.Query["nexusVersion"], ParseTouch(http), http.Request.Query["locale"], ct);
            body = await Nexus.Service.Store.HardwareAnnotation.ApplyAsync(body, null, hardware);
#if DEV_TOOLS
            if (body is not null)
            {
                var installed = http.RequestServices.GetRequiredService<AppRegistry>().All();
                body = Nexus.Service.Store.LocalStoreListing.AppendLocal(body, installed, LocaleOf(http));
            }
#endif
            return body is null
                ? Results.Json(ApiResponse.Fail("catalog unavailable"), AppJsonContext.Default.ApiResponse, statusCode: 503)
                : Results.Content(body, "application/json");
        }).AllowPanel();

        app.MapGet("/apps-api/store/apps/{appId}",
            async (string appId, Nexus.Service.Store.StoreCatalogProxy proxy, Nexus.Service.Store.HardwareAppCatalog hardware, HttpContext http, CancellationToken ct) =>
        {
            var body = await proxy.DetailAsync(appId, http.Request.Query["nexusVersion"], ParseTouch(http), http.Request.Query["locale"], ct);
            body = await Nexus.Service.Store.HardwareAnnotation.ApplyAsync(body, appId, hardware);
#if DEV_TOOLS
            if (body is null
                && AppIds.IsValid(appId)
                && http.RequestServices.GetRequiredService<AppRegistry>().TryGet(appId, out var local)
                && Nexus.Service.Store.LocalStoreListing.Detail(local, LocaleOf(http)) is { } preview)
            {
                body = preview.ToJsonString();
            }
#endif
            return body is null
                ? Results.Json(ApiResponse.Fail("not found"), AppJsonContext.Default.ApiResponse, statusCode: 404)
                : Results.Content(body, "application/json");
        }).AllowPanel();

        // Media rides through the service because the dashboard's img-src is
        // 'self'; a cross-origin asset host renders as a broken image.
        app.MapGet("/apps-api/store/media/{**path}",
            async (string path, Nexus.Service.Store.StoreCatalogProxy proxy, HttpContext http, CancellationToken ct) =>
        {
            var media = await proxy.MediaAsync(path, ct);
            if (media is null)
            {
                return Results.NotFound();
            }
            http.Response.Headers.XContentTypeOptions = "nosniff";
            if (media.Value.contentType == "image/svg+xml")
            {
                ApplySvgDocumentGuards(http.Response);
            }
            return Results.Bytes(media.Value.bytes, media.Value.contentType);
        }).AllowPanel();

#if DEV_TOOLS
        // Serves store/ files of an installed app for the local listing preview.
        app.MapGet("/apps-api/store/local-media/{appId}/{**path}",
            (string appId, string? path, HttpContext http, AppRegistry registry) =>
        {
            if (!AppIds.IsValid(appId) || !registry.TryGet(appId, out var entry))
            {
                return Results.NotFound();
            }
            var media = Nexus.Service.Store.LocalStoreListing.ReadMedia(entry, path);
            if (media is null)
            {
                return Results.NotFound();
            }
            http.Response.Headers.XContentTypeOptions = "nosniff";
            if (media.Value.ContentType == "image/svg+xml")
            {
                ApplySvgDocumentGuards(http.Response);
            }
            return Results.Bytes(media.Value.Bytes, media.Value.ContentType);
        }).AllowPanel();
#endif

        // Install one version from the asset CDN. Distinct path from the
        // sideload route above: that one activates a bundled app, this one
        // downloads a versioned artifact.
        //
        // Getting an app needs a linked Nexus account, whose grant both
        // authorizes the download and records the purchase Manage purchases
        // lists; its hash supersedes whatever the page sent. The exception is
        // an app that ships with hardware attached to this machine, which
        // installs without an account (see HardwareAppCatalog).
        app.MapPost("/apps-api/store/install",
            async (StoreInstallRequest body, Nexus.Service.Store.StoreEntitlements entitlements,
                   Nexus.Service.Store.StoreInstaller installer,
                   Nexus.Service.Store.HardwareAppCatalog hardware,
                   Nexus.Service.Store.StoreCatalogProxy catalog,
                   AppRegistry registry, IConfigStore store, MultiplexHub hub, HttpContext http, CancellationToken ct) =>
        {
            var appId = body.AppId ?? "";
            // A first install of a hardware-bound app needs the hardware attached, account or not; an installed copy may update.
            var installed = registry.TryGet(appId, out var existing) && existing.Source == AppInstallPaths.Source.User;
            if (await hardware.RefusesFirstInstallAsync(appId, installed))
            {
                return Results.Json(new StoreInstallResponse
                {
                    AppId = appId,
                    Version = body.Version ?? "",
                    Ok = false,
                    Reason = "hardware_required",
                }, AppJsonContext.Default.StoreInstallResponse);
            }
            var auth = await entitlements.AuthorizeAsync(
                appId, body.Version ?? "", http.Request.Query["nexusVersion"], ct);
            if (!auth.Ok || auth.Grant is null)
            {
                // An app that ships with attached hardware needs no account, so
                // the manual Install button behaves the same as the automatic
                // path. Only a machine with no account at all is waived: a
                // refused token reads sign_in_required too, and the grant is
                // what records the purchase. Without it the catalog's hash and
                // signature stand, for the version the catalog names only; that
                // read is also the automatic path's launch-day gate.
                var hardwareWaiver = auth.Reason == "sign_in_required"
                    && !entitlements.HasLinkedAccount
                    && hardware.IsMatched(appId);
                var latest = hardwareWaiver
                    ? await Nexus.Service.Store.StoreRelease.LatestAsync(
                        catalog, appId, http.Request.Query["nexusVersion"].ToString(), ct)
                    : null;
                var waived = latest is not null && latest.Version == body.Version;
                if (waived)
                {
                    body.Sha256 = latest!.Sha256;
                    body.Signature = latest.Signature;
                    body.Size = latest.Size;
                }
                else
                {
                    return Results.Json(new StoreInstallResponse
                    {
                        AppId = appId,
                        Version = body.Version ?? "",
                        Ok = false,
                        // Signing in cannot fix a waiver the catalog refused.
                        Reason = hardwareWaiver ? "store_unavailable" : auth.Reason ?? "store_unavailable",
                    }, AppJsonContext.Default.StoreInstallResponse);
                }
            }
            else
            {
                body.Sha256 = auth.Grant.Sha256;
                body.Signature = auth.Grant.Signature;
                if (auth.Grant.Size > 0) body.Size = auth.Grant.Size;
            }
            var result = await installer.InstallAsync(body, ct);
            if (result.Ok && Nexus.Service.Store.HardwareAppCatalog.IsHardwareApp(appId))
            {
                store.Update(s =>
                {
                    // A deliberate reinstall clears the suppression an uninstall set.
                    s.UserRemovedApps.Remove(appId);
                    // Recorded so the hardware installer leaves this alone: it
                    // would otherwise place the widget and announce an install
                    // the user performed themselves.
                    if (!s.AutoInstalledApps.Contains(appId)) s.AutoInstalledApps.Add(appId);
                });
            }
            if (result.Ok) PanelTopics.BroadcastAppsChanged(hub);
            return Results.Json(result, AppJsonContext.Default.StoreInstallResponse);
        }).AllowPanel();

        // Manage purchases: cloud entitlements joined with what is on disk here.
        app.MapGet("/apps-api/store/library",
            async (Nexus.Service.Store.StoreEntitlements entitlements, CancellationToken ct) =>
        {
            var library = await entitlements.LibraryAsync(ct);
            return Results.Json(library, AppJsonContext.Default.StoreLibraryResponse);
        }).AllowPanel();

        app.MapPost("/apps-api/uninstall", (AppInstallRequest body, AppInstaller installer, IConfigStore store,
                                            AppRegistry registry, PanelDeviceRegistry panels, MultiplexHub hub) =>
        {
            var id = body.Id ?? "";
            var result = installer.Uninstall(id);
            // Removing an app the hardware auto-installer placed is a decision
            // it must not overturn on the next tick. Only those ids are
            // recorded: Uninstall reports success even when no user copy
            // existed, so tracking every id would grow without bound.
            if (result.Error is null && Nexus.Service.Store.HardwareAppCatalog.IsHardwareApp(id))
            {
                store.Update(s =>
                {
                    s.AutoInstalledApps.Remove(id);
                    if (!s.UserRemovedApps.Contains(id)) s.UserRemovedApps.Add(id);
                });
            }
            if (result.Error is null)
            {
                // Uninstall reports success when it removed no user copy, and a
                // bundled copy of the same id stays installed - so the registry,
                // not the response, says whether the placements are now dead.
                if (!registry.TryGet(id, out _))
                {
                    foreach (var deviceId in panels.RemoveWidgetType(WidgetSettingsService.AppTypePrefix + id))
                        PanelTopics.BroadcastPanelDevice(hub, deviceId);
                }
                PanelTopics.BroadcastAppsChanged(hub);
            }
            return Results.Json(result, AppJsonContext.Default.AppInstallResponse);
        }).AllowPanel();

        // Host-action dispatch. Widgets POST { widgetId, action, args };
        // the action is validated against the manifest's capabilities.dispatch
        // allowlist and then routed to the registered handler. Returns
        // the handler's result (action-specific JsonElement shape).
        app.MapPost("/apps-api/dispatch",
            async (AppDispatchRequest body, AppRegistry registry,
                   AppActionRegistry actions, AppDispatchRateLimiter limiter, AppActionConfirmations confirmations,
                   Nexus.Service.Widgets.Wingman.WingmanWidgetApprovals approvals,
                   AppSideLoadConsent consent, Nexus.Service.Panel.Streams.WidgetCaptureSignals captures, IServiceProvider services, HttpContext ctx) =>
        {
            // A render capture is not the user using the widget. Any tag, registered or not (a page can outlive its
            // capture), only runs the harmless reads; personal-data reads get sample data and the rest a preview.
            if (!string.IsNullOrEmpty(body.RenderCapture))
            {
                switch (captures.Gate(body.RenderCapture, body.Action, out var standIn))
                {
                    case Nexus.Service.Panel.Streams.WidgetDispatchGate.StandIn:
                        return Results.Json(new AppDispatchResponse { Ok = true, Result = standIn }, AppJsonContext.Default.AppDispatchResponse);
                    case Nexus.Service.Panel.Streams.WidgetDispatchGate.Preview:
                        return PreviewResult();
                }
                // An action that needs the user's confirmation is never a live read, whatever a list says.
                if (actions.RequiresConfirmation(body.Action))
                {
                    return PreviewResult();
                }
            }
            // A phone session runs only what a phone reaches in Nexus itself: each action carries the tier of the route it
            // reuses, so an app on a paired phone cannot do through here what the phone cannot do directly.
            if (RefusesPhone(actions, body.Action, ctx))
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = $"action '{body.Action}' requires the desktop app" },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 403);
            }
            if (!AppIds.IsValid(body.AppId))
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = "invalid widget id" },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 400);
            }
            if (!registry.TryGet(body.AppId, out var entry))
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = "widget not installed" },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 404);
            }
            if (consent.IsPending(entry))
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = ConsentRequired },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 403);
            }
            if (!approvals.IsActionAllowed(entry, body.Action))
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = $"action '{body.Action}' not in manifest allowlist" },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 403);
            }
            if (!actions.TryGet(body.Action, out var handler))
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = $"action '{body.Action}' is not registered" },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 404);
            }
            // A standing grant stands in for the dialog for key presses and typed text of a local app, nothing else. A render
            // capture left above, before this line, so a grant is never spent on one; a phone was refused above for these
            // desktop-only actions, so it never reaches it either.
            var grantCovers = actions.RequiresConfirmation(body.Action)
                && Nexus.Service.Widgets.AppActions.SystemControlActions.IsStandingEligible(body.Action) && approvals.InputGranted(entry);
            var needsConfirmation = actions.RequiresConfirmation(body.Action) && !grantCovers;
            if (needsConfirmation && string.IsNullOrEmpty(body.ConfirmToken))
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = ConfirmationRequired },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 403);
            }
            // Cap dispatch rate per widget - control actions drive real hardware,
            // so a runaway worker loop must not hammer them.
            if (!limiter.TryAcquire(AppDispatchRateLimiter.BucketFor(body.AppId, actions.SupportsLive(body.Action), body.Args)))
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = "rate limit exceeded" },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 429);
            }
            // A grant removes the dialog that paced these calls, so a granted app gets its own, tighter cap on key presses and typed text.
            if (grantCovers && !GrantedInputLimiter.TryAcquire(body.AppId, DateTime.UtcNow))
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = "rate limit exceeded" },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 429);
            }
            // Spent here, after every cheaper refusal, so a call that was turned away for another reason keeps its confirmation.
            if (needsConfirmation && !confirmations.TryConsume(body.ConfirmToken, body.AppId, body.Action, body.Args))
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = ConfirmationRequired },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 403);
            }

            try
            {
                var enrichedArgs = EnrichArgs(body.Args, body.AppId);
                // The host's ordering stamp: never taken from the widget's own args.
                enrichedArgs.Remove("__epoch");
                enrichedArgs.Remove("__seq");
                if (body.Seq is { } seq && body.Epoch is { Length: > 0 and <= 32 } epoch && epoch.All(char.IsAsciiLetterOrDigit))
                {
                    using var epochDoc = System.Text.Json.JsonDocument.Parse($"\"{epoch}\"");
                    enrichedArgs["__epoch"] = epochDoc.RootElement.Clone();
                    using var seqDoc = System.Text.Json.JsonDocument.Parse(seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    enrichedArgs["__seq"] = seqDoc.RootElement.Clone();
                }
                var result = await handler(services, enrichedArgs, ctx.RequestAborted);
                // Work an action deferred until the app has its reply (a profile switch restarts the app).
                var followUp = services.GetService<AppDispatchFollowUp>();
                if (followUp is not null)
                {
                    ctx.Response.OnCompleted(followUp.RunAsync);
                }
                return Results.Json(new AppDispatchResponse { Ok = true, Result = result },
                    AppJsonContext.Default.AppDispatchResponse);
            }
            catch (Exception ex)
            {
                return Results.Json(new AppDispatchResponse { Ok = false, Error = ex.Message },
                    AppJsonContext.Default.AppDispatchResponse, statusCode: 500);
            }
        }).AllowPanel();

        // The host asks this before it shows a dialog: would the call be refused, and does a standing grant already cover it.
        // Panels may ask (a widget on a panel dispatches with a standing grant), but it only reads, and a phone is turned away
        // for a desktop-only action exactly as at dispatch.
        app.MapPost("/apps-api/confirm/check",
            (AppConfirmRequest body, AppRegistry registry, AppActionRegistry actions,
             Nexus.Service.Widgets.Wingman.WingmanWidgetApprovals approvals, AppSideLoadConsent consent, HttpContext ctx) =>
        {
            var refusal = ConfirmRefusal(body, registry, actions, approvals, consent, out var entry);
            if (refusal is null && RefusesPhone(actions, body.Action, ctx))
            {
                refusal = ($"action '{body.Action}' requires the desktop app", 403);
            }
            if (refusal is { } refused)
            {
                return Results.Json(new AppConfirmCheckResponse { Ok = false, Error = refused.Error }, AppJsonContext.Default.AppConfirmCheckResponse, statusCode: refused.Status);
            }
            var eligible = Nexus.Service.Widgets.AppActions.SystemControlActions.IsStandingEligible(body.Action);
            return Results.Json(new AppConfirmCheckResponse
            {
                Ok = true,
                Standing = eligible && approvals.InputGranted(entry!),
                CanRemember = eligible && Nexus.Service.Widgets.Wingman.WingmanWidgetApprovals.IsLocalApp(entry!),
            }, AppJsonContext.Default.AppConfirmCheckResponse);
        }).AllowPanel();

        // The Nexus window posts this once the user said yes to a dialog naming the app and the exact call. The token it
        // returns is what dispatch demands for the actions that act on the user's machine. The same gates as dispatch
        // apply first, so a confirmation is never issued for a call dispatch would refuse anyway. Desktop token only:
        // the dialog lives in the desktop window, so a paired phone has no way to answer one.
        app.MapPost("/apps-api/confirm",
            (AppConfirmRequest body, AppRegistry registry, AppActionRegistry actions, AppActionConfirmations confirmations,
             Nexus.Service.Widgets.Wingman.WingmanWidgetApprovals approvals, AppSideLoadConsent consent,
             Nexus.Service.Sockets.MultiplexHub hub) =>
        {
            if (ConfirmRefusal(body, registry, actions, approvals, consent, out var entry) is { } refused)
            {
                return Results.Json(new AppConfirmResponse { Ok = false, Error = refused.Error }, AppJsonContext.Default.AppConfirmResponse, statusCode: refused.Status);
            }
            var token = confirmations.Issue(body.AppId, body.Action, body.Args);
            if (token is null)
            {
                return Results.Json(new AppConfirmResponse { Ok = false, Error = "too many confirmations waiting" }, AppJsonContext.Default.AppConfirmResponse, statusCode: 429);
            }
            // "Always allow" is the user's choice in the dialog this call comes from; the service decides whether this app may hold one.
            if (body.Remember && Nexus.Service.Widgets.AppActions.SystemControlActions.IsStandingEligible(body.Action) && approvals.GrantInput(entry!))
            {
                PanelTopics.BroadcastAppsChanged(hub);
            }
            return Results.Json(new AppConfirmResponse { Ok = true, Token = token }, AppJsonContext.Default.AppConfirmResponse);
        });

        // Revoking a standing grant is the user's own act in Settings, so it is desktop token only like granting.
        app.MapDelete("/apps-api/input-grant/{appId}",
            (string appId, Nexus.Service.Widgets.Wingman.WingmanWidgetApprovals approvals, Nexus.Service.Sockets.MultiplexHub hub) =>
        {
            if (!AppIds.IsValid(appId))
            {
                return Results.Json(ApiResponse.Fail("invalid app id"), AppJsonContext.Default.ApiResponse, statusCode: 400);
            }
            approvals.RevokeInput(appId);
            PanelTopics.BroadcastAppsChanged(hub);
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        });

        app.MapPost("/apps-api/proxy",
            async (AppProxyRequest body, AppProxyService proxy, AppRegistry registry, AppSideLoadConsent consent, HttpContext ctx) =>
        {
            if (AppIds.IsValid(body.AppId) && registry.TryGet(body.AppId, out var proxied) && consent.IsPending(proxied))
            {
                return Results.Json(new AppProxyResponse { Error = ConsentRequired }, AppJsonContext.Default.AppProxyResponse);
            }
            var result = await proxy.ExecuteAsync(body, ctx.RequestAborted);
            return Results.Json(result, AppJsonContext.Default.AppProxyResponse);
        }).AllowPanel();

        // The host posts this when an installed app's page surface opens.
        app.MapPost("/apps-api/page-opened/{appId}", (string appId, AppRegistry registry, Nexus.Service.Telemetry.ITelemetry telemetry, Nexus.Service.Telemetry.AppUsageTracker usage) =>
        {
            if (!AppIds.IsValid(appId) || !registry.TryGet(appId, out var entry))
            {
                return Results.Json(ApiResponse.Fail("app not installed"), AppJsonContext.Default.ApiResponse, statusCode: 404);
            }
            Nexus.Service.Telemetry.AppPageTelemetry.CaptureOpened(telemetry, appId, entry.Manifest.Version);
            usage.Note(appId, entry.Manifest.Version);
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        }).AllowPanel();

        // Generic per-(app,key) persistent JSON document store. Gated by the
        // manifest's capabilities.appData flag, same shape check as dispatch's
        // capabilities.dispatch allowlist.
        app.MapGet("/apps-api/data/{appId}/{key}", (string appId, string key, AppRegistry registry, AppDataStore appDataStore, AppSideLoadConsent consent, Nexus.Service.Persistence.IConfigStore settings) =>
        {
            var gate = CheckAppDataAccess(appId, key, registry, consent);
            if (gate is not null) return gate;

            var profileId = appDataStore.ActiveProfileId;
            // Another account's app data is not served: the widget gets an empty document.
            var (revision, updatedAt, data) = Nexus.Service.Cloud.CloudLibraryOwnership.IsHidden(settings)
                ? (0, "", (System.Text.Json.JsonElement?)null)
                : appDataStore.Get(profileId, appId, key);
            return Results.Json(new AppDataDocumentDto { ProfileId = profileId, Revision = revision, UpdatedAt = updatedAt, Data = data },
                AppJsonContext.Default.AppDataDocumentDto);
        }).AllowPanel();

        app.MapPut("/apps-api/data/{appId}/{key}",
            (string appId, string key, AppDataPutRequest body, AppRegistry registry, AppDataStore appDataStore,
             AppDataWriteRateLimiter limiter, AppSideLoadConsent consent, Nexus.Service.Persistence.IConfigStore settings) =>
        {
            // App data belongs to the profile, so it takes no writes while the library awaits its owner's decision.
            if (Nexus.Service.Cloud.CloudLibraryOwnership.IsHidden(settings))
            {
                return Results.Json(ApiResponse.Fail("library_decision_pending"), AppJsonContext.Default.ApiResponse, statusCode: 409);
            }

            var gate = CheckAppDataAccess(appId, key, registry, consent);
            if (gate is not null) return gate;

            if (!AppDataStore.IsStorable(body.Data))
            {
                return Results.Json(ApiResponse.Fail("data is required and must not be null"), AppJsonContext.Default.ApiResponse, statusCode: 400);
            }

            if (!limiter.TryAcquire(appId))
            {
                return Results.Json(ApiResponse.Fail("rate limit exceeded"),
                    AppJsonContext.Default.ApiResponse, statusCode: 429);
            }

            var profileId = appDataStore.ActiveProfileId;
            if (body.ProfileId is not null && !string.Equals(body.ProfileId, profileId, StringComparison.Ordinal))
            {
                return Results.Json(new AppDataProfileSwitchedResponse { Error = true, Msg = "profile_switched", ProfileId = profileId },
                    AppJsonContext.Default.AppDataProfileSwitchedResponse, statusCode: 409);
            }

            AppDataStore.PutResult result;
            try
            {
                result = appDataStore.Put(profileId, appId, key, body.BaseRevision, body.Data);
            }
            catch (IOException)
            {
                return Results.Json(ApiResponse.Fail("data store busy, retry"), AppJsonContext.Default.ApiResponse, statusCode: 503);
            }
            switch (result.Outcome)
            {
                case AppDataStore.PutOutcome.TooLarge:
                    return Results.Json(ApiResponse.Fail("data exceeds the 256 KiB per-document limit"),
                        AppJsonContext.Default.ApiResponse, statusCode: 413);
                case AppDataStore.PutOutcome.TooManyKeys:
                    return Results.Json(ApiResponse.Fail("app has reached the 16-key limit"),
                        AppJsonContext.Default.ApiResponse, statusCode: 422);
                case AppDataStore.PutOutcome.Conflict:
                    return Results.Json(
                        new AppDataDocumentDto { ProfileId = profileId, Revision = result.Revision, UpdatedAt = result.UpdatedAt, Data = result.Data },
                        AppJsonContext.Default.AppDataDocumentDto, statusCode: 409);
                default:
                    // Broadcast rides AppDataStore.DocumentChanged (wired once
                    // in DI), the single place every write path - PUT, cloud
                    // sync, archive import - fans out from.
                    return Results.Json(new AppDataPutResultDto { Revision = result.Revision, UpdatedAt = result.UpdatedAt },
                        AppJsonContext.Default.AppDataPutResultDto);
            }
        }).AllowPanel();

        // (The legacy GET /apps-api/installed/{id}/worker.js route was
        // removed - Tier 2 workers always boot through a per-spawn code
        // session URL `/apps-api/code/{sessionId}/worker.js`, so the
        // installed-route variant served only to widen the attack surface.)

        // Module-worker code session. The web side POSTs here to mint a
        // short-lived URL-path token; subsequent `import "./lib/x.js"`
        // statements inside the worker inherit the token automatically
        // (relative imports use the worker's base URL). The token is the
        // *only* auth the code-serving GET below requires - the Bearer
        // header can't ride along on module imports.
        app.MapPost("/apps-api/installed/{id}/code-session",
            (string id, HttpContext ctx, AppRegistry registry, AppCodeSessionService sessions, AppSideLoadConsent consent) =>
        {
            if (!AppIds.IsValid(id))
            {
                return Results.Json(new AppCodeSessionResponse { Error = "invalid widget id" },
                    AppJsonContext.Default.AppCodeSessionResponse, statusCode: 400);
            }
            if (!registry.TryGet(id, out var entry))
            {
                return Results.Json(new AppCodeSessionResponse { Error = "widget not installed" },
                    AppJsonContext.Default.AppCodeSessionResponse, statusCode: 404);
            }
            if (consent.IsPending(entry))
            {
                return Results.Json(new AppCodeSessionResponse { Error = ConsentRequired },
                    AppJsonContext.Default.AppCodeSessionResponse, statusCode: 403);
            }
            if (!entry.Manifest.Capabilities.WorkerCode)
            {
                return Results.Json(new AppCodeSessionResponse { Error = "widget has no worker code capability" },
                    AppJsonContext.Default.AppCodeSessionResponse, statusCode: 400);
            }
            var token = sessions.Create(id);
            return Results.Json(new AppCodeSessionResponse
            {
                SessionId = token,
                BaseUrl = "/apps-api/code/" + token,
                ExpiresInSeconds = (int)AppCodeSessionService.DefaultLifetime.TotalSeconds,
            }, AppJsonContext.Default.AppCodeSessionResponse);
        }).AllowPanel();

        // Code-serving endpoint. NOT .AllowPanel() - authenticates via the
        // session token in the URL path itself, which is why module-worker
        // sibling imports work without needing a Bearer header. Validation
        // gates: session must exist + not be expired, widget must still be
        // installed, path must resolve under the widget root, extension
        // must be in AllowedCodeExtensions. The path-prefix bypass for this
        // route lives in Program.cs auth middleware.
        app.MapGet("/apps-api/code/{sessionId}/{**path}",
            (string sessionId, string? path, HttpContext ctx,
             AppCodeSessionService sessions, AppRegistry registry, AppSideLoadConsent consent) =>
            ServeCodeFile(sessionId, path, ctx, sessions, registry, consent));
    }

    private static IResult ServeCodeFile(
        string sessionId,
        string? path,
        HttpContext ctx,
        AppCodeSessionService sessions,
        AppRegistry registry,
        AppSideLoadConsent consent)
    {
        if (string.IsNullOrEmpty(path)) return Results.NotFound();
        var widgetId = sessions.Resolve(sessionId);
        if (widgetId is null) return Results.NotFound();
        if (!registry.TryGet(widgetId, out var entry)) return Results.NotFound();
        if (consent.IsPending(entry)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        // The capability check from session-create is enforced again here so
        // a session for a widget that lost the capability mid-session stops
        // serving.
        if (!entry.Manifest.Capabilities.WorkerCode) return Results.NotFound();
        if (entry.Source == AppInstallPaths.Source.Wingman && ctx.Request.Query.TryGetValue("revision", out var revision)
            && !string.Equals(revision.ToString(), entry.ContentHash, StringComparison.Ordinal))
        {
            return Results.Conflict();
        }

        var resolved = ResolveBundleFile(entry.RootPath, path);
        if (resolved is null) return Results.NotFound();
        var ext = Path.GetExtension(resolved);
        if (!AllowedCodeExtensions.Contains(ext)) return Results.NotFound();

        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.XContentTypeOptions = "nosniff";

        var contentType = ext.ToLowerInvariant() switch
        {
            ".js" or ".mjs" => "application/javascript; charset=utf-8",
            ".json"         => "application/json; charset=utf-8",
            _               => "application/octet-stream",
        };
        return Results.Stream(File.OpenRead(resolved), contentType);
    }

    /// <summary>
    /// An SVG is a document: navigated to directly it renders on the service
    /// origin and runs any script it carries, with no CSP because the security
    /// headers only cover HTML. As an <c>&lt;img&gt;</c> source it is inert, and
    /// that is the only way the SPA uses these. Serve it so the image tag still
    /// works while a top-level navigation downloads instead of rendering, and
    /// pin an empty sandbox for any context that does treat it as a document.
    /// </summary>
    private static void ApplySvgDocumentGuards(HttpResponse response)
    {
        response.Headers.ContentDisposition = "attachment";
        response.Headers.ContentSecurityPolicy = "sandbox; script-src 'none'";
    }

    private static IResult ServeAsset(
        string id,
        string? path,
        HttpContext ctx,
        AppRegistry registry,
        bool requireImage)
    {
        if (!AppIds.IsValid(id)) return Results.NotFound();
        if (!registry.TryGet(id, out var entry)) return Results.NotFound();
        if (string.IsNullOrEmpty(path)) return Results.NotFound();

        var resolved = ResolveBundleFile(entry.RootPath, path);
        if (resolved is null) return Results.NotFound();

        if (requireImage)
        {
            var ext = Path.GetExtension(resolved);
            if (!AllowedAssetExtensions.Contains(ext)) return Results.NotFound();
        }

        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        // Encrypted containers may sit in the browser's HTTP cache: the cached
        // bytes are AES-GCM ciphertext (same protection as at rest on disk) and
        // re-fetching tens of MB per widget mount dominates load time. The .key
        // dev sidecar and everything else stays no-store.
        ctx.Response.Headers.CacheControl =
            Path.GetExtension(resolved).Equals(".nxpack", StringComparison.OrdinalIgnoreCase)
                ? "private, max-age=86400"
                : "no-store";

        var contentType = Path.GetExtension(resolved).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".ico" => "image/x-icon",
            ".svg" => "image/svg+xml",
            ".nxpack" or ".key" => "application/octet-stream",
            _ => "application/octet-stream",
        };
        if (contentType == "image/svg+xml")
        {
            ApplySvgDocumentGuards(ctx.Response);
        }
        return Results.Stream(File.OpenRead(resolved), contentType, enableRangeProcessing: true);
    }

    /// <summary>
    /// Resolve a bundle-relative path to an absolute path on disk. Returns
    /// null if the path escapes the bundle root, points at a symlink, or
    /// doesn't exist. Critical for blocking <c>../</c> traversal smuggled
    /// inside the URL and for refusing reparse-point exfiltration paths
    /// installed by a tampered or malicious bundle.
    /// </summary>
    internal static string? ResolveBundleFile(string root, string requested)
    {
        if (string.IsNullOrEmpty(requested)) return null;
        var rootFull = Path.GetFullPath(root);
        if (Path.IsPathRooted(requested)) return null;
        if (requested.Contains("..", StringComparison.Ordinal)) return null;

        var combined = Path.GetFullPath(Path.Combine(rootFull, requested));
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootWithSep, StringComparison.Ordinal)) return null;
        if (!File.Exists(combined)) return null;

        try
        {
            var info = new FileInfo(combined);
            if (info.LinkTarget is not null) return null;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        }
        catch (IOException)
        {
            return null;
        }
        return combined;
    }

    private static bool IsBundleRelativeAssetPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.Contains("..", StringComparison.Ordinal)) return false;
        if (path.StartsWith('/') || path.StartsWith('\\')) return false;
        return true;
    }

    // A bundled app whose manifest carries an oem manufacturer gate is an
    // OEM-exclusive bake-in: it stays out of the listing entirely (nav, app
    // picker) on hardware whose SMBIOS manufacturer does not match. A user
    // copy of the same id is a deliberate install and is never hidden.
    private static bool IsOemHidden(AppEntry entry, OemInfo oemInfo)
    {
        if (entry.Source != AppInstallPaths.Source.Bundled) return false;
        return entry.Manifest.Oem?.Manufacturer is { Count: > 0 } manufacturers
            && !oemInfo.Matches(manufacturers);
    }

    private static AppOffListing ToOffListing(AppOffEntry off) => new()
    {
        Id = off.Id,
        Name = off.Name,
        Version = off.Version,
        Source = SourceName(off.Source),
        Reason = off.Reason,
    };

    internal const string ConsentRequired = "consent_required";

    internal static string SourceName(AppInstallPaths.Source source) => source switch
    {
        AppInstallPaths.Source.User => "user",
        AppInstallPaths.Source.Bundled => "bundled",
        AppInstallPaths.Source.Local => "local",
        AppInstallPaths.Source.Wingman => "wingman",
        _ => "unknown",
    };

    internal static string OriginName(AppOrigin origin) => origin switch
    {
        AppOrigin.Bundled => "bundled",
        AppOrigin.Marketplace => "marketplace",
        AppOrigin.BundledCopy => "bundledCopy",
        AppOrigin.Legacy => "legacy",
        AppOrigin.Unverified => "unverified",
        AppOrigin.Local => "local",
        AppOrigin.Wingman => "wingman",
        _ => "unknown",
    };

    private static AppInstalledListing BuildListing(AppEntry entry, OemInfo oemInfo, List<string> autoInstalled, AppSideLoadConsent consent,
        Nexus.Service.Widgets.Wingman.WingmanWidgetApprovals approvals)
    {
        // Icons / SVG assets are now served from `/apps-api/installed/{id}/asset/...`,
        // not the (removed) per-widget origin. Building the URL here keeps the
        // dashboard from having to know the route shape.
        var iconUrl = IsBundleRelativeAssetPath(entry.Manifest.Icon)
            ? $"/apps-api/installed/{entry.Id}/asset/{entry.Manifest.Icon}"
            : null;

        var source = SourceName(entry.Source);
        var missing = consent.Missing(entry);

        // No oem block means no gate; an oem block gates preinstall on the
        // detected SMBIOS manufacturer matching one of the listed names.
        var oemMatch = entry.Manifest.Oem?.Manufacturer is not { Count: > 0 } manufacturers
            || oemInfo.Matches(manufacturers);

        return new AppInstalledListing
        {
            Id = entry.Id,
            Name = entry.Manifest.Name,
            Version = entry.Manifest.Version,
            Description = entry.Manifest.Description,
            Category = entry.Manifest.Category,
            IconUrl = iconUrl,
            Surfaces = new List<string>(entry.Manifest.Surfaces),
            Runtime = entry.Manifest.Runtime,
            Page = entry.Manifest.Page,
            Capabilities = entry.Manifest.Capabilities,
            Viewport = entry.Manifest.Viewport,
            Settings = new List<AppManifestSettingEntry>(entry.Manifest.Settings),
            Sizes = new List<string>(entry.Manifest.Sizes),
            DefaultSize = entry.Manifest.DefaultSize,
            GridSizes = entry.Manifest.GridSizes is { } grid ? new List<string>(grid) : null,
            Source = source,
            Origin = OriginName(entry.Origin),
            ContentHash = entry.ContentHash,
            ConsentRequired = missing.Count > 0,
            RequestedCapabilities = !entry.SideLoaded ? new List<string>() : AppSideLoadConsent.Requested(entry),
            MissingCapabilities = missing,
            InputGranted = approvals.InputGranted(entry),
            // Preinstall is an OEM bake-in honored only for bundled apps; a user
            // copy of the same id is a deliberate user choice, not a pre-install.
            // A hardware auto-install is also "placed for you, unasked", which
            // is what the dashboard acts on, so it reports the same flag from
            // the user root.
            Preinstalled = (entry.Manifest.Preinstalled && entry.Source == AppInstallPaths.Source.Bundled && oemMatch)
                || autoInstalled.Contains(entry.Id),
            Immersive = entry.Manifest.Immersive,
            ImmersiveDoubleSwipe = entry.Manifest.ImmersiveDoubleSwipe,
            SingleInstance = entry.Manifest.SingleInstance,
            Freeform = entry.Manifest.Freeform,
            SamplePreview = entry.Source == AppInstallPaths.Source.Wingman ? HasSamplePreview(entry) : null,
        };
    }

    // The source is read again only when the file changes, since the listing is polled.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Revision, bool Result)> SamplePreviewCache = new();

    private static bool HasSamplePreview(AppEntry entry)
    {
        try
        {
            var path = System.IO.Path.Combine(entry.RootPath, "widget.mjs");
            if (entry.ContentHash is not null && SamplePreviewCache.TryGetValue(entry.Id, out var hit)
                && hit.Revision == entry.ContentHash)
            {
                return hit.Result;
            }
            var result = Nexus.Service.Widgets.Wingman.WingmanWidgetValidator.DeclaresSamplePreview(System.IO.File.ReadAllText(path));
            if (entry.ContentHash is not null) SamplePreviewCache[entry.Id] = (entry.ContentHash, result);
            return result;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? LocaleOf(HttpContext http)
    {
        var locale = http.Request.Query["locale"].ToString();
        return Nexus.Service.Store.StoreCatalogProxy.IsLocaleTag(locale) ? locale : null;
    }

    /// <summary>Only an explicit false narrows the catalog; absent means unknown.</summary>
    private static bool? ParseTouch(HttpContext http)
    {
        var raw = http.Request.Query["touch"].ToString();
        if (string.IsNullOrEmpty(raw)) return null;
        return raw != "false" && raw != "0";
    }

    /// <summary>Shared validation for both app-data routes: app id shape, app installed, capabilities.appData, key shape. Returns null when the caller may proceed.</summary>
    private static IResult? CheckAppDataAccess(string appId, string key, AppRegistry registry, AppSideLoadConsent consent)
    {
        if (!AppIds.IsValid(appId))
        {
            return Results.Json(ApiResponse.Fail("invalid app id"), AppJsonContext.Default.ApiResponse, statusCode: 400);
        }
        if (!AppDataKeys.IsValid(key))
        {
            return Results.Json(ApiResponse.Fail("invalid key"), AppJsonContext.Default.ApiResponse, statusCode: 400);
        }
        if (!registry.TryGet(appId, out var entry))
        {
            return Results.Json(ApiResponse.Fail("app not installed"), AppJsonContext.Default.ApiResponse, statusCode: 404);
        }
        if (consent.IsPending(entry))
        {
            return Results.Json(ApiResponse.Fail(ConsentRequired), AppJsonContext.Default.ApiResponse, statusCode: 403);
        }
        if (!entry.Manifest.Capabilities.AppData)
        {
            return Results.Json(ApiResponse.Fail("app does not declare capabilities.appData"), AppJsonContext.Default.ApiResponse, statusCode: 403);
        }
        return null;
    }
}
