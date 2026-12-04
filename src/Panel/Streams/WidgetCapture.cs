using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Panel.Streams;

public enum WidgetCaptureStatus
{
    Captured,
    /// <summary>No render host connected to the capture session before the timeout.</summary>
    NoRenderer,
    /// <summary>A render host connected but delivered no frame in time.</summary>
    TimedOut,
    /// <summary>A frame arrived whose byte length does not match the requested pixel size.</summary>
    BadFrame,
}

/// <summary>One page to render off-screen: the panel device id path segment and the CSS viewport.</summary>
public sealed record WidgetCaptureRequest(string PanelDeviceId, int CssWidth, int CssHeight, double Dpr);

/// <summary>A frame is final once no newer one arrived for <see cref="Quiet"/>, or <see cref="MaxSettle"/> after the first.</summary>
public sealed record WidgetCaptureTiming(TimeSpan Timeout, TimeSpan Quiet, TimeSpan MaxSettle);

public sealed class WidgetCaptureResult
{
    public required WidgetCaptureStatus Status { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] Bgra { get; init; } = Array.Empty<byte>();
    public int FramesSeen { get; init; }
}

/// <summary>Renders a page with the platform's off-screen stream host and returns one raw frame.</summary>
public interface IWidgetFrameCapturer
{
    Task<WidgetCaptureResult> CaptureAsync(WidgetCaptureRequest request, WidgetCaptureTiming timing, CancellationToken ct);
}
