using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Persistence;
using Nexus.Service.Store;

namespace Nexus.Service.Widgets;

/// <summary>Capability approval for apps that are not first party. An app runs only while its approval covers every grant it asks for.</summary>
public sealed class AppSideLoadConsent
{
    private readonly IConfigStore _store;

    public AppSideLoadConsent(IConfigStore store) => _store = store;

    /// <summary>The grants the user is asked to approve for a side-loaded app. Device actions are not among them: a local app runs every action its manifest declares.</summary>
    public static List<string> Requested(AppEntry entry) =>
        AppCapabilityGrants.From(entry.Manifest.Capabilities).Where(g => !g.StartsWith(DispatchGrantPrefix, StringComparison.Ordinal)).ToList();

    private const string DispatchGrantPrefix = "dispatch:";

    /// <summary>The grants asked for that the user has not approved; empty for an app that is not side-loaded (Wingman widgets have their own per-widget approval).</summary>
    public List<string> Missing(AppEntry entry)
    {
        if (!entry.SideLoaded) return new List<string>();
        List<string>? approved = null;
        _store.Read(s => approved = s.DevAppGrants.TryGetValue(entry.Id, out var list) ? new List<string>(list) : null);
        return AppCapabilityGrants.Missing(Requested(entry), approved);
    }

    public bool IsPending(AppEntry entry) => Missing(entry).Count > 0;

    /// <summary>Records the approval. The approved list has to cover everything the app asks for, as the Marketplace dialog did.</summary>
    public bool Approve(AppEntry entry, IEnumerable<string>? approved)
    {
        if (!entry.SideLoaded) return false;
        var requested = Requested(entry);
        var given = new HashSet<string>(approved ?? Array.Empty<string>(), StringComparer.Ordinal);
        if (requested.Any(g => !given.Contains(g))) return false;
        _store.Update(s => s.DevAppGrants[entry.Id] = requested);
        return true;
    }
}
