#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Serialization;

// ---------- Wire messages + AppJsonContext entries ----------

namespace Nexus.Service.Helper.Domains;

/// <summary>
/// Payload for <c>helper.shutdown</c>. Service-to-helper. The service
/// fires this from its ApplicationStopping hook so the helper closes
/// its --app window (Edge --app shell) and exits, matching the
/// settings "Stop Nexus" UX. No fields - the envelope's existence is
/// the signal.
/// </summary>
public sealed class HelperShutdownPayload { }

/// <summary>
/// Payload for <c>helper.resync</c>. Service-to-helper. <see cref="Routed"/> true: this helper just became the
/// routed one, re-send the change-only state it pushes. False: it is no longer routed, close what it was accumulating.
/// </summary>
public sealed class HelperResyncPayload
{
    public bool Routed { get; set; }
}

/// <summary>
/// Payload for <c>overlay.prefsChanged</c>. Service-to-helper, one-way.
/// The service fires this on every settings.json change so the helper
/// can PostMessage the nexus-overlay marshaler to repoll preferences
/// without waiting for its 5 s timer. The service itself cannot post
/// to the overlay window directly because it runs in Session 0; the
/// helper runs in the user session where FindWindow can see the
/// marshaler.
/// </summary>
public sealed class OverlayPrefsChangedPayload { }

/// <summary>
/// Payload for <c>dashboard.reopen</c>. Service-to-helper, one-way. Sent when
/// the service consumes <c>%ProgramData%\Nexus\reopen-dashboard.flag</c> on
/// helper connect (after an OTA update or factory reset), so the helper opens
/// the dashboard without reading the protected data root directly.
/// </summary>
public sealed class DashboardReopenPayload
{
    public string? Route { get; set; }
}

/// <summary>
/// Payload for <c>service.requestStop</c>. Helper-to-service. Fired
/// when the user clicks "Shut down" in the tray. The service handler
/// calls IHostApplicationLifetime.StopApplication so the daemon runs
/// the same graceful shutdown the /service/stop HTTP route uses.
/// Going over the already-authenticated pipe avoids needing to widen
/// the service's SCM DACL with SERVICE_STOP for the interactive user.
/// No fields.
/// </summary>
public sealed class ServiceRequestStopPayload { }

/// <summary>Payload for <c>session.ending</c>. Helper-to-service, sent when the helper's session is ending.</summary>
public sealed class SessionEndingPayload
{
    /// <summary>True for a shutdown or restart, false for a sign-out.</summary>
    public bool Shutdown { get; set; }
}

// JSON source-gen registration is centralised in
// src/Serialization/AppJsonContext.cs to avoid hintName collisions in
// .NET's JsonSourceGenerator when the same partial class is declared
// across many files. When you add a new payload type here, append a
// matching [JsonSerializable(typeof(YourPayload))] line to AppJsonContext.

// ---------- Service-side commands (outbound) ----------

/// <summary>
/// Service-side outbound facade for lifecycle commands. Service code
/// calls these to push lifecycle signals at the helper.
/// </summary>
[SupportedOSPlatform("windows")]
public static class LifecycleCommands
{
    public const string SessionEndingType = "session.ending";

    public static Task SendShutdownAsync(HelperRegistry registry, CancellationToken ct = default)
    {
        return registry.SendToAllAsync(conn => conn.SendAsync(
            type: "helper.shutdown",
            payload: new HelperShutdownPayload(),
            payloadType: AppJsonContext.Default.HelperShutdownPayload,
            ct: ct));
    }

    /// <summary>Tells one helper its routing changed: routed re-sends its change-only pushes (media, window set, focus, theme), unrouted closes its open screen-time segment.</summary>
    public static Task ResyncAsync(HelperConnection conn, bool routed, CancellationToken ct = default)
    {
        return conn.SendAsync(
            type: "helper.resync",
            payload: new HelperResyncPayload { Routed = routed },
            payloadType: AppJsonContext.Default.HelperResyncPayload,
            ct: ct);
    }

    public static Task NotifyOverlayPrefsChangedAsync(HelperRegistry registry, CancellationToken ct = default)
    {
        // Each helper relays to the overlay in its own session.
        return registry.SendToAllAsync(conn => conn.SendAsync(
            type: "overlay.prefsChanged",
            payload: new OverlayPrefsChangedPayload(),
            payloadType: AppJsonContext.Default.OverlayPrefsChangedPayload,
            ct: ct));
    }

    public static Task ReopenDashboardAsync(HelperConnection conn, string? route, CancellationToken ct = default)
    {
        return conn.SendAsync(
            type: "dashboard.reopen",
            payload: new DashboardReopenPayload { Route = route },
            payloadType: AppJsonContext.Default.DashboardReopenPayload,
            ct: ct);
    }
}

// ---------- Helper-side handler ----------

/// <summary>
/// Helper-side handler for lifecycle envelopes. The helper bootstrap
/// constructs this with concrete actions and calls
/// <see cref="Register"/> to bind them to the dispatch registry.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LifecycleHandler
{
    private readonly Action _onShutdown;
    private readonly Action _onOverlayPrefsChanged;
    private readonly Action<bool> _onResync;
    private readonly Action<string?>? _onReopenDashboard;

    public LifecycleHandler(
        Action onShutdown,
        Action onOverlayPrefsChanged,
        Action<bool> onResync,
        Action<string?>? onReopenDashboard = null)
    {
        _onShutdown = onShutdown;
        _onOverlayPrefsChanged = onOverlayPrefsChanged;
        _onResync = onResync;
        _onReopenDashboard = onReopenDashboard;
    }

    public void Register(HelperHandlerRegistry registry)
    {
        registry.Register("helper.shutdown", (env, _) =>
        {
            try { _onShutdown(); } catch { }
            return Task.FromResult(env.Ok());
        });
        registry.Register("helper.resync", (env, _) =>
        {
            try
            {
                var routed = env.Payload is { } payload
                    && JsonSerializer.Deserialize(payload, AppJsonContext.Default.HelperResyncPayload)?.Routed == true;
                _onResync(routed);
            }
            catch { }
            return Task.FromResult(env.Ok());
        });
        registry.Register("overlay.prefsChanged", (env, _) =>
        {
            try { _onOverlayPrefsChanged(); } catch { }
            return Task.FromResult(env.Ok());
        });
        registry.Register("dashboard.reopen", (env, _) =>
        {
            try
            {
                var route = env.Payload is { } payload
                    ? JsonSerializer.Deserialize(payload, AppJsonContext.Default.DashboardReopenPayload)?.Route
                    : null;
                _onReopenDashboard?.Invoke(route);
            }
            catch { }
            return Task.FromResult(env.Ok());
        });
    }
}
#endif
