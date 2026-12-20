using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Service.Serialization;

namespace Nexus.Service.Persistence;

/// <summary>
/// Top-level sections of a settings or profile file that this build could not read. The document holds their defaults
/// in memory, and the file keeps what it had: <see cref="Splice"/> puts each one's original text back on every save
/// until the section differs from what the load left in memory, which means something changed it on purpose.
/// </summary>
internal sealed class UnreadSections
{
    private sealed class Entry(string raw)
    {
        public string Raw { get; } = raw;

        /// <summary>The section's serialized form right after the load, once the load-time migrations ran; "" when it serializes to nothing.</summary>
        public string? Baseline { get; set; }
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public int Count => _entries.Count;

    public IEnumerable<string> Names => _entries.Keys;

    /// <summary>Null when nothing is kept. A bad schema version is not kept: the file is stamped current on save, and a stale stamp would only repeat the failure.</summary>
    public static UnreadSections? From(IEnumerable<SectionFailure> failures)
    {
        UnreadSections? result = null;
        foreach (var failure in failures)
        {
            if (failure.Name == "schemaVersion")
            {
                continue;
            }
            (result ??= new UnreadSections())._entries[failure.Name] = new Entry(failure.Raw);
        }
        return result;
    }

    /// <summary>Records each section's current form as the unchanged state. Call once the load-time migrations are done and before anything else edits the document.</summary>
    public void EnsureBaselines(NexusSettings doc)
    {
        if (_entries.Values.All(e => e.Baseline is not null))
        {
            return;
        }
        var root = JsonNode.Parse(JsonSerializer.Serialize(doc, PersistenceJsonContext.Default.NexusSettings))!.AsObject();
        foreach (var (name, entry) in _entries)
        {
            entry.Baseline ??= root[name]?.ToJsonString() ?? "";
        }
    }

    /// <summary>The document's JSON with every unchanged unread section back as the file wrote it. A section that changed is written as the document has it and is no longer kept.</summary>
    public string Splice(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var resolved = new List<string>();
        foreach (var (name, entry) in _entries)
        {
            var current = root[name]?.ToJsonString() ?? "";
            entry.Baseline ??= current;
            if (current == entry.Baseline)
            {
                root[name] = JsonNode.Parse(entry.Raw);
            }
            else
            {
                resolved.Add(name);
            }
        }
        foreach (var name in resolved)
        {
            _entries.Remove(name);
        }
        using var stream = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            root.WriteTo(writer);
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}

/// <summary>The one way to turn a settings or profile document into file text, so unread sections ride along.</summary>
internal static class PersistedJson
{
    public static string Serialize(NexusSettings doc)
    {
        var json = JsonSerializer.Serialize(doc, PersistenceJsonContext.Default.NexusSettings);
        return doc.Unread is { Count: > 0 } unread ? unread.Splice(json) : json;
    }
}
