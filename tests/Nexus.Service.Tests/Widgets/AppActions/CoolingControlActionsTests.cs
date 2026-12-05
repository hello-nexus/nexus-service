using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>
/// The cooling writes an app can make, and the safety Nexus keeps in charge of them: the duty each
/// provider will accept (its pump and fan minimums) and the thermal guard, which the curve engine
/// applies on every tick to whatever manual duty is stored. The engine tests drive the real
/// <see cref="CurveEngine"/> and <see cref="ThermalGuardController"/> against a fake fan provider;
/// the minimum test drives the real Commander Core provider against a fake transport. Nothing
/// here touches hardware.
/// </summary>
public class CoolingControlActionsTests
{
    private sealed class Fans : IFanControlProvider
    {
        public readonly List<FanChannel> Channels = new()
        {
            new FanChannel { Id = "f1", Name = "Fan 1" },
            new FanChannel { Id = "f2", Name = "Fan 2" },
        };
        public float CpuTemp = 40f;
        public bool ClampsToPumpFloor;
        public readonly List<(string Id, int Duty)> Driven = new();
        public readonly List<(string Id, int Duty)> Set = new();
        public readonly List<string> Released = new();

        public IReadOnlyList<FanChannel> GetFanChannels() => Channels;
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() =>
            new[] { new TemperatureSource { Id = "cpu", Name = "Core (Tctl/Tdie)", Category = "CPU", Value = CpuTemp } };
        public float? ReadTemperature(string sensorId) => CpuTemp;
        public int SetFanSpeed(string channelId, int dutyPercent)
        {
            // Clamps to the range only, like the board provider; a cooler's own pump minimum applies only where a test opts in.
            var floor = ClampsToPumpFloor && Channels.FirstOrDefault(c => c.Id == channelId) is { Kind: FanKinds.Pump, MinDuty: { } m } ? m : 0;
            var landed = System.Math.Max(dutyPercent, floor);
            Set.Add((channelId, dutyPercent));
            return landed;
        }
        public void DriveFanSpeed(string channelId, int dutyPercent) => Driven.Add((channelId, dutyPercent));
        public void ReleaseFan(string channelId) => Released.Add(channelId);
        public void ReleaseAll() { }
        public bool ReleaseRestoresHardwareControl(string channelId) => true;
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FanCalibration>>(new List<FanCalibration>());
    }

    private sealed class Rig
    {
        public Fans Fans { get; } = new();
        public InMemoryConfigStore Store { get; }
        public MultiplexHub Hub { get; } = new();
        public long[] Clock { get; } = { 1_000_000 };
        public CurveEngine Engine { get; }
        public ThermalGuardController Guard { get; }
        public AppActionRegistry Registry { get; } = new();
        public IServiceProvider Services { get; }

        public Rig(bool withEngine = true, IFanControlProvider? fans = null, InMemoryConfigStore? store = null, int waitMs = 200)
        {
            Store = store ?? new InMemoryConfigStore();
            var guard = new ThermalGuardController(Fans, Store, Hub) { MonotonicMs = () => Clock[0] };
            Guard = guard;
            Engine = new CurveEngine(Fans, Store, Hub, new FeatureGates(Store), guard) { Clock = () => Clock[0], ExternalWriteWaitMs = waitMs };
            CoolingActions.RegisterAll(Registry);
            var services = new ServiceCollection()
                .AddSingleton(fans ?? Fans)
                .AddSingleton<IConfigStore>(Store)
                .AddSingleton(Hub)
                .AddSingleton(new FeatureGates(Store));
            if (withEngine)
            {
                services.AddSingleton(Engine);
            }
            Services = services.BuildServiceProvider();
        }

        public Task<JsonElement?> Run(string action, string? args = null) => Call(Registry, Services, action, args);

        // Ticks once a second, as the engine does.
        public void Tick(int count = 1)
        {
            for (var i = 0; i < count; i++)
            {
                Clock[0] += 1000;
                Engine.Tick();
            }
        }
    }

