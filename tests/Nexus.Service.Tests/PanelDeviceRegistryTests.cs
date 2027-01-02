using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>
/// Single-instance surfaces (Y70, Q-series) must reuse one record across
/// (re)connects instead of accreting a fresh one - the Q-series OEM WebView
/// drops its cached deviceId, which otherwise mints a record every connect and
/// orphans the user's theme/layout.
/// </summary>
public sealed class PanelDeviceRegistryTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "nexus-paneldev-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly JsonConfigStore _store;
    private readonly PanelDeviceRegistry _registry;

    public PanelDeviceRegistryTests()
    {
        _store = new JsonConfigStore(_path);
        _registry = new PanelDeviceRegistry(_store) { SeeThroughHost = false };
    }

    public void Dispose()
    {
        _store.Dispose();
        try { File.Delete(_path); } catch { }
    }

    private static PanelDeviceCapabilities Caps(string surface) => new() { Surface = surface };

    [Theory]
    [InlineData(PanelSurfaces.Q60)]
    [InlineData(PanelSurfaces.Y70)]
    public void Allocate_SingleInstanceSurface_ReusesOneRecord(string surface)
    {
        var first = _registry.Allocate(null, Caps(surface));
        var second = _registry.Allocate(null, Caps(surface));

        Assert.Equal(first.Id, second.Id);
        Assert.Single(_registry.List());
    }

    [Fact]
    public void Allocate_LcdRound_ReusesARecordStoredUnderTheLegacyKrakenSurface()
    {
        var legacy = _registry.Allocate(null, Caps(PanelSurfaces.LegacyKraken));
        _registry.Patch(legacy.Id, new PanelDevicePatch { AccentColor = "#abc" });

        var folded = _registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.LcdRound, Family = "nzxt-kraken" });

        Assert.Equal(legacy.Id, folded.Id);
        Assert.Equal("#abc", folded.AccentColor);
        Assert.Equal(PanelSurfaces.LcdRound, folded.Capabilities!.Surface);
        Assert.Single(_registry.List());
    }

    [Theory]
    [InlineData(PanelSurfaces.LegacyKraken, PanelSurfaces.LcdRound)]
    [InlineData(PanelSurfaces.LcdRound, PanelSurfaces.LcdRound)]
    [InlineData(PanelSurfaces.Y70, PanelSurfaces.Y70)]
    [InlineData(null, null)]
    public void Canonical_ReadsTheLegacyKrakenSurfaceAsLcdRound(string? stored, string? expected)
    {
        Assert.Equal(expected, PanelSurfaces.Canonical(stored));
        Assert.Equal(expected is not null && PanelSurfaces.IsSingleInstance(expected), PanelSurfaces.IsSingleInstance(stored));
    }

    [Fact]
    public void Allocate_LcdRoundWithoutAFamily_DoesNotAdoptAKrakenRecord()
    {
        var kraken = _registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.LegacyKraken, Family = "nzxt-kraken", Dpi = 240 });

        var other = _registry.Allocate(null, Caps(PanelSurfaces.LcdRound));

        Assert.NotEqual(kraken.Id, other.Id);
        var kept = _registry.Get(kraken.Id)!.Capabilities!;
        Assert.Equal("nzxt-kraken", kept.Family);
        Assert.Equal(240, kept.Dpi);
    }

    [Fact]
    public void Allocate_Kraken_DoesNotAdoptAnotherRoundCoolersRecord_AndReusesItsOwn()
    {
        var cooler = _registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.LcdRound, Family = "corsair-link-lcd" });
        var kraken = new PanelDeviceCapabilities { Surface = PanelSurfaces.LegacyKraken, Family = "nzxt-kraken" };

        var first = _registry.Allocate(null, kraken);
        var second = _registry.Allocate(null, kraken);

        Assert.NotEqual(cooler.Id, first.Id);
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public void Allocate_KrakenRecordStoredWithoutAFamily_IsStillTheKrakens()
    {
        var legacy = _registry.Allocate(null, Caps(PanelSurfaces.LegacyKraken));

        var again = _registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.LegacyKraken, Family = "nzxt-kraken" });

        Assert.Equal(legacy.Id, again.Id);
    }

    private static PanelDeviceCapabilities Wide(string family) => new() { Surface = PanelSurfaces.LcdWide, Family = family, SupportsPortrait = true };

    [Fact]
    public void Allocate_KeepApart_MintsARecordOfItsOwnStartingFromTheCandidatesLook()
    {
        var shown = _registry.Allocate("Keyboard screen", Wide("lmk100"));
        var layout = new PanelLayoutDto { Pages = [new PanelPageDto { Id = "p1", Widgets = [new PanelWidgetDto { Id = "w1", Type = "clock", Size = "2x2" }] }] };
        _registry.Patch(shown.Id, new PanelDevicePatch { AccentColor = "#abc", ThemeMode = "light", Layout = layout, LcdBrightness = 40 });
        _registry.CreatePreset(shown.Id, "Desk", out _);

        var apart = _registry.Allocate("Cooler screen", Wide("arc"), keepApart: _ => true);

        Assert.NotEqual(shown.Id, apart.Id);
        Assert.Equal("Cooler screen", apart.DisplayName);
        Assert.Equal("arc", apart.Capabilities!.Family);
        Assert.Equal("#abc", apart.AccentColor);
        Assert.Equal("light", apart.ThemeMode);
        Assert.Equal("clock", Assert.Single(Assert.Single(apart.Layout!.Pages).Widgets).Type);
        Assert.Equal("Desk", Assert.Single(_registry.ListPresets(apart.Id)!.Presets).Name);
        // Hardware settings belong to the glass, not the look.
        Assert.Null(apart.LcdBrightness);
        var kept = _registry.Get(shown.Id)!;
        Assert.Equal("Keyboard screen", kept.DisplayName);
        Assert.Equal("lmk100", kept.Capabilities!.Family);
        Assert.Equal(40, kept.LcdBrightness);

        _registry.Patch(apart.Id, new PanelDevicePatch { AccentColor = "#def" });
        _registry.RenamePreset(apart.Id, _registry.ListPresets(apart.Id)!.Presets[0].Id, "Game");
        Assert.Equal("#abc", _registry.Get(shown.Id)!.AccentColor);
        Assert.Equal("Desk", Assert.Single(_registry.ListPresets(shown.Id)!.Presets).Name);
    }

    [Fact]
    public void Allocate_KeepApart_FallsBackToTheNextRecordInThePool()
    {
        var older = _registry.Allocate("Cooler screen", Wide("arc"));
        _registry.Patch(older.Id, new PanelDevicePatch { AccentColor = "#abc" });
        var shown = _registry.Allocate("Keyboard screen", Wide("lmk100"), keepApart: _ => true);
        _registry.Patch(shown.Id, new PanelDevicePatch { AccentColor = "#def" });

        var again = _registry.Allocate("Cooler screen", Wide("arc"), keepApart: r => r.Id == shown.Id);

        Assert.Equal(older.Id, again.Id);
        Assert.Equal("#abc", again.AccentColor);
        Assert.Equal(2, _registry.List().Count);
    }

    [Fact]
    public void Allocate_KeepApart_GivesTheCopiedLayoutsAndPresetsTheirOwnIds_AndTheDeckRowFollows()
    {
        var shown = _registry.Allocate("Keyboard screen", Wide("lmk100"));
        var layout = new PanelLayoutDto
        {
            ActivePageId = "p1",
            ImmersiveOnLoadWidgetId = "w1",
            Pages = [new PanelPageDto { Id = "p1", Widgets = [new PanelWidgetDto { Id = "w1", Type = "deck", Size = "2x2" }] }],
        };
        _registry.Patch(shown.Id, new PanelDevicePatch { Layout = layout });
        _registry.CreatePreset(shown.Id, "Desk", out _);
        _store.Update(s => s.StreamDeck.Instances[Nexus.Service.Deck.DeckInstanceResolver.WidgetInstanceId("w1")] = new DeckInstance { Mode = "recentApps" });

        var apart = _registry.Allocate("Cooler screen", Wide("arc"), keepApart: _ => true);

        var stored = _store.Load().PanelDevices[apart.Id];
        var copied = Assert.Single(Assert.Single(stored.Layout!.Pages).Widgets);
        Assert.NotEqual("w1", copied.Id);
        Assert.Equal("deck", copied.Type);
        Assert.NotEqual("p1", stored.Layout.Pages[0].Id);
        Assert.Equal(stored.Layout.Pages[0].Id, stored.Layout.ActivePageId);
        Assert.Equal(copied.Id, stored.Layout.ImmersiveOnLoadWidgetId);
        var preset = Assert.Single(stored.Presets!);
        Assert.Equal(copied.Id, Assert.Single(Assert.Single(preset.Layout!.Pages).Widgets).Id);
        Assert.Equal("recentApps", _store.Load().StreamDeck.Instances[Nexus.Service.Deck.DeckInstanceResolver.WidgetInstanceId(copied.Id)].Mode);
        Assert.Equal("w1", Assert.Single(Assert.Single(_store.Load().PanelDevices[shown.Id].Layout!.Pages).Widgets).Id);
    }

    [Fact]
    public void Allocate_KeepApartFalse_ReusesTheRecordAsBefore()
    {
        var first = _registry.Allocate("Old cooler", Wide("arc"));
        _registry.Patch(first.Id, new PanelDevicePatch { AccentColor = "#abc" });

        var swapped = _registry.Allocate("New cooler", Wide("zmatrices-lcd"), keepApart: _ => false);

        Assert.Equal(first.Id, swapped.Id);
        Assert.Equal("#abc", swapped.AccentColor);
        Assert.Equal("zmatrices-lcd", swapped.Capabilities!.Family);
        Assert.Single(_registry.List());
    }

    [Fact]
    public void SplitOff_CopiesTheLookUnderTheNewName_AndRaisesRecordCreated()
    {
        var source = _registry.Allocate("Keyboard screen", Wide("lmk100"));
        _registry.Patch(source.Id, new PanelDevicePatch { BackgroundColor = "#123456" });
        var created = new List<string>();
        _registry.RecordCreated += r => created.Add(r.Id);

        var split = _registry.SplitOff(source.Id, "Cooler screen", Wide("arc"))!;

        Assert.NotEqual(source.Id, split.Id);
        Assert.Equal("Cooler screen", split.DisplayName);
        Assert.Equal("#123456", split.BackgroundColor);
        Assert.Equal(new[] { split.Id }, created);
        Assert.Equal(2, _registry.List().Count);
        Assert.Null(_registry.SplitOff("missing", "x", Wide("arc")));
    }

    [Fact]
    public void Allocate_Phone_DoesNotDedup()
    {
        var first = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        var second = _registry.Allocate(null, Caps(PanelSurfaces.Phone));

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, _registry.List().Count);
    }

    [Fact]
    public void Allocate_Reuse_PreservesThemeAndName()
    {
        var first = _registry.Allocate("My Q60", Caps(PanelSurfaces.Q60));
        _registry.Patch(first.Id, new PanelDevicePatch { BackgroundColor = "#78350f" });

        var reused = _registry.Allocate(null, Caps(PanelSurfaces.Q60));

        Assert.Equal(first.Id, reused.Id);
        Assert.Equal("My Q60", reused.DisplayName);
        Assert.Equal("#78350f", reused.BackgroundColor);
    }

    // A Y70 kiosk still on the desktop monitor registers with its surface alone.
    [Fact]
    public void Allocate_Reuse_KeepsViewportFactsTheCallerOmits()
    {
        var first = _registry.Allocate(null, new PanelDeviceCapabilities
        {
            Surface = PanelSurfaces.Y70, CssWidth = 1100, CssHeight = 3840, Dpr = 1,
        });

        var reused = _registry.Allocate(null, Caps(PanelSurfaces.Y70));

        Assert.Equal(first.Id, reused.Id);
        Assert.Equal(1100, reused.Capabilities?.CssWidth);
        Assert.Equal(3840, reused.Capabilities?.CssHeight);
    }

    [Fact]
    public void Allocate_SingleInstance_DoesNotHijackDisplayBoundRecord()
    {
        var (display, _) = _registry.AllocateForDisplay("DISP-1", "Monitor", Caps(PanelSurfaces.Q60));

        var allocated = _registry.Allocate(null, Caps(PanelSurfaces.Q60));

        Assert.NotEqual(display.Id, allocated.Id);
        Assert.True(string.IsNullOrEmpty(allocated.DisplayId));
        Assert.Equal(2, _registry.List().Count);
    }

    [Fact]
    public void Patch_WidgetPadding_RoundTripsThroughGet()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));

        var patched = _registry.Patch(record.Id, new PanelDevicePatch { WidgetPadding = 80 });
        var fetched = _registry.Get(record.Id);

        Assert.Equal(80, patched!.WidgetPadding);
        Assert.Equal(80, fetched!.WidgetPadding);
    }

    [Fact]
    public void Allocate_SquareKrakenReusesItsLegacyRoundRecord_ButOtherSquareGlassDoesNot()
    {
        var kraken = new PanelDeviceCapabilities { Surface = PanelSurfaces.LegacyKraken, Family = Nexus.Service.Peripherals.Nzxt.KrakenHub.DeviceId };
        var old = _registry.Allocate(null, kraken);

        var square = _registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.LcdSquare, Family = kraken.Family });
        Assert.Equal(old.Id, square.Id);
        Assert.Equal(PanelSurfaces.LcdSquare, square.Capabilities!.Surface);

        var other = _registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.LcdSquare, Family = "other-lcd" });
        Assert.NotEqual(old.Id, other.Id);
    }

    [Fact]
    public void Allocate_SquareKrakenReclaimingLegacyRecord_KeepsIdThemeAndWidget()
    {
        var krakenFamily = Nexus.Service.Peripherals.Nzxt.KrakenHub.DeviceId;
        var legacy = _registry.Allocate("NZXT Kraken LCD", new PanelDeviceCapabilities
        {
            Surface = PanelSurfaces.LegacyKraken,
            Family = krakenFamily,
            CssWidth = 240,
            CssHeight = 240,
        });
        var layout = new PanelLayoutDto
        {
            LayoutSchemaVersion = 2,
            Surface = PanelSurfaces.LegacyKraken,
            Pages =
            [
                new PanelPageDto
                {
                    Id = "p1",
                    Widgets = [new PanelWidgetDto { Id = "w1", Type = "clock", Size = "2x2round" }],
                },
            ],
        };
        _registry.Patch(legacy.Id, new PanelDevicePatch
        {
            ThemeMode = "light",
            AccentColor = "#8b5cf6",
            WidgetPadding = 40,
            Layout = layout,
        });

        var reclaimed = _registry.Allocate("NZXT Kraken LCD", new PanelDeviceCapabilities
        {
            Surface = PanelSurfaces.LcdSquare,
            Family = krakenFamily,
            CssWidth = 240,
            CssHeight = 240,
        });

        Assert.Equal(legacy.Id, reclaimed.Id);
        Assert.Equal(PanelSurfaces.LcdSquare, reclaimed.Capabilities!.Surface);
        Assert.Equal("light", reclaimed.ThemeMode);
        Assert.Equal("#8b5cf6", reclaimed.AccentColor);
        Assert.Equal(40, reclaimed.WidgetPadding);
        var widget = Assert.Single(Assert.Single(reclaimed.Layout!.Pages).Widgets);
        Assert.Equal("w1", widget.Id);
        Assert.Equal("clock", widget.Type);
        Assert.Equal("2x2round", widget.Size);
    }

    [Fact]
    public void Allocate_RoundKrakenReusesSquareKrakenRecord()
    {
        var krakenFamily = Nexus.Service.Peripherals.Nzxt.KrakenHub.DeviceId;
        var square = _registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.LcdSquare, Family = krakenFamily });

        var round = _registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.LegacyKraken, Family = krakenFamily });

        Assert.Equal(square.Id, round.Id);
        Assert.Equal(PanelSurfaces.LegacyKraken, round.Capabilities!.Surface);
    }

    [Fact]
    public void Allocate_OtherKrakenModels_KeepLegacyRoundSurface()
    {
        var krakenFamily = Nexus.Service.Peripherals.Nzxt.KrakenHub.DeviceId;
        foreach (var model in Nexus.Service.Peripherals.Nzxt.KrakenModel.All.Where(m => m.HasLcd && m.ProductId != 0x300E))
        {
            Assert.False(model.SquareGlass);
            var caps = new PanelDeviceCapabilities
            {
                Surface = PanelSurfaces.LegacyKraken,
                Family = krakenFamily,
                CssWidth = model.LcdWidth,
                CssHeight = model.LcdHeight,
            };
            var allocated = _registry.Allocate($"{model.Name} LCD", caps);
            Assert.Equal(PanelSurfaces.LegacyKraken, allocated.Capabilities!.Surface);
            Assert.Equal(model.LcdWidth, allocated.Capabilities.CssWidth);
            Assert.Equal(model.LcdHeight, allocated.Capabilities.CssHeight);
        }
        Assert.Single(_registry.List());
    }

    [Fact]
    public void Patch_FitToSpace_IsOffUntilSetAndSurvivesOmission()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.LcdRound));
        Assert.Null(record.FitToSpace);

        _registry.Patch(record.Id, new PanelDevicePatch { FitToSpace = true });
        var renamed = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });

        Assert.True(renamed!.FitToSpace);
        Assert.True(_registry.Get(record.Id)!.FitToSpace);
        Assert.False(_registry.Patch(record.Id, new PanelDevicePatch { FitToSpace = false })!.FitToSpace);
    }

    [Fact]
    public void FitToSpace_SurvivesStoreReload_AndStaysScopedToItsDevice()
    {
        var first = _registry.Allocate("Round A", new PanelDeviceCapabilities { Surface = PanelSurfaces.LcdRound, Family = "nzxt-kraken" });
        var second = _registry.Allocate("Round B", new PanelDeviceCapabilities { Surface = PanelSurfaces.LcdRound, Family = "corsair-link-lcd" });
        Assert.NotEqual(first.Id, second.Id);

        _registry.Patch(first.Id, new PanelDevicePatch { FitToSpace = true });
        _store.FlushNow();

        using var reloadedStore = new JsonConfigStore(_path);
        var reloaded = new PanelDeviceRegistry(reloadedStore) { SeeThroughHost = false };

        Assert.True(reloaded.Get(first.Id)!.FitToSpace);
        Assert.Null(reloaded.Get(second.Id)!.FitToSpace);
    }

    [Fact]
    public void Patch_OmittedWidgetPadding_DoesNotClobberStoredValue()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        _registry.Patch(record.Id, new PanelDevicePatch { WidgetPadding = 0 });

        var patched = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });

        Assert.Equal(0, patched!.WidgetPadding);
        Assert.Equal("Renamed", patched.DisplayName);
    }

    [Fact]
    public void Patch_TextColor_RoundTripsAndSurvivesOmission()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        Assert.Null(record.TextColorMode);
        Assert.Null(record.TextColor);

        _registry.Patch(record.Id, new PanelDevicePatch { TextColorMode = "custom", TextColor = "#ff8800" });
        var patched = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });

        Assert.Equal("custom", patched!.TextColorMode);
        Assert.Equal("#ff8800", _registry.Get(record.Id)!.TextColor);
    }

    [Fact]
    public void Patch_Font_SystemFamilyIsTrimmedAndInvalidValuesKeepTheStoredFont()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));

        Assert.Equal("system:Segoe UI", _registry.Patch(record.Id, new PanelDevicePatch { Font = "system:  Segoe UI " })!.Font);
        Assert.Equal("system:Segoe UI", _registry.Patch(record.Id, new PanelDevicePatch { Font = "system:   " })!.Font);
        Assert.Equal("system:Segoe UI", _registry.Patch(record.Id, new PanelDevicePatch { Font = "system:" + new string('a', 129) })!.Font);
        Assert.Equal("oswald", _registry.Patch(record.Id, new PanelDevicePatch { Font = "oswald" })!.Font);
    }

    [Fact]
    public void Patch_Skin_RoundTripsTrimsClearsAndSurvivesOmission()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        Assert.Null(record.Skin);

        _registry.Patch(record.Id, new PanelDevicePatch { Skin = "  lcd " });
        var patched = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });
        Assert.Equal("lcd", patched!.Skin);
        Assert.Equal("lcd", _registry.Get(record.Id)!.Skin);

        Assert.Equal("lcd", _registry.Patch(record.Id, new PanelDevicePatch { Skin = new string('a', 33) })!.Skin);
        Assert.Equal("lcd", _registry.Patch(record.Id, new PanelDevicePatch { Skin = "Bad Id" })!.Skin);
        Assert.Equal("future-skin2", _registry.Patch(record.Id, new PanelDevicePatch { Skin = "future-skin2" })!.Skin);

        Assert.Null(_registry.Patch(record.Id, new PanelDevicePatch { Skin = "" })!.Skin);
    }

    private static Dictionary<string, PanelSkinOverride> Overrides(params (string Skin, string? Accent, string? Font)[] entries)
    {
        return entries.ToDictionary(e => e.Skin, e => new PanelSkinOverride { Accent = e.Accent, Font = e.Font });
    }

    [Fact]
    public void Patch_SkinOverrides_ReplaceClearAndSurviveOmission()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        Assert.Null(record.SkinOverrides);

        _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = Overrides(("arcade", " #ff8800 ", "jura"), ("lcd", null, "system:Fira Code")) });
        var kept = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });
        Assert.Equal(2, kept!.SkinOverrides!.Count);
        Assert.Equal("#ff8800", kept.SkinOverrides["arcade"].Accent);
        Assert.Equal("jura", kept.SkinOverrides["arcade"].Font);
        Assert.Null(kept.SkinOverrides["lcd"].Accent);
        Assert.Equal("system:Fira Code", kept.SkinOverrides["lcd"].Font);

        var replaced = _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = Overrides(("arcade", "#00ff00", null), ("crt", "", " ")) });
        Assert.Equal(new[] { "arcade" }, replaced!.SkinOverrides!.Keys);
        Assert.Equal("#00ff00", replaced.SkinOverrides["arcade"].Accent);
        Assert.Null(replaced.SkinOverrides["arcade"].Font);

        var cleared = _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = new Dictionary<string, PanelSkinOverride>() });
        Assert.Null(cleared!.SkinOverrides);
    }

    [Fact]
    public void Patch_SkinOverrides_InvalidMapIsIgnoredWhole()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = Overrides(("arcade", "#ff8800", null)) });

        var oversize = Enumerable.Range(0, PanelSkinOverrides.MaxEntries + 1).Select(i => ("s" + i, (string?)"#fff", (string?)null)).ToArray();
        foreach (var bad in new[]
        {
            Overrides(("Bad Key", "#fff", null)),
            Overrides(("lcd", "#fff", "system:bad;family")),
            Overrides(oversize),
        })
        {
            var after = _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = bad });
            Assert.Equal(new[] { "arcade" }, after!.SkinOverrides!.Keys);
        }
    }

    [Theory]
    [InlineData("Bad Key", "#fff", null, "invalid_skin")]
    [InlineData(" arcade", "#fff", null, "invalid_skin")]
    [InlineData("", "#fff", null, "invalid_skin")]
    [InlineData("lcd", "#fff", "system:bad;family", "invalid_font")]
    [InlineData("lcd", "#fff", "jura", null)]
    public void Validate_ReportsTheRouteErrorCode(string skin, string? accent, string? font, string? expected)
    {
        Assert.Equal(expected, PanelSkinOverrides.Validate(Overrides((skin, accent, font))));
    }

    [Fact]
    public void Validate_RejectsMoreEntriesThanTheCap()
    {
        var full = Enumerable.Range(0, PanelSkinOverrides.MaxEntries).Select(i => ("s" + i, (string?)"#fff", (string?)null)).ToArray();
        Assert.Null(PanelSkinOverrides.Validate(Overrides(full)));
        Assert.Equal("invalid_skin", PanelSkinOverrides.Validate(Overrides(full.Append(("extra", "#fff", null)).ToArray())));
    }

    [Fact]
    public void SkinOverrides_SnapshotsAndPresetsDeepCopy()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = Overrides(("arcade", "#ff8800", "jura")) });

        var snapshot = _registry.Get(record.Id)!;
        snapshot.SkinOverrides!["arcade"].Accent = "#000000";
        snapshot.SkinOverrides.Remove("arcade");
        Assert.Equal("#ff8800", _registry.Get(record.Id)!.SkinOverrides!["arcade"].Accent);

        _registry.CreatePreset(record.Id, "Desk", out _);
        var presets = _store.Load().PanelDevices[record.Id].Presets!.Single();
        Assert.Equal("jura", presets.SkinOverrides!["arcade"].Font);
        _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = Overrides(("arcade", "#123456", null)) });
        Assert.Equal("jura", _store.Load().PanelDevices[record.Id].Presets!.Single().SkinOverrides!["arcade"].Font);
    }

    [Fact]
    public void SkinOverrides_NullEntryFromDiskIsToleratedByCloneAndPatch()
    {
        var disk = System.Text.Json.JsonSerializer.Deserialize("{\"skinOverrides\":{\"arcade\":null,\"lcd\":{\"font\":\"jura\"}}}", Nexus.Service.Serialization.PersistenceJsonContext.Default.PanelDeviceRecord)!;
        Assert.Null(disk.SkinOverrides!["arcade"]);

        var clone = PanelSkinOverrides.Clone(disk.SkinOverrides)!;
        Assert.Equal(new[] { "lcd" }, clone.Keys);

        var to = new PanelDeviceRecord();
        PanelProfileData.CopyLook(disk, to);
        Assert.Equal(new[] { "lcd" }, to.SkinOverrides!.Keys);

        Assert.True(PanelSkinOverrides.TryNormalize(disk.SkinOverrides, out var normalized));
        Assert.Equal(new[] { "lcd" }, normalized!.Keys);
    }

    [Fact]
    public void SkinOverrides_ProfileCopyLookCarriesTheMapAsADeepCopy()
    {
        var from = new PanelDeviceRecord { SkinOverrides = Overrides(("arcade", "#ff8800", "jura")) };
        var to = new PanelDeviceRecord();

        PanelProfileData.CopyLook(from, to);
        from.SkinOverrides["arcade"].Accent = "#000000";

        Assert.Equal("#ff8800", to.SkinOverrides!["arcade"].Accent);
        Assert.Equal("jura", to.SkinOverrides["arcade"].Font);
    }

    [Fact]
    public void SkinOverrides_RoundTripThroughBothJsonContexts()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = Overrides(("arcade", "#ff8800", "jura")) });
        var stored = _registry.Get(record.Id)!;

        var wire = System.Text.Json.JsonSerializer.Serialize(stored, Nexus.Service.Serialization.AppJsonContext.Default.PanelDeviceRecord);
        Assert.Contains("\"skinOverrides\":{\"arcade\":{\"accent\":\"#ff8800\",\"font\":\"jura\"}}", wire);
        var persisted = System.Text.Json.JsonSerializer.Serialize(stored, Nexus.Service.Serialization.PersistenceJsonContext.Default.PanelDeviceRecord);
        var back = System.Text.Json.JsonSerializer.Deserialize(persisted, Nexus.Service.Serialization.PersistenceJsonContext.Default.PanelDeviceRecord);
        Assert.Equal("jura", back!.SkinOverrides!["arcade"].Font);

        var patch = System.Text.Json.JsonSerializer.Deserialize("{\"skinOverrides\":{\"lcd\":{\"accent\":\"#111111\"}}}", Nexus.Service.Serialization.AppJsonContext.Default.PanelDevicePatch);
        Assert.Equal("#111111", patch!.SkinOverrides!["lcd"].Accent);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize("{}", Nexus.Service.Serialization.PersistenceJsonContext.Default.PanelDeviceRecord)!.SkinOverrides);
    }

    [Fact]
    public void Patch_SkinOverrides_BackgroundModeAndEffectNormalizeAndRoundTrip()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        var map = new Dictionary<string, PanelSkinOverride>
        {
            ["neon"] = new() { BackgroundMode = " shader ", BackgroundEffect = "aurora" },
            ["lcd"] = new() { BackgroundMode = "solid", BackgroundEffect = "plasma" },
            ["crt"] = new() { BackgroundMode = " ", BackgroundEffect = "plasma" },
            ["hud"] = new() { BackgroundMode = "media" },
        };
        var patched = _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = map })!;

        Assert.Equal(new[] { "hud", "lcd", "neon" }, patched.SkinOverrides!.Keys.Order());
        Assert.Equal("shader", patched.SkinOverrides["neon"].BackgroundMode);
        Assert.Equal("aurora", patched.SkinOverrides["neon"].BackgroundEffect);
        Assert.Equal("solid", patched.SkinOverrides["lcd"].BackgroundMode);
        Assert.Null(patched.SkinOverrides["lcd"].BackgroundEffect);
        Assert.Equal("media", patched.SkinOverrides["hud"].BackgroundMode);

        var stored = _registry.Get(record.Id)!;
        var wire = System.Text.Json.JsonSerializer.Serialize(stored, Nexus.Service.Serialization.AppJsonContext.Default.PanelDeviceRecord);
        Assert.Contains("\"neon\":{\"backgroundMode\":\"shader\",\"backgroundEffect\":\"aurora\"}", wire);
        var persisted = System.Text.Json.JsonSerializer.Serialize(stored, Nexus.Service.Serialization.PersistenceJsonContext.Default.PanelDeviceRecord);
        var back = System.Text.Json.JsonSerializer.Deserialize(persisted, Nexus.Service.Serialization.PersistenceJsonContext.Default.PanelDeviceRecord)!;
        Assert.Equal("aurora", back.SkinOverrides!["neon"].BackgroundEffect);
        var patch = System.Text.Json.JsonSerializer.Deserialize("{\"skinOverrides\":{\"lcd\":{\"backgroundMode\":\"solid\"}}}", Nexus.Service.Serialization.AppJsonContext.Default.PanelDevicePatch)!;
        Assert.Equal("solid", patch.SkinOverrides!["lcd"].BackgroundMode);

        var clone = PanelSkinOverrides.Clone(stored.SkinOverrides)!;
        stored.SkinOverrides!["neon"].BackgroundEffect = "fire";
        Assert.Equal("aurora", clone["neon"].BackgroundEffect);
    }

    [Theory]
    [InlineData("gradient", null, "invalid_background")]
    [InlineData("shader", "Bad Effect", "invalid_background")]
    [InlineData("shader", "aurora", null)]
    [InlineData("skin", null, null)]
    [InlineData("", null, null)]
    public void Validate_ChecksTheBackgroundModeAndEffect(string mode, string? effect, string? expected)
    {
        var map = new Dictionary<string, PanelSkinOverride> { ["neon"] = new() { BackgroundMode = mode, BackgroundEffect = effect } };
        Assert.Equal(expected, PanelSkinOverrides.Validate(map));
    }

    [Fact]
    public void Patch_SkinOverrides_EffectWithNullModeIsDroppedAndTheAccentEntryKept()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        var map = new Dictionary<string, PanelSkinOverride> { ["neon"] = new() { Accent = "#ff8800", BackgroundEffect = "aurora" } };

        var patched = _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = map })!;

        Assert.Equal("#ff8800", patched.SkinOverrides!["neon"].Accent);
        Assert.Null(patched.SkinOverrides["neon"].BackgroundMode);
        Assert.Null(patched.SkinOverrides["neon"].BackgroundEffect);
    }

    [Fact]
    public void Patch_SkinOverrides_InvalidEffectOnANonShaderModeIsAcceptedAndDropped()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        var map = new Dictionary<string, PanelSkinOverride> { ["neon"] = new() { BackgroundMode = "solid", BackgroundEffect = "Bad Effect" } };

        Assert.Null(PanelSkinOverrides.Validate(map));
        var patched = _registry.Patch(record.Id, new PanelDevicePatch { SkinOverrides = map })!;

        Assert.Equal("solid", patched.SkinOverrides!["neon"].BackgroundMode);
        Assert.Null(patched.SkinOverrides["neon"].BackgroundEffect);
    }

    [Fact]
    public void Patch_Font_RoundTripsAndSurvivesOmission()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        Assert.Null(record.Font);

        _registry.Patch(record.Id, new PanelDevicePatch { Font = "oswald" });
        var patched = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });

        Assert.Equal("oswald", patched!.Font);
        Assert.Equal("oswald", _registry.Get(record.Id)!.Font);

        Assert.Null(_registry.Patch(record.Id, new PanelDevicePatch { Font = "" })!.Font);
    }

    /// <summary>
    /// The service stores null until explicitly patched, same as WidgetOpacity/
    /// WidgetLabels; the default percent is applied client-side.
    /// </summary>
    [Fact]
    public void Allocate_WidgetPadding_AbsentIsNullNotServerDefaulted()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));

        Assert.Null(record.WidgetPadding);
    }

    [Fact]
    public void Patch_Backdrop_RoundTripsThroughGet()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Monitor));
        Assert.Null(record.Backdrop);

        var patched = _registry.Patch(record.Id, new PanelDevicePatch { Backdrop = "desktop" });
        var fetched = _registry.Get(record.Id);

        Assert.Equal("desktop", patched!.Backdrop);
        Assert.Equal("desktop", fetched!.Backdrop);
    }

    [Fact]
    public void Patch_Backdrop_NormalizesCaseAndSurroundingSpace()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Monitor));

        var patched = _registry.Patch(record.Id, new PanelDevicePatch { Backdrop = "  Wallpaper " });

        Assert.Equal("wallpaper", patched!.Backdrop);
    }

    // An unrecognised value must not clear the stored mode: the client would
    // silently fall back to its per-surface default on the next read.
    [Fact]
    public void Patch_UnknownBackdrop_LeavesTheStoredValue()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Monitor));
        _registry.Patch(record.Id, new PanelDevicePatch { Backdrop = "desktop" });

        var patched = _registry.Patch(record.Id, new PanelDevicePatch { Backdrop = "nonsense" });

        Assert.Equal("desktop", patched!.Backdrop);
    }

    [Fact]
    public void Patch_OmittedBackdrop_DoesNotClobberStoredValue()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Monitor));
        _registry.Patch(record.Id, new PanelDevicePatch { Backdrop = "theme" });

        var patched = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });

        Assert.Equal("theme", patched!.Backdrop);
    }

    // The Y70 kiosk opens from hardware detection, so the host reads its
    // backdrop off this lookup rather than a display assignment.
    [Fact]
    public void GetY70Backdrop_ReturnsTheY70RecordsBackdrop()
    {
        Assert.Equal("", _registry.GetY70Backdrop());

        var monitor = _registry.Allocate(null, Caps(PanelSurfaces.Monitor));
        _registry.Patch(monitor.Id, new PanelDevicePatch { Backdrop = "desktop" });
        Assert.Equal("", _registry.GetY70Backdrop());

        var y70 = _registry.Allocate(null, Caps(PanelSurfaces.Y70));
        _registry.Patch(y70.Id, new PanelDevicePatch { Backdrop = "desktop" });

        Assert.Equal("desktop", _registry.GetY70Backdrop());
    }

    [Fact]
    public void UnsetBackdrop_StaysUnsetUntilLatched()
    {
        var registry = new PanelDeviceRegistry(_store) { SeeThroughHost = true };
        var (monitor, _) = registry.AllocateForDisplay("DISP-1", null, Caps(PanelSurfaces.Monitor));
        var y70 = registry.Allocate(null, Caps(PanelSurfaces.Y70));

        Assert.Null(monitor.Backdrop);
        Assert.Null(registry.Get(y70.Id)!.Backdrop);
        Assert.Equal("", registry.GetY70Backdrop());
        Assert.Equal("", Assert.Single(registry.ListAssignments()).Backdrop);
        Assert.True(registry.HasUnsetDesktopBackdrop());
    }

    [Fact]
    public void LatchDesktopBackdrop_StoresDesktopOnce()
    {
        var registry = new PanelDeviceRegistry(_store) { SeeThroughHost = true };
        var (monitor, _) = registry.AllocateForDisplay("DISP-1", null, Caps(PanelSurfaces.Monitor));
        var y70 = registry.Allocate(null, Caps(PanelSurfaces.Y70));

        Assert.Equal(new[] { monitor.Id, y70.Id }.OrderBy(x => x), registry.LatchDesktopBackdrop().OrderBy(x => x));

        Assert.Equal("desktop", _store.Load().PanelDevices[monitor.Id].Backdrop);
        Assert.Equal("desktop", _store.Load().PanelDevices[y70.Id].Backdrop);
        Assert.Equal("desktop", registry.GetY70Backdrop());
        Assert.Equal("desktop", Assert.Single(registry.ListAssignments()).Backdrop);
        Assert.False(registry.HasUnsetDesktopBackdrop());
        Assert.Empty(registry.LatchDesktopBackdrop());
    }

    [Fact]
    public void LatchDesktopBackdrop_CoversPresetsSavedWhileUnset()
    {
        var registry = new PanelDeviceRegistry(_store) { SeeThroughHost = true };
        var (monitor, _) = registry.AllocateForDisplay("DISP-1", null, Caps(PanelSurfaces.Monitor));
        var saved = registry.CreatePreset(monitor.Id, "Desk", out _)!.Presets.Single();
        registry.CreatePreset(monitor.Id, "Game", out _);

        registry.LatchDesktopBackdrop();
        registry.ActivatePreset(monitor.Id, saved.Id);

        Assert.Equal("desktop", registry.Get(monitor.Id)!.Backdrop);
    }

    [Fact]
    public void LatchDesktopBackdrop_ExplicitChoiceWins_ResetUnsets()
    {
        var registry = new PanelDeviceRegistry(_store) { SeeThroughHost = true };
        var (monitor, _) = registry.AllocateForDisplay("DISP-1", null, Caps(PanelSurfaces.Monitor));
        registry.Patch(monitor.Id, new PanelDevicePatch { Backdrop = "wallpaper" });

        Assert.Empty(registry.LatchDesktopBackdrop());
        Assert.Equal("wallpaper", registry.Get(monitor.Id)!.Backdrop);

        Assert.Null(registry.ResetToDefaults(monitor.Id)!.Backdrop);
        Assert.True(registry.HasUnsetDesktopBackdrop());
    }

    [Fact]
    public void LatchDesktopBackdrop_SkipsY70InCompatibilityMode()
    {
        _store.Update(s => s.Y70.CompatibilityRendering = true);
        var registry = new PanelDeviceRegistry(_store) { SeeThroughHost = true };
        var y70 = registry.Allocate(null, Caps(PanelSurfaces.Y70));
        var (monitor, _) = registry.AllocateForDisplay("DISP-1", null, Caps(PanelSurfaces.Monitor));

        Assert.Equal(new[] { monitor.Id }, registry.LatchDesktopBackdrop());
        Assert.Null(registry.Get(y70.Id)!.Backdrop);
        Assert.Equal("", registry.GetY70Backdrop());
    }

    [Theory]
    [InlineData(PanelSurfaces.Phone)]
    [InlineData(PanelSurfaces.Q60)]
    [InlineData(PanelSurfaces.Monitor)]
    public void LatchDesktopBackdrop_SkipsSurfacesWithoutADesktopBehind(string surface)
    {
        var registry = new PanelDeviceRegistry(_store) { SeeThroughHost = true };
        var record = registry.Allocate(null, Caps(surface));

        Assert.False(registry.HasUnsetDesktopBackdrop());
        Assert.Empty(registry.LatchDesktopBackdrop());
        Assert.Null(registry.Get(record.Id)!.Backdrop);
    }

    [Fact]
    public void LatchDesktopBackdrop_DoesNothingOnOpaqueKioskHost()
    {
        var (monitor, _) = _registry.AllocateForDisplay("DISP-1", null, Caps(PanelSurfaces.Monitor));
        _registry.Allocate(null, Caps(PanelSurfaces.Y70));

        Assert.False(_registry.HasUnsetDesktopBackdrop());
        Assert.Empty(_registry.LatchDesktopBackdrop());
        Assert.Null(_registry.Get(monitor.Id)!.Backdrop);
    }

    [Fact]
    public void Patch_BackgroundFrostLevel_RoundTripsAndSurvivesUnrelatedPatch()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        Assert.Null(record.BackgroundFrostLevel);

        var patched = _registry.Patch(record.Id, new PanelDevicePatch { BackgroundFrostLevel = 75 });
        Assert.Equal(75, patched!.BackgroundFrostLevel);
        Assert.Equal(75, _registry.Get(record.Id)!.BackgroundFrostLevel);

        var renamed = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });
        Assert.Equal(75, renamed!.BackgroundFrostLevel);

        // 0 is a real value (frost off), not "no change".
        var off = _registry.Patch(record.Id, new PanelDevicePatch { BackgroundFrostLevel = 0 });
        Assert.Equal(0, off!.BackgroundFrostLevel);
    }

    [Fact]
    public void Patch_ImmersiveBackdrop_RoundTripsAndSurvivesUnrelatedPatch()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        Assert.Null(record.ImmersiveBackdrop);

        var off = _registry.Patch(record.Id, new PanelDevicePatch { ImmersiveBackdrop = false });
        Assert.False(off!.ImmersiveBackdrop);
        Assert.False(_registry.Get(record.Id)!.ImmersiveBackdrop);

        var renamed = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });
        Assert.False(renamed!.ImmersiveBackdrop);

        var on = _registry.Patch(record.Id, new PanelDevicePatch { ImmersiveBackdrop = true });
        Assert.True(on!.ImmersiveBackdrop);
    }

    [Fact]
    public void Patch_Selections_RoundTripSurviveUnrelatedPatchAndEmptyReplaces()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        Assert.Null(record.LightingSelection);
        Assert.Null(record.CoolingSelection);

        var set = _registry.Patch(record.Id, new PanelDevicePatch
        {
            LightingSelection = new List<string> { "d1", "d2" },
            CoolingSelection = new List<string> { "f1" },
        });
        Assert.Equal(new[] { "d1", "d2" }, set!.LightingSelection);
        Assert.Equal(new[] { "f1" }, _registry.Get(record.Id)!.CoolingSelection);

        var renamed = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });
        Assert.Equal(new[] { "d1", "d2" }, renamed!.LightingSelection);
        Assert.Equal(new[] { "f1" }, renamed.CoolingSelection);

        var cleared = _registry.Patch(record.Id, new PanelDevicePatch { LightingSelection = new List<string>() });
        Assert.Empty(cleared!.LightingSelection!);
        Assert.Equal(new[] { "f1" }, cleared.CoolingSelection);
    }

    [Fact]
    public void Patch_Selections_PanelsStayIndependent()
    {
        var a = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        var b = _registry.Allocate(null, Caps(PanelSurfaces.Phone));

        _registry.Patch(a.Id, new PanelDevicePatch { LightingSelection = new List<string> { "x" } });

        Assert.Null(_registry.Get(b.Id)!.LightingSelection);
        Assert.Equal(new[] { "x" }, _registry.Get(a.Id)!.LightingSelection);
    }

    [Fact]
    public void Patch_Selections_ReturnedListIsACopy()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        var input = new List<string> { "a" };
        var patched = _registry.Patch(record.Id, new PanelDevicePatch { CoolingSelection = input });

        input.Add("from-input");
        patched!.CoolingSelection!.Add("from-returned");
        _registry.Get(record.Id)!.CoolingSelection!.Add("from-get");

        Assert.Equal(new[] { "a" }, _registry.Get(record.Id)!.CoolingSelection);
    }

    [Fact]
    public void Patch_Selections_SurviveReload()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        _registry.Patch(record.Id, new PanelDevicePatch
        {
            LightingSelection = new List<string> { "d1" },
            CoolingSelection = new List<string>(),
        });
        _store.FlushNow();

        using var store2 = new JsonConfigStore(_path);
        var reloaded = new PanelDeviceRegistry(store2) { SeeThroughHost = false }.Get(record.Id)!;

        Assert.Equal(new[] { "d1" }, reloaded.LightingSelection);
        Assert.Empty(reloaded.CoolingSelection!);
    }

    [Fact]
    public void Patch_GaugeGradient_RoundTripsCopiesAndResets()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        Assert.Null(record.GaugeGradient);

        var stops = new List<PanelGaugeGradientStop>
        {
            new() { At = 0, Color = "#2563eb" },
            new() { At = 0.7, Color = "#f59e0b" },
            new() { At = 1, Color = "#ef4444" },
        };
        var patched = _registry.Patch(record.Id, new PanelDevicePatch { GaugeGradient = stops });
        Assert.Equal(3, patched!.GaugeGradient!.Count);
        Assert.Equal(0.7, patched.GaugeGradient[1].At);
        Assert.Equal("#f59e0b", patched.GaugeGradient[1].Color);

        // The record holds its own copy: mutating the caller's list changes nothing.
        stops[1].Color = "#000000";
        Assert.Equal("#f59e0b", _registry.Get(record.Id)!.GaugeGradient![1].Color);

        var renamed = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });
        Assert.Equal(3, renamed!.GaugeGradient!.Count);

        var reset = _registry.ResetToDefaults(record.Id);
        Assert.Null(reset!.GaugeGradient);
    }

    [Fact]
    public void Patch_BackgroundMediaSlideshow_RoundTripsAndSurvivesUnrelatedPatch()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));
        Assert.Null(record.BackgroundMediaSlideshow);
        Assert.Null(record.BackgroundMediaInterval);

        var patched = _registry.Patch(record.Id, new PanelDevicePatch
        {
            BackgroundMediaSlideshow = true,
            BackgroundMediaInterval = 60,
            BackgroundMediaShuffle = true,
            BackgroundMediaFinishVideos = false,
        });
        Assert.True(patched!.BackgroundMediaSlideshow);
        Assert.Equal(60, patched.BackgroundMediaInterval);
        Assert.True(patched.BackgroundMediaShuffle);
        Assert.False(patched.BackgroundMediaFinishVideos);

        var renamed = _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" });
        Assert.True(renamed!.BackgroundMediaSlideshow);
        Assert.Equal(60, renamed.BackgroundMediaInterval);

        // false is a real value (slideshow off), not "no change".
        var off = _registry.Patch(record.Id, new PanelDevicePatch { BackgroundMediaSlideshow = false });
        Assert.False(off!.BackgroundMediaSlideshow);
        Assert.Equal(60, off.BackgroundMediaInterval);

        var ordered = _registry.Patch(record.Id, new PanelDevicePatch { BackgroundMediaOrder = new List<string> { "b", "a" } });
        Assert.Equal(new[] { "b", "a" }, ordered!.BackgroundMediaOrder);
        Assert.Equal(new[] { "b", "a" }, _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Again" })!.BackgroundMediaOrder);
    }

    [Fact]
    public void ResetToDefaults_ClearsCustomizations_KeepsIdentity()
    {
        var record = _registry.Allocate("My Panel", Caps(PanelSurfaces.Phone));
        _registry.Patch(record.Id, new PanelDevicePatch
        {
            Layout = new PanelLayoutDto { Surface = PanelSurfaces.Phone },
            ThemeMode = "light",
            AccentColor = "#8b5cf6",
            BackgroundColor = "#1f0d36",
            BackgroundColorLight = "#f3e8ff",
            BackgroundMode = "shader",
            BackgroundEffect = "plasma",
            BackgroundTemplate = 2,
            BackgroundTemplates = new Dictionary<string, int> { ["plasma"] = 2 },
            BackgroundOpacity = 0.3,
            Backdrop = "desktop",
            BackgroundMediaId = "asset-1",
            BackgroundMediaType = "static",
            BackgroundMediaSlideshow = true,
            BackgroundMediaInterval = 300,
            BackgroundMediaShuffle = true,
            BackgroundMediaFinishVideos = false,
            BackgroundMediaOrder = new List<string> { "asset-2", "asset-1" },
            BackgroundFrostLevel = 100,
            ImmersiveBackdrop = false,
            LightingSelection = new List<string> { "l1" },
            CoolingSelection = new List<string> { "c1" },
            WidgetOpacity = 0.7,
            WidgetLabels = true,
            WidgetPadding = 25,
            Font = "tektur",
            Skin = "lcd",
            SkinOverrides = Overrides(("lcd", "#ff8800", "jura")),
            ThemeSyncWithDesktop = false,
            AccentSyncWithDesktop = false,
        });

        var reset = _registry.ResetToDefaults(record.Id);

        Assert.NotNull(reset);
        Assert.Equal(record.Id, reset!.Id);
        Assert.Equal("My Panel", reset.DisplayName);
        Assert.Equal(record.FirstSeenAt, reset.FirstSeenAt);
        Assert.NotNull(reset.Capabilities);
        Assert.Null(reset.Layout);
        Assert.Null(reset.ThemeMode);
        Assert.Null(reset.AccentColor);
        Assert.Null(reset.BackgroundColor);
        Assert.Null(reset.BackgroundColorLight);
        Assert.Null(reset.BackgroundMode);
        Assert.Null(reset.BackgroundEffect);
        Assert.Null(reset.BackgroundTemplate);
        Assert.Null(reset.BackgroundTemplates);
        Assert.Null(reset.BackgroundOpacity);
        Assert.Null(reset.Backdrop);
        Assert.Null(reset.BackgroundMediaId);
        Assert.Null(reset.BackgroundMediaType);
        Assert.Null(reset.BackgroundMediaSlideshow);
        Assert.Null(reset.BackgroundMediaInterval);
        Assert.Null(reset.BackgroundMediaShuffle);
        Assert.Null(reset.BackgroundMediaFinishVideos);
        Assert.Null(reset.BackgroundMediaOrder);
        Assert.Null(reset.BackgroundFrostLevel);
        Assert.Null(reset.ImmersiveBackdrop);
        Assert.Null(reset.LightingSelection);
        Assert.Null(reset.CoolingSelection);
        Assert.Null(reset.WidgetOpacity);
        Assert.Null(reset.WidgetLabels);
        Assert.Null(reset.WidgetPadding);
        Assert.Null(reset.Font);
        Assert.Null(reset.Skin);
        Assert.Null(reset.SkinOverrides);
        Assert.Null(reset.ThemeSyncWithDesktop);
        Assert.Null(reset.AccentSyncWithDesktop);
        Assert.Null(_registry.Get(record.Id)!.Layout);
    }

    [Fact]
    public void AlwaysOnTop_DefaultsOn_PatchAppliesOnlyToDisplayBoundRecords()
    {
        var (record, _) = _registry.AllocateForDisplay("DISPLAY-1", "Edge", Caps(PanelSurfaces.Monitor));
        Assert.Null(record.AlwaysOnTop);
        // A generic display is on top only while see-through.
        _registry.Patch(record.Id, new PanelDevicePatch { Backdrop = "desktop" });
        Assert.True(Assert.Single(_registry.ListAssignments()).AlwaysOnTop);

        var patched = _registry.Patch(record.Id, new PanelDevicePatch { AlwaysOnTop = false });

        Assert.False(patched!.AlwaysOnTop);
        Assert.False(Assert.Single(_registry.ListAssignments()).AlwaysOnTop);
    }

    [Fact]
    public void WidgetsLocked_DefaultsUnlocked_PatchAppliesOnlyToDisplayBoundRecords()
    {
        var (display, _) = _registry.AllocateForDisplay("DISPLAY-1", "Edge", Caps(PanelSurfaces.Monitor));
        var other = _registry.Allocate("Q-series", Caps(PanelSurfaces.Q60));
        Assert.Null(display.WidgetsLocked);

        Assert.True(_registry.Patch(display.Id, new PanelDevicePatch { WidgetsLocked = true })!.WidgetsLocked);
        Assert.True(_registry.Patch(display.Id, new PanelDevicePatch { DisplayName = "Renamed" })!.WidgetsLocked);
        Assert.False(_registry.Patch(display.Id, new PanelDevicePatch { WidgetsLocked = false })!.WidgetsLocked);

        Assert.Null(_registry.Patch(other.Id, new PanelDevicePatch { WidgetsLocked = true })!.WidgetsLocked);
    }

    [Fact]
    public void RestrictedMode_DefaultsFalse_AndSerializesAsRestrictedMode()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Y70));
        Assert.Null(record.RestrictedMode);

        var json = System.Text.Json.JsonSerializer.Serialize(record, Nexus.Service.Serialization.AppJsonContext.Default.PanelDeviceRecord);
        var persisted = System.Text.Json.JsonSerializer.Serialize(record, Nexus.Service.Serialization.PersistenceJsonContext.Default.PanelDeviceRecord);

        Assert.DoesNotContain("restrictedMode", json);
        Assert.DoesNotContain("restrictedMode", persisted);

        _registry.Patch(record.Id, new PanelDevicePatch { RestrictedMode = true });
        Assert.Contains("\"restrictedMode\":true", System.Text.Json.JsonSerializer.Serialize(_registry.Get(record.Id), Nexus.Service.Serialization.AppJsonContext.Default.PanelDeviceRecord));
        _registry.Patch(record.Id, new PanelDevicePatch { RestrictedMode = false });
        Assert.Null(_registry.Get(record.Id)!.RestrictedMode);
    }

    [Theory]
    [InlineData(PanelSurfaces.Y70)]
    [InlineData(PanelSurfaces.Q60)]
    [InlineData(PanelSurfaces.Phone)]
    public void RestrictedMode_PatchAppliesToAnyPanelKind_AndOtherPatchesKeepIt(string surface)
    {
        var record = _registry.Allocate(null, Caps(surface));

        Assert.True(_registry.Patch(record.Id, new PanelDevicePatch { RestrictedMode = true })!.RestrictedMode);
        Assert.True(_registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" })!.RestrictedMode);
        Assert.Null(_registry.Patch(record.Id, new PanelDevicePatch { RestrictedMode = false })!.RestrictedMode);
    }

    [Fact]
    public void RestrictedMode_AppliesToDisplayBoundRecords_AndSurvivesReload()
    {
        var (display, _) = _registry.AllocateForDisplay("DISPLAY-1", "Edge", Caps(PanelSurfaces.Monitor));
        var y70 = _registry.Allocate(null, Caps(PanelSurfaces.Y70));
        _registry.Patch(display.Id, new PanelDevicePatch { RestrictedMode = true });
        _registry.Patch(y70.Id, new PanelDevicePatch { RestrictedMode = true });
        _store.FlushNow();

        using var store2 = new JsonConfigStore(_path);
        var reloaded = new PanelDeviceRegistry(store2) { SeeThroughHost = false };

        Assert.True(reloaded.Get(display.Id)!.RestrictedMode);
        Assert.True(reloaded.Get(y70.Id)!.RestrictedMode);
    }

    [Fact]
    public void ResetToDefaults_KeepsRestrictedMode()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Y70));
        _registry.Patch(record.Id, new PanelDevicePatch { RestrictedMode = true });

        Assert.True(_registry.ResetToDefaults(record.Id)!.RestrictedMode);
    }

    [Fact]
    public void ResetToDefaults_ClearsTheWidgetsLock()
    {
        var (record, _) = _registry.AllocateForDisplay("DISPLAY-1", "Edge", Caps(PanelSurfaces.Monitor));
        _registry.Patch(record.Id, new PanelDevicePatch { WidgetsLocked = true });

        var reset = _registry.ResetToDefaults(record.Id);

        Assert.Null(reset!.WidgetsLocked);
        Assert.Null(_registry.Get(record.Id)!.WidgetsLocked);
    }

    [Fact]
    public void WidgetsLocked_round_trips_through_the_record_json()
    {
        var record = new PanelDeviceRecord { Id = "p", WidgetsLocked = true };

        var json = System.Text.Json.JsonSerializer.Serialize(record, Nexus.Service.Serialization.AppJsonContext.Default.PanelDeviceRecord);

        Assert.Contains("\"widgetsLocked\":true", json);
    }

    [Fact]
    public void ResetToDefaults_DisplayBound_KeepsBindingEnabledAndMonitorSettings()
    {
        var (record, _) = _registry.AllocateForDisplay("DISPLAY-1", "Edge", Caps(PanelSurfaces.Monitor));
        _registry.Patch(record.Id, new PanelDevicePatch { ReserveMonitor = false, AutoOrient = false, KeepCursorOff = true, AlwaysOnTop = false, BackgroundFrostLevel = 25 });

        var reset = _registry.ResetToDefaults(record.Id);

        Assert.NotNull(reset);
        Assert.Equal("DISPLAY-1", reset!.DisplayId);
        Assert.NotEqual(false, reset.Enabled);
        // Monitor behavior is hardware scope; personalization keeps it.
        Assert.False(reset.ReserveMonitor);
        Assert.False(reset.AutoOrient);
        Assert.True(reset.KeepCursorOff);
        Assert.True(Assert.Single(_registry.ListAssignments()).KeepCursorOff);
        Assert.False(reset.AlwaysOnTop);
        Assert.False(Assert.Single(_registry.ListAssignments()).AlwaysOnTop);
        Assert.Null(reset.BackgroundFrostLevel);
    }

    [Fact]
    public void ResetHardwareSettings_ClearsMonitorBehavior_KeepsPersonalization()
    {
        var (record, _) = _registry.AllocateForDisplay("DISPLAY-1", "Edge", Caps(PanelSurfaces.Monitor));
        _registry.Patch(record.Id, new PanelDevicePatch { ReserveMonitor = false, AutoOrient = false, KeepCursorOff = true, AlwaysOnTop = false, BackgroundFrostLevel = 25 });
        _registry.UpdateXeneonEdgeSettings("DISPLAY-1", new XeneonEdgeSettingsDto { Brightness = 5 });
        _registry.Patch(record.Id, new PanelDevicePatch { Backdrop = "desktop" });

        var reset = _registry.ResetHardwareSettings(record.Id);

        Assert.NotNull(reset);
        Assert.Null(reset!.ReserveMonitor);
        Assert.Null(reset.AutoOrient);
        Assert.Null(reset.KeepCursorOff);
        Assert.False(Assert.Single(_registry.ListAssignments()).KeepCursorOff);
        Assert.Null(reset.AlwaysOnTop);
        Assert.True(Assert.Single(_registry.ListAssignments()).AlwaysOnTop);
        Assert.Null(reset.XeneonEdgeSettings);
        // Personalization is the other scope; hardware reset keeps it.
        Assert.Equal(25, reset.BackgroundFrostLevel);
        Assert.Equal("DISPLAY-1", reset.DisplayId);
    }

    [Fact]
    public void A_persisted_legacy_highResolution_false_loads_and_the_patch_field_is_ignored()
    {
        var record = System.Text.Json.JsonSerializer.Deserialize(
            "{\"id\":\"p1\",\"highResolution\":false}",
            Nexus.Service.Serialization.PersistenceJsonContext.Default.PanelDeviceRecord);
        Assert.NotNull(record);
        Assert.DoesNotContain("highResolution", System.Text.Json.JsonSerializer.Serialize(
            record, Nexus.Service.Serialization.PersistenceJsonContext.Default.PanelDeviceRecord));

        var allocated = _registry.Allocate("Screen", Caps(PanelSurfaces.Monitor));
        var patched = _registry.Patch(allocated.Id, new PanelDevicePatch { HighResolution = false, DisplayName = "Renamed" })!;

        Assert.Equal("Renamed", patched.DisplayName);
    }

    [Fact]
    public void WidgetSize_takes_only_known_values_and_survives_a_hardware_reset()
    {
        var record = _registry.Allocate("Q-series", Caps(PanelSurfaces.Q60));

        Assert.Equal("small", _registry.Patch(record.Id, new PanelDevicePatch { WidgetSize = "small" })!.WidgetSize);
        Assert.Equal("small", _registry.Patch(record.Id, new PanelDevicePatch { WidgetSize = "huge" })!.WidgetSize);
        Assert.Equal("midlarge", _registry.Patch(record.Id, new PanelDevicePatch { WidgetSize = PanelWidgetSizes.MidLarge })!.WidgetSize);
        Assert.Equal("medium", _registry.Patch(record.Id, new PanelDevicePatch { WidgetSize = PanelWidgetSizes.Medium })!.WidgetSize);
        Assert.Equal("compact", _registry.Patch(record.Id, new PanelDevicePatch { WidgetSize = PanelWidgetSizes.Compact })!.WidgetSize);
        Assert.Equal("compact", _registry.Patch(record.Id, new PanelDevicePatch { WidgetSize = "huge" })!.WidgetSize);
        Assert.Equal("xsmall", _registry.Patch(record.Id, new PanelDevicePatch { WidgetSize = PanelWidgetSizes.XSmall })!.WidgetSize);
        Assert.Equal("xsmall", _registry.Patch(record.Id, new PanelDevicePatch { DisplayName = "Renamed" })!.WidgetSize);
        Assert.Equal("large", _registry.Patch(record.Id, new PanelDevicePatch { WidgetSize = "large" })!.WidgetSize);

        // A layout choice: the hardware reset leaves the layout, so it leaves the size too.
        Assert.Equal("large", _registry.ResetHardwareSettings(record.Id)!.WidgetSize);
    }

    [Fact]
    public void ResetToDefaults_reseeds_a_streamed_strip_and_clears_a_display_bound_one()
    {
        var strip = new PanelDeviceCapabilities { Surface = PanelSurfaces.Monitor, CssWidth = 1920, CssHeight = 480 };
        var streamed = _registry.Allocate("Strip", strip);
        var (bound, _) = _registry.AllocateForDisplay("DISPLAY-1", "Edge", strip);

        var reseeded = _registry.ResetToDefaults(streamed.Id)!.Layout;

        Assert.Contains(Assert.Single(reseeded!.Pages).Widgets, w => w.Type == "weather" && w.Size == "4x4");
        Assert.Null(_registry.ResetToDefaults(bound.Id)!.Layout);
    }

    [Fact]
    public void ResetToDefaults_UnknownId_ReturnsNull()
    {
        Assert.Null(_registry.ResetToDefaults("nope"));
        Assert.Null(_registry.ResetHardwareSettings("nope"));
    }

    /// <summary>Null until explicitly patched; the client resolves the default
    /// per surface.</summary>
    [Fact]
    public void Allocate_Backdrop_AbsentIsNullNotServerDefaulted()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Monitor));

        Assert.Null(record.Backdrop);
    }

    [Fact]
    public void UpdateXeneonEdgeSettings_PartialUpdate_DoesNotClobberOtherStoredControls()
    {
        var (display, _) = _registry.AllocateForDisplay("DISP-XENEON", "Xeneon Edge", Caps(PanelSurfaces.Monitor));
        _registry.UpdateXeneonEdgeSettings(display.DisplayId!, new XeneonEdgeSettingsDto { Brightness = 50, Red = 151 });

        _registry.UpdateXeneonEdgeSettings(display.DisplayId!, new XeneonEdgeSettingsDto { Brightness = 80 });

        var fetched = _registry.Get(display.Id);
        Assert.Equal(80, fetched!.XeneonEdgeSettings!.Brightness);
        Assert.Equal(151, fetched.XeneonEdgeSettings!.Red);
    }

    [Fact]
    public void ResolveCoverBackgroundHex_NullRecord_ReturnsEmpty()
    {
        Assert.Equal("", PanelDeviceRegistry.ResolveCoverBackgroundHex(null));
    }

    [Fact]
    public void ResolveCoverBackgroundHex_NoColoursSet_ReturnsEmpty()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Monitor));

        Assert.Equal("", PanelDeviceRegistry.ResolveCoverBackgroundHex(record));
    }

    [Fact]
    public void ResolveCoverBackgroundHex_DefaultThemeMode_PrefersTheDarkSlot()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Monitor));
        var patched = _registry.Patch(record.Id, new PanelDevicePatch
        {
            BackgroundColor = "#1f0d36",
            BackgroundColorLight = "#f3e8ff",
        });

        Assert.Equal("#1f0d36", PanelDeviceRegistry.ResolveCoverBackgroundHex(patched));
    }

    [Fact]
    public void ResolveCoverBackgroundHex_ExplicitLightThemeMode_PrefersTheLightSlot()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Monitor));
        var patched = _registry.Patch(record.Id, new PanelDevicePatch
        {
            ThemeMode = "light",
            BackgroundColor = "#1f0d36",
            BackgroundColorLight = "#f3e8ff",
        });

        Assert.Equal("#f3e8ff", PanelDeviceRegistry.ResolveCoverBackgroundHex(patched));
    }

    [Fact]
    public void ResolveCoverBackgroundHex_LightThemeModeButOnlyDarkSlotSet_FallsBackToTheDarkSlot()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Monitor));
        var patched = _registry.Patch(record.Id, new PanelDevicePatch
        {
            ThemeMode = "light",
            BackgroundColor = "#1f0d36",
        });

        Assert.Equal("#1f0d36", PanelDeviceRegistry.ResolveCoverBackgroundHex(patched));
    }

    /// <summary>A Y70 kiosk that maps on the desktop monitor before the compositor
    /// moves it reports that monitor's shape; the surface is identity, not a sample.</summary>
    [Theory]
    [InlineData(PanelSurfaces.Y70)]
    [InlineData(PanelSurfaces.Q60)]
    public void Patch_KeepsSingleInstanceSurface_WhenViewportSampleDisagrees(string surface)
    {
        var record = _registry.Allocate(null, Caps(surface));

        var patched = _registry.Patch(record.Id, new PanelDevicePatch
        {
            Capabilities = new PanelDeviceCapabilities { Surface = PanelSurfaces.Phone, CssWidth = 2560, CssHeight = 1440, Dpr = 1 },
        });

        Assert.Equal(surface, patched!.Capabilities?.Surface);
        Assert.Equal(2560, patched.Capabilities?.CssWidth);
    }

    [Fact]
    public void Patch_LetsAPhoneRecordChangeSurface()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Phone));

        var patched = _registry.Patch(record.Id, new PanelDevicePatch
        {
            Capabilities = new PanelDeviceCapabilities { Surface = PanelSurfaces.Desktop },
        });

        Assert.Equal(PanelSurfaces.Desktop, patched!.Capabilities?.Surface);
    }

    private static PanelLayoutDto Layout(string widgetType) => new()
    {
        Pages = { new PanelPageDto { Id = "p1", Widgets = { new PanelWidgetDto { Id = "w1", Type = widgetType } } } },
    };

    [Fact]
    public void ActivatePreset_AppliesTheSnapshot_AndCapturesThePresetBeingLeft()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Q60));
        _registry.Patch(record.Id, new PanelDevicePatch { Layout = Layout("clock"), ThemeMode = "light" });
        var desk = _registry.CreatePreset(record.Id, "Desk", out _)!.ActiveId!;
        var game = _registry.CreatePreset(record.Id, "Game", out _)!.ActiveId!;
        // Edits while Game is loaded belong to Game.
        _registry.Patch(record.Id, new PanelDevicePatch { Layout = Layout("gallery"), AccentColor = "#ff0000", ThemeMode = "dark", TextColorMode = "custom", TextColor = "#00ff00", Font = "jura", Skin = "crt" });

        var afterDesk = _registry.ActivatePreset(record.Id, desk);

        Assert.Equal(desk, afterDesk!.ActiveId);
        var live = _registry.Get(record.Id)!;
        Assert.Equal("clock", live.Layout!.Pages[0].Widgets[0].Type);
        Assert.Equal("light", live.ThemeMode);
        // Null in the snapshot resets the field rather than leaving Game's accent.
        Assert.Null(live.AccentColor);
        Assert.Null(live.TextColor);
        Assert.Null(live.Font);
        Assert.Null(live.Skin);

        _registry.ActivatePreset(record.Id, game);
        live = _registry.Get(record.Id)!;
        Assert.Equal("gallery", live.Layout!.Pages[0].Widgets[0].Type);
        Assert.Equal("#ff0000", live.AccentColor);
        Assert.Equal("dark", live.ThemeMode);
        Assert.Equal("#00ff00", live.TextColor);
        Assert.Equal("jura", live.Font);
        Assert.Equal("crt", live.Skin);
    }

    private static List<string> StarterTypes(string surface) =>
        PanelLayoutDefaults.ForSurface(surface).Pages.SelectMany(p => p.Widgets).Select(w => w.Type).ToList();

    [Fact]
    public void CreatePreset_Fresh_TakesTheStarterLayoutAndKeepsTheRestOfThePersonalization()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Q60));
        _registry.Patch(record.Id, new PanelDevicePatch { Layout = Layout("gallery"), ThemeMode = "light", AccentColor = "#123456" });
        var desk = _registry.CreatePreset(record.Id, "Desk", out _)!.ActiveId!;

        var created = _registry.CreatePreset(record.Id, "Blank", out var capped, fresh: true)!;

        Assert.False(capped);
        var live = _registry.Get(record.Id)!;
        Assert.Equal(StarterTypes(PanelSurfaces.Q60), live.Layout!.Pages.SelectMany(p => p.Widgets).Select(w => w.Type));
        Assert.Equal("light", live.ThemeMode);
        Assert.Equal("#123456", live.AccentColor);
        Assert.Equal(created.ActiveId, _store.Load().PanelDevices[record.Id].ActivePresetId);
        var presets = _store.Load().PanelDevices[record.Id].Presets!;
        var stored = presets.Single(p => p.Id == created.ActiveId);
        Assert.Equal(StarterTypes(PanelSurfaces.Q60), stored.Layout!.Pages.SelectMany(p => p.Widgets).Select(w => w.Type));
        Assert.Equal("light", stored.ThemeMode);
        Assert.Equal("gallery", presets.Single(p => p.Id == desk).Layout!.Pages[0].Widgets[0].Type);
        Assert.Equal(record.DisplayName, live.DisplayName);
        Assert.Equal(PanelSurfaces.Q60, live.Capabilities!.Surface);
    }

    [Fact]
    public void CreatePreset_Fresh_DoesNotLetTheOldLayoutBackIntoTheNewPresetOnSwitchAway()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Q60));
        _registry.Patch(record.Id, new PanelDevicePatch { Layout = Layout("gallery") });
        var desk = _registry.CreatePreset(record.Id, "Desk", out _)!.ActiveId!;
        var blank = _registry.CreatePreset(record.Id, "Blank", out _, fresh: true)!.ActiveId!;

        _registry.ActivatePreset(record.Id, desk);
        Assert.Equal("gallery", _registry.Get(record.Id)!.Layout!.Pages[0].Widgets[0].Type);
        _registry.ActivatePreset(record.Id, blank);

        Assert.Equal(StarterTypes(PanelSurfaces.Q60), _registry.Get(record.Id)!.Layout!.Pages.SelectMany(p => p.Widgets).Select(w => w.Type));
    }

    [Fact]
    public void CreatePreset_FreshWithNoActivePreset_SnapshotsTheLiveLayout()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Q60));
        _registry.Patch(record.Id, new PanelDevicePatch { Layout = Layout("clock") });

        _registry.CreatePreset(record.Id, "First", out _, fresh: true);

        Assert.Equal("clock", _store.Load().PanelDevices[record.Id].Presets!.Single().Layout!.Pages[0].Widgets[0].Type);
        Assert.Equal("clock", _registry.Get(record.Id)!.Layout!.Pages[0].Widgets[0].Type);
    }

    [Fact]
    public void CreatePreset_WithoutFresh_SnapshotsTheLiveLayout()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Q60));
        _registry.Patch(record.Id, new PanelDevicePatch { Layout = Layout("clock") });

        _registry.CreatePreset(record.Id, "Snap", out _);

        Assert.Equal("clock", _store.Load().PanelDevices[record.Id].Presets!.Single().Layout!.Pages[0].Widgets[0].Type);
        Assert.Equal("clock", _registry.Get(record.Id)!.Layout!.Pages[0].Widgets[0].Type);
    }

    [Fact]
    public void Preset_DoesNotShareTheLiveLayout()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Q60));
        _registry.Patch(record.Id, new PanelDevicePatch { Layout = Layout("clock") });
        var desk = _registry.CreatePreset(record.Id, "Desk", out _)!.ActiveId!;
        _registry.CreatePreset(record.Id, "Other", out _);

        // Widget settings mutate the stored layout in place.
        _store.Update(s => s.PanelDevices[record.Id].Layout!.Pages[0].Widgets[0].Type = "weather");
        _registry.ActivatePreset(record.Id, desk);

        Assert.Equal("clock", _registry.Get(record.Id)!.Layout!.Pages[0].Widgets[0].Type);
    }

    [Fact]
    public void Presets_NeverRideTheRecordSnapshot()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Q60));
        _registry.CreatePreset(record.Id, "Desk", out _);

        Assert.Null(_registry.Get(record.Id)!.Presets);
        Assert.Single(_registry.ListPresets(record.Id)!.Presets);
    }

    [Fact]
    public void CreatePreset_RefusesPastTheCap()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Q60));
        for (var i = 0; i < PanelPresets.Cap; i++)
            _registry.CreatePreset(record.Id, "P" + i, out _);

        var result = _registry.CreatePreset(record.Id, "one too many", out var capped);

        Assert.True(capped);
        Assert.Null(result);
        Assert.Equal(PanelPresets.Cap, _registry.ListPresets(record.Id)!.Presets.Count);
    }

    [Fact]
    public void SetPresetApps_RefusesAnAppAnotherPresetOfThePanelHolds()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Q60));
        var desk = _registry.CreatePreset(record.Id, "Desk", out _)!.ActiveId!;
        var game = _registry.CreatePreset(record.Id, "Game", out _)!.ActiveId!;
        _registry.SetPresetApps(record.Id, game, new() { new PresetAppBinding { Id = "proc:eldenring", Name = "Elden Ring", ProcessName = "eldenring" } }, out _);

        var result = _registry.SetPresetApps(
            record.Id, desk, new() { new PresetAppBinding { Id = "shortcut:1", Name = "Elden Ring", ProcessName = "eldenring" } }, out var conflict);

        Assert.Null(result);
        Assert.Equal(("Elden Ring", "Game"), conflict);
    }

    [Fact]
    public void ResetToDefaults_ClearsPresets()
    {
        var record = _registry.Allocate(null, Caps(PanelSurfaces.Q60));
        _registry.CreatePreset(record.Id, "Desk", out _);

        _registry.ResetToDefaults(record.Id);

        var presets = _registry.ListPresets(record.Id)!;
        Assert.Empty(presets.Presets);
        Assert.Null(presets.ActiveId);
    }
}
