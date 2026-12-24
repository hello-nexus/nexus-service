using System;
using System.Collections.Generic;
using System.Globalization;
using Nexus.Service.Deck;
using SkiaSharp;

namespace Nexus.Service.Rendering;

public enum DialSegmentKind { Empty, Value, Page, Monitoring, Custom, NowPlaying }

/// <summary>Where a segment sits on the whole screen, for the background image; default is a screen one segment wide.</summary>
public readonly record struct DialScreenSlice(int X, int ScreenWidth);

/// <summary>Everything one dial segment shows, already resolved by the worker.</summary>
public sealed class DialSegmentInput
{
    public DialSegmentKind Kind { get; init; } = DialSegmentKind.Empty;
    public string Title { get; init; } = "";
    /// <summary>Explicit icon; null falls back to <see cref="IconName"/>.</summary>
    public DeckIcon? Icon { get; init; }
    /// <summary>Lucide name used when <see cref="Icon"/> is unset.</summary>
    public string IconName { get; init; } = "Sliders";
    public string AccentHex { get; init; } = DeckStripRenderer.DefaultAccentHex;
    /// <summary>Text beside the icon or under the title: "42%", "Muted", "3 / 5", "--".</summary>
    public string ValueText { get; init; } = "";
    /// <summary>Bar fill, 0-1.</summary>
    public double Fraction { get; init; }
    public bool Muted { get; init; }
    public int StackCount { get; init; }
    public int StackIndex { get; init; }
    /// <summary>NowPlaying: the song title; ValueText carries the artist.</summary>
    public string Song { get; init; } = "";
    /// <summary>NowPlaying: false dims the song while the player is paused.</summary>
    public bool Playing { get; init; }
    /// <summary>NowPlaying: the cover, owned by the now-playing cache; null draws the icon.</summary>
    public SKBitmap? Cover { get; init; }
    /// <summary>NowPlaying: identity of Song, ValueText, Playing and Cover for change gating.</summary>
    public string TrackKey { get; init; } = "";
    /// <summary>Monitoring sparkline samples, oldest first.</summary>
    public IReadOnlyList<float> History { get; init; } = Array.Empty<float>();
    /// <summary>The deck's screen background color; null or unparseable is the default dark background.</summary>
    public string? BackgroundHex { get; private set; }
    /// <summary>Deck image store id drawn cover-fit across the whole screen, behind every segment.</summary>
    public string? BackgroundImageId { get; private set; }
    /// <summary>Set on a split segment: this input is the top half and SplitLower the bottom one.</summary>
    public DialSegmentInput? SplitLower { get; private set; }
    /// <summary>The half the dial controls: false is the top one.</summary>
    public bool SplitActiveLower { get; private set; }
    /// <summary>Pairs of a split stack longer than two, and the pair shown.</summary>
    public int SplitPages { get; private set; }
    public int SplitPage { get; private set; }

    public DialSegmentInput WithBackground(string? backgroundHex, string? backgroundImageId = null)
    {
        var copy = (DialSegmentInput)MemberwiseClone();
        copy.BackgroundHex = backgroundHex;
        copy.BackgroundImageId = backgroundImageId;
        return copy;
    }

    /// <summary>This input as the top half over <paramref name="lower"/>; the screen background is taken from this input.</summary>
    public DialSegmentInput WithSplit(DialSegmentInput lower, bool activeLower, int pages, int page)
    {
        var copy = (DialSegmentInput)MemberwiseClone();
        copy.SplitLower = lower;
        copy.SplitActiveLower = activeLower;
        copy.SplitPages = pages;
        copy.SplitPage = page;
        return copy;
    }

    /// <summary>Content identity without feedback, for change gating.</summary>
    public string StateKey()
    {
        var history = History.Count == 0 ? "" : string.Join(',', History);
        return string.Join('|', Kind, Title, Icon?.Kind, Icon?.Value, IconName, AccentHex, ValueText,
            Fraction.ToString("F3", CultureInfo.InvariantCulture), Muted, StackCount, StackIndex, history, BackgroundHex, BackgroundImageId,
            SplitLower is null ? "" : "[" + SplitLower.StateKey() + "]", SplitActiveLower, SplitPages, SplitPage)
            + (TrackKey.Length == 0 ? "" : "|" + TrackKey);
    }
}

/// <summary>Neo info screen content. Mode: clock | page | off.</summary>
public sealed class InfoScreenInput
{
    public string Mode { get; init; } = "clock";
    public DateTime LocalTime { get; init; }
    public int Page { get; init; }
    public int PageCount { get; init; } = 1;