    private static bool Ok(JsonElement? r) => r!.Value.GetProperty("ok").GetBoolean();

    private static string? Message(JsonElement? r) =>
        r!.Value.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;

    private static CurveDocument Flat(string output, int speed) => new()
    {
        Id = "c-" + output,
        Name = "c-" + output,
        Type = "Flat",
        Input = new CurveInputDocument { Id = "cpu", Type = "Temperature" },
        Outputs = { new CurveOutputDocument { Id = output, Type = "Fan" } },
        Flat = new FlatCurveData { Speed = speed },
    };

    [Fact]
    public async Task Profiles_lists_the_built_in_profiles_and_the_active_one()
    {
        var rig = new Rig();
        rig.Store.Update(s => s.Cooling.ActivePreset = "balanced");

        var result = await rig.Run("cooling.profiles");

        var names = result!.Value.GetProperty("profiles").EnumerateArray().Select(p => p.GetProperty("name").GetString()).ToArray();
        Assert.Equal(new[] { "off", "silent", "balanced", "turbo", "max", "custom" }, names);
        Assert.Equal("balanced", result.Value.GetProperty("active").GetString());
    }

    [Theory]
    [InlineData("max", "max")]
    [InlineData("MAX", "max")]
    [InlineData("auto", "off")]
    public async Task Apply_profile_runs_the_profile_apply_the_deck_runs(string asked, string applied)
    {
        var rig = new Rig();

        var result = await rig.Run("cooling.applyProfile", $"{{\"name\":\"{asked}\"}}");

        Assert.True(Ok(result));
        Assert.Equal(applied, result!.Value.GetProperty("applied").GetString());
        Assert.Equal(applied, rig.Store.Load().Cooling.ActivePreset);
    }

    [Theory]
    [InlineData("{\"name\":\"turbo9\"}", "unknown profile")]
    [InlineData("{}", "missing name")]
    [InlineData("{\"name\":7}", "missing name")]
    public async Task Apply_profile_rejects_a_bad_name_without_touching_the_fans(string args, string message)
    {
        var rig = new Rig();
        var before = rig.Store.Load().Cooling.ActivePreset;

        var result = await rig.Run("cooling.applyProfile", args);

        Assert.False(Ok(result));
        Assert.Equal(message, Message(result));
        Assert.Equal(before, rig.Store.Load().Cooling.ActivePreset);
        Assert.Empty(rig.Fans.Released);
    }

    [Fact]
    public async Task Writes_are_refused_while_cooling_is_turned_off_in_settings()
    {
        var rig = new Rig();
        rig.Store.Update(s => s.Features.Cooling = false);

        foreach (var (action, args) in new[]
        {
            ("cooling.applyProfile", "{\"name\":\"max\"}"),
            ("cooling.applyPreset", "{\"id\":\"p\"}"),
            ("cooling.setFanSpeed", "{\"channel\":\"f1\",\"percent\":50}"),
            ("cooling.releaseFan", "{\"channel\":\"f1\"}"),
        })
        {
            var result = await rig.Run(action, args);
            Assert.False(Ok(result), action);
            Assert.Equal("cooling disabled", Message(result));
        }
        Assert.Empty(rig.Fans.Set);
        Assert.Empty(rig.Fans.Released);
    }

    [Fact]
    public async Task Presets_lists_the_saved_presets_and_applying_one_activates_it()
    {
        var rig = new Rig();
        rig.Store.Update(s => s.Cooling.Presets.Add(new CoolingPreset { Id = "night", Name = "Night", Mode = "silent" }));

        var list = await rig.Run("cooling.presets");
        var applied = await rig.Run("cooling.applyPreset", "{\"id\":\"night\"}");

        var preset = list!.Value.GetProperty("presets")[0];
        Assert.Equal("night", preset.GetProperty("id").GetString());
        Assert.Equal("silent", preset.GetProperty("mode").GetString());
        Assert.True(Ok(applied));
        Assert.Equal("night", rig.Store.Load().Cooling.ActivePresetId);
        Assert.Equal("silent", rig.Store.Load().Cooling.ActivePreset);
    }

