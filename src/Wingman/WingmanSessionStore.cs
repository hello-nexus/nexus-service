using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Persistence;
using Nexus.Service.Widgets.Wingman;

namespace Nexus.Service.Wingman;

/// <summary>
/// One Wingman session per widget or lighting effect, keyed by the widget id or <c>effect-&lt;id&gt;</c>,
/// each its own capped stream file under the Wingman data folder. A session that has not created its
/// widget or effect yet is a draft (<c>draft-</c> or <c>draft-effect-</c> plus a client-chosen token);
/// the exchange that saves its first item moves it onto that item's key.
/// The history a provider sees for an ask is only the asked session's own exchanges.
/// </summary>
public sealed partial class WingmanSessionStore
{
    public const string DraftPrefix = "draft-";
    public const string EffectDraftPrefix = "draft-effect-";
    public const string EffectPrefix = "effect-";
    private static readonly TimeSpan DraftMaxAge = TimeSpan.FromDays(7);
    private const string MigratedMarker = ".migrated";

    private readonly string _dir;
    private readonly WingmanStreamStore _main;
    private readonly object _lock = new();
    private readonly Dictionary<string, WingmanStreamStore> _stores = new(StringComparer.Ordinal);
    private bool _migrated;
    private readonly Dictionary<string, string> _attached = new(StringComparer.Ordinal);
    // Items removed since this process started. Their stores stay closed until Reset, so a write that raced
    // the delete cannot bring the session back. In memory only: a restart has no racing writer, and the files are gone.
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);

    public WingmanSessionStore(WingmanStreamStore main)
        : this(Path.Combine(NexusDataPaths.NexusRoot(), "wingman", "sessions"), main)
    {
    }

    public WingmanSessionStore(string directory, WingmanStreamStore main)
    {
        _dir = directory;
        _main = main;
    }

    [GeneratedRegex("^draft-[A-Za-z0-9]{8,64}\\z")]
    private static partial Regex WidgetDraftPattern();

    [GeneratedRegex("^draft-effect-[A-Za-z0-9]{8,64}\\z")]
    private static partial Regex EffectDraftPattern();

    public static bool IsWidgetDraft(string key) => WidgetDraftPattern().IsMatch(key);

    public static bool IsEffectDraft(string key) => EffectDraftPattern().IsMatch(key);

    public static bool IsDraft(string key) => IsWidgetDraft(key) || IsEffectDraft(key);

    public static string EffectKey(string effectId) => EffectPrefix + effectId;

    public static bool IsEffectKey(string key) =>
        key.StartsWith(EffectPrefix, StringComparison.Ordinal) && CustomEffectStore.IsValidId(key[EffectPrefix.Length..]);

    public static string? EffectIdOf(string key) => IsEffectKey(key) ? key[EffectPrefix.Length..] : null;

    public static bool IsWidgetKey(string key) =>
        WingmanWidgetIds.IsWingmanId(key) && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    /// <summary>A key this store accepts: a Wingman widget id, a lighting effect key, or a draft token. Never a path.</summary>
    public static bool IsValidKey(string? key) =>
        key is not null && (IsDraft(key) || IsWidgetKey(key) || IsEffectKey(key));

    /// <summary>Which session kind a key represents: Chat for the main stream (null), Effect for lighting effect keys and drafts, Widget otherwise.</summary>
    public static WingmanSessionKind KindOf(string? key) => key switch
    {
        null => WingmanSessionKind.Chat,
        _ when IsEffectKey(key) || IsEffectDraft(key) => WingmanSessionKind.Effect,
        _ => WingmanSessionKind.Widget,
    };

    /// <summary>The session's stream; empty when nothing was said in it yet.</summary>
    public WingmanStreamStore Get(string key)
    {
        if (!IsValidKey(key))
        {
            throw new ArgumentException("Not a session key.", nameof(key));
        }
        lock (_lock)
        {
            if (!_stores.TryGetValue(key, out var store))
            {
                store = new WingmanStreamStore(PathFor(key));
                if (_removed.Contains(key))
                {
                    store.Close();
                }
                _stores[key] = store;
            }
            return store;
        }
    }

    /// <summary>The key a session now lives under: a draft that saved a widget or lighting effect answers with that
    /// item's session key, so a client that never saw the answer still finds its conversation. Any other key is its own.</summary>
    public string ResolveKey(string key)
    {
        lock (_lock)
        {
            return _attached.TryGetValue(key, out var targetKey) ? targetKey : key;
        }
    }

    private string PathFor(string key) => Path.Combine(_dir, key + ".json");

    /// <summary>Deletes a session and refuses writes to it until <see cref="Reset"/>. A no-op for an item that
    /// never had one, apart from the refusal.</summary>
    public void Remove(string key)
    {
        if (!IsValidKey(key))
        {
            return;
        }
        lock (_lock)
        {
            if (!IsDraft(key))
            {
                _removed.Add(key);
            }
            DropAliasesTo(key);
            if (_stores.Remove(key, out var store))
            {
                store.Close();
            }
            else
            {
                new WingmanStreamStore(PathFor(key)).Clear();
            }
        }
    }

    /// <summary>Starts a session key with an empty, writable session: for a widget or effect created under an id an earlier one used.</summary>
    public void Reset(string key)
    {
        if (!IsValidKey(key))
        {
            return;
        }
        lock (_lock)
        {
            _removed.Remove(key);
            DropAliasesTo(key);
            if (_stores.Remove(key, out var store))
            {
                store.Close();
            }
            new WingmanStreamStore(PathFor(key)).Clear();
        }
    }

    private void DropAliasesTo(string targetKey)
    {
        foreach (var draft in _attached.Where(a => a.Value == targetKey).Select(a => a.Key).ToList())
        {
            _attached.Remove(draft);
        }
    }

    /// <summary>The ids of widgets this exchange created, in call order, without repeats.</summary>
    public static List<string> CreatedWidgetIds(WingmanExchange exchange) => WidgetIdsWritten(exchange, createOnly: true);

    /// <summary>The ids of widgets this exchange created or updated, in call order, without repeats.</summary>
    public static List<string> WrittenWidgetIds(WingmanExchange exchange) => WidgetIdsWritten(exchange, createOnly: false);

    private static List<string> WidgetIdsWritten(WingmanExchange exchange, bool createOnly)
    {
        var ids = new List<string>();
        foreach (var action in exchange.Actions)
        {
            if (!action.Ok || !(action.Tool == "create_widget" || (!createOnly && action.Tool == "update_widget")))
            {
                continue;
            }
            var id = IdFromAction(action);
            if (id is not null && !ids.Contains(id))
            {
                ids.Add(id);
            }
        }
        return ids;
    }

    /// <summary>The write tools answer <c>{"ok":true,"id":"..."</c> and the recorded summary keeps that start, so
    /// the id is read from there first; create_widget's optional slug and update_widget's id are the fallback.</summary>
    private static string? IdFromAction(WingmanAction action)
    {
        var fromSummary = SummaryId().Match(action.Summary);
        if (fromSummary.Success && WingmanWidgetIds.IsWingmanId(fromSummary.Groups[1].Value))
        {
            return fromSummary.Groups[1].Value;
        }
        if (action.Args.ValueKind == System.Text.Json.JsonValueKind.Object
            && action.Args.TryGetProperty("id", out var arg)
            && arg.ValueKind == System.Text.Json.JsonValueKind.String
            && arg.GetString() is { Length: > 0 } text)
        {
            var id = WingmanWidgetIds.IsWingmanId(text) ? text : WingmanWidgetIds.MakeId(text);
            return WingmanWidgetIds.IsWingmanId(id) ? id : null;
        }
        return null;
    }

    [GeneratedRegex("\"id\"\\s*:\\s*\"([^\"]+)\"")]
    private static partial Regex SummaryId();

    /// <summary>The ids of lighting effects this exchange saved via create_lighting_effect, without repeats:
    /// newly created effects first (in call order), then replaced effects (in call order) as fallback.</summary>
    public static List<string> CreatedEffectIds(WingmanExchange exchange)
    {
        var created = new List<string>();
        var replaced = new List<string>();
        foreach (var action in exchange.Actions)
        {
            if (!action.Ok || action.Tool != "create_lighting_effect")
            {
                continue;
            }
            if (EffectSaveFromSummary(action.Summary) is not { } saved)
            {
                continue;
            }
            if (saved.Created)
            {
                if (!created.Contains(saved.Id))
                {
                    created.Add(saved.Id);
                }
            }
            else if (!replaced.Contains(saved.Id))
            {
                replaced.Add(saved.Id);
            }
        }
        foreach (var id in replaced)
        {
            if (!created.Contains(id))
            {
                created.Add(id);
            }
        }
        return created;
    }

    /// <summary>Parses a create_lighting_effect save reply (<c>{"ok":true,"key":"custom:&lt;id&gt;"...}</c>); guide lookups
    /// start with plain text and are rejected. Falls back to an anchored prefix check when Summarize truncated a trailing note.</summary>
    internal static (string Id, bool Created)? EffectSaveFromSummary(string? summary)
    {
        if (string.IsNullOrEmpty(summary) || summary[0] != '{')
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(summary);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
                && doc.RootElement.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String
                && key.GetString() is { } keyText
                && keyText.StartsWith(ShaderLibrary.CustomPrefix, StringComparison.Ordinal))
            {
                var id = keyText[ShaderLibrary.CustomPrefix.Length..];
                if (!CustomEffectStore.IsValidId(id))
                {
                    return null;
                }
                var isCreated = !doc.RootElement.TryGetProperty("status", out var status)
                    || status.ValueKind != JsonValueKind.String
                    || string.Equals(status.GetString(), "created", StringComparison.Ordinal);
                return (id, isCreated);
            }
            return null;
        }
        catch (JsonException)
        {
            var match = SummaryCustomKey().Match(summary);
            if (!match.Success || !CustomEffectStore.IsValidId(match.Groups[1].Value))
            {
                return null;
            }
            var isCreated = !summary.Contains("\"status\":\"replaced\"", StringComparison.Ordinal);
            return (match.Groups[1].Value, isCreated);
        }
    }

    [GeneratedRegex("^\\{\"ok\"\\s*:\\s*true\\s*,\\s*\"key\"\\s*:\\s*\"custom:([a-z0-9]{1,32})\"(?=[,}])")]
    private static partial Regex SummaryCustomKey();

    /// <summary>Moves a draft session onto the widget or lighting effect its newest exchange saved (the first one, when it
    /// saved several). Returns the target session key, or null when the exchange saved nothing matching the draft kind.</summary>
    public string? AttachDraft(string draftKey, WingmanExchange exchange, Func<string, bool> exists)
    {
        // One lock for the check, the merge and the alias: a delete cannot slip between them.
        lock (_lock)
        {
            var candidates = IsEffectDraft(draftKey)
                ? CreatedEffectIds(exchange).Select(EffectKey)
                : IsWidgetDraft(draftKey)
                    ? CreatedWidgetIds(exchange)
                    : Enumerable.Empty<string>();
            var created = candidates.FirstOrDefault(key => !_removed.Contains(key) && exists(key));
            if (created is null)
            {
                return null;
            }
            Get(created).MergeMany(Get(draftKey).Recent(WingmanStreamStore.MaxExchanges));
            Remove(draftKey);
            _attached[draftKey] = created;
            return created;
        }
    }

    /// <summary>Splits the old shared widget history into per-widget sessions, once. Each past exchange goes to
    /// every existing widget its tool calls created or updated; exchanges that touched none are left out.
    /// The shared stream is only read, never changed. A marker file is written after every session is
    /// written, and a re-run skips exchanges a session already holds, so an interrupted run is safe to repeat.
    /// Also drops drafts nobody attached for a week.</summary>
    public void EnsureMigrated(Func<string, bool> widgetExists)
    {
        lock (_lock)
        {
            if (_migrated)
            {
                return;
            }
            var marker = Path.Combine(_dir, MigratedMarker);
            try
            {
                Directory.CreateDirectory(_dir);
                PruneDrafts();
                if (File.Exists(marker))
                {
                    _migrated = true;
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"cannot prepare {_dir}: {ex.Message}");
                return;
            }
            var (all, _) = _main.Page(WingmanStreamStore.MaxExchanges, null);
            var perWidget = new Dictionary<string, List<WingmanExchange>>(StringComparer.Ordinal);
            foreach (var exchange in all)
            {
                foreach (var id in WrittenWidgetIds(exchange).Where(widgetExists))
                {
                    if (!perWidget.TryGetValue(id, out var list))
                    {
                        perWidget[id] = list = new List<WingmanExchange>();
                    }
                    list.Add(exchange);
                }
            }
            foreach (var (id, exchanges) in perWidget)
            {
                Get(id).MergeMany(exchanges);
            }
            try
            {
                File.WriteAllText(marker, "1");
                _migrated = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"cannot write {marker}: {ex.Message}");
            }
        }
    }

    private void PruneDrafts()
    {
        foreach (var file in Directory.EnumerateFiles(_dir, DraftPrefix + "*"))
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > DraftMaxAge)
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"cannot prune {file}: {ex.Message}");
            }
        }
    }

    private static void Log(string message) => Nexus.Service.Platform.ServiceLog.Warn("[wingman] " + message);
}
