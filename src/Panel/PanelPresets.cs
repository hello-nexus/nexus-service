using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Models.Panel;
using Nexus.Service.Serialization;

namespace Nexus.Service.Panel;

/// <summary>
/// Capture and apply for <see cref="PanelPreset"/>. The live record is the
/// active preset's working copy: nothing writes into a preset while it is
/// loaded, and switching away captures the live fields back into it. That
/// covers every writer of the record (the device page, the panel itself,
/// widget settings) without hooking each one.
/// </summary>
public static class PanelPresets
{
    public const int Cap = 10;

    public static bool HasActive(PanelDeviceRecord record) =>
        record.Presets?.Exists(p => p.Id == record.ActivePresetId) == true;

    /// <summary>Saves the live personalization as a new preset and makes it active.</summary>
    public static PanelPreset SaveLive(PanelDeviceRecord record, string name)
    {
        var preset = new PanelPreset { Id = Guid.NewGuid().ToString("n"), Name = name };
        Copy(record, preset);
        Stamp(record, preset);
        (record.Presets ??= new List<PanelPreset>()).Add(preset);
        record.ActivePresetId = preset.Id;
        return preset;
    }

    /// <summary>Saves the live personalization into the loaded preset, if any.</summary>
    public static void CaptureActive(PanelDeviceRecord record)
    {
        var active = record.Presets?.Find(p => p.Id == record.ActivePresetId);
        if (active is not null)
        {
            Copy(record, active);
            Stamp(record, active);
        }
    }

    /// <summary>
    /// Marks a look this build wrote from <paramref name="live"/> as storing its layout per orientation, on glass
    /// that has more than one. Only an unmarked look is one an older build saved, whose single layout must not
    /// clear a slot it knows nothing about.
    /// </summary>
    public static void Stamp(PanelDeviceRecord live, IPanelPersonalization look)
    {
        if (PanelLayoutSlots.HasSlots(live.Capabilities))
        {
            look.LayoutSlots = true;
        }
    }

    /// <summary>Deep-copies every personalization field, nulls included, so a
    /// field left at its default in the source is reset in the target.</summary>
    public static void Copy(IPanelPersonalization from, IPanelPersonalization to, bool toLive = false)
    {
        if (to is PanelPreset)
        {
            to.LayoutSlots = from.LayoutSlots;
        }
        if (toLive && to is PanelDeviceRecord live && IsSingleLayout(from, live))
        {
            CopySingleLayout(from, live);
        }
        else
        {
            to.Layout = CloneLayout(from.Layout);
            to.WidgetSize = from.WidgetSize;
            to.GridSlots = from.GridSlots;
            to.PortraitLayout = CloneLayout(from.PortraitLayout);
            to.PortraitWidgetSize = from.PortraitWidgetSize;
            to.PortraitGridSlots = from.PortraitGridSlots;
        }
        if (toLive)
        {
            PanelLayoutSlots.KeepOnlyDeckDocked(to.Layout);
            PanelLayoutSlots.KeepOnlyDeckDocked(to.PortraitLayout);
        }
        to.ThemeMode = from.ThemeMode;
        to.AccentColor = from.AccentColor;
        to.BackgroundColor = from.BackgroundColor;
        to.BackgroundColorLight = from.BackgroundColorLight;
        to.BackgroundMode = from.BackgroundMode;
        to.BackgroundEffect = from.BackgroundEffect;
        to.BackgroundTemplate = from.BackgroundTemplate;
        to.BackgroundTemplates = from.BackgroundTemplates is null ? null : new Dictionary<string, int>(from.BackgroundTemplates);
        to.BackgroundOpacity = from.BackgroundOpacity;
        to.Backdrop = from.Backdrop;
        to.BackgroundMediaId = from.BackgroundMediaId;
        to.BackgroundMediaType = from.BackgroundMediaType;
        to.BackgroundMediaAlpha = from.BackgroundMediaAlpha;
        to.BackgroundMediaSlideshow = from.BackgroundMediaSlideshow;
        to.BackgroundMediaInterval = from.BackgroundMediaInterval;
        to.BackgroundMediaShuffle = from.BackgroundMediaShuffle;
        to.BackgroundMediaFinishVideos = from.BackgroundMediaFinishVideos;
        to.BackgroundMediaOrder = from.BackgroundMediaOrder is null ? null : new List<string>(from.BackgroundMediaOrder);
        to.BackgroundFrostLevel = from.BackgroundFrostLevel;
        to.ImmersiveBackdrop = from.ImmersiveBackdrop;
        to.GaugeGradient = from.GaugeGradient?.Select(s => new PanelGaugeGradientStop { At = s.At, Color = s.Color, ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(s.ExtensionData) }).ToList();
        to.WidgetOpacity = from.WidgetOpacity;
        to.WidgetLabels = from.WidgetLabels;
        to.WidgetPadding = from.WidgetPadding;
        to.FitToSpace = from.FitToSpace;
        to.TextColorMode = from.TextColorMode;
        to.TextColor = from.TextColor;
        to.Font = from.Font;
        to.Skin = from.Skin;
        to.SkinOverrides = PanelSkinOverrides.Clone(from.SkinOverrides);
        to.ThemeSyncWithDesktop = from.ThemeSyncWithDesktop;
        to.AccentSyncWithDesktop = from.AccentSyncWithDesktop;
        // A preset is a look and carries its own unknown fields. A record's are not looks: they may be hardware-bound, and a look reaches profile files and other panels.
        if (from is PanelPreset && to is PanelPreset)
        {
            to.ExtensionData = Nexus.Service.Persistence.UnknownFields.Merge(to.ExtensionData, from.ExtensionData);
        }
    }

