using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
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
    private readonly ThermalGuardController _guard;
    private readonly WingmanConfirmGate _gate;
    private readonly SemaphoreSlim _opened = new(0);
    private readonly SetThermalGuardTool _tool;

    public SetThermalGuardToolTests() : this(TimeSpan.FromSeconds(30))
    {
    }

    private SetThermalGuardToolTests(TimeSpan timeout)
    {
        Directory.CreateDirectory(_dir);
        _store = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        _store.Update(s => s.FeaturesOnboardingCompleted = true);
        _guard = new ThermalGuardController(new Fans(), _store, new MultiplexHub());
        _gate = new WingmanConfirmGate(() => { if (_gate!.Current is not null) _opened.Release(); }, timeout);
        _tool = new SetThermalGuardTool(_guard, new FeatureGates(_store), _gate, new WingmanAuthoringGate());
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
    public async Task Turning_on_and_limit_changes_apply_without_a_prompt()
    {
        _guard.SetConfig(new SetThermalGuardConfigBody { Enabled = false });

        var on = await _tool.ExecuteAsync(Args(new { enabled = true }), CancellationToken.None);
        var limit = await _tool.ExecuteAsync(Args(new { limitC = 85 }), CancellationToken.None);
        var overridden = _guard.GetState().LimitOverrideC;
        var auto = await _tool.ExecuteAsync(Args(new { autoLimit = true }), CancellationToken.None);

        Assert.False(on.IsError);
        Assert.False(limit.IsError);
        Assert.False(auto.IsError);
        Assert.True(_guard.GetState().Enabled);
        Assert.NotNull(overridden);
        Assert.Null(_guard.GetState().LimitOverrideC);
        Assert.Null(_gate.Current);
        Assert.Equal(0, _opened.CurrentCount);
    }

    [Fact]
    public async Task Turning_off_an_already_off_guard_does_not_prompt()
    {
        _guard.SetConfig(new SetThermalGuardConfigBody { Enabled = false });

        var result = await _tool.ExecuteAsync(Args(new { enabled = false }), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(0, _opened.CurrentCount);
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
    public void Prompt_serializes_its_kind()
    {
        var json = JsonSerializer.Serialize(
            new WingmanConfirmResponse { Confirm = new WingmanConfirmRequest { Kind = "thermal-guard-off", Tool = "set_thermal_guard" } },
            AppJsonContext.Default.WingmanConfirmResponse);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("thermal-guard-off", doc.RootElement.GetProperty("confirm").GetProperty("kind").GetString());
    }
}