    [Theory]
    [InlineData("{\"id\":\"nope\"}", "unknown preset")]
    [InlineData("{}", "missing id")]
    public async Task Apply_preset_rejects_a_bad_id(string args, string message)
    {
        var rig = new Rig();

        var result = await rig.Run("cooling.applyPreset", args);

        Assert.False(Ok(result));
        Assert.Equal(message, Message(result));
        Assert.Null(rig.Store.Load().Cooling.ActivePresetId);
    }

    [Theory]
    [InlineData("{\"percent\":50}", "missing channel")]
    [InlineData("{\"channel\":\"f1\"}", "percent must be a number from 0 to 100")]
    [InlineData("{\"channel\":\"f1\",\"percent\":\"50\"}", "percent must be a number from 0 to 100")]
    [InlineData("{\"channel\":\"f1\",\"percent\":-1}", "percent must be a number from 0 to 100")]
    [InlineData("{\"channel\":\"f1\",\"percent\":100.5}", "percent must be a number from 0 to 100")]
    [InlineData("{\"channel\":\"f1\",\"percent\":1e999}", "percent must be a number from 0 to 100")]
    [InlineData("{\"channel\":\"ghost\",\"percent\":50}", "unknown fan channel")]
    public async Task Set_fan_speed_rejects_bad_arguments_before_any_write(string args, string message)
    {
        var rig = new Rig();

        var result = await rig.Run("cooling.setFanSpeed", args);

        Assert.False(Ok(result));
        Assert.Equal(message, Message(result));
        Assert.Empty(rig.Fans.Set);
        Assert.Empty(rig.Store.Load().Cooling.ManualSpeeds);
    }

    [Fact]
    public async Task Set_fan_speed_holds_the_fan_manually_and_detaches_it_from_its_curve()
    {
        var rig = new Rig();
        rig.Store.Update(s => s.Cooling.Curves.Add(Flat("f1", 30)));

        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f1\",\"percent\":62.4}");

