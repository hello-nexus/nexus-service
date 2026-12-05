using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Text.RegularExpressions;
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
public sealed partial class WidgetCaptureSignal
{
    private const int MaxMessageChars = 1000;
    private const int MaxErrors = 5;
    /// <summary>Contract and static-check findings keep their own list, so a long run of them never crowds out a runtime error and a runtime error never hides one.</summary>
    private const int MaxContractIssues = 12;
    public const string ContractKind = "contract-issue";
    /// <summary>
    /// A contract finding that starts with this says a check could not run (nexus-web staticCheck.ts UNAVAILABLE_PREFIX). It is
    /// kept outside the bound on findings, so a long list of real ones never hides that a check did not look.
    /// </summary>
    public const string UnavailablePrefix = "static check unavailable";
    private const int MaxUnavailableNotes = 4;
    private const int MaxPageDropped = 1000;

    private readonly object _gate = new();
    private readonly List<WidgetCaptureError> _errors = new();
    private readonly List<WidgetCaptureError> _contract = new();
    private int _contractDropped;
    private int _pageDropped;
    private readonly List<string> _attempted = new();
    private readonly List<string> _standIns = new();
    private WidgetReadyKind _ready;
    private string? _readyDetail;
    private WidgetTileRect? _tile;
    private long _readyAtTimestamp;
    private string? _refusal;

    private readonly TimeProvider _time;

    /// <summary>
    /// <paramref name="time"/> is the capture's one clock: the ready report, every frame's arrival and every wait
    /// of the capture read it (the coordinator takes it from here), so "arrived after the widget was ready"
    /// always compares two readings of the same clock.
    /// </summary>
    public WidgetCaptureSignal(string captureId, TimeProvider? time = null)
    {
        CaptureId = captureId;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The clock this capture is measured on.</summary>
    public TimeProvider Time => _time;

    public string CaptureId { get; }

    /// <summary>The ready report as one consistent read; the kind, detail, tile and time are written together under the lock.</summary>
    public WidgetReadySnapshot Snapshot()
    {
        lock (_gate) return new WidgetReadySnapshot(_ready, _readyDetail, _tile, _readyAtTimestamp);
    }

    public WidgetReadyKind Ready => Snapshot().Kind;
    public string? ReadyDetail => Snapshot().Detail;
    public WidgetTileRect? Tile => Snapshot().Tile;

    public string? Refusal
    {
        get { lock (_gate) return _refusal; }
    }

    public void MarkReady(WidgetReadyKind kind, string? detail, WidgetTileRect? tile)
    {
        lock (_gate)
        {
            if (_ready != WidgetReadyKind.None) return;
            _readyDetail = detail is { Length: > MaxMessageChars } ? detail[..MaxMessageChars] : detail;
            _tile = tile;
            _readyAtTimestamp = _time.GetTimestamp();
            _ready = kind;
        }
    }

    public void Refuse(string reason)
    {
        lock (_gate) _refusal ??= reason.Length > MaxMessageChars ? reason[..MaxMessageChars] : reason;
    }

    public void AddError(string kind, string message, int? line)
    {
        lock (_gate)
        {
            var contract = kind == ContractKind;
            var list = contract ? _contract : _errors;
            var text = message.Length > MaxMessageChars ? message[..MaxMessageChars] : message;
            if (list.Exists(e => e.Kind == kind && e.Message == text && e.Line == line)) return;
            if (contract)
            {
                // The static check names the source line in the text and the host's tree check cannot, so the same issue arrives in
                // two spellings. One is kept, and it is the one with the line.
                var bare = WithoutLine(text);
                var twin = list.FindIndex(e => WithoutLine(e.Message) == bare);
                if (twin >= 0)
                {
                    if (!LineMark().IsMatch(list[twin].Message) && LineMark().IsMatch(text)) list[twin] = new WidgetCaptureError(kind, text, line);
                    return;
                }
            }
            if (contract && text.StartsWith(UnavailablePrefix, StringComparison.Ordinal))
            {
                if (list.Count(e => e.Message.StartsWith(UnavailablePrefix, StringComparison.Ordinal)) < MaxUnavailableNotes) list.Add(new WidgetCaptureError(kind, text, line));
                return;
            }
            var bounded = contract ? list.Count(e => !e.Message.StartsWith(UnavailablePrefix, StringComparison.Ordinal)) : list.Count;
            if (bounded >= (contract ? MaxContractIssues : MaxErrors))
            {
                if (contract) _contractDropped++;
                return;
            }
            list.Add(new WidgetCaptureError(kind, text, line));
        }
    }

    [GeneratedRegex(@" \(line \d+\)")]
    private static partial Regex LineMark();

    private static string WithoutLine(string text) => LineMark().Replace(text, "");

    public void NoteAttempted(string action)
    {
        lock (_gate)
        {
            if (!_attempted.Contains(action)) _attempted.Add(action);
        }
    }

    public void NoteStandIn(string action)
    {
        lock (_gate)
        {
            if (!_standIns.Contains(action)) _standIns.Add(action);
        }
    }

    public IReadOnlyList<WidgetCaptureError> Errors()
    {
        lock (_gate) return _errors.ToArray();
    }

    /// <summary>The contract and static-check findings of this capture, apart from its runtime errors.</summary>
    public IReadOnlyList<WidgetCaptureError> ContractIssues()
    {
        lock (_gate) return _contract.ToArray();
    }

    /// <summary>
    /// Findings the model was not shown, counted so it knows there were more: those past this list's bound, plus those the page
    /// withheld before posting them (its own caps and report budget), which only the page can count.
    /// </summary>
    public int DroppedContractIssues
    {
        get { lock (_gate) return _contractDropped + _pageDropped; }
    }

    /// <summary>Records how many findings the page withheld; a hostile or broken page cannot push the count past a fixed ceiling.</summary>
    public void NotePageDropped(int count)
    {
        lock (_gate) _pageDropped = Math.Clamp(count, 0, MaxPageDropped);
    }

    public IReadOnlyList<string> AttemptedActions()
    {
        lock (_gate) return _attempted.ToArray();
    }

    /// <summary>Read actions that answered with sample data instead of the user's.</summary>
    public IReadOnlyList<string> StandInActions()
    {
        lock (_gate) return _standIns.ToArray();
    }
}

public sealed record WidgetCaptureError(string Kind, string Message, int? Line);

public readonly record struct WidgetReadySnapshot(WidgetReadyKind Kind, string? Detail, WidgetTileRect? Tile, long AtTimestamp);

public enum WidgetDispatchGate { Run, Preview, StandIn }

/// <summary>The captures in flight, found by the id their page carries.</summary>
public sealed class WidgetCaptureSignals
{
    private readonly ConcurrentDictionary<string, WidgetCaptureSignal> _byId = new(StringComparer.Ordinal);
    private readonly IReadOnlySet<string> _liveActions;
    private readonly IReadOnlyDictionary<string, System.Text.Json.JsonElement> _standIns;

