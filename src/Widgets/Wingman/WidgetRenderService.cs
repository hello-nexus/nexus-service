using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Panel.Streams;

namespace Nexus.Service.Widgets.Wingman;

public enum WidgetRenderStatus
{
    Rendered,
    NoRenderer,
    TimedOut,
    NeverMounted,
    HostRefused,
    BadFrame,
    ImageTooLarge,
    /// <summary>Not attempted: an earlier size showed the renderer is unavailable, or the call ran out of time.</summary>
    Skipped,
}

public sealed record WidgetRenderResult(
    string Size,
    WidgetRenderStatus Status,
    int Width,
    int Height,
    byte[] Png,
    bool LooksEmpty,
    string? Reason,
    WidgetReadyKind Ready,
    IReadOnlyList<WidgetCaptureError> Errors,
    IReadOnlyList<string> AttemptedActions,
    IReadOnlyList<string> StandInActions,
    IReadOnlyList<WidgetCaptureError>? ContractIssues = null,
    int DroppedContractIssues = 0)
{
    /// <summary>The renderer, not the widget, is why there is no image; such a render costs nothing.</summary>
    public bool IsInfrastructureFailure => Status is WidgetRenderStatus.NoRenderer or WidgetRenderStatus.TimedOut or WidgetRenderStatus.HostRefused or WidgetRenderStatus.BadFrame or WidgetRenderStatus.Skipped;

    public static WidgetRenderResult Skipped(string size, string reason) =>
        new(size, WidgetRenderStatus.Skipped, 0, 0, Array.Empty<byte>(), false, reason, WidgetReadyKind.None, Array.Empty<WidgetCaptureError>(), Array.Empty<string>(), Array.Empty<string>());
}

/// <summary>Renders one widget tile with the platform's off-screen panel renderer and encodes it as PNG.</summary>
public sealed class WidgetRenderService
{
    public const string PagePrefix = "widget-render~";

    // Color distance (sum of channel differences) under which two pixels read as the same fill.
    private const int FillTolerance = 24;
    // A tile with fewer differing pixels than this share of its inner area reads as empty.
    private const double EmptyPixelShare = 0.0005;

    private readonly IWidgetFrameCapturer? _capturer;
    private readonly WidgetCaptureSignals _signals;
    private readonly SemaphoreSlim _one = new(1, 1);

    public WidgetRenderService(IWidgetFrameCapturer? capturer, WidgetCaptureSignals signals, WingmanRenderLimits limits)
    {
        _capturer = capturer;
        _signals = signals;
        Limits = limits;
    }

    public WingmanRenderLimits Limits { get; }

    public static string PanelDeviceId(string widgetId, string size, string captureId) => $"{PagePrefix}{widgetId}~{size}~{captureId}";

