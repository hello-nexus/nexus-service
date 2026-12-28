using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

// RAM temperature reads that are refused or paused give the curve no reading: its fans hold, then run at
// the safe duty until reads have been good for a while. Every other source keeps the plain missing-source rule.
public class CurveRamReadBlockedTests
{
    internal const string Ram = "/memory/dimm/0/temperature/0";
    private const string Cpu = "/amdcpu/0/temperature/2";
    internal const int RecoveryTicks = 30;

    internal sealed class Fans : IFanControlProvider
    {
        public readonly Dictionary<string, int> Duty = new();
        public readonly Dictionary<string, float> Temps = new();
        public bool RamBlocked;
        public bool RamFailed;
        private readonly LhmDimmBackoff _backoff = new(() => 0);
        public float? GuardCpu;

        public IReadOnlyList<FanChannel> GetFanChannels() =>
            Duty.Select(d => new FanChannel { Id = d.Key, Name = d.Key, DutyPercent = d.Value }).ToList();

        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => GuardCpu is { } t
            ? new[] { new TemperatureSource { Id = Cpu, Name = "Core (Tctl/Tdie)", Category = "CPU", Value = t } }
            : Array.Empty<TemperatureSource>();

        // LHM keeps the last value of a stick it could not read, so this read alone looks healthy.
        public float? ReadTemperature(string sensorId) => Temps.TryGetValue(sensorId, out var t) ? t : null;

