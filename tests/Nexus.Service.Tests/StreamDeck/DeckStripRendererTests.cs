using System;
using System.Linq;
using Nexus.Service.Deck;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.StreamDeck;
using Nexus.Service.Rendering;
using SkiaSharp;
using Xunit;

namespace Nexus.Service.Tests.StreamDeck;

public sealed class DeckStripRendererTests
{
    private static readonly StreamDeckModel Plus = StreamDeckModels.ByProductId(0x0084)!;
    private static readonly StreamDeckModel PlusXl = StreamDeckModels.ByProductId(0x00c6)!;
    private static readonly StreamDeckModel Neo = StreamDeckModels.ByProductId(0x009a)!;
    private static readonly StreamDeckModel Studio = StreamDeckModels.ByProductId(0x00aa)!;
    private static readonly StreamDeckModel Galleon = StreamDeckModels.ByProductId(0x2b18)!;

    private readonly DeckStripRenderer _renderer = new(DeckTestHelpers.NewTestKeyRenderer());

    private static readonly SKColor Accent = new(0x22, 0xd3, 0xee);

    private static DialSegmentInput Value(double fraction, bool muted = false, int stack = 0, int stackIndex = 0) => new()
    {
        Kind = DialSegmentKind.Value,
        Title = "Volume",
        IconName = "Volume2",
        AccentHex = "#22d3ee",
        ValueText = muted ? "Muted" : $"{Math.Round(fraction * 100)}%",
        Fraction = fraction,
        Muted = muted,
        StackCount = stack,
        StackIndex = stackIndex,
    };

    private static bool IsAccent(SKColor p) => Math.Abs(p.Red - Accent.Red) < 24 && Math.Abs(p.Green - Accent.Green) < 24 && Math.Abs(p.Blue - Accent.Blue) < 24;

    private static int AccentPixels(SKBitmap image, SKRectI area)
    {
        var count = 0;
        for (var y = area.Top; y < area.Bottom; y++)
        {
            for (var x = area.Left; x < area.Right; x++)
            {
                if (IsAccent(image.GetPixel(x, y)))
                {
                    count++;
                }
            }
        }
        return count;
    }

    [Theory]
    [InlineData(200, 100)]
    [InlineData(360, 384)]
    [InlineData(150, 60)]
    [InlineData(100, 200)]
    public void Segment_RendersAtAnySize(int width, int height)
    {
        using var image = _renderer.RenderSegment(Value(0.5), width, height);

        Assert.Equal((width, height), (image.Width, image.Height));
    }

    [Fact]
    public void Segment_BarFillTracksTheFraction()
    {
        using var full = _renderer.RenderSegment(Value(1.0), 200, 100);
        using var half = _renderer.RenderSegment(Value(0.5), 200, 100);
        using var none = _renderer.RenderSegment(Value(0.0), 200, 100);
        var bar = SKRectI.Create(76, 74, 108, 12);

        Assert.True(AccentPixels(full, bar) > AccentPixels(half, bar));
        Assert.True(AccentPixels(half, bar) > AccentPixels(none, bar));
        Assert.True(AccentPixels(full, bar) > 600);
    }

    [Fact]
    public void Segment_MutedDrawsNoBarFill()
    {
        using var muted = _renderer.RenderSegment(Value(0.8, muted: true), 200, 100);

        Assert.Equal(0, AccentPixels(muted, SKRectI.Create(76, 74, 108, 12)));
    }

    [Fact]
    public void Segment_EmptyIsPlainBackground()
    {
        using var empty = _renderer.RenderSegment(new DialSegmentInput(), 200, 100);

        var first = empty.GetPixel(0, 0);
        for (var y = 0; y < empty.Height; y += 7)
        {
            for (var x = 0; x < empty.Width; x += 7)
            {
                Assert.Equal(first, empty.GetPixel(x, y));
            }
        }
    }

