using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Smart;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.SmartLights;

/// <summary>Brightness for a smart light on an effect or pin lives in the prefs and is applied to the streamed effect frames.</summary>
public class SmartLightBrightnessEngineTests : IDisposable
{
    private sealed class CaptureDriver : ILightDriver
    {
        public readonly List<LightFrame> Sent = new();
        public string Brand => "cap";
        public Task<IReadOnlyList<DiscoveredLight>> DiscoverAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DiscoveredLight>>(Array.Empty<DiscoveredLight>());
        public Task<PairResult> PairAsync(DiscoveredLight target, CancellationToken ct) => Task.FromResult(new PairResult());
        public LightFramePlan PlanFrames(SmartLight dev) => new(3, AverageToSingle: false, StaticNeedsStreaming: true);
        public Task SendAsync(SmartLight dev, LightFrame frame, CancellationToken ct)
        {
            lock (Sent) { Sent.Add(frame); }
            return Task.CompletedTask;
        }
        public Task IdentifyAsync(SmartLight dev, CancellationToken ct) => Task.CompletedTask;
        public int MinIntervalMs(SmartLight dev) => 1;
        public string RateLimitKey(SmartLight dev) => dev.Id;
        public Task<bool> PingAsync(SmartLight dev, CancellationToken ct) => Task.FromResult(true);
        public LightFrame[] Snapshot() { lock (Sent) { return Sent.ToArray(); } }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-sl-bri-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NetworkSendThrottle _throttle = new();

    public SmartLightBrightnessEngineTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _throttle.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class NoopEffect : IEffect
    {
        public string Name => "retropetals";
        public void RenderFrame(CanvasBuffer canvas, double tickMs) { }
        public void Dispose() { }
    }

    [Fact]
    public async Task EffectRunning_brightnessChange_pushesNoSolidFrame_andWriterAppliesItToEffectFrames()
    {
        var store = new TestableConfigStore(Path.Combine(_dir, "settings.json"));
        store.Update(s =>
        {
            s.SmartLights.Devices.Add(new SmartLightConfig { Id = "cap:1", Brand = "cap", Name = "Strip" });
            s.SmartLights.BrandEnabled["cap"] = true;
            s.Lighting.DevicePins["cap:1"] = new DevicePin { Kind = "animate", Effect = "retropetals" };
        });
        var driver = new CaptureDriver();
        var provider = new SmartLightProvider(new ILightDriver[] { driver }, store, _throttle);
        var frame = provider.BuildFrames(0)[0];
        var engine = new LightingEngine();
        engine.SetEffect(new NoopEffect());
        engine.UpdateDevices(new[] { frame });
        provider.EffectRunning = () => engine.CurrentEffect is not null;

        provider.SetBrightness("cap:1", 40);
        Assert.False(_throttle.HasChannel("cap:1"));
        Assert.Empty(driver.Snapshot());

        var writer = new SmartLightFrameWriter(engine, provider, store);
        writer.Tick();
        await TestWait.ForAsync(() => driver.Snapshot().Length > 0);
        Assert.Equal(0.4f, driver.Snapshot()[0].Brightness01, 3);
        engine.Dispose();
    }
}
