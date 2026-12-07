using System;
using System.Collections.Generic;

namespace Nexus.Service.Peripherals.Tryx.Panorama;

/// <summary>The Panorama's built-in wallpapers and which of them a panel holds.</summary>
public static class TryxPresetCatalog
{
    // The Panorama's factory wallpapers: Kanali's RK PresetDefaultSet nameEn values
    // for the 2240x1080 panel. Kanali ships a second PresetDefaultSet with 21
    // "default_NN.mp4.h264_640x480" entries (Sally, Lazybara, ...) - that is a
    // different product's screen; those names do not apply to the Panorama.
    private static readonly (string Id, string Name)[] Known =
    {
        ("default_01", "Cooling delivery"),
        ("default_02", "Migration"),
        ("default_03", "Exo-Ecologie"),
        ("default_04", "Cyber Bunker"),
        ("default_05", "Edge of Dream"),
        ("default_06", "Thermal Energy - Prohibited"),
    };

    // The RK panel's stored-media list arrives asynchronously (pushed on connect,
    // parsed by the transport's drain loop); before it arrives, or on a transport
    // that never reports one, fall back to the panel's minimum factory set so the
    // picker is never empty and never offers a cloud-only preset the panel lacks.
    private const int FallbackPresetCount = 6;

    public static List<(string Id, string Name)> Resolve(IReadOnlyList<string> availableMediaIds)
    {
        var items = new List<(string Id, string Name)>();
        if (availableMediaIds.Count == 0)
        {
            for (var i = 0; i < Known.Length && i < FallbackPresetCount; i++)
            {
                items.Add(Known[i]);
            }
            return items;
        }

        var available = new HashSet<string>(availableMediaIds, StringComparer.Ordinal);
        foreach (var (id, name) in Known)
        {
            if (available.Remove(id))
            {
                items.Add((id, name));
            }
        }
        // A panel-reported default_NN without a catalog name (added by a firmware or
        // cloud update) stays selectable under its raw id rather than disappearing;
        // non-wallpaper entries (start, screensaver) stay hidden.
        var unnamed = new List<string>();
        foreach (var id in available)
        {
            if (id.StartsWith("default_", StringComparison.Ordinal))
            {
                unnamed.Add(id);
            }
        }
        unnamed.Sort(StringComparer.Ordinal);
        foreach (var id in unnamed)
        {
            items.Add((id, id));
        }
        return items;
    }
}