        public float? ReadTemperature(string sensorId, out bool ramReadsBlocked)
        {
            ramReadsBlocked = sensorId == Ram && Temps.ContainsKey(sensorId) && _backoff.Blocks(RamBlocked, RamFailed, quiesced: false);
            return ramReadsBlocked ? null : ReadTemperature(sensorId);
        }

        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) => Duty[channelId] = dutyPercent;
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }

        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    internal sealed class Rig
    {
        public readonly Fans Fans = new();
        public readonly InMemoryConfigStore Store = new();
        public readonly CurveEngine Engine;
        private long _now;

        public Rig(params CurveDocument[] curves)
        {
            Store.Update(s =>
            {
                s.Cooling.ThermalGuardEnabled = false;
                s.Cooling.Curves.AddRange(curves);
            });
            foreach (var o in curves.SelectMany(c => c.Outputs))
            {
                Fans.Duty[o.Id] = 0;
            }
            Engine = new CurveEngine(Fans, Store, new MultiplexHub(), new FeatureGates(Store));
            Engine.Clock = () => _now;
        }

        public int Out => Fans.Duty["out"];

        public Rig Set(float? ram = null, float? cpu = null)
        {
            if (ram is { } r) { Fans.Temps[Ram] = r; }
            if (cpu is { } c) { Fans.Temps[Cpu] = c; }
            return this;
        }

        /// <summary>Runs ticks and returns the duty of "out" after each.</summary>
        public int[] Run(int ticks, bool blocked = false, bool failed = false)
        {
            Fans.RamBlocked = blocked;
            Fans.RamFailed = failed;
            var duties = new int[ticks];
            for (var i = 0; i < ticks; i++)
            {
                _now += 1000;
                Engine.Tick();
                duties[i] = Out;
            }
            return duties;
        }
    }

    // Linear, Graph and Auto give a duty equal to the temperature between 20 and 90; Trigger is 40 when idle, 90 at load.
    internal static CurveDocument Curve(string type, string id, string sensor, string? output, double responseTime = 0)
    {
        var doc = new CurveDocument
        {
            Id = id,
            Name = id,
            Type = type,
            Input = new CurveInputDocument { Id = sensor, Type = "Temperature" },
        };
        if (output is not null)
        {
            doc.Outputs.Add(new CurveOutputDocument { Id = output, Type = "Fan" });
        }
        switch (type)
        {
            case "Linear":
                doc.Linear = new LinearCurveData { ResponseTime = responseTime, MinTemp = 20, MaxTemp = 90, MinSpeed = 20, MaxSpeed = 90 };
                break;
            case "Graph":
                doc.Graph = new GraphCurveData { ResponseTime = responseTime, Points = { new() { Temp = 20, Speed = 20 }, new() { Temp = 90, Speed = 90 } } };
                break;
            case "Trigger":
                doc.Trigger = new TriggerCurveData { ResponseTime = responseTime, IdleTemp = 45, LoadTemp = 80, IdleSpeed = 40, LoadSpeed = 90 };
                break;
            case "Auto":
                doc.Auto = new AutoCurveData { ResponseTime = responseTime, IdleTemp = 20, LoadTemp = 90, MinSpeed = 20, MaxSpeed = 90, Step = 5, Deadband = 2 };
                break;
        }
        return doc;
    }

    private static CurveDocument Mix(string id, string fn, string? output, double responseTime, params string[] members)
    {
        var doc = new CurveDocument
        {
            Id = id,
            Name = id,
            Type = "Mixed",
            Mixed = new MixedCurveData { CurveIds = members.ToList(), Fn = fn, ResponseTime = responseTime },
        };
        if (output is not null)
        {
            doc.Outputs.Add(new CurveOutputDocument { Id = output, Type = "Fan" });
        }
        return doc;
    }

    private static Rig MixRig(string fn, double responseTime = 0, params string[] order) => new(
        Curve("Linear", "ram", Ram, null),
        Curve("Linear", "cpu", Cpu, null),
        Mix("mix", fn, "out", responseTime, order.Length > 0 ? order : new[] { "ram", "cpu" }));

    private static readonly string[] TypeNames = { "Linear", "Graph", "Trigger", "Auto" };

    public static TheoryData<string> Types => new(TypeNames);

    // Fn, output at RAM 40 / CPU 60. Subtract reads CPU first.
    public static TheoryData<string, string[], int> Mixes => new()
    {
        { "max", new[] { "ram", "cpu" }, 60 },
        { "min", new[] { "ram", "cpu" }, 40 },
        { "avg", new[] { "ram", "cpu" }, 50 },
        { "sum", new[] { "ram", "cpu" }, 100 },
        { "subtract", new[] { "cpu", "ram" }, 20 },
    };

    [Theory]
    [MemberData(nameof(Types))]
    public void Refused_reads_hold_for_the_grace_then_run_at_the_safe_duty(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out")).Set(ram: 40);
        Assert.Equal(new[] { 40, 40 }, rig.Run(3)[1..]);

        Assert.Equal(new[] { 40, 40, 70, 70, 70 }, rig.Run(5, blocked: true));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void Failed_reads_hold_for_the_grace_then_run_at_the_safe_duty(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out")).Set(ram: 40);
        Assert.Equal(new[] { 40, 40 }, rig.Run(3)[1..]);

        Assert.Equal(new[] { 40, 40, 70, 70, 70 }, rig.Run(5, failed: true));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void One_failed_read_does_not_change_the_fan(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out")).Set(ram: 40);
        rig.Run(3);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(40, rig.Run(1, failed: true)[0]);
            Assert.All(rig.Run(3), d => Assert.Equal(40, d));
        }
    }

    [Theory]
    [MemberData(nameof(Mixes))]
    public void One_failed_read_does_not_change_a_mix(string fn, string[] order, int before)
    {
        var rig = MixRig(fn, 0, order).Set(ram: 40, cpu: 60);
        rig.Run(3);

        Assert.Equal(before, rig.Run(1, failed: true)[0]);
        Assert.All(rig.Run(3), d => Assert.Equal(before, d));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void A_stick_that_never_gave_a_reading_keeps_the_plain_missing_source_rule(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out"));
        var other = new Rig(Curve(type, "c", Cpu, "out"));

        Assert.Equal(other.Run(10), rig.Run(10));
        Assert.Equal(other.Set(cpu: 40).Run(5), rig.Set(ram: 40).Run(5));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void Refused_reads_never_slow_a_fan_already_above_the_safe_duty(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out")).Set(ram: 95);
        rig.Run(3);

        Assert.All(rig.Run(20, blocked: true), d => Assert.Equal(90, d));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void A_long_pause_keeps_the_safe_duty_and_ignores_the_frozen_value(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out")).Set(ram: 40);
        rig.Run(3);
        rig.Run(3, blocked: true);
        rig.Set(ram: 95);

        Assert.All(rig.Run(600, blocked: true), d => Assert.Equal(70, d));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void A_source_blocked_from_the_first_tick_gets_the_safe_duty(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out")).Set(ram: 40);

        Assert.Equal(new[] { 0, 0, 70, 70 }, rig.Run(4, blocked: true));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void Missing_at_startup_keeps_the_plain_missing_source_rule(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out"));

        Assert.Equal(new[] { 0, 0, 70, 70 }, rig.Run(4));
        rig.Set(ram: 40);
        Assert.Equal(40, rig.Run(2)[^1]);
    }

    // A stick LHM detects only once another program frees the SMBus lock, long after start-up.
    [Theory]
    [MemberData(nameof(Types))]
    public void A_stick_found_late_takes_over_its_curve(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out"));

        Assert.All(rig.Run(90)[2..], d => Assert.Equal(70, d));
        rig.Set(ram: 40);
        Assert.Equal(40, rig.Run(2)[^1]);
        rig.Set(ram: 85);
        var later = rig.Run(5)[^1];
        if (type is "Linear" or "Graph")
        {
            Assert.Equal(85, later);
        }
        else
        {
            Assert.True(later > 40);
        }
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void The_safe_duty_ends_only_after_a_sustained_good_period(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out")).Set(ram: 40);
        rig.Run(3);
        rig.Run(10, blocked: true);

        Assert.All(rig.Run(RecoveryTicks - 1), d => Assert.Equal(70, d));
        Assert.Equal(40, rig.Run(1)[0]);
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void A_curve_that_asks_for_more_during_the_wait_gets_it(string type)
    {
        var rig = new Rig(Curve(type, "c", Ram, "out")).Set(ram: 40);
        rig.Run(3);
        rig.Run(5, blocked: true);
        rig.Set(ram: 95);

        var duties = rig.Run(20);
        Assert.Equal(90, duties[^1]);
        Assert.All(duties, d => Assert.InRange(d, 70, 90));
        rig.Set(ram: 40);
        Assert.Equal(type == "Auto" ? 90 : 70, rig.Run(1)[0]);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    public void Alternating_reads_inside_the_grace_leave_the_fan_alone(int refused, int good)
    {
        foreach (var type in TypeNames)
        {
            var rig = new Rig(Curve(type, "c", Ram, "out")).Set(ram: 40);
            rig.Run(3);
            for (var i = 0; i < 50; i++)
            {
                Assert.All(rig.Run(refused, blocked: true).Concat(rig.Run(good)), d => Assert.Equal(40, d));
            }
        }
    }

    [Theory]
    [InlineData(40, 70)]
    [InlineData(95, 90)]
    public void Alternating_reads_past_the_grace_do_not_pump_the_fan(float ram, int expected)
    {
        foreach (var type in TypeNames)
        {
            foreach (var (refused, good) in new[] { (3, 1), (5, 4), (1, 1), (4, RecoveryTicks - 1) })
            {
                var rig = new Rig(Curve(type, "c", Ram, "out", responseTime: type is "Trigger" or "Auto" ? 0 : 5)).Set(ram: ram);
                rig.Run(20);
                rig.Run(3, blocked: true);
                for (var i = 0; i < 20; i++)
                {
                    Assert.All(rig.Run(good).Concat(rig.Run(refused, blocked: true)), d => Assert.Equal(expected, d));
                }
            }
        }
    }

    [Fact]
    public void The_fan_returns_through_the_curves_own_smoothing()
    {
        var rig = new Rig(Curve("Linear", "c", Ram, "out", responseTime: 10)).Set(ram: 30);
        rig.Run(20);
        rig.Run(5, blocked: true);
        rig.Run(RecoveryTicks - 1);

        Assert.Equal(new[] { 60, 50, 40, 30, 30 }, rig.Run(5));
    }

    [Fact]
    public void Switching_ram_temperatures_off_falls_back_to_the_plain_rule_at_once()
    {
        var rig = new Rig(Curve("Linear", "c", Ram, "out")).Set(ram: 40);
        rig.Run(3);
        rig.Run(5, blocked: true);
        rig.Fans.Temps.Remove(Ram);

        Assert.All(rig.Run(5), d => Assert.Equal(70, d));
        rig.Set(ram: 40);
        Assert.Equal(40, rig.Run(1)[0]);
    }

    [Theory]
    [MemberData(nameof(Mixes))]
    public void A_mix_does_not_move_during_the_grace(string fn, string[] order, int before)
    {
        var rig = MixRig(fn, 0, order).Set(ram: 40, cpu: 60);
        Assert.Equal(before, rig.Run(3)[^1]);

        Assert.All(rig.Run(2, blocked: true), d => Assert.Equal(before, d));
        Assert.All(rig.Run(3), d => Assert.Equal(before, d));
    }

    [Theory]
    [MemberData(nameof(Mixes))]
    public void A_mix_runs_at_the_floor_after_the_grace_and_returns_after_recovery(string fn, string[] order, int before)
    {
        var rig = MixRig(fn, 0, order).Set(ram: 40, cpu: 60);
        rig.Run(3);

        var floor = Math.Max(70, before);
        Assert.All(rig.Run(100, blocked: true)[2..], d => Assert.Equal(floor, d));
        Assert.All(rig.Run(RecoveryTicks - 1), d => Assert.Equal(floor, d));
        Assert.Equal(before, rig.Run(1)[0]);
    }

    [Theory]
    [MemberData(nameof(Mixes))]
    public void A_cpu_peak_raises_a_mix_above_the_floor_without_locking_it_there(string fn, string[] order, int before)
    {
        var rig = MixRig(fn, 0, order).Set(ram: 40, cpu: 60);
        rig.Run(3);
        rig.Run(5, blocked: true);

        rig.Set(cpu: 85);
        var floor = Math.Max(70, before);
        Assert.Equal(Math.Max(85, floor), rig.Run(2, blocked: true)[^1]);
        rig.Set(cpu: 50);
        Assert.Equal(floor, rig.Run(2, blocked: true)[^1]);
    }

    [Fact]
    public void A_mix_keeps_the_duty_it_had_when_the_reading_was_lost()
    {
        var rig = MixRig("max").Set(ram: 85, cpu: 40);
        rig.Run(3);

        Assert.All(rig.Run(200, blocked: true), d => Assert.Equal(85, d));
    }

    [Fact]
    public void A_cpu_peak_inside_the_grace_does_not_set_the_floor()
    {
        var rig = MixRig("max").Set(ram: 40, cpu: 50);
        rig.Run(3);
        rig.Set(cpu: 90);
        Assert.Equal(90, rig.Run(2, blocked: true)[^1]);
        rig.Set(cpu: 50);

        Assert.All(rig.Run(5, blocked: true), d => Assert.Equal(70, d));
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(5, 4)]
    [InlineData(1, 1)]
    public void Alternating_reads_do_not_pump_a_mix(int refused, int good)
    {
        foreach (var (ram, expected) in new[] { (40f, 70), (85f, 85) })
        {
            var rig = MixRig("max", 5).Set(ram: 40, cpu: 40);
            rig.Run(20);
            rig.Run(5, blocked: true);
            rig.Set(ram: ram);
            rig.Run(10);
            for (var i = 0; i < 20; i++)
            {
                Assert.All(rig.Run(refused, blocked: true).Concat(rig.Run(good)), d => Assert.Equal(expected, d));
            }
        }
    }

    [Fact]
    public void A_mix_drops_an_old_ram_reading_when_the_reads_stay_blocked()
    {
        var rig = MixRig("max").Set(ram: 40, cpu: 40);
        rig.Run(3);
        rig.Run(5, blocked: true);
        rig.Set(ram: 85);
        rig.Run(1);

        var duties = rig.Run(RecoveryTicks + 5, blocked: true);
        Assert.All(duties[..RecoveryTicks], d => Assert.Equal(85, d));
        Assert.All(duties[RecoveryTicks..], d => Assert.Equal(70, d));
    }

    [Fact]
    public void A_mix_of_ram_curves_alone_follows_the_same_rule()
    {
        var rig = new Rig(Curve("Linear", "ram", Ram, null), Mix("mix", "max", "out", 0, "ram")).Set(ram: 40);
        rig.Run(3);

        Assert.Equal(new[] { 40, 40, 70, 70 }, rig.Run(4, blocked: true));
        Assert.All(rig.Run(RecoveryTicks - 1), d => Assert.Equal(70, d));
        Assert.Equal(40, rig.Run(1)[0]);
    }

    [Fact]
    public void A_mix_inside_a_mix_gets_the_floor_too()
    {
        var rig = new Rig(
            Mix("outer", "min", "out", 0, "inner", "cpu"),
            Mix("inner", "max", null, 0, "ram", "cpu"),
            Curve("Linear", "ram", Ram, null),
            Curve("Linear", "cpu", Cpu, null)).Set(ram: 60, cpu: 50);
        Assert.Equal(50, rig.Run(3)[^1]);

        Assert.Equal(new[] { 50, 50, 70, 70 }, rig.Run(4, blocked: true));
        rig.Set(cpu: 80);
        Assert.Equal(80, rig.Run(1, blocked: true)[0]);
        rig.Set(cpu: 50);
        Assert.All(rig.Run(RecoveryTicks - 1), d => Assert.Equal(70, d));
        Assert.Equal(50, rig.Run(1)[0]);
    }

    [Fact]
    public void A_mix_gets_no_floor_for_a_ram_member_that_is_off_or_gone()
    {
        var rig = MixRig("max").Set(cpu: 40);
        Assert.All(rig.Run(20), d => Assert.Equal(40, d));

        rig.Set(ram: 60);
        rig.Run(3);
        rig.Run(5, blocked: true);
        rig.Fans.Temps.Remove(Ram);
        Assert.All(rig.Run(5), d => Assert.Equal(40, d));
    }

    [Fact]
    public void A_trigger_starts_its_debounce_toward_idle_over_after_a_gap()
    {
        var rig = new Rig(Curve("Trigger", "c", Ram, "out", responseTime: 40)).Set(ram: 85);
        rig.Run(2);
        rig.Set(ram: 40);
        rig.Run(35);
        rig.Run(5, blocked: true);

        Assert.All(rig.Run(39), d => Assert.Equal(90, d));
        Assert.Equal(40, rig.Run(1)[0]);
    }

    [Fact]
    public void A_trigger_keeps_its_progress_toward_load_across_a_gap()
    {
        var rig = new Rig(Curve("Trigger", "c", Ram, "out", responseTime: 40)).Set(ram: 40);
        rig.Run(2);
        rig.Set(ram: 85);
        rig.Run(35);
        rig.Run(3, blocked: true);

        Assert.Equal(90, rig.Run(5)[^1]);
    }

    [Fact]
    public void An_auto_curve_keeps_its_progress_toward_more_speed_across_a_gap()
    {
        var rig = new Rig(Curve("Auto", "c", Ram, "out", responseTime: 40)).Set(ram: 80);
        rig.Run(3);
        var before = rig.Out;
        rig.Set(ram: 95);
        rig.Run(39);
        Assert.Equal(before, rig.Out);
        rig.Run(3, blocked: true);

        var after = rig.Run(RecoveryTicks + 2);
        Assert.Equal(90, after[^1]);
    }

    [Theory]
    [InlineData("Trigger")]
    [InlineData("Auto")]
    public void The_floor_outlasts_a_response_time_longer_than_the_recovery_period(string type)
    {
        var curve = Curve(type, "c", Ram, "out", responseTime: 60);
        if (curve.Auto is { } auto)
        {
            // Enters its load band at 67.5%, below the floor, and climbs a point per tick.
            auto.MinSpeed = 0;
            auto.Step = 1;
        }
        var rig = new Rig(curve).Set(ram: 25);
        rig.Run(200);
        rig.Set(ram: 95);
        rig.Run(600, blocked: true);

        var duties = rig.Run(100);
        Assert.All(duties, d => Assert.InRange(d, 70, 90));
        Assert.Equal(90, duties[^1]);
    }

    [Theory]
    [InlineData("max")]
    [InlineData("min")]
    public void A_mix_with_no_earlier_ram_output_takes_the_floor_at_once(string fn)
    {
        var rig = MixRig(fn).Set(ram: 85, cpu: 40);
        Assert.All(rig.Run(5, blocked: true), d => Assert.Equal(70, d));

        // A profile switch drops every remembered output.
        rig.Run(RecoveryTicks + 1);
        rig.Engine.ResetSmoothing();
        Assert.All(rig.Run(5, blocked: true), d => Assert.InRange(d, 70, 100));
    }

    [Fact]
    public void Turning_cooling_off_forgets_the_floor()
    {
        var rig = new Rig(Curve("Linear", "c", Ram, "out")).Set(ram: 40);
        rig.Run(3);
        rig.Run(5, blocked: true);
        rig.Store.Update(s => s.Features.Cooling = false);
        rig.Run(1);
        rig.Store.Update(s => s.Features.Cooling = true);

        Assert.Equal(40, rig.Run(1)[0]);
    }

    [Fact]
    public void The_floor_ignores_offsets_and_the_global_modifier_and_sync_follows_it()
    {
        var rig = new Rig(
            Curve("Linear", "ram", Ram, null),
            Curve("Linear", "cpu", Cpu, null),
            Mix("mix", "max", "source", 0, "ram", "cpu"),
            new CurveDocument
            {
                Id = "sync",
                Name = "sync",
                Type = "Sync",
                Outputs = { new CurveOutputDocument { Id = "out", Type = "Fan" } },
                Sync = new SyncCurveData { SourceChannelId = "source" },
            }).Set(ram: 40, cpu: 60);
        rig.Store.Update(s =>
        {
            s.Cooling.GlobalSpeedModifier = 0.5;
            s.Cooling.FanOffsets["source"] = -10;
        });
        Assert.Equal(20, rig.Run(3)[^1]);

        Assert.Equal(new[] { 20, 20, 70, 70 }, rig.Run(4, blocked: true));
    }

    [Fact]
    public void The_thermal_guard_still_has_the_last_word_and_the_floor_returns_after_it()
    {
        var rig = MixRig("max").Set(ram: 40, cpu: 50);
        rig.Store.Update(s => s.Cooling.ThermalGuardEnabled = true);
        rig.Fans.GuardCpu = 50f;
        rig.Run(3);
        Assert.Equal(70, rig.Run(5, blocked: true)[^1]);

        rig.Fans.GuardCpu = 99f;
        Assert.Equal(100, rig.Run(8, blocked: true)[^1]);
        rig.Fans.GuardCpu = 50f;
        Assert.Equal(70, rig.Run(90, blocked: true)[^1]);
    }

    [Fact]
    public void Two_outputs_of_one_mix_keep_their_own_floor()
    {
        var mix = Mix("mix", "max", "out", 0, "ram", "cpu");
        mix.Outputs.Add(new CurveOutputDocument { Id = "second", Type = "Fan" });
        var rig = new Rig(Curve("Linear", "ram", Ram, null), Curve("Linear", "cpu", Cpu, null), mix).Set(ram: 75, cpu: 40);
        rig.Store.Update(s => s.Cooling.FanOffsets["second"] = 15);
        rig.Run(3);

        Assert.All(rig.Run(20, blocked: true), d => Assert.Equal(75, d));
        Assert.Equal(90, rig.Fans.Duty["second"]);
    }

    [Fact]
    public void An_auto_curve_does_not_step_down_while_reads_are_blocked()
    {
        // Under load with an unchanged value, the shape that made a frozen reading step the fan down.
        var rig = new Rig(Curve("Auto", "c", Ram, "out", responseTime: 1)).Set(ram: 95);
        rig.Run(3);
        rig.Set(ram: 85);

        Assert.All(rig.Run(60, blocked: true), d => Assert.Equal(90, d));
    }

    // Duties recorded on 3.1.14-beta.1: the rules for every other source, and for RAM temperatures switched off.
    [Theory]
    [InlineData(Cpu)]
    [InlineData(Ram)]
    public void Sources_that_are_not_blocked_give_the_recorded_duties(string sensor)
    {
        string Trace(Rig rig, string s)
        {
            var duties = new List<int>();
            void Step(float? value, int ticks)
            {
                rig.Fans.Temps.Remove(s);
                if (value is { } v) { rig.Fans.Temps[s] = v; }
                duties.AddRange(rig.Run(ticks));
            }
            Step(30, 3); Step(null, 1); Step(95, 4); Step(null, 5); Step(40, 4); Step(null, 2); Step(85, 8);
            Step(null, 4); Step(30, 14);
            return string.Join(' ', duties);
        }

        var other = sensor == Cpu ? "/gpu/0/temperature/0" : Cpu;
        var traces = new List<string>();
        foreach (var type in TypeNames)
        {
            traces.Add(type + ": " + Trace(new Rig(Curve(type, "c", sensor, "out", responseTime: 4)), sensor));
        }
        foreach (var (fn, a, b) in new[] { ("max", "a", "b"), ("min", "a", "b"), ("avg", "a", "b"), ("sum", "a", "b"), ("subtract", "b", "a") })
        {
            var rig = new Rig(Curve("Linear", "a", sensor, null), Curve("Linear", "b", other, null), Mix("mix", fn, "out", 4, a, b));
            rig.Fans.Temps[other] = 50;
            traces.Add(fn + ": " + Trace(rig, sensor));
        }

        Assert.Equal(RecordedDuties, traces);
    }

    private static readonly string[] RecordedDuties =
    {
        "Linear: 30 30 30 30 55 80 90 90 90 90 90 90 90 45 40 40 40 40 40 65 85 85 85 85 85 85 85 85 85 85 85 45 30 30 30 30 30 30 30 30 30 30 30 30 30",
        "Graph: 30 30 30 30 55 80 90 90 90 90 90 90 90 45 40 40 40 40 40 65 85 85 85 85 85 85 85 85 85 85 85 45 30 30 30 30 30 30 30 30 30 30 30 30 30",
        "Trigger: 40 40 40 40 40 40 40 90 90 90 90 90 90 90 90 90 40 40 40 40 40 40 90 90 90 90 90 90 90 90 90 90 90 90 40 40 40 40 40 40 40 40 40 40 40",
        "Auto: 20 30 30 30 72 72 72 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 78 30 30 30 30 30",
        "max: 50 50 50 50 75 90 90 90 65 50 50 50 50 50 50 50 50 50 50 75 85 85 85 85 85 85 85 60 50 50 50 50 50 50 50 50 50 50 50 50 50 50 50 50 50",
        "min: 30 30 30 50 50 50 50 50 50 50 50 50 50 40 40 40 40 50 50 50 50 50 50 50 50 50 50 50 50 50 50 30 30 30 30 30 30 30 30 30 30 30 30 30 30",
        "avg: 40 40 40 50 70 70 70 70 50 50 50 50 50 45 45 45 45 50 50 68 68 68 68 68 68 68 68 50 50 50 50 40 40 40 40 40 40 40 40 40 40 40 40 40 40",
        "sum: 80 80 80 55 80 100 100 100 75 50 50 50 50 75 90 90 90 65 50 75 100 100 100 100 100 100 100 75 50 50 50 75 80 80 80 80 80 80 80 80 80 80 80 80 80",
        "subtract: 20 20 20 45 20 0 0 0 25 50 50 50 50 25 10 10 10 35 50 25 0 0 0 0 0 0 0 25 50 50 50 25 20 20 20 20 20 20 20 20 20 20 20 20 20",
    };
}

[CollectionDefinition("CoolingConsoleError", DisableParallelization = true)]
public sealed class CoolingConsoleErrorCollection;

/// <summary>Swaps Console.Error, so it runs alone.</summary>
[Collection("CoolingConsoleError")]
public class CurveRamReadBlockedLogTests
{
    [Fact]
    public void The_safe_speed_is_logged_once_when_it_starts_and_once_when_it_ends()
    {
        var member = "ram-log-member-" + Guid.NewGuid().ToString("N");
        var id = "ram-log-" + Guid.NewGuid().ToString("N");
        var previous = Console.Error;
        var capture = new StringWriter();
        Console.SetError(TextWriter.Synchronized(capture));
        try
        {
            var rig = new CurveRamReadBlockedTests.Rig(CurveRamReadBlockedTests.Curve("Linear", id, CurveRamReadBlockedTests.Ram, "out"),
                CurveRamReadBlockedTests.Curve("Linear", member, CurveRamReadBlockedTests.Ram, null)).Set(ram: 40);
            rig.Run(3);
            for (var i = 0; i < 5; i++)
            {
                rig.Run(4, blocked: true);
                rig.Run(2);
            }
            rig.Run(CurveRamReadBlockedTests.RecoveryTicks + 5);
        }
        finally
        {
            Console.SetError(previous);
        }

        var lines = capture.ToString().Split('\n').Where(l => l.Contains(id)).ToList();
        Assert.DoesNotContain(member, capture.ToString());
        Assert.Equal(2, lines.Count);
        Assert.Contains("RAM temperature reads are blocked", lines[0]);
        Assert.Contains("RAM temperature reads are no longer blocked", lines[1]);
    }
}
