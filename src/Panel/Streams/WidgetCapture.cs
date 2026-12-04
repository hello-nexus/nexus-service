using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Panel.Streams;

public enum WidgetCaptureStatus
{
    Captured,
    /// <summary>No render host connected to the capture session, or it disconnected.</summary>
    NoRenderer,
    /// <summary>A render host is connected but delivered no frame in time.</summary>
    TimedOut,
    /// <summary>Frames arrived but the page never reported the widget mounted.</summary>
    NeverMounted,
    /// <summary>A frame arrived whose byte length does not match the requested pixel size.</summary>
    BadFrame,
    /// <summary>The platform or the render host said it cannot render, with a reason.</summary>
    HostRefused,
}

public enum WidgetReadyOutcome { Applied, UnknownCapture, UnknownState }

public enum WidgetReadyKind
{
    None,
    /// <summary>The widget mounted and drew its first data.</summary>
    Ready,
    /// <summary>The widget failed to mount; the page shows its error.</summary>
    MountError,
    /// <summary>The page could not find the widget's listing.</summary>
    NotFound,
}

/// <summary>The tile's rectangle in CSS pixels of the captured page.</summary>
public readonly record struct WidgetTileRect(double X, double Y, double Width, double Height);

/// <summary>
/// What one capture learns from the page and the host besides pixels. The page identifies itself with
/// <see cref="CaptureId"/>, so its readiness, errors and attempted host actions are scoped to this capture.
/// </summary>
public sealed class WidgetCaptureSignal
{
    private const int MaxMessageChars = 1000;
    private const int MaxErrors = 5;

    private readonly object _gate = new();
    private readonly IReadOnlySet<string> _liveActions;
    private readonly List<WidgetCaptureError> _errors = new();
    private readonly List<string> _attempted = new();

    public WidgetCaptureSignal(string captureId, IReadOnlySet<string> liveActions)
    {
        CaptureId = captureId;
        _liveActions = liveActions;
    }

    public string CaptureId { get; }

    public WidgetReadyKind Ready { get; private set; }
    public string? ReadyDetail { get; private set; }
    public WidgetTileRect? Tile { get; private set; }
    public long ReadyAtTimestamp { get; private set; }
    public string? Refusal { get; private set; }

    public void MarkReady(WidgetReadyKind kind, string? detail, WidgetTileRect? tile)
    {
        lock (_gate)
        {
            if (Ready != WidgetReadyKind.None) return;
            Ready = kind;
            ReadyDetail = detail is { Length: > MaxMessageChars } ? detail[..MaxMessageChars] : detail;
            Tile = tile;
            ReadyAtTimestamp = Stopwatch.GetTimestamp();
        }
    }

    public void Refuse(string reason)
    {
        lock (_gate) Refusal ??= reason.Length > MaxMessageChars ? reason[..MaxMessageChars] : reason;
    }

    public void AddError(string kind, string message, int? line)
    {
        lock (_gate)
        {
            if (_errors.Count >= MaxErrors) return;
            var text = message.Length > MaxMessageChars ? message[..MaxMessageChars] : message;
            if (_errors.Exists(e => e.Kind == kind && e.Message == text && e.Line == line)) return;
            _errors.Add(new WidgetCaptureError(kind, text, line));
        }
    }

    /// <summary>
    /// True when a host action from this capture must not run: only the read actions in the limits do. The
    /// attempt is recorded either way so the render result can tell the author what the widget tried.
    /// </summary>
    public bool SuppressDispatch(string action)
    {
        var suppress = !_liveActions.Contains(action);
        if (suppress)
        {
            lock (_gate)
            {
                if (!_attempted.Contains(action)) _attempted.Add(action);
            }
        }
        return suppress;
    }

    public IReadOnlyList<WidgetCaptureError> Errors()
    {
        lock (_gate) return _errors.ToArray();
    }

    public IReadOnlyList<string> AttemptedActions()
    {
        lock (_gate) return _attempted.ToArray();
    }
}

public sealed record WidgetCaptureError(string Kind, string Message, int? Line);

/// <summary>The captures in flight, found by the id their page carries.</summary>
public sealed class WidgetCaptureSignals
{
    private readonly ConcurrentDictionary<string, WidgetCaptureSignal> _byId = new(StringComparer.Ordinal);
    private readonly IReadOnlySet<string> _liveActions;

    public WidgetCaptureSignals(IReadOnlySet<string> liveActions)
    {
        _liveActions = liveActions;
    }

    public WidgetCaptureSignal Start()
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(9);
        var signal = new WidgetCaptureSignal(Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('='), _liveActions);
        _byId[signal.CaptureId] = signal;
        return signal;
    }

    public void End(WidgetCaptureSignal signal) => _byId.TryRemove(signal.CaptureId, out _);

    /// <summary>Applies a render page's ready report: <paramref name="state"/> is ready, mount-error or not-found, the tile its rectangle in CSS pixels.</summary>
    public WidgetReadyOutcome Report(string captureId, string state, string? detail, double? x, double? y, double? width, double? height)
    {
        if (!TryGet(captureId, out var signal)) return WidgetReadyOutcome.UnknownCapture;
        var kind = state switch
        {
            "ready" => WidgetReadyKind.Ready,
            "mount-error" => WidgetReadyKind.MountError,
            "not-found" => WidgetReadyKind.NotFound,
            _ => WidgetReadyKind.None,
        };
        if (kind == WidgetReadyKind.None) return WidgetReadyOutcome.UnknownState;
        WidgetTileRect? tile = x is { } tx && y is { } ty && width is { } tw && height is { } th
            && double.IsFinite(tx) && double.IsFinite(ty) && double.IsFinite(tw) && double.IsFinite(th)
            ? new WidgetTileRect(tx, ty, tw, th)
            : null;
        signal.MarkReady(kind, detail, tile);
        return WidgetReadyOutcome.Applied;
    }

    public bool TryGet(string? captureId, out WidgetCaptureSignal signal)
    {
        signal = null!;
        return captureId is not null && _byId.TryGetValue(captureId, out signal!);
    }
}

/// <param name="Bind">How long a render host may take to connect.</param>
/// <param name="Frame">How long a connected host may take to deliver its first frame.</param>
/// <param name="Mount">How long after the first frame the page may take to report the widget mounted.</param>
/// <param name="Quiet">A frame is final once none arrived for this long after the widget mounted.</param>
/// <param name="MaxSettle">Finalizes the newest frame this long after the widget mounted when frames never stop.</param>
/// <param name="Total">The bound on the whole capture.</param>
public sealed record WidgetCaptureTiming(TimeSpan Bind, TimeSpan Frame, TimeSpan Mount, TimeSpan Quiet, TimeSpan MaxSettle, TimeSpan Total);

/// <summary>One page to render off-screen: the panel device id path segment, the CSS viewport and the capture's signal.</summary>
public sealed record WidgetCaptureRequest(string PanelDeviceId, int CssWidth, int CssHeight, double Dpr, WidgetCaptureSignal Signal);

public sealed class WidgetCaptureResult
{
    public required WidgetCaptureStatus Status { get; init; }
    public string? Reason { get; init; }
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
