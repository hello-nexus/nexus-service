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
    private int _overlayWakes;

    public WidgetCaptureTests()
    {
        var config = new JsonConfigStore(_configPath);
        _coordinator = new StreamedPanelCoordinator(
            Array.Empty<IStreamedPanelDiscovery>(), new StreamedPanelStore(_storePath), new PanelDeviceRegistry(config), new DeviceControlGate(config),
            notifyOverlay: () => Interlocked.Increment(ref _overlayWakes), nowMs: () => 1_000_000);
    }

    public void Dispose()
    {
        foreach (var path in new[] { _configPath, _storePath })
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    private static readonly WidgetCaptureRequest Request = new("widget-render~local.wingman.a~2x2", 189, 189, 2);

    private static WidgetCaptureTiming Timing(int timeoutMs = 5000, int quietMs = 100, int maxSettleMs = 2000) =>
        new(TimeSpan.FromMilliseconds(timeoutMs), TimeSpan.FromMilliseconds(quietMs), TimeSpan.FromMilliseconds(maxSettleMs));

    private static StreamFrame Frame(int bytes, byte fill) => new()
    {
        Flags = StreamFraming.FlagIdr,
        Payload = Enumerable.Repeat(fill, bytes).ToArray(),
        Length = bytes,
    };

    private async Task<StreamAssignmentDto> WaitForAssignment()
    {
        for (var i = 0; i < 200; i++)
        {
            var found = _coordinator.GetAssignments().Assignments.FirstOrDefault(a => a.PanelDeviceId == Request.PanelDeviceId);
            if (found is not null) return found;
            await Task.Delay(10);
        }
        throw new TimeoutException("the capture assignment was never published");
    }

    private static int FrameBytes() =>
        StreamedPanelProfile.FramePixels(Request.CssWidth, Request.Dpr) * StreamedPanelProfile.FramePixels(Request.CssHeight, Request.Dpr) * 4;

    [Fact]
    public async Task Capture_with_no_render_host_reports_no_renderer_and_unpublishes()
    {
        var result = await _coordinator.CaptureAsync(Request, Timing(timeoutMs: 200), CancellationToken.None);

        Assert.Equal(WidgetCaptureStatus.NoRenderer, result.Status);
        Assert.Empty(_coordinator.GetAssignments().Assignments);
    }

    [Fact]
    public async Task Capture_publishes_a_raw_assignment_and_returns_the_newest_frame()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(), CancellationToken.None);
        var assignment = await WaitForAssignment();

        Assert.Equal("rawBgra", assignment.Codec);
        Assert.Equal(189, assignment.CssWidth);
        Assert.Equal(2, assignment.Dpr);
        Assert.Null(assignment.FrameSection);

        var session = _coordinator.TryBindIngest(assignment.SessionId, new DefaultHttpContext());
        Assert.NotNull(session);
        session!.AcceptFrame(Frame(FrameBytes(), 0x11));
        session.AcceptFrame(Frame(FrameBytes(), 0x22));

        var result = await capture;
        Assert.Equal(WidgetCaptureStatus.Captured, result.Status);
        Assert.Equal(StreamedPanelProfile.FramePixels(189, 2), result.Width);
        Assert.Equal(FrameBytes(), result.Bgra.Length);
        Assert.All(result.Bgra.Take(64), b => Assert.Equal(0x22, b));
        Assert.Empty(_coordinator.GetAssignments().Assignments);
        Assert.True(_overlayWakes >= 2);
    }

    [Fact]
    public async Task Capture_with_a_connected_host_that_sends_nothing_times_out_instead_of_reporting_no_renderer()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(timeoutMs: 400), CancellationToken.None);
        var assignment = await WaitForAssignment();
        Assert.NotNull(_coordinator.TryBindIngest(assignment.SessionId, new DefaultHttpContext()));

        Assert.Equal(WidgetCaptureStatus.TimedOut, (await capture).Status);
    }

    [Fact]
    public async Task Capture_rejects_a_frame_of_the_wrong_size()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(), CancellationToken.None);
        var assignment = await WaitForAssignment();
        var session = _coordinator.TryBindIngest(assignment.SessionId, new DefaultHttpContext());
        session!.AcceptFrame(Frame(FrameBytes() - 4, 0x33));

        Assert.Equal(WidgetCaptureStatus.BadFrame, (await capture).Status);
    }

    [Fact]
    public async Task Capture_settles_at_the_deadline_while_frames_keep_arriving()
    {
        var capture = _coordinator.CaptureAsync(Request, Timing(timeoutMs: 10_000, quietMs: 5_000, maxSettleMs: 300), CancellationToken.None);
        var assignment = await WaitForAssignment();
        var session = _coordinator.TryBindIngest(assignment.SessionId, new DefaultHttpContext())!;
        using var feeder = new CancellationTokenSource();
        var feeding = Task.Run(async () =>
        {
            byte n = 1;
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
