using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Tests.Lighting.CustomEffects;
using Nexus.Service.Tests.Widgets.Wingman;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

public sealed class WingmanSessionTests : IDisposable
{
    private const string WidgetA = "local.wingman.cpu";
    private const string WidgetB = "local.wingman.clock";
    private const string EffectAId = "wmaurora1234";
    private const string EffectBId = "wmsweep5678";
    private const string EffectA = "effect-wmaurora1234";
    private const string EffectB = "effect-wmsweep5678";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-wingman-sessions-" + Guid.NewGuid().ToString("N"));
    private readonly WingmanStreamStore _main;
    private readonly WingmanSessionStore _sessions;
    private readonly HashSet<string> _existing = new() { WidgetA, WidgetB };

    public WingmanSessionTests()
    {
        _main = new WingmanStreamStore(Path.Combine(_dir, "stream.json"));
        _sessions = new WingmanSessionStore(Path.Combine(_dir, "sessions"), _main);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static WingmanAction Write(string tool, string id) => new()
    {
        Tool = tool,
        Ok = true,
        Summary = "{\"ok\":true,\"id\":\"" + id + "\",\"version\":\"1.0.0\"}",
        Args = JsonDocument.Parse("{}").RootElement.Clone(),
        Ts = DateTimeOffset.UnixEpoch,
    };

    private static WingmanAction WriteEffect(string id, string status = "created", string? note = null) => new()
    {
        Tool = "create_lighting_effect",
        Ok = true,
        Summary = note is null
            ? "{\"ok\":true,\"key\":\"custom:" + id + "\",\"name\":\"Aurora\",\"status\":\"" + status + "\",\"applied\":false}"
            : "{\"ok\":true,\"key\":\"custom:" + id + "\",\"name\":\"Aurora\",\"status\":\"" + status + "\",\"applied\":false,\"note\":\"" + note,
        Args = JsonDocument.Parse("{}").RootElement.Clone(),
        Ts = DateTimeOffset.UnixEpoch,
    };

    private static string Unstamped(string question) => question.StartsWith('[') ? question[(question.IndexOf("] ", StringComparison.Ordinal) + 2)..] : question;

    private static WingmanExchange Ex(string id, params WingmanAction[] actions)
    {
        var e = new WingmanExchange { Id = id, Ts = DateTimeOffset.UnixEpoch, Question = "q-" + id, Answer = "a-" + id, Provider = "p", Model = "m", Effort = "medium" };
        e.Actions.AddRange(actions);
        return e;
    }

    private (WingmanService Service, FakeProvider Provider) NewService(CustomEffectStore? effects = null)
    {
        var store = new TestableConfigStore(Path.Combine(_dir, "settings.json"));
        store.Update(s => s.AiIntegration.Enabled = true);
        var provider = new FakeProvider();
        var service = new WingmanService(
            new IWingmanProvider[] { provider }, store, new McpToolRegistry(Array.Empty<IMcpTool>(), store, new NullAudit()), _main, sessions: _sessions, effects: effects);
        return (service, provider);
    }

    [Fact]
    public async Task The_age_limit_drops_old_turns_for_the_main_stream_but_not_for_a_widget_session()
    {
        // Both stores hold a turn from the distant past.
        _main.Append(Ex("m"));
        _sessions.Get(WidgetA).Append(Ex("w"));
        var (service, provider) = NewService();

        await service.AskAsync("main ask", CancellationToken.None);
        Assert.Empty(provider.LastJob!.History);

        await service.AskAsync("widget ask", CancellationToken.None, sessionId: WidgetA);
        Assert.Equal(new[] { "q-w" }, provider.LastJob!.History.Select(h => Unstamped(h.Question)));
    }

    [Fact]
    public async Task History_from_one_widget_session_is_never_sent_for_another()
    {
        var (service, provider) = NewService();
        provider.Next = () => new WingmanJobResult { Answer = "answer for A" };
        await service.AskAsync("about A", CancellationToken.None, sessionId: WidgetA);
        provider.Next = () => new WingmanJobResult { Answer = "answer for B" };
        await service.AskAsync("about B", CancellationToken.None, sessionId: WidgetB);
        await service.AskAsync("about B again", CancellationToken.None, sessionId: WidgetB);

        Assert.Equal(new[] { "about B" }, provider.LastJob!.History.Select(h => Unstamped(h.Question)));
        await service.AskAsync("about A again", CancellationToken.None, sessionId: WidgetA);
        Assert.Equal(new[] { "about A" }, provider.LastJob!.History.Select(h => Unstamped(h.Question)));

        Assert.Empty(_main.Recent(10));
        Assert.Equal(2, _sessions.Get(WidgetA).Recent(10).Count);
    }

    [Fact]
    public async Task The_main_stream_history_never_includes_widget_sessions()
    {
        var (service, provider) = NewService();
        await service.AskAsync("widget talk", CancellationToken.None, sessionId: WidgetA);
        await service.AskAsync("main talk", CancellationToken.None);

        Assert.Empty(provider.LastJob!.History);
        Assert.Single(_main.Recent(10));
    }

    [Fact]
    public async Task A_session_key_that_is_not_a_widget_id_or_draft_is_refused()
    {
        var (service, provider) = NewService();

        var bogus = await service.AskAsync("hi", CancellationToken.None, sessionId: "../escape");

        Assert.Equal(WingmanAskKind.Invalid, bogus.Kind);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task A_draft_session_attaches_to_the_widget_its_create_widget_made()
    {
        var (service, provider) = NewService();
        provider.Next = () => new WingmanJobResult { Answer = "made it", Actions = { Write("create_widget", WidgetA) } };

        var outcome = await service.AskAsync("make a cpu widget", CancellationToken.None, sessionId: "draft-abc12345");

        Assert.Equal(WidgetA, outcome.SessionId);
        Assert.Single(_sessions.Get(WidgetA).Recent(10));
        Assert.Empty(_sessions.Get("draft-abc12345").Recent(10));
        // A client that never saw the answer still finds the conversation under its draft key.
        Assert.Equal(WidgetA, _sessions.ResolveKey("draft-abc12345"));
        Assert.Single(service.SessionStream("draft-abc12345")!.Recent(10));
        Assert.False(File.Exists(Path.Combine(_dir, "sessions", "draft-abc12345.json")));

        provider.Next = () => new WingmanJobResult { Answer = "tweaked" };
        await service.AskAsync("make it blue", CancellationToken.None, sessionId: WidgetA);
        Assert.Equal(new[] { "make a cpu widget" }, provider.LastJob!.History.Select(h => Unstamped(h.Question)));
    }

    [Fact]
    public async Task A_draft_stays_a_draft_until_a_widget_is_created_and_keeps_its_own_history()
    {
        var (service, provider) = NewService();
        provider.Next = () => new WingmanJobResult { Answer = "what size?" };
        var first = await service.AskAsync("make a widget", CancellationToken.None, sessionId: "draft-abc12345");
        var second = await service.AskAsync("small", CancellationToken.None, sessionId: "draft-abc12345");

        Assert.Equal("draft-abc12345", first.SessionId);
        Assert.Equal("draft-abc12345", second.SessionId);
        Assert.Equal(new[] { "make a widget" }, provider.LastJob!.History.Select(h => Unstamped(h.Question)));
    }

    [Fact]
    public async Task A_conversation_that_creates_several_widgets_attaches_to_the_first()
    {
        var (service, provider) = NewService();
        provider.Next = () => new WingmanJobResult { Answer = "two", Actions = { Write("create_widget", WidgetB), Write("create_widget", WidgetA) } };

        var outcome = await service.AskAsync("make two", CancellationToken.None, sessionId: "draft-abc12345");

        Assert.Equal(WidgetB, outcome.SessionId);
        Assert.Empty(_sessions.Get(WidgetA).Recent(10));
    }

    [Fact]
    public void Removing_a_widget_session_deletes_its_file()
    {
        _sessions.Get(WidgetA).Append(Ex("e1"));
        var file = Path.Combine(_dir, "sessions", WidgetA + ".json");
        Assert.True(File.Exists(file));

        _sessions.Remove(WidgetA);

        Assert.False(File.Exists(file));
        Assert.Empty(_sessions.Get(WidgetA).Recent(10));
    }

    [Fact]
    public void Deleting_a_widget_removes_its_session()
    {
        using var temp = new TempDir();
        var wingmanRoot = temp.Dir("apps-wingman");
        var registry = new AppRegistry(() => new List<AppInstallPaths.Root> { new(wingmanRoot, AppInstallPaths.Source.Wingman) });
        var config = new TestableConfigStore(Path.Combine(temp.Root, "settings.json"));
        var widgets = new WingmanWidgetStore(registry, new WingmanWidgetApprovals(config), new WingmanWidgetErrors(), new MultiplexHub(), null, () => wingmanRoot, sessions: _sessions);
        var created = widgets.Create(null, WingmanWidgetValidatorTests.Good());
        Assert.True(created.Ok);
        _sessions.Get(created.Id!).Append(Ex("e1"));

        Assert.True(widgets.Delete(created.Id!).Ok);

        Assert.Empty(_sessions.Get(created.Id!).Recent(10));
        Assert.False(File.Exists(Path.Combine(_dir, "sessions", created.Id + ".json")));
    }

    [Fact]
    public void An_append_that_raced_a_delete_does_not_bring_the_session_back()
    {
        var stale = _sessions.Get(WidgetA);
        stale.Append(Ex("e1"));

        _sessions.Remove(WidgetA);
        stale.Append(Ex("late"));

        Assert.False(File.Exists(Path.Combine(_dir, "sessions", WidgetA + ".json")));
        Assert.Empty(_sessions.Get(WidgetA).Recent(10));
    }

    [Fact]
    public void A_draft_cannot_attach_to_a_widget_that_was_just_removed_and_the_alias_goes_with_it()
    {
        var made = Ex("made", Write("create_widget", WidgetA));
        _sessions.Get("draft-abc12345").Append(made);
        _sessions.Remove(WidgetA);

        Assert.Null(_sessions.AttachDraft("draft-abc12345", made, _ => true));
        Assert.False(File.Exists(Path.Combine(_dir, "sessions", WidgetA + ".json")));

        // Reset (a widget created under the id again) makes the session writable and empty.
        _sessions.Reset(WidgetA);
        Assert.Equal(WidgetA, _sessions.AttachDraft("draft-abc12345", made, _ => true));
        Assert.Equal(WidgetA, _sessions.ResolveKey("draft-abc12345"));

        _sessions.Remove(WidgetA);
        Assert.Equal("draft-abc12345", _sessions.ResolveKey("draft-abc12345"));
    }

    [Fact]
    public void A_widget_created_under_a_reused_id_starts_with_an_empty_session()
    {
        using var temp = new TempDir();
        var wingmanRoot = temp.Dir("apps-wingman");
        var registry = new AppRegistry(() => new List<AppInstallPaths.Root> { new(wingmanRoot, AppInstallPaths.Source.Wingman) });
        var config = new TestableConfigStore(Path.Combine(temp.Root, "settings.json"));
        var widgets = new WingmanWidgetStore(registry, new WingmanWidgetApprovals(config), new WingmanWidgetErrors(), new MultiplexHub(), null, () => wingmanRoot, sessions: _sessions);
        var id = WingmanWidgetIds.MakeId(WingmanWidgetIds.Slugify(WingmanWidgetValidatorTests.Good().Name)!);
        _sessions.Get(id).Append(Ex("old"));

        Assert.True(widgets.Create(null, WingmanWidgetValidatorTests.Good()).Ok);

        Assert.Empty(_sessions.Get(id).Recent(10));
    }

    [Fact]
    public async Task A_widget_session_ask_names_its_widget_to_the_provider()
    {
        var (service, provider) = NewService();

        await service.AskAsync("make it bigger", CancellationToken.None, sessionId: WidgetA);
        Assert.Contains(WidgetA, provider.LastJob!.Snapshot);

        await service.AskAsync("make a widget", CancellationToken.None, sessionId: "draft-abc12345");
        Assert.DoesNotContain("This chat is about", provider.LastJob!.Snapshot ?? "");
    }

    [Fact]
    public void Merging_a_draft_into_a_session_keeps_time_order()
    {
        var older = Ex("old");
        older.Ts = DateTimeOffset.UnixEpoch;
        var newer = Ex("new");
        newer.Ts = DateTimeOffset.UnixEpoch.AddHours(1);
        var draftKey = "draft-abc12345";
        _sessions.Get(WidgetA).Append(newer);
        _sessions.Get(draftKey).Append(older);
        var made = Ex("made", Write("create_widget", WidgetA));
        made.Ts = DateTimeOffset.UnixEpoch.AddHours(2);
        _sessions.Get(draftKey).Append(made);

        Assert.Equal(WidgetA, _sessions.AttachDraft(draftKey, made, _existing.Contains));

        Assert.Equal(new[] { "old", "new", "made" }, _sessions.Get(WidgetA).Recent(10).Select(e => e.Id));
    }

    [Fact]
    public void Migration_assigns_each_exchange_by_the_widget_its_tool_calls_wrote_and_is_idempotent()
    {
        _main.Append(Ex("e1", Write("create_widget", WidgetA)));
        _main.Append(Ex("e2"));
        _main.Append(Ex("e3", Write("update_widget", WidgetA)));
        _main.Append(Ex("e4", Write("create_widget", WidgetB)));
        _main.Append(Ex("e5", Write("update_widget", "local.wingman.deleted")));
        var before = File.ReadAllBytes(Path.Combine(_dir, "stream.json"));

        _sessions.EnsureMigrated(_existing.Contains);

        Assert.Equal(new[] { "e1", "e3" }, _sessions.Get(WidgetA).Recent(10).Select(e => e.Id));
        Assert.Equal(new[] { "e4" }, _sessions.Get(WidgetB).Recent(10).Select(e => e.Id));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_dir, "stream.json")));
        Assert.False(File.Exists(Path.Combine(_dir, "sessions", "local.wingman.deleted.json")));