    /// <summary>The viewport for a size: the largest tile the grid draws plus a margin all round, so the page's tile always fits and the real tile rectangle is cropped out of it.</summary>
    public static (int Width, int Height)? ViewportCssSize(string size, WingmanRenderLimits limits)
    {
        var parts = size.Split('x');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var cols)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var rows)
            || cols < 1 || rows < 1)
        {
            return null;
        }
        int Span(int n) => (int)Math.Ceiling(n * limits.CellPx + (n - 1) * limits.GapPx) + 2 * limits.ViewportMarginPx;
        return (Span(cols), Span(rows));
    }

    public async Task<WidgetRenderResult> RenderAsync(string widgetId, string size, CancellationToken ct)
    {
        if (_capturer is null || ViewportCssSize(size, Limits) is not { } viewport)
        {
            var reason = _capturer is null ? "This build has no off-screen renderer." : $"'{size}' is not a tile size.";
            return new WidgetRenderResult(size, WidgetRenderStatus.NoRenderer, 0, 0, Array.Empty<byte>(), false, reason, WidgetReadyKind.None, Array.Empty<WidgetCaptureError>(), Array.Empty<string>(), Array.Empty<string>());
        }
        await _one.WaitAsync(ct).ConfigureAwait(false);
        var signal = _signals.Start();
        try
        {
            var timing = new WidgetCaptureTiming(
                TimeSpan.FromSeconds(Limits.BindTimeoutSeconds),
                TimeSpan.FromSeconds(Limits.FrameTimeoutSeconds),
                TimeSpan.FromSeconds(Limits.MountTimeoutSeconds),
                TimeSpan.FromMilliseconds(Limits.QuietMs),
                TimeSpan.FromMilliseconds(Limits.MaxSettleMs),
                TimeSpan.FromSeconds(Limits.TotalTimeoutSeconds));
            var request = new WidgetCaptureRequest(PanelDeviceId(widgetId, size, signal.CaptureId), viewport.Width, viewport.Height, Limits.Dpr, signal);
            var capture = await _capturer.CaptureAsync(request, timing, ct).ConfigureAwait(false);
            var ready = signal.Snapshot();
            if (capture.Status != WidgetCaptureStatus.Captured)
            {
                var status = capture.Status switch
                {
                    WidgetCaptureStatus.TimedOut => WidgetRenderStatus.TimedOut,
                    WidgetCaptureStatus.NeverMounted => WidgetRenderStatus.NeverMounted,
                    WidgetCaptureStatus.BadFrame => WidgetRenderStatus.BadFrame,
                    WidgetCaptureStatus.HostRefused => WidgetRenderStatus.HostRefused,
                    _ => WidgetRenderStatus.NoRenderer,
                };
                return new WidgetRenderResult(size, status, 0, 0, Array.Empty<byte>(), false, capture.Reason, ready.Kind, signal.Errors(), signal.AttemptedActions(), signal.StandInActions(), signal.ContractIssues(), signal.DroppedContractIssues);
            }

            var (x, y, w, h) = TileRegion(ready.Tile, Limits.Dpr, capture.Width, capture.Height);
            var pixels = Crop(capture.Bgra, capture.Width, x, y, w, h);
            var png = PngWriter.EncodeBgra(w, h, pixels);
            if (png.Length > Limits.MaxImageBytes)
            {
                return new WidgetRenderResult(size, WidgetRenderStatus.ImageTooLarge, w, h, Array.Empty<byte>(), false, null, ready.Kind, signal.Errors(), signal.AttemptedActions(), signal.StandInActions(), signal.ContractIssues(), signal.DroppedContractIssues);
            }
            var empty = ready.Kind == WidgetReadyKind.Ready && LooksEmpty(pixels, w, h, PageBackground(capture.Bgra));
            return new WidgetRenderResult(size, WidgetRenderStatus.Rendered, w, h, png, empty, ready.Detail, ready.Kind, signal.Errors(), signal.AttemptedActions(), signal.StandInActions(), signal.ContractIssues(), signal.DroppedContractIssues);
        }
        finally
        {
            _signals.End(signal);
            _one.Release();
        }
    }

    /// <summary>CSS pixels along the right and bottom edges that no returned image may contain: the page's repaint marker sits in that corner.</summary>
    internal static int MarkerReservePx => WingmanWidgetLimits.Current.Render.PaintMarkerPx;

    /// <summary>The device-pixel rectangle of the tile inside a frame, or the whole frame when the page reported none; either way the marker corner is left out.</summary>
    internal static (int X, int Y, int W, int H) TileRegion(WidgetTileRect? tile, double dpr, int frameWidth, int frameHeight)
    {
        var reserve = (int)Math.Ceiling(MarkerReservePx * dpr);
        var maxW = Math.Max(1, frameWidth - reserve);
        var maxH = Math.Max(1, frameHeight - reserve);
        if (tile is not { } t || t.Width <= 0 || t.Height <= 0) return (0, 0, maxW, maxH);
        var x = Math.Clamp((int)Math.Round(t.X * dpr), 0, maxW - 1);
        var y = Math.Clamp((int)Math.Round(t.Y * dpr), 0, maxH - 1);
        var w = Math.Clamp((int)Math.Round(t.Width * dpr), 1, maxW - x);
        var h = Math.Clamp((int)Math.Round(t.Height * dpr), 1, maxH - y);
        return (x, y, w, h);
    }

    private static byte[] Crop(byte[] bgra, int frameWidth, int x, int y, int w, int h)
    {
        var frameHeight = bgra.Length / 4 / frameWidth;
        if (x == 0 && y == 0 && w == frameWidth && h == frameHeight) return bgra;
        var cropped = new byte[w * h * 4];
        for (var row = 0; row < h; row++)
        {
            Buffer.BlockCopy(bgra, ((y + row) * frameWidth + x) * 4, cropped, row * w * 4, w * 4);
        }
        return cropped;
    }

    private static uint PageBackground(byte[] frame) => BitConverter.ToUInt32(frame, 0);

    // The card edge and corners differ from the fill in every tile, so only the inner area is compared.
    internal static bool LooksEmpty(ReadOnlySpan<byte> bgra, int width, int height, uint pageBackground)
    {
        var insetX = width / 10;
        var insetY = height / 10;
        if (width - 2 * insetX < 1 || height - 2 * insetY < 1) return true;
        var fill = BitConverter.ToUInt32(bgra.Slice((insetY * width + insetX) * 4, 4));
        var allowed = (int)((width - 2 * insetX) * (height - 2 * insetY) * EmptyPixelShare);
        var differing = 0;
        for (var y = insetY; y < height - insetY; y++)
        {
            for (var x = insetX; x < width - insetX; x++)
            {
                var pixel = BitConverter.ToUInt32(bgra.Slice((y * width + x) * 4, 4));
                if (Distance(pixel, fill) > FillTolerance && Distance(pixel, pageBackground) > FillTolerance && ++differing > allowed) return false;
            }
        }
        return true;
    }

    private static int Distance(uint a, uint b) =>
        Math.Abs((int)(a & 0xFF) - (int)(b & 0xFF))
        + Math.Abs((int)((a >> 8) & 0xFF) - (int)((b >> 8) & 0xFF))
        + Math.Abs((int)((a >> 16) & 0xFF) - (int)((b >> 16) & 0xFF));
}
