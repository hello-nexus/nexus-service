using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Service.Lighting.Scene;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>Picks which Linux i2c devices carry bus-less ids and moves saved keys to match; the state settings.json records is the one source of truth.</summary>
public static class SmbusIdSettlement
{
    public enum Outcome
    {
        /// <summary>Nothing to move.</summary>
        None,
        /// <summary>Documents cannot be rewritten yet (profiles not ready, held, swapping): try again on a later list.</summary>
        Deferred,
        Settled,
        /// <summary>A document could not be read whole or backed up: nothing moved, and nothing moves again this run.</summary>
        Failed,
    }

    /// <summary>One service run's settlement state.</summary>
    public sealed class Session
    {
        /// <summary>Moved pairs seen on several devices whose keys are not copied out yet, with every numbered id seen for them; they stay numbered meanwhile.</summary>
        internal readonly Dictionary<string, HashSet<string>> PendingBack = new(StringComparer.Ordinal);
        /// <summary>True once every document was checked against the recorded state this run.</summary>
        internal bool Healed;
        internal bool Failed;
    }

    /// <summary>Runs before anything reads <see cref="RgbDevice.StableId"/>; keys move only from a list read while no detection runs.</summary>
    public static Outcome Apply(IReadOnlyList<RgbDevice> devices, IConfigStore store, LightingSceneStore? scene, ProfileManager? profiles, Session session, bool detecting)
    {
        var state = Snapshot(store);
        var shared = new HashSet<string>(state.Shared, StringComparer.Ordinal);
        shared.UnionWith(session.PendingBack.Keys);
        var newlyShared = OpenRgbSmbusIds.Assign(devices, state.Busless.Keys.ToList(), shared);
        // A pair whose keys never moved stays numbered with no document change, so even a partial list records it.
        var plain = newlyShared.Where(id => !state.Busless.ContainsKey(id)).ToList();
        if (plain.Count > 0)
        {
            store.Update(s => s.Devices.SmbusSharedIds = s.Devices.SmbusSharedIds.Union(plain, StringComparer.Ordinal).ToList());
            shared.UnionWith(plain);
        }
        foreach (var id in newlyShared.Except(plain, StringComparer.Ordinal))
        {
            session.PendingBack[id] = new HashSet<string>(StringComparer.Ordinal);
        }
        foreach (var d in devices)
        {
            if (OpenRgbSmbusIds.BuslessId(d) is { } id && session.PendingBack.TryGetValue(id, out var seen))
            {
                seen.Add(OpenRgbSmbusIds.NumberedId(d));
            }
        }
        profiles?.SmbusPending = session.PendingBack.Keys.ToHashSet(StringComparer.Ordinal);

        if (detecting || session.Failed)
        {
            return Outcome.None;
        }
        var candidates = devices.Select(OpenRgbSmbusIds.BuslessId).OfType<string>()
            .Where(id => !state.Busless.ContainsKey(id) && !shared.Contains(id))
            .Distinct(StringComparer.Ordinal).ToList();
        var forward = SmbusIdMap.For(devices, candidates);
        if (forward.IsEmpty && session.PendingBack.Count == 0 && (session.Healed || state.Busless.Count == 0))
        {
            return Outcome.None;
        }
        if (profiles is null || store.SavingStopped)
        {
            return Outcome.Deferred;
        }

        Outcome outcome;
        Action? afterUnlock;
        lock (profiles.SyncRoot)
        {
            if (!profiles.CanMigrateSmbusIds)
            {
                return Outcome.Deferred;
            }
            outcome = Move(devices, store, scene, profiles, session, Snapshot(store), forward, out afterUnlock);
        }
        afterUnlock?.Invoke();
        if (outcome == Outcome.Failed)
        {
            session.Failed = true;
        }
        profiles.SmbusPending = session.PendingBack.Keys.ToHashSet(StringComparer.Ordinal);
        return outcome;
    }

    /// <summary>The ids an imported file's keys move to on this PC, as a move or a heal would move them; a pair on several of <paramref name="devices"/> keeps its keys.</summary>
    public static SmbusIdMap ImportMap(NexusSettings settings, IReadOnlyList<RgbDevice> devices)
    {
        var heal = SmbusIdMap.Heal(SmbusIdState.Of(settings.Devices));
        var counts = OpenRgbSmbusIds.CountLocationIds(devices);
        var several = heal.Ids.Where(id => counts.GetValueOrDefault(id) > 1).ToList();
        return heal.Merge(SmbusIdMap.For(devices, heal.Ids)).Without(several);
    }

    private static SmbusIdState Snapshot(IConfigStore store)
    {
        SmbusIdState state = default;
        store.Read(s => state = SmbusIdState.Of(s.Devices));
        return state;
    }

