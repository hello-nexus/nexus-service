using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.Ibp;
using Xunit;

namespace Nexus.Service.Tests.Ibp;

/// <summary>
/// Real engine, writer and hub over scripted HID: a static-only model gets one
/// paused frame per look, other models stream as before.
/// </summary>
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

    /// <summary>Paints a stand-in until <see cref="Deliver"/>, like screen sync before its first capture.</summary>
    private sealed class Waiting : IEffect, IContentPendingEffect
    {
        private volatile bool _delivered;
        public string Name => "waiting";
        public bool ContentPending { get; private set; } = true;
        public void Deliver() => _delivered = true;
        public void RenderFrame(CanvasBuffer canvas, double tickMs)
        {
            ContentPending = !_delivered;
            if (_delivered) canvas.Fill(200, 10, 10);
            else canvas.Fill(20, 20, 24);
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
    public void Mek4_gets_one_paused_frame_of_an_animated_look_and_one_more_per_change()
    {
        var mek4 = IbpPeripheralProtocol.Mek4Keyboard;
        using var rig = new Rig(mek4);
        var dev = rig.Device(mek4);

        rig.Engine.SetEffect(new Cycling());
        rig.Pump(30);
        Assert.Single(dev.Features);

        // An in-place settings change (the animate path's SetFrozen) retakes the paused frame once.
        rig.Engine.SetFrozen(false);
        rig.Pump(30);
        Assert.Equal(2, dev.Features.Count);

        rig.Engine.SetEffect(new Cycling());
        rig.Pump(30);
        Assert.Equal(3, dev.Features.Count);

        // A brightness change re-composes the held frame: one write, no streaming after it.
        var zone = rig.DeviceId(mek4) + IbpPeripheralLightingDeviceProvider.LedsSuffix;
        rig.Store.Update(s => s.Devices.LightingDevicePrefs[zone] = new Nexus.Service.Persistence.LightingDevicePreference { Brightness = 40 });
        rig.Pump(30);
        Assert.Equal(4, dev.Features.Count);

        // Resume resends the held frame once.
        rig.Hub.OnSystemResumed();
        rig.Pump(30);
        Assert.Equal(5, dev.Features.Count);
    }

    [Fact]
    public void Mek4_goes_dark_once_on_blackout_and_relights_once_after_it()
    {
        var mek4 = IbpPeripheralProtocol.Mek4Keyboard;
        using var rig = new Rig(mek4);
        var dev = rig.Device(mek4);
        rig.Engine.SetEffect(new Cycling());
        rig.Pump(30);
        Assert.Single(dev.Features);

        rig.Engine.SetBlackout(true);
        rig.Pump(30);
        Assert.Equal(2, dev.Features.Count);
        Assert.All(dev.Features[^1].Skip(IbpPeripheralProtocol.Mek4ColorOffset), b => Assert.Equal(0, b));

        rig.Engine.SetBlackout(false);
        rig.Pump(30);
        Assert.Equal(3, dev.Features.Count);
        Assert.Contains(dev.Features[^1].Skip(IbpPeripheralProtocol.Mek4ColorOffset), b => b != 0);
    }

    [Fact]
    public void Other_ibp_models_keep_streaming_an_animated_look()
    {
        var km7 = IbpPeripheralProtocol.Km7Keyboard;
        var mk11 = IbpPeripheralProtocol.Mk11Keyboard;
        using var rig = new Rig(km7, mk11, IbpPeripheralProtocol.Mek4Keyboard);
        rig.Engine.SetEffect(new Cycling());
        rig.Pump(30);

        // KM7: a software-mode report, then three reports per tick from the first frame on.
        Assert.True(rig.Device(km7).Features.Count >= 1 + 3 * 25);
        // MK11: seven reports per changed frame, every tick here because the hub clock clears its gap.
        Assert.True(rig.Device(mk11).Features.Count >= 7 * 25);
        Assert.Single(rig.Device(IbpPeripheralProtocol.Mek4Keyboard).Features);
    }

    [Fact]
    public void Mek4_waits_for_real_content_before_taking_its_paused_frame()
    {
        var mek4 = IbpPeripheralProtocol.Mek4Keyboard;
        using var rig = new Rig(mek4);
        var dev = rig.Device(mek4);
        var effect = new Waiting();
        rig.Engine.SetEffect(effect);
        rig.Pump(20);
        Assert.Empty(dev.Features);

        effect.Deliver();
        rig.Pump(20);
        var frame = Assert.Single(dev.Features);
        Assert.Equal(200, frame[IbpPeripheralProtocol.Mek4ColorOffset]);
    }

    [Fact]
    public void Mek4_retakes_its_paused_frame_on_in_place_look_edits_and_led_locks()
    {
        var mek4 = IbpPeripheralProtocol.Mek4Keyboard;
        using var rig = new Rig(mek4);
        var dev = rig.Device(mek4);
        var locks = new LedColorLockTracker();
        rig.Engine.LedColorLocks = locks;
        rig.Engine.SetEffect(new Cycling());
        rig.Pump(30);
        Assert.Single(dev.Features);

        // Screen or media post-process, preset slot params, LED editor overlays.
        rig.Engine.InvalidateLook();
        rig.Pump(30);
        Assert.Equal(2, dev.Features.Count);

        Assert.True(locks.Set(rig.DeviceId(mek4) + IbpPeripheralLightingDeviceProvider.LedsSuffix, new[] { 0 }, "#00ff00"));
        rig.Pump(30);
        Assert.Equal(3, dev.Features.Count);
        var at = IbpPeripheralProtocol.Mek4ColorOffset + mek4.Leds[0].WireSlot * 3;
        Assert.Equal(new byte[] { 0, 255, 0 }, dev.Features[^1].Skip(at).Take(3));
    }

    [Fact]
    public void Paused_mek4_goes_dark_on_lock_and_relights_on_unlock()
    {
        var mek4 = IbpPeripheralProtocol.Mek4Keyboard;
        using var rig = new Rig(mek4);
        var dev = rig.Device(mek4);
        rig.Engine.SetEffect(new Cycling());
        rig.Pump(30);
        rig.Engine.SetPaused(true);
        rig.Pump(30);
        Assert.Single(dev.Features);

        Assert.True(rig.Engine.BeginBlackoutFade(TimeSpan.FromMilliseconds(50)));
        rig.Pump(40);
        Assert.Equal(2, dev.Features.Count);
        Assert.All(dev.Features[^1].Skip(IbpPeripheralProtocol.Mek4ColorOffset), b => Assert.Equal(0, b));

        Assert.True(rig.Engine.BeginBlackoutRelease(TimeSpan.FromMilliseconds(50)));
        rig.Pump(40);
        Assert.Equal(3, dev.Features.Count);
        Assert.Contains(dev.Features[^1].Skip(IbpPeripheralProtocol.Mek4ColorOffset), b => b != 0);
    }

    [Fact]
    public void Mek4_ignores_device_refreshes_and_retakes_once_when_its_own_frame_moves()
    {
        var mek4 = IbpPeripheralProtocol.Mek4Keyboard;
        using var rig = new Rig(mek4, IbpPeripheralProtocol.Km7Keyboard);
        var dev = rig.Device(mek4);
        rig.Engine.SetEffect(new Cycling());
        rig.Pump(30);
        Assert.Single(dev.Features);

        rig.Engine.UpdateDevices(rig.Engine.Devices.ToArray());
        rig.Pump(30);
        Assert.Single(dev.Features);

        // The canvas layout mirror moves frames in place.
        var own = rig.Engine.Devices.Single(d => d.Id == rig.DeviceId(mek4) + IbpPeripheralLightingDeviceProvider.LedsSuffix);
        own.X += 40;
        rig.Pump(30);
        Assert.Equal(2, dev.Features.Count);

        rig.Engine.Devices.Single(d => d.Id != own.Id).X += 40;
        rig.Pump(30);
        Assert.Equal(2, dev.Features.Count);
    }
}
