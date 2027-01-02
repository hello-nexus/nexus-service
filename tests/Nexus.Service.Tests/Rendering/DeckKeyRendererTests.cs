using System;
using System.IO;
using System.Linq;
using Nexus.Service.Activity;
using Nexus.Service.Deck;
using Nexus.Service.Models.Activity;
using Nexus.Service.Peripherals.StreamDeck;
using Nexus.Service.Rendering;
using SkiaSharp;
using Xunit;

namespace Nexus.Service.Tests.Rendering;

internal sealed class NullShortcutsProvider : IShortcutsProvider
{
    public System.Collections.Generic.IReadOnlyList<Shortcut> GetAll() => Array.Empty<Shortcut>();
    public Shortcut? GetById(string targetId) => null;
    public byte[] GetIcon(string targetId) => Array.Empty<byte>();
    public bool Launch(string targetId) => false;
    public string ResolveProcessName(string targetId) => "";
}

internal sealed class NullProcessIconProvider : IProcessIconProvider
{
    public byte[]? GetIcon(string exePath) => Array.Empty<byte>();
}

public sealed class DeckKeyRendererTests : IDisposable
{
    private readonly string _imagesDir = Path.Combine(Path.GetTempPath(), "nexus-deck-key-renderer-test-" + Guid.NewGuid().ToString("N"));
    private readonly DeckKeyRenderer _renderer;
    private static readonly StreamDeckModel Mk2 = StreamDeckModels.ByProductId(0x0080)!;

