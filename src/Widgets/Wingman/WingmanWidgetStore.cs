using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;

namespace Nexus.Service.Widgets.Wingman;

public sealed record WingmanWidgetWriteResult(bool Ok, string? Id, string? Version, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings, bool NameTaken = false, bool NotFound = false, bool Conflict = false, string? Revision = null)
{
    public static WingmanWidgetWriteResult Stale() => new(false, null, null, new[] { "Conflict. Refetch the selected widget with list_widgets(id) and reapply the requested changes to that revision." }, Array.Empty<string>(), Conflict: true);
    public static WingmanWidgetWriteResult Missing(string error) => new(false, null, null, new[] { error }, Array.Empty<string>(), NotFound: true);
    public static WingmanWidgetWriteResult Taken(string error) => new(false, null, null, new[] { error }, Array.Empty<string>(), true);
    public static WingmanWidgetWriteResult Fail(params string[] errors) => new(false, null, null, errors, Array.Empty<string>());
}

/// <summary>
/// Creates, updates, lists and deletes the widgets Wingman authors, under the Wingman install root.
/// The service owns manifest.json (the model supplies fields, never raw manifest text), so the schema,
/// id namespace, version bump and capability ceiling cannot be skipped.
/// </summary>
public sealed class WingmanWidgetStore
{
    private readonly AppRegistry _registry;
    private readonly WingmanWidgetApprovals _approvals;
    private readonly WingmanWidgetErrors _errors;
    private readonly MultiplexHub _hub;
    private readonly Func<string?> _root;
    private readonly Nexus.Service.Panel.PanelDeviceRegistry? _panels;
    private readonly BuiltinWidgetNames _builtinNames;
    private readonly object _gate = new();
    private readonly Nexus.Service.Wingman.WingmanSessionStore? _sessions;
    private readonly WingmanWidgetPlacer? _placer;
    private readonly ProfileManager? _profiles;
    private (WingmanDeletedWidget Info, WingmanWidgetBackup Saved, WingmanWidgetBackup? Previous)? _deleted;

    public WingmanDeletedWidget? LastDeleted
    {
        get { lock (_gate) return _deleted?.Info; }
    }

    public WingmanWidgetStore(AppRegistry registry, WingmanWidgetApprovals approvals, WingmanWidgetErrors errors, MultiplexHub hub,
        Nexus.Service.Panel.PanelDeviceRegistry? panels = null, Func<string?>? rootOverride = null, BuiltinWidgetNames? builtinNames = null,
        Nexus.Service.Wingman.WingmanSessionStore? sessions = null, WingmanWidgetPlacer? placer = null, ProfileManager? profiles = null)
    {
        _profiles = profiles;
        _placer = placer;
        _sessions = sessions;
        _builtinNames = builtinNames ?? BuiltinWidgetNames.Empty;
        _panels = panels;
        _registry = registry;
        _approvals = approvals;
        _errors = errors;
        _hub = hub;
        _root = rootOverride ?? AppInstallPaths.WingmanRoot;
    }

    public WingmanWidgetErrors Errors => _errors;

    public IReadOnlyList<AppEntry> Entries() =>
        _registry.All().Where(e => e.Source == AppInstallPaths.Source.Wingman).OrderBy(e => e.Id, StringComparer.Ordinal).ToList();

    public bool TryGet(string id, out AppEntry entry)
    {
        if (WingmanWidgetIds.IsWingmanId(id) && _registry.TryGet(id, out entry!) && entry.Source == AppInstallPaths.Source.Wingman) return true;
        entry = null!;
        return false;
    }

    /// <summary>Why <paramref name="name"/> cannot be used, or null when it is free. Trimmed and case-insensitive,
    /// against the built-in widget names and every Wingman widget except <paramref name="exceptId"/>.</summary>
    internal string? NameClash(string name, string? exceptId)
    {
        var wanted = BuiltinWidgetNames.Normalize(name);
        if (_builtinNames.Contains(wanted))
        {
            return $"The name '{wanted}' is taken by a built-in widget. Pick a different name.";
        }
        var other = Entries().FirstOrDefault(e =>
            !string.Equals(e.Id, exceptId, StringComparison.Ordinal)
            && string.Equals(BuiltinWidgetNames.Normalize(e.Manifest.Name), wanted, StringComparison.OrdinalIgnoreCase));
        return other is null ? null : $"The name '{wanted}' is taken by another widget. Pick a different name.";
    }

