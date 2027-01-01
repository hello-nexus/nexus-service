using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Deck;
using Xunit;

namespace Nexus.Service.Tests.Deck;

public sealed class NumLockStateTests
{
    [Fact]
    public async Task Demand_polls_and_raises_changed_when_the_reading_moves()
    {
        bool? reading = true;
        var reads = 0;
        using var state = new NumLockState(_ => { Interlocked.Increment(ref reads); return Task.FromResult(reading); });
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.Changed += () => changed.TrySetResult();

        state.SetDemand(true);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(state.Current);

        changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reading = false;
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(state.Current);
    }

    [Fact]
    public async Task No_demand_no_reads_and_the_last_reading_stays()
    {
        var reads = 0;
        using var state = new NumLockState(_ => { Interlocked.Increment(ref reads); return Task.FromResult<bool?>(true); });
        await Task.Delay(NumLockState.PollMs * 2);
        Assert.Equal(0, Volatile.Read(ref reads));

        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.Changed += () => first.TrySetResult();
        state.SetDemand(true);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        state.SetDemand(false);
        var after = Volatile.Read(ref reads);
        await Task.Delay(NumLockState.PollMs * 3);

        Assert.InRange(Volatile.Read(ref reads), after, after + 1);
        Assert.True(state.Current);
    }

    [Fact]
    public void A_host_without_a_reader_stays_unknown()
    {
        using var state = new NumLockState(null);
        state.SetDemand(true);
        Assert.Null(state.Current);
    }

    [Fact]
    public void A_failing_read_reports_unknown()
    {
        using var state = new NumLockState(null);
        state.Publish(true);
        state.Publish(null);
        Assert.Null(state.Current);
    }

    [Fact]
    public void Linux_leds_any_lit_keyboard_means_on()
    {
        var root = Path.Combine(Path.GetTempPath(), "nexus-numlock-leds-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Null(NumLockState.ReadLinuxLeds(root));
            Directory.CreateDirectory(root);
            Assert.Null(NumLockState.ReadLinuxLeds(root));

            Led(root, "input3::capslock", "1");
            Led(root, "input3::numlock", "0");
            Assert.False(NumLockState.ReadLinuxLeds(root));

            Led(root, "input7::numlock", "1\n");
            Assert.True(NumLockState.ReadLinuxLeds(root));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void Led(string root, string name, string brightness)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "brightness"), brightness);
    }
}
