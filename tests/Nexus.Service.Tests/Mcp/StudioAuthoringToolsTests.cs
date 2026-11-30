using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using Nexus.Service.Tests.Lighting.CustomEffects;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>
/// Studio authoring tools against a real CustomEffectStore and broker, with a fake dashboard
/// answering on the studio/compile topic. The GL compile is a stub, so the real compiler
/// (web build) and GL layers are not exercised here.
/// </summary>
public sealed class StudioAuthoringToolsTests : IDisposable
{
    private const string Wheel = "{\"blocks\":[{\"type\":\"plasma\"},{\"type\":\"wheelcolor\"}],\"hue\":0.6,\"colorize\":0.4,\"speed\":30}";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-studio-author-" + Guid.NewGuid().ToString("N"));
    private readonly MultiplexHub _hub = new();
    private readonly CustomEffectStore _store;
    private readonly McpTestHarness.StubLightingProvider _lighting = new();
    private readonly List<IDisposable> _subs = new();
    private string? _glError;

    public StudioAuthoringToolsTests()
    {
        _store = new CustomEffectStore(_dir);
    }

    public void Dispose()
    {
        foreach (var s in _subs)
        {
            s.Dispose();
        }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private StudioCompileBroker NewBroker(TimeSpan? timeout = null) => new(_hub, timeout ?? TimeSpan.FromSeconds(5));

    private StudioEffectAuthor NewAuthor(StudioCompileBroker broker) =>
        new(_store, _ => _glError, _lighting, _hub, broker);

    /// <summary>Connects a fake dashboard that answers each compile or catalog request with <paramref name="respond"/>.</summary>
    private List<StudioCompileFrame> ConnectDashboard(StudioCompileBroker broker, Func<StudioCompileFrame, StudioCompileReplyBody?> respond)
    {
        var seen = new List<StudioCompileFrame>();
        _subs.Add(_hub.AddTestSubscription(StudioCompileBroker.Topic));
        _hub.OnBroadcastForTest += (topic, bytes) =>
        {
            if (topic != StudioCompileBroker.Topic)
            {
                return;
            }
            using var doc = JsonDocument.Parse(bytes);
            var frame = doc.RootElement.GetProperty("d").Deserialize(AppJsonContext.Default.StudioCompileFrame)!;
            lock (seen)
            {
                seen.Add(frame);
            }
            if (frame.Kind is StudioCompileBroker.KindCompile or StudioCompileBroker.KindCatalog && respond(frame) is { } reply)
            {
                broker.TryComplete(frame.RequestId, reply);
            }
        };
        return seen;
    }

    private static StudioCompileReplyBody GoodReply(StudioCompileFrame frame) => new()
    {
        Frag = CustomFrags.Frag(),
        Recipe = JsonDocument.Parse(frame.Recipe!).RootElement.Clone(),
    };

    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public void Tools_declare_gating_and_valid_schemas()
    {
        var broker = NewBroker();
        var guide = new GetStudioAuthoringGuideTool(broker, _store);
        var create = new CreateStudioEffectTool(NewAuthor(broker));
        Assert.Equal("get_studio_authoring_guide", guide.Name);
        Assert.Equal("create_studio_effect", create.Name);
        Assert.Equal(McpCapability.Lighting, guide.Capability);
        Assert.Equal(McpCapability.Lighting, create.Capability);
        Assert.True(guide.ReadOnly);
        Assert.False(create.ReadOnly);
        using var gs = JsonDocument.Parse(guide.InputSchemaJson);
        using var cs = JsonDocument.Parse(create.InputSchemaJson);
        Assert.Equal(new[] { "name", "recipe" }, cs.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.False(cs.RootElement.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("object", gs.RootElement.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("{\"blocks\":[{\"type\":\"plasma\"},{\"type\":\"palette\"}]}", "palette")]
    [InlineData("{\"blocks\":[{\"type\":\"plasma\"},{\"type\":\"colors\"}]}", "colors")]
    [InlineData("{\"blocks\":[{\"type\":\"plasma\"}]}", "exactly one 'wheelcolor'")]
    [InlineData("{\"blocks\":[{\"type\":\"wheelcolor\"},{\"type\":\"wheelcolor\"}]}", "found 2")]
    [InlineData("{\"blocks\":[{\"type\":\"plasma\",\"colors\":{\"c\":[1,0,0]}},{\"type\":\"wheelcolor\"}]}", "may not set colors")]
    [InlineData("{\"blocks\":\"x\"}", "blocks array")]
    [InlineData("{not json", "not valid JSON")]
    public async Task Wheel_rule_rejects_before_any_dashboard_request(string recipe, string expected)
    {
        var broker = NewBroker();
        var seen = ConnectDashboard(broker, _ => null);
        var tool = new CreateStudioEffectTool(NewAuthor(broker));
        var result = await tool.ExecuteAsync(Args(new { name = "x", recipe = JsonDocument.Parse(recipe.StartsWith("{not") ? "\"" + recipe + "\"" : recipe).RootElement }), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains(expected, result.Text);
        Assert.Empty(seen);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task No_dashboard_returns_the_open_dashboard_message()
    {
        var tool = new CreateStudioEffectTool(NewAuthor(NewBroker()));
        var result = await tool.ExecuteAsync(Args(new { name = "x", recipe = JsonDocument.Parse(Wheel).RootElement }), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("Open the Nexus dashboard", result.Text);
    }

    [Fact]
    public async Task Create_saves_with_recipe_and_applies_the_wheel_look()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, GoodReply);
        var tool = new CreateStudioEffectTool(NewAuthor(broker));
        var result = await tool.ExecuteAsync(Args(new { name = "  Night Plasma ", recipe = JsonDocument.Parse(Wheel).RootElement, apply = true }), CancellationToken.None);

        Assert.False(result.IsError, result.Text);
        using var doc = JsonDocument.Parse(result.Text);
        var id = doc.RootElement.GetProperty("id").GetString()!;
        Assert.StartsWith("ai", id);
        Assert.True(doc.RootElement.GetProperty("applied").GetBoolean());
        var saved = Assert.Single(_store.List());
        Assert.Equal("Night Plasma", saved.Name);
        Assert.Contains("wheelcolor", saved.Recipe);
        var start = Assert.Single(_lighting.StartAnimateCalls);
        Assert.Equal("custom:" + id, start.Effect);
        Assert.Equal(30, start.Speed);
        Assert.Equal(0.6f, start.Hue, 3);
        Assert.Equal(0.4f, start.Colorize, 3);
    }

    [Fact]
    public async Task Apply_clamps_out_of_range_recipe_numbers_instead_of_overflowing()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, GoodReply);
        var tool = new CreateStudioEffectTool(NewAuthor(broker));
        const string wild = "{\"blocks\":[{\"type\":\"plasma\"},{\"type\":\"wheelcolor\"}],\"hue\":1e300,\"colorize\":-5,\"saturation\":1e300,\"contrast\":-1e300,\"speed\":1e300}";
        var result = await tool.ExecuteAsync(Args(new { name = "Wild", recipe = JsonDocument.Parse(wild).RootElement, apply = true }), CancellationToken.None);

        Assert.False(result.IsError, result.Text);
        var start = Assert.Single(_lighting.StartAnimateCalls);
        Assert.Equal(100, start.Speed);
        Assert.Equal(1f, start.Hue);
        Assert.Equal(0f, start.Colorize);
        Assert.Equal(2f, start.Saturation);
        Assert.Equal(0f, start.Contrast);
    }

    [Fact]
    public async Task Create_without_apply_does_not_start_lighting()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, GoodReply);
        var result = await new CreateStudioEffectTool(NewAuthor(broker)).ExecuteAsync(
            Args(new { name = "Quiet", recipe = JsonDocument.Parse(Wheel).RootElement }), CancellationToken.None);
        Assert.False(result.IsError, result.Text);
        Assert.Empty(_lighting.StartAnimateCalls);
        Assert.Single(_store.List());
    }

    [Fact]
    public async Task Dashboard_compile_errors_come_back_and_nothing_is_saved()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, _ => new StudioCompileReplyBody { Errors = new() { "blocks[0]: unknown block type 'nope'", "at most 3 pattern blocks" } });
        var result = await new CreateStudioEffectTool(NewAuthor(broker)).ExecuteAsync(
            Args(new { name = "Bad", recipe = JsonDocument.Parse(Wheel).RootElement }), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("unknown block type 'nope'", result.Text);
        Assert.Contains("at most 3 pattern blocks", result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task Gl_compile_error_is_returned_and_nothing_is_saved()
    {
        _glError = "0:12: syntax error";
        var broker = NewBroker();
        ConnectDashboard(broker, GoodReply);
        var result = await new CreateStudioEffectTool(NewAuthor(broker)).ExecuteAsync(
            Args(new { name = "Bad", recipe = JsonDocument.Parse(Wheel).RootElement }), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("0:12: syntax error", result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task Store_validation_rejects_a_shader_it_does_not_allow()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, f => new StudioCompileReplyBody { Frag = "void main() {}", Recipe = JsonDocument.Parse(f.Recipe!).RootElement.Clone() });
        var result = await new CreateStudioEffectTool(NewAuthor(broker)).ExecuteAsync(
            Args(new { name = "Bad", recipe = JsonDocument.Parse(Wheel).RootElement }), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("#version", result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task Silent_dashboard_times_out_with_a_clear_error()
    {
        var broker = NewBroker(TimeSpan.FromMilliseconds(150));
        ConnectDashboard(broker, _ => null);
        var result = await new CreateStudioEffectTool(NewAuthor(broker)).ExecuteAsync(
            Args(new { name = "Slow", recipe = JsonDocument.Parse(Wheel).RootElement }), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("did not answer in time", result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task First_reply_wins_and_a_second_is_ignored()
    {
        var broker = NewBroker();
        var seen = ConnectDashboard(broker, _ => null);
        var pending = broker.RequestAsync(StudioCompileBroker.KindCompile, Wheel, CancellationToken.None);
        string id;
        while (true)
        {
            lock (seen)
            {
                if (seen.Count > 0)
                {
                    id = seen[0].RequestId;
                    break;
                }
            }
            await Task.Delay(5);
        }
        Assert.True(broker.TryComplete(id, new StudioCompileReplyBody { Frag = "first" }));
        Assert.False(broker.TryComplete(id, new StudioCompileReplyBody { Frag = "second" }));
        var (reply, _) = await pending;
        Assert.Equal("first", reply!.Frag);
    }

    [Fact]
    public async Task Effect_id_updates_only_effects_this_tool_made()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, GoodReply);
        var tool = new CreateStudioEffectTool(NewAuthor(broker));
        var first = await tool.ExecuteAsync(Args(new { name = "One", recipe = JsonDocument.Parse(Wheel).RootElement }), CancellationToken.None);
        var id = JsonDocument.Parse(first.Text).RootElement.GetProperty("id").GetString()!;

        var again = await tool.ExecuteAsync(Args(new { name = "One v2", recipe = JsonDocument.Parse(Wheel).RootElement, effectId = id }), CancellationToken.None);
        Assert.False(again.IsError, again.Text);
        Assert.Equal("One v2", Assert.Single(_store.List()).Name);

        _store.Put("usermade", "Theirs", "{}", CustomFrags.Frag());
        var hijack = await tool.ExecuteAsync(Args(new { name = "Nope", recipe = JsonDocument.Parse(Wheel).RootElement, effectId = "usermade" }), CancellationToken.None);
        Assert.True(hijack.IsError);
        Assert.Equal("Theirs", _store.Get("usermade")!.Name);
        var missing = await tool.ExecuteAsync(Args(new { name = "Nope", recipe = JsonDocument.Parse(Wheel).RootElement, effectId = "aimissing" }), CancellationToken.None);
        Assert.True(missing.IsError);
    }

    [Fact]
    public async Task A_dashboard_recipe_that_breaks_the_wheel_rule_is_not_saved_or_applied()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, _ => new StudioCompileReplyBody
        {
            Frag = CustomFrags.Frag(),
            Recipe = JsonDocument.Parse("{\"blocks\":[{\"type\":\"plasma\"},{\"type\":\"palette\"}]}").RootElement.Clone(),
        });
        var result = await new CreateStudioEffectTool(NewAuthor(broker)).ExecuteAsync(
            Args(new { name = "Sneaky", recipe = JsonDocument.Parse(Wheel).RootElement, apply = true }), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("breaks the color rule", result.Text);
        Assert.Empty(_store.List());
        Assert.Empty(_lighting.StartAnimateCalls);
    }

    [Fact]
    public async Task Parallel_creates_mint_distinct_ids_and_keep_both_effects()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, GoodReply);
        var author = NewAuthor(broker);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            author.SaveAsync("Fx" + i, Wheel, null, false, CancellationToken.None)));
        Assert.All(results, r => Assert.True(r.Ok, string.Join(",", r.Errors)));
        Assert.Equal(8, results.Select(r => r.Id).Distinct().Count());
        Assert.Equal(8, _store.List().Count);
    }

    [Fact]
    public async Task An_effect_edited_in_the_studio_is_not_overwritten_and_a_new_one_is_made()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, GoodReply);
        var author = NewAuthor(broker);
        var first = await author.SaveAsync("Mine", Wheel, null, false, CancellationToken.None);

        var ours = await author.SaveAsync("Mine v2", Wheel, first.Id, false, CancellationToken.None);
        Assert.Equal(first.Id, ours.Id);
        Assert.Null(ours.Note);

        // The Studio saves through the same store; that moves UpdatedAt past the author's last write.
        var edited = _store.Get(first.Id!)!;
        _store.Put(first.Id!, "User edit", edited.Recipe, edited.Frag);

        var after = await author.SaveAsync("Mine v3", Wheel, first.Id, false, CancellationToken.None);
        Assert.True(after.Ok);
        Assert.NotEqual(first.Id, after.Id);
        Assert.NotNull(after.Note);
        Assert.Equal("User edit", _store.Get(first.Id!)!.Name);
        Assert.Equal(2, _store.List().Count);
    }

