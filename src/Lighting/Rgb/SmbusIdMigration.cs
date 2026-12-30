using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Service.Lighting.Scene;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>Moves saved bus-numbered Linux i2c keys, suffixed ones included, to bus-less ids; a moved key beats a bus-less key already there.</summary>
public static class SmbusIdMigration
{
    /// <summary>Rewrites <paramref name="node"/> in place; true when anything changed.</summary>
    public static bool Rewrite(JsonNode? node, SmbusIdMap map)
    {
        if (map.IsEmpty)
        {
            return false;
        }
        return node switch
        {
            JsonObject o => RewriteObject(o, map),
            JsonArray a => RewriteArray(a, map),
            _ => false,
        };
    }

    private static bool RewriteObject(JsonObject o, SmbusIdMap map)
    {
        var changed = false;
        foreach (var (key, value) in o.ToList())
        {
            if (AsString(value) is { } text)
            {
                var mapped = map.Rewrite(text);
                if (!ReferenceEquals(mapped, text))
                {
                    o[key] = JsonValue.Create(mapped);
                    changed = true;
                }
            }
            else
            {
                changed |= Rewrite(value, map);
            }
        }

        // Moved keys rank by bus number (current first); a key already there ranks last.
        List<(string Key, string Mapped, int Rank, JsonNode? Value)>? entries = null;
        foreach (var (key, value) in o)
        {
            var mapped = map.Rewrite(key);
            if (entries is null && ReferenceEquals(mapped, key))
            {
                continue;
            }
            entries ??= o.TakeWhile(kv => kv.Key != key).Select(kv => (kv.Key, kv.Key, 2, kv.Value)).ToList();
            entries.Add((key, mapped, ReferenceEquals(mapped, key) ? 2 : map.Rank(key), value));
        }
        if (entries is null)
        {
            return changed;
        }
        var winner = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            if (!winner.TryGetValue(entries[i].Mapped, out var best) || entries[i].Rank < entries[best].Rank)
            {
                winner[entries[i].Mapped] = i;
            }
        }
        o.Clear();
        for (var i = 0; i < entries.Count; i++)
        {
            if (winner[entries[i].Mapped] == i)
            {
                o[entries[i].Mapped] = entries[i].Value;
            }
        }
        return true;
    }

    private static bool RewriteArray(JsonArray a, SmbusIdMap map)
    {
        var changed = false;
        HashSet<string>? seen = null;
        for (var i = 0; i < a.Count; i++)
        {
            if (AsString(a[i]) is not { } text)
            {
                changed |= Rewrite(a[i], map);
                continue;
            }
            var mapped = map.Rewrite(text);
            if (ReferenceEquals(mapped, text))
            {
                continue;
            }
            // A list of ids keeps one of each.
            seen ??= a.Select(AsString).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (seen.Contains(mapped))
            {
                a.RemoveAt(i--);
            }
            else
            {
                a[i] = JsonValue.Create(mapped);
                seen.Add(mapped);
            }
            changed = true;
        }
        return changed;
    }

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>Adds every mappable bus-numbered id in <paramref name="node"/>, keys and values, as bus-less id to numbered ids.</summary>
    public static void CollectNumbered(JsonNode? node, SmbusIdMap map, Dictionary<string, HashSet<string>> into)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o)
                {
                    map.CollectNumbered(key, into);
                    CollectNumbered(value, map, into);
                }
                break;
            case JsonArray a:
                foreach (var item in a)
                {
                    CollectNumbered(item, map, into);
                }
                break;
            default:
                if (AsString(node) is { } text)
                {
                    map.CollectNumbered(text, into);
                }
                break;
        }
    }
    /// <summary>The bus-less ids <paramref name="numbered"/> shows saved under more than one bus number; every move leaves these numbered.</summary>
    /// <summary>The bus-less ids <paramref name="numbered"/> shows saved under more than one bus number.</summary>
    public static List<string> Ambiguous(Dictionary<string, HashSet<string>> numbered) =>
        numbered.Where(kv => kv.Value.Count > 1).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();

    /// <summary><paramref name="map"/> without the pairs <paramref name="docs"/> hold under more than one bus number.</summary>
    public static SmbusIdMap Unambiguous(SmbusIdMap map, params JsonNode?[] docs)
    {
        if (map.IsEmpty)
        {
            return map;
        }
        var numbered = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var doc in docs)
        {
            CollectNumbered(doc, map, numbered);
        }
        return map.Without(Ambiguous(numbered).Where(id => !map.Merges(id)));
    }

    /// <summary>Removes the recorded Linux i2c id state from a serialized settings document: it names ids on purpose, so no move reads or rewrites it.</summary>
    public static void DropState(JsonNode? settings)
    {
        if (settings?["devices"] is JsonObject devices)
        {
            devices.Remove("smbusBuslessIds");
            devices.Remove("smbusSharedIds");
        }
    }

    /// <summary>Rewrites a settings or profile document in place, top-level section by section; true when anything changed. A document with sections that did not read is left alone.</summary>
    public static bool Apply(NexusSettings doc, SmbusIdMap map)
    {
        if (map.IsEmpty || doc.Unread is not null)
        {
            return false;
        }
        var info = PersistenceJsonContext.Default.NexusSettings;
        if (JsonSerializer.SerializeToNode(doc, info) is not JsonObject node)
        {
            return false;
        }
        DropState(node);
        map = Unambiguous(map, node);
        var changedSections = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in node.ToList())
        {
            if (Rewrite(value, map))
            {
                changedSections.Add(name);
            }
        }
        if (changedSections.Count == 0)
        {
            return false;
        }
        var migrated = node.Deserialize(info)!;
        migrated.Devices.SmbusBuslessIds = doc.Devices.SmbusBuslessIds;
        migrated.Devices.SmbusSharedIds = doc.Devices.SmbusSharedIds;
        foreach (var p in info.Properties)
        {
            if (changedSections.Contains(p.Name) && p.Get is { } get && p.Set is { } set)
            {
                set(doc, get(migrated));
            }
        }
        return true;
    }

    /// <summary>An imported file's profile text and wiring with their ids moved; text that does not parse, and a pair the two hold under two bus numbers, stay as given.</summary>
    public static (string Json, DeviceWiring? Wiring) ApplyImport(string json, DeviceWiring? wiring, SmbusIdMap map)
    {
        if (map.IsEmpty || (!map.MightMatch(json) && wiring is null))
        {
            return (json, wiring);
        }
        JsonNode? profile = null;
        if (map.MightMatch(json))
        {
            try
            {
                profile = JsonNode.Parse(json);
            }
            catch (JsonException)
            {
            }
        }
        var wiringNode = wiring is null ? null : JsonSerializer.SerializeToNode(wiring, PersistenceJsonContext.Default.DeviceWiring);
        map = Unambiguous(map, profile, wiringNode);
        var outJson = profile is not null && Rewrite(profile, map) ? profile.ToJsonString() : json;
        var outWiring = wiringNode is not null && Rewrite(wiringNode, map) ? wiringNode.Deserialize(PersistenceJsonContext.Default.DeviceWiring) : wiring;
        return (outJson, outWiring);
    }

    /// <summary>Migrates the 3D scene's bindings, keeping a copy of lighting-scene.json first unless the caller kept one; false when they needed it and the copy failed.</summary>
    public static bool ApplyToScene(LightingSceneStore? scene, SmbusIdMap map, bool backup = true)
    {
        if (scene is null || map.IsEmpty)
        {
            return true;
        }
        lock (Nexus.Service.Routes.LightingSceneRoutes.SceneWriteLock)
        {
            var info = PersistenceJsonContext.Default.LightingSceneDoc;
            var node = JsonSerializer.SerializeToNode(scene.Load(), info);
            if (!Rewrite(node, Unambiguous(map, node)))
            {
                return true;
            }
            if (backup && !TryKeepBackup(scene.DocPath))
            {
                return false;
            }
            scene.Save(node.Deserialize(info)!);
            ServiceLog.Info("[openrgb] moved 3D scene bindings to the current Linux i2c device ids");
            return true;
        }
    }

    /// <summary><see cref="TryKeepBackup"/> unless the file already has a copy, for a read that heals a file each time it is read.</summary>
    public static bool TryKeepFirstBackup(string path) => File.Exists(path + ".pre-smbus-ids") || TryKeepBackup(path);

    /// <summary>Copies <paramref name="path"/> next to itself before a rewrite; false (logged) when the copy failed, so the caller leaves the file alone.</summary>
    public static bool TryKeepBackup(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return true;
            }
            var backup = path + ".pre-smbus-ids";
            if (File.Exists(backup))
            {
                backup += "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
            }
            File.Copy(path, backup, overwrite: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServiceLog.Warn($"[openrgb] could not keep a copy of {Path.GetFileName(path)} ({ex.Message}); its i2c device ids stay bus-numbered");
            return false;
        }
    }
}
