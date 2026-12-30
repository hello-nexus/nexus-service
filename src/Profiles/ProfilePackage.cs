using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using Nexus.Service.Deck;
using Nexus.Service.Media;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Peripherals.CorsairLink;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Profiles;

/// <summary>The libraries a profile file's assets come from and are restored into.</summary>
public sealed record ProfileAssetLibraries(
    PanelBgLibrary PanelBg,
    MediaLibrary Media,
    DeckImageStore DeckImages,
    Slv3LcdMediaLibrary Slv3Lcd,
    CorsairLinkLcdMediaLibrary CorsairLcd);

/// <summary>The validated asset entries of a profile package, read one item at a time.</summary>
public sealed class ProfilePackageAssets
{
    private readonly Dictionary<(PackageAssetKind Kind, string Id), Dictionary<string, ZipArchiveEntry>> _items = new();

    internal void Add(PackageAssetPath path, ZipArchiveEntry entry)
    {
        if (!_items.TryGetValue((path.Kind, path.Id), out var files))
        {
            files = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            _items[(path.Kind, path.Id)] = files;
        }
        files[path.FileName] = entry;
    }

    public IEnumerable<string> Ids(PackageAssetKind kind) => _items.Keys.Where(k => k.Kind == kind).Select(k => k.Id);

    public Dictionary<string, byte[]>? Load(PackageAssetKind kind, string id)
    {
        if (!_items.TryGetValue((kind, id), out var files))
        {
            return null;
        }
        return files.ToDictionary(
            f => f.Key,
            f =>
            {
                using var stream = f.Value.Open();
                return PackageAssets.ReadBounded(stream, PackageAssets.MaxAssetBytes);
            },
            StringComparer.Ordinal);
    }
}

public readonly record struct ProfileAssetRestoreResult(bool LightingMediaAdded);

/// <summary>The profile file: a zip of <c>profile.json</c> and every uploaded asset its settings reference.</summary>
public static class ProfilePackage
{
    public const long MaxPackageBytes = ProfileArchivePackage.MaxArchiveBytes;
    /// <summary>The upload cap: the content cap plus room for zip headers and incompressible media.</summary>
    public const long MaxUploadBytes = MaxPackageBytes + 4 * 1024 * 1024;
    public const int MaxEntries = ProfileArchivePackage.MaxEntries;

    /// <summary>Writes the package; <paramref name="libraries"/> null writes <c>profile.json</c> alone.</summary>
    public static void Write(Stream destination, string profileJson, ProfileAssetLibraries? libraries)
    {
        var json = Encoding.UTF8.GetBytes(profileJson);
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        using (var entry = zip.CreateEntry(ProfileArchivePackage.ProfileJsonName).Open())
        {
            entry.Write(json);
        }
        var settings = libraries is null
            ? null
            : JsonSerializer.Deserialize(profileJson, PersistenceJsonContext.Default.ProfileExport)?.Settings;
        if (libraries is null || settings is null)
        {
            return;
        }

        var assets = new PackageAssetWriter(zip, MaxPackageBytes - json.Length, MaxEntries - 1, "profile");
        var added = new HashSet<(PackageAssetKind, string)>();
        void Item(PackageAssetKind kind, string? id, Func<string, string> itemDir, Func<string, bool> allowed)
        {
            if (MediaLibrary.IsValidId(id) && added.Add((kind, id!)))
            {
                assets.TryAddItem(kind, id!, itemDir(id!), allowed);
            }
        }

        var layouts = Layouts(settings).ToList();
        foreach (var id in PresetDeckBundle.ImageIds(PresetDecks(settings), layouts)
            .Concat(DialBackgrounds(settings))
            .Where(DeckImageStore.IsValidId)
            .Distinct(StringComparer.Ordinal))
        {
            assets.TryAddDeckImage(id, libraries.DeckImages);
        }
        foreach (var record in Records(settings).Where(r => !PanelProfileData.IsPhone(r) && MediaLibrary.IsValidId(r.Id)))
        {
            foreach (var id in Looks(record).SelectMany(PackageAssets.PanelBgIds))
            {
                Item(PackageAssetKind.PanelBg, id, i => libraries.PanelBg.GetItemDir(record.Id, i), PackageAssets.IsAllowedPanelBgFileName);
            }
        }
        foreach (var id in LightingMediaIds(settings))
        {
            Item(PackageAssetKind.LightingMedia, id, libraries.Media.GetItemDir, PackageAssets.AllowedLightingMediaFiles.Contains);
        }
        foreach (var screen in Screens(settings))
        {
            Item(PackageAssetKind.Slv3Lcd, screen.MediaId, i => Path.Combine(libraries.Slv3Lcd.RootDir, i), PackageAssets.IsAllowedLcdFileName);
        }
        Item(PackageAssetKind.CorsairLcd, settings.Devices?.Corsair?.LcdSelectedMediaId,
            i => Path.Combine(libraries.CorsairLcd.RootDir, i), PackageAssets.IsAllowedLcdFileName);
    }

