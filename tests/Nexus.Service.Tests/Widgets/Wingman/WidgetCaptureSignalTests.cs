using System.Text.Json;
using Nexus.Service.Panel.Streams;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

public sealed class WidgetCaptureSignalTests
{
    private static readonly IReadOnlySet<string> Live = new HashSet<string> { "lighting.state", "cooling.state" };
    private static readonly IReadOnlyDictionary<string, JsonElement> StandIns = new Dictionary<string, JsonElement>
    {
        ["media.nowPlaying"] = JsonDocument.Parse("{\"song\":{\"title\":\"Sample Song\"}}").RootElement.Clone(),
    };

    private static WidgetCaptureSignals NewSignals() => new(Live, StandIns);

    [Fact]
    public void A_registered_capture_runs_only_live_reads_and_records_what_it_withheld()
    {
        var signals = NewSignals();
        var signal = signals.Start();

        Assert.Equal(WidgetDispatchGate.Run, signals.Gate(signal.CaptureId, "lighting.state", out _));
        Assert.Equal(WidgetDispatchGate.Preview, signals.Gate(signal.CaptureId, "lighting.setColor", out _));
        Assert.Equal(WidgetDispatchGate.Preview, signals.Gate(signal.CaptureId, "lighting.setColor", out _));
        Assert.Equal(WidgetDispatchGate.Preview, signals.Gate(signal.CaptureId, "displays.setBrightness", out _));
        Assert.Equal(WidgetDispatchGate.Preview, signals.Gate(signal.CaptureId, "some.unknown.action", out _));

        Assert.Equal(new[] { "lighting.setColor", "displays.setBrightness", "some.unknown.action" }, signal.AttemptedActions());
    }

    [Fact]
    public void A_tag_that_is_no_longer_registered_still_only_runs_live_reads()
    {
        var signals = NewSignals();
        var signal = signals.Start();
        signals.End(signal);

        Assert.Equal(WidgetDispatchGate.Preview, signals.Gate(signal.CaptureId, "lighting.setColor", out _));
        Assert.Equal(WidgetDispatchGate.Preview, signals.Gate("never-registered", "media.transport", out _));
        Assert.Equal(WidgetDispatchGate.Preview, signals.Gate("never-registered", "some.unknown.action", out _));
        Assert.Equal(WidgetDispatchGate.Run, signals.Gate("never-registered", "cooling.state", out _));
    }

    [Fact]
    public void A_personal_data_read_gets_its_stand_in_registered_or_not_and_is_recorded()
    {
        var signals = NewSignals();
        var signal = signals.Start();

        Assert.Equal(WidgetDispatchGate.StandIn, signals.Gate(signal.CaptureId, "media.nowPlaying", out var standIn));
        Assert.Equal("Sample Song", standIn.GetProperty("song").GetProperty("title").GetString());
        Assert.Equal(WidgetDispatchGate.StandIn, signals.Gate("gone", "media.nowPlaying", out _));

        Assert.Equal(new[] { "media.nowPlaying" }, signal.StandInActions());
        Assert.Empty(signal.AttemptedActions());
    }

    [Fact]
    public void Only_the_first_ready_report_counts()
    {
        var signal = NewSignals().Start();

        signal.MarkReady(WidgetReadyKind.MountError, "boom", new WidgetTileRect(1, 2, 3, 4));
        signal.MarkReady(WidgetReadyKind.Ready, null, null);

        Assert.Equal(WidgetReadyKind.MountError, signal.Ready);
        Assert.Equal("boom", signal.ReadyDetail);
        Assert.Equal(new WidgetTileRect(1, 2, 3, 4), signal.Tile);
    }

    [Fact]
    public void A_ready_report_marks_the_capture_and_carries_the_tile_rectangle()
    {
        var signals = NewSignals();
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
        var signals = NewSignals();
        var signal = signals.Start();

        signals.Report(signal.CaptureId, state, "x is not defined", null, null, null, null);

        Assert.Equal(kind, signal.Ready);
        Assert.Equal("x is not defined", signal.ReadyDetail);
        Assert.Null(signal.Tile);
    }

    [Fact]
    public void A_report_with_a_non_finite_rectangle_carries_no_tile()
    {
        var signals = NewSignals();
        var signal = signals.Start();

        signals.Report(signal.CaptureId, "ready", null, double.NaN, 0, 10, 10);

        Assert.Equal(WidgetReadyKind.Ready, signal.Ready);
        Assert.Null(signal.Tile);
    }

    [Fact]
    public void An_unknown_capture_or_state_changes_nothing()
    {
        var signals = NewSignals();
        var signal = signals.Start();

        Assert.Equal(WidgetReadyOutcome.UnknownCapture, signals.Report("nope", "ready", null, null, null, null, null));
        Assert.Equal(WidgetReadyOutcome.UnknownState, signals.Report(signal.CaptureId, "sure", null, null, null, null, null));
        Assert.Equal(WidgetReadyKind.None, signal.Ready);
    }

