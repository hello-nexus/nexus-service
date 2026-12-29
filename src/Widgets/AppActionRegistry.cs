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
    private readonly HashSet<string> _osTouching = new(StringComparer.Ordinal);

    public delegate Task<JsonElement?> ActionHandler(
        IServiceProvider services,
        Dictionary<string, JsonElement>? args,
        CancellationToken ct);

    /// <param name="osTouching">The action opens, launches or sends something outside Nexus; a rep-marked dispatch of it is refused.</param>
    public void Register(string action, ActionHandler handler, bool osTouching = false)
    {
        if (string.IsNullOrWhiteSpace(action)) return;
        _handlers[action] = handler;
        if (osTouching) _osTouching.Add(action);
        else _osTouching.Remove(action);
    }

    public bool IsOsTouching(string action) => _osTouching.Contains(action);

    public bool TryGet(string action, out ActionHandler handler)
    {
        return _handlers.TryGetValue(action, out handler!);
    }

    public IReadOnlyCollection<string> RegisteredActions => _handlers.Keys;
}
