using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Models.Panel;
using Nexus.Service.Platform;

namespace Nexus.Service.Panel.Streams;

// A capture is a stream session no device owns: the off-screen render host reconciles it from the
// assignments list like any panel's, posts raw BGRA to the same ingest route, and the frame is read here.
public sealed partial class StreamedPanelCoordinator : IWidgetFrameCapturer
{
    private sealed class Capture
    {
        public required StreamSession Session { get; init; }
        public required StreamedPanelProfile Profile { get; init; }
        public HttpContext? IngestContext { get; set; }
    }

    private readonly Dictionary<string, Capture> _captures = new(StringComparer.Ordinal);

    private const int CaptureFps = 10;
    private const int FramePollMs = 50;

    /// <summary>Why no render host can run right now, or null; a capture fails at once with it instead of waiting.</summary>
    public Func<string?>? RenderUnavailableReason { get; set; }

    // Caller holds _lock. Captures are not user-visible, so a paused panel render does not hold them back.
    private void AddCaptureAssignments(StreamAssignmentsResponse response)
    {
        foreach (var capture in _captures.Values)
        {
            if (capture.Session.Closed) continue;
            response.Assignments.Add(new StreamAssignmentDto
            {
                SessionId = capture.Session.SessionId,
                PanelDeviceId = capture.Session.PanelDeviceId,
                CssWidth = capture.Profile.CssWidth,
                CssHeight = capture.Profile.CssHeight,
                Dpr = capture.Profile.Dpr,
                Fps = capture.Profile.Fps,
                Codec = "rawBgra",
            });
        }
    }

    private StreamSession? TryBindCapture(string sessionId, HttpContext ctx)
    {
        HttpContext? superseded = null;
        StreamSession? session = null;
        lock (_lock)
        {
            if (_captures.TryGetValue(sessionId, out var capture) && !capture.Session.Closed)
            {
                superseded = capture.IngestContext;
                capture.IngestContext = ctx;
                session = capture.Session;
            }
        }
        if (superseded is not null)
        {
            try { superseded.Abort(); } catch { }
        }
        session?.ResetForNewIngest();
        return session;
    }

    private bool OnCaptureIngestClosed(string sessionId, HttpContext ctx)
    {
        StreamSession? session = null;
        lock (_lock)
        {
            if (!_captures.TryGetValue(sessionId, out var capture)) return false;
            if (ReferenceEquals(capture.IngestContext, ctx))
            {
                capture.IngestContext = null;
                session = capture.Session;
            }
        }
        session?.SetIngestBound(false);
        return true;
    }

    public async Task<WidgetCaptureResult> CaptureAsync(WidgetCaptureRequest request, WidgetCaptureTiming timing, CancellationToken ct)
    {
        if (RenderUnavailableReason?.Invoke() is { } unavailable)
        {
            return new WidgetCaptureResult { Status = WidgetCaptureStatus.HostRefused, Reason = unavailable };
        }
        var profile = new StreamedPanelProfile
        {
            Kind = "widget-capture",
            DisplayName = "Widget capture",
            Surface = "widget-capture",
            CssWidth = request.CssWidth,
            CssHeight = request.CssHeight,
            Dpr = request.Dpr,
            Fps = CaptureFps,
            Codec = StreamCodec.RawBgra,
        };
        var info = new StreamedPanelDeviceInfo { Serial = "widget-capture", Profile = profile };
        var session = new StreamSession(request.Signal.CaptureId, info, request.PanelDeviceId);
        session.SetTransportUp(true);
        lock (_lock) _captures[session.SessionId] = new Capture { Session = session, Profile = profile };
        _notifyOverlay?.Invoke();
        try
        {
            return await Task.Run(() => CollectFrame(session, profile, request.Signal, timing, RenderUnavailableReason, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) _captures.Remove(session.SessionId);
            session.Close();
            _notifyOverlay?.Invoke();
        }
    }

    private static WidgetCaptureResult CollectFrame(StreamSession session, StreamedPanelProfile profile, WidgetCaptureSignal signal, WidgetCaptureTiming timing, Func<string?>? unavailable, CancellationToken ct)
    {
        var width = StreamedPanelProfile.FramePixels(profile.CssWidth, profile.Dpr);
        var height = StreamedPanelProfile.FramePixels(profile.CssHeight, profile.Dpr);
        var expected = (long)width * height * 4;
        var start = Stopwatch.GetTimestamp();
        byte[]? latest = null;
        long boundAt = 0;
        long firstFrameAt = 0;
        long lastFrameAt = 0;
        var frames = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = Stopwatch.GetTimestamp();
            var live = session.State == StreamSessionState.Live;
            if (live && boundAt == 0) boundAt = now;

            var ready = signal.Snapshot();
            if (signal.Refusal is { } refusal) return Result(WidgetCaptureStatus.HostRefused, refusal);
            if (!live && latest is null && unavailable?.Invoke() is { } reason) return Result(WidgetCaptureStatus.HostRefused, reason);
            if (ready.Kind == WidgetReadyKind.NotFound) return Result(WidgetCaptureStatus.NeverMounted, ready.Detail);

            if (ready.Kind != WidgetReadyKind.None && latest is not null)
            {
                var sinceFrame = Stopwatch.GetElapsedTime(Math.Max(lastFrameAt, ready.AtTimestamp), now);
                var sinceReady = Stopwatch.GetElapsedTime(ready.AtTimestamp, now);
                if (sinceFrame >= timing.Quiet || sinceReady >= timing.MaxSettle) return Result(WidgetCaptureStatus.Captured, null);
            }

            if (boundAt == 0 && Stopwatch.GetElapsedTime(start, now) >= timing.Bind) return Result(WidgetCaptureStatus.NoRenderer, null);
            if (boundAt != 0 && latest is null && Stopwatch.GetElapsedTime(boundAt, now) >= timing.Frame) return Result(live ? WidgetCaptureStatus.TimedOut : WidgetCaptureStatus.NoRenderer, null);
            if (latest is not null && ready.Kind == WidgetReadyKind.None && Stopwatch.GetElapsedTime(firstFrameAt, now) >= timing.Mount) return Result(live ? WidgetCaptureStatus.NeverMounted : WidgetCaptureStatus.NoRenderer, null);
            if (Stopwatch.GetElapsedTime(start, now) >= timing.Total)
            {
                if (ready.Kind != WidgetReadyKind.None && latest is not null) return Result(WidgetCaptureStatus.Captured, null);
                return Result(latest is not null ? WidgetCaptureStatus.NeverMounted : boundAt != 0 ? WidgetCaptureStatus.TimedOut : WidgetCaptureStatus.NoRenderer, null);
            }

            session.WaitForFrame(FramePollMs);
            var frame = session.TakeNewest();
            if (frame is null) continue;
            try
            {
                if (frame.Bytes.Length != expected) return Result(WidgetCaptureStatus.BadFrame, null);
                latest = frame.Bytes.ToArray();
            }
            finally
            {
                frame.Release();
            }
            frames++;
            lastFrameAt = Stopwatch.GetTimestamp();
            if (frames == 1) firstFrameAt = lastFrameAt;
        }

        WidgetCaptureResult Result(WidgetCaptureStatus status, string? reason) => new()
        {
            Status = status,
            Reason = reason,
            Width = width,
            Height = height,
            Bgra = status == WidgetCaptureStatus.Captured ? latest! : Array.Empty<byte>(),
            FramesSeen = frames,
        };
    }
}
