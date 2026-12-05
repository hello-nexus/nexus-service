using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Devices;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Panel.Streams;

public sealed class WidgetCaptureTests : IDisposable
{
    private readonly string _configPath = Path.Combine(Path.GetTempPath(), "nexus-wcap-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly string _storePath = Path.Combine(Path.GetTempPath(), "nexus-wcap-st-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly StreamedPanelCoordinator _coordinator;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly ManualTime _time = new();
    private WidgetCaptureSignal _signal = new("cap1");
    private int _overlayWakes;

    // A clock the test moves by hand: waits and the ready report are measured on it, not on the wall.
    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void AdvanceMs(long ms) => Interlocked.Add(ref _ticks, ms);
    }

    public WidgetCaptureTests()
    {
        var config = new JsonConfigStore(_configPath);
        _coordinator = new StreamedPanelCoordinator(
            Array.Empty<IStreamedPanelDiscovery>(), new StreamedPanelStore(_storePath), new PanelDeviceRegistry(config), new DeviceControlGate(config),
            notifyOverlay: () => { Interlocked.Increment(ref _overlayWakes); _wake.Release(); }, nowMs: () => 1_000_000);
    }

    public void Dispose()
    {
        foreach (var path in new[] { _configPath, _storePath })
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    // The signal carries the capture's clock; the capture, its frames and the ready report all read the hand-moved one.
    private void UseManualTime() => _signal = new WidgetCaptureSignal("cap1", _time);

    private WidgetCaptureRequest Request => new("widget-render~local.wingman.a~2x2~cap1", 189, 189, 2, _signal);

    private static WidgetCaptureTiming Timing(int bindMs = 5000, int frameMs = 5000, int mountMs = 5000, int quietMs = 100, int maxSettleMs = 2000, int totalMs = 10_000) =>
        new(TimeSpan.FromMilliseconds(bindMs), TimeSpan.FromMilliseconds(frameMs), TimeSpan.FromMilliseconds(mountMs),
            TimeSpan.FromMilliseconds(quietMs), TimeSpan.FromMilliseconds(maxSettleMs), TimeSpan.FromMilliseconds(totalMs));

    private static int FrameBytes() =>
        StreamedPanelProfile.FramePixels(189, 2) * StreamedPanelProfile.FramePixels(189, 2) * 4;

    private static StreamFrame Frame(int bytes, byte fill) => new()
    {
        Flags = StreamFraming.FlagIdr,
        Payload = Enumerable.Repeat(fill, bytes).ToArray(),
        Length = bytes,
    };

    // The coordinator wakes the overlay when it publishes the assignment, so the test waits on that.
    private async Task<StreamAssignmentDto> PublishedAssignment()
    {
        Assert.True(await _wake.WaitAsync(TimeSpan.FromSeconds(10)), "the capture never published its assignment");
        return _coordinator.GetAssignments().Assignments.Single(a => a.PanelDeviceId == Request.PanelDeviceId);
    }

    private async Task<StreamSession> BindHost(Task<WidgetCaptureResult> capture)
    {
        var assignment = await PublishedAssignment();
        Assert.False(capture.IsCompleted);
        return _coordinator.TryBindIngest(assignment.SessionId, new DefaultHttpContext())!;
    }

    [Fact]
    public async Task With_no_render_host_the_capture_reports_no_renderer_and_unpublishes()
    {
        var result = await _coordinator.CaptureAsync(Request, Timing(bindMs: 200), CancellationToken.None);

        Assert.Equal(WidgetCaptureStatus.NoRenderer, result.Status);
        Assert.Empty(_coordinator.GetAssignments().Assignments);
    }

    [Fact]
    public async Task A_platform_that_cannot_render_fails_at_once_with_its_reason_and_publishes_nothing()
    {
        _coordinator.RenderUnavailableReason = () => "No user is signed in at the console.";

        var result = await _coordinator.CaptureAsync(Request, Timing(), CancellationToken.None);

        Assert.Equal(WidgetCaptureStatus.HostRefused, result.Status);
        Assert.Equal("No user is signed in at the console.", result.Reason);
        Assert.Equal(0, _overlayWakes);
    }

    [Fact]
    public async Task A_reason_that_appears_while_waiting_ends_the_wait()
    {
        string? reason = null;
        _coordinator.RenderUnavailableReason = () => reason;
        var capture = _coordinator.CaptureAsync(Request, Timing(), CancellationToken.None);
        await PublishedAssignment();

        reason = "The overlay host is not installed.";

        var result = await capture;
        Assert.Equal(WidgetCaptureStatus.HostRefused, result.Status);
        Assert.Equal("The overlay host is not installed.", result.Reason);
    }

    [Fact]
    public async Task A_host_that_reports_a_fault_ends_the_wait_with_its_reason()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(), CancellationToken.None);
        await PublishedAssignment();

        _signal.Refuse("Screen Recording permission is not granted to Nexus.");