        // A second process start, and a run that lost its marker, both leave the sessions as they are.
        var again = new WingmanSessionStore(Path.Combine(_dir, "sessions"), _main);
        again.EnsureMigrated(_existing.Contains);
        File.Delete(Path.Combine(_dir, "sessions", ".migrated"));
        new WingmanSessionStore(Path.Combine(_dir, "sessions"), _main).EnsureMigrated(_existing.Contains);

        Assert.Equal(new[] { "e1", "e3" }, new WingmanSessionStore(Path.Combine(_dir, "sessions"), _main).Get(WidgetA).Recent(10).Select(e => e.Id));
        Assert.Equal(5, _main.Recent(10).Count);
    }

    [Fact]
    public async Task An_effect_draft_attaches_to_its_saved_effect_and_keeps_creation_context_across_reloads()
    {
        var effects = new CustomEffectStore(Path.Combine(_dir, "effects"));
        var (service, provider) = NewService(effects);
        const string draftKey = "draft-effect-abc12345";

        provider.Next = () => new WingmanJobResult { Answer = "What colors do you want?" };
        var clarify = await service.AskAsync("make northern lights", CancellationToken.None, sessionId: draftKey);
        Assert.Equal(draftKey, clarify.SessionId);

        provider.Next = () =>
        {
            effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
            return new WingmanJobResult { Answer = "Saved Aurora.", Actions = { WriteEffect(EffectAId) } };
        };
        var created = await service.AskAsync("teal and violet", CancellationToken.None, sessionId: draftKey);

        Assert.Equal(EffectA, created.SessionId);
        Assert.Equal(EffectA, _sessions.ResolveKey(draftKey));
        Assert.False(File.Exists(Path.Combine(_dir, "sessions", draftKey + ".json")));
        Assert.True(File.Exists(Path.Combine(_dir, "sessions", EffectA + ".json")));
        Assert.Equal(new[] { "make northern lights", "teal and violet" }, _sessions.Get(EffectA).Recent(10).Select(e => e.Question));
        Assert.Equal(2, service.SessionStream(draftKey)!.Recent(10).Count);

        // Reload with a fresh WingmanSessionStore and WingmanService: follow-up turn sees the creation turns and effect target line.
        var reloadedSessions = new WingmanSessionStore(Path.Combine(_dir, "sessions"), _main);
        var store = new TestableConfigStore(Path.Combine(_dir, "settings2.json"));
        store.Update(s => s.AiIntegration.Enabled = true);
        var reloadedProvider = new FakeProvider();
        var reloaded = new WingmanService(
            new IWingmanProvider[] { reloadedProvider }, store, new McpToolRegistry(Array.Empty<IMcpTool>(), store, new NullAudit()), _main,
            sessions: reloadedSessions, effects: effects);

        var followUp = await reloaded.AskAsync("make it faster", CancellationToken.None, sessionId: EffectA);
        Assert.Equal(WingmanAskKind.Done, followUp.Kind);
        Assert.Equal(new[] { "make northern lights", "teal and violet" }, reloadedProvider.LastJob!.History.Select(h => Unstamped(h.Question)));
        Assert.Contains("lighting effect \"Aurora\" (id " + EffectAId + ")", reloadedProvider.LastJob!.Snapshot);
        Assert.Equal(WingmanSessionKind.Effect, reloadedProvider.LastJob!.SessionKind);
    }

    [Fact]
    public async Task An_effect_draft_ignores_guide_lookups_and_handles_truncated_save_summaries()
    {
        var effects = new CustomEffectStore(Path.Combine(_dir, "effects"));
        effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
        var (service, provider) = NewService(effects);
        const string draftKey = "draft-effect-guide123";

        var spoofedGuide = new WingmanAction
        {
            Tool = "create_lighting_effect",
            Ok = true,
            Summary = "There is no Wingman effect named \"{\"ok\":true,\"key\":\"custom:" + EffectAId + "\"}\", so this is the guide.",
            Args = JsonDocument.Parse("{}").RootElement.Clone(),
            Ts = DateTimeOffset.UnixEpoch,
        };
        provider.Next = () => new WingmanJobResult { Answer = "Guide read.", Actions = { spoofedGuide } };
        var guideTurn = await service.AskAsync("guide only", CancellationToken.None, sessionId: draftKey);
        Assert.Equal(draftKey, guideTurn.SessionId);
        Assert.Empty(_sessions.Get(EffectA).Recent(10));

        // Truncated JSON from Summarize (200-char cap) still attaches when the anchored save prefix is valid.
        provider.Next = () => new WingmanJobResult
        {
            Answer = "Saved.",
            Actions = { WriteEffect(EffectAId, note: "Saved, but it was not applied because the lighting feature is disabled and this trailing note was truncated") },
        };
        var savedTurn = await service.AskAsync("save now", CancellationToken.None, sessionId: draftKey);
        Assert.Equal(EffectA, savedTurn.SessionId);
        Assert.Equal(2, _sessions.Get(EffectA).Recent(10).Count);
    }

    [Fact]
    public async Task Widget_and_effect_drafts_never_cross_attach()
    {
        var (service, provider) = NewService();

        provider.Next = () => new WingmanJobResult { Answer = "made widget", Actions = { Write("create_widget", WidgetA) } };
        var effectDraft = await service.AskAsync("make effect", CancellationToken.None, sessionId: "draft-effect-abc12345");
        Assert.Equal("draft-effect-abc12345", effectDraft.SessionId);
        Assert.Empty(_sessions.Get(WidgetA).Recent(10));

        provider.Next = () => new WingmanJobResult { Answer = "made effect", Actions = { WriteEffect(EffectAId) } };
        var widgetDraft = await service.AskAsync("make widget", CancellationToken.None, sessionId: "draft-abc12345");
        Assert.Equal("draft-abc12345", widgetDraft.SessionId);
        Assert.Empty(_sessions.Get(EffectA).Recent(10));
    }

    [Fact]
    public void Prune_drops_expired_drafts_but_never_deletes_live_effect_or_widget_sessions()
    {
        var sessionsDir = Path.Combine(_dir, "sessions");
        _sessions.Get("draft-old12345").Append(Ex("wd"));
        _sessions.Get("draft-effect-old12345").Append(Ex("ed"));
        _sessions.Get(EffectA).Append(Ex("fx"));
        _sessions.Get(WidgetA).Append(Ex("w"));

        var oldTime = DateTime.UtcNow.AddDays(-30);
        foreach (var name in new[] { "draft-old12345", "draft-effect-old12345", EffectA, WidgetA })
        {
            File.SetLastWriteTimeUtc(Path.Combine(sessionsDir, name + ".json"), oldTime);
        }

        var fresh = new WingmanSessionStore(sessionsDir, _main);
        fresh.EnsureMigrated(_existing.Contains);

        Assert.False(File.Exists(Path.Combine(sessionsDir, "draft-old12345.json")));
        Assert.False(File.Exists(Path.Combine(sessionsDir, "draft-effect-old12345.json")));
        Assert.True(File.Exists(Path.Combine(sessionsDir, EffectA + ".json")));
        Assert.True(File.Exists(Path.Combine(sessionsDir, WidgetA + ".json")));
        Assert.Equal(new[] { "fx" }, fresh.Get(EffectA).Recent(10).Select(e => e.Id));
        Assert.Equal(new[] { "w" }, fresh.Get(WidgetA).Recent(10).Select(e => e.Id));
    }

    [Fact]
    public async Task Missing_effect_sessions_are_refused_and_deleted_effects_never_leak_history_on_recreation()
    {
        var effects = new CustomEffectStore(Path.Combine(_dir, "effects"));
        effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
        var (service, provider) = NewService(effects);

        Assert.Equal(WingmanAskKind.Invalid, (await service.AskAsync("hi", CancellationToken.None, sessionId: EffectB)).Kind);
        Assert.Null(service.SessionStream(EffectB));

        await service.AskAsync("first aurora turn", CancellationToken.None, sessionId: EffectA);
        Assert.Single(_sessions.Get(EffectA).Recent(10));

        // Delete effect and its session.
        effects.Delete(EffectAId);
        _sessions.Remove(EffectA);
        Assert.False(File.Exists(Path.Combine(_dir, "sessions", EffectA + ".json")));
        Assert.Equal(WingmanAskKind.Invalid, (await service.AskAsync("after delete", CancellationToken.None, sessionId: EffectA)).Kind);

        // Recreate under the same id and reset the session: a fresh draft attaches cleanly with zero old history.
        effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
        _sessions.Reset(EffectA);
        provider.Next = () => new WingmanJobResult { Answer = "new aurora", Actions = { WriteEffect(EffectAId) } };
        var recreated = await service.AskAsync("brand new aurora", CancellationToken.None, sessionId: "draft-effect-fresh123");
        Assert.Equal(EffectA, recreated.SessionId);
        Assert.Equal(new[] { "brand new aurora" }, _sessions.Get(EffectA).Recent(10).Select(e => e.Question));
    }

    [Fact]
    public async Task Effect_session_context_follows_renames()
    {
        var effects = new CustomEffectStore(Path.Combine(_dir, "effects"));
        effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
        var (service, provider) = NewService(effects);

        effects.Rename(EffectAId, "Northern Lights");
        await service.AskAsync("make it slower", CancellationToken.None, sessionId: EffectA);

        Assert.Contains("lighting effect \"Northern Lights\" (id " + EffectAId + ")", provider.LastJob!.Snapshot);
    }

    [Fact]
    public async Task A_racing_ask_on_the_same_draft_key_resolves_after_busy_and_appends_to_the_attached_effect_session()
    {
        var effects = new CustomEffectStore(Path.Combine(_dir, "effects"));
        var (service, provider) = NewService(effects);
        const string draftKey = "draft-effect-race1234";

        var ask1Running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAsk1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ask2InAvailability = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAsk2Availability = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var availabilityCalls = 0;

        provider.OnUnavailable = async () =>
        {
            if (Interlocked.Increment(ref availabilityCalls) == 2)
            {
                ask2InAvailability.TrySetResult();
                await releaseAsk2Availability.Task;
            }
            return null;
        };
        provider.NextAsync = async job =>
        {
            if (job.Question == "create aurora")
            {
                ask1Running.TrySetResult();
                await releaseAsk1.Task;
                effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
                return new WingmanJobResult { Answer = "Created Aurora.", Actions = { WriteEffect(EffectAId) } };
            }
            return new WingmanJobResult { Answer = "Tweaked Aurora." };
        };

        var ask1Task = service.AskAsync("create aurora", CancellationToken.None, sessionId: draftKey);
        await ask1Running.Task;

        // Request 2 enters AskAsync with the same draft key while Request 1 is still running and pauses in UnavailableReasonAsync.
        var ask2Task = service.AskAsync("make it brighter", CancellationToken.None, sessionId: draftKey);
        await ask2InAvailability.Task;

        // Request 1 finishes, attaches draftKey -> EffectA, closes the draft store, and releases _busy.
        releaseAsk1.TrySetResult();
        var ask1 = await ask1Task;
        Assert.Equal(EffectA, ask1.SessionId);

        // Request 2 resumes, acquires _busy, resolves draftKey -> EffectA, and persists into the live EffectA store.
        releaseAsk2Availability.TrySetResult();
        var ask2 = await ask2Task;
        Assert.Equal(WingmanAskKind.Done, ask2.Kind);
        Assert.Equal(EffectA, ask2.SessionId);
        Assert.Equal(new[] { "create aurora" }, provider.LastJob!.History.Select(h => Unstamped(h.Question)));
        Assert.Contains("lighting effect \"Aurora\" (id " + EffectAId + ")", provider.LastJob!.Snapshot);
        // Reload from disk to verify neither exchange was dropped into a closed draft store.
        var reloaded = new WingmanSessionStore(Path.Combine(_dir, "sessions"), _main);
        Assert.Equal(new[] { "create aurora", "make it brighter" }, reloaded.Get(EffectA).Recent(10).Select(e => e.Question));
    }

    [Fact]
    public async Task An_ask_whose_target_effect_is_deleted_during_the_availability_check_is_refused_before_running()
    {
        var effects = new CustomEffectStore(Path.Combine(_dir, "effects"));
        effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
        var (service, provider) = NewService(effects);

        var inAvailability = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAvailability = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.OnUnavailable = async () =>
        {
            inAvailability.TrySetResult();
            await releaseAvailability.Task;
            return null;
        };

        var askTask = service.AskAsync("make it faster", CancellationToken.None, sessionId: EffectA);
        await inAvailability.Task;

        effects.Delete(EffectAId);
        _sessions.Remove(EffectA);
        releaseAvailability.TrySetResult();

        var outcome = await askTask;
        Assert.Equal(WingmanAskKind.Invalid, outcome.Kind);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task A_draft_turn_that_replaces_one_effect_and_creates_another_attaches_to_the_newly_created_one()
    {
        var effects = new CustomEffectStore(Path.Combine(_dir, "effects"));
        effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
        var (service, provider) = NewService(effects);

        provider.Next = () =>
        {
            effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
            effects.Put(EffectBId, "Sweep", "{}", CustomFrags.Frag());
            return new WingmanJobResult
            {
                Answer = "Updated Aurora and created Sweep.",
                Actions = { WriteEffect(EffectAId, status: "replaced"), WriteEffect(EffectBId, status: "created") },
            };
        };

        var outcome = await service.AskAsync("make sweep", CancellationToken.None, sessionId: "draft-effect-multi123");

        Assert.Equal(EffectB, outcome.SessionId);
        Assert.Single(_sessions.Get(EffectB).Recent(10));
        Assert.Empty(_sessions.Get(EffectA).Recent(10));
    }

    [Fact]
    public async Task A_draft_turn_that_creates_two_effects_attaches_to_the_first_created_effect()
    {
        var effects = new CustomEffectStore(Path.Combine(_dir, "effects"));
        var (service, provider) = NewService(effects);

        provider.Next = () =>
        {
            effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
            effects.Put(EffectBId, "Aurora Pulse", "{}", CustomFrags.Frag());
            return new WingmanJobResult
            {
                Answer = "Created both.",
                Actions = { WriteEffect(EffectAId, status: "created"), WriteEffect(EffectBId, status: "created") },
            };
        };

        var outcome = await service.AskAsync("make two auroras", CancellationToken.None, sessionId: "draft-effect-twofx123");

        Assert.Equal(EffectA, outcome.SessionId);
        Assert.Single(_sessions.Get(EffectA).Recent(10));
        Assert.Empty(_sessions.Get(EffectB).Recent(10));
    }

    [Fact]
    public async Task A_mid_turn_delete_skips_persisting_and_returns_null_session_id()
    {
        var effects = new CustomEffectStore(Path.Combine(_dir, "effects"));
        effects.Put(EffectAId, "Aurora", "{}", CustomFrags.Frag());
        var (service, provider) = NewService(effects);

        provider.Next = () =>
        {
            effects.Delete(EffectAId);
            _sessions.Remove(EffectA);
            return new WingmanJobResult { Answer = "Done." };
        };

        var outcome = await service.AskAsync("make it faster", CancellationToken.None, sessionId: EffectA);

        Assert.Equal(WingmanAskKind.Done, outcome.Kind);
        Assert.Null(outcome.SessionId);
        Assert.Empty(_sessions.Get(EffectA).Recent(10));
        Assert.False(File.Exists(Path.Combine(_dir, "sessions", EffectA + ".json")));
    }

    private sealed class NullAudit : IMcpAuditSink
    {
        public void Record(McpAuditEntry entry)
        {
        }
    }

    private sealed class FakeProvider : IWingmanProvider
    {
        public string Id => "ollama";
        public string Label => "Ollama";
        public bool IsAvailable => true;
        public string DefaultModel => "m";
        public IReadOnlyList<WingmanModelDto> Models { get; } = new[] { new WingmanModelDto { Id = "m", Label = "m" } };
        public Func<WingmanJobResult> Next { get; set; } = () => new WingmanJobResult { Answer = "ok" };
        public Func<WingmanJob, Task<WingmanJobResult>>? NextAsync { get; set; }
        public Func<Task<string?>>? OnUnavailable { get; set; }
        public WingmanJob? LastJob { get; private set; }
        public int Calls { get; private set; }

        public Task<string?> UnavailableReasonAsync(string model, CancellationToken ct) =>
            OnUnavailable is not null ? OnUnavailable() : Task.FromResult<string?>(null);

        public Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct)
        {
            Calls++;
            LastJob = job;
            return NextAsync is not null ? NextAsync(job) : Task.FromResult(Next());
        }
    }
}
