using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Widgets;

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

    public delegate Task<JsonElement?> ActionHandler(
        IServiceProvider services,
        Dictionary<string, JsonElement>? args,
        CancellationToken ct);

    public void Register(string action, ActionHandler handler)
    {
        if (string.IsNullOrWhiteSpace(action)) return;
        _handlers[action] = handler;
    }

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