    [Fact]
    public void Segment_StackDotsMarkThePosition()
    {
        using var first = _renderer.RenderSegment(Value(0.5, stack: 3, stackIndex: 0), 200, 100);
        using var last = _renderer.RenderSegment(Value(0.5, stack: 3, stackIndex: 2), 200, 100);
        var leftDot = SKRectI.Create(80, 91, 10, 6);
        var rightDot = SKRectI.Create(110, 91, 10, 6);

        Assert.True(AccentPixels(first, leftDot) > 0);
        Assert.Equal(0, AccentPixels(first, rightDot));
        Assert.True(AccentPixels(last, rightDot) > 0);
    }

    [Fact]
    public void Segment_FeedbackTintsTheBackground_WithNoBorder()
    {
        using var plain = _renderer.RenderSegment(Value(0.5), 200, 100);
        using var lit = _renderer.RenderSegment(Value(0.5), 200, 100, feedback: 1f);

        var corner = plain.GetPixel(0, 0);
        var tinted = lit.GetPixel(0, 0);
        Assert.True(tinted.Blue > corner.Blue && tinted.Green > corner.Green);
        Assert.Equal(0, AccentPixels(lit, SKRectI.Create(0, 0, 200, 3)));
        var bar = SKRectI.Create(76, 74, 108, 12);
        Assert.Equal(AccentPixels(plain, bar), AccentPixels(lit, bar));
    }

    [Fact]
    public void MonitoringSegment_PlotsTheHistory()
    {
        var input = new DialSegmentInput
        {
            Kind = DialSegmentKind.Monitoring,
            Title = "CPU",
            AccentHex = "#22d3ee",
            ValueText = "63%",
            History = new float[] { 10, 40, 20, 80, 60 },
        };
        using var withHistory = _renderer.RenderSegment(input, 200, 100);
        using var without = _renderer.RenderSegment(new DialSegmentInput { Kind = DialSegmentKind.Monitoring, Title = "CPU", ValueText = "63%" }, 200, 100);
        var band = SKRectI.Create(16, 62, 168, 28);

        var tinted = 0;
        for (var y = band.Top; y < band.Bottom; y++)
        {
            for (var x = band.Left; x < band.Right; x++)
            {
                if (withHistory.GetPixel(x, y).Blue > withHistory.GetPixel(x, y).Red + 20)
                {
                    tinted++;
                }
            }
        }
        Assert.True(tinted > 500);
        Assert.NotEqual(withHistory.GetPixel(100, 85), without.GetPixel(100, 85));
    }

    [Fact]
    public void Strip_ComposesSegmentsSideBySide()
    {
        var inputs = new[] { Value(1.0), new DialSegmentInput(), Value(1.0), new DialSegmentInput() };

        using var strip = _renderer.RenderStrip(inputs, 800, 100);

        Assert.Equal((800, 100), (strip.Width, strip.Height));
        Assert.True(AccentPixels(strip, SKRectI.Create(76, 74, 108, 12)) > 600);
        Assert.Equal(0, AccentPixels(strip, SKRectI.Create(276, 74, 108, 12)));
        Assert.True(AccentPixels(strip, SKRectI.Create(476, 74, 108, 12)) > 600);
    }