    /// <summary>Every privileged action the imported settings carry, in any deck.</summary>
    public static IEnumerable<DeckAction> PrivilegedActions(NexusSettings settings, Func<string, bool>? isListed) =>
        Layouts(settings)
            .SelectMany(l => DeckLayoutPolicy.PrivilegedActions(l, isListed))
            .Concat(PresetDecks(settings).SelectMany(d => DeckLayoutPolicy.PrivilegedActions(d, isListed)));

    public static void StripPrivileged(NexusSettings settings, Func<string, bool>? isListed)
    {
        foreach (var layout in Layouts(settings))
        {
            DeckLayoutPolicy.StripPrivileged(layout, isListed);
        }
        foreach (var deck in PresetDecks(settings))
        {
            DeckLayoutPolicy.StripPrivileged(deck, isListed);
        }
    }

    /// <summary>Restores the assets and points <paramref name="settings"/> at their ids; a background goes to the live panel its record pairs with.</summary>
    public static ProfileAssetRestoreResult Restore(
        NexusSettings settings,
        ProfilePackageAssets assets,
        ProfileAssetLibraries libraries,
        NexusSettings live)
    {
        var panels = PanelProfileData.PairWithLive(settings, live);

        var images = PresetDeckBundle.ImageIds(PresetDecks(settings), Layouts(settings).ToList())
            .Concat(DialBackgrounds(settings))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var id in assets.Ids(PackageAssetKind.DeckImage).Where(images.Contains))
        {
            foreach (var (fileName, bytes) in assets.Load(PackageAssetKind.DeckImage, id)!)
            {
                PackageAssets.RestoreDeckImage(libraries.DeckImages, id, bytes, Path.GetExtension(fileName));
            }
        }

        foreach (var (saved, panel) in panels)
        {
            var ids = RestoreItems(assets, PackageAssetKind.PanelBg, Looks(saved).SelectMany(PackageAssets.PanelBgIds),
                (id, files) => PackageAssets.RestorePanelBg(libraries.PanelBg, panel.Id, id, files));
            foreach (var look in Looks(saved))
            {
                PackageAssets.Remap(look, ids);
            }
        }

        var lightingAdded = false;
        var media = RestoreItems(assets, PackageAssetKind.LightingMedia, LightingMediaIds(settings), (id, files) =>
        {
            var landed = PackageAssets.RestoreLightingMedia(libraries.Media, id, files, out var itemAdded);
            lightingAdded |= itemAdded;
            return landed;
        });
        if (settings.Lighting is { } lighting)
        {
            if (lighting.LastMediaId is { } current && media.TryGetValue(current, out var mapped))
            {
                lighting.LastMediaId = mapped;
            }
            foreach (var preset in lighting.LayoutPresets ?? [])
            {
                if (preset?.Look is { LastMediaId: { } last } look && media.TryGetValue(last, out var landed))
                {
                    look.LastMediaId = landed;
                }
            }
        }

        var screens = Screens(settings).ToList();
        var slv3 = RestoreItems(assets, PackageAssetKind.Slv3Lcd, screens.Select(s => s.MediaId),
            (id, files) => PackageAssets.RestoreLcdMedia(libraries.Slv3Lcd.RootDir, id, files));
        foreach (var screen in screens)
        {
            if (screen.MediaId is { } current && slv3.TryGetValue(current, out var mapped))
            {
                screen.MediaId = mapped;
            }
        }

