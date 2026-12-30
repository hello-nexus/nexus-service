using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Deck;
using Nexus.Service.Models.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;

namespace Nexus.Service.Profiles;

/// <summary>
/// The deck presets behind a panel or dashboard layout's deck widgets. A layout
/// holds only the widget id; its keys live in <see cref="StreamDeckSettings"/>.
/// </summary>
public static class PresetDeckBundle
{
    public static void Collect(PresetPackageManifest manifest, StreamDeckSettings? settings, IReadOnlyList<PanelLayoutDto?> layouts)
    {
        if (settings is null)
        {
            return;
        }
        var presets = new Dictionary<string, DeckPreset>(StringComparer.Ordinal);
        var bindings = new List<PresetPackageDeckBinding>();
        foreach (var widget in DeckWidgets(layouts))
        {
            var instanceId = DeckInstanceResolver.WidgetInstanceId(widget.Id);
            if (DeckInstanceResolver.ResolveActivePreset(settings, instanceId) is not { } preset)
            {
                continue;
            }
            var instance = settings.Instances[instanceId];
            bindings.Add(new PresetPackageDeckBinding
            {
                WidgetId = widget.Id,
                PresetId = preset.Id,
                Mode = instance.Mode,
                ShowPageNumbers = instance.ShowPageNumbers,
            });
            presets[preset.Id] = new DeckPreset
            {
                Id = preset.Id,
                Name = preset.Name,
                Cols = preset.Cols,
                Rows = preset.Rows,
                Deck = preset.Deck,
                TemplateId = preset.TemplateId,
                Author = preset.Author,
                Version = preset.Version,
                Description = preset.Description,
            };
        }
        if (bindings.Count > 0)
        {
            manifest.DeckBindings = bindings;
            manifest.DeckPresets = presets.Values.ToList();
        }
    }

    /// <summary>Uploaded image ids shown by page icons, inline widget decks and the bundled deck presets.</summary>
    public static IEnumerable<string> ImageIds(PresetPackageManifest manifest, IReadOnlyList<PanelLayoutDto?> layouts)
    {
        var pageIcons = layouts
            .SelectMany(l => l?.Pages ?? [])
            .Where(p => p.Icon is { Kind: "image" })
            .Select(p => p.Icon!.Value);
        var decks = DeckWidgets(layouts)
            .Select(DeckLayoutPolicy.ReadDeckConfig)
            .OfType<DeckConfig>()
            .Concat((manifest.DeckPresets ?? []).Select(p => p.Deck));
        return pageIcons.Concat(decks.SelectMany(DeckPresetPackage.ImageIconIds)).Distinct(StringComparer.Ordinal).ToList();
    }

    public static bool IntroducesOsTouching(PresetPackageManifest manifest) =>
        (manifest.DeckPresets ?? []).Any(p => DeckActionPolicy.IntroducesOsTouching(p.Deck, stored: null));

