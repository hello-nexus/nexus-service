using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

/// <summary>The parts of Wingman that cut tokens per ask: the compact PC snapshot, the tool scope, the
/// compact tool results and the short history.</summary>
public sealed class WingmanTokenTrimTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-wingman-trim-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private McpToolRegistry Registry(params StubTool[] tools)
    {
        var store = new TestableConfigStore(Path.Combine(_dir, "settings.json"));
        store.Update(s => s.AiIntegration.Enabled = true);
        return new McpToolRegistry(tools, store, new NullAudit());
    }

    [Fact]
    public void Compact_drops_empty_false_and_zeroed_sensor_fields_and_keeps_the_readable_value()
    {
        const string raw = "{\"summary\":[{\"id\":\"summary/cpu-temp\",\"name\":\"CPU Temperature\",\"type\":\"Temperature\",\"value\":63.03255," +
            "\"min\":0,\"max\":0,\"average\":0,\"usage\":0,\"theoreticalMaximum\":0,\"units\":\"C\",\"formatted\":\"63.0 C\",\"formattedMax\":\"\"," +
            "\"formattedMin\":\"\",\"parent\":{\"id\":\"summary\",\"name\":\"Quick\"}}]," +
            "\"fans\":[{\"name\":\"Left\",\"dutyPercent\":0,\"controlled\":true,\"pinned\":false,\"seriesId\":\"\",\"note\":null}]}";

        var compact = WingmanToolResult.Compact(raw);

        using var doc = JsonDocument.Parse(compact);
        var sensor = doc.RootElement.GetProperty("summary")[0];
        Assert.Equal("63.0 C", sensor.GetProperty("formatted").GetString());
        Assert.False(sensor.TryGetProperty("value", out _));
        Assert.False(sensor.TryGetProperty("min", out _));
        Assert.False(sensor.TryGetProperty("formattedMax", out _));
        Assert.Equal("CPU Temperature", sensor.GetProperty("name").GetString());
        var fan = doc.RootElement.GetProperty("fans")[0];
        Assert.Equal(0, fan.GetProperty("dutyPercent").GetInt32());
        Assert.True(fan.GetProperty("controlled").GetBoolean());
        Assert.False(fan.TryGetProperty("pinned", out _));
        Assert.False(fan.TryGetProperty("note", out _));
        Assert.True(compact.Length < raw.Length * 0.7);
    }

    [Fact]
    public void Compact_keeps_nonzero_sensor_statistics()
    {
        var compact = WingmanToolResult.Compact("{\"s\":{\"name\":\"n\",\"formatted\":\"50 C\",\"value\":50,\"max\":71.5,\"min\":0,\"formattedMax\":\"71.5 C\"}}");

        using var doc = JsonDocument.Parse(compact);
        var s = doc.RootElement.GetProperty("s");
        Assert.Equal(71.5, s.GetProperty("max").GetDouble());
        Assert.Equal("71.5 C", s.GetProperty("formattedMax").GetString());
        Assert.False(s.TryGetProperty("min", out _));
    }

    [Fact]
    public void Compact_downsamples_long_history_keeping_peaks_and_scaling_bucketMinutes()
    {
        var points = Enumerable.Range(0, 288).Select(i =>
            $"{{\"t\":{1_000_000 + i * 300_000},\"avg\":{60 + i % 5},\"max\":{(i == 100 ? 99.5 : 70)},\"dominantApp\":\"{(i == 100 ? "game" : "idle")}\"}}");
        var raw = "{\"bucketMinutes\":5,\"series\":[{\"id\":\"cpu\",\"points\":[" + string.Join(',', points) + "]}]}";

        var compact = WingmanToolResult.Compact(raw);

        using var doc = JsonDocument.Parse(compact);
        var series = doc.RootElement.GetProperty("series")[0].GetProperty("points");
        Assert.Equal(WingmanToolResult.MaxSeriesPoints, series.GetArrayLength());
        Assert.Equal(5, doc.RootElement.GetProperty("bucketMinutes").GetInt32());
        Assert.Equal(60, doc.RootElement.GetProperty("series")[0].GetProperty("pointMinutes").GetInt32());
        Assert.Contains(series.EnumerateArray(), p => p.GetProperty("max").GetDouble() == 99.5 && p.GetProperty("dominantApp").GetString() == "game");
        Assert.Equal(1_000_000, series[0].GetProperty("t").GetInt64());
        Assert.True(compact.Length < raw.Length / 8);
    }

    [Fact]
    public void Compact_labels_each_series_by_its_own_spacing_and_leaves_short_ones_unlabeled()
    {
        var longPoints = string.Join(',', Enumerable.Range(0, 96).Select(i => $"{{\"t\":{i},\"avg\":1,\"max\":2}}"));
        var raw = "{\"bucketMinutes\":5,\"series\":[{\"id\":\"cpu\",\"points\":[" + longPoints + "]},{\"id\":\"gpu\",\"points\":[{\"t\":1,\"avg\":1,\"max\":2}]}]}";

        using var doc = JsonDocument.Parse(WingmanToolResult.Compact(raw));

        Assert.Equal(20, doc.RootElement.GetProperty("series")[0].GetProperty("pointMinutes").GetInt32());
        Assert.False(doc.RootElement.GetProperty("series")[1].TryGetProperty("pointMinutes", out _));
    }

    [Fact]
    public void Compact_downsamples_value_points_and_keeps_non_ascii_text_readable()
    {
        var points = string.Join(',', Enumerable.Range(0, 200).Select(i => $"{{\"t\":{i},\"value\":{(i == 50 ? 90 : 40)}}}"));
        var compact = WingmanToolResult.Compact("{\"unit\":\"\u00B0C\",\"points\":[" + points + "]}");

        using var doc = JsonDocument.Parse(compact);
        var pts = doc.RootElement.GetProperty("points");
        Assert.InRange(pts.GetArrayLength(), 20, WingmanToolResult.MaxSeriesPoints);
        Assert.Contains(pts.EnumerateArray(), p => p.GetProperty("max").GetDouble() == 90);
        Assert.Contains("\u00B0C", compact);
    }

    [Fact]
    public void Compact_leaves_short_series_non_json_and_unlisted_point_shapes_alone()
    {
        var shortSeries = "{\"bucketMinutes\":5,\"series\":[{\"points\":[{\"t\":1,\"avg\":2,\"max\":3}]}]}";
        Assert.Equal(shortSeries, WingmanToolResult.Compact(shortSeries));
        Assert.Equal("plain text, not json", WingmanToolResult.Compact("plain text, not json"));

        var richPoints = "[" + string.Join(',', Enumerable.Range(0, 40).Select(i => $"{{\"t\":{i},\"max\":1,\"count\":{i}}}")) + "]";
        using var doc = JsonDocument.Parse(WingmanToolResult.Compact(richPoints));
        Assert.Equal(40, doc.RootElement.GetArrayLength());
    }

    [Fact]
    public void Compact_applies_only_to_successful_read_only_results()
    {
        const string padded = "{\"ok\":false,\"msg\":\"\",\"applied\":false}";
        var read = new StubTool("get_x", readOnly: true, McpToolExecutionResult.Ok(padded));
        var write = new StubTool("set_x", readOnly: false, McpToolExecutionResult.Ok(padded));

        Assert.Equal("{}", WingmanToolResult.Compact(read, McpToolExecutionResult.Ok(padded)));
        Assert.Equal(padded, WingmanToolResult.Compact(write, McpToolExecutionResult.Ok(padded)));
        Assert.Equal(padded, WingmanToolResult.Compact(read, McpToolExecutionResult.Error(padded)));
    }

    [Fact]
    public void Scope_advertises_only_listed_tools_in_registry_order()
    {
        var registry = Registry(
            new StubTool("get_sensors", true), new StubTool("add_monitoring_event", false),
            new StubTool("get_screen_time", true), new StubTool("set_brightness", false), new StubTool("create_studio_effect", false));

        var names = WingmanToolScope.Select(registry).Select(t => t.Name).ToArray();

        // get_screen_time is advertised; create_studio_effect is not registered anywhere, so it is not in the scope list.
        Assert.Equal(new[] { "get_sensors", "get_screen_time", "set_brightness" }, names);
    }

    [Fact]
    public void Scope_covers_every_rerunnable_write_tool_and_every_tool_the_eval_requires()
    {
        foreach (var write in WingmanService.RerunnableTools)
        {
            Assert.Contains(write, WingmanToolScope.Names);
        }
        // Every mustCall tool in tools/wingman-eval/cases at the time of writing.
        var eval = new[]
        {
            "get_game_sessions", "query_app_history", "get_system_overview", "get_cooling_state", "get_sensors", "list_profiles",
            "get_top_apps", "get_process_info", "apply_lighting_scenario", "get_health", "get_incidents",
            "get_storage_health", "get_gpu_health", "get_conflicts", "get_update_status", "get_temperature_history",
            "query_sensor_history", "get_history_summary", "query_events", "set_static_color", "set_brightness",
            "apply_cooling_preset", "set_fan_curve",
        };
        foreach (var tool in eval)
        {
            Assert.Contains(tool, WingmanToolScope.Names);
        }
    }

    [Fact]
    public void Scope_uses_the_short_description_when_there_is_one_and_the_tools_own_otherwise()
    {
        var known = new StubTool("get_sensors", true);
        var unknown = new StubTool("create_studio_effect", false);

        Assert.NotEqual(known.Description, WingmanToolScope.DescriptionFor(known));
        Assert.Contains("sensor list", WingmanToolScope.DescriptionFor(known));
        Assert.Equal(unknown.Description, WingmanToolScope.DescriptionFor(unknown));
    }

    [Fact]
    public void Every_short_description_names_a_scoped_tool_and_is_shorter_than_the_tool_block_budget()
    {
        foreach (var name in WingmanToolScope.Names)
        {
            var text = WingmanToolScope.DescriptionFor(new StubTool(name, true));
            Assert.NotEqual("stub", text);
            Assert.True(text.Length <= 260, $"{name}: {text.Length} chars");
        }
    }

    [Fact]
    public async Task Snapshot_summarises_overview_cooling_lighting_and_profiles()
    {
        var registry = Registry(
            new StubTool("get_system_overview", true, McpToolExecutionResult.Ok(
                "{\"cpuModel\":\"Ryzen 9\",\"gpuModels\":[\"RTX 5080\"],\"memoryTotal\":\"32 GB\",\"summary\":[" +
                "{\"name\":\"CPU Temperature\",\"formatted\":\"63.0 C\"},{\"name\":\"GPU Usage\",\"formatted\":\"9%\"}]}")),
            new StubTool("get_cooling_state", true, McpToolExecutionResult.Ok(
                "{\"fanChannels\":[{\"name\":\"Top\",\"dutyPercent\":40,\"rpm\":900,\"mode\":\"Auto\"}],\"activePreset\":\"off\"," +
                "\"globalSpeedModifier\":1,\"thermalGuard\":{\"state\":\"inactive\",\"limitC\":90}}")),
            new StubTool("get_lighting_state", true, McpToolExecutionResult.Ok(
                "{\"sync\":\"rainbow\",\"currentEffect\":\"none\",\"globalBrightness\":1,\"staticColor\":\"#ff0000\"}")),
            new StubTool("list_profiles", true, McpToolExecutionResult.Ok(
                "{\"profiles\":[{\"id\":\"a\",\"name\":\"Quiet\",\"active\":true},{\"id\":\"b\",\"name\":\"Turbo\",\"active\":false}]}")));

        var snapshot = await WingmanSnapshot.BuildAsync(registry, CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Contains("CPU Ryzen 9; GPU RTX 5080; RAM 32 GB", snapshot);
        Assert.Contains("Now: CPU Temperature 63.0 C, GPU Usage 9%", snapshot);
        Assert.Contains("Fans: Top 40% 900 rpm Auto", snapshot);
        Assert.Contains("brightness 100%", snapshot);
        Assert.Contains("Cooling: preset off, speed modifier 1, thermal guard inactive (limit 90 C)", snapshot);
        Assert.Contains("Lighting: sync rainbow, effect none, brightness 100%, static color #ff0000", snapshot);
        Assert.Contains("Profiles: Quiet (active), Turbo", snapshot);
    }

    [Fact]
    public async Task Snapshot_flags_fans_without_a_reading_or_not_driven_by_nexus()
    {
        var registry = Registry(new StubTool("get_cooling_state", true, McpToolExecutionResult.Ok(
            "{\"fanChannels\":[{\"name\":\"A\",\"dutyPercent\":0,\"rpm\":0,\"rpmUnavailable\":true,\"mode\":\"Auto\"}," +
            "{\"name\":\"B\",\"dutyPercent\":30,\"rpm\":500,\"controlled\":false,\"controlBlocked\":\"locked\"}]}")));

        var snapshot = await WingmanSnapshot.BuildAsync(registry, CancellationToken.None);

        Assert.Contains("A 0% rpm n/a Auto", snapshot);
        Assert.Contains("B 30% 500 rpm read-only not controlled by Nexus", snapshot);
    }

    [Fact]
    public async Task Snapshot_skips_a_piece_whose_tool_errors_or_is_missing_and_is_null_when_nothing_reads()
    {
        var partial = Registry(
            new StubTool("get_cooling_state", true, McpToolExecutionResult.Error("Cooling off")),
            new StubTool("get_lighting_state", true, McpToolExecutionResult.Ok("{\"sync\":\"off\"}")));
        var snapshot = await WingmanSnapshot.BuildAsync(partial, CancellationToken.None);
        Assert.EndsWith("\nLighting: sync off", snapshot);
        Assert.StartsWith("Time: ", snapshot);

        Assert.Null(await WingmanSnapshot.BuildAsync(Registry(), CancellationToken.None));
    }

    [Fact]
    public void ComposeRequest_puts_the_snapshot_above_the_question_only_when_there_is_one()
    {
        Assert.Equal("is it hot?", WingmanPrompt.ComposeRequest("is it hot?", null));
        Assert.Equal("is it hot?", WingmanPrompt.ComposeRequest("is it hot?", ""));
        var text = WingmanPrompt.ComposeRequest("is it hot?", "CPU 60 C");
        Assert.StartsWith("PC snapshot:\nCPU 60 C", text);
        Assert.EndsWith("Request: is it hot?", text);
    }

    [Fact]
    public async Task Ask_hands_the_provider_the_snapshot_and_only_the_scoped_tools()
    {
        var store = new TestableConfigStore(Path.Combine(_dir, "ask.json"));
        store.Update(s => s.AiIntegration.Enabled = true);
        var registry = new McpToolRegistry(new IMcpTool[]
        {
            new StubTool("get_lighting_state", true, McpToolExecutionResult.Ok("{\"sync\":\"off\"}")),
            new StubTool("add_monitoring_event", false),
        }, store, new NullAudit());
        var provider = new CapturingProvider();
        var service = new WingmanService(new[] { provider }, store, registry, new WingmanStreamStore(Path.Combine(_dir, "stream.json")));

        await service.AskAsync("what now?", CancellationToken.None);

        Assert.EndsWith("\nLighting: sync off", provider.Job!.Snapshot);
        Assert.Equal(new[] { "get_lighting_state" }, provider.Job.ToolsToAdvertise.Select(t => t.Name).ToArray());
        Assert.Contains("what now?", provider.Job.RequestText);
        Assert.Contains("Lighting: sync off", provider.Job.RequestText);
    }

    [Fact]
    public void History_is_three_short_exchanges()
    {
        var many = Enumerable.Range(1, 9).Select(i => new WingmanExchange { Question = "q" + i, Answer = new string('a', 900) }).ToList();

        var turns = WingmanPrompt.BuildContext(many);

        Assert.Equal(3, turns.Count);
        Assert.Equal("q9", turns[^1].Question);
        Assert.All(turns, t => Assert.True(t.Answer.Length <= 300));
    }

    private sealed class CapturingProvider : IWingmanProvider
    {
        public string Id => "ollama";
        public string Label => "x";
        public bool IsAvailable => true;
        public string DefaultModel => "m";
        public IReadOnlyList<WingmanModelDto> Models { get; } = new[] { new WingmanModelDto { Id = "m", Label = "m" } };
        public WingmanJob? Job { get; private set; }

        public Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct)
        {
            Job = job;
            return Task.FromResult(new WingmanJobResult { Answer = "ok" });
        }
    }

    private sealed class StubTool : IMcpTool
    {
        private readonly McpToolExecutionResult _result;

        public StubTool(string name, bool readOnly, McpToolExecutionResult? result = null)
        {
            Name = name;
            ReadOnly = readOnly;
            _result = result ?? McpToolExecutionResult.Ok("{}");
        }

        public string Name { get; }
        public string Title => Name;
        public string Description => "stub";
        public McpCapability Capability => McpCapability.Telemetry;
        public bool ReadOnly { get; }
        public string InputSchemaJson => "{\"type\":\"object\",\"properties\":{}}";
        public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct) => Task.FromResult(_result);
    }

    private sealed class NullAudit : IMcpAuditSink
    {
        public void Record(McpAuditEntry entry)
        {
        }
    }

    [Fact]
    public void Compact_keeps_the_true_peak_the_peak_time_and_the_widened_point_width_of_a_history_result()
    {
        var points = Enumerable.Range(0, 200).Select(i =>
            $"{{\"t\":{i * 60_000},\"avg\":{(i == 101 ? 40 : 10)},\"max\":{(i == 101 ? 74.4 : 11)}}}");
        var raw = "{\"stepSeconds\":60,\"peak\":74.4,\"peakAt\":6060000,\"points\":[" + string.Join(',', points) + "]}";

        using var doc = JsonDocument.Parse(WingmanToolResult.Compact(raw));

        var kept = doc.RootElement.GetProperty("points").EnumerateArray().ToList();
        Assert.True(kept.Count <= WingmanToolResult.MaxSeriesPoints);
        Assert.Equal(74.4, doc.RootElement.GetProperty("peak").GetDouble());
        Assert.Equal(6060000, doc.RootElement.GetProperty("peakAt").GetInt64());
        var spike = kept.Single(p => p.GetProperty("max").GetDouble() == 74.4);
        // The merged point says when inside its span the peak happened, and the width is stated.
        Assert.Equal(6060000, spike.GetProperty("maxT").GetInt64());
        Assert.Equal(60 * 9, doc.RootElement.GetProperty("stepSeconds").GetInt32());
    }

    [Fact]
    public void Compact_leaves_a_short_history_result_and_its_stepSeconds_alone()
    {
        const string raw = "{\"stepSeconds\":60,\"peak\":3,\"points\":[{\"t\":1,\"avg\":1,\"max\":3},{\"t\":2,\"avg\":1,\"max\":2}]}";

        using var doc = JsonDocument.Parse(WingmanToolResult.Compact(raw));

        Assert.Equal(60, doc.RootElement.GetProperty("stepSeconds").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("points").GetArrayLength());
    }

    [Fact]
    public void Compact_does_not_overstate_the_point_width_of_a_gapped_history_result()
    {
        // Every point is a minute wide but a long gap sits in the middle, so merged points span more than their count of steps.
        var times = Enumerable.Range(0, 100).Select(i => i * 60_000L).Concat(Enumerable.Range(0, 100).Select(i => 10_000_000L + i * 60_000L));
        var points = times.Select(t => $"{{\"t\":{t},\"avg\":1,\"max\":2}}");
        var raw = "{\"stepSeconds\":60,\"points\":[" + string.Join(',', points) + "]}";

        using var doc = JsonDocument.Parse(WingmanToolResult.Compact(raw));

        Assert.True(doc.RootElement.GetProperty("stepUpTo").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("stepSeconds").GetInt32() >= 60 * 9);
    }

    [Fact]
    public async Task Snapshot_states_the_local_time_with_its_utc_offset()
    {
        var registry = Registry(new StubTool("get_lighting_state", true, McpToolExecutionResult.Ok(
            "{\"sync\":\"rainbow\",\"currentEffect\":\"none\",\"globalBrightness\":1,\"staticColor\":\"#ff0000\"}")));

        var snapshot = await WingmanSnapshot.BuildAsync(registry, CancellationToken.None);

        Assert.StartsWith("Time: ", snapshot);
        Assert.Contains("PC local, UTC" + DateTimeOffset.Now.ToString("zzz"), snapshot);
    }
}