        var result = await capture;
        Assert.Equal(WidgetCaptureStatus.HostRefused, result.Status);
        Assert.Contains("Screen Recording", result.Reason);
    }

    [Fact]
    public async Task The_assignment_is_raw_bgra_at_the_requested_size_and_survives_a_paused_render()
    {
        _coordinator.SetRenderingPaused(true);
        var capture = _coordinator.CaptureAsync(Request, Timing(bindMs: 300, totalMs: 600), CancellationToken.None);

        var assignment = await PublishedAssignment();

        Assert.Equal("rawBgra", assignment.Codec);
        Assert.Equal(189, assignment.CssWidth);
        Assert.Equal(2, assignment.Dpr);
        Assert.Equal("cap1", assignment.SessionId);
        Assert.Null(assignment.FrameSection);
        await capture;
    }

    [Fact]
    public async Task Only_frames_that_arrive_after_the_widget_is_ready_can_be_the_capture()
    {
        UseManualTime();
        var passes = new SemaphoreSlim(0);
        _coordinator.CapturePassed = () => passes.Release();
        // Quiet is far shorter than the time the first post-ready frame takes to come.
        var capture = _coordinator.CaptureAsync(Request, Timing(quietMs: 150, mountMs: 600_000, frameMs: 600_000, maxSettleMs: 600_000, totalMs: 600_000), CancellationToken.None);
        var session = await BindHost(capture);
        session.AcceptFrame(Frame(FrameBytes(), 0x11));
        _time.AdvanceMs(1);
        _signal.MarkReady(WidgetReadyKind.Ready, null, new WidgetTileRect(16, 16, 188.1, 188.1));

        // Much longer than Quiet passes with only the half-drawn frame seen. Two passes after the clock
        // moves guarantee one of them ran entirely at the new reading.
        _time.AdvanceMs(1000);
        for (var i = 0; i < 2; i++)
        {
            Assert.True(await passes.WaitAsync(TimeSpan.FromSeconds(10)), "the capture loop stopped running");
        }
        Assert.False(capture.IsCompleted, "a frame from before the widget was ready was taken as the capture");

        session.AcceptFrame(Frame(FrameBytes(), 0x33));
        _time.AdvanceMs(200);

        var result = await capture.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(WidgetCaptureStatus.Captured, result.Status);
        Assert.Equal(FrameBytes(), result.Bgra.Length);
        Assert.All(result.Bgra.Take(64), b => Assert.Equal(0x33, b));
        Assert.Equal(2, result.FramesSeen);
        Assert.Empty(_coordinator.GetAssignments().Assignments);
    }

    [Fact]
    public async Task A_frame_taken_before_the_ready_report_stays_out_even_when_the_next_one_is_the_capture()
    {
        UseManualTime();
        var capture = _coordinator.CaptureAsync(Request, Timing(quietMs: 150, mountMs: 600_000, frameMs: 600_000, maxSettleMs: 600_000, totalMs: 600_000), CancellationToken.None);
        var session = await BindHost(capture);
        session.AcceptFrame(Frame(FrameBytes(), 0x11));
        _time.AdvanceMs(1);
        _signal.MarkReady(WidgetReadyKind.Ready, null, new WidgetTileRect(16, 16, 188.1, 188.1));
        _time.AdvanceMs(1);
        session.AcceptFrame(Frame(FrameBytes(), 0x22));
        _time.AdvanceMs(500);

        var result = await capture.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(WidgetCaptureStatus.Captured, result.Status);
        Assert.All(result.Bgra.Take(64), b => Assert.Equal(0x22, b));
    }

    [Fact]
    public async Task A_frame_that_arrives_after_the_ready_report_is_taken_even_when_the_loops_own_read_of_the_report_predates_it()
    {
        UseManualTime();
        var atGate = new SemaphoreSlim(0);
        var proceed = new SemaphoreSlim(0);
        var gated = 0;
        // Hold the loop after it read "not ready yet" and before it takes a frame.
        _coordinator.CapturePassed = () =>
        {
            if (Interlocked.Exchange(ref gated, 1) == 0)
            {
                atGate.Release();
                proceed.Wait(TimeSpan.FromSeconds(30));
            }
        };
        var capture = _coordinator.CaptureAsync(Request, Timing(quietMs: 150, mountMs: 600_000, frameMs: 600_000, maxSettleMs: 600_000, totalMs: 600_000), CancellationToken.None);
        var session = await BindHost(capture);
        Assert.True(await atGate.WaitAsync(TimeSpan.FromSeconds(10)), "the loop never reached the gate");

        _signal.MarkReady(WidgetReadyKind.Ready, null, new WidgetTileRect(16, 16, 188.1, 188.1));
        _time.AdvanceMs(1);
        session.AcceptFrame(Frame(FrameBytes(), 0x55));
        _time.AdvanceMs(500);
        proceed.Release();

        var result = await capture.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(WidgetCaptureStatus.Captured, result.Status);
        Assert.All(result.Bgra.Take(64), b => Assert.Equal(0x55, b));
    }

    [Fact]
    public async Task A_widget_that_is_ready_but_never_followed_by_a_frame_times_out_instead_of_returning_the_old_one()
    {
        UseManualTime();
        var passes = new SemaphoreSlim(0);
        _coordinator.CapturePassed = () => passes.Release();
        var capture = _coordinator.CaptureAsync(Request, Timing(frameMs: 3000, mountMs: 600_000, totalMs: 600_000), CancellationToken.None);
        var session = await BindHost(capture);
        session.AcceptFrame(Frame(FrameBytes(), 0x11));
        _time.AdvanceMs(1);
        _signal.MarkReady(WidgetReadyKind.Ready, null, new WidgetTileRect(16, 16, 188.1, 188.1));

        _time.AdvanceMs(3000);

        var result = await capture.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(WidgetCaptureStatus.TimedOut, result.Status);
        Assert.Contains("no frame after that", result.Reason);
        Assert.Empty(result.Bgra);
    }

    [Fact]
    public async Task Frames_that_never_come_with_a_mounted_widget_report_the_widget_as_never_mounted()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(mountMs: 300), CancellationToken.None);
        var session = await BindHost(capture);
        session.AcceptFrame(Frame(FrameBytes(), 0x11));

        var result = await capture;

        Assert.Equal(WidgetCaptureStatus.NeverMounted, result.Status);
        Assert.Empty(result.Bgra);
    }

    [Fact]
    public async Task A_page_that_cannot_find_the_widget_ends_the_wait_with_its_detail()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(), CancellationToken.None);
        var session = await BindHost(capture);
        session.AcceptFrame(Frame(FrameBytes(), 0x11));

        _signal.MarkReady(WidgetReadyKind.NotFound, "listing missing", null);

        var result = await capture;
        Assert.Equal(WidgetCaptureStatus.NeverMounted, result.Status);
        Assert.Equal("listing missing", result.Reason);
    }

    [Fact]
    public async Task A_connected_host_that_sends_nothing_times_out()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(frameMs: 300), CancellationToken.None);
        await BindHost(capture);

        Assert.Equal(WidgetCaptureStatus.TimedOut, (await capture).Status);
    }

    [Fact]
    public async Task A_host_whose_ingest_drops_reports_no_renderer_not_a_timeout()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(frameMs: 300), CancellationToken.None);
        var assignment = await PublishedAssignment();
        var ctx = new DefaultHttpContext();
        Assert.NotNull(_coordinator.TryBindIngest(assignment.SessionId, ctx));

        _coordinator.OnIngestClosed(assignment.SessionId, ctx);

        Assert.Equal(WidgetCaptureStatus.NoRenderer, (await capture).Status);
    }

    [Fact]
    public async Task A_second_ingest_connection_supersedes_the_first_and_the_first_closing_does_not_drop_the_capture()
    {
        UseManualTime();
        var capture = _coordinator.CaptureAsync(Request, Timing(quietMs: 100, mountMs: 600_000, frameMs: 600_000, maxSettleMs: 600_000, totalMs: 600_000), CancellationToken.None);
        var assignment = await PublishedAssignment();
        var first = new DefaultHttpContext();
        var second = new DefaultHttpContext();
        _coordinator.TryBindIngest(assignment.SessionId, first);

        var session = _coordinator.TryBindIngest(assignment.SessionId, second)!;
        _coordinator.OnIngestClosed(assignment.SessionId, first);

        Assert.Equal(StreamSessionState.Live, session.State);
        // The frame the capture takes is one that arrived after the widget was ready.
        _signal.MarkReady(WidgetReadyKind.Ready, null, null);
        _time.AdvanceMs(1);
        session.AcceptFrame(Frame(FrameBytes(), 0x44));
        _time.AdvanceMs(200);
        Assert.Equal(WidgetCaptureStatus.Captured, (await capture.WaitAsync(TimeSpan.FromSeconds(10))).Status);
    }

    [Fact]
    public async Task A_frame_of_the_wrong_size_is_rejected()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(), CancellationToken.None);
        var session = await BindHost(capture);
        session.AcceptFrame(Frame(FrameBytes() - 4, 0x33));

        Assert.Equal(WidgetCaptureStatus.BadFrame, (await capture).Status);
    }

    [Fact]
    public async Task The_settle_deadline_counts_from_the_mount_while_frames_keep_arriving()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(quietMs: 5_000, maxSettleMs: 300, totalMs: 10_000), CancellationToken.None);
        var session = await BindHost(capture);
        session.AcceptFrame(Frame(FrameBytes(), 1));
        _signal.MarkReady(WidgetReadyKind.Ready, null, null);
        using var feeder = new CancellationTokenSource();
        var feeding = Task.Run(async () =>
        {
            byte n = 2;
            while (!feeder.IsCancellationRequested)
            {
                session.AcceptFrame(Frame(FrameBytes(), n++));
                await Task.Delay(20);
            }
        });

        var result = await capture;
        feeder.Cancel();
        await feeding;
        Assert.Equal(WidgetCaptureStatus.Captured, result.Status);
        Assert.True(result.FramesSeen > 1);
    }

    [Fact]
    public async Task An_unknown_session_does_not_bind()
    {
        Assert.Null(_coordinator.TryBindIngest("nope", new DefaultHttpContext()));
        await Task.CompletedTask;
    }
}
