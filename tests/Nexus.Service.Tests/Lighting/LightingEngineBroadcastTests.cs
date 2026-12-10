using System.Threading;
using Nexus.Service.Lighting.Engine;
using Xunit;

namespace Nexus.Service.Tests.Lighting;

public sealed class LightingEngineBroadcastTests
{
    private static readonly System.TimeSpan Limit = System.TimeSpan.FromSeconds(10);

    // The first publish parks inside the frame handler; a second publisher must wait at the gate until it leaves.
    private static void AssertSecondPublisherWaits(System.Action<LightingEngine> second)
    {
        using var engine = new LightingEngine();
        engine.UpdateDevices(new[] { new DeviceFrame(0, "test-0", 4, x: 0, y: 100) });
        using var parked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var entries = 0;
        engine.OnFrame += frame =>
        {
            if (Interlocked.Increment(ref entries) == 1)
            {
                parked.Set();
                release.Wait(Limit);
            }
        };

        var first = new Thread(() => engine.SerializeAndBroadcast());
        first.Start();
        Assert.True(parked.Wait(Limit));

        var other = new Thread(() => second(engine));
        other.Start();
        Assert.True(SpinWait.SpinUntil(() => other.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Limit));
        Assert.Equal(1, Volatile.Read(ref entries));

        release.Set();
        Assert.True(first.Join(Limit));
        Assert.True(other.Join(Limit));
        Assert.Equal(2, Volatile.Read(ref entries));
    }

    [Fact]
    public void ASecondBroadcastWaitsForTheFirstToLeaveTheFrameHandlers()
        => AssertSecondPublisherWaits(engine => engine.SerializeAndBroadcast());

    [Fact]
    public void StopPublishesItsFinalFrameThroughTheSameGate()
        => AssertSecondPublisherWaits(engine => engine.Stop());
}
