using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Serialization;

namespace Nexus.Service.Widgets;

/// <summary>
/// Discovers and caches installed widgets. Scanning is lazy on first read +
/// explicit <see cref="Refresh"/>.
/// </summary>
/// <remarks>
/// The registry is a singleton. Lookups are <see cref="StringComparer.Ordinal"/>
/// to match URL path semantics. A scan builds a complete snapshot and swaps it in
/// whole, so a reader never sees a half-built or empty registry.
/// </remarks>
public sealed class AppRegistry
{
    private sealed class Snapshot
    {
        public Dictionary<string, AppEntry> Entries { get; } = new(StringComparer.Ordinal);
        public List<AppOffEntry> Off { get; } = new();
        public List<AppOffEntry> Refused { get; } = new();
        public string Signature { get; set; } = "";
    }

    private readonly Func<IReadOnlyList<AppInstallPaths.Root>> _rootsProvider;
    private readonly IAppLoadPolicy? _policy;
    private readonly object _scanLock = new();
    private Snapshot? _snapshot;

    public AppRegistry() : this(() => AppInstallPaths.Enumerate()) { }

    /// <summary>Test seam: lets unit tests point the registry at a fixture directory. Without a policy every discovered app loads.</summary>
    public AppRegistry(Func<IReadOnlyList<AppInstallPaths.Root>> rootsProvider, IAppLoadPolicy? policy = null)
    {
        _rootsProvider = rootsProvider;
        _policy = policy;
    }

    public IReadOnlyCollection<AppEntry> All() => Current().Entries.Values;

    public bool TryGet(string id, out AppEntry entry) => Current().Entries.TryGetValue(id, out entry!);

    /// <summary>Apps found on disk that are not loaded (Developer mode off, id collision, no provenance).</summary>
    public IReadOnlyList<AppOffEntry> Off() => Current().Off;

    /// <summary>Side-loaded copies refused because their id belongs to a bundled or Marketplace app; never the loaded app.</summary>
    public IReadOnlyList<AppOffEntry> Refused() => Current().Refused;

    /// <summary>Rescans every root and swaps the result in atomically. True when the visible set or any app's content changed.</summary>
    public bool Refresh()
    {
        lock (_scanLock)
        {
            var before = _snapshot?.Signature;
            var next = Scan();
            _snapshot = next;
            return before is null || before != next.Signature;
        }
    }

    private Snapshot Current()
    {
        var snap = Volatile.Read(ref _snapshot);
        if (snap is not null) return snap;
        lock (_scanLock)
        {
            return _snapshot ??= Scan();
        }
    }