    public string StateKey() => Mode switch
    {
        "clock" => "clock|" + LocalTime.ToString("HH:mm", CultureInfo.InvariantCulture),
        "page" => $"page|{Page}|{PageCount}",
        _ => "off",
    };
}

/// <summary>
/// Draws the dial screens: per-dial segments of a touch strip or Galleon
/// screen at any segment size, the full strip, and the Neo info screen. Pure
/// Skia over <see cref="RenderKit"/>; layouts are designed on the Plus
/// capture's segment geometry (DesignWidth x DesignHeight) and scaled to fit.
/// </summary>
public sealed class DeckStripRenderer
{
    public const string DefaultAccentHex = "#4da3ff";

    private const float DesignWidth = 200f;
    private const float DesignHeight = 100f;

    private static readonly SKColor Background = new(0x0b, 0x0e, 0x13);
    private static readonly SKColor DividerColor = new(0x1c, 0x22, 0x2b);
    private static readonly SKColor TitleColor = new(0xc7, 0xd0, 0xdc);
    private static readonly SKColor TrackColor = new(255, 255, 255, 40);
    private static readonly SKColor DotColor = new(255, 255, 255, 70);
    private static readonly SKColor DefaultAccent = RenderKit.ParseColor(DefaultAccentHex, SKColors.White);

    private const int MaxBackdrops = 8;
    /// <summary>Over an image or a light color; dark enough for white text over a white photo.</summary>
    private static readonly SKColor PlateColor = new(0x0b, 0x0e, 0x13, 170);

    private readonly DeckKeyRenderer _icons;
    private readonly object _backdropGate = new();
    private readonly Dictionary<(string Id, int Width, int Height), SKBitmap?> _backdrops = new();

    /// <summary>The screens take no alpha, so a translucent color is drawn opaque.</summary>
    public static SKColor BackgroundFor(string? hex) => RenderKit.ParseColor(hex, Background).WithAlpha(255);

    public DeckStripRenderer(DeckKeyRenderer icons) => _icons = icons;

    /// <summary>
    /// One segment over the deck's background color or image. Over an image,
    /// a light color or in a split, content sits on a translucent dark plate
    /// so white text stays readable; a split outlines the half the dial
    /// controls. Caller disposes.
    /// </summary>
    public SKBitmap RenderSegment(DialSegmentInput input, int width, int height, float feedback = 0f, DialScreenSlice slice = default)
    {
        var background = BackgroundFor(input.BackgroundHex);
        var image = RenderKit.NewImage(width, height, background);
        using var canvas = new SKCanvas(image);
        var plated = DrawBackdrop(canvas, input.BackgroundImageId, width, height, slice) || IsLight(background);
        if (input.SplitLower is { } lower)
        {
            var half = height / 2;
            DrawPart(canvas, input, SKRect.Create(0, 0, width, half), true, active: !input.SplitActiveLower, input.SplitActiveLower ? 0f : feedback);
            DrawPart(canvas, lower, SKRect.Create(0, half, width, height - half), true, active: input.SplitActiveLower, input.SplitActiveLower ? feedback : 0f);
            if (input.SplitPages >= 2)
            {
                var scale = MathF.Min(width / DesignWidth, height / 2f / DesignHeight);
                DrawDots(canvas, input.SplitPages, input.SplitPage, ActiveAccent(input), new SKPoint(width / 2f, half), scale);
            }
            return image;
        }
        if (input.Kind != DialSegmentKind.Empty)
        {
            DrawPart(canvas, input, SKRect.Create(0, 0, width, height), plated, active: false, feedback);
        }
        return image;
    }

    private SKColor ActiveAccent(DialSegmentInput top) =>
        RenderKit.ParseColor((top.SplitActiveLower ? top.SplitLower! : top).AccentHex, DefaultAccent);