    /// <summary>Reads every document once, keeps a copy of each that changes, commits settings.json, then rewrites the rest; a failure before the commit changes nothing.</summary>
    private static Outcome Move(IReadOnlyList<RgbDevice> devices, IConfigStore store, LightingSceneStore? scene, ProfileManager profiles, Session session,
        SmbusIdState state, SmbusIdMap forward, out Action? afterUnlock)
    {
        afterUnlock = null;
        var heal = session.Healed ? SmbusIdMap.Empty : SmbusIdMap.Heal(state).Without(session.PendingBack.Keys);
        // Identical devices cannot be told apart: each device the id now names gets a copy of its keys.
        var copies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, seen) in session.PendingBack.ToList())
        {
            if (!state.Busless.ContainsKey(id))
            {
                session.PendingBack.Remove(id);
                continue;
            }
            if (seen.Count > 0)
            {
                copies[id] = seen.Order(StringComparer.Ordinal).ToList();
            }
        }

        JsonNode? settingsNode = null;
        var unreadable = false;
        store.Read(s =>
        {
            unreadable = s.Unread is not null;
            settingsNode = JsonSerializer.SerializeToNode(s, PersistenceJsonContext.Default.NexusSettings);
        });
        SmbusIdMigration.DropState(settingsNode);
        if (unreadable)
        {
            ServiceLog.Warn("[openrgb] settings.json did not read whole; Linux i2c devices keep their bus-numbered ids");
            return Outcome.Failed;
        }
        var sceneNode = scene is null ? null : JsonSerializer.SerializeToNode(scene.Load(), PersistenceJsonContext.Default.LightingSceneDoc);
        var files = profiles.ReadSmbusProfiles(heal.Merge(SmbusIdMap.Copy(copies)).Merge(forward));

        var numbered = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        SmbusIdMigration.CollectNumbered(settingsNode, forward, numbered);
        SmbusIdMigration.CollectNumbered(sceneNode, forward, numbered);
        foreach (var (_, data) in files)
        {
            var node = JsonSerializer.SerializeToNode(data, PersistenceJsonContext.Default.NexusSettings);
            SmbusIdMigration.DropState(node);
            SmbusIdMigration.CollectNumbered(node, forward, numbered);
        }
        // RAM merges keys saved under several bus numbers, the current one winning; any other pair saved under two may be two devices, one missing on this boot, and stays numbered for good.
        var ambiguous = SmbusIdMigration.Ambiguous(numbered);
        var merged = ambiguous.Where(forward.Merges).ToList();
        ambiguous = ambiguous.Except(merged, StringComparer.Ordinal).ToList();
        foreach (var id in ambiguous)
        {
            OpenRgbSmbusIds.LogSharedOnce(id);
        }
        forward = forward.Without(ambiguous);
        var map = heal.Merge(SmbusIdMap.Copy(copies)).Merge(forward);

        var settingsChanged = SmbusIdMigration.Rewrite(settingsNode, SmbusIdMigration.Unambiguous(map, settingsNode));
        var sceneChanged = sceneNode is not null && SmbusIdMigration.Rewrite(sceneNode, SmbusIdMigration.Unambiguous(map, sceneNode));
        var changedFiles = files.Where(f => SmbusIdMigration.Apply(f.Data, map)).ToList();
        if (!settingsChanged && !sceneChanged && changedFiles.Count == 0 && forward.Ids.Count + copies.Count + ambiguous.Count == 0)
        {
            session.Healed = true;
            return Outcome.None;
        }

        if (settingsChanged)
        {
            store.FlushNow();
        }
        if ((settingsChanged && !SmbusIdMigration.TryKeepBackup(store.SettingsPath))
            || (sceneChanged && !SmbusIdMigration.TryKeepBackup(scene!.DocPath))
            || changedFiles.Any(f => !SmbusIdMigration.TryKeepBackup(f.Path)))
        {
            return Outcome.Failed;
        }

        var committed = store.TryUpdate(s =>
        {
            if (s.Unread is not null)
            {
                return false;
            }
            SmbusIdMigration.Apply(s, map);
            // Replaced, never edited in place: profile reads copy it without the store lock.
            var busless = s.Devices.SmbusBuslessIds.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal);
            foreach (var id in forward.Ids)
            {
                busless[id] = new SmbusMovedId
                {
                    Origin = forward.CurrentOf(id)!,
                    MovedFrom = numbered.TryGetValue(id, out var saved) ? saved.Order(StringComparer.Ordinal).ToList() : null,
                    Ram = forward.Merges(id),
                };
            }
            foreach (var (id, targets) in copies)
            {
                if (busless.TryGetValue(id, out var moved))
                {
                    moved.CopiedTo = [.. targets];
                }
            }
            s.Devices.SmbusBuslessIds = busless;
            s.Devices.SmbusSharedIds = s.Devices.SmbusSharedIds.Union(ambiguous.Concat(copies.Keys), StringComparer.Ordinal).ToList();
            return true;
        });
        if (!committed)
        {
            return Outcome.Failed;
        }
        session.Healed = true;
        session.PendingBack.Clear();
        foreach (var d in devices)
        {
            if (OpenRgbSmbusIds.BuslessId(d) is { } id && forward.Ids.Contains(id))
            {
                d.DropsBusNumber = true;
            }
        }
        if (forward.Ids.Count > 0)
        {
            ServiceLog.Info($"[openrgb] {forward.Ids.Count} Linux i2c device(s) now keyed without their /dev/i2c bus number");
        }
        foreach (var id in merged)
        {
            OpenRgbSmbusIds.LogMergedOnce(id, forward.CurrentOf(id)!);
        }
        foreach (var (id, targets) in copies)
        {
            OpenRgbSmbusIds.LogOnce("copied:" + id, $"[openrgb] {id} now names {targets.Count} devices; each got a copy of its saved settings under its bus-numbered id");
        }

        // Until settings.json is on disk the other files keep their keys; each heals when next read.
        if (!store.TryFlushNow())
        {
            ServiceLog.Warn("[openrgb] settings.json did not save; files with Linux i2c ids move when next read");
            return Outcome.Settled;
        }
        foreach (var (path, data) in changedFiles)
        {
            profiles.WriteSmbusProfile(path, data);
        }
        if (sceneChanged)
        {
            afterUnlock = () => SmbusIdMigration.ApplyToScene(scene, map, backup: false);
        }
        return Outcome.Settled;
    }
}
