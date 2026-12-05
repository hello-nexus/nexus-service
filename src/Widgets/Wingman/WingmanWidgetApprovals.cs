using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Persistence;

namespace Nexus.Service.Widgets.Wingman;

/// <summary>What one Wingman widget declares, what the user approved and what still waits.</summary>
public sealed record WingmanWidgetCapabilityState(
    IReadOnlyList<string> RequestedHosts,
    IReadOnlyList<string> RequestedActions,
    IReadOnlyList<string> ApprovedHosts,
    IReadOnlyList<string> ApprovedActions)
{
    public IReadOnlyList<string> PendingHosts => RequestedHosts.Except(ApprovedHosts, StringComparer.Ordinal).ToList();
}

/// <summary>
/// Per-widget approval of internet hosts. A Wingman widget's declared hosts are inert until listed here; every other
/// app is unaffected. Device actions need no approval: a local app may run every action its manifest declares, and
/// Wingman can only declare the ones in the ceiling. Approved hosts are always intersected with the live manifest, so
/// an approval can never widen what the manifest declares and a host the author drops and re-adds must be approved again.
/// </summary>
public sealed class WingmanWidgetApprovals
{
    private readonly IConfigStore _store;

    public WingmanWidgetApprovals(IConfigStore store)
    {
        _store = store;
    }

    public static string NormalizeHost(string entry) => entry.Trim().ToLowerInvariant();

    /// <summary>Action names are case-sensitive (displays.setBrightness).</summary>
    public static string NormalizeAction(string entry) => entry.Trim();

    public WingmanWidgetCapabilityState State(AppEntry entry)
    {
        var requestedHosts = Distinct(entry.Manifest.Capabilities.NetFetch, NormalizeHost);
        var requestedActions = Distinct(entry.Manifest.Capabilities.Dispatch, NormalizeAction);
        _store.Load().WingmanWidgetApprovals.TryGetValue(entry.Id, out var record);
        var hosts = record is null ? new List<string>() : requestedHosts.Where(h => record.Hosts.Contains(h, StringComparer.Ordinal)).ToList();
        // Whatever the ceiling allows runs without approval; an action outside it (an older, wider ceiling or a hand-edited manifest) never does.
        var actions = requestedActions.Where(WingmanWidgetValidator.AllowedDispatch.Contains).ToList();
        return new WingmanWidgetCapabilityState(requestedHosts, requestedActions, hosts, actions);
    }

    /// <summary>The net.fetch entries the proxy may honor for this app: the manifest's list for every app except a Wingman widget, which is held to the approved subset.</summary>
    public IReadOnlyList<string> EffectiveHosts(AppEntry entry) =>
        entry.Source == AppInstallPaths.Source.Wingman ? State(entry).ApprovedHosts : entry.Manifest.Capabilities.NetFetch;

    /// <summary>Whether dispatch may run <paramref name="action"/> for this app: it has to be in the manifest, and for a Wingman widget in the action ceiling as well, which is checked again here because the manifest can be older or edited.</summary>
    public bool IsActionAllowed(AppEntry entry, string action) =>
        entry.Manifest.Capabilities.Dispatch.Contains(action)
        && (entry.Source != AppInstallPaths.Source.Wingman || WingmanWidgetValidator.AllowedDispatch.Contains(action));

    /// <summary>Actions that hand the PC's identity to the widget (serial number, Windows product key), which an approved internet host could then receive.</summary>
    public static readonly IReadOnlyList<string> IdentityActions = new[] { "system.specs" };

    /// <summary>An app the user's own machine supplied (side-loaded, or written by Wingman), as against one the Marketplace delivered or the bundle shipped.</summary>
    public static bool IsLocalApp(AppEntry entry) => entry.SideLoaded || entry.Origin == AppOrigin.Wingman;

    /// <summary>
    /// Whether the user chose "always allow" for this app's key presses and typed text. Only a local app can hold the grant,
    /// only while its manifest still lists a key action, and it lives in the same record as a Wingman widget's approvals
    /// so removing the record removes it.
    /// </summary>
    public bool InputGranted(AppEntry entry)
    {
        if (!IsLocalApp(entry) || !ListsInput(entry)) return false;
        // Read under the store's lock: a revoke or a clear mutates this dictionary concurrently with the dispatch hot path.
        var granted = false;
        _store.Read(s => granted = s.WingmanWidgetApprovals.TryGetValue(entry.Id, out var record) && record.StandingInput);
        return granted;
    }

