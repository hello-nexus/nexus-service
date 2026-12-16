using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Mcp;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

/// <summary>set_thermal_guard: switching the guard off waits for the user; everything else applies at once.</summary>
public sealed class SetThermalGuardToolTests : IDisposable
{
    private sealed class Fans : IFanControlProvider
    {
        public IReadOnlyList<FanChannel> GetFanChannels() => new List<FanChannel>();
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => new List<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public bool ReleaseRestoresHardwareControl(string channelId) => true;
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FanCalibration>>(new List<FanCalibration>());
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-guard-tool-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonConfigStore _store;
    private ThermalGuardController _guard = null!;
    private readonly WingmanConfirmGate _gate;
    private readonly SemaphoreSlim _opened = new(0);
    private SetThermalGuardTool _tool = null!;

    public SetThermalGuardToolTests() : this(TimeSpan.FromSeconds(30))
    {
    }

    private SetThermalGuardToolTests(TimeSpan timeout)
    {
        Directory.CreateDirectory(_dir);
        _store = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        _store.Update(s => s.FeaturesOnboardingCompleted = true);
        _gate = new WingmanConfirmGate(() => { if (_gate!.Current is not null) _opened.Release(); }, timeout);
        Rebuild(null);
    }

    private void Rebuild(ISensorProvider? sensors)
    {
        _guard = new ThermalGuardController(new Fans(), _store, new MultiplexHub(), sensors);
        _guard.RefreshDetection(1_000_000);
        _tool = new SetThermalGuardTool(_guard, new FeatureGates(_store), _gate, new WingmanAuthoringGate());
    }

    /// <summary>Detected limit 100 C (hardware); a stored 90 C limit sits below it.</summary>
    private void RebuildWithDetected100AndLimit90()
    {
        Rebuild(new CpuSensors());
        Assert.Equal(100, _guard.GetState().DetectedLimitC);
        Assert.Null(_guard.SetConfig(new SetThermalGuardConfigBody { LimitOverrideC = 90 }).Error);
        Assert.Equal(90, _guard.GetState().LimitC);
    }

    private sealed class CpuSensors : ISensorProvider
    {
        public float? GetCpuTjMaxC() => 100;
        public string GetCpuModel() => "Intel(R) Core(TM) i9-14900K";
        public string GetCpuModelCached() => GetCpuModel();
        public IReadOnlyList<HardwareSensor> GetCpuSensors() => Array.Empty<HardwareSensor>();
        public (bool Healthy, float DistanceToTJMax) GetCpuHealth() => (true, 0f);
        public IReadOnlyList<string> GetGpuModels() => Array.Empty<string>();
        public IReadOnlyList<HardwareSensor> GetGpuSensors() => Array.Empty<HardwareSensor>();
        public IReadOnlyList<GpuReadout> GetGpus() => Array.Empty<GpuReadout>();
        public IReadOnlyList<HardwareSensor> GetMemorySensors() => Array.Empty<HardwareSensor>();
        public string GetMemoryTotalFormatted() => "";
        public string GetRamBrandModel() => "";
        public IReadOnlyDictionary<string, StorageComponent> GetStorageComponents(bool includeSmart = true) => new Dictionary<string, StorageComponent>();
        public IReadOnlyList<string> GetStoragePartitions() => Array.Empty<string>();
        public IReadOnlyList<StorageDriveInfo> GetStorageInfo() => Array.Empty<StorageDriveInfo>();
        public string GetStorageBrandModel() => "";
        public IReadOnlyList<HardwareSensor> GetMotherboardSensors() => Array.Empty<HardwareSensor>();
        public string GetMotherboardModel() => "";
        public SensorExtras GetSensorExtras() => new();
        public string GetOsVersion() => "";
        public void SetPollingRate(int pollingRate) { }
        public Task ReadyAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);

    private async Task<WingmanConfirmRequest> NextPromptAsync()
    {
        Assert.True(await _opened.WaitAsync(TimeSpan.FromSeconds(10)));
        return Assert.IsType<WingmanConfirmRequest>(_gate.Current);
    }