    /// <summary>Draws one entry inside area: an optional plate, the feedback flash, the content and, when active, the outline.</summary>
    private void DrawPart(SKCanvas canvas, DialSegmentInput input, SKRect area, bool plated, bool active, float feedback)
    {
        var accent = RenderKit.ParseColor(input.AccentHex, DefaultAccent);
        var scale = MathF.Min(area.Width / DesignWidth, area.Height / DesignHeight);
        var plate = SKRect.Inflate(area, -4f * scale, -4f * scale);
        var radius = 8f * scale;
        if (plated)
        {
            using var paint = RenderKit.Fill(PlateColor);
            canvas.DrawRoundRect(plate, radius, radius, paint);
        }
        if (feedback > 0f)
        {
            var flash = accent.WithAlpha((byte)Math.Clamp(feedback * 80f, 0f, 255f));
            if (plated)
            {
                using var paint = RenderKit.Fill(flash);
                canvas.DrawRoundRect(plate, radius, radius, paint);
            }
            else
            {
                RenderKit.FillRect(canvas, flash, area);
            }
        }
        if (input.Kind != DialSegmentKind.Empty)
        {
            var origin = new SKPoint(area.Left + (area.Width - DesignWidth * scale) / 2f, area.Top + (area.Height - DesignHeight * scale) / 2f);
            SKPoint P(float x, float y) => new(origin.X + x * scale, origin.Y + y * scale);
            DrawTitle(canvas, input.Title, P(100, 16), scale);
            switch (input.Kind)
            {
                case DialSegmentKind.Value:
                    DrawValueBody(canvas, input, accent, P, scale);
                    break;
                case DialSegmentKind.Page:
                    DrawIcon(canvas, input, P(16, 40), 48 * scale, dim: false);
                    DrawValueText(canvas, input.ValueText, P(76, 56), 26 * scale, SKColors.White);
                    break;
                case DialSegmentKind.Monitoring:
                    DrawMonitoringBody(canvas, input, accent, P, scale);
                    break;
                case DialSegmentKind.Custom:
                    DrawIcon(canvas, input, P(72, 36), 56 * scale, dim: false);
                    break;
                case DialSegmentKind.NowPlaying:
                    DrawNowPlayingBody(canvas, input, P, scale);
                    break;
            }
            if (input.StackCount >= 2)
            {
                DrawDots(canvas, input.StackCount, input.StackIndex, accent, P(100, 94), scale);
            }
        }
        if (active)
        {
            using var ring = RenderKit.Stroke(accent, MathF.Max(3f, 2.4f * scale));
            canvas.DrawRoundRect(plate, radius, radius, ring);
        }
    }

    /// <summary>Draws this segment's slice of the deck's background image; false when there is none to draw.</summary>
    private bool DrawBackdrop(SKCanvas canvas, string? imageId, int width, int height, DialScreenSlice slice)
    {
        if (string.IsNullOrEmpty(imageId))
        {
            return false;
        }
        var screenWidth = slice.ScreenWidth > 0 ? slice.ScreenWidth : width;
        if (BackdropFor(imageId, screenWidth, height) is not { } backdrop)
        {
            return false;
        }
        RenderKit.DrawImage(canvas, backdrop, -slice.X, 0);
        return true;
    }

