using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Store;

namespace Nexus.Service.Widgets;

/// <summary>
/// Sorts the apps already in the user root by provenance. An app leaves for the side-load root only on a
/// positive finding that the Marketplace does not know it; every other outcome keeps it loading and is retried.
/// </summary>
/// <remarks>
/// Positive means: the store's explicit existence route answered <c>exists:false</c> for the id with a healthy control
/// read, in two passes at least <see cref="SightingGap"/> apart; no bundled app has the id; the folder carries no receipt
/// the service issued; the machine never auto-installed it; and a signed-in account's library does not list it. A version
/// missing from the store is never evidence (retention prunes old releases), so only the id is judged.
/// </remarks>
public sealed class AppSourceMigration
{
    public static readonly TimeSpan SightingGap = TimeSpan.FromHours(20);
    public const int SightingsRequired = 2;

    private readonly IConfigStore _store;
    private readonly AppRegistry _registry;
    private readonly Func<string, CancellationToken, Task<StoreProbe>> _probe;
    private readonly Func<CancellationToken, Task<IReadOnlySet<string>?>> _ownedAppIds;
    private readonly Func<string, Func<bool>, CancellationToken, Task<bool>> _underAppGate;
    private readonly Action _announce;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<string?> _userRoot;
    private readonly Func<string?> _localRoot;
    private readonly Func<string?> _bundledRoot;
    private readonly string _publicKey;

    public AppSourceMigration(
        IConfigStore store,
        AppRegistry registry,
        Func<string, CancellationToken, Task<StoreProbe>> probe,
        Func<CancellationToken, Task<IReadOnlySet<string>?>> ownedAppIds,
        Func<string, Func<bool>, CancellationToken, Task<bool>> underAppGate,
        Action announce,
        Func<DateTimeOffset>? now = null,
        Func<string?>? userRoot = null,
        Func<string?>? localRoot = null,
        string publicKeySpki = StoreSignature.PublicKeySpki,
        Func<string?>? bundledRoot = null)
    {
        _store = store;
        _registry = registry;
        _probe = probe;
        _ownedAppIds = ownedAppIds;
        _underAppGate = underAppGate;
        _announce = announce;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _userRoot = userRoot ?? (() => AppInstallPaths.Enumerate().FirstOrDefault(r => r.Source == AppInstallPaths.Source.User).Path);
        _localRoot = localRoot ?? AppInstallPaths.LocalRoot;
        _bundledRoot = bundledRoot ?? (() => AppInstallPaths.Enumerate().FirstOrDefault(r => r.Source == AppInstallPaths.Source.Bundled).Path);
        _publicKey = publicKeySpki;
    }

    /// <summary>
    /// Records every user-root app that has no verified receipt. The first pass marks them pre-existing, which
    /// is what lets them keep loading; later passes record newcomers as not yet trusted. Entries are never dropped:
    /// a pass that misses an app (mid-swap, locked file) must not cost it its pre-existing status. Local work only.
    /// </summary>
    public void Reconcile()
    {
        _registry.Refresh();
        var present = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in _registry.All())
        {
            if (e.Source == AppInstallPaths.Source.User && e.Origin is AppOrigin.Legacy or AppOrigin.Unverified)
            {
                present[e.Id] = e.Manifest.Version;
            }
        }
        foreach (var o in _registry.Off())
        {
            if (o.Source == AppInstallPaths.Source.User && o.Reason == AppOffReasons.Unverified) present[o.Id] = o.Version;
        }
        var matching = present.Keys.Where(BundledCopyMatches).ToHashSet(StringComparer.Ordinal);

