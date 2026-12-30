using System;
using System.Collections.Generic;
using Nexus.Service.Models.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;

namespace Nexus.Service.Panel;

/// <summary>
/// Named snapshots of the desktop dashboard, with the same model as
/// <see cref="PanelPresets"/>: the live <see cref="PanelSettings.DashboardLayout"/>
/// is the active preset's working copy, captured back into it when the user
/// switches away or saves a new preset.
/// </summary>
public static class DashboardPresets
{
    public const int Cap = PanelPresets.Cap;

    public static DashboardPresetsResponse ToResponse(PanelSettings panel) => new()
    {
        Presets = panel.DashboardPresets?.ConvertAll(p => new DashboardPresetDto { Id = p.Id, Name = p.Name }) ?? new(),
        ActiveId = panel.DashboardActivePresetId,
        Seeded = panel.DashboardPresets is not null,
    };

    /// <summary>Stores the starter set once; false when presets already exist. Blank names are dropped and the set is capped.</summary>
    public static bool Seed(PanelSettings panel, IEnumerable<DashboardPreset> seeds)
    {
        if (panel.DashboardPresets is not null)
            return false;
        var presets = new List<DashboardPreset>();
        foreach (var seed in seeds)
        {
            var name = (seed.Name ?? "").Trim();
            if (name.Length == 0 || presets.Count >= Cap)
                continue;
            presets.Add(new DashboardPreset { Id = NewId(), Name = name, Layout = PanelPresets.CloneLayout(seed.Layout) });
        }
        panel.DashboardPresets = presets;
        panel.DashboardActivePresetId = presets.Count > 0 ? presets[0].Id : null;
        return true;
    }

    /// <summary>Saves the live layout as a new active preset, or with <paramref name="fresh"/> the clean-install starter dashboard, which also replaces the live layout; false at <see cref="Cap"/>.</summary>
    public static bool Create(PanelSettings panel, string name, bool fresh = false)
    {
        panel.DashboardPresets ??= new List<DashboardPreset>();
        if (panel.DashboardPresets.Count >= Cap)
            return false;
        fresh = PresetListRules.StartsFresh(fresh, HasActive(panel));
        CaptureActive(panel);
        if (fresh)
            panel.DashboardLayout = PanelLayoutDefaults.ForSurface(PanelSurfaces.Desktop);
        SaveLive(panel, name);
        return true;
    }

    /// <summary>Saves the live layout as a new preset and makes it active.</summary>
    private static void SaveLive(PanelSettings panel, string name)
    {
        var preset = new DashboardPreset { Id = NewId(), Name = name, Layout = PanelPresets.CloneLayout(panel.DashboardLayout) };
        panel.DashboardPresets!.Add(preset);
        panel.DashboardActivePresetId = preset.Id;
    }

    /// <summary>Room for an imported preset, plus the live layout's own when no preset is active.</summary>
    public static bool CanImport(PanelSettings panel) =>
        PresetListRules.Fits(panel.DashboardPresets?.Count ?? 0, HasActive(panel), Cap);

    private static bool HasActive(PanelSettings panel) =>
        panel.DashboardPresets?.Exists(p => p.Id == panel.DashboardActivePresetId) == true;

    public static bool Rename(PanelSettings panel, string presetId, string name)
    {
        var preset = panel.DashboardPresets?.Find(p => p.Id == presetId);
        if (preset is null)
            return false;
        preset.Name = name;
        return true;
    }

    /// <summary>
    /// Deleting the active preset loads the one that takes its place, so the
    /// live layout never outlives its preset and a later switch cannot drop it
    /// unsaved. Deleting the last one leaves the live layout with none loaded.
    /// </summary>
    public static void Delete(PanelSettings panel, string presetId)
    {
        var presets = panel.DashboardPresets;
        var index = presets?.FindIndex(p => p.Id == presetId) ?? -1;
        if (presets is null || index < 0)
            return;
        presets.RemoveAt(index);
        if (panel.DashboardActivePresetId != presetId)
            return;
        var nextIndex = PresetListRules.NextAfterDelete(index, presets.Count);
        if (nextIndex < 0)
        {
            panel.DashboardActivePresetId = null;
            return;
        }
        var next = presets[nextIndex];
        panel.DashboardLayout = PanelPresets.CloneLayout(next.Layout);
        panel.DashboardActivePresetId = next.Id;
    }

    public static bool Activate(PanelSettings panel, string presetId)
    {
        var target = panel.DashboardPresets?.Find(p => p.Id == presetId);
        if (target is null)
            return false;
        CaptureActive(panel);
        panel.DashboardLayout = PanelPresets.CloneLayout(target.Layout);
        panel.DashboardActivePresetId = target.Id;
        return true;
    }

    public static DashboardPreset? GetForExport(PanelSettings panel, string presetId)
    {
        var preset = panel.DashboardPresets?.Find(p => p.Id == presetId);
        if (preset is null)
            return null;
        var layout = panel.DashboardActivePresetId == presetId ? panel.DashboardLayout : preset.Layout;
        return new DashboardPreset
        {
            Id = preset.Id,
            Name = preset.Name,
            Layout = PanelPresets.CloneLayout(layout),
            ExtensionData = UnknownFields.Clone(preset.ExtensionData),
        };
    }

    /// <summary>Adds <paramref name="imported"/> and loads it, first saving the live layout as <paramref name="liveName"/> (or "Preset N") when no preset is active; false when that would pass <see cref="Cap"/>.</summary>
    public static bool Import(PanelSettings panel, DashboardPreset imported, string name, string? liveName = null)
    {
        panel.DashboardPresets ??= new List<DashboardPreset>();
        if (!CanImport(panel))
            return false;
        CaptureActive(panel);
        PresetListRules.SaveLiveIfNone(HasActive(panel), liveName, panel.DashboardPresets.ConvertAll(p => p.Name), n => SaveLive(panel, n));
        var uniqueName = Nexus.Service.Profiles.PresetPackage.DedupeName(
            name,
            panel.DashboardPresets.ConvertAll(p => p.Name),
            maxLength: 20);
        var created = new DashboardPreset
        {
            Id = NewId(),
            Name = uniqueName,
            Layout = PanelPresets.CloneLayout(imported.Layout),
            ExtensionData = UnknownFields.Clone(imported.ExtensionData),
        };
        panel.DashboardPresets.Add(created);
        panel.DashboardLayout = PanelPresets.CloneLayout(created.Layout);
        panel.DashboardActivePresetId = created.Id;
        return true;
    }

    private static void CaptureActive(PanelSettings panel)
    {
        var active = panel.DashboardPresets?.Find(p => p.Id == panel.DashboardActivePresetId);
        active?.Layout = PanelPresets.CloneLayout(panel.DashboardLayout);
    }

    private static string NewId() => Guid.NewGuid().ToString("n");
}
