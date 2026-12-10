using System.Threading;
using Nexus.Service.Lighting.Engine;
using Xunit;

namespace Nexus.Service.Tests.Lighting;

public sealed class LightingEngineLoopLifecycleTests
{
    private static readonly System.TimeSpan Limit = System.TimeSpan.FromSeconds(10);

    private sealed class GatedEffect : IEffect
    {
        private readonly ManualResetEventSlim _entered = new();
        private readonly ManualResetEventSlim _release = new();
        private readonly bool _gateFirstRender;
        private int _renders;

        public GatedEffect(string name, bool gateFirstRender)
        {
            Name = name;
            _gateFirstRender = gateFirstRender;
        }

        public string Name { get; }
        public int Renders => Volatile.Read(ref _renders);
        public bool WaitEntered() => _entered.Wait(Limit);
        public void Release() => _release.Set();

        public void RenderFrame(CanvasBuffer canvas, double tickMs)
        {
            if (Interlocked.Increment(ref _renders) == 1 && _gateFirstRender)
            {
                _entered.Set();
                _release.Wait(Limit);
            }
        }

        public void Dispose() { }
    }

    private static LightingEngine NewEngine()
    {
        var engine = new LightingEngine { FrameIntervalMs = 5 };
        engine.UpdateDevices(new[] { new DeviceFrame(0, "test-0", 4, x: 0, y: 100) });
        return engine;
    }

    [Fact]
    public void SetEffectAfterStopStartsALoopWhileTheOldLoopFinishesItsLastTick()
    {
        using var engine = NewEngine();
        var first = new GatedEffect("first", gateFirstRender: true);
        var second = new GatedEffect("second", gateFirstRender: false);
        using var secondFrame = new ManualResetEventSlim();
        engine.SetEffect(first);
        Assert.True(first.WaitEntered());

        engine.Stop();
        engine.OnFrame += _ => { if (second.Renders > 0) { secondFrame.Set(); } };
        engine.SetEffect(second);
        first.Release();

        Assert.True(secondFrame.Wait(Limit), "no frame was broadcast for the effect set after Stop");
        Assert.True(engine.LoopPublishing);
    }

    [Fact]
    public void TwoSetEffectsWhileStoppedKeepExactlyOneLoopRendering()
    {
        using var engine = NewEngine();
        var first = new GatedEffect("first", gateFirstRender: true);
        var second = new GatedEffect("second", gateFirstRender: false);
        var third = new GatedEffect("third", gateFirstRender: false);
        engine.SetEffect(first);
        Assert.True(first.WaitEntered());

        engine.Stop();
        engine.SetEffect(second);
        engine.SetEffect(third);
        first.Release();

        Assert.True(SpinWait.SpinUntil(() => third.Renders > 2, Limit));
        Assert.True(engine.LoopPublishing);
        Assert.Equal(0, second.Renders);
    }

    [Fact]
    public void StopThenSetEffectOnAnIdleEngineStillStartsALoop()
    {
        using var engine = NewEngine();
        var first = new GatedEffect("first", gateFirstRender: false);
        var second = new GatedEffect("second", gateFirstRender: false);
        engine.SetEffect(first);
        Assert.True(SpinWait.SpinUntil(() => first.Renders > 0, Limit));
        engine.Stop();
        engine.SetEffect(second);
        Assert.True(SpinWait.SpinUntil(() => second.Renders > 2, Limit));
    }
}