        var changed = false;
        _store.Update(s =>
        {
            var state = s.AppSources;
            var first = !state.Seeded;
            foreach (var (id, version) in present)
            {
                var wanted = matching.Contains(id) ? AppSourceStates.BundledCopy : AppSourceStates.Pending;
                if (state.Apps.TryGetValue(id, out var existing) && existing.Version == version
                    && (existing.State == wanted || existing.State == AppSourceStates.StoreKnown))
                {
                    continue;
                }
                state.Apps[id] = new AppSourceEntry
                {
                    Version = version,
                    Preexisting = first || (existing?.Preexisting ?? false),
                    State = wanted,
                    ExtensionData = existing?.Version == version ? Nexus.Service.Persistence.UnknownFields.Clone(existing.ExtensionData) : null,
                };
                changed = true;
            }
            if (first)
            {
                state.Seeded = true;
                changed = true;
                ServiceLog.Info($"[apps] source ledger seeded with {state.Apps.Count} user-root app(s) without a receipt");
            }
        });
        if (changed) _registry.Refresh();
    }

    /// <summary>A user-root copy counts as a bundled copy only when its manifest and bundle are byte-identical to the bundled source.</summary>
    private bool BundledCopyMatches(string id)
    {
        var userRoot = _userRoot();
        var bundledRoot = _bundledRoot();
        if (string.IsNullOrEmpty(userRoot) || string.IsNullOrEmpty(bundledRoot) || !AppReceipts.BundledHas(bundledRoot, id)) return false;
        try
        {
            foreach (var file in new[] { "manifest.json", "widget.mjs" })
            {
                var mine = Path.Combine(userRoot, id, file);
                var theirs = Path.Combine(bundledRoot, id, file);
                if (!File.Exists(mine) || !File.Exists(theirs) || AppReceipts.FileHash(mine) != AppReceipts.FileHash(theirs)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>One classification pass. Returns the ids moved to the side-load root.</summary>
    public async Task<IReadOnlyList<string>> ClassifyAsync(CancellationToken ct)
    {
        var moved = new List<string>();
        var pending = Snapshot(s => s.AppSources.Apps.Where(kv => kv.Value.State == AppSourceStates.Pending).Select(kv => kv.Key).ToList());
        if (pending.Count == 0) return moved;

        IReadOnlySet<string>? owned = null;
        var ownedRead = false;
        var known = 0;
        var uncertain = 0;
        foreach (var id in pending)
        {
            ct.ThrowIfCancellationRequested();
            var version = Snapshot(s => s.AppSources.Apps.TryGetValue(id, out var e) ? e.Version : "");
            StoreProbe probe;
            try
            { probe = await _probe(id, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                uncertain++;
                continue;
            }

            switch (probe.Outcome)
            {
                case StoreProbeOutcome.Known:
                    known++;
                    MarkKnown(id, version, probe.Latest);
                    break;
                case StoreProbeOutcome.Absent:
                    if (!ownedRead)
                    {
                        owned = await _ownedAppIds(ct).ConfigureAwait(false);
                        ownedRead = true;
                    }
                    if (await ConsiderMoveAsync(id, version, owned, ct).ConfigureAwait(false)) moved.Add(id);
                    break;
                default:
                    uncertain++;
                    break;
            }
        }
        if (moved.Count > 0 || known > 0) _registry.Refresh();
        ServiceLog.Info($"[apps] source pass: {known} known to the store, {moved.Count} moved to the side-load root, {uncertain} unresolved, {pending.Count - known - moved.Count - uncertain} not yet confirmed");
        if (moved.Count > 0) _announce();
        return moved;
    }

    private void MarkKnown(string id, string version, Nexus.Service.Models.Widgets.StoreCatalogVersion? latest)
    {
        _store.Update(s =>
        {
            if (!s.AppSources.Apps.TryGetValue(id, out var entry) || entry.Version != version) return;
            entry.State = AppSourceStates.StoreKnown;
            entry.AbsentSightings = 0;
            entry.LastAbsentAt = null;
        });
        TryWriteCatalogReceipt(id, version, latest);
    }

    // A matching catalog record is written as a receipt so the app no longer depends on the ledger. It proves the id and
    // version were published and signed, not that the folder's files are the published ones.
    private void TryWriteCatalogReceipt(string id, string version, Nexus.Service.Models.Widgets.StoreCatalogVersion? latest)
    {
        if (latest is null || latest.Version != version || string.IsNullOrWhiteSpace(latest.Sha256)) return;
        if (!StoreSignature.Verify(id, version, latest.Sha256, latest.Signature, _publicKey)) return;
        if (!_registry.TryGet(id, out var entry) || entry.Source != AppInstallPaths.Source.User) return;
        var written = AppInstallGates.TryRun(id, () =>
        {
            try
            {
                AppReceipts.Write(entry.RootPath, new AppReceipt
                {
                    Kind = AppReceiptKinds.Store,
                    AppId = id,
                    Version = version,
                    ManifestSha256 = AppReceipts.ManifestHash(entry.RootPath),
                    Files = AppReceipts.HashFiles(entry.RootPath),
                    Sha256 = latest.Sha256,
                    Signature = latest.Signature,
                    Basis = "catalog",
                    IssuedAt = _now(),
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServiceLog.Info($"[apps] could not write a receipt for {id}: {ex.Message}; the source ledger keeps it loading");
            }
        });
        if (!written) ServiceLog.Info($"[apps] receipt for {id} skipped: another install of the app is in progress");
    }

    private async Task<bool> ConsiderMoveAsync(string id, string version, IReadOnlySet<string>? owned, CancellationToken ct)
    {
        var guarded = Snapshot(s => s.AutoInstalledApps.Contains(id) || s.UserRemovedApps.Contains(id));
        if (guarded || AppReceipts.BundledHas(_bundledRoot(), id)) return false;
        // An app carrying a receipt the service issued is never moved, whatever the store says.
        var userRoot = _userRoot();
        if (!string.IsNullOrEmpty(userRoot) && AppReceipts.IssuedHere(Path.Combine(userRoot, id), id, _publicKey)) return false;
        // A null set means a signed-in account's library could not be read, so it might own the app.
        if (owned is null || owned.Contains(id)) return false;

        var now = _now();
        var sightings = 0;
        _store.Update(s =>
        {
            if (!s.AppSources.Apps.TryGetValue(id, out var entry) || entry.Version != version) return;
            if (entry.LastAbsentAt is null || now - entry.LastAbsentAt.Value >= SightingGap)
            {
                entry.AbsentSightings++;
                entry.LastAbsentAt = now;
            }
            sightings = entry.AbsentSightings;
        });
        if (sightings < SightingsRequired) return false;
        return await MoveAsync(id, version, ct).ConfigureAwait(false);
    }

    /// <summary>Renames the app folder into the side-load root under the app's install gate. Leaves it loading on any failure.</summary>
    internal Task<bool> MoveAsync(string id, string version, CancellationToken ct) =>
        _underAppGate(id, () => MoveCore(id, version), ct);

    private bool MoveCore(string id, string version)
    {
        var userRoot = _userRoot();
        var localRoot = _localRoot();
        if (string.IsNullOrEmpty(userRoot) || string.IsNullOrEmpty(localRoot)) return false;
        var src = Path.Combine(userRoot, id);
        var dst = Path.Combine(localRoot, id);
        // Re-checked under the gate: an uninstall drops the ledger entry, and a Marketplace install queued ahead of this move leaves a receipt.
        if (!Snapshot(s => s.AppSources.Apps.ContainsKey(id))) return false;
        if (AppReceipts.IssuedHere(src, id, _publicKey) || AppReceipts.BundledHas(_bundledRoot(), id)) return false;
        try
        {
            if (!Directory.Exists(src))
            {
                // A crash after the rename but before the ledger write: settle the ledger, nothing to move.
                if (Directory.Exists(dst)) RecordMoved(id, version);
                return Directory.Exists(dst);
            }
            if (Directory.Exists(dst))
            {
                ServiceLog.Warn($"[apps] {id} not moved: the side-load root already holds a copy; leaving it loading");
                return false;
            }
            // The folder must still hold the version that was classified.
            var (folderVersion, folderName) = ReadManifest(src);
            if (folderVersion != version) return false;

            AppInstallPaths.SecureUserRoots();
            Directory.CreateDirectory(localRoot);
            Directory.Move(src, dst);
            RecordMoved(id, version, folderName);
            ServiceLog.Info($"[apps] moved {id} {version} to the side-load root");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServiceLog.Warn($"[apps] {id} not moved ({ex.GetType().Name}: {ex.Message}); it keeps loading and is retried");
            return false;
        }
    }

    private static (string? Version, string? Name) ReadManifest(string dir)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            var root = doc.RootElement;
            return (root.TryGetProperty("version", out var v) ? v.GetString() : null, root.TryGetProperty("name", out var n) ? n.GetString() : null);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    private void RecordMoved(string id, string version, string? name = null)
    {
        var now = _now();
        _store.Update(s =>
        {
            s.AppSources.Apps.Remove(id);
            if (s.AppSources.Moved.Any(m => m.Id == id)) return;
            s.AppSources.Moved.Add(new AppMovedRecord { Id = id, Name = name ?? id, Version = version, MovedAt = now });
        });
    }

    // Reads under the store's lock and returns a copy; the live document is mutated in place by Update.
    private T Snapshot<T>(Func<NexusSettings, T> read)
    {
        T result = default!;
        _store.Read(s => result = read(s));
        return result;
    }

    public AppSourceStatus Status()
    {
        return Snapshot(s => new AppSourceStatus
        {
            DeveloperMode = s.DeveloperMode,
            MovedCount = s.AppSources.Moved.Count,
            Moved = s.AppSources.Moved.Select(m => new AppMovedStatus { Id = m.Id, Name = m.Name, Version = m.Version, MovedAt = m.MovedAt }).ToList(),
            UnresolvedCount = s.AppSources.Apps.Count(kv => kv.Value.State == AppSourceStates.Pending),
            ShowMovedNotice = s.AppSources.Moved.Count > 0 && !s.AppSources.NoticeDismissed && !s.DeveloperMode,
        });
    }
}

public sealed class AppSourceStatus
{
    public bool DeveloperMode { get; set; }
    public int MovedCount { get; set; }
    public List<AppMovedStatus> Moved { get; set; } = new();
    /// <summary>User-root apps the store has not classified yet; they keep loading.</summary>
    public int UnresolvedCount { get; set; }
    public bool ShowMovedNotice { get; set; }
}

public sealed class AppMovedStatus
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTimeOffset MovedAt { get; set; }
}