    /// <summary>
    /// Binds the imported layouts' deck widgets to the bundled presets. An identical deck preset is reused,
    /// and a widget id already showing other keys is replaced in <paramref name="layouts"/> so that deck
    /// stays as it is. Unless <paramref name="allowPrivileged"/>, a new preset loses the privileged actions
    /// no local deck already holds. True when a deck preset was added.
    /// </summary>
    public static bool Restore(
        NexusSettings doc,
        PresetPackageManifest manifest,
        IReadOnlyList<PanelLayoutDto?> layouts,
        bool allowPrivileged,
        Func<string, bool>? isListed)
    {
        if (manifest.DeckBindings is null || manifest.DeckPresets is null)
        {
            return false;
        }
        var settings = doc.StreamDeck;
        var incoming = manifest.DeckPresets
            .Where(p => p?.Deck?.Pages is not null)
            .GroupBy(p => p.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var held = settings.Presets
            .SelectMany(p => DeckLayoutPolicy.PrivilegedActions(p.Deck, isListed))
            .Select(a => JsonSerializer.Serialize(a, AppJsonContext.Default.DeckAction))
            .ToHashSet(StringComparer.Ordinal);
        var added = false;

        foreach (var binding in manifest.DeckBindings)
        {
            var widgets = DeckWidgets(layouts).Where(w => w.Id == binding.WidgetId).ToList();
            if (widgets.Count == 0 || !incoming.TryGetValue(binding.PresetId, out var source))
            {
                continue;
            }
            var cols = Math.Clamp(source.Cols, 1, 8);
            var rows = Math.Clamp(source.Rows, 1, 8);
            var deck = DeckConfigNavigation.DeepCopyConfig(source.Deck);
            DeckPlatformKeys.ApplyHost(deck, OperatingSystem.IsMacOS());
            DeckPanelPageTargets.ClearDuplicates(deck);

            var current = DeckInstanceResolver.ResolveActivePreset(settings, DeckInstanceResolver.WidgetInstanceId(binding.WidgetId));
            if (current is not null && Matches(current, cols, rows, deck))
            {
                continue;
            }
            var local = settings.Presets.Find(p => Matches(p, cols, rows, deck));
            if (local is null)
            {
                if (!allowPrivileged)
                {
                    StripPrivileged(deck, held, isListed);
                    local = settings.Presets.Find(p => Matches(p, cols, rows, deck));
                }
                if (local is null)
                {
                    if (settings.Presets.Count >= DeckRoutes.PresetCap)
                    {
                        ServiceLog.Warn($"[preset] deck '{source.Name}' not restored: the deck preset cap is reached");
                        continue;
                    }
                    local = new DeckPreset
                    {
                        Id = DeckModesMigration.NewPresetId(),
                        Name = PresetPackage.DedupeName(source.Name, settings.Presets.Select(p => p.Name), maxLength: 20),
                        Cols = cols,
                        Rows = rows,
                        Deck = deck,
                        TemplateId = source.TemplateId,
                        Author = source.Author,
                        Version = source.Version,
                        Description = source.Description,
                    };
                    settings.Presets.Add(local);
                    added = true;
                }
            }

            if (ReferenceEquals(current, local))
            {
                continue;
            }
            var widgetId = current is null ? binding.WidgetId : Guid.NewGuid().ToString("n");
            foreach (var widget in widgets)
            {
                widget.Id = widgetId;
            }
            foreach (var layout in layouts)
            {
                if (layout is not null && layout.ImmersiveOnLoadWidgetId == binding.WidgetId)
                {
                    layout.ImmersiveOnLoadWidgetId = widgetId;
                }
            }
            settings.Instances[DeckInstanceResolver.WidgetInstanceId(widgetId)] = new DeckInstance
            {
                Mode = binding.Mode,
                ActivePresetId = local.Id,
                ShowPageNumbers = binding.ShowPageNumbers,
            };
        }
        return added;
    }

    private static IEnumerable<PanelWidgetDto> DeckWidgets(IReadOnlyList<PanelLayoutDto?> layouts) =>
        layouts
            .SelectMany(l => l?.AllWidgets() ?? [])
            .Where(w => w.Type == DeckLayoutPolicy.DeckWidgetType);

    private static bool Matches(DeckPreset preset, int cols, int rows, DeckConfig deck) =>
        preset.Cols == cols
        && preset.Rows == rows
        && JsonSerializer.Serialize(preset.Deck, PersistenceJsonContext.Default.DeckConfig)
            == JsonSerializer.Serialize(deck, PersistenceJsonContext.Default.DeckConfig);

    private static void StripPrivileged(DeckConfig deck, HashSet<string> held, Func<string, bool>? isListed)
    {
        bool Refused(IEnumerable<DeckAction> privileged) =>
            privileged.Any(a => !held.Contains(JsonSerializer.Serialize(a, AppJsonContext.Default.DeckAction)));

        void Dials(List<DeckDial>? dials)
        {
            foreach (var dial in DeckDials.Flatten(dials))
            {
                if (Refused(DeckLayoutPolicy.PrivilegedDialActions([dial], isListed)))
                {
                    dial.Action = null;
                }
            }
        }

        void Slots(List<DeckSlot> slots)
        {
            foreach (var slot in slots)
            {
                if (Refused(DeckLayoutPolicy.PrivilegedActions(slot.Action, isListed)))
                {
                    slot.Action = null;
                }
                if (slot.Folder is not null)
                {
                    Slots(slot.Folder.Slots);
                    Dials(slot.Folder.Dials);
                }
            }
        }

        foreach (var page in deck.Pages)
        {
            Slots(page.Slots);
            Dials(page.Dials);
        }
    }
}