    private Snapshot Scan()
    {
        var snap = new Snapshot();
        var session = _policy?.Begin();
        // Ids present in the user or bundled roots, loaded or not: a side-loaded copy of one is refused.
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in _rootsProvider())
        {
            LoadRoot(root, session, snap, reserved);
        }
        // An id that loads is never also reported as off.
        snap.Off.RemoveAll(o => snap.Entries.ContainsKey(o.Id));
        var sb = new StringBuilder();
        foreach (var e in snap.Entries.Values.OrderBy(e => e.Id, StringComparer.Ordinal))
        {
            sb.Append(e.Id).Append('|').Append(e.Manifest.Version).Append('|').Append(e.Origin).Append('|').Append(e.ContentHash).Append('\n');
        }
        foreach (var o in snap.Off.OrderBy(o => o.Id, StringComparer.Ordinal))
        {
            sb.Append("off|").Append(o.Id).Append('|').Append(o.Version).Append('|').Append(o.Reason).Append('\n');
        }
        foreach (var r in snap.Refused.OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            sb.Append("refused|").Append(r.Id).Append('|').Append(r.Version).Append('\n');
        }
        snap.Signature = sb.ToString();
        return snap;
    }

    private static void LoadRoot(AppInstallPaths.Root root, IAppLoadSession? session, Snapshot snap, HashSet<string> reserved)
    {
        if (!Directory.Exists(root.Path)) return;
        foreach (var dir in Directory.EnumerateDirectories(root.Path))
        {
            var manifestPath = Path.Combine(dir, "manifest.json");
            if (!File.Exists(manifestPath)) continue;
            try
            {
                using var stream = File.OpenRead(manifestPath);
                var manifest = JsonSerializer.Deserialize(stream, AppJsonContext.Default.AppManifest);
                if (manifest is null) continue;
                if (!AppIds.IsValid(manifest.Id)) continue;
                // Bundle id must match folder name; refusing the mismatch
                // prevents one bundle from impersonating another via folder
                // rename (and keeps URL → disk-path resolution unambiguous).
                var folderName = Path.GetFileName(dir);
                if (!string.Equals(folderName, manifest.Id, StringComparison.Ordinal)) continue;
                // nexus.app/1 is the current schema; nexus.widget/2 is the legacy
                // id accepted for back-compat with bundles published before the rename.
                if (!string.Equals(manifest.Schema, "nexus.app/1", StringComparison.Ordinal)
                    && !string.Equals(manifest.Schema, "nexus.widget/2", StringComparison.Ordinal))
                {
                    continue;
                }
                // Every app's widget facet is an SDK (sandboxed remote-component) bundle
                // rendered from widget.mjs in the sandboxed host. The legacy declarative
                // view-tree runtime has been removed; reject anything that isn't SDK.
                if (!string.Equals(manifest.Runtime, "sdk", StringComparison.Ordinal)) continue;
                if (!File.Exists(Path.Combine(dir, "widget.mjs"))) continue;
                // Apply default size if author omitted it.
                if (string.IsNullOrEmpty(manifest.DefaultSize) && manifest.Sizes.Count > 0)
                {
                    manifest.DefaultSize = manifest.Sizes[0];
                }

                var isLocalRoot = root.Source == AppInstallPaths.Source.Local;
                if (!isLocalRoot) reserved.Add(manifest.Id);

                // A side-loaded copy of an id another root owns is refused before anything else, loaded or not.
                if (isLocalRoot && (reserved.Contains(manifest.Id) || snap.Entries.ContainsKey(manifest.Id)))
                {
                    snap.Refused.Add(new AppOffEntry
                    {
                        Id = manifest.Id,
                        Name = manifest.Name,
                        Version = manifest.Version,
                        Source = root.Source,
                        Reason = AppOffReasons.IdCollision,
                    });
                    continue;
                }

                var decision = session?.Decide(root, dir, manifest) ?? AppLoadDecision.Load(
                    isLocalRoot ? AppOrigin.Local : root.Source == AppInstallPaths.Source.Bundled ? AppOrigin.Bundled : AppOrigin.Legacy);
                // First write wins. Roots are enumerated in shadowing order
                // (user, then bundled, then side-loaded), so a side-loaded copy
                // never shadows an app from a higher-precedence root.
                if (decision.OffReason is { } offReason)
                {
                    snap.Off.Add(new AppOffEntry
                    {
                        Id = manifest.Id,
                        Name = manifest.Name,
                        Version = manifest.Version,
                        Source = root.Source,
                        Reason = offReason,
                    });
                    continue;
                }

                var origin = decision.Origin!.Value;
                // A `driver` block - which lets the host fetch and run a native
                // executable - is honored only for a bundled app (one shipped in
                // the trusted build / OEM image). A user-installed app
                // cannot grant itself a host-run driver; the widget facet still
                // loads, only the driver block is dropped. (When app signing lands
                // this becomes a cert-grant check.)
                if (manifest.Driver is not null && root.Source != AppInstallPaths.Source.Bundled)
                {
                    Nexus.Service.Platform.ServiceLog.Warn(
                        $"[apps] {manifest.Id} declares a driver block but is not a bundled app; ignoring it.");
                    manifest.Driver = null;
                }

                var entry = new AppEntry
                {
                    Id = manifest.Id,
                    RootPath = dir,
                    Manifest = manifest,
                    Source = root.Source,
                    Origin = origin,
                    ContentHash = origin is AppOrigin.Local or AppOrigin.Unverified ? ComputeContentHash(dir) : null,
                };
                snap.Entries.TryAdd(manifest.Id, entry);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Malformed or unreadable manifests are skipped rather than
                // failing service startup.
                Console.Error.WriteLine($"[widgets] skipping {dir}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Hash over what the app serves: manifest.json, widget.mjs, the renderer modules the manifest names, and the
    /// assets folder's file list by size and write time. Null when a file cannot be read.
    /// </summary>
    internal static string? ComputeContentHash(string dir)
    {
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var root = Path.GetFullPath(dir);
            var manifestPath = Path.Combine(root, "manifest.json");
            var code = new List<string> { manifestPath, Path.Combine(root, "widget.mjs") };
            foreach (var rel in RendererModules(manifestPath))
            {
                var full = ResolveInside(root, rel);
                if (full is not null) code.Add(full);
            }
            foreach (var file in code.Distinct(StringComparer.Ordinal).Where(File.Exists).OrderBy(f => f, StringComparer.Ordinal))
            {
                sha.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file).Replace('\\', '/') + "\n"));
                sha.AppendData(File.ReadAllBytes(file));
            }
            var assets = Path.Combine(root, "assets");
            if (Directory.Exists(assets))
            {
                foreach (var file in Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
                {
                    var info = new FileInfo(file);
                    sha.AppendData(Encoding.UTF8.GetBytes($"{Path.GetRelativePath(root, file).Replace('\\', '/')}|{info.Length}|{info.LastWriteTimeUtc.Ticks}\n"));
                }
            }
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant()[..32];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ResolveInside(string root, string rel)
    {
        if (string.IsNullOrEmpty(rel) || Path.IsPathRooted(rel) || rel.Contains("..", StringComparison.Ordinal)) return null;
        return Path.GetFullPath(Path.Combine(root, rel));
    }

    private static IEnumerable<string> RendererModules(string manifestPath)
    {
        var found = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (doc.RootElement.TryGetProperty("renderers", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } path) found.Add(path);
                }
            }
        }
        catch (JsonException)
        {
            // An unparsable manifest is skipped by the loader before this runs.
        }
        return found;
    }
}
