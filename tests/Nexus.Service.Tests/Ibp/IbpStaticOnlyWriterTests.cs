using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.Ibp;
using Xunit;

namespace Nexus.Service.Tests.Ibp;

/// <summary>Real engine, writer and hub over scripted HID: every model, the MEK 4 included, streams an animated look.</summary>
public class IbpStaticOnlyWriterTests
{
    /// <summary>A different color every frame.</summary>
    private sealed class Cycling : IEffect
    {
        private int _n;
        public string Name => "cycling";
        public void RenderFrame(CanvasBuffer canvas, double tickMs)
        {
            var n = Interlocked.Increment(ref _n);
            canvas.Fill((byte)n, (byte)(n * 7), (byte)(n * 13));
        }
        public void Dispose() { }
    }

    private sealed class Rig : IDisposable
    {
        public readonly IbpPeripheralHubTests.ScriptedEnumerator Hid = new();
        public readonly InMemoryConfigStore Store = new();
        public readonly LightingEngine Engine = new() { FrameIntervalMs = 5 };
        public readonly IbpPeripheralHub Hub;
        public readonly IbpPeripheralLightingFrameWriter Writer;
        // The hub's clock moves a second per writer tick, so no rate cap holds a frame back.
        private long _now = 1;
        private readonly object _frameSync = new();
        private int _frames;

        public Rig(params IbpPeripheralModel[] models)
        {
            foreach (var m in models) Hid.AddUnit(m, "S" + m.ProductId);
            Hub = new IbpPeripheralHub(Hid, () => _now, matchOnLinux: true);
            Assert.True(Hub.Reconcile(IbpPeripheralHubTests.AllowAll));
            var frames = Hub.Attached.Select((u, i) =>
                new DeviceFrame(i, u.DeviceId + IbpPeripheralLightingDeviceProvider.LedsSuffix, u.Model.LedCount)).ToArray();
            Engine.UpdateDevices(frames);
            Engine.OnFrame += _ =>
            {
                lock (_frameSync)
                {
                    _frames++;
                    Monitor.PulseAll(_frameSync);
                }
            };
            Writer = new IbpPeripheralLightingFrameWriter(Engine, Hub, Store, new Np50IdentifyTracker());
        }

        public IbpPeripheralHubTests.ScriptedHidDevice Device(IbpPeripheralModel m) => Hid.Opened[$"{m.Id}-S{m.ProductId}-vendor"];

        public string DeviceId(IbpPeripheralModel m) => Hub.Attached.Single(a => a.Model == m).DeviceId;

        /// <summary>Writer ticks, each after a fresh engine frame.</summary>
        public void Pump(int ticks)
        {
            for (var i = 0; i < ticks; i++)
            {
                lock (_frameSync)
                {
                    var seen = _frames;
                    var end = Environment.TickCount64 + 1000;
                    while (_frames == seen && Environment.TickCount64 < end) Monitor.Wait(_frameSync, 20);
                }
                _now += Stopwatch.Frequency;
                Writer.Tick();
            }
        }

        public void Dispose()
        {
            Engine.Dispose();
            Hub.Dispose();
        }
    }

    [Fact]
    public void Ibp_models_stream_an_animated_look()
    {
        var km7 = IbpPeripheralProtocol.Km7Keyboard;
        var mk11 = IbpPeripheralProtocol.Mk11Keyboard;
        var mek4 = IbpPeripheralProtocol.Mek4Keyboard;
        using var rig = new Rig(km7, mk11, mek4);
        rig.Engine.SetEffect(new Cycling());
        rig.Pump(30);

        // KM7: a software-mode report, then three reports per tick from the first frame on.
        Assert.True(rig.Device(km7).Features.Count >= 1 + 3 * 25);
        // MK11: seven reports per changed frame, every tick here because the hub clock clears its gap.
        Assert.True(rig.Device(mk11).Features.Count >= 7 * 25);
        // MEK 4: one report per changed frame, every tick here.
        Assert.True(rig.Device(mek4).Features.Count >= 25);
    }
}
