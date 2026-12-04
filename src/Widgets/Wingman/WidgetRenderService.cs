using System;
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
    BadFrame,
    ImageTooLarge,
}

public sealed record WidgetRenderResult(string Size, WidgetRenderStatus Status, int Width, int Height, byte[] Png, bool LooksEmpty);

/// <summary>Renders one widget tile with the platform's off-screen panel renderer and encodes it as PNG.</summary>
public sealed class WidgetRenderService
{
    public const string PagePrefix = "widget-render~";

    // A tile with fewer differing pixels than this share of the frame reads as empty.
    private const double EmptyPixelShare = 0.0005;

    private readonly IWidgetFrameCapturer? _capturer;
    private readonly WingmanRenderLimits _limits;
    private readonly SemaphoreSlim _one = new(1, 1);

    public WidgetRenderService(IWidgetFrameCapturer? capturer, WingmanRenderLimits limits)
    {
        _capturer = capturer;
        _limits = limits;
    }

    public WingmanRenderLimits Limits => _limits;

    public static string PanelDeviceId(string widgetId, string size) => $"{PagePrefix}{widgetId}~{size}";

    /// <summary>The tile's CSS size from the dashboard grid metrics; null for a size that is not columns x rows.</summary>
    public static (int Width, int Height)? TileCssSize(string size, WingmanRenderLimits limits)
    {
        var parts = size.Split('x');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var cols)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var rows)
            || cols < 1 || rows < 1)
        {
            return null;
        }
        int Span(int n) => (int)Math.Ceiling(n * limits.CellPx + (n - 1) * limits.GapPx);
        return (Span(cols), Span(rows));
    }

    public async Task<WidgetRenderResult> RenderAsync(string widgetId, string size, CancellationToken ct)
    {
        if (_capturer is null || TileCssSize(size, _limits) is not { } css)
        {
            return new WidgetRenderResult(size, WidgetRenderStatus.NoRenderer, 0, 0, Array.Empty<byte>(), false);
        }
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var timing = new WidgetCaptureTiming(
                TimeSpan.FromSeconds(_limits.TimeoutSeconds),
                TimeSpan.FromMilliseconds(_limits.QuietMs),
                TimeSpan.FromMilliseconds(_limits.MaxSettleMs));
            var capture = await _capturer.CaptureAsync(new WidgetCaptureRequest(PanelDeviceId(widgetId, size), css.Width, css.Height, _limits.Dpr), timing, ct).ConfigureAwait(false);
            if (capture.Status != WidgetCaptureStatus.Captured)
            {
                var status = capture.Status switch
                {
                    WidgetCaptureStatus.TimedOut => WidgetRenderStatus.TimedOut,
                    WidgetCaptureStatus.BadFrame => WidgetRenderStatus.BadFrame,
                    _ => WidgetRenderStatus.NoRenderer,
                };
                return new WidgetRenderResult(size, status, capture.Width, capture.Height, Array.Empty<byte>(), false);
            }
            var png = PngWriter.EncodeBgra(capture.Width, capture.Height, capture.Bgra);
            if (png.Length > _limits.MaxImageBytes)
            {
                return new WidgetRenderResult(size, WidgetRenderStatus.ImageTooLarge, capture.Width, capture.Height, Array.Empty<byte>(), false);
            }
            return new WidgetRenderResult(size, WidgetRenderStatus.Rendered, capture.Width, capture.Height, png, LooksEmpty(capture.Bgra, capture.Width, capture.Height));
        }
        finally
        {
            _one.Release();
        }
    }

    // The card edge and corners differ from the fill in every tile, so only the inner area is compared.
    internal static bool LooksEmpty(ReadOnlySpan<byte> bgra, int width, int height)
    {
        var insetX = width / 10;
        var insetY = height / 10;
        if (width - 2 * insetX < 1 || height - 2 * insetY < 1) return true;
        var baseline = BitConverter.ToUInt32(bgra.Slice((insetY * width + insetX) * 4, 4));
        var allowed = (int)((width - 2 * insetX) * (height - 2 * insetY) * EmptyPixelShare);
        var differing = 0;
        for (var y = insetY; y < height - insetY; y++)
        {
            for (var x = insetX; x < width - insetX; x++)
            {
                if (BitConverter.ToUInt32(bgra.Slice((y * width + x) * 4, 4)) != baseline && ++differing > allowed) return false;
            }
        }
        return true;
    }
}
