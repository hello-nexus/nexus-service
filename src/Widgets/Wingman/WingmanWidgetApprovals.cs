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
    public IReadOnlyList<string> PendingActions => RequestedActions.Except(ApprovedActions, StringComparer.Ordinal).ToList();
}

/// <summary>
/// Per-widget approval of the two capabilities that leave the display: internet hosts and device actions.
/// A Wingman widget's declared hosts and actions are inert until listed here; every other app is unaffected.
/// Approved entries are always intersected with the live manifest, so an approval can never widen what the
/// manifest declares and an entry the author drops and re-adds must be approved again.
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
        var actions = record is null ? new List<string>() : requestedActions.Where(a => record.Actions.Contains(a, StringComparer.Ordinal)).ToList();
        return new WingmanWidgetCapabilityState(requestedHosts, requestedActions, hosts, actions);
    }

    /// <summary>The net.fetch entries the proxy may honor for this app: the manifest's list for every app except a Wingman widget, which is held to the approved subset.</summary>
    public IReadOnlyList<string> EffectiveHosts(AppEntry entry) =>
        entry.Source == AppInstallPaths.Source.Wingman ? State(entry).ApprovedHosts : entry.Manifest.Capabilities.NetFetch;

    /// <summary>Whether dispatch may run <paramref name="action"/> for this app.</summary>
    public bool IsActionAllowed(AppEntry entry, string action) =>
        entry.Source == AppInstallPaths.Source.Wingman
            ? State(entry).ApprovedActions.Contains(action, StringComparer.Ordinal)
            : entry.Manifest.Capabilities.Dispatch.Contains(action);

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
        return _store.Load().WingmanWidgetApprovals.TryGetValue(entry.Id, out var record) && record.StandingInput;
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

    /// <summary>Approves the named entries, or every pending one when <paramref name="all"/>. Names the widget does not request are ignored.</summary>
    public void Approve(AppEntry entry, IEnumerable<string>? hosts, IEnumerable<string>? actions, bool all)
    {
        var state = State(entry);
        var wantHosts = all ? state.PendingHosts : Match(state.RequestedHosts, hosts, NormalizeHost);
        var wantActions = all ? state.PendingActions : Match(state.RequestedActions, actions, NormalizeAction);
        Mutate(entry.Id, record =>
        {
            AddRange(record.Hosts, wantHosts);
            AddRange(record.Actions, wantActions);
        });
    }

    /// <summary>Revokes the named entries, or every approved one when <paramref name="all"/>.</summary>
    public void Revoke(AppEntry entry, IEnumerable<string>? hosts, IEnumerable<string>? actions, bool all)
    {
        var dropHosts = all ? null : Normalized(hosts, NormalizeHost);
        var dropActions = all ? null : Normalized(actions, NormalizeAction);
        Mutate(entry.Id, record =>
        {
            record.Hosts.RemoveAll(h => dropHosts is null || dropHosts.Contains(h));
            record.Actions.RemoveAll(a => dropActions is null || dropActions.Contains(a));
        });
    }

    /// <summary>Drops approvals the manifest no longer requests. Called after an update.</summary>
    public void Prune(AppEntry entry)
    {
        var requestedHosts = Distinct(entry.Manifest.Capabilities.NetFetch, NormalizeHost);
        var requestedActions = Distinct(entry.Manifest.Capabilities.Dispatch, NormalizeAction);
        if (!_store.Load().WingmanWidgetApprovals.ContainsKey(entry.Id)) return;
        Mutate(entry.Id, record =>
        {
            record.Hosts.RemoveAll(h => !requestedHosts.Contains(h, StringComparer.Ordinal));
            record.Actions.RemoveAll(a => !requestedActions.Contains(a, StringComparer.Ordinal));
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
            if (record.Hosts.Count == 0 && record.Actions.Count == 0 && !record.StandingInput) s.WingmanWidgetApprovals.Remove(id);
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
