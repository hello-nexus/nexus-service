using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Lighting.Scene;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>Picks which Linux i2c devices carry bus-less ids: only pairs a settled detection showed on one device, after their saved keys moved.</summary>
public static class SmbusIdSettlement
{
    public enum Outcome
    {
        /// <summary>Nothing to move.</summary>
        None,
        /// <summary>Documents cannot be rewritten yet (profiles not ready, held, swapping): try again on a later list.</summary>
        Deferred,
        Settled,
        /// <summary>A document could not be read whole or backed up: the pairs stay numbered for this run.</summary>
        Failed,
    }

    /// <summary>Runs before anything reads <see cref="RgbDevice.StableId"/>; settings.json is written last because it records the pairs as moved.</summary>
    public static Outcome Apply(IReadOnlyList<RgbDevice> devices, IConfigStore store, LightingSceneStore? scene, ProfileManager? profiles, bool settled)
    {
        var state = store.Load().Devices;
        var busless = state.SmbusBuslessIds.ToHashSet(StringComparer.Ordinal);
        var shared = state.SmbusSharedIds.ToHashSet(StringComparer.Ordinal);
        var newlyShared = OpenRgbSmbusIds.Assign(devices, busless, shared);
        if (newlyShared.Count > 0)
        {
            store.Update(s => s.Devices.SmbusSharedIds = s.Devices.SmbusSharedIds.Union(newlyShared, StringComparer.Ordinal).ToList());
            shared.UnionWith(newlyShared);
        }
        if (!settled)
        {
            return Outcome.None;
        }
        var candidates = devices.Select(OpenRgbSmbusIds.BuslessId).OfType<string>()
            .Where(id => !busless.Contains(id) && !shared.Contains(id))
            .Distinct(StringComparer.Ordinal).ToList();
        var map = SmbusIdMap.For(devices, candidates);
        if (map.IsEmpty)
        {
            return Outcome.None;
        }
        if (profiles is null || !profiles.CanMigrateSmbusIds || store.SavingStopped)
        {
            return Outcome.Deferred;
        }

        // Every document first: a pair saved under two bus numbers may be two devices, one missing on this boot.
        var numbered = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var unreadable = false;
        store.Read(s =>
        {
            unreadable = s.Unread is not null;
            SmbusIdMigration.CollectNumbered(JsonSerializer.SerializeToNode(s, PersistenceJsonContext.Default.NexusSettings), map, numbered);
        });
        if (unreadable)
        {
            ServiceLog.Warn("[openrgb] settings.json did not read whole; Linux i2c devices keep their bus-numbered ids");
            return Outcome.Failed;
        }
        if (scene is not null)
        {
            SmbusIdMigration.CollectNumbered(JsonSerializer.SerializeToNode(scene.Load(), PersistenceJsonContext.Default.LightingSceneDoc), map, numbered);
        }
        profiles.CollectSmbusNumbered(map, numbered);
        var ambiguous = SmbusIdMigration.Ambiguous(numbered);
        foreach (var id in ambiguous)
        {
            OpenRgbSmbusIds.LogSharedOnce(id);
        }
        map = map.Without(ambiguous);

        if (!map.IsEmpty && (profiles.MigrateSmbusIds(map).Failed || !SmbusIdMigration.ApplyToScene(scene, map)))
        {
            return Outcome.Failed;
        }
        var settingsNeeded = false;
        store.Read(s => settingsNeeded = SmbusIdMigration.Rewrite(JsonSerializer.SerializeToNode(s, PersistenceJsonContext.Default.NexusSettings), map));
        if (settingsNeeded)
        {
            store.FlushNow();
            if (!SmbusIdMigration.TryKeepBackup(store.SettingsPath))
            {
                return Outcome.Failed;
            }
        }
        var moved = map.Ids.ToList();
        var committed = store.TryUpdate(s =>
        {
            if (s.Unread is not null)
            {
                return false;
            }
            SmbusIdMigration.Apply(s, map);
            s.Devices.SmbusBuslessIds = s.Devices.SmbusBuslessIds.Union(moved, StringComparer.Ordinal).ToList();
            s.Devices.SmbusSharedIds = s.Devices.SmbusSharedIds.Union(ambiguous, StringComparer.Ordinal).ToList();
            return true;
        });
        if (!committed)
        {
            return Outcome.Failed;
        }
        if (moved.Count > 0)
        {
            ServiceLog.Info($"[openrgb] {moved.Count} Linux i2c device(s) now keyed without their /dev/i2c bus number");
        }
        var movedSet = moved.ToHashSet(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            if (OpenRgbSmbusIds.BuslessId(d) is { } id && movedSet.Contains(id))
            {
                d.DropsBusNumber = true;
            }
        }
        return Outcome.Settled;
    }

    /// <summary>The pairs an imported file's keys move to: bus-less on this PC and on one live device.</summary>
    public static SmbusIdMap ImportMap(IReadOnlyList<RgbDevice> devices, NexusSettings settings) =>
        SmbusIdMap.For(devices, settings.Devices.SmbusBuslessIds.Except(settings.Devices.SmbusSharedIds, StringComparer.Ordinal));
}
