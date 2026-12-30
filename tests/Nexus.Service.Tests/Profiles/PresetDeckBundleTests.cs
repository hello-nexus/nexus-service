using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Deck;
using Nexus.Service.Models.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Xunit;

namespace Nexus.Service.Tests.Profiles;

public sealed class PresetDeckBundleTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"nexus-preset-deck-tests-{Guid.NewGuid():n}");

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { }
    }

    [Theory]
    [InlineData(PresetPackageKind.Panel)]
    [InlineData(PresetPackageKind.Dashboard)]
    public void DeckKeyAndPageImages_RestoreOntoCleanSettings(string kind)
    {
        var sourceImages = Images("src");
        var targetImages = Images("dst");
        var keyId = sourceImages.Store(Png(1))!;
        var pageId = sourceImages.Store(Png(2))!;
        var source = SettingsWithDeck("w1", keyId);

        var (manifest, layout, read) = Export(kind, Layout("w1", pageId), source, sourceImages);
        PresetPackage.RestoreDeckImages(targetImages, read.DeckImages);
        var target = new NexusSettings();
        Assert.True(PresetDeckBundle.Restore(target, manifest, [layout], false, null));

        Assert.Equal(Png(1), targetImages.TryLoad(keyId)!.Value.Bytes);
        Assert.Equal(Png(2), targetImages.TryLoad(pageId)!.Value.Bytes);
        var restored = DeckInstanceResolver.ResolveActivePreset(target.StreamDeck, "widget:w1")!;
        Assert.NotEqual("p1", restored.Id);
        Assert.Equal(keyId, restored.Deck.Pages[0].Slots[0].Icon!.Value);
        Assert.Equal(
            new[] { keyId, pageId }.Order(),
            manifest.Assets!.Select(a => a.Id).Order());
        Assert.All(manifest.Assets!, a => Assert.Equal("image/png", a.ContentType));

        // A second import adds nothing.
        var (again, againLayout, _) = Export(kind, Layout("w1", pageId), source, sourceImages);
        Assert.False(PresetDeckBundle.Restore(target, again, [againLayout], false, null));
        Assert.Single(target.StreamDeck.Presets);
        Assert.Equal("w1", againLayout.Pages[0].Widgets[0].Id);
    }

    [Fact]
    public void WidgetShowingOtherKeys_KeepsThem_AndImportGetsAFreshWidgetId()
    {
        var images = Images("src");
        var keyId = images.Store(Png(1))!;
        var (manifest, layout, _) = Export(PresetPackageKind.Panel, Layout("w1", null), SettingsWithDeck("w1", keyId), images);
        layout.ImmersiveOnLoadWidgetId = "w1";
        var target = SettingsWithDeck("w1", new string('a', 64));

        PresetDeckBundle.Restore(target, manifest, [layout], false, null);

        var widgetId = layout.Pages[0].Widgets[0].Id;
        Assert.NotEqual("w1", widgetId);
        Assert.Equal(widgetId, layout.ImmersiveOnLoadWidgetId);
        Assert.Equal("p1", target.StreamDeck.Instances["widget:w1"].ActivePresetId);
        var restored = DeckInstanceResolver.ResolveActivePreset(target.StreamDeck, "widget:" + widgetId)!;
        Assert.Equal(keyId, restored.Deck.Pages[0].Slots[0].Icon!.Value);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void PrivilegedActions_NotHeldLocally_NeedAllowPrivileged(bool allowPrivileged, bool kept)
    {
        var images = Images("src");
        var source = SettingsWithDeck("w1", images.Store(Png(1))!);
        source.StreamDeck.Presets[0].Deck.Pages[0].Slots[0].Action = new DeckAction { Type = "hotkey", Keys = "ctrl+c" };
        var (manifest, layout, _) = Export(PresetPackageKind.Panel, Layout("w1", null), source, images);
        var target = new NexusSettings();

        PresetDeckBundle.Restore(target, manifest, [layout], allowPrivileged, null);

        var slot = target.StreamDeck.Presets.Single().Deck.Pages[0].Slots[0];
        Assert.Equal(kept, slot.Action is not null);
        Assert.NotNull(slot.Icon);
    }

    [Fact]
    public void OldFormatFile_WithoutDeckEntries_ImportsUnchanged()
    {
        var zip = Zip(("preset.json", Encoding.UTF8.GetBytes(
            """{"format":1,"kind":"dashboard","name":"Old","dashboard":{"id":"1","name":"Old","layout":{"pages":[{"id":"pg","widgets":[{"id":"w1","type":"deck"}]}]}}}""")));
        var read = PresetPackage.Read(new MemoryStream(zip), PresetPackageKind.Dashboard);
        var layout = read.Manifest!.Dashboard!.Layout!;
        var target = new NexusSettings();

        Assert.True(read.Ok, read.Error);
        Assert.Empty(read.DeckImages);
        Assert.False(PresetDeckBundle.Restore(target, read.Manifest, [layout], false, null));
        Assert.Empty(target.StreamDeck.Presets);
        Assert.Equal("w1", layout.Pages[0].Widgets[0].Id);
    }

    [Fact]
    public void DeckImageWithWrongHash_Refused()
    {
        var zip = Zip(
            ("preset.json", Encoding.UTF8.GetBytes("""{"format":1,"kind":"dashboard","name":"Bad","dashboard":{"id":"1","name":"Bad"}}""")),
            ($"assets/deck-images/{new string('b', 64)}.png", Png(1)));

        var read = PresetPackage.Read(new MemoryStream(zip), PresetPackageKind.Dashboard);

        Assert.Equal(PresetPackageError.InvalidFile, read.ErrorCode);
    }

    [Fact]
    public void DeckPackage_IconsPastTheSizeLimit_AreClearedSoTheFileStillImports()
    {
        var images = Images("src");
        var ids = Enumerable.Range(0, 4).Select(i =>
        {
            var bytes = new byte[7 * 1024 * 1024];
            "GIF89a"u8.CopyTo(bytes);
            bytes[10] = (byte)i;
            var id = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            images.StoreValidated(id, ".gif", bytes);
            return id;
        }).ToList();
        var preset = new DeckPreset
        {
            Id = "p1",
            Name = "Big",
            Cols = 4,
            Rows = 1,
            Deck = new DeckConfig { Pages = [new DeckPage { Slots = ids.Select(Slot).ToList() }] },
        };

        var read = DeckPresetPackage.Read(new ZipPackageSource(new MemoryStream(DeckPresetPackage.Write(preset, images))));

        Assert.True(read.Ok, read.Error);
        Assert.Equal(2, read.Assets.Count);
        Assert.Equal(2, read.Manifest!.Deck.Pages[0].Slots.Count(s => s.Icon is not null));
        Assert.All(preset.Deck.Pages[0].Slots, s => Assert.NotNull(s.Icon));
    }

    private (PresetPackageManifest Manifest, PanelLayoutDto Layout, PresetPackageReadResult Read) Export(
        string kind, PanelLayoutDto layout, NexusSettings source, DeckImageStore images)
    {
        var zip = kind == PresetPackageKind.Panel
            ? PresetPackage.WritePanel(new PanelPreset { Id = "x", Name = "Look", Layout = layout }, "dev", PanelSurfaces.Y70, null, source.StreamDeck, images)
            : PresetPackage.WriteDashboard(new DashboardPreset { Id = "x", Name = "Look", Layout = layout }, source.StreamDeck, images);
        var read = PresetPackage.Read(new MemoryStream(zip), kind, PanelSurfaces.Y70);
        Assert.True(read.Ok, read.Error);
        var restored = kind == PresetPackageKind.Panel ? read.Manifest!.Panel!.Layout! : read.Manifest!.Dashboard!.Layout!;
        return (read.Manifest, restored, read);
    }

    private DeckImageStore Images(string name) => new(Path.Combine(_tempDir, name));

    private static byte[] Png(byte tail) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, tail];

    private static DeckSlot Slot(string imageId) => new() { Icon = new DeckIcon { Kind = "image", Value = imageId } };

    private static NexusSettings SettingsWithDeck(string widgetId, string imageId)
    {
        var settings = new NexusSettings();
        settings.StreamDeck.Presets.Add(new DeckPreset
        {
            Id = "p1",
            Name = "Keys",
            Cols = 2,
            Rows = 2,
            Deck = new DeckConfig { Pages = [new DeckPage { Slots = [Slot(imageId)] }] },
        });
        settings.StreamDeck.Instances["widget:" + widgetId] = new DeckInstance { ActivePresetId = "p1" };
        return settings;
    }

    private static PanelLayoutDto Layout(string widgetId, string? pageImageId) => new()
    {
        Pages =
        [
            new PanelPageDto
            {
                Id = "pg",
                Icon = pageImageId is null ? null : new DeckIcon { Kind = "image", Value = pageImageId },
                Widgets = [new PanelWidgetDto { Id = widgetId, Type = "deck" }],
            },
        ],
    };

    private static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(bytes);
            }
        }
        return ms.ToArray();
    }
}
