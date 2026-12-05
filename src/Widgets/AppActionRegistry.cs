using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Widgets;

/// <summary>
/// Which callers may run an action, taken from the tier of the route the action reuses: <see cref="Phone"/> when that
/// route is reachable by a paired phone (it carries AllowPanel), <see cref="DesktopOnly"/> when it is not (no AllowPanel,
/// or loopback only). A phone is any caller authenticated as a phone session: LAN, relay or the wired phone tunnel.
/// </summary>
public enum AppActionTier { DesktopOnly, Phone }

/// <summary>
/// Host-action registry. Tier 1 / Tier 2 widgets call into the host's
/// internal services by POSTing to <c>/apps-api/dispatch</c> with
/// <c>{ widgetId, action, args }</c>; this registry maps action names
/// to handlers that pull from the host's service collection.
///
/// A registry rather than plain routes because:
///  1. Per-widget capability allowlists (the manifest declares which
///     actions it wants - host validates before invoking).
///  2. Decouples host endpoint paths from the SDK contract, so renaming
///     a host path (e.g. <c>/displays</c>) doesn't break widgets.
/// </summary>
public sealed class AppActionRegistry
{
    private readonly Dictionary<string, ActionHandler> _handlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AppActionTier> _tiers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _confirm = new(StringComparer.Ordinal);

    public delegate Task<JsonElement?> ActionHandler(
        IServiceProvider services,
        Dictionary<string, JsonElement>? args,
        CancellationToken ct);

    /// <summary>
    /// Registers an action. <paramref name="tier"/> says who may run it and defaults to desktop only: an action opts in to
    /// phone callers by naming the tier of the route it reuses, so a new action never reaches a phone by omission.
    /// <paramref name="confirm"/> marks an action that acts on the user's machine (power, launching, key presses): dispatch
    /// runs it only with a one-time <see cref="AppActionConfirmations"/> token the Nexus window issues after the user says yes.
    /// </summary>
    public void Register(string action, ActionHandler handler, AppActionTier tier = AppActionTier.DesktopOnly, bool confirm = false)
    {
        if (string.IsNullOrWhiteSpace(action)) return;
        _handlers[action] = handler;
        _tiers[action] = tier;
        if (confirm) _confirm.Add(action);
        else _confirm.Remove(action);
    }

    /// <summary>Whether dispatch refuses the action unless the user confirmed that exact call.</summary>
    public bool RequiresConfirmation(string action) => _confirm.Contains(action);

    /// <summary>The tier an action was registered with; an unknown action reads as desktop only.</summary>
    public AppActionTier TierOf(string action) => _tiers.TryGetValue(action, out var tier) ? tier : AppActionTier.DesktopOnly;

    public bool TryGet(string action, out ActionHandler handler)
    {
        return _handlers.TryGetValue(action, out handler!);
    }

    private readonly HashSet<string> _liveCapable = new(StringComparer.Ordinal);

    /// <summary>Marks an action whose callers send slider drag steps (<c>live: true</c>) ahead of the committing call.</summary>
    public void MarkLiveCapable(string action) => _liveCapable.Add(action);

    /// <summary>True when drag steps are part of this action's contract; only those count in the drag rate bucket.</summary>
    public bool SupportsLive(string action) => _liveCapable.Contains(action);

    public IReadOnlyCollection<string> RegisteredActions => _handlers.Keys;
}
