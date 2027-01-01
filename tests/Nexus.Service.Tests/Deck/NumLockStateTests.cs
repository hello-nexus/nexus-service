using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Deck;
using Xunit;

namespace Nexus.Service.Tests.Deck;

public sealed class NumLockStateTests
{
    /// <summary>Each read waits for the test to release the next one, so no timing decides the outcome.</summary>
    private sealed class SteppedReads
    {
        private readonly SemaphoreSlim _ticks = new(0);
        public bool? Reading = true;
        public int Reads;

        public Task<bool?> Read(CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(Reading);
        }

        public Task Wait(CancellationToken ct) => _ticks.WaitAsync(ct);

        public void Step() => _ticks.Release();
    }

    private static async Task NextChange(NumLockState state, Action trigger)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged() => changed.TrySetResult();
        state.Changed += OnChanged;
        try
        {
            trigger();
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            state.Changed -= OnChanged;
        }
    }

    [Fact]
    public async Task Demand_polls_and_raises_changed_when_the_reading_moves()
    {
        var reads = new SteppedReads();
        using var state = new NumLockState(reads.Read, reads.Wait);

        await NextChange(state, () => state.SetDemand(true));
        Assert.True(state.Current);

        await NextChange(state, () => { reads.Reading = false; reads.Step(); });
        Assert.False(state.Current);
        Assert.Equal(2, Volatile.Read(ref reads.Reads));
    }

    [Fact]
    public async Task Without_demand_nothing_reads_and_the_last_reading_stays()
    {
        var reads = new SteppedReads();
        using var state = new NumLockState(reads.Read, reads.Wait);
        Assert.False(state.Polling);
        Assert.Equal(0, Volatile.Read(ref reads.Reads));

        await NextChange(state, () => state.SetDemand(true));
        state.SetDemand(false);
        await state.PollTask.WaitAsync(TimeSpan.FromSeconds(10));
        reads.Step();

        Assert.False(state.Polling);
        Assert.Equal(1, Volatile.Read(ref reads.Reads));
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
