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

/// <summary>
/// Moves saved keys from bus-numbered Linux i2c device ids to the bus-less ids (<see cref="OpenRgbSmbusIds"/>):
/// settings.json, every profile file, the 3D scene and an imported profile file. It rewrites every property name and
/// string value in the document, so a ":zN", ":segN" or "-N" suffixed key moves with its device. Idempotent: a
/// rewritten document holds no mappable id. Where an old and a new key meet, an existing bus-less key wins, then the
/// key of the bus number the device has on this boot.
/// </summary>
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

        List<(string Key, string Mapped, int Rank, JsonNode? Value)>? entries = null;
        foreach (var (key, value) in o)
        {
            var mapped = map.Rewrite(key, out var fromLive);
            if (entries is null && ReferenceEquals(mapped, key))
            {
                continue;
            }
            entries ??= o.TakeWhile(kv => kv.Key != key).Select(kv => (kv.Key, kv.Key, 0, kv.Value)).ToList();
            entries.Add((key, mapped, ReferenceEquals(mapped, key) ? 0 : fromLive ? 1 : 2, value));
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
        foreach (var p in info.Properties)
        {
            if (changedSections.Contains(p.Name) && p.Get is { } get && p.Set is { } set)
            {
                set(doc, get(migrated));
            }
        }
        return true;
    }

    /// <summary>The imported file's text with its ids moved, or the text as given when it does not parse or holds none.</summary>
    public static string ApplyText(string json, SmbusIdMap map)
    {
        if (!map.MightMatch(json))
        {
            return json;
        }
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return json;
        }
        return Rewrite(node, map) ? node!.ToJsonString() : json;
    }

    /// <summary>An imported file's wiring with its ids moved.</summary>
    public static DeviceWiring? Apply(DeviceWiring? wiring, SmbusIdMap map)
    {
        if (wiring is null || map.IsEmpty)
        {
            return wiring;
        }
        var node = JsonSerializer.SerializeToNode(wiring, PersistenceJsonContext.Default.DeviceWiring);
        return Rewrite(node, map) ? node.Deserialize(PersistenceJsonContext.Default.DeviceWiring) : wiring;
    }

    /// <summary>Migrates the live settings, keeping a copy of settings.json first. Skips a store that stopped saving or holds sections it could not read.</summary>
    public static bool ApplyToStore(IConfigStore store, SmbusIdMap map)
    {
        if (map.IsEmpty || store.SavingStopped)
        {
            return false;
        }
        var needed = false;
        store.Read(s => needed = s.Unread is null && Rewrite(JsonSerializer.SerializeToNode(s, PersistenceJsonContext.Default.NexusSettings), map));
        if (!needed)
        {
            return false;
        }
        store.FlushNow();
        if (!TryKeepBackup(store.SettingsPath))
        {
            return false;
        }
        var changed = store.TryUpdate(s => Apply(s, map));
        if (changed)
        {
            ServiceLog.Info("[openrgb] moved saved settings from bus-numbered i2c device ids to bus-less ids");
        }
        return changed;
    }

    /// <summary>Migrates the 3D scene's bindings, keeping a copy of lighting-scene.json first.</summary>
    public static bool ApplyToScene(LightingSceneStore? scene, SmbusIdMap map)
    {
        if (scene is null || map.IsEmpty)
        {
            return false;
        }
        lock (Nexus.Service.Routes.LightingSceneRoutes.SceneWriteLock)
        {
            var info = PersistenceJsonContext.Default.LightingSceneDoc;
            var node = JsonSerializer.SerializeToNode(scene.Load(), info);
            if (!Rewrite(node, map) || !TryKeepBackup(scene.DocPath))
            {
                return false;
            }
            scene.Save(node.Deserialize(info)!);
            ServiceLog.Info("[openrgb] moved 3D scene bindings from bus-numbered i2c device ids to bus-less ids");
            return true;
        }
    }

    /// <summary>
    /// Copies <paramref name="path"/> next to itself before a migration rewrites it. True when the copy exists or
    /// there is no file; false (logged) when the copy failed, so the caller leaves the file alone.
    /// </summary>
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