    public DeckKeyRendererTests()
    {
        _renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), new NullShortcutsProvider(), new NullProcessIconProvider());
    }

    public void Dispose()
    {
        try { Directory.Delete(_imagesDir, recursive: true); } catch { /* best effort */ }
    }

    private static SKBitmap Decode(byte[] wireBytes) => TestImages.Decode(wireBytes);

    private static int LitPixelCount(SKBitmap image, int threshold = 40)
    {
        var lit = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var px = image.GetPixel(x, y);
                if (px.Red > threshold || px.Green > threshold || px.Blue > threshold)
                {
                    lit++;
                }
            }
        }
        return lit;
    }

    private static byte[] Png(SKBitmap image)
    {
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void Render_BlankOffSlot_ProducesAnAllBlackImage()
    {
        var bytes = _renderer.Render(new DeckSlot(), isToggleOn: false, Mk2, orientation: 0);
        Assert.NotNull(bytes);

        using var image = Decode(bytes!);
        Assert.Equal(Mk2.KeyPixelSize, image.Width);
        Assert.Equal(0, LitPixelCount(image, threshold: 5));
    }

    [Fact]
    public void Render_ColorOnlySlot_FillsWithThatColor()
    {
        var slot = new DeckSlot { Color = "#ff0000" };
        var bytes = _renderer.Render(slot, isToggleOn: false, Mk2, orientation: 0);
        Assert.NotNull(bytes);

        using var image = Decode(bytes!);
        var center = image.GetPixel(Mk2.KeyPixelSize / 2, 2);
        Assert.True(center.Red > 150, $"expected a red-dominant pixel near the top edge, got {center}");
    }

    [Fact]
    public void Render_ActionWithNoExplicitColor_UsesTheCategoryDefault()
    {
        var slot = new DeckSlot { Action = new DeckAction { Type = "power", PowerAction = "lock" } };
        var bytes = _renderer.Render(slot, isToggleOn: false, Mk2, orientation: 0);
        Assert.NotNull(bytes);

        using var image = Decode(bytes!);
        // DeckIconDefaults.CategoryColorHex(Power) = #ef4444 (red-dominant).
        var corner = image.GetPixel(1, 1);
        Assert.True(corner.Red > corner.Blue, $"expected the power category's red-leaning fill, got {corner}");
    }

    private static DeckSlot Hotkey(string keys, DeckIcon? icon = null) =>
        new() { Color = "#222222", Icon = icon, Action = new DeckAction { Type = "hotkey", Keys = keys } };

    [Fact]
    public void Render_HotkeyOnTheDefaultIcon_ShowsTheKeyInsteadOfTheKeyboardGlyph()
    {
        var keyboardGlyph = _renderer.Render(Hotkey("numpad0", new DeckIcon { Kind = "lucide", Value = "Keyboard" }), false, Mk2, 0);
        var zero = _renderer.Render(Hotkey("numpad0"), false, Mk2, 0);
        var f13 = _renderer.Render(Hotkey("f13"), false, Mk2, 0);
        var combo = _renderer.Render(Hotkey("ctrl+shift+m"), false, Mk2, 0);

        Assert.NotEqual(keyboardGlyph, zero);
        Assert.NotEqual(zero, f13);
        Assert.NotEqual(f13, combo);
        using var image = Decode(zero!);
        Assert.True(LitPixelCount(image, threshold: 200) > 0, "the key text paints in white");
    }

    [Fact]
    public void Render_NumLockKey_ShowsTheLiveStateAsALock()
    {
        var state = new NumLockState(null);
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), new NullShortcutsProvider(), new NullProcessIconProvider(), state);
        var text = _renderer.Render(Hotkey("numlock"), false, Mk2, 0);

        Assert.Equal(text, renderer.Render(Hotkey("numlock"), false, Mk2, 0));
        state.Publish(true);
        var locked = renderer.Render(Hotkey("numlock"), false, Mk2, 0);
        state.Publish(false);
        var unlocked = renderer.Render(Hotkey("numlock"), false, Mk2, 0);

        Assert.Equal(_renderer.Render(Hotkey("numlock", new DeckIcon { Kind = "lucide", Value = "Lock" }), false, Mk2, 0), locked);
        Assert.Equal(_renderer.Render(Hotkey("numlock", new DeckIcon { Kind = "lucide", Value = "LockOpen" }), false, Mk2, 0), unlocked);
        Assert.NotEqual(locked, unlocked);
    }

    [Theory]
    [InlineData("numpad7", "home")]
    [InlineData("numpad8", "up")]
    [InlineData("numpad0", "insert")]
    [InlineData("numpaddecimal", "delete")]
    [InlineData("ctrl+numpad3", "ctrl+pagedown")]
    public void Render_KeypadDigit_ShowsItsNavigationKeyWhileNumLockIsOff(string keys, string offKeys)
    {
        var state = new NumLockState(null);
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), new NullShortcutsProvider(), new NullProcessIconProvider(), state);
        var number = _renderer.Render(Hotkey(keys), false, Mk2, 0);

        Assert.Equal(number, renderer.Render(Hotkey(keys), false, Mk2, 0));
        state.Publish(true);
        Assert.Equal(number, renderer.Render(Hotkey(keys), false, Mk2, 0));
        state.Publish(false);
        Assert.Equal(_renderer.Render(Hotkey(offKeys), false, Mk2, 0), renderer.Render(Hotkey(keys), false, Mk2, 0));
        Assert.NotEqual(number, renderer.Render(Hotkey(keys), false, Mk2, 0));
    }

    [Fact]
    public void Render_Keypad5_DimsWhileNumLockIsOff()
    {
        var state = new NumLockState(null);
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), new NullShortcutsProvider(), new NullProcessIconProvider(), state);
        state.Publish(true);
        var lit = renderer.RenderWithPreview(Hotkey("numpad5"), false, Mk2, 0).PreviewJpeg!;
        state.Publish(false);
        var dimmed = renderer.RenderWithPreview(Hotkey("numpad5"), false, Mk2, 0).PreviewJpeg!;

        using var litImage = SKBitmap.Decode(lit);
        using var dimmedImage = SKBitmap.Decode(dimmed);
        Assert.True(LitPixelCount(litImage, threshold: 200) > 0, "the 5 paints in white with Num Lock on");
        Assert.Equal(0, LitPixelCount(dimmedImage, threshold: 200));
        Assert.True(LitPixelCount(dimmedImage, threshold: 80) > 0, "the dimmed 5 still shows");
    }

    [Fact]
    public void Render_KeypadDigitWithAUserIconOrOperator_KeepsItsFace()
    {
        var state = new NumLockState(null);
        state.Publish(false);
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), new NullShortcutsProvider(), new NullProcessIconProvider(), state);
        var star = new DeckIcon { Kind = "lucide", Value = "Star" };

        Assert.Equal(_renderer.Render(Hotkey("numpad7", star), false, Mk2, 0), renderer.Render(Hotkey("numpad7", star), false, Mk2, 0));
        Assert.Equal(_renderer.Render(Hotkey("numpadadd"), false, Mk2, 0), renderer.Render(Hotkey("numpadadd"), false, Mk2, 0));
        Assert.Null(renderer.NumLockFor(Hotkey("numpad7", star)));
        Assert.False(renderer.NumLockFor(Hotkey("numpad7")));
    }

    [Fact]
    public void Render_NumLockWithModifiersOrAUserIcon_KeepsItsFace()
    {
        var state = new NumLockState(null);
        state.Publish(true);
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), new NullShortcutsProvider(), new NullProcessIconProvider(), state);
        var star = new DeckIcon { Kind = "lucide", Value = "Star" };

        Assert.Equal(_renderer.Render(Hotkey("shift+numlock"), false, Mk2, 0), renderer.Render(Hotkey("shift+numlock"), false, Mk2, 0));
        Assert.Equal(_renderer.Render(Hotkey("numlock", star), false, Mk2, 0), renderer.Render(Hotkey("numlock", star), false, Mk2, 0));
    }

    [Fact]
    public void Render_HotkeyWithAUserIcon_KeepsThatIcon()
    {
        var star = new DeckIcon { Kind = "lucide", Value = "Star" };
        var hotkey = _renderer.Render(Hotkey("numpad0", star), false, Mk2, 0);
        var sameCategory = _renderer.Render(new DeckSlot { Color = "#222222", Icon = star, Action = new DeckAction { Type = "hotkeySwitch", KeysA = "a", KeysB = "b" } }, false, Mk2, 0);

        Assert.Equal(sameCategory, hotkey);
    }

    [Fact]
    public void Render_HotkeyUnderAShownTitle_KeepsTheKeyboardGlyph()
    {
        var titled = Hotkey("ctrl+m");
        titled.Label = "Mute";
        titled.Title = new DeckTitleStyle { Show = true };
        var glyph = Hotkey("ctrl+m", new DeckIcon { Kind = "lucide", Value = "Keyboard" });
        glyph.Label = "Mute";
        glyph.Title = new DeckTitleStyle { Show = true };

        Assert.Equal(_renderer.Render(glyph, false, Mk2, 0), _renderer.Render(titled, false, Mk2, 0));
    }

    [Fact]
    public void Render_HotkeyWithNoKeysYet_KeepsTheKeyboardGlyph()
    {
        var keyboardGlyph = _renderer.Render(Hotkey("", new DeckIcon { Kind = "lucide", Value = "Keyboard" }), false, Mk2, 0);
        var noKeys = _renderer.Render(Hotkey(""), false, Mk2, 0);

        Assert.Equal(keyboardGlyph, noKeys);
    }

    [Fact]
    public void Render_Label_ChangesTheOutputVersusNoLabel()
    {
        var withoutLabel = new DeckSlot { Color = "#222222", Action = new DeckAction { Type = "openUrl", Url = "https://a" } };
        var withLabel = new DeckSlot
        {
            Color = "#222222",
            Action = new DeckAction { Type = "openUrl", Url = "https://a" },
            Label = "Hello",
            Title = new DeckTitleStyle { Show = true },
        };

        var a = _renderer.Render(withoutLabel, false, Mk2, 0);
        var b = _renderer.Render(withLabel, false, Mk2, 0);

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Render_LabelWithShowFalse_IsNotPainted()
    {
        var noShow = new DeckSlot { Color = "#222222", Label = "Hello", Title = new DeckTitleStyle { Show = false } };
        var noLabelAtAll = new DeckSlot { Color = "#222222" };

        var a = _renderer.Render(noShow, false, Mk2, 0);
        var b = _renderer.Render(noLabelAtAll, false, Mk2, 0);

        Assert.Equal(a, b);
    }

    [Fact]
    public void Render_ToggleBranches_ProduceDifferentBytes()
    {
        var slot = new DeckSlot
        {
            Action = new DeckAction
            {
                Type = "toggle",
                State = new DeckToggleState { Kind = "mute" },
                On = new DeckAction { Type = "audioOutput" },
                Off = new DeckAction { Type = "power", PowerAction = "lock" },
            },
        };

        var on = _renderer.Render(slot, isToggleOn: true, Mk2, orientation: 0);
        var off = _renderer.Render(slot, isToggleOn: false, Mk2, orientation: 0);

        Assert.NotNull(on);
        Assert.NotNull(off);
        Assert.NotEqual(on, off);
    }

    [Fact]
    public void Render_SameSlotTwice_IsServedFromCache()
    {
        var slot = new DeckSlot { Color = "#334455", Label = "X" };

        var first = _renderer.Render(slot, false, Mk2, 0);
        var second = _renderer.Render(slot, false, Mk2, 0);

        Assert.NotNull(first);
        Assert.Same(first, second);
    }

    /// <summary>
    /// An empty shortcut icon is what the Windows helper proxy answers while no
    /// helper is connected (boot), so the generic fallback drawn for a launchApp
    /// key must not be cached: once the helper connects, the next render has
    /// to pick up the real icon.
    /// </summary>
    [Fact]
    public void Render_LaunchAppWithNoShortcutIconYet_IsNotCached()
    {
        var shortcuts = new SwitchableShortcutsProvider();
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), shortcuts, new NullProcessIconProvider());
        var slot = new DeckSlot { Action = new DeckAction { Type = "launchApp", AppId = "app-1" } };

        var fallback = renderer.Render(slot, false, Mk2, 0);
        Assert.NotNull(fallback);

        using (var icon = TestImages.Solid(16, 16, SKColors.Lime))
        {
            shortcuts.Icon = Png(icon);
        }
        var real = renderer.Render(slot, false, Mk2, 0);

        Assert.NotNull(real);
        Assert.NotSame(fallback, real);
        Assert.NotEqual(fallback, real);
        // With the icon available the face IS cached.
        Assert.Same(real, renderer.Render(slot, false, Mk2, 0));
    }

    private sealed class SwitchableShortcutsProvider : IShortcutsProvider
    {
        public byte[] Icon = Array.Empty<byte>();
        public System.Collections.Generic.IReadOnlyList<Shortcut> GetAll() => Array.Empty<Shortcut>();
        public Shortcut? GetById(string targetId) => null;
        public byte[] GetIcon(string targetId) => Icon;
        public bool Launch(string targetId) => false;
        public string ResolveProcessName(string targetId) => "";
    }

    [Fact]
    public void Render_AppIcon_IsTheKeyFaceOnBlack()
    {
        var shortcuts = new SwitchableShortcutsProvider { Icon = SolidPng(SKColors.Red, 4, 4) };
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), shortcuts, new NullProcessIconProvider());
        var slot = new DeckSlot { Action = new DeckAction { Type = "launchApp", AppId = "app-1" } };

        using var image = Decode(renderer.Render(slot, false, Mk2, 0)!);
        // Artwork at 82% of the key on black: black at the edge, red just inside the 9% inset.
        var edge = image.GetPixel(1, 1);
        var inset = image.GetPixel((int)(Mk2.KeyPixelSize * 0.12f), Mk2.KeyPixelSize / 2);
        Assert.True(edge.Red < 24 && edge.Green < 24 && edge.Blue < 24, $"expected black around the artwork, got {edge}");
        Assert.True(inset.Red > 150 && inset.Green < 100 && inset.Blue < 100, $"expected the app icon inside the inset, got {inset}");
    }

    /// <summary>A macOS-style icon keeps a clear margin around its rounded square; the artwork, not the margin, fills the key.</summary>
    [Fact]
    public void Render_AppIconWithClearMargin_CropsTheMarginAway()
    {
        byte[] padded;
        using (var icon = TestImages.Solid(20, 20, SKColors.Transparent))
        {
            icon.Erase(SKColors.Red, SKRectI.Create(5, 5, 10, 10));
            padded = Png(icon);
        }
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), new SwitchableShortcutsProvider { Icon = padded }, new NullProcessIconProvider());
        var slot = new DeckSlot { Action = new DeckAction { Type = "launchApp", AppId = "app-1" } };

        using var image = Decode(renderer.Render(slot, false, Mk2, 0)!);
        // The 20px icon's 5px margin is cropped, so its 10px square lands at the same 82% as a margin-free icon.
        var inset = image.GetPixel((int)(Mk2.KeyPixelSize * 0.12f), Mk2.KeyPixelSize / 2);
        Assert.True(inset.Red > 150 && inset.Green < 100, $"expected the cropped artwork inside the inset, got {inset}");
    }

    [Fact]
    public void Render_SelectedAppIcon_KeepsBlackBehindTheIcon()
    {
        var shortcuts = new SwitchableShortcutsProvider { Icon = SolidPng(SKColors.Red, 4, 2) };
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), shortcuts, new NullProcessIconProvider());
        var slot = new DeckSlot { Action = new DeckAction { Type = "launchApp", AppId = "app-1" } };

        using var image = Decode(renderer.Render(slot, false, Mk2, 0, selected: true)!);
        // Inside the ring, above the 2:1 icon's letterbox: still black, no brightened fill.
        var letterbox = image.GetPixel(Mk2.KeyPixelSize / 2, (int)(Mk2.KeyPixelSize * 0.12f));
        Assert.True(letterbox.Red < 24 && letterbox.Green < 24 && letterbox.Blue < 24, $"expected black in the letterbox of a selected app key, got {letterbox}");
    }

    [Fact]
    public void Render_AppIcon_LetterboxesOnTheSlotsOwnColor()
    {
        var shortcuts = new SwitchableShortcutsProvider { Icon = SolidPng(SKColors.Red, 4, 2) };
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), shortcuts, new NullProcessIconProvider());
        var slot = new DeckSlot { Color = "#00ff00", Action = new DeckAction { Type = "launchApp", AppId = "app-1" } };

        using var image = Decode(renderer.Render(slot, false, Mk2, 0)!);
        var top = image.GetPixel(Mk2.KeyPixelSize / 2, 2);
        var center = image.GetPixel(Mk2.KeyPixelSize / 2, Mk2.KeyPixelSize / 2);
        Assert.True(top.Green > 150 && top.Red < 100, $"expected the slot color above a 2:1 icon, got {top}");
        Assert.True(center.Red > 150 && center.Green < 100, $"expected the icon across the middle, got {center}");
    }

    /// <summary>
    /// A null process icon means extraction is still running: the face stays
    /// blank and uncached, one provider call per render, and the next render
    /// after the icon lands paints it full-face and caches.
    /// </summary>
    [Fact]
    public void Render_ExeWithProcessIconPending_IsBlankUncachedAndQueriesOnce()
    {
        var processIcons = new CountingProcessIconProvider { Icon = null };
        var renderer = new DeckKeyRenderer(new DeckImageStore(_imagesDir), new SwitchableShortcutsProvider(), processIcons);
        var slot = new DeckSlot { Action = new DeckAction { Type = "openFile", Path = @"C:\Games\Hades\Hades.exe" } };

        var pending = renderer.Render(slot, false, Mk2, 0);
        Assert.NotNull(pending);
        Assert.Equal(1, processIcons.Calls);
        // Blank while pending: the bare category accent, no glyph.
        Assert.Equal(renderer.Render(new DeckSlot { Color = DeckIconDefaults.CategoryColorHex(DeckCategory.Launch) }, false, Mk2, 0), pending);

        processIcons.Icon = SolidPng(SKColors.Red, 4, 4);
        var real = renderer.Render(slot, false, Mk2, 0);
        Assert.Equal(2, processIcons.Calls);
        Assert.NotEqual(pending, real);
        Assert.Same(real, renderer.Render(slot, false, Mk2, 0));
    }

    private sealed class CountingProcessIconProvider : IProcessIconProvider
    {
        public byte[]? Icon;
        public int Calls;
        public byte[]? GetIcon(string exePath) { Calls++; return Icon; }
    }

    private static byte[] SolidPng(SKColor color, int width, int height)
    {
        using var image = TestImages.Solid(width, height, color);
        return Png(image);
    }

    [Fact]
    public void Render_ImageIconFromDeckImageStore_CoverFillsTheKey()
    {
        var redPng = SolidPng(SKColors.Red, 4, 4);
        var store = new DeckImageStore(_imagesDir);
        var id = store.Store(redPng);
        Assert.NotNull(id);

        var slot = new DeckSlot { Icon = new DeckIcon { Kind = "image", Value = id! } };
        var bytes = _renderer.Render(slot, false, Mk2, 0);
        Assert.NotNull(bytes);

        using var image = Decode(bytes!);
        var center = image.GetPixel(Mk2.KeyPixelSize / 2, Mk2.KeyPixelSize / 2);
        Assert.True(center.Red > 150 && center.Green < 100 && center.Blue < 100, $"expected the cover-filled red source image, got {center}");
    }

    /// <summary>A square image: a red band across the middle, transparent above and below it.</summary>
    private string StoreTransparentBandImage()
    {
        using var image = TestImages.Solid(8, 8, SKColors.Transparent);
        image.Erase(SKColors.Red, SKRectI.Create(0, 2, 8, 4));
        var id = new DeckImageStore(_imagesDir).Store(Png(image));
        Assert.NotNull(id);
        return id!;
    }

    [Fact]
    public void Render_ImageIconWithNoExplicitColor_ShowsBlackThroughTransparency()
    {
        var slot = new DeckSlot { Icon = new DeckIcon { Kind = "image", Value = StoreTransparentBandImage() }, Action = new DeckAction { Type = "openUrl", Url = "https://example.com" } };

        using var image = Decode(_renderer.Render(slot, false, Mk2, 0)!);
        var top = image.GetPixel(Mk2.KeyPixelSize / 2, 2);
        var center = image.GetPixel(Mk2.KeyPixelSize / 2, Mk2.KeyPixelSize / 2);
        Assert.True(top.Red < 24 && top.Green < 24 && top.Blue < 24, $"expected black, not the category color, behind a transparent image, got {top}");
        Assert.True(center.Red > 150 && center.Green < 100, $"expected the image across the middle, got {center}");
    }

    [Fact]
    public void Render_ImageIcon_ShowsTheSlotsOwnColorThroughTransparency()
    {
        var slot = new DeckSlot { Color = "#00ff00", Icon = new DeckIcon { Kind = "image", Value = StoreTransparentBandImage() } };

        using var image = Decode(_renderer.Render(slot, false, Mk2, 0)!);
        var top = image.GetPixel(Mk2.KeyPixelSize / 2, 2);
        Assert.True(top.Green > 150 && top.Red < 100, $"expected the slot color behind a transparent image, got {top}");
    }

    /// <summary>
    /// Lucide PNGs (data/deck-icons/*.png) are generated by a separate
    /// nexus-web script and are not committed yet in this phase - the
    /// renderer must degrade to a blank icon rather than throwing. Once the
    /// resources land, this also proves the icon actually paints.
    /// </summary>
    [Fact]
    public void Render_LucideIcon_DoesNotThrowRegardlessOfWhetherTheResourceExists()
    {
        var hasAnyLucideResource = typeof(DeckKeyRenderer).Assembly.GetManifestResourceNames()
            .Any(n => n.StartsWith("deck-icon-", StringComparison.Ordinal));

        var slot = new DeckSlot { Icon = new DeckIcon { Kind = "lucide", Value = "Globe" } };
        var withIcon = _renderer.Render(slot, false, Mk2, 0);
        var withoutIcon = _renderer.Render(new DeckSlot { Color = slot.Color }, false, Mk2, 0);

        Assert.NotNull(withIcon);
        if (hasAnyLucideResource)
        {
            Assert.NotEqual(withIcon, withoutIcon);
        }
    }

    [Theory]
    [InlineData(2, 400)]
    [InlineData(400, 1)]
    public void RenderStoredCover_of_a_very_long_picture_scales_only_the_part_it_shows(int width, int height)
    {
        using var bands = RenderKit.NewImage(width, height, SKColors.Red);
        for (var x = 0; x < width; x++)
        {
            for (var y = 0; y < height; y++)
            {
                if (Math.Abs(width >= height ? 2 * x + 1 - width : 2 * y + 1 - height) <= 8) bands.SetPixel(x, y, SKColors.Teal);
            }
        }
        var id = new DeckImageStore(_imagesDir).Store(RenderKit.EncodePng(bands))!;
        foreach (var (w, h) in new[] { (100, 800), (800, 100) })
        {
            var plan = DeckKeyRenderer.CoverPlan(width, height, w, h);
            Assert.InRange((long)plan.Width * plan.Height, w * h, 4096L * 4096L);
        }

        using var image = _renderer.RenderStoredCover(id, 100, 800)!;
        using var wide = _renderer.RenderStoredCover(id, 800, 100)!;

        Assert.Equal((100, 800, 800, 100), (image.Width, image.Height, wide.Width, wide.Height));
        var shown = height > width ? wide : image;
        Assert.Equal(SKColors.Teal, shown.GetPixel(0, 0));
        Assert.Equal(SKColors.Teal, shown.GetPixel(shown.Width - 1, shown.Height - 1));
        Assert.Equal(SKColors.Teal, shown.GetPixel(shown.Width / 2, shown.Height / 2));
    }

    [Theory]
    [InlineData(800, 100, 1920, 1080)]
    [InlineData(800, 100, 1080, 1920)]
    [InlineData(800, 100, 800, 100)]
    [InlineData(720, 384, 4000, 3000)]
    [InlineData(720, 384, 333, 77)]
    [InlineData(720, 384, 64, 512)]
    public void RenderStoredCover_scales_an_ordinary_picture_whole(int width, int height, int sourceWidth, int sourceHeight)
    {
        using var source = RenderKit.NewImage(sourceWidth, sourceHeight, SKColors.Black);
        for (var x = 0; x < sourceWidth; x++)
        {
            for (var y = 0; y < sourceHeight; y++) source.SetPixel(x, y, new SKColor((byte)(x * 7), (byte)(y * 5), (byte)(x + y)));
        }
        var id = new DeckImageStore(_imagesDir).Store(RenderKit.EncodePng(source))!;
        var scale = Math.Max((float)width / sourceWidth, (float)height / sourceHeight);
        var w = Math.Max(1, (int)MathF.Round(sourceWidth * scale));
        var h = Math.Max(1, (int)MathF.Round(sourceHeight * scale));
        using var expected = RenderKit.NewImage(width, height, SKColors.Black);
        using var resized = RenderKit.Resize(source, w, h);
        using (var canvas = new SKCanvas(expected))
        {
            RenderKit.DrawImage(canvas, resized, (int)MathF.Round((width - w) / 2f), (int)MathF.Round((height - h) / 2f));
        }

        using var actual = _renderer.RenderStoredCover(id, width, height)!;

        Assert.Equal(expected.Bytes, actual.Bytes);
    }
}