    private SKBitmap? BackdropFor(string imageId, int width, int height)
    {
        var key = (imageId, width, height);
        lock (_backdropGate)
        {
            if (_backdrops.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }
        var rendered = _icons.RenderStoredCover(imageId, width, height);
        rendered?.SetImmutable();
        lock (_backdropGate)
        {
            if (_backdrops.Count >= MaxBackdrops)
            {
                // Never disposed here: another render may still be drawing an evicted bitmap.
                _backdrops.Clear();
            }
            _backdrops[key] = rendered;
        }
        return rendered;
    }

    /// <summary>Perceived brightness above which white text needs the plate.</summary>
    private static bool IsLight(SKColor color) => (0.299f * color.Red + 0.587f * color.Green + 0.114f * color.Blue) / 255f > 0.45f;

    /// <summary>The hold-to-edit progress ring centred on an empty segment's background. Caller disposes.</summary>
    public SKBitmap RenderHoldPrompt(float fraction, int width, int height, string? backgroundHex = null) =>
        DeckHoldPromptRenderer.Render(fraction, width, height, BackgroundFor(backgroundHex));

    /// <summary>All segments side by side in one image, thin dividers between them. Caller disposes.</summary>
    public SKBitmap RenderStrip(IReadOnlyList<DialSegmentInput> segments, int width, int height)
    {
        var strip = RenderKit.NewImage(width, height, BackgroundFor(segments.Count > 0 ? segments[0].BackgroundHex : null));
        using var canvas = new SKCanvas(strip);
        var count = Math.Max(segments.Count, 1);
        var segmentWidth = width / count;
        for (var i = 0; i < segments.Count; i++)
        {
            using var segment = RenderSegment(segments[i], segmentWidth, height, slice: new DialScreenSlice(i * segmentWidth, width));
            RenderKit.DrawImage(canvas, segment, i * segmentWidth, 0);
            if (i > 0)
            {
                RenderKit.FillRect(canvas, DividerColor, SKRect.Create(i * segmentWidth, 0, 1, height));
            }
        }
        return strip;
    }

    /// <summary>The Neo info screen. Caller disposes.</summary>
    public SKBitmap RenderInfoScreen(InfoScreenInput input, int width, int height)
    {
        var image = RenderKit.NewImage(width, height, input.Mode == "off" ? SKColors.Black : Background);
        using var canvas = new SKCanvas(image);
        switch (input.Mode)
        {
            case "clock":
                DrawValueText(canvas, input.LocalTime.ToString("HH:mm", CultureInfo.InvariantCulture), new SKPoint(width / 2f, height / 2f), height * 0.62f, SKColors.White, centered: true);
                break;
            case "page":
                DrawValueText(canvas, $"{input.Page + 1} / {Math.Max(input.PageCount, 1)}", new SKPoint(width / 2f, height / 2f), height * 0.62f, SKColors.White, centered: true);
                break;
        }
        return image;
    }

    private static void DrawTitle(SKCanvas canvas, string title, SKPoint center, float scale)
    {
        if (string.IsNullOrEmpty(title))
        {
            return;
        }
        using var font = RenderKit.CreateFont(RenderKit.ResolveFont(), MathF.Max(8f, 14f * scale));
        var maxWidth = 184f * scale;
        var text = title;
        while (text.Length > 1 && RenderKit.MeasureWidth(text, font) > maxWidth)
        {
            text = text[..^1];
        }
        if (text != title && text.Length > 1)
        {
            text = text[..^1] + "…";
        }
        RenderKit.DrawCentered(canvas, text, font, TitleColor, center);
    }

    /// <summary>Cover (or the dial icon) on the left, the song over the artist on the right, each cut to one line; dimmed while paused.</summary>
    private void DrawNowPlayingBody(SKCanvas canvas, DialSegmentInput input, Func<float, float, SKPoint> p, float scale)
    {
        var dim = !input.Playing;
        if (input.Cover is { } cover)
        {
            var topLeft = p(16, 34);
            var size = Math.Max(1, (int)MathF.Round(52f * scale));
            using var sized = RenderKit.Resize(cover, size, size);
            RoundCorners(sized, 6f * scale);
            RenderKit.DrawImage(canvas, sized, (int)MathF.Round(topLeft.X), (int)MathF.Round(topLeft.Y), dim ? 0.43f : 1f);
        }
        else
        {
            DrawIcon(canvas, input, p(16, 36), 48 * scale, dim);
        }
        var left = p(76, 0).X;
        var maxWidth = 116f * scale;
        using (var songFont = RenderKit.CreateFont(RenderKit.ResolveFont(), MathF.Max(8f, 17f * scale), bold: true))
        {
            RenderKit.DrawLeft(canvas, Fit(input.Song, songFont, maxWidth), songFont, dim ? TitleColor : SKColors.White, left, p(0, 50).Y);
        }
        using var artistFont = RenderKit.CreateFont(RenderKit.ResolveFont(), MathF.Max(8f, 13f * scale));
        RenderKit.DrawLeft(canvas, Fit(input.ValueText, artistFont, maxWidth), artistFont, TitleColor, left, p(0, 72).Y);
    }

    /// <summary>Fades a premultiplied 4-byte bitmap's corners to transparent; the shipped Skia has no clip to do it.</summary>
    private static unsafe void RoundCorners(SKBitmap image, float radius)
    {
        var w = image.Width;
        var h = image.Height;
        var r = Math.Min(radius, Math.Min(w, h) / 2f);
        var reach = (int)MathF.Ceiling(r);
        var px = (byte*)image.GetPixels();
        var stride = image.RowBytes;
        for (var y = 0; y < reach; y++)
        {
            for (var x = 0; x < reach; x++)
            {
                var dx = r - (x + 0.5f);
                var dy = r - (y + 0.5f);
                var coverage = Math.Clamp(r - MathF.Sqrt(dx * dx + dy * dy) + 0.5f, 0f, 1f);
                if (coverage >= 1f)
                {
                    continue;
                }
                Fade(px + y * stride + x * 4, coverage);
                Fade(px + y * stride + (w - 1 - x) * 4, coverage);
                Fade(px + (h - 1 - y) * stride + x * 4, coverage);
                Fade(px + (h - 1 - y) * stride + (w - 1 - x) * 4, coverage);
            }
        }
    }

    private static unsafe void Fade(byte* pixel, float coverage)
    {
        for (var c = 0; c < 4; c++)
        {
            pixel[c] = (byte)MathF.Round(pixel[c] * coverage);
        }
    }

    /// <summary>The text cut with an ellipsis to fit maxWidth.</summary>
    private static string Fit(string text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || RenderKit.MeasureWidth(text, font) <= maxWidth)
        {
            return text;
        }
        var cut = text;
        while (cut.Length > 1 && RenderKit.MeasureWidth(cut + "…", font) > maxWidth)
        {
            cut = cut[..^(cut.Length > 1 && char.IsLowSurrogate(cut[^1]) ? 2 : 1)];
        }
        return cut.TrimEnd() + "…";
    }