    public WingmanWidgetWriteResult Create(string? slugInput, WingmanWidgetSpec spec)
    {
        var slug = WingmanWidgetIds.Slugify(slugInput) ?? WingmanWidgetIds.Slugify(spec.Name);
        if (slug is null) return WingmanWidgetWriteResult.Fail("Could not derive an id: give 'name' (or 'id') at least one letter.");
        var id = WingmanWidgetIds.MakeId(slug);
        if (!AppIds.IsValid(id)) return WingmanWidgetWriteResult.Fail($"'{id}' is not a valid widget id.");
        var validation = WingmanWidgetValidator.Validate(spec);
        if (!validation.Ok) return new WingmanWidgetWriteResult(false, id, null, validation.Errors, validation.Warnings);
        var root = _root();
        if (root is null) return WingmanWidgetWriteResult.Fail("No data directory is available for widgets.");

        lock (_gate)
        {
            if (NameClash(spec.Name!, null) is { } clash) return WingmanWidgetWriteResult.Taken(clash);
            // A rename leaves the id behind, so a new name can slug to an id another widget still holds: take a fresh one.
            // An id the caller named with 'id' is theirs to change, so it is refused instead.
            if (WingmanWidgetRevisions.Exists(root, id))
            {
                if (WingmanWidgetIds.Slugify(slugInput) is not null)
                    return WingmanWidgetWriteResult.Fail($"The id '{id}' is already used. Pick a different id.");
                var fresh = Enumerable.Range(2, 98).Select(n => WingmanWidgetIds.MakeId($"{slug}-{n}"))
                    .FirstOrDefault(c => AppIds.IsValid(c) && !WingmanWidgetRevisions.Exists(root, c));
                if (fresh is null) return WingmanWidgetWriteResult.Fail("Could not derive a free id for this name. Pick a different name.");
                id = fresh;
            }
            var manifest = BuildManifest(id, "1.0.0", spec);
            try
            {
                Publish(root, manifest, spec.Code!, null, clearGrants: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return WingmanWidgetWriteResult.Fail($"Could not write the widget: {ex.Message}");
            }
            _errors.Clear(id);
            _sessions?.Reset(id);
            if (_deleted?.Info.Id == id) _deleted = null;
            AfterChange("created", id);
            return new(true, id, manifest.Version, Array.Empty<string>(), validation.Warnings,
                Revision: TryGet(id, out var created) ? created.ContentHash : null);
        }
    }

    public WingmanWidgetWriteResult Update(string id, WingmanWidgetSpec patch, bool renameOnly = false, string? expectedRevision = null)
    {
        var root = _root();
        if (root is null) return WingmanWidgetWriteResult.Fail("No data directory is available for widgets.");
        // Everything that reads the current version runs under the lock, so two updates cannot write
        // the same version and an update cannot resurrect a widget a delete just removed.
        lock (_gate)
        {
            if (!TryGet(id, out var entry))
            {
                return expectedRevision is null
                    ? WingmanWidgetWriteResult.Missing($"No Wingman widget '{id}'. Call list_widgets for the ids.")
                    : WingmanWidgetWriteResult.Stale();
            }
            if (expectedRevision is not null && entry.ContentHash != expectedRevision) return WingmanWidgetWriteResult.Stale();
            WingmanWidgetSpec merged;
            try
            {
                merged = Merge(entry, patch);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return WingmanWidgetWriteResult.Fail($"Could not read the current widget: {ex.Message}");
            }
            var validation = renameOnly ? WingmanWidgetValidator.ValidateNameOnly(merged) : WingmanWidgetValidator.Validate(merged, requireSamplePreview: patch.Code is not null);
            if (!validation.Ok) return new WingmanWidgetWriteResult(false, id, entry.Manifest.Version, validation.Errors, validation.Warnings);
            // A name the widget already has is not re-checked (it may predate the rule); a new one must be free.
            if (patch.Name is not null && !string.Equals(patch.Name.Trim(), entry.Manifest.Name, StringComparison.Ordinal)
                && NameClash(patch.Name, id) is { } clash)
            {
                return WingmanWidgetWriteResult.Taken(clash);
            }

            var version = BumpPatch(entry.Manifest.Version);
            try
            {
                // Repeated repairs of an unverified edit must keep the last working fallback.
                var undo = _errors.Count(id) == 0 && WingmanWidgetRevisions.Verified(entry)
                    ? Capture(entry) : WingmanWidgetRevisions.Previous(entry) ?? Capture(entry);
                Publish(root, BuildManifest(id, version, merged), merged.Code!, undo);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return WingmanWidgetWriteResult.Fail($"Could not write the widget: {ex.Message}");
            }
            // The widget's code is unchanged by a rename, so what it reported still applies.
            if (!renameOnly) _errors.Clear(id);
            if (TryGet(id, out var updated)) _approvals.Prune(updated);
            AfterChange("updated", id);
            return new(true, id, version, Array.Empty<string>(), validation.Warnings, Revision: updated?.ContentHash);
        }
    }

    private WingmanWidgetBackup Capture(AppEntry entry) => new(entry.Manifest.Version, Merge(entry, new WingmanWidgetSpec()),
        _profiles?.ActiveProfileId, _placer?.Capture(WidgetSettingsService.AppTypePrefix + entry.Id) ?? []);

    private void Publish(string root, AppManifest manifest, string code, WingmanWidgetBackup? undo, bool clearGrants = false)
    {
        WingmanWidgetRevisions.Publish(root, manifest, code, undo);
        if (clearGrants) _approvals.Remove(manifest.Id);
        _registry.Refresh();
        WingmanWidgetRevisions.RetirePrevious(root, manifest.Id, manifest.WingmanRevision!);
    }

    internal bool RecordRender(string id, string? revision, bool working, bool capture)
    {
        lock (_gate)
        {
            if (revision is null || !TryGet(id, out var entry) || entry.ContentHash != revision || (working && _errors.Count(id) != 0))
            {
                return false;
            }
            try
            {
                return WingmanWidgetRevisions.RecordRender(entry, working, capture);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    public WingmanWidgetWriteResult Delete(string id, string? expectedRevision = null)
    {
        var root = _root();
        if (root is null) return WingmanWidgetWriteResult.Fail("No data directory is available for widgets.");
        lock (_gate)
        {
            if (!TryGet(id, out var entry)) return WingmanWidgetWriteResult.Missing($"No Wingman widget '{id}'.");
            if (entry.ContentHash is null || (expectedRevision is not null && expectedRevision != entry.ContentHash))
                return WingmanWidgetWriteResult.Stale();
            try
            {
                var saved = Capture(entry);
                var previous = WingmanWidgetRevisions.Previous(entry);
                WingmanWidgetRevisions.Delete(root, id);
                _deleted = (new WingmanDeletedWidget(id, entry.Manifest.Name, entry.ContentHash), saved, previous);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return WingmanWidgetWriteResult.Fail($"Could not delete: {ex.Message}");
            }
            _registry.Refresh();
            _approvals.Remove(id);
            _errors.Clear(id);
            _sessions?.Remove(id);
            var type = WidgetSettingsService.AppTypePrefix + id;
            if (_placer is not null)
            {
                _placer.RemoveEverywhere(type);
            }
            else if (_panels is not null)
            {
                foreach (var deviceId in _panels.RemoveWidgetType(type)) PanelTopics.BroadcastPanelDevice(_hub, deviceId);
            }
            AfterChange("deleted", id);
            return new WingmanWidgetWriteResult(true, id, null, Array.Empty<string>(), Array.Empty<string>());
        }
    }

    public WingmanWidgetWriteResult Undo(string id, string expectedRevision)
    {
        var root = _root();
        if (root is null) return WingmanWidgetWriteResult.Fail("No data directory is available for widgets.");
        lock (_gate)
        {
            try
            {
                var installed = TryGet(id, out var entry);
                WingmanWidgetBackup? saved;
                WingmanWidgetBackup? previous = null;
                if (installed && entry.ContentHash == expectedRevision)
                {
                    saved = WingmanWidgetRevisions.Previous(entry);
                }
                else if (!installed && _deleted is { } deleted && deleted.Info.Id == id && deleted.Info.Revision == expectedRevision
                    && !WingmanWidgetRevisions.Exists(root, id) && !_registry.TryGet(id, out _))
                {
                    saved = deleted.Saved;
                    previous = deleted.Previous;
                }
                else
                {
                    return WingmanWidgetWriteResult.Stale();
                }
                if (saved is null) return WingmanWidgetWriteResult.Missing("Nothing to undo.");
                if (saved.ProfileId != _profiles?.ActiveProfileId)
                    return WingmanWidgetWriteResult.Fail("Switch back to the profile where this change was made.");
                var spec = saved.Spec;
                var validation = WingmanWidgetValidator.Validate(spec, requireSamplePreview: false, restoring: true);
                if (!validation.Ok) return new(false, id, null, validation.Errors, validation.Warnings);
                if (NameClash(spec.Name!, id) is { } clash) return WingmanWidgetWriteResult.Taken(clash);
                var version = BumpPatch(installed ? entry.Manifest.Version : saved.Version);
                Publish(root, BuildManifest(id, version, spec), spec.Code!, previous, clearGrants: true);
                if (!installed)
                {
                    _deleted = null;
                    _sessions?.Reset(id);
                }
                _errors.Clear(id);
                _placer?.Restore(WidgetSettingsService.AppTypePrefix + id, saved.Placements);
                AfterChange(installed ? "updated" : "created", id);
                return new(true, id, version, Array.Empty<string>(), validation.Warnings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return WingmanWidgetWriteResult.Fail($"Could not restore the widget: {ex.Message}");
            }
        }
    }

    /// <summary>The widget.mjs source, so the model can edit rather than rewrite blind.</summary>
    public string? ReadCode(AppEntry entry)
    {
        var path = Path.Combine(entry.RootPath, "widget.mjs");
        try
        {
            return !IsReparsePoint(entry.RootPath) && !IsReparsePoint(path) && File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public WingmanWidgetDto ToDto(AppEntry entry)
    {
        var state = _approvals.State(entry);
        var caps = entry.Manifest.Capabilities;
        return new WingmanWidgetDto
        {
            Id = entry.Id,
            Name = entry.Manifest.Name,
            Version = entry.Manifest.Version,
            Revision = entry.ContentHash,
            CanUndo = WingmanWidgetRevisions.HasUndo(entry),
            Sizes = new List<string>(entry.Manifest.Sizes),
            DefaultSize = entry.Manifest.DefaultSize,
            SensorsRead = new List<string>(caps.SensorsRead),
            AppData = caps.AppData,
            Requested = new WingmanWidgetCapabilityList { Hosts = state.RequestedHosts.ToList(), Actions = state.RequestedActions.ToList() },
            Approved = new WingmanWidgetCapabilityList { Hosts = state.ApprovedHosts.ToList(), Actions = state.ApprovedActions.ToList() },
            Pending = new WingmanWidgetPendingList { Hosts = state.PendingHosts.ToList() },
            ReadsPcIdentity = state.ApprovedActions.Any(a => WingmanWidgetApprovals.IdentityActions.Contains(a)),
            ErrorCount = _errors.Count(entry.Id),
            ModifiedAt = ModifiedAtOf(entry),
        };
    }

    /// <summary>The manifest is written last on every create, edit and rename, so its write time is the widget's; widgets saved before this field existed get theirs the same way.</summary>
    private static long ModifiedAtOf(AppEntry entry)
    {
        try
        {
            var manifest = Path.Combine(entry.RootPath, "manifest.json");
            // A missing file reads as the 1601 epoch rather than throwing.
            return File.Exists(manifest) ? new DateTimeOffset(File.GetLastWriteTimeUtc(manifest)).ToUnixTimeMilliseconds() : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return 0;
        }
    }

    /// <summary>Last modified first; equal times fall back to name, then id.</summary>
    public static IEnumerable<WingmanWidgetDto> NewestFirst(IEnumerable<WingmanWidgetDto> widgets) =>
        widgets.OrderByDescending(w => w.ModifiedAt).ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.Id, StringComparer.Ordinal);

    public void NotifyApprovalChanged(string id) => PanelTopics.BroadcastWingmanWidgets(_hub, "approval", id);

    /// <summary>Minimum gap between two error frames for one widget.</summary>
    public const int ErrorBroadcastWindowMs = 1000;

    private readonly object _errorGate = new();
    private readonly Dictionary<string, (long Last, bool Trailing)> _errorBroadcast = new(StringComparer.Ordinal);

    /// <summary>Announces an error at most once per <see cref="ErrorBroadcastWindowMs"/> per widget. A report
    /// inside the window schedules one trailing frame at its end, so the latest error is always announced.
    /// The error itself is recorded by the caller either way.</summary>
    public void NotifyError(string id)
    {
        long wait;
        lock (_errorGate)
        {
            var now = Environment.TickCount64;
            _errorBroadcast.TryGetValue(id, out var state);
            var sinceLast = state.Last == 0 ? long.MaxValue : now - state.Last;
            if (sinceLast >= ErrorBroadcastWindowMs)
            {
                _errorBroadcast[id] = (now, false);
                wait = 0;
            }
            else if (state.Trailing)
            {
                return;
            }
            else
            {
                _errorBroadcast[id] = (state.Last, true);
                wait = ErrorBroadcastWindowMs - sinceLast;
            }
        }
        if (wait == 0)
        {
            PanelTopics.BroadcastWingmanWidgets(_hub, "error", id);
            return;
        }
        _ = Task.Delay(TimeSpan.FromMilliseconds(wait)).ContinueWith(_ =>
        {
            lock (_errorGate)
            {
                _errorBroadcast[id] = (Environment.TickCount64, false);
            }
            PanelTopics.BroadcastWingmanWidgets(_hub, "error", id);
        }, TaskScheduler.Default);
    }

    private void AfterChange(string kind, string id)
    {
        PanelTopics.BroadcastAppsChanged(_hub);
        PanelTopics.BroadcastWingmanWidgets(_hub, kind, id);
    }

    private static WingmanWidgetSpec Merge(AppEntry entry, WingmanWidgetSpec patch)
    {
        var m = entry.Manifest;
        var caps = m.Capabilities;
        return new WingmanWidgetSpec
        {
            Name = patch.Name ?? m.Name,
            Sizes = patch.Sizes ?? new List<string>(m.Sizes),
            DefaultSize = patch.DefaultSize ?? (patch.Sizes is null || (m.DefaultSize is { } size && patch.Sizes.Contains(size)) ? m.DefaultSize : null),
            Page = patch.Page ?? m.Page,
            SensorsRead = patch.SensorsRead ?? new List<string>(caps.SensorsRead),
            NetFetch = patch.NetFetch ?? new List<string>(caps.NetFetch),
            Dispatch = patch.Dispatch ?? new List<string>(caps.Dispatch),
            AppData = patch.AppData ?? caps.AppData,
            Settings = patch.Settings ?? new List<AppManifestSettingEntry>(m.Settings),
            Code = patch.Code ?? ReadExisting(entry),
        };
    }

    private static string ReadExisting(AppEntry entry)
    {
        var path = Path.Combine(entry.RootPath, "widget.mjs");
        if (IsReparsePoint(entry.RootPath) || IsReparsePoint(path)) throw new IOException("the widget folder is a link");
        return File.ReadAllText(path);
    }

    /// <summary>True for a symlink or junction, which would let a write land outside the widget root.</summary>
    internal static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static AppManifest BuildManifest(string id, string version, WingmanWidgetSpec spec)
    {
        var sizes = spec.Sizes!.ToList();
        var manifest = new AppManifest
        {
            Schema = "nexus.app/1",
            Id = id,
            Name = spec.Name!.Trim(),
            Version = version,
            WingmanRevision = Guid.NewGuid().ToString("N"),
            Author = new AppManifestAuthor { Name = "Wingman" },
            Runtime = "sdk",
            Surfaces = spec.Page == true ? new List<string> { "cell", "page" } : new List<string> { "cell" },
            Page = spec.Page == true,
            Sizes = sizes,
            DefaultSize = string.IsNullOrEmpty(spec.DefaultSize) ? sizes.FirstOrDefault() : spec.DefaultSize,
            Settings = spec.Settings?.ToList() ?? new List<AppManifestSettingEntry>(),
        };
        manifest.Capabilities.SensorsRead = Clean(spec.SensorsRead, false);
        manifest.Capabilities.NetFetch = Clean(spec.NetFetch, true);
        manifest.Capabilities.Dispatch = Clean(spec.Dispatch, false);
        manifest.Capabilities.AppData = spec.AppData == true;
        manifest.Capabilities.Config = true;
        // The sandbox serves widget.mjs through the worker code session, which requires this.
        manifest.Capabilities.Code = "worker";
        return manifest;
    }

    private static List<string> Clean(List<string>? items, bool lower) =>
        (items ?? new List<string>()).Select(i => lower ? WingmanWidgetApprovals.NormalizeHost(i) : i.Trim()).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>1.2.3 becomes 1.2.4; anything unparsable restarts at 1.0.1 so the new version still differs.</summary>
    public static string BumpPatch(string version)
    {
        var parts = version.Split('.');
        if (parts.Length == 3 && int.TryParse(parts[0], out var major) && int.TryParse(parts[1], out var minor) && int.TryParse(parts[2], out var patch) && patch < int.MaxValue)
        {
            return $"{major}.{minor}.{patch + 1}";
        }
        return "1.0.1";
    }
}