    [Fact]
    public async Task A_restarted_author_does_not_claim_existing_effects()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, GoodReply);
        var first = await NewAuthor(broker).SaveAsync("Old", Wheel, null, false, CancellationToken.None);
        var fresh = await NewAuthor(broker).SaveAsync("New", Wheel, first.Id, false, CancellationToken.None);
        Assert.NotEqual(first.Id, fresh.Id);
        Assert.Equal("Old", _store.Get(first.Id!)!.Name);
    }

    [Fact]
    public async Task Guide_returns_catalog_example_and_references()
    {
        _store.Put("usermade", "Theirs", "{}", CustomFrags.Frag());
        var broker = NewBroker();
        ConnectDashboard(broker, f => f.Kind == StudioCompileBroker.KindCatalog
            ? new StudioCompileReplyBody { Catalog = JsonDocument.Parse("{\"costBudget\":12,\"blocks\":[]}").RootElement.Clone() }
            : null);
        var tool = new GetStudioAuthoringGuideTool(broker, _store);
        var result = await tool.ExecuteAsync(Args(new { effectId = "usermade" }), CancellationToken.None);

        Assert.False(result.IsError, result.Text);
        using var doc = JsonDocument.Parse(result.Text);
        var root = doc.RootElement;
        Assert.Contains("COLOR RULE", root.GetProperty("guide").GetString());
        Assert.Equal(12, root.GetProperty("catalog").GetProperty("costBudget").GetInt32());
        Assert.Null(StudioRecipeRules.Validate(root.GetProperty("example").GetRawText()));
        var effect = Assert.Single(root.GetProperty("effects").EnumerateArray());
        Assert.Equal("usermade", effect.GetProperty("id").GetString());
        Assert.False(effect.GetProperty("updatable").GetBoolean());
        Assert.Equal(JsonValueKind.Object, root.GetProperty("recipe").ValueKind);
    }

    [Fact]
    public async Task Guide_without_a_dashboard_is_an_error()
    {
        var result = await new GetStudioAuthoringGuideTool(NewBroker(), _store).ExecuteAsync(null, CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("Open the Nexus dashboard", result.Text);
    }

    private sealed class RecordingAudit : IMcpAuditSink
    {
        public List<McpAuditEntry> Entries { get; } = new();
        public void Record(McpAuditEntry entry) => Entries.Add(entry);
    }

    [Fact]
    public async Task Consent_off_refuses_both_tools_and_audits_only_the_write()
    {
        var broker = NewBroker();
        ConnectDashboard(broker, GoodReply);
        var settings = new TestableConfigStore(Path.Combine(_dir, "settings.json"));
        settings.Update(s => s.AiIntegration.AllowLighting = false);
        var audit = new RecordingAudit();
        var guide = new GetStudioAuthoringGuideTool(broker, _store);
        var create = new CreateStudioEffectTool(NewAuthor(broker));
        var registry = new McpToolRegistry(new IMcpTool[] { guide, create }, settings, audit);

        var g = await registry.CallAsync(guide, null, CancellationToken.None);
        var c = await registry.CallAsync(create, Args(new { name = "x", recipe = JsonDocument.Parse(Wheel).RootElement }), CancellationToken.None);

        Assert.True(g.IsError);
        Assert.True(c.IsError);
        Assert.Contains("Allow lighting control", c.Text);
        Assert.Empty(_store.List());
        var entry = Assert.Single(audit.Entries);
        Assert.Equal("create_studio_effect", entry.ToolName);
        Assert.False(entry.Success);
    }

    [Fact]
    public void Wire_types_round_trip_through_the_source_generated_context()
    {
        var frame = new StudioCompileFrame { Kind = "compile", RequestId = "r1", Recipe = Wheel };
        var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(frame, AppJsonContext.Default.StudioCompileFrame), AppJsonContext.Default.StudioCompileFrame)!;
        Assert.Equal("r1", back.RequestId);

        const string json = "{\"frag\":\"f\",\"recipe\":{\"blocks\":[]},\"errors\":[\"e\"]}";
        var reply = JsonSerializer.Deserialize(json, AppJsonContext.Default.StudioCompileReplyBody)!;
        Assert.Equal("f", reply.Frag);
        Assert.Equal("[]", reply.Recipe!.Value.GetProperty("blocks").GetRawText());
        Assert.Equal("e", Assert.Single(reply.Errors!));
    }
}