    [Fact]
    public void InfoScreen_OffIsBlack_ClockAndPageDrawText()
    {
        static bool AnyLit(SKBitmap image)
        {
            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < image.Width; x++)
                {
                    if (image.GetPixel(x, y).Red > 128)
                    {
                        return true;
                    }
                }
            }
            return false;
        }
        var time = new DateTime(2026, 10, 8, 9, 30, 0);
        using var off = _renderer.RenderInfoScreen(new InfoScreenInput { Mode = "off", LocalTime = time }, 248, 58);
        using var clock = _renderer.RenderInfoScreen(new InfoScreenInput { Mode = "clock", LocalTime = time }, 248, 58);
        using var page = _renderer.RenderInfoScreen(new InfoScreenInput { Mode = "page", Page = 1, PageCount = 4 }, 248, 58);

        Assert.False(AnyLit(off));
        Assert.True(AnyLit(clock));
        Assert.True(AnyLit(page));
    }

    [Fact]
    public void StateKeys_ChangeWithContent_NotWithIdentity()
    {
        Assert.Equal(Value(0.5).StateKey(), Value(0.5).StateKey());
        Assert.NotEqual(Value(0.5).StateKey(), Value(0.51).StateKey());
        Assert.NotEqual(Value(0.5).StateKey(), Value(0.5, muted: true).StateKey());
        Assert.NotEqual(Value(0.5, stack: 2, stackIndex: 0).StateKey(), Value(0.5, stack: 2, stackIndex: 1).StateKey());

        var t = new DateTime(2026, 10, 8, 9, 30, 0);
        Assert.Equal(new InfoScreenInput { Mode = "clock", LocalTime = t }.StateKey(), new InfoScreenInput { Mode = "clock", LocalTime = t.AddSeconds(40) }.StateKey());
        Assert.NotEqual(new InfoScreenInput { Mode = "clock", LocalTime = t }.StateKey(), new InfoScreenInput { Mode = "clock", LocalTime = t.AddMinutes(1) }.StateKey());
    }

    // ── Wire encoding ──

    [Theory]
    [InlineData(0x0084, 200, 100, 200, 100)]
    [InlineData(0x00c6, 200, 100, 100, 200)]
    [InlineData(0x009a, 248, 58, 248, 58)]
    [InlineData(0x2b18, 360, 384, 360, 384)]
    public void EncodeScreen_AppliesTheModelsScreenTransform(int pid, int w, int h, int wireW, int wireH)
    {
        var model = StreamDeckModels.ByProductId(pid)!;
        using var image = TestImages.Solid(w, h, new SKColor(10, 20, 30));

        var wire = DeckWireImageEncoder.EncodeScreen(image, model);

        var info = TestImages.Identify(wire);
        Assert.Equal((wireW, wireH), (info!.Width, info.Height));
    }

    [Fact]
    public void EncodeScreen_Rot90Ccw_PutsTheTopLeftCornerAtTheBottomLeft()
    {
        using var image = TestImages.Solid(200, 100, new SKColor(0, 0, 0));
        for (var y = 0; y < 30; y++)
        {
            for (var x = 0; x < 30; x++)
            {
                image.SetPixel(x, y, SKColors.White);
            }
        }

        using var decoded = TestImages.Decode(DeckWireImageEncoder.EncodeScreen(image, PlusXl));

        Assert.True(decoded.GetPixel(10, 190).Red > 200);
        Assert.True(decoded.GetPixel(10, 10).Red < 60);
    }

    [Fact]
    public void KeyEncode_PlusXl_RotatesTheSquareNinetyCcw()
    {
        using var square = TestImages.Solid(112, 112, new SKColor(0, 0, 0));
        for (var y = 0; y < 30; y++)
        {
            for (var x = 0; x < 30; x++)
            {
                square.SetPixel(x, y, SKColors.White);
            }
        }

        var wire = DeckWireImageEncoder.Encode(square, PlusXl, orientation: 0)!;
        using var decoded = TestImages.Decode(wire);

        Assert.Equal((112, 112), (decoded.Width, decoded.Height));
        Assert.True(decoded.GetPixel(10, 100).Red > 200);
        Assert.True(decoded.GetPixel(10, 10).Red < 60);
    }

    [Fact]
    public void KeyEncode_Studio_LetterboxesTheSquareOntoA144x112Key()
    {
        using var square = TestImages.Solid(112, 112, new SKColor(200, 40, 40));

        var wire = DeckWireImageEncoder.Encode(square, Studio, orientation: 0)!;
        using var decoded = TestImages.Decode(wire);

        Assert.Equal((144, 112), (decoded.Width, decoded.Height));
        Assert.True(decoded.GetPixel(4, 56).Red < 40, "left bar is black");
        Assert.True(decoded.GetPixel(140, 56).Red < 40, "right bar is black");
        Assert.True(decoded.GetPixel(72, 56).Red > 150, "the square sits in the middle");
    }

    [Fact]
    public void KeyEncode_Plus_IsUnchangedByTheTransform()
    {
        using var square = TestImages.Solid(120, 120, new SKColor(0, 0, 0));
        square.SetPixel(5, 5, SKColors.White);
        for (var y = 0; y < 20; y++)
        {
            for (var x = 0; x < 20; x++)
            {
                square.SetPixel(x, y, SKColors.White);
            }
        }

        using var decoded = TestImages.Decode(DeckWireImageEncoder.Encode(square, Plus, orientation: 0)!);

        Assert.True(decoded.GetPixel(5, 5).Red > 200);
        Assert.True(decoded.GetPixel(110, 110).Red < 60);
    }

    [Fact]
    public void ClearKey_OnAJpegModel_PushesABlackKeyImage()
    {
        var dev = new MockStreamDeckHidDevice { ProductId = Studio.ProductId };
        var surface = new HidStreamDeckSurface(new FakeStreamDeckHidEnumerator { DeviceToOpen = dev }, Studio);
        surface.Connect(new HidDeviceInfo { VendorId = Studio.VendorId, ProductId = Studio.ProductId, Path = "p", Serial = "S" });
        dev.OutputWrites.Clear();

        Assert.True(surface.ClearKey(3));

        var page = dev.OutputWrites.First();
        Assert.Equal(new byte[] { 0x02, 0x07, 3 }, page[..3]);
        var length = page[4] | (page[5] << 8);
        using var decoded = TestImages.Decode(page.AsSpan(8, length).ToArray());
        Assert.Equal((144, 112), (decoded.Width, decoded.Height));
        Assert.True(decoded.GetPixel(72, 56).Red < 10);
    }

    [Fact]
    public void Segment_FillsTheDeckBackgroundColor_DefaultWhenUnset_OpaqueWhenTranslucent()
    {
        using var plain = _renderer.RenderSegment(Value(0.5), 360, 384);
        using var purple = _renderer.RenderSegment(Value(0.5).WithBackground("#4b1f7a"), 360, 384);
        using var translucent = _renderer.RenderSegment(new DialSegmentInput().WithBackground("#4b1f7a80"), 360, 384);
        using var empty = _renderer.RenderSegment(new DialSegmentInput().WithBackground("#4b1f7a"), 360, 384);

        Assert.Equal(new SKColor(0x0b, 0x0e, 0x13), plain.GetPixel(2, 2));
        Assert.Equal(new SKColor(0x4b, 0x1f, 0x7a), purple.GetPixel(2, 2));
        Assert.Equal(new SKColor(0x4b, 0x1f, 0x7a), empty.GetPixel(2, 2));
        Assert.Equal(255, translucent.GetPixel(2, 2).Alpha);
    }

    [Fact]
    public void Segment_BackgroundIsPartOfTheStateKey()
    {
        Assert.NotEqual(Value(0.5).StateKey(), Value(0.5).WithBackground("#4b1f7a").StateKey());
        Assert.Equal(Value(0.5).StateKey(), Value(0.5).WithBackground(null).StateKey());
    }

    [Fact]
    public void HoldPrompt_AndStrip_UseTheBackgroundColor()
    {
        using var hold = _renderer.RenderHoldPrompt(0.5f, 360, 384, "#4b1f7a");
        using var strip = _renderer.RenderStrip(new[] { Value(0.5).WithBackground("#4b1f7a"), new DialSegmentInput().WithBackground("#4b1f7a") }, 720, 384);

        Assert.Equal(new SKColor(0x4b, 0x1f, 0x7a), hold.GetPixel(2, 2));
        Assert.Equal(new SKColor(0x4b, 0x1f, 0x7a), strip.GetPixel(700, 2));
    }

    private static readonly SKColor DefaultAccentColor = new(0x4d, 0xa3, 0xff);

    private static int CountNear(SKBitmap image, SKColor color, SKRectI area)
    {
        var count = 0;
        for (var y = area.Top; y < area.Bottom; y++)
        {
            for (var x = area.Left; x < area.Right; x++)
            {
                var p = image.GetPixel(x, y);
                if (Math.Abs(p.Red - color.Red) < 24 && Math.Abs(p.Green - color.Green) < 24 && Math.Abs(p.Blue - color.Blue) < 24)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static DialSegmentInput Media() => new() { Kind = DialSegmentKind.Custom, Title = "Media", IconName = "Music" };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Split_OutlinesOnlyTheHalfTheDialControls(bool activeLower)
    {
        var top = Media();
        var bottom = Value(0.5);
        using var image = _renderer.RenderSegment(top.WithSplit(bottom, activeLower, 0, 0), 360, 384);

        // The left edge strip of each half holds the plate's outline and no content.
        var topEdge = CountNear(image, DefaultAccentColor, new SKRectI(0, 20, 12, 170));
        var bottomEdge = CountNear(image, Accent, new SKRectI(0, 212, 12, 362));
        Assert.Equal(activeLower, bottomEdge > 50);
        Assert.Equal(!activeLower, topEdge > 50);
    }

    [Fact]
    public void Split_DrawsBothEntries_AndTheWaitingHalfStaysReadable()
    {
        using var image = _renderer.RenderSegment(Media().WithSplit(Value(0.5), activeLower: true, 0, 0), 360, 384);

        // Bright title or icon pixels in the waiting top half, the active bottom half's accent bar below.
        var bright = CountNear(image, new SKColor(0xc7, 0xd0, 0xdc), new SKRectI(40, 10, 320, 180)) + CountNear(image, SKColors.White, new SKRectI(40, 10, 320, 180));
        Assert.True(bright > 200, $"waiting half text/icon pixels {bright}");
        Assert.True(CountNear(image, Accent, new SKRectI(130, 300, 350, 350)) > 100);
    }

    [Fact]
    public void Split_KeyCarriesBothHalvesAndTheActiveOne()
    {
        var a = Media().WithSplit(Value(0.5), false, 0, 0).StateKey();
        Assert.NotEqual(a, Media().WithSplit(Value(0.5), true, 0, 0).StateKey());
        Assert.NotEqual(a, Media().WithSplit(Value(0.6), false, 0, 0).StateKey());
        Assert.NotEqual(Media().StateKey(), a);
    }

    [Fact]
    public void LightBackgroundColor_PutsContentOnADarkPlate()
    {
        using var image = _renderer.RenderSegment(Value(0.5).WithBackground("#f5f5f5"), 360, 384);

        Assert.Equal(new SKColor(0xf5, 0xf5, 0xf5), image.GetPixel(2, 2));
        var plate = image.GetPixel(30, 200);
        Assert.True(plate.Red < 140, $"plate pixel {plate}");
    }

    [Fact]
    public void DarkBackgroundColor_DrawsNoPlate()
    {
        using var image = _renderer.RenderSegment(Value(0.5).WithBackground("#581c87"), 360, 384);

        Assert.Equal(new SKColor(0x58, 0x1c, 0x87), image.GetPixel(30, 200));
    }

    [Fact]
    public void BackgroundImage_IsSlicedAcrossTheScreen_AndAMissingImageFallsBackToTheColor()
    {
        var store = new DeckImageStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-deck-bg-" + Guid.NewGuid().ToString("N")));
        var renderer = new DeckStripRenderer(new DeckKeyRenderer(store, new FakeShortcutsProvider(), new FakeProcessIconProvider()));
        using var half = RenderKit.NewImage(720, 384, new SKColor(200, 30, 30));
        using (var c = new SKCanvas(half))
        {
            RenderKit.FillRect(c, new SKColor(30, 30, 200), SKRect.Create(360, 0, 360, 384));
        }
        var id = store.Store(RenderKit.EncodePng(half))!;

        using var left = renderer.RenderSegment(new DialSegmentInput().WithBackground(null, id), 360, 384, slice: new DialScreenSlice(0, 720));
        using var right = renderer.RenderSegment(new DialSegmentInput().WithBackground(null, id), 360, 384, slice: new DialScreenSlice(360, 720));
        using var missing = renderer.RenderSegment(new DialSegmentInput().WithBackground("#581c87", new string('0', 64)), 360, 384);

        Assert.True(left.GetPixel(10, 10).Red > 150 && left.GetPixel(10, 10).Blue < 80);
        Assert.True(right.GetPixel(10, 10).Blue > 150 && right.GetPixel(10, 10).Red < 80);
        Assert.Equal(new SKColor(0x58, 0x1c, 0x87), missing.GetPixel(10, 10));
    }

    private static DialSegmentInput Song(string title, string artist = "Queen") => new()
    {
        Kind = DialSegmentKind.NowPlaying,
        Title = "Media",
        IconName = "Music",
        Song = title,
        ValueText = artist,
        Playing = true,
        TrackKey = title,
    };

    [Theory]
    [InlineData("Media", false)]
    [InlineData("Media", true)]
    [InlineData("Tunes", false)]
    [InlineData("Tunes", true)]
    public void NowPlaying_InASplit_KeepsTheLabelWhereTheOtherDialsHaveIt_ClearOfTheTrack(string label, bool lower)
    {
        // Galleon, two actions per dial.
        var song = new DialSegmentInput
        {
            Kind = DialSegmentKind.NowPlaying,
            Title = label,
            IconName = "Music",
            Song = "Bohemian Rhapsody - Remastered 2011 (Live at Wembley Stadium)",
            ValueText = "Queen",
            Playing = true,
        };
        var value = new DialSegmentInput { Kind = DialSegmentKind.Value, Title = label, IconName = "Volume2", ValueText = "40%" };
        var other = Value(0.4);
        using var playing = _renderer.RenderSegment(lower ? other.WithSplit(song, false, 0, 0) : song.WithSplit(other, true, 0, 0), 360, 384);
        using var reference = _renderer.RenderSegment(lower ? other.WithSplit(value, false, 0, 0) : value.WithSplit(other, true, 0, 0), 360, 384);
        var top = lower ? 192 : 0;

        var lit = 0;
        for (var y = top + 20; y < top + 50; y++)
        {
            for (var x = 20; x < 340; x++)
            {
                Assert.Equal(reference.GetPixel(x, y), playing.GetPixel(x, y));
                lit += reference.GetPixel(x, y).Red > 128 ? 1 : 0;
            }
        }
        Assert.True(lit > 50, $"label pixels {lit}");
    }

    [Fact]
    public void NowPlaying_OnAStackedTallCell_KeepsTheSongOffTheStackDots()
    {
        var input = new DialSegmentInput
        {
            Kind = DialSegmentKind.NowPlaying,
            Title = "Media",
            IconName = "Music",
            AccentHex = "#22d3ee",
            Song = "Bohemian Rhapsody - Remastered 2011 (Live at Wembley Stadium)",
            ValueText = "Queen",
            Playing = true,
            StackCount = 2,
        };
        using var image = _renderer.RenderSegment(input, 360, 384);

        var dots = SKRectI.Create(20, 263, 320, 16);
        Assert.True(AccentPixels(image, dots) > 0);
        Assert.Equal(0, CountNear(image, SKColors.White, dots) + CountNear(image, new SKColor(0xc7, 0xd0, 0xdc), dots));
    }

    [Fact]
    public void NowPlaying_OnAStackedTallCell_ATwoLineTitleAtFullSizeClearsTheDots_AndTheLabelStaysPut()
    {
        using var cover = TestImages.Solid(160, 160, new SKColor(200, 40, 40));
        var input = new DialSegmentInput
        {
            Kind = DialSegmentKind.NowPlaying,
            Title = "Media",
            IconName = "Music",
            AccentHex = "#22d3ee",
            Song = "Dancing in the Moonlight Tonight",
            ValueText = "Toploader",
            Playing = true,
            Cover = cover,
            StackCount = 2,
        };
        var value = new DialSegmentInput { Kind = DialSegmentKind.Value, Title = "Media", IconName = "Volume2", ValueText = "40%", StackCount = 2 };
        using var image = _renderer.RenderSegment(input, 360, 384);
        using var reference = _renderer.RenderSegment(value, 360, 384);
        var background = image.GetPixel(0, 0);

        var aboveLabel = 0;
        for (var y = 0; y < 118; y++)
        {
            for (var x = 0; x < 360; x++)
            {
                aboveLabel += image.GetPixel(x, y) != background ? 1 : 0;
            }
        }
        var label = 0;
        for (var y = 118; y < 144; y++)
        {
            for (var x = 0; x < 360; x++)
            {
                Assert.Equal(reference.GetPixel(x, y), image.GetPixel(x, y));
                label += image.GetPixel(x, y) != background ? 1 : 0;
            }
        }
        var aboveDots = 0;
        for (var y = 254; y < 265; y++)
        {
            for (var x = 0; x < 360; x++)
            {
                aboveDots += image.GetPixel(x, y) != background ? 1 : 0;
            }
        }
        Assert.Equal(0, aboveLabel);
        Assert.True(label > 50, $"label pixels {label}");
        Assert.Equal(0, aboveDots);
    }

    [Theory]
    [InlineData("Heroes", 1, false)]
    [InlineData("Bohemian Rhapsody - Remastered 2011", 2, false)]
    [InlineData("Bohemian Rhapsody - Remastered 2011 (Live at Wembley Stadium, July 1986, Deluxe Edition)", 2, true)]
    [InlineData("\u5922\u306e\u4e2d\u3078\u3001\u541b\u3068\u6b69\u3044\u305f\u3042\u306e\u590f\u306e\u65e5\u306e\u3053\u3068\u3092\u4eca\u3082\u899a\u3048\u3066\u3044\u308b", 2, false)]
    public void NowPlayingTitle_WrapsToTwoLines_AndCutsOnlyWhatStillDoesNotFit(string title, int lines, bool cut)
    {
        // Galleon, one action per dial.
        var scale = 1.8f;
        var face = DeckKeyRenderer.FaceTypeface(title);
        var (font, wrapped) = DeckStripRenderer.FitTitle(title, face, 316f, scale);
        using (font)
        {
            Assert.Equal(lines, wrapped.Count);
            Assert.Equal(cut, wrapped[^1].EndsWith("\u2026", StringComparison.Ordinal));
            Assert.All(wrapped, line => Assert.True(RenderKit.MeasureWidth(line, font) <= 316f, line));
            Assert.True(font.Size >= 12f * scale - 0.01f);
            if (!cut)
            {
                Assert.Equal(title.Replace(" ", ""), string.Concat(wrapped).Replace(" ", ""));
            }
            Assert.DoesNotContain(wrapped, line => line.Length > 0 && char.IsHighSurrogate(line[^1]));
        }
        foreach (var split in new[] { false, true })
        {
            var input = split ? Song(title).WithSplit(Value(0.4), false, 0, 0) : Song(title);
            using var image = _renderer.RenderSegment(input, 360, 384);
            Assert.Equal(360, image.Width);
        }
    }

    [Theory]
    [InlineData(200, 100)]
    [InlineData(150, 60)]
    [InlineData(100, 200)]
    [InlineData(20, 20)]
    [InlineData(10, 100)]
    public void NowPlaying_RendersAtAnySize_AloneAndInASplit(int width, int height)
    {
        foreach (var title in new[] { "Heroes", "Bohemian Rhapsody - Remastered 2011", "\u5922\u306e\u4e2d\u3078\u3001\u541b\u3068\u6b69\u3044\u305f" })
        {
            using var alone = _renderer.RenderSegment(Song(title), width, height);
            using var split = _renderer.RenderSegment(Song(title).WithSplit(Value(0.4), false, 0, 0), width, height);
            Assert.Equal(width, alone.Width);
            Assert.Equal(height, split.Height);
        }
    }

    [Fact]
    public void NowPlayingTitle_DoesNotStartALineWithClosingPunctuation()
    {
        using var font = RenderKit.CreateFont(DeckKeyRenderer.FaceTypeface("\u3042"), 20f, bold: true);
        var text = "\u3042\u3044\u3046\u3048\u3001\u304a\u304b\u304d\u304f\u3051";
        var width = RenderKit.MeasureWidth(text[..4], font) + 1f;
        var lines = DeckStripRenderer.Wrap(text, font, width, 3, out _);
        Assert.All(lines.Skip(1), line => Assert.NotEqual('\u3001', line[0]));
    }

    [Fact]
    public void NowPlayingTitle_ATwoLineTitleIsNotCut_InTwoActionsPerDial()
    {
        var (font, wrapped) = DeckStripRenderer.FitTitle("Bohemian Rhapsody - Remastered 2011", RenderKit.ResolveFont(), 316f - 70f - 12.6f, 1.8f);
        using (font)
        {
            Assert.Equal(2, wrapped.Count);
            Assert.DoesNotContain("\u2026", wrapped[^1]);
        }
    }
}