    public WidgetCaptureSignals(IReadOnlySet<string> liveActions, IReadOnlyDictionary<string, System.Text.Json.JsonElement> standIns)
    {
        _liveActions = liveActions;
        _standIns = standIns;
    }

    /// <summary>
    /// What a host action carrying a render capture tag may do. Any tag, registered or not, only ever runs a live-list
    /// action: a page that outlives its capture must not reach a device. Personal-data reads answer with their stand-in.
    /// </summary>
    public WidgetDispatchGate Gate(string captureId, string action, out System.Text.Json.JsonElement standIn)
    {
        standIn = default;
        TryGet(captureId, out var signal);
        if (_standIns.TryGetValue(action, out standIn))
        {
            signal?.NoteStandIn(action);
            return WidgetDispatchGate.StandIn;
        }
        if (_liveActions.Contains(action)) return WidgetDispatchGate.Run;
        signal?.NoteAttempted(action);
        return WidgetDispatchGate.Preview;
    }

    public WidgetCaptureSignal Start()
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(9);
        var signal = new WidgetCaptureSignal(Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('='));
        _byId[signal.CaptureId] = signal;
        return signal;
    }

    public void End(WidgetCaptureSignal signal) => _byId.TryRemove(signal.CaptureId, out _);

    /// <summary>Applies a render page's ready report: <paramref name="state"/> is ready, mount-error or not-found, the tile its rectangle in CSS pixels, <paramref name="contractDropped"/> the findings the page withheld.</summary>
    public WidgetReadyOutcome Report(string captureId, string state, string? detail, double? x, double? y, double? width, double? height, int? contractDropped = null)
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
        if (contractDropped is { } dropped) signal.NotePageDropped(dropped);
        return WidgetReadyOutcome.Applied;
    }

    /// <summary>Records that the page of the capture named by the last segment of <paramref name="path"/> was answered with an error status.</summary>
    public void NotePageResponse(string path, int status)
    {
        var parts = path[(path.LastIndexOf('/') + 1)..].Split('~');
        if (parts.Length == 4 && TryGet(parts[3], out var signal))
        {
            signal.Refuse($"The render page was refused with HTTP {status}, so the widget never loaded.");
        }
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
