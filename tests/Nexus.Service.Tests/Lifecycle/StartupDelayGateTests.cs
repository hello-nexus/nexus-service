using System;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

/// <summary>
/// Each case arms its own gate: arming <see cref="StartupDelayGate.Default"/> would leak a real
/// delay into whatever else the parallel suite runs (an RgbBridge activation waits on it).
/// </summary>
public sealed class StartupDelayGateTests
{
    private readonly StartupDelayGate _gate = new();

    private static readonly TimeSpan AtBoot = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan LongAfterBoot = TimeSpan.FromHours(6);

    [Fact]
    public void Arming_a_gate_leaves_the_process_wide_one_alone()
    {
        _gate.ArmForBootStart(30, AtBoot);

        Assert.True(StartupDelayGate.Default.WaitAsync().IsCompleted);
        Assert.Equal(TimeSpan.Zero, StartupDelayGate.Default.Configured);
    }

    [Fact]
    public void Unarmed_gate_is_already_elapsed()
    {
        Assert.True(_gate.WaitAsync().IsCompleted);
        Assert.Equal(TimeSpan.Zero, _gate.Configured);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void A_non_positive_window_stays_disabled(int seconds)
    {
        _gate.ArmForBootStart(seconds, AtBoot);

        Assert.True(_gate.WaitAsync().IsCompleted);
        Assert.Equal(TimeSpan.Zero, _gate.Configured);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(60)]
    [InlineData(int.MaxValue)]
    public void A_start_long_after_boot_never_waits(int seconds)
    {
        _gate.ArmForBootStart(seconds, LongAfterBoot);

        Assert.True(_gate.WaitAsync().IsCompleted);
        Assert.Equal(TimeSpan.Zero, _gate.Configured);
    }

    [Fact]
    public void Arming_disabled_clears_a_previous_window()
    {
        _gate.ArmForBootStart(30, AtBoot);
        Assert.Equal(TimeSpan.FromSeconds(30), _gate.Configured);

        _gate.ArmForBootStart(0, AtBoot);

        Assert.True(_gate.WaitAsync().IsCompleted);
        Assert.Equal(TimeSpan.Zero, _gate.Configured);
    }

    [Fact]
    public void A_boot_start_clamps_the_window_to_the_maximum()
    {
        _gate.ArmForBootStart(int.MaxValue, AtBoot);

        Assert.Equal(TimeSpan.FromSeconds(StartupDelayGate.MaxSeconds), _gate.Configured);
        Assert.False(_gate.WaitAsync().IsCompleted);
    }
}
