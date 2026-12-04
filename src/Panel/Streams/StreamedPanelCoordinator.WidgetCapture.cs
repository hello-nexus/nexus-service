using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Panel;
using Nexus.Service.Platform;

namespace Nexus.Service.Panel.Streams;

// A capture is a stream session no device owns: the off-screen render host reconciles it from the
// assignments list like any panel's, posts raw BGRA to the same ingest route, and the frame is read here.
public sealed partial class StreamedPanelCoordinator : IWidgetFrameCapturer
{
    private readonly Dictionary<string, (StreamSession Session, StreamedPanelProfile Profile)> _captures = new(StringComparer.Ordinal);

    // Caller holds _lock.
    private void AddCaptureAssignments(StreamAssignmentsResponse response)
    {
        foreach (var (session, profile) in _captures.Values)
        {
            if (session.Closed) continue;
            response.Assignments.Add(new StreamAssignmentDto
            {
                SessionId = session.SessionId,
                PanelDeviceId = session.PanelDeviceId,
                CssWidth = profile.CssWidth,
                CssHeight = profile.CssHeight,
                Dpr = profile.Dpr,
                Fps = profile.Fps,
                Codec = "rawBgra",
            });
        }
    }

    private StreamSession? TryBindCapture(string sessionId)
    {
        StreamSession? session = null;
        lock (_lock)
        {
            if (_captures.TryGetValue(sessionId, out var capture) && !capture.Session.Closed) session = capture.Session;
        }
        session?.ResetForNewIngest();
        return session;
    }

    public async Task<WidgetCaptureResult> CaptureAsync(WidgetCaptureRequest request, WidgetCaptureTiming timing, CancellationToken ct)
    {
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
        var session = new StreamSession(NewSessionId(), info, request.PanelDeviceId);
        session.SetTransportUp(true);
        lock (_lock) _captures[session.SessionId] = (session, profile);
        _notifyOverlay?.Invoke();
        try
        {
            return await Task.Run(() => CollectFrame(session, profile, timing, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) _captures.Remove(session.SessionId);
            session.Close();
            _notifyOverlay?.Invoke();
        }
    }

    private const int CaptureFps = 10;
    private const int FramePollMs = 50;

    private static WidgetCaptureResult CollectFrame(StreamSession session, StreamedPanelProfile profile, WidgetCaptureTiming timing, CancellationToken ct)
    {
        var width = StreamedPanelProfile.FramePixels(profile.CssWidth, profile.Dpr);
        var height = StreamedPanelProfile.FramePixels(profile.CssHeight, profile.Dpr);
        var expected = (long)width * height * 4;
        var clock = Stopwatch.StartNew();
        byte[]? latest = null;
        var firstAt = TimeSpan.Zero;
        var lastAt = TimeSpan.Zero;
        var frames = 0;
        var everBound = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = clock.Elapsed;
            if (latest is not null && (now - lastAt >= timing.Quiet || now - firstAt >= timing.MaxSettle))
            {
                return Result(WidgetCaptureStatus.Captured);
            }
            if (now >= timing.Timeout)
            {
                if (latest is not null) return Result(WidgetCaptureStatus.Captured);
                return Result(everBound ? WidgetCaptureStatus.TimedOut : WidgetCaptureStatus.NoRenderer);
            }
            session.WaitForFrame(FramePollMs);
            everBound |= session.State == StreamSessionState.Live;
            var frame = session.TakeNewest();
            if (frame is null) continue;
            try
            {
                if (frame.Bytes.Length != expected) return Result(WidgetCaptureStatus.BadFrame);
                latest = frame.Bytes.ToArray();
            }
            finally
            {
                frame.Release();
            }
            frames++;
            lastAt = clock.Elapsed;
            if (frames == 1) firstAt = lastAt;
        }

        WidgetCaptureResult Result(WidgetCaptureStatus status) => new()
        {
            Status = status,
            Width = width,
            Height = height,
            Bgra = status == WidgetCaptureStatus.Captured ? latest! : Array.Empty<byte>(),
            FramesSeen = frames,
        };
    }
}