    [Fact]
    public void Errors_are_kept_per_capture_without_duplicates_and_capped()
    {
        var signal = NewSignals().Start();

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
    public void Contract_findings_have_their_own_bounded_list_and_never_crowd_out_a_runtime_error()
    {
        var signal = NewSignals().Start();

        for (var i = 0; i < 20; i++)
        {
            signal.AddError("contract-issue", "issue " + i, null);
        }
        signal.AddError("contract-issue", "issue 0", null);
        signal.AddError("worker-error", "x is not defined", 7);
        for (var i = 0; i < 4; i++)
        {
            signal.AddError("log-error", "e" + i, null);
        }

        Assert.Equal(12, signal.ContractIssues().Count);
        Assert.Equal(8, signal.DroppedContractIssues);
        Assert.All(signal.ContractIssues(), e => Assert.Equal("contract-issue", e.Kind));
        // The runtime list is untouched by the contract run: all five slots are still its own.
        Assert.Equal(5, signal.Errors().Count);
        Assert.DoesNotContain(signal.Errors(), e => e.Kind == "contract-issue");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_issue_reported_with_and_without_its_line_is_kept_once_with_the_line(bool lineFirst)
    {
        var signal = NewSignals().Start();
        const string withLine = "Stack basis expects a string, got 0 (line 13) [bad-type]. Fix: write it as a string";
        const string without = "Stack basis expects a string, got 0 [bad-type]. Fix: write it as a string";

        signal.AddError("contract-issue", lineFirst ? withLine : without, null);
        signal.AddError("contract-issue", lineFirst ? without : withLine, null);

        var kept = Assert.Single(signal.ContractIssues());
        Assert.Equal(withLine, kept.Message);
        Assert.Equal(0, signal.DroppedContractIssues);
    }

    [Fact]
    public void A_note_that_a_check_did_not_run_is_kept_however_many_findings_came_first()
    {
        var signal = NewSignals().Start();

        for (var i = 0; i < 20; i++)
        {
            signal.AddError("contract-issue", "issue " + i, null);
        }
        signal.AddError("contract-issue", WidgetCaptureSignal.UnavailablePrefix + ": timed out after 5 s", null);

        Assert.Equal(13, signal.ContractIssues().Count);
        Assert.Contains(signal.ContractIssues(), e => e.Message.StartsWith(WidgetCaptureSignal.UnavailablePrefix));
        Assert.Equal(8, signal.DroppedContractIssues);
    }

    [Fact]
    public void The_count_of_dropped_findings_adds_what_the_page_withheld_and_a_report_cannot_inflate_it()
    {
        var signals = NewSignals();
        var signal = signals.Start();
        for (var i = 0; i < 14; i++)
        {
            signal.AddError("contract-issue", "issue " + i, null);
        }

        signals.Report(signal.CaptureId, "ready", null, null, null, null, null, 5);
        Assert.Equal(2 + 5, signal.DroppedContractIssues);

        signal.NotePageDropped(int.MaxValue);
        Assert.Equal(2 + 1000, signal.DroppedContractIssues);
        signal.NotePageDropped(-3);
        Assert.Equal(2, signal.DroppedContractIssues);
    }

    [Fact]
    public void A_capture_is_found_by_its_id_until_it_ends()
    {
        var signals = NewSignals();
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
        var signals = NewSignals();
        var ids = Enumerable.Range(0, 50).Select(_ => signals.Start().CaptureId).ToList();

        Assert.Equal(50, ids.Distinct().Count());
        Assert.All(ids, id => Assert.Matches("^[A-Za-z0-9_-]{12}$", id));
    }

    [Fact]
    public async Task A_ready_report_is_never_seen_half_written()
    {
        var signal = NewSignals().Start();
        using var stop = new CancellationTokenSource();
        var torn = 0;
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var snapshot = signal.Snapshot();
                if (snapshot.Kind != WidgetReadyKind.None && snapshot.AtTimestamp == 0) Interlocked.Increment(ref torn);
            }
        });

        signal.MarkReady(WidgetReadyKind.Ready, "d", new WidgetTileRect(1, 2, 3, 4));
        await Task.Delay(50);
        stop.Cancel();
        await reader;

