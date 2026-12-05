using System.Collections.Generic;
using System.Text.Json;

namespace Nexus.Service.Persistence;

/// <summary>
/// Persisted object types carry a <c>[JsonExtensionData]</c> member named <c>ExtensionData</c> holding the fields a newer
/// build wrote that this one does not know, so a load and save does not drop them (a downgrade then an upgrade keeps them).
/// Three consequences for migrations and copies:
/// a field's absence no longer shows a downgrade, because the newer build's field is kept and a field this build removed
/// on purpose is kept too unless the owning class lists its key in <c>OnDeserialized</c> through <see cref="Drop"/>;
/// a rename must handle a stale key kept under the new name; and a copy of a persisted object made field by field must
/// carry <c>ExtensionData</c> through <see cref="Clone"/> (a test scans for copies that do not).
/// </summary>
internal static class UnknownFields
{
    /// <summary>A copy for a cloned object, so the two never share one dictionary.</summary>
    public static Dictionary<string, JsonElement>? Clone(Dictionary<string, JsonElement>? source) =>
        source is null ? null : new Dictionary<string, JsonElement>(source);

    /// <summary>The kept fields of <paramref name="kept"/> overlaid with those of <paramref name="incoming"/>, so a target's own unknown fields survive a category copy.</summary>
    public static Dictionary<string, JsonElement>? Merge(Dictionary<string, JsonElement>? kept, Dictionary<string, JsonElement>? incoming)
    {
        var merged = Clone(kept);
        if (incoming is null)
        {
            return merged;
        }
        merged ??= new Dictionary<string, JsonElement>(incoming.Count);
        foreach (var (key, value) in incoming)
        {
            merged[key] = value;
        }
        return merged;
    }

    /// <summary>Removes keys this build retired, so they are not kept as unknown forever.</summary>
    public static void Drop(Dictionary<string, JsonElement>? extensionData, params string[] keys)
    {
        if (extensionData is null)
        {
            return;
        }
        foreach (var key in keys)
        {
            extensionData.Remove(key);
        }
    }
}