    private void DrawValueBody(SKCanvas canvas, DialSegmentInput input, SKColor accent, Func<float, float, SKPoint> p, float scale)
    {
        DrawIcon(canvas, input, p(16, 40), 48 * scale, dim: input.Muted);
        DrawValueText(canvas, input.ValueText, p(76, 56), 26 * scale, input.Muted ? TitleColor : SKColors.White);
        var barOrigin = p(76, 74);
        var bar = SKRect.Create(barOrigin.X, barOrigin.Y, 108 * scale, 12 * scale);
        DrawPill(canvas, bar, TrackColor);
        var fill = input.Muted ? 0 : Math.Clamp(input.Fraction, 0, 1);
        if (fill > 0)
        {
            DrawPill(canvas, SKRect.Create(bar.Left, bar.Top, MathF.Max(bar.Height, (float)(bar.Width * fill)), bar.Height), accent);
        }
    }

    private static void DrawMonitoringBody(SKCanvas canvas, DialSegmentInput input, SKColor accent, Func<float, float, SKPoint> p, float scale)
    {
        DrawValueText(canvas, input.ValueText, p(100, 44), 30 * scale, SKColors.White, centered: true);
        var topLeft = p(16, 62);
        var band = SKRect.Create(topLeft.X, topLeft.Y, 168 * scale, 28 * scale);
        if (input.History.Count == 0)
        {
            return;
        }
        var min = float.MaxValue;
        var max = float.MinValue;
        foreach (var sample in input.History)
        {
            min = MathF.Min(min, sample);
            max = MathF.Max(max, sample);
        }
        var span = max - min;
        var normalized = new float[input.History.Count];
        for (var i = 0; i < normalized.Length; i++)
        {
            normalized[i] = span < 1e-6f ? 0.5f : (input.History[i] - min) / span;
        }
        RenderKit.FillPath(canvas, accent.WithAlpha(100), RenderKit.BuildFilledSeries(band, normalized));
    }

    private void DrawIcon(SKCanvas canvas, DialSegmentInput input, SKPoint topLeft, float size, bool dim)
    {
        using var glyph = _icons.RenderIconGlyph(input.Icon, input.IconName, Math.Max(1, (int)MathF.Round(size)));
        if (glyph is null)
        {
            return;
        }
        RenderKit.DrawImage(canvas, glyph, (int)MathF.Round(topLeft.X), (int)MathF.Round(topLeft.Y), dim ? 0.4f : 1f);
    }

    private static void DrawValueText(SKCanvas canvas, string text, SKPoint anchor, float fontPx, SKColor color, bool centered = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        using var font = RenderKit.CreateFont(RenderKit.ResolveFont(), MathF.Max(8f, fontPx), bold: true);
        if (centered)
        {
            RenderKit.DrawCentered(canvas, text, font, color, anchor);
            return;
        }
        RenderKit.DrawLeft(canvas, text, font, color, anchor.X, anchor.Y);
    }

    private static void DrawPill(SKCanvas canvas, SKRect rect, SKColor color)
    {
        var radius = rect.Height / 2f;
        using var paint = RenderKit.Fill(color);
        canvas.DrawRoundRect(rect, radius, radius, paint);
    }

    private static void DrawDots(SKCanvas canvas, int count, int index, SKColor accent, SKPoint center, float scale)
    {
        const float spacing = 10f;
        var first = center.X - (count - 1) * spacing * scale / 2f;
        for (var i = 0; i < count; i++)
        {
            RenderKit.FillCircle(canvas, i == index ? accent : DotColor, new SKPoint(first + i * spacing * scale, center.Y), 3f * scale);
        }
    }
}
