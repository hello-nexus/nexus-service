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
            if (input.Kind != DialSegmentKind.NowPlaying)
            {
                DrawTitle(canvas, input.Title, P(100, 16), scale);
            }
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
                    DrawNowPlayingBody(canvas, input, area, P(100, 16), P(100, 94).Y, scale);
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

    /// <summary>Song on up to two lines over the artist, cover above in a tall cell and beside otherwise.</summary>
    private void DrawNowPlayingBody(SKCanvas canvas, DialSegmentInput input, SKRect area, SKPoint labelAt, float dotsY, float scale)
    {
        var dim = !input.Playing;
        var pad = 12f * scale;
        var inner = SKRect.Create(area.Left + pad, area.Top + pad, area.Width - 2 * pad, area.Height - 2 * pad);
        var gap = 7f * scale;
        using var labelFont = RenderKit.CreateFont(RenderKit.ResolveFont(), MathF.Max(8f, 14f * scale));
        var labelHeight = string.IsNullOrEmpty(input.Title) ? 0f : labelFont.Size * 1.4f;
        var body = SKRect.Create(inner.Left, inner.Top + labelHeight, inner.Width, inner.Height - labelHeight);
        var face = DeckKeyRenderer.FaceTypeface(input.Song + input.ValueText);
        if (input.StackCount >= 2)
        {
            body.Bottom = MathF.Max(body.Top + 1f, MathF.Min(body.Bottom, dotsY - gap));
        }
        var tall = body.Height >= body.Width * 0.75f;
        if (!tall && labelHeight > 0)
        {
            // Beside the cover the label keeps every dial's label spot, so it does not move with the song.
            var below = labelAt.Y + labelFont.Size * 0.75f;
            body = SKRect.Create(inner.Left, below, inner.Width, MathF.Max(1f, body.Bottom - below));
        }
        float cover;
        float textWidth;
        if (tall)
        {
            cover = MathF.Min(body.Width * 0.4f, body.Height - gap - NowPlayingTextHeight(MinTitlePx * scale, 2));
            textWidth = body.Width;
        }
        else
        {
            cover = MathF.Min(body.Height, body.Width * 0.22f);
            textWidth = body.Width - cover - gap;
        }
        var (titleFont, lines) = FitTitle(input.Song, face, textWidth, scale);
        using (titleFont)
        using (var artistFont = RenderKit.CreateFont(face, MathF.Max(8f, MathF.Max(titleFont.Size * 0.82f, MinTitlePx * scale))))
        {
            var lineHeight = titleFont.Size * LineHeight;
            var textHeight = lines.Count * lineHeight + artistFont.Size * LineHeight;
            // A tall cell reserves both title lines, so the cover and label sit still from song to song.
            var blockHeight = tall ? cover + gap + 2 * lineHeight + artistFont.Size * LineHeight : MathF.Max(cover, textHeight);
            var top = body.Top + (body.Height - blockHeight) / 2f;
            if (labelHeight > 0 && !tall)
            {
                DrawTitle(canvas, input.Title, labelAt, scale);
            }
            else if (labelHeight > 0)
            {
                RenderKit.DrawCentered(canvas, Fit(input.Title, labelFont, inner.Width), labelFont, TitleColor, new SKPoint(inner.MidX, top - labelHeight / 2f));
            }
            SKPoint coverAt;
            float textLeft;
            float textTop;
            if (tall)
            {
                coverAt = new SKPoint(body.MidX - cover / 2f, top);
                textLeft = body.Left;
                textTop = top + cover + gap;
            }
            else
            {
                coverAt = new SKPoint(body.Left, top + (blockHeight - cover) / 2f);
                textLeft = body.Left + cover + gap;
                textTop = top + (blockHeight - textHeight) / 2f;
            }
            DrawCover(canvas, input, coverAt, cover, scale, dim);
            var songColor = dim ? TitleColor : SKColors.White;
            for (var i = 0; i < lines.Count; i++)
            {
                DrawTextLine(canvas, lines[i], titleFont, songColor, tall, textLeft, textWidth, textTop + (i + 0.5f) * lineHeight);
            }
            DrawTextLine(canvas, Fit(input.ValueText, artistFont, textWidth), artistFont, TitleColor, tall, textLeft, textWidth, textTop + lines.Count * lineHeight + artistFont.Size * LineHeight / 2f);
        }
    }

    private const float LineHeight = 1.2f;
    private const float MaxTitlePx = 15f;
    private const float MinTitlePx = 12f;

    private static float NowPlayingTextHeight(float titlePx, int lines) => (lines + 1f) * titlePx * LineHeight;

    /// <summary>The largest title size, in design units, whose wrap fits two lines; the smallest, cut, when none does.</summary>
    internal static (SKFont Font, List<string> Lines) FitTitle(string title, SKTypeface face, float maxWidth, float scale)
    {
        for (var units = MaxTitlePx; ; units -= 1f)
        {
            var font = RenderKit.CreateFont(face, MathF.Max(8f, units * scale), bold: true);
            var lines = Wrap(title, font, maxWidth, 2, out var cut);
            if (!cut || units <= MinTitlePx || units * scale <= 8f)
            {
                return (font, lines);
            }
            font.Dispose();
        }
    }

    /// <summary>Greedy wrap at spaces or between CJK characters, forced inside a too-wide word; the last line is cut with an ellipsis.</summary>
    internal static List<string> Wrap(string text, SKFont font, float maxWidth, int maxLines, out bool cut)
    {
        var lines = new List<string>();
        cut = false;
        var rest = (text ?? "").Trim();
        while (rest.Length > 0)
        {
            if (lines.Count == maxLines - 1 || RenderKit.MeasureWidth(rest, font) <= maxWidth)
            {
                var last = Fit(rest, font, maxWidth);
                cut = last != rest;
                lines.Add(last);
                break;
            }
            var fit = 0;
            for (var i = 1; i < rest.Length; i++)
            {
                if (char.IsLowSurrogate(rest[i]))
                {
                    continue;
                }
                if (RenderKit.MeasureWidth(rest[..i].TrimEnd(), font) > maxWidth)
                {
                    break;
                }
                fit = i;
            }
            if (fit == 0)
            {
                fit = char.IsHighSurrogate(rest[0]) && rest.Length > 1 ? 2 : 1;
            }
            var at = fit;
            for (var j = fit < rest.Length ? fit : 0; j > 0; j--)
            {
                if (rest[j] == ' ' || rest[j - 1] == ' '
                    || ((IsCjk(rest[j - 1]) || IsCjk(rest[j])) && !char.IsLowSurrogate(rest[j]) && !NoLineStart.Contains(rest[j]) && !NoLineEnd.Contains(rest[j - 1])))
                {
                    at = j;
                    break;
                }
            }
            lines.Add(rest[..at].TrimEnd());
            rest = rest[at..].TrimStart();
        }
        return lines;
    }

    private const string NoLineStart = "、。，．・：；？！）」』】〉》ー々ぁぃぅぇぉっゃゅょァィゥェォッャュョ";
    private const string NoLineEnd = "（「『【〈《";

    private static bool IsCjk(char c) => c is >= '\u2E80' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7AF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFFEF';

    private static void DrawTextLine(SKCanvas canvas, string text, SKFont font, SKColor color, bool centered, float left, float width, float centerY)
    {
        if (centered)
        {
            RenderKit.DrawCentered(canvas, text, font, color, new SKPoint(left + width / 2f, centerY));
        }
        else
        {
            RenderKit.DrawLeft(canvas, text, font, color, left, centerY);
        }
    }

    private void DrawCover(SKCanvas canvas, DialSegmentInput input, SKPoint topLeft, float size, float scale, bool dim)
    {
        if (input.Cover is not { } cover)
        {
            var icon = size * 0.8f;
            DrawIcon(canvas, input, new SKPoint(topLeft.X + (size - icon) / 2f, topLeft.Y + (size - icon) / 2f), icon, dim);
            return;
        }
        var px = Math.Max(1, (int)MathF.Round(size));
        using var sized = RenderKit.Resize(cover, px, px);
        RoundCorners(sized, 6f * scale);
        RenderKit.DrawImage(canvas, sized, (int)MathF.Round(topLeft.X), (int)MathF.Round(topLeft.Y), dim ? 0.43f : 1f);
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
