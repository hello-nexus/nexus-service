using Nexus.Service.Panel.Streams;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

public sealed class WidgetCaptureSignalTests
{
    private static readonly IReadOnlySet<string> Live = new HashSet<string> { "lighting.state", "media.nowPlaying" };

    [Fact]
    public void Read_actions_run_and_every_other_action_is_suppressed_and_recorded_once()
    {
        var signal = new WidgetCaptureSignals(Live).Start();

        Assert.False(signal.SuppressDispatch("lighting.state"));
        Assert.True(signal.SuppressDispatch("lighting.setColor"));
        Assert.True(signal.SuppressDispatch("lighting.setColor"));
        Assert.True(signal.SuppressDispatch("displays.setBrightness"));
        Assert.True(signal.SuppressDispatch("some.unknown.action"));

        Assert.Equal(new[] { "lighting.setColor", "displays.setBrightness", "some.unknown.action" }, signal.AttemptedActions());
    }

    [Fact]
    public void Only_the_first_ready_report_counts()
    {
        var signal = new WidgetCaptureSignals(Live).Start();

        signal.MarkReady(WidgetReadyKind.MountError, "boom", new WidgetTileRect(1, 2, 3, 4));
        signal.MarkReady(WidgetReadyKind.Ready, null, null);

        Assert.Equal(WidgetReadyKind.MountError, signal.Ready);
        Assert.Equal("boom", signal.ReadyDetail);
        Assert.Equal(new WidgetTileRect(1, 2, 3, 4), signal.Tile);
    }

    [Fact]
    public void A_ready_report_marks_the_capture_and_carries_the_tile_rectangle()
    {
        var signals = new WidgetCaptureSignals(Live);
        var signal = signals.Start();

        var outcome = signals.Report(signal.CaptureId, "ready", null, 16.5, 16, 188.1, 188.1);

        Assert.Equal(WidgetReadyOutcome.Applied, outcome);
        Assert.Equal(WidgetReadyKind.Ready, signal.Ready);
        Assert.Equal(new WidgetTileRect(16.5, 16, 188.1, 188.1), signal.Tile);
    }

    [Theory]
    [InlineData("mount-error", WidgetReadyKind.MountError)]
    [InlineData("not-found", WidgetReadyKind.NotFound)]
    public void A_failure_report_carries_its_detail_and_no_tile_when_none_was_sent(string state, WidgetReadyKind kind)
    {
        var signals = new WidgetCaptureSignals(Live);
        var signal = signals.Start();

        signals.Report(signal.CaptureId, state, "x is not defined", null, null, null, null);

        Assert.Equal(kind, signal.Ready);
        Assert.Equal("x is not defined", signal.ReadyDetail);
        Assert.Null(signal.Tile);
    }

    [Fact]
    public void A_report_with_a_non_finite_rectangle_carries_no_tile()
    {
        var signals = new WidgetCaptureSignals(Live);
        var signal = signals.Start();

        signals.Report(signal.CaptureId, "ready", null, double.NaN, 0, 10, 10);

        Assert.Equal(WidgetReadyKind.Ready, signal.Ready);
        Assert.Null(signal.Tile);
    }

    [Fact]
    public void An_unknown_capture_or_state_changes_nothing()
    {
        var signals = new WidgetCaptureSignals(Live);
        var signal = signals.Start();

        Assert.Equal(WidgetReadyOutcome.UnknownCapture, signals.Report("nope", "ready", null, null, null, null, null));
        Assert.Equal(WidgetReadyOutcome.UnknownState, signals.Report(signal.CaptureId, "sure", null, null, null, null, null));
        Assert.Equal(WidgetReadyKind.None, signal.Ready);
    }

    [Fact]
    public void Errors_are_kept_per_capture_without_duplicates_and_capped()
    {
        var signal = new WidgetCaptureSignals(Live).Start();

        signal.AddError("worker-error", "x is not defined", 7);
        signal.AddError("worker-error", "x is not defined", 7);
        for (var i = 0; i < 10; i++)
        {
            signal.AddError("log-error", "e" + i, null);
        }

        var errors = signal.Errors();
        Assert.Equal(5, errors.Count);
        Assert.Equal(new WidgetCaptureError("worker-error", "x is not defined", 7), errors[0]);
    }

    [Fact]
    public void A_capture_is_found_by_its_id_until_it_ends()
    {
        var signals = new WidgetCaptureSignals(Live);
        var signal = signals.Start();

        Assert.True(signals.TryGet(signal.CaptureId, out var found));
        Assert.Same(signal, found);
        Assert.False(signals.TryGet("other", out _));
        Assert.False(signals.TryGet(null, out _));

        signals.End(signal);
        Assert.False(signals.TryGet(signal.CaptureId, out _));
    }

    [Fact]
    public void Capture_ids_are_url_safe_and_distinct()
    {
        var signals = new WidgetCaptureSignals(Live);
        var ids = Enumerable.Range(0, 50).Select(_ => signals.Start().CaptureId).ToList();

        Assert.Equal(50, ids.Distinct().Count());
        Assert.All(ids, id => Assert.Matches("^[A-Za-z0-9_-]{12}$", id));
    }

    [Fact]
    public void The_generated_limits_name_only_read_actions_as_live()
    {
        var live = Nexus.Service.Widgets.Wingman.WingmanWidgetLimits.Current.Render.LiveActions;

        Assert.Contains("lighting.state", live);
        Assert.DoesNotContain("lighting.setColor", live);
        Assert.DoesNotContain("lighting.setMode", live);
        Assert.DoesNotContain("media.transport", live);
        Assert.DoesNotContain("media.setVolume", live);
        Assert.DoesNotContain("displays.setBrightness", live);
        Assert.All(live, a => Assert.Contains(a, Nexus.Service.Widgets.Wingman.WingmanWidgetLimits.Current.DispatchAllowed));
    }
}