    /// <summary>
    /// Ends every standing grant whose app is no longer a loaded local app that lists a key action: deleted, its manifest dropped
    /// the actions, its origin changed, or Developer mode went off. Run after every registry scan, so a grant never outlives the
    /// app it was given to.
    /// </summary>
    public void ReconcileInput(IEnumerable<AppEntry> loaded)
    {
        var eligible = loaded.Where(e => IsLocalApp(e) && ListsInput(e)).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        _store.TryUpdate(s =>
        {
            var stale = s.WingmanWidgetApprovals.Where(kv => kv.Value.StandingInput && !eligible.Contains(kv.Key)).Select(kv => kv.Key).ToList();
            foreach (var id in stale)
            {
                var record = s.WingmanWidgetApprovals[id];
                record.StandingInput = false;
                if (record.Hosts.Count == 0) s.WingmanWidgetApprovals.Remove(id);
            }
            return stale.Count > 0;
        });
    }

    /// <summary>Records the grant; false for an app that cannot hold one.</summary>
    public bool GrantInput(AppEntry entry)
    {
        if (!IsLocalApp(entry) || !ListsInput(entry)) return false;
        if (InputGranted(entry)) return true;
        Mutate(entry.Id, record => record.StandingInput = true);
        return true;
    }

    public void RevokeInput(string appId)
    {
        if (!_store.Load().WingmanWidgetApprovals.TryGetValue(appId, out var record) || !record.StandingInput) return;
        Mutate(appId, r => r.StandingInput = false);
    }

    private static bool ListsInput(AppEntry entry) =>
        entry.Manifest.Capabilities.Dispatch.Any(Nexus.Service.Widgets.AppActions.SystemControlActions.IsStandingEligible);

    /// <summary>Approves the named hosts, or every pending one when <paramref name="all"/>. Names the widget does not request are ignored; actions need no approval.</summary>
    public void Approve(AppEntry entry, IEnumerable<string>? hosts, bool all)
    {
        var state = State(entry);
        var wantHosts = all ? state.PendingHosts : Match(state.RequestedHosts, hosts, NormalizeHost);
        Mutate(entry.Id, record => AddRange(record.Hosts, wantHosts));
    }

    /// <summary>Revokes the named hosts, or every approved one when <paramref name="all"/>.</summary>
    public void Revoke(AppEntry entry, IEnumerable<string>? hosts, bool all)
    {
        var dropHosts = all ? null : Normalized(hosts, NormalizeHost);
        Mutate(entry.Id, record =>
        {
            record.Hosts.RemoveAll(h => dropHosts is null || dropHosts.Contains(h));
            // Revoking everything takes the keys-and-text grant too; revoking named hosts leaves it.
            if (all) record.StandingInput = false;
        });
    }

    /// <summary>Drops host approvals the manifest no longer requests. Called after an update.</summary>
    public void Prune(AppEntry entry)
    {
        var requestedHosts = Distinct(entry.Manifest.Capabilities.NetFetch, NormalizeHost);
        if (!_store.Load().WingmanWidgetApprovals.ContainsKey(entry.Id)) return;
        Mutate(entry.Id, record =>
        {
            record.Hosts.RemoveAll(h => !requestedHosts.Contains(h, StringComparer.Ordinal));
            var requestedActions = entry.Manifest.Capabilities.Dispatch;
            if (!requestedActions.Any(Nexus.Service.Widgets.AppActions.SystemControlActions.IsStandingEligible)) record.StandingInput = false;
        });
    }

    public void Remove(string id)
    {
        if (!_store.Load().WingmanWidgetApprovals.ContainsKey(id)) return;
        _store.Update(s => s.WingmanWidgetApprovals.Remove(id));
    }

    private void Mutate(string id, Action<WingmanWidgetApprovalRecord> change) =>
        _store.Update(s =>
        {
            if (!s.WingmanWidgetApprovals.TryGetValue(id, out var record))
            {
                record = new WingmanWidgetApprovalRecord();
                s.WingmanWidgetApprovals[id] = record;
            }
            change(record);
            if (record.Hosts.Count == 0 && !record.StandingInput && record.ExtensionData is not { Count: > 0 })
            {
                s.WingmanWidgetApprovals.Remove(id);
            }
        });

    private static List<string> Distinct(IEnumerable<string> source, Func<string, string> normalize) =>
        source.Where(e => !string.IsNullOrWhiteSpace(e)).Select(normalize).Distinct(StringComparer.Ordinal).ToList();

    private static HashSet<string> Normalized(IEnumerable<string>? source, Func<string, string> normalize) =>
        source is null ? new HashSet<string>(StringComparer.Ordinal) : source.Where(e => !string.IsNullOrWhiteSpace(e)).Select(normalize).ToHashSet(StringComparer.Ordinal);

    private static List<string> Match(IReadOnlyList<string> requested, IEnumerable<string>? names, Func<string, string> normalize)
    {
        var wanted = Normalized(names, normalize);
        return requested.Where(wanted.Contains).ToList();
    }

    private static void AddRange(List<string> target, IEnumerable<string> items)
    {
        foreach (var item in items)
        {
            if (!target.Contains(item, StringComparer.Ordinal)) target.Add(item);
        }
    }
}