        if (settings.Devices?.Corsair is { LcdSelectedMediaId: { } selected } corsair)
        {
            var ids = RestoreItems(assets, PackageAssetKind.CorsairLcd, [selected],
                (id, files) => PackageAssets.RestoreLcdMedia(libraries.CorsairLcd.RootDir, id, files));
            corsair.LcdSelectedMediaId = ids.GetValueOrDefault(selected, selected);
        }

        return new ProfileAssetRestoreResult(lightingAdded);
    }

    private static Dictionary<string, string> RestoreItems(
        ProfilePackageAssets assets,
        PackageAssetKind kind,
        IEnumerable<string?> referenced,
        Func<string, Dictionary<string, byte[]>, string?> restore)
    {
        var landed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in referenced.Where(i => !string.IsNullOrEmpty(i)).Select(i => i!).Distinct(StringComparer.Ordinal).ToList())
        {
            if (assets.Load(kind, id) is { } files && restore(id, files) is { } newId)
            {
                landed[id] = newId;
            }
        }
        return landed;
    }

    // Imported JSON is untrusted: every collection below can be null or hold nulls.
    private static IEnumerable<PanelDeviceRecord> Records(NexusSettings s) =>
        (s.PanelDevices?.Values ?? Enumerable.Empty<PanelDeviceRecord>()).Where(r => r is not null);

    private static IEnumerable<IPanelPersonalization> Looks(PanelDeviceRecord record) =>
        new IPanelPersonalization[] { record }.Concat((record.Presets ?? []).Where(p => p is not null));

    private static IEnumerable<PanelLayoutDto> Layouts(NexusSettings s)
    {
        var panels = Records(s).SelectMany(Looks).SelectMany(l => new[] { l.Layout, l.PortraitLayout });
        var dashboard = new[] { s.Panel?.DashboardLayout }.Concat((s.Panel?.DashboardPresets ?? []).Select(p => p?.Layout));
        // The retired overlay's widgets reach a panel through DesktopWidgetsMigration; their config dictionaries are shared, so a strip lands on them.
        var overlay = new PanelLayoutDto
        {
            Pages = [new() { Widgets = (s.Overlay?.Layout ?? []).Where(w => w is not null).Select(w => new PanelWidgetDto { Type = w.Type, Config = w.Config }).ToList() }],
        };
        return panels.Concat(dashboard).Append(overlay).OfType<PanelLayoutDto>();
    }

    /// <summary>Host-wide deck presets, plus the pre-v18 per-serial decks an old file still carries and a load migrates.</summary>
    private static IEnumerable<DeckConfig> PresetDecks(NexusSettings s)
    {
        var legacy = (s.StreamDeck?.Decks?.Values ?? Enumerable.Empty<PhysicalDeckSettings>()).Where(d => d is not null).ToList();
        return (s.StreamDeck?.Presets ?? [])
            .Concat(legacy.SelectMany(d => d.LegacyPresets ?? []))
            .Select(p => p?.Deck)
            .Concat(legacy.Select(d => d.LegacyDeck))
            .Where(d => d?.Pages is not null)
            .Select(d => d!);
    }

    private static IEnumerable<string> DialBackgrounds(NexusSettings s) =>
        (s.StreamDeck?.Decks?.Values ?? Enumerable.Empty<PhysicalDeckSettings>())
            .Select(d => d?.DialScreenBackgroundImage)
            .OfType<string>();

    private static IEnumerable<string> LightingMediaIds(NexusSettings s) =>
        new[] { s.Lighting?.LastMediaId }
            .Concat((s.Lighting?.LayoutPresets ?? []).Select(p => p?.Look?.LastMediaId))
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal);

    private static IEnumerable<LianLiWirelessScreenSettings> Screens(NexusSettings s) =>
        (s.Devices?.TlLcdScreens?.Values ?? Enumerable.Empty<LianLiWirelessScreenSettings>())
            .Concat(s.Devices?.LianLiWireless?.Screens?.Values ?? Enumerable.Empty<LianLiWirelessScreenSettings>())
            .Concat(s.Devices?.FlexLcdScreens?.Values ?? Enumerable.Empty<LianLiWirelessScreenSettings>())
            .Where(screen => screen is not null);
}