        Assert.True(Ok(result));
        Assert.Equal(62, result!.Value.GetProperty("percent").GetInt32());
        Assert.Equal(FanModes.Manual, result.Value.GetProperty("mode").GetString());
        Assert.Equal(("f1", 62), Assert.Single(rig.Fans.Set));
        Assert.Equal(62, rig.Store.Load().Cooling.ManualSpeeds["f1"]);
        Assert.Empty(rig.Store.Load().Cooling.Curves.SelectMany(c => c.Outputs));
    }

    [Fact]
    public async Task Set_fan_speed_is_refused_for_a_fan_the_user_took_out_of_nexus_control()
    {
        var rig = new Rig();
        rig.Store.Update(s => s.Cooling.UncontrolledFanChannels = new List<string> { "f1" });

        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f1\",\"percent\":50}");

        Assert.False(Ok(result));
        Assert.Equal("this fan is not under Nexus control", Message(result));
        Assert.Empty(rig.Fans.Set);
        Assert.Empty(rig.Store.Load().Cooling.ManualSpeeds);
    }

    [Fact]
    public async Task Set_fan_speed_is_refused_for_a_telemetry_only_channel()
    {
        var rig = new Rig();
        rig.Fans.Channels.Add(new FanChannel { Id = "ro", Name = "Pump", ReadOnly = true });

        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"ro\",\"percent\":50}");

        Assert.False(Ok(result));
        Assert.Equal("this channel is read-only", Message(result));
        Assert.Empty(rig.Fans.Set);
    }

    [Fact]
    public async Task Release_fan_hands_the_fan_back_and_drops_its_manual_duty()
    {
        var rig = new Rig();
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":40}");

        var result = await rig.Run("cooling.releaseFan", "{\"channel\":\"f2\"}");

        Assert.True(Ok(result));
        Assert.Equal(new[] { "f2" }, rig.Fans.Released);
        Assert.False(rig.Store.Load().Cooling.ManualSpeeds.ContainsKey("f2"));
        Assert.False(Ok(await rig.Run("cooling.releaseFan", "{\"channel\":\"ghost\"}")));
    }

    [Fact]
    public async Task A_write_announces_the_cooling_topic()
    {
        var rig = new Rig();
        var announced = 0;
        rig.Hub.OnBroadcastForTest += (topic, _) => { if (topic == PanelTopics.Cooling) announced++; };
        using var sub = rig.Hub.AddTestSubscription(PanelTopics.Cooling);

        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f1\",\"percent\":50}");
        await rig.Run("cooling.applyProfile", "{\"name\":\"silent\"}");

        Assert.Equal(2, announced);
    }

    // ---- Safety: the minimums ----

    private sealed class CoreSource : CommanderCoreCoolingProvider.ISource
    {
        public IReadOnlyList<CommanderCoreCoolingProvider.Endpoint> Endpoints() =>
            new[] { new CommanderCoreCoolingProvider.Endpoint("openrgb-l-HID__a", "Corsair Commander Core", 3) };
    }

    private sealed class CoreTransport : INexusCoolingTransport
    {
        public List<List<(int Channel, int Duty)>> Writes { get; } = new();

        public Task<NexusCoolingStatusResult> GetCoolingStatusAsync(int address, CancellationToken ct = default)
        {
            var channels = new List<CommanderCoreChannel>
            {
                new(true, 2357, null), new(true, 918, null), new(true, 903, null), new(true, 501, null),
                new(false, 0, null), new(false, 0, null), new(false, 0, null),
            };
            var status = new CommanderCoreStatus(true, 0x0C1C, 100, channels, new[] { new CommanderCoreTemperature(true, 27.5f) });
            return Task.FromResult(new NexusCoolingStatusResult(NexusCoolingOutcome.Ok, status));
        }

        public Task<NexusCoolingOutcome> SetCoolingDutiesAsync(int address, IReadOnlyList<(int Channel, int Duty)> duties, CancellationToken ct = default)
        {
            Writes.Add(duties.ToList());
            return Task.FromResult(NexusCoolingOutcome.Ok);
        }
    }

    [Fact]
    public async Task An_app_cannot_set_a_pump_below_its_floor_and_is_told_what_landed()
    {
        var transport = new CoreTransport();
        var store = new InMemoryConfigStore();
        var provider = new CommanderCoreCoolingProvider(new CoreSource(), transport, store, () => new DateTime(2026, 10, 22, 12, 0, 0, DateTimeKind.Utc));
        await provider.PollOnceAsync(CancellationToken.None);
        var pump = provider.GetFanChannels().Single(c => c.Kind == FanKinds.Pump);
        var rig = new Rig(fans: provider, store: store);

        var result = await rig.Run("cooling.setFanSpeed", $"{{\"channel\":\"{pump.Id}\",\"percent\":5}}");
        await provider.PollOnceAsync(CancellationToken.None);

        Assert.True(Ok(result));
        Assert.Equal(50, result!.Value.GetProperty("percent").GetInt32());
        Assert.Equal("the device adjusted this speed", Message(result));
        Assert.Equal(50, rig.Store.Load().Cooling.ManualSpeeds[pump.Id]);
        Assert.Equal((0, 50), Assert.Single(transport.Writes)[0]);
    }

    [Fact]
    public async Task A_duty_above_the_range_never_reaches_the_provider_even_past_the_action_check()
    {
        // The chokepoint clamps independently of the action's own range check.
        Assert.Equal(100, CoolingSafety.ClampDuty(250));
        Assert.Equal(0, CoolingSafety.ClampDuty(-5));
        var rig = new Rig();

        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f1\",\"percent\":101}");

        Assert.False(Ok(result));
        Assert.Empty(rig.Fans.Set);
    }

    // ---- Safety: the thermal guard ----

    // Holds a temperature past the default limit, one tick per second, until the limit trip fires.
    private static void Trip(Rig rig)
    {
        rig.Fans.CpuTemp = 99f;
        rig.Engine.Tick();
        rig.Tick(5);
    }

    [Fact]
    public async Task During_a_trip_no_app_write_reaches_the_fan_below_the_guards_duty()
    {
        var rig = new Rig();
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Tick();
        Trip(rig);
        Assert.Equal(("f2", 100), rig.Fans.Driven.Last(d => d.Id == "f2"));
        var setBefore = rig.Fans.Set.Count;
        var drivenBefore = rig.Fans.Driven.Count;

        // An app looping a zero speed in the middle of the trip, with ticks in between.
        JsonElement? last = null;
        for (var i = 0; i < 20; i++)
        {
            last = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":0}");
            if (i % 5 == 4)
            {
                rig.Tick();
            }
        }

        // Nothing was set, and every duty driven since the trip is the guard's.
        Assert.Equal(setBefore, rig.Fans.Set.Count);
        Assert.All(rig.Fans.Driven.Skip(drivenBefore).Where(d => d.Id == "f2"), d => Assert.Equal(100, d.Duty));
        Assert.True(Ok(last));
        Assert.Equal(100, last!.Value.GetProperty("percent").GetInt32());
        Assert.Contains("thermal protection", Message(last));
        // The app's own speed is what is stored.
        Assert.Equal(0, rig.Store.Load().Cooling.ManualSpeeds["f2"]);
    }

    [Fact]
    public async Task After_the_trip_the_apps_stored_speed_is_restored()
    {
        var rig = new Rig();
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Tick();
        Trip(rig);
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":5}");

        rig.Fans.CpuTemp = 40f;
        rig.Tick(70);

        Assert.Equal(5, rig.Store.Load().Cooling.ManualSpeeds["f2"]);
        Assert.Equal(("f2", 5), rig.Fans.Driven.Last(d => d.Id == "f2"));
    }

    [Fact]
    public async Task A_write_before_any_trip_is_set_as_asked_and_the_guard_still_wins_on_the_next_tick()
    {
        var rig = new Rig();
        rig.Tick();

        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        Assert.Null(Message(result));
        Assert.Equal(("f2", 30), rig.Fans.Set.Last());

        Trip(rig);
        Assert.Equal(("f2", 100), rig.Fans.Driven.Last(d => d.Id == "f2"));
    }

    [Fact]
    public async Task During_a_trip_releasing_a_fan_does_not_stop_the_guard_driving_it()
    {
        var rig = new Rig();
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Tick();
        Trip(rig);

        await rig.Run("cooling.releaseFan", "{\"channel\":\"f2\"}");
        rig.Tick(2);

        Assert.Equal(("f2", 100), rig.Fans.Driven.Last(d => d.Id == "f2"));
    }

    [Fact]
    public async Task While_readings_are_stale_the_last_guard_plan_still_holds_a_trip()
    {
        var rig = new Rig();
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Tick();
        Trip(rig);
        // The walk stops delivering: every later tick returns before it reaches the guard.
        rig.Guard.ReadingsFresh = () => false;
        rig.Tick(3);
        var setBefore = rig.Fans.Set.Count;

        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":0}");

        Assert.Equal(setBefore, rig.Fans.Set.Count);
        Assert.Equal(("f2", 100), rig.Fans.Driven.Last());
        Assert.Equal(100, result!.Value.GetProperty("percent").GetInt32());
        Assert.Contains("thermal protection", Message(result));
    }

    [Fact]
    public async Task While_the_watchdogs_cooling_mode_drives_the_fans_a_write_is_full_speed_but_a_gpu_fan_is_written_as_asked()
    {
        var rig = new Rig();
        rig.Fans.Channels.Add(new FanChannel { Id = "g1", Name = "GPU Fan", IsGpu = true });
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Fans.CpuTemp = 50f;
        rig.Tick();
        rig.Guard.TickCompleted();
        // The engine stops: the cool-case stall window passes and the watchdog drives cooling mode.
        rig.Guard.WatchdogCheck(rig.Clock[0] + 121_000);
        var setBefore = rig.Fans.Set.Count;

        var cpuFan = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":0}");
        var gpuFan = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"g1\",\"percent\":0}");

        Assert.Equal(100, cpuFan!.Value.GetProperty("percent").GetInt32());
        Assert.Contains("thermal protection", Message(cpuFan));
        Assert.Equal(("f2", 100), rig.Fans.Driven.Last(d => d.Id == "f2"));
        // Watchdog cooling mode never drives a GPU fan, so its write goes out as asked.
        Assert.Equal(("g1", 0), rig.Fans.Set.Last());
        Assert.Equal(setBefore + 1, rig.Fans.Set.Count);
        Assert.Null(Message(gpuFan));
    }

    [Fact]
    public async Task During_a_trip_a_channel_on_hardware_control_is_taken_to_full_speed_by_an_app_write()
    {
        var rig = new Rig();
        rig.Fans.Channels.Add(new FanChannel { Id = "hw", Name = "Wireless Fan", Mode = FanModes.Auto });
        // Some Nexus-driven config, so the engine is not idle.
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Tick();
        Trip(rig);
        Assert.Equal(("hw", 100), rig.Fans.Driven.Last(d => d.Id == "hw"));
        var setBefore = rig.Fans.Set.Count;

        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"hw\",\"percent\":0}");

        Assert.Equal(setBefore, rig.Fans.Set.Count);
        Assert.Equal(("hw", 100), rig.Fans.Driven.Last());
        Assert.Equal(100, result!.Value.GetProperty("percent").GetInt32());
        Assert.Equal(0, rig.Store.Load().Cooling.ManualSpeeds["hw"]);
    }

    [Fact]
    public async Task During_a_trip_a_pump_the_guard_does_not_own_yet_never_runs_below_the_floor_for_a_tick()
    {
        var rig = new Rig();
        // A pump on hardware control is not in the guard's hardware set, and not Nexus-driven until this write.
        rig.Fans.Channels.Add(new FanChannel { Id = "pump", Name = "Pump", Kind = FanKinds.Pump });
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Tick();
        Trip(rig);
        var setBefore = rig.Fans.Set.Count;

        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"pump\",\"percent\":0}");

        Assert.Equal(setBefore, rig.Fans.Set.Count);
        Assert.Equal(("pump", 100), rig.Fans.Driven.Last());
        Assert.Equal(100, result!.Value.GetProperty("percent").GetInt32());
    }

    [Fact]
    public async Task A_held_pump_write_stores_the_duty_the_normal_path_would_have_stored()
    {
        var rig = new Rig();
        rig.Fans.ClampsToPumpFloor = true;
        rig.Fans.Channels.Add(new FanChannel { Id = "pump", Name = "Pump", Kind = FanKinds.Pump, MinDuty = 50 });
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"pump\",\"percent\":60}");
        rig.Tick();
        Trip(rig);

        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"pump\",\"percent\":10}");

        Assert.Equal(50, rig.Store.Load().Cooling.ManualSpeeds["pump"]);
    }

    [Fact]
    public async Task A_gpu_fan_handed_back_stores_the_latest_request_in_the_backup_the_resume_restores()
    {
        var rig = new Rig();
        rig.Fans.Channels.Add(new FanChannel { Id = "g1", Name = "GPU Fan", IsGpu = true });
        rig.Store.Update(s =>
        {
            s.Cooling.ManualSpeeds["g1"] = 40;
            s.Cooling.GpuManualBackup["g1"] = 40;
        });
        rig.Engine.SetLivePlanForTest(new GuardPlan { Output = GuardPlan.None.Output, GpuBlocked = { "g1" } });

        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"g1\",\"percent\":25}");

        Assert.Empty(rig.Fans.Set);
        Assert.Empty(rig.Fans.Driven);
        Assert.Contains("GPU driver", Message(result));
        Assert.DoesNotContain("faster", Message(result));
        Assert.Equal(25, rig.Store.Load().Cooling.GpuManualBackup["g1"]);

        rig.Guard.RestoreGpuManual(new[] { "g1" });
        Assert.Equal(25, rig.Store.Load().Cooling.ManualSpeeds["g1"]);
    }

    [Fact]
    public async Task A_write_gives_up_with_a_busy_answer_when_a_tick_does_not_finish()
    {
        var rig = new Rig();
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var stalled = Task.Run(() => rig.Engine.TryRunExclusiveAsync(() =>
        {
            entered.Set();
            return release.Wait(TimeSpan.FromSeconds(30));
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

        JsonElement? result;
        JsonElement? released;
        try
        {
            result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f1\",\"percent\":50}");
            released = await rig.Run("cooling.releaseFan", "{\"channel\":\"f1\"}");
        }
        finally
        {
            release.Set();
        }
        await stalled;

        Assert.False(Ok(result));
        Assert.Contains("busy", Message(result));
        Assert.False(Ok(released));
        Assert.Empty(rig.Fans.Set);
        Assert.Empty(rig.Fans.Released);
        Assert.True(Ok(await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f1\",\"percent\":50}")));
    }

    [Fact]
    public async Task Once_the_watchdog_reports_a_stall_a_write_is_refused_at_once_instead_of_waiting_for_the_tick()
    {
        var rig = new Rig(waitMs: 60_000);
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Fans.CpuTemp = 50f;
        rig.Tick();
        rig.Guard.TickCompleted();
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        // The stalled tick, holding the gate.
        var stalledTick = Task.Run(() => rig.Engine.TryRunExclusiveAsync(() =>
        {
            entered.Set();
            return release.Wait(TimeSpan.FromSeconds(30));
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
        rig.Clock[0] += 121_000;
        rig.Guard.WatchdogCheck(rig.Clock[0]);
        Assert.True(rig.Guard.EngineStalled);

        try
        {
            var refused = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f1\",\"percent\":50}").WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(Ok(refused));
            Assert.Contains("busy", Message(refused));
        }
        finally
        {
            release.Set();
        }
        await stalledTick;
    }

    [Fact]
    public async Task With_the_guard_switched_off_a_stale_plan_no_longer_holds_a_write()
    {
        var rig = new Rig();
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Tick();
        Trip(rig);
        rig.Guard.ReadingsFresh = () => false;
        rig.Tick();

        rig.Store.Update(s => s.Cooling.ThermalGuardEnabled = false);
        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":0}");

        Assert.Equal(("f2", 0), rig.Fans.Set.Last());
        Assert.Null(Message(result));
    }

    [Fact]
    public async Task A_channel_the_provider_no_longer_lists_is_treated_as_gpu_when_the_plan_names_it_and_left_alone_otherwise()
    {
        var rig = new Rig();
        rig.Engine.SetLivePlanForTest(new GuardPlan
        {
            Output = new ThermalGuardOutput(ThermalGuardStates.Floor, 60, false, false, false, false, null),
            GpuBlocked = { "gone-gpu" },
        });

        var blocked = await FanSpeedWrites.SetManualAsync("gone-gpu", 10, rig.Fans, rig.Store, rig.Engine);
        var other = await FanSpeedWrites.SetManualAsync("gone-other", 10, rig.Fans, rig.Store, rig.Engine);

        Assert.Equal(FanHold.DriverHeld, blocked.Hold);
        Assert.DoesNotContain(rig.Fans.Set, x => x.Id == "gone-gpu");
        // No channel to judge it by and no GPU entry: the request goes out unchanged, with no floor.
        Assert.Equal(FanHold.None, other.Hold);
        Assert.Equal(("gone-other", 10), rig.Fans.Set.Last());
    }

    [Fact]
    public async Task A_pump_whose_own_minimum_is_above_the_guards_floor_reports_the_device_not_the_guard()
    {
        var rig = new Rig();
        rig.Fans.ClampsToPumpFloor = true;
        rig.Fans.Channels.Add(new FanChannel { Id = "pump", Name = "Pump", Kind = FanKinds.Pump, MinDuty = 80 });
        rig.Engine.SetLivePlanForTest(new GuardPlan
        {
            Output = new ThermalGuardOutput(ThermalGuardStates.Floor, 60, false, false, false, false, null),
            Eligible = { "pump" },
        });

        var result = await rig.Run("cooling.setFanSpeed", "{\"channel\":\"pump\",\"percent\":10}");

        Assert.Equal(80, result!.Value.GetProperty("percent").GetInt32());
        Assert.Equal("the device adjusted this speed", Message(result));
        Assert.Equal(("pump", 60), rig.Fans.Set.Last());
        Assert.Empty(rig.Fans.Driven);
    }

    [Fact]
    public async Task A_guard_floor_is_applied_even_when_the_provider_clamps_only_to_the_range()
    {
        var rig = new Rig();
        rig.Fans.Channels.Add(new FanChannel { Id = "pump", Name = "Pump", Kind = FanKinds.Pump, MinDuty = 80 });
        rig.Engine.SetLivePlanForTest(new GuardPlan
        {
            Output = new ThermalGuardOutput(ThermalGuardStates.Floor, 60, false, false, false, false, null),
            Eligible = { "pump" },
        });

        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"pump\",\"percent\":10}");

        Assert.Equal(("pump", 60), rig.Fans.Set.Last());
    }

    [Fact]
    public async Task A_write_waits_for_a_normal_tick_even_while_the_watchdog_flag_is_up()
    {
        var rig = new Rig(waitMs: 60_000);
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Fans.CpuTemp = 50f;
        rig.Tick();
        rig.Guard.TickCompleted();
        rig.Guard.WatchdogCheck(rig.Clock[0] + 121_000);
        Assert.True(rig.Guard.EngineStalled);
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        // A tick that has only just taken the gate, with the flag already up from an earlier stall.
        var tick = Task.Run(() => rig.Engine.TryRunExclusiveAsync(() =>
        {
            entered.Set();
            return release.Wait(TimeSpan.FromSeconds(30));
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));

        var write = rig.Run("cooling.setFanSpeed", "{\"channel\":\"f1\",\"percent\":50}");
        await Task.Delay(300);
        Assert.False(write.IsCompleted);
        release.Set();
        await tick;

        Assert.True(Ok(await write.WaitAsync(TimeSpan.FromSeconds(10))));
    }

    [Fact]
    public async Task Set_fan_speed_and_the_engine_tick_never_interleave()
    {
        var rig = new Rig();
        await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":30}");
        rig.Tick();
        Trip(rig);
        var drivenBefore = rig.Fans.Driven.Count;
        var setBefore = rig.Fans.Set.Count;

        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 200; i++)
            {
                await rig.Run("cooling.setFanSpeed", "{\"channel\":\"f2\",\"percent\":0}");
            }
        });
        for (var i = 0; i < 50; i++)
        {
            rig.Tick();
        }
        await writer;

        Assert.All(rig.Fans.Driven.Skip(drivenBefore).Where(d => d.Id == "f2"), d => Assert.Equal(100, d.Duty));
        Assert.Equal(setBefore, rig.Fans.Set.Count);
    }
}