    /// <summary>
    /// A look an older build saved holds one layout and says nothing about orientations; this build marks every
    /// look it writes for glass with more than one (<see cref="Stamp"/>), so an unmarked one is that.
    /// </summary>
    private static bool IsSingleLayout(IPanelPersonalization from, PanelDeviceRecord live) =>
        from.LayoutSlots != true && PanelLayoutSlots.HasSlots(live.Capabilities);

    // The single layout lands in the slot the record shows now on the strip, in the landscape slot elsewhere,
    // and the slot it does not touch keeps what it holds.
    private static void CopySingleLayout(IPanelPersonalization from, PanelDeviceRecord live)
    {
        if (live.Capabilities?.SupportsPortrait == true)
        {
            PanelLayoutSlots.SetActiveLayout(live, CloneLayout(from.Layout));
            PanelLayoutSlots.SetActiveWidgetSize(live, from.WidgetSize);
            PanelLayoutSlots.SetActiveGridSlots(live, from.GridSlots);
            return;
        }
        live.Layout = CloneLayout(from.Layout);
        live.WidgetSize = from.WidgetSize;
        live.GridSlots = from.GridSlots;
    }

    public static PanelPresetsResponse ToResponse(PanelDeviceRecord record) => new()
    {
        Presets = record.Presets?.ConvertAll(p => new PanelPresetDto
        {
            Id = p.Id,
            Name = p.Name,
            Apps = p.Apps?.ConvertAll(a => new Nexus.Service.Models.Devices.PresetAppDto
            {
                Id = a.Id,
                Name = a.Name,
                ProcessName = a.ProcessName,
            }) ?? new(),
        }) ?? new(),
        ActiveId = record.ActivePresetId,
    };

    // Widget settings edit the layout in place, so a shared reference would
    // leak the live edit into the stored preset.
    public static PanelLayoutDto? CloneLayout(PanelLayoutDto? layout) => layout is null
        ? null
        : JsonSerializer.Deserialize(
            JsonSerializer.SerializeToUtf8Bytes(layout, PersistenceJsonContext.Default.PanelLayoutDto),
            PersistenceJsonContext.Default.PanelLayoutDto);
}