    [Fact]
    public async Task Turning_off_prompts_with_the_guard_kind_and_applies_only_on_approval()
    {
        var run = _tool.ExecuteAsync(Args(new { enabled = false }), CancellationToken.None);
        var prompt = await NextPromptAsync();

        Assert.Equal("thermal-guard-off", prompt.Kind);
        Assert.Equal("set_thermal_guard", prompt.Tool);
        Assert.True(_guard.GetState().Enabled);

        Assert.True(_gate.Answer(prompt.Id, approve: true));
        var result = await run;

        Assert.False(result.IsError);
        Assert.False(_guard.GetState().Enabled);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Declined_leaves_the_guard_on_and_says_so()
    {
        var run = _tool.ExecuteAsync(Args(new { enabled = false }), CancellationToken.None);
        var prompt = await NextPromptAsync();
        _gate.Answer(prompt.Id, approve: false);

        var result = await run;

        Assert.True(result.IsError);
        Assert.Contains("declined", result.Text);
        Assert.Contains("Nothing was changed", result.Text);
        Assert.True(_guard.GetState().Enabled);
    }

    [Fact]
    public async Task Timed_out_prompt_leaves_the_guard_on()
    {
        var tool = new SetThermalGuardTool(_guard, new FeatureGates(_store), new WingmanConfirmGate(null, TimeSpan.FromMilliseconds(50)), new WingmanAuthoringGate());

        var result = await tool.ExecuteAsync(Args(new { enabled = false }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("did not answer in time", result.Text);
        Assert.True(_guard.GetState().Enabled);
    }

    [Fact]
    public async Task Turning_on_applies_without_a_prompt()
    {
        _guard.SetConfig(new SetThermalGuardConfigBody { Enabled = false });

        var on = await _tool.ExecuteAsync(Args(new { enabled = true }), CancellationToken.None);

        Assert.False(on.IsError);
        Assert.True(_guard.GetState().Enabled);
        Assert.Equal(0, _opened.CurrentCount);
    }

    [Fact]
    public async Task Raising_the_limit_prompts_with_from_and_to_and_applies_only_on_approval()
    {
        var run = _tool.ExecuteAsync(Args(new { limitC = 100 }), CancellationToken.None);
        var prompt = await NextPromptAsync();

        Assert.Equal("thermal-guard-limit", prompt.Kind);
        Assert.Equal("set_thermal_guard", prompt.Tool);
        Assert.Equal(90, prompt.FromC);
        Assert.Equal(100, prompt.ToC);
        Assert.Null(_guard.GetState().LimitOverrideC);

        _gate.Answer(prompt.Id, approve: true);
        var result = await run;

        Assert.False(result.IsError);
        Assert.Equal(100, _guard.GetState().LimitOverrideC);
    }

    [Fact]
    public async Task Raise_is_prompted_with_the_clamped_value_not_the_requested_one()
    {
        var run = _tool.ExecuteAsync(Args(new { limitC = 500 }), CancellationToken.None);
        var prompt = await NextPromptAsync();

        Assert.Equal(ThermalLimits.UserMaxC, prompt.ToC);
        _gate.Answer(prompt.Id, approve: true);
        await run;
        Assert.Equal(ThermalLimits.UserMaxC, _guard.GetState().LimitOverrideC);
    }

    [Fact]
    public async Task Declined_raise_changes_nothing()
    {
        var run = _tool.ExecuteAsync(Args(new { limitC = 100 }), CancellationToken.None);
        var prompt = await NextPromptAsync();
        _gate.Answer(prompt.Id, approve: false);

        var result = await run;

        Assert.True(result.IsError);
        Assert.Contains("declined raising the thermal guard limit. Nothing was changed", result.Text);
        Assert.Null(_guard.GetState().LimitOverrideC);
    }

    [Fact]
    public async Task Timed_out_raise_changes_nothing()
    {
        var tool = new SetThermalGuardTool(_guard, new FeatureGates(_store), new WingmanConfirmGate(null, TimeSpan.FromMilliseconds(50)), new WingmanAuthoringGate());

        var result = await tool.ExecuteAsync(Args(new { limitC = 100 }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("did not answer in time", result.Text);
        Assert.Null(_guard.GetState().LimitOverrideC);
    }

    [Fact]
    public async Task Lowering_and_equal_limits_do_not_prompt()
    {
        _guard.SetConfig(new SetThermalGuardConfigBody { LimitOverrideC = 100 });

        var lower = await _tool.ExecuteAsync(Args(new { limitC = 95 }), CancellationToken.None);
        var equal = await _tool.ExecuteAsync(Args(new { limitC = 95 }), CancellationToken.None);
        var auto = await _tool.ExecuteAsync(Args(new { autoLimit = true }), CancellationToken.None);

        Assert.False(lower.IsError);
        Assert.False(equal.IsError);
        Assert.False(auto.IsError);
        Assert.Null(_guard.GetState().LimitOverrideC);
        Assert.Equal(0, _opened.CurrentCount);
    }

    [Fact]
    public async Task AutoLimit_prompts_only_when_the_detected_limit_is_higher()
    {
        RebuildWithDetected100AndLimit90();

        var run = _tool.ExecuteAsync(Args(new { autoLimit = true }), CancellationToken.None);
        var prompt = await NextPromptAsync();

        Assert.Equal("thermal-guard-limit", prompt.Kind);
        Assert.Equal(90, prompt.FromC);
        Assert.Equal(100, prompt.ToC);
        Assert.Equal(90, _guard.GetState().LimitOverrideC);
        _gate.Answer(prompt.Id, approve: true);
        Assert.False((await run).IsError);
        Assert.Null(_guard.GetState().LimitOverrideC);
    }

    [Fact]
    public async Task Off_with_a_limit_change_is_refused_without_a_prompt()
    {
        var withLimit = await _tool.ExecuteAsync(Args(new { enabled = false, limitC = 95 }), CancellationToken.None);
        var withAuto = await _tool.ExecuteAsync(Args(new { enabled = false, autoLimit = true }), CancellationToken.None);

        Assert.True(withLimit.IsError);
        Assert.True(withAuto.IsError);
        Assert.Contains("one at a time", withLimit.Text);
        Assert.Equal(0, _opened.CurrentCount);
        Assert.True(_guard.GetState().Enabled);
    }

    [Fact]
    public async Task Declined_raise_with_enabled_true_applies_nothing()
    {
        _guard.SetConfig(new SetThermalGuardConfigBody { Enabled = false });
        var run = _tool.ExecuteAsync(Args(new { enabled = true, limitC = 100 }), CancellationToken.None);
        var prompt = await NextPromptAsync();
        _gate.Answer(prompt.Id, approve: false);

        var result = await run;

        Assert.True(result.IsError);
        Assert.False(_guard.GetState().Enabled);
        Assert.Null(_guard.GetState().LimitOverrideC);
    }

    [Fact]
    public async Task Detection_not_resolved_returns_the_detecting_error_without_a_prompt()
    {
        Rebuild(new UnresolvedSensors());

        var result = await _tool.ExecuteAsync(Args(new { limitC = 100 }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("Still detecting", result.Text);
        Assert.Equal(0, _opened.CurrentCount);
    }

    private sealed class UnresolvedSensors : ISensorProvider
    {
        public float? GetCpuTjMaxC() => null;
        public string GetCpuModel() => "";
        public string GetCpuModelCached() => "";
        public IReadOnlyList<HardwareSensor> GetCpuSensors() => Array.Empty<HardwareSensor>();
        public (bool Healthy, float DistanceToTJMax) GetCpuHealth() => (true, 0f);
        public IReadOnlyList<string> GetGpuModels() => Array.Empty<string>();
        public IReadOnlyList<HardwareSensor> GetGpuSensors() => Array.Empty<HardwareSensor>();
        public IReadOnlyList<GpuReadout> GetGpus() => Array.Empty<GpuReadout>();
        public IReadOnlyList<HardwareSensor> GetMemorySensors() => Array.Empty<HardwareSensor>();
        public string GetMemoryTotalFormatted() => "";
        public string GetRamBrandModel() => "";
        public IReadOnlyDictionary<string, StorageComponent> GetStorageComponents(bool includeSmart = true) => new Dictionary<string, StorageComponent>();
        public IReadOnlyList<string> GetStoragePartitions() => Array.Empty<string>();
        public IReadOnlyList<StorageDriveInfo> GetStorageInfo() => Array.Empty<StorageDriveInfo>();
        public string GetStorageBrandModel() => "";
        public IReadOnlyList<HardwareSensor> GetMotherboardSensors() => Array.Empty<HardwareSensor>();
        public string GetMotherboardModel() => "";
        public SensorExtras GetSensorExtras() => new();
        public string GetOsVersion() => "";
        public void SetPollingRate(int pollingRate) { }
        public Task ReadyAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    [Theory]
    [InlineData("{\"enabled\":false}")]
    [InlineData("{\"enabled\":true}")]
    [InlineData("{\"limitC\":100}")]
    [InlineData("{\"autoLimit\":true}")]
    public async Task AllowCooling_off_refuses_every_form_through_the_registry_without_a_prompt(string json)
    {
        _store.Update(s => s.AiIntegration.AllowCooling = false);
        var registry = new McpToolRegistry(new IMcpTool[] { _tool }, _store, new LoggingMcpAuditSink());
        using var doc = JsonDocument.Parse(json);

        var result = await registry.CallAsync(_tool, doc.RootElement.Clone(), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("turned off", result.Text);
        Assert.Equal(0, _opened.CurrentCount);
        Assert.True(_guard.GetState().Enabled);
        Assert.Null(_guard.GetState().LimitOverrideC);
    }

    [Fact]
    public async Task Turning_off_an_already_off_guard_does_not_prompt()
    {
        _guard.SetConfig(new SetThermalGuardConfigBody { Enabled = false });

        var result = await _tool.ExecuteAsync(Args(new { enabled = false }), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(0, _opened.CurrentCount);
        Assert.False(_guard.GetState().Enabled);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"limitC\":80,\"autoLimit\":true}")]
    public async Task Missing_or_conflicting_arguments_are_refused_without_a_prompt(string json)
    {
        using var doc = JsonDocument.Parse(json);

        var result = await _tool.ExecuteAsync(doc.RootElement.Clone(), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal(0, _opened.CurrentCount);
        Assert.True(_guard.GetState().Enabled);
    }

    [Fact]
    public async Task Cooling_feature_off_refuses_without_a_prompt()
    {
        _store.Update(s => s.Features.Cooling = false);

        var result = await _tool.ExecuteAsync(Args(new { enabled = false }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("Cooling is disabled", result.Text);
        Assert.Equal(0, _opened.CurrentCount);
    }

    [Fact]
    public async Task Ending_full_speed_with_nothing_active_says_so_and_asks_nothing()
    {
        var result = await _tool.ExecuteAsync(Args(new { endFullSpeed = true }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("Nothing to restore", result.Text);
        Assert.Equal(0, _opened.CurrentCount);
    }

    [Fact]
    public async Task Acknowledging_an_ended_trip_marks_it_and_an_active_trip_is_refused()
    {
        _store.Update(s => s.Cooling.LastThermalTrip = new ThermalGuardTripRecord { AtUtcMs = 1, PeakC = 99, Reason = "limit" });
        var active = await _tool.ExecuteAsync(Args(new { acknowledgeTrip = true }), CancellationToken.None);
        Assert.True(active.IsError);
        Assert.Contains("still active", active.Text);

        _store.Update(s => s.Cooling.LastThermalTrip!.EndedAtUtcMs = 2);
        var ended = await _tool.ExecuteAsync(Args(new { acknowledgeTrip = true }), CancellationToken.None);

        Assert.False(ended.IsError, ended.Text);
        Assert.NotNull(_store.Load().Cooling.LastThermalTrip!.AcknowledgedAtUtcMs);
    }

    [Theory]
    [InlineData("{\"enabled\":\"false\"}", "enabled takes a JSON boolean (true or false), not the text \"false\"")]
    [InlineData("{\"endFullSpeed\":\"true\"}", "endFullSpeed takes a JSON boolean (true or false), not the text \"true\"")]
    [InlineData("{\"acknowledgeTrip\":1}", "acknowledgeTrip takes a JSON boolean (true or false), not the number 1")]
    [InlineData("{\"limitC\":\"90\"}", "limitC takes a JSON number, not the text \"90\"")]
    public async Task A_wrong_kind_is_refused_naming_both_kinds_with_no_prompt_and_no_change(string json, string message)
    {
        var before = _guard.GetState().Enabled;
        var limitBefore = _guard.GetState().LimitC;

        var result = await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains(message, result.Text);
        Assert.Equal(0, _opened.CurrentCount);
        Assert.Null(_gate.Current);
        Assert.Equal(before, _guard.GetState().Enabled);
        Assert.Equal(limitBefore, _guard.GetState().LimitC);
    }

    [Theory]
    [InlineData("{\"enabled\":null}", "enabled takes a JSON boolean (true or false), not null")]
    [InlineData("{\"limitC\":null}", "limitC takes a JSON number, not null")]
    public async Task A_null_typed_field_is_refused(string json, string message)
    {
        var result = await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains(message, result.Text);
    }

    [Fact]
    public void The_schema_types_every_argument()
    {
        using var schema = JsonDocument.Parse(_tool.InputSchemaJson);
        var props = schema.RootElement.GetProperty("properties");
        Assert.Equal("boolean", props.GetProperty("enabled").GetProperty("type").GetString());
        Assert.Equal("number", props.GetProperty("limitC").GetProperty("type").GetString());
        Assert.Equal("boolean", props.GetProperty("endFullSpeed").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("{\"endFullSpeed\":true,\"enabled\":true}")]
    [InlineData("{\"endFullSpeed\":true,\"limitC\":90}")]
    [InlineData("{\"acknowledgeTrip\":true,\"autoLimit\":true}")]
    [InlineData("{\"acknowledgeTrip\":true,\"endFullSpeed\":true}")]
    public async Task Ending_full_speed_and_acknowledging_are_sent_alone(string json)
    {
        var result = await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("alone", result.Text);
    }

    [Fact]
    public async Task Ending_full_speed_is_refused_while_cooling_is_disabled()
    {
        _store.Update(s => s.Features.Cooling = false);

        var result = await _tool.ExecuteAsync(Args(new { endFullSpeed = true }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("Cooling is disabled", result.Text);
    }

    [Fact]
    public void Prompt_serializes_kind_and_only_the_limit_kind_carries_from_and_to()
    {
        static JsonElement Confirm(WingmanConfirmRequest r)
        {
            var json = JsonSerializer.Serialize(new WingmanConfirmResponse { Confirm = r }, AppJsonContext.Default.WingmanConfirmResponse);
            return JsonDocument.Parse(json).RootElement.GetProperty("confirm").Clone();
        }

        var off = Confirm(new WingmanConfirmRequest { Kind = "thermal-guard-off", Tool = "set_thermal_guard" });
        var end = Confirm(new WingmanConfirmRequest { Kind = "end-process", Tool = "end_process", Name = "x" });
        var limit = Confirm(new WingmanConfirmRequest { Kind = "thermal-guard-limit", Tool = "set_thermal_guard", FromC = 90, ToC = 100 });

        Assert.Equal("thermal-guard-off", off.GetProperty("kind").GetString());
        Assert.False(off.TryGetProperty("fromC", out _) || off.TryGetProperty("toC", out _));
        Assert.False(end.TryGetProperty("fromC", out _) || end.TryGetProperty("toC", out _));
        Assert.Equal("thermal-guard-limit", limit.GetProperty("kind").GetString());
        Assert.Equal(90, limit.GetProperty("fromC").GetDouble());
        Assert.Equal(100, limit.GetProperty("toC").GetDouble());
    }
}