        Assert.Equal(0, torn);
        Assert.NotEqual(0, signal.Snapshot().AtTimestamp);
    }

    [Fact]
    public void The_generated_limits_keep_personal_data_reads_out_of_the_live_list_and_stand_in_for_them()
    {
        var render = Nexus.Service.Widgets.Wingman.WingmanWidgetLimits.Current.Render;

        Assert.Equal(new[] { "audio.devices", "audio.mixer", "cooling.presets", "focus.state", "fps.current", "fps.sessions", "homeAssistant.entities", "lighting.devices", "media.nowPlaying", "obs.status", "panel.pages", "profiles.list", "screentime.today", "streamdeck.pages", "system.shortcuts", "system.specs" }, render.StandIns.Keys.OrderBy(k => k));
        Assert.All(render.StandIns.Keys, k => Assert.DoesNotContain(k, render.LiveActions));
        Assert.Equal("SAMPLE-0000", render.StandIns["system.specs"].GetProperty("serial").GetString());
        Assert.StartsWith("XXXXX", render.StandIns["system.specs"].GetProperty("windowsProductKey").GetString());
    }

    [Fact]
    public void The_generated_limits_name_only_read_actions_as_live()
    {
        var live = Nexus.Service.Widgets.Wingman.WingmanWidgetLimits.Current.Render.LiveActions;

        Assert.Contains("lighting.state", live);
        Assert.DoesNotContain("system.specs", live);
        Assert.DoesNotContain("lighting.setColor", live);
        Assert.DoesNotContain("lighting.setMode", live);
        Assert.DoesNotContain("media.transport", live);
        Assert.DoesNotContain("media.setVolume", live);
        Assert.DoesNotContain("displays.setBrightness", live);
        // Nothing that acts on the user's PC is ever live in a render.
        foreach (var action in new[] { "system.power", "system.launchShortcut", "system.launch", "system.sendKeys", "system.sendText", "system.shortcuts", "notify.show" })
        {
            Assert.DoesNotContain(action, live);
            Assert.Contains(action, Nexus.Service.Widgets.Wingman.WingmanWidgetLimits.Current.DispatchAllowed);
        }
        Assert.All(live, a => Assert.Contains(a, Nexus.Service.Widgets.Wingman.WingmanWidgetLimits.Current.DispatchAllowed));
    }
}

public sealed class WingmanErrorIntakeTests
{
    private static readonly IReadOnlySet<string> Live = new HashSet<string>();
    private static readonly IReadOnlyDictionary<string, System.Text.Json.JsonElement> None = new Dictionary<string, System.Text.Json.JsonElement>();

    private static Nexus.Service.Models.Widgets.WingmanWidgetErrorReport Report(string? captureId) =>
        new() { Kind = "worker-error", Message = "x is not defined", Line = 7, CaptureId = captureId };

    [Fact]
    public void An_untagged_report_goes_to_the_users_error_history()
    {
        var errors = new Nexus.Service.Widgets.Wingman.WingmanWidgetErrors();

        var outcome = Nexus.Service.Routes.WingmanWidgetRoutes.TakeReport("local.wingman.a", Report(null), errors, new WidgetCaptureSignals(Live, None));

        Assert.Equal(Nexus.Service.Routes.WingmanWidgetRoutes.ErrorIntake.Stored, outcome);
        Assert.Single(errors.Get("local.wingman.a"));
    }

    [Fact]
    public void A_tagged_report_stays_in_its_capture_and_never_reaches_the_history()
    {
        var errors = new Nexus.Service.Widgets.Wingman.WingmanWidgetErrors();
        var signals = new WidgetCaptureSignals(Live, None);
        var capture = signals.Start();

        var outcome = Nexus.Service.Routes.WingmanWidgetRoutes.TakeReport("local.wingman.a", Report(capture.CaptureId), errors, signals);

        Assert.Equal(Nexus.Service.Routes.WingmanWidgetRoutes.ErrorIntake.Captured, outcome);
        Assert.Empty(errors.Get("local.wingman.a"));
        Assert.Equal(new WidgetCaptureError("worker-error", "x is not defined", 7), capture.Errors().Single());
    }

    [Fact]
    public void A_tagged_report_for_a_capture_that_ended_is_dropped_not_stored()
    {
        var errors = new Nexus.Service.Widgets.Wingman.WingmanWidgetErrors();

        var outcome = Nexus.Service.Routes.WingmanWidgetRoutes.TakeReport("local.wingman.a", Report("ended"), errors, new WidgetCaptureSignals(Live, None));

        Assert.Equal(Nexus.Service.Routes.WingmanWidgetRoutes.ErrorIntake.Captured, outcome);
        Assert.Empty(errors.Get("local.wingman.a"));
    }

    [Fact]
    public void A_tagged_report_with_an_unknown_kind_or_no_message_is_invalid()
    {
        var errors = new Nexus.Service.Widgets.Wingman.WingmanWidgetErrors();
        var signals = new WidgetCaptureSignals(Live, None);

        var badKind = Report("c");
        badKind.Kind = "nope";
        var empty = Report("c");
        empty.Message = " ";

        Assert.Equal(Nexus.Service.Routes.WingmanWidgetRoutes.ErrorIntake.Invalid, Nexus.Service.Routes.WingmanWidgetRoutes.TakeReport("a", badKind, errors, signals));
        Assert.Equal(Nexus.Service.Routes.WingmanWidgetRoutes.ErrorIntake.Invalid, Nexus.Service.Routes.WingmanWidgetRoutes.TakeReport("a", empty, errors, signals));
    }
}
