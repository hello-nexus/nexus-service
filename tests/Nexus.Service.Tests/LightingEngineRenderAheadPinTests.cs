using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Lighting.Engine.Effects;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests;

public class LightingEngineRenderAheadPinTests
{
    private static DeviceFrame[] Devices() => new[]
    {
        new DeviceFrame(0, "d-0", 4, x: 0, y: 100),
        new DeviceFrame(1, "d-1", 4, x: 100, y: 100),
        new DeviceFrame(2, "d-2", 4, x: 200, y: 100),
    };

    private static DevicePin Pin(string kind, string? effect = null) => new() { Kind = kind, Effect = effect };

    // Live ticks are Unix milliseconds; any tick below this is an ahead-window tick the tests chose.
    private const double LiveClockFloorMs = 1e11;

    // Red follows the render time, so a window sampled from "now" instead of its own ticks shows the wrong value.
    private sealed class TickRedEffect : IClockOnlyEffect
    {
        public string Name => "tickred";
        public void RenderFrame(CanvasBuffer canvas, double tickMs) => canvas.Fill((byte)(tickMs % 256), 0, 0);
        public void Dispose() { }
    }

    private sealed class RampEffect : IClockOnlyEffect
    {
        public string Name => "ramp";
        public void RenderFrame(CanvasBuffer canvas, double tickMs)
        {
            for (var y = 0; y < canvas.Height; y++)
            {
                for (var x = 0; x < canvas.Width; x++)
                {
                    var t = canvas.Width > 1 ? (float)x / (canvas.Width - 1) : 0f;
                    canvas.SetPixel(x, y, (byte)(255 * (1 - t)), 0, (byte)(255 * t));
                }
            }
        }
        public void Dispose() { }
    }

    // Stands for a source that reads live input: not clock-only, so it must not roll.
    private sealed class LiveInputEffect : IEffect
    {
        public string Name => "live";
        public void RenderFrame(CanvasBuffer canvas, double tickMs) => canvas.Fill(9, 9, 9);
        public void Dispose() { }
    }

    private sealed class Rig : IDisposable
    {
        public readonly DevicePinTracker Pins = new();
        public readonly LightingEngine Engine;
        public string Tag = "t";
        public Func<string, IEffect?> Build = _ => new TickRedEffect();
        private readonly bool _anchor;

        // d-2 carries a working animate pin, which is what lets a non-shader global roll; every request includes it.
        public Rig(IEffect? global = null, bool anchor = true)
        {
            _anchor = anchor;
            Engine = new LightingEngine
            {
                Pins = Pins,
                FrameIntervalMs = 10,
                PinLookTag = key => key == "anchor" ? "a" : Tag,
                PinEffectFactory = (key, _) => key == "anchor" ? new TickRedEffect() : Build(key),
                StaticPinEffectFactory = _ => new FlatColorEffect(0, 0, 255),
            };
            Engine.UpdateDevices(Devices());
            Engine.SetEffect(global ?? new FlatColorEffect(0, 255, 0));
            if (anchor)
            {
                Pins.Set("d-2", Pin(DevicePinKinds.Animate, "anchor"));
            }
        }

        private string[] With(string[] ids) => _anchor ? ids.Append("d-2").ToArray() : ids;

        public bool Can(params string[] ids) => Engine.CanRenderAhead(With(ids));

        public string[] Ids(params string[] ids) => With(ids);

        public AheadRequest Request(long[] ticks, params string[] ids) => Engine.RequestAhead(With(ids), ticks);

        public void Dispose() => Engine.Dispose();

        public async Task<bool> RollsEventually(params string[] ids)
        {
            var end = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < end)
            {
                if (Can(ids)) return true;
                await Task.Delay(10);
            }
            return false;
        }

        public async Task<bool> RollsEventuallyBriefly(params string[] ids)
        {
            await WaitFrames(60);
            return Can(ids);
        }

        public async Task WaitFrames(int frames)
        {
            var seen = 0;
            Action<ReadOnlyMemory<byte>> handler = _ => Interlocked.Increment(ref seen);
            Engine.OnFrame += handler;
            try
            {
                var end = Environment.TickCount64 + 5000;
                while (Volatile.Read(ref seen) < frames && Environment.TickCount64 < end)
                {
                    await Task.Delay(5);
                }
            }
            finally
            {
                Engine.OnFrame -= handler;
            }
        }

        // The engine publishes pin state on its own thread, so a signature read right after an edit may still be the old one.
        public async Task<int> SignatureChangesFrom(string[] ids, int before)
        {
            var end = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < end)
            {
                var now = Engine.AheadSignature(ids);
                if (now != before) return now;
                await Task.Delay(5);
            }
            Assert.Fail("the ahead signature never moved");
            return before;
        }

        public async Task<bool> BecomesFalse(params string[] ids)
        {
            var end = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < end)
            {
                if (!Can(ids)) return true;
                await Task.Delay(2);
            }
            return false;
        }

        public async Task<DeviceFrame[][]> Window(long[] ticks, params string[] ids)
        {
            Assert.True(await RollsEventually(ids));
            var req = Engine.RequestAhead(With(ids), ticks);
            Assert.True(req.Done.Wait(TimeSpan.FromSeconds(5)));
            Assert.NotNull(req.Frames);
            return req.Frames!;
        }
    }

    [Fact]
    public async Task A_long_window_in_pieces_lets_another_devices_request_in_between_and_the_whole_window_still_arrives()
    {
        using var rig = new Rig(new RampEffect());
        Assert.True(await rig.RollsEventually("d-0", "d-1"));
        var ticks = Enumerable.Range(0, 640).Select(i => (long)i * 50).ToArray();
        var other = Enumerable.Range(0, 30).Select(i => (long)i * 50).ToArray();

        // One request for the whole window: another device's request queued behind it waits for all of it.
        var whole = rig.Request(ticks, "d-0");
        var behind = rig.Request(other, "d-1");
        Assert.True(behind.Done.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(whole.Done.IsSet);

        // The same window in pieces: the request queued after the first piece is served before the window is complete.
        var pieces = new ChunkedAhead(rig.Engine, rig.Ids("d-0"), ticks);
        Assert.Null(pieces.Poll());
        var queuedAt = Environment.TickCount64;
        var between = rig.Request(other, "d-1");
        var finished = false;
        while (!between.Done.IsSet)
        {
            finished = pieces.Poll() is true;
            Assert.False(finished, "the window completed before the other request was served");
            await Task.Delay(2);
        }
        var waitedMs = Environment.TickCount64 - queuedAt;
        Assert.NotNull(between.Frames);
        // A rolling-window writer for another device gives a window up after this long.
        Assert.True(waitedMs < 1350, $"waited {waitedMs} ms");
        bool? result;
        var end = Environment.TickCount64 + 20_000;
        while ((result = pieces.Poll()) is null && Environment.TickCount64 < end)
        {
            await Task.Delay(2);
        }
        Assert.True(result);
        Assert.All(pieces.Frames, frame => Assert.NotNull(frame));
        Assert.Equal(ticks.Length, pieces.Frames.Length);
    }

    [Fact]
    public async Task A_render_whose_context_went_stale_is_dropped_so_the_next_one_does_not_wait_behind_it()
    {
        using var rig = new Rig(new RampEffect());
        Assert.True(await rig.RollsEventually("d-0"));
        var writer = new HydroShift2LightingFrameWriter(rig.Engine, null!, null!, null!);
        var ticks = Enumerable.Range(0, 640).Select(i => (long)i * 50).ToArray();

        writer.RequestWindow(rig.Ids("d-0"), ticks, "a");
        Assert.True(writer.HasAheadInFlight);
        Assert.False(writer.DiscardStaleAhead("a"));
        Assert.True(writer.HasAheadInFlight);

        Assert.True(writer.DiscardStaleAhead("b"));
        Assert.False(writer.HasAheadInFlight);
        writer.RequestWindow(rig.Ids("d-0"), ticks[..32], "b");
        Assert.True(writer.HasAheadInFlight);
    }

    private static byte[] Led(DeviceFrame frame, int i) => frame.LedBytes.ToArray().Skip(i * 3).Take(3).ToArray();

    [Theory]
    [InlineData(DevicePinKinds.Static, "red")]
    [InlineData(DevicePinKinds.Animate, "plasma")]
    public async Task Static_and_animate_pins_roll(string kind, string effect)
    {
        using var rig = new Rig(new RampEffect());
        rig.Pins.Set("d-0", Pin(kind, effect));
        Assert.True(await rig.RollsEventually("d-0"));
        Assert.True(rig.Can("d-0", "d-1"));
    }

    [Fact]
    public async Task A_pinned_animate_zone_rolls_under_a_frozen_global_and_renders_at_each_tick()
    {
        using var rig = new Rig(new RampEffect());
        rig.Engine.SetFrozen(true);
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        Assert.True(await rig.RollsEventually("d-0"));
        var frames = await rig.Window(new long[] { 10, 20 }, "d-0");
        Assert.Equal(new byte[] { 10, 0, 0 }, Led(frames[0][0], 0));
        Assert.Equal(new byte[] { 20, 0, 0 }, Led(frames[1][0], 0));
    }

    [Fact]
    public async Task A_zone_that_follows_a_frozen_global_stays_live_and_holds_back_its_chain()
    {
        using var rig = new Rig(new RampEffect());
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        Assert.True(await rig.RollsEventually("d-0", "d-1"));
        rig.Engine.SetFrozen(true);
        Assert.False(rig.Can("d-1"));
        Assert.False(rig.Can("d-0", "d-1"));
        Assert.True(rig.Can("d-0"));
        rig.Engine.SetFrozen(false);
        Assert.True(await rig.RollsEventually("d-0", "d-1"));
    }

    [Fact]
    public async Task A_frozen_global_with_only_static_pins_has_nothing_to_roll()
    {
        using var rig = new Rig(new RampEffect(), anchor: false);
        rig.Engine.SetFrozen(true);
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Static, "red"));
        await rig.WaitFrames(20);
        Assert.False(rig.Can("d-0"));
        Assert.False(rig.Can("d-1"));
    }

    [Theory]
    [InlineData(DevicePinKinds.Mirror)]
    [InlineData(DevicePinKinds.Media)]
    public async Task Mirror_and_media_pins_force_live(string kind)
    {
        using var rig = new Rig(new RampEffect());
        rig.Pins.Set("d-0", Pin(kind));
        Assert.True(await rig.RollsEventually("d-1"));
        await rig.WaitFrames(40);
        Assert.False(rig.Can("d-0"));
        Assert.False(rig.Can("d-0", "d-1"));
        Assert.True(rig.Can("d-1"));
    }

    [Fact]
    public async Task A_source_that_reads_live_input_forces_live()
    {
        using var rig = new Rig(new RampEffect());
        rig.Build = _ => new LiveInputEffect();
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        Assert.True(await rig.RollsEventually("d-1"));
        await rig.WaitFrames(40);
        Assert.False(rig.Can("d-0"));
        Assert.False(rig.Can("d-0", "d-1"));
        // The chain without that zone still rolls.
        Assert.True(rig.Can("d-1"));
    }

    [Fact]
    public async Task A_failed_pin_beside_a_working_one_keeps_the_chain_rolling_with_base_color_on_the_failed_zone()
    {
        using var rig = new Rig(new RampEffect());
        rig.Build = key => key == "good" ? new TickRedEffect() : null;
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "bad"));
        rig.Pins.Set("d-1", Pin(DevicePinKinds.Animate, "good"));
        var frames = await rig.Window(new long[] { 10, 20 }, "d-0", "d-1");
        Assert.Equal(new byte[] { 10, 0, 0 }, Led(frames[0][1], 0));
        Assert.Equal(new byte[] { 20, 0, 0 }, Led(frames[1][1], 0));
        // Base canvas ramp, not the pinned red.
        Assert.NotEqual(Led(frames[0][1], 0), Led(frames[0][0], 0));
        Assert.True(Led(frames[0][0], 0)[2] > 0 || Led(frames[0][0], 0)[0] > 0);
    }

    [Fact]
    public async Task A_pinned_zone_is_rendered_at_each_requested_tick_not_at_now()
    {
        using var rig = new Rig();
        rig.Build = _ => new TickRedEffect();
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        var frames = await rig.Window(new long[] { 10, 20, 30 }, "d-0", "d-1");
        Assert.Equal(new byte[] { 10, 0, 0 }, Led(frames[0][0], 0));
        Assert.Equal(new byte[] { 20, 0, 0 }, Led(frames[1][0], 0));
        Assert.Equal(new byte[] { 30, 0, 0 }, Led(frames[2][0], 0));
        Assert.All(frames, f => Assert.Equal(new byte[] { 0, 255, 0 }, Led(f[1], 0)));
    }

    [Fact]
    public async Task A_device_pinned_to_the_active_effect_keeps_the_main_canvas()
    {
        using var rig = new Rig(new RampEffect());
        rig.Build = _ => new TickRedEffect();
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "ramp"));
        rig.Pins.Set("d-1", Pin(DevicePinKinds.Animate, "plasma"));
        var frames = await rig.Window(new long[] { 10 }, "d-0", "d-1");
        Assert.Equal(new byte[] { 10, 0, 0 }, Led(frames[0][1], 0));
        // d-0 reads the ramp, not the tick-red pin source.
        Assert.NotEqual(10, Led(frames[0][0], 0)[0]);
        Assert.True(Led(frames[0][0], 0)[2] > 0 || Led(frames[0][0], 0)[0] > 10);
    }

    [Fact]
    public async Task A_sweep_pin_maps_by_layout_like_a_plain_pin()
    {
        using var rig = new Rig(new TickRedEffect());
        rig.Build = _ => new RampEffect();
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "rainbow"));
        rig.Pins.Set("d-1", Pin(DevicePinKinds.Animate, "plasma"));
        var frames = await rig.Window(new long[] { 5 }, "d-0", "d-1");
        var sweepSpread = Led(frames[0][0], 0)[0] - Led(frames[0][0], 3)[0];
        var plainSpread = Led(frames[0][1], 0)[0] - Led(frames[0][1], 3)[0];
        // Pins come from the advanced page: neither reads the whole frame.
        Assert.True(sweepSpread < 100, $"sweep spread {sweepSpread}");
        Assert.True(plainSpread < 100, $"plain spread {plainSpread}");
        Assert.True(Math.Abs(sweepSpread - plainSpread) < 20, $"sweep {sweepSpread} vs plain {plainSpread}");
    }

    [Fact]
    public async Task A_static_color_pin_overrides_the_global_effect_in_the_window()
    {
        using var rig = new Rig();
        rig.Pins.Set("d-0", new DevicePin { Kind = DevicePinKinds.Static, Color = "#102030" });
        var frames = await rig.Window(new long[] { 1, 2, 3 }, "d-0", "d-1");
        foreach (var f in frames)
        {
            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(new byte[] { 0x10, 0x20, 0x30 }, Led(f[0], i));
            }
            Assert.Equal(new byte[] { 0, 255, 0 }, Led(f[1], 0));
        }
    }

    [Fact]
    public async Task A_static_effect_pin_shows_its_own_look_in_the_window()
    {
        using var rig = new Rig(new RampEffect());
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Static, "red"));
        var frames = await rig.Window(new long[] { 1, 2 }, "d-0", "d-1");
        Assert.All(frames, f => Assert.Equal(new byte[] { 0, 0, 255 }, Led(f[0], 0)));
    }

    [Fact]
    public async Task A_pinned_look_change_restarts_only_that_zones_settle_window()
    {
        using var rig = new Rig(new RampEffect());
        rig.Build = _ => new TickRedEffect();
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        Assert.True(await rig.RollsEventually("d-0", "d-1"));
        rig.Tag = "t2";
        Assert.True(await rig.BecomesFalse("d-0"));
        Assert.True(rig.Can("d-1"));
        Assert.True(await rig.RollsEventually("d-0"));
    }

    [Fact]
    public async Task A_pin_edit_on_another_zone_does_not_disturb_a_chain_without_it()
    {
        using var rig = new Rig(new RampEffect());
        Assert.True(await rig.RollsEventually("d-0"));
        rig.Pins.Set("d-1", Pin(DevicePinKinds.Animate, "plasma"));
        for (var i = 0; i < 20; i++)
        {
            Assert.True(rig.Can("d-0"));
            await rig.WaitFrames(2);
        }
    }

    [Fact]
    public async Task Flat_rolls_only_beside_an_animate_pin()
    {
        using var rig = new Rig(anchor: false);
        Assert.False(await rig.RollsEventuallyBriefly("d-0", "d-1"));
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        rig.Build = _ => new TickRedEffect();
        Assert.True(await rig.RollsEventually("d-0", "d-1"));
        Assert.False(rig.Can("d-1"));
    }

    [Fact]
    public async Task Swapping_the_global_restarts_the_settle_window_of_a_chain_that_follows_it()
    {
        using var rig = new Rig();
        rig.Build = _ => new TickRedEffect();
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        Assert.True(await rig.RollsEventually("d-0", "d-1"));
        rig.Engine.SetEffect(new FlatColorEffect(1, 2, 3));
        Assert.True(await rig.BecomesFalse("d-0", "d-1"));
        Assert.True(await rig.RollsEventually("d-0", "d-1"));
        rig.Engine.SetEffect(new RampEffect());
        Assert.True(await rig.BecomesFalse("d-0", "d-1"));
        Assert.True(await rig.RollsEventually("d-0", "d-1"));
    }

    // Stands for a global that reads live input (screen, media, audio). Counts renders at far-future ticks.
    private sealed class SpyGlobal : IEffect
    {
        public int AheadRenders;
        public string Name => "spyglobal";
        public void RenderFrame(CanvasBuffer canvas, double tickMs)
        {
            if (tickMs < LiveClockFloorMs) Interlocked.Increment(ref AheadRenders);
            canvas.Fill(9, 9, 9);
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task A_chain_pinned_entirely_to_clock_only_sources_rolls_under_a_live_global_without_rendering_it()
    {
        var spy = new SpyGlobal();
        using var rig = new Rig(spy);
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        rig.Pins.Set("d-1", new DevicePin { Kind = DevicePinKinds.Static, Color = "#010203" });
        var frames = await rig.Window(new long[] { 10, 20 }, "d-0", "d-1");
        Assert.Equal(new byte[] { 10, 0, 0 }, Led(frames[0][0], 0));
        Assert.Equal(new byte[] { 20, 0, 0 }, Led(frames[1][0], 0));
        Assert.Equal(new byte[] { 1, 2, 3 }, Led(frames[0][1], 0));
        Assert.Equal(0, Volatile.Read(ref spy.AheadRenders));
    }

    [Fact]
    public async Task A_zone_that_follows_a_live_global_forces_the_chain_live()
    {
        using var rig = new Rig(new SpyGlobal());
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        Assert.True(await rig.RollsEventually("d-0"));
        await rig.WaitFrames(40);
        // d-1 has no pin and follows the global.
        Assert.False(rig.Can("d-0", "d-1"));
        Assert.False(rig.Can("d-1"));
        // A pin to the running global effect shows the global too.
        rig.Pins.Set("d-1", Pin(DevicePinKinds.Animate, "spyglobal"));
        await rig.WaitFrames(40);
        Assert.False(rig.Can("d-1"));
        Assert.True(rig.Can("d-0"));
    }

    [Fact]
    public async Task Swapping_the_global_leaves_a_fully_pinned_chain_rolling()
    {
        using var rig = new Rig(new RampEffect());
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        Assert.True(await rig.RollsEventually("d-0"));
        rig.Engine.SetEffect(new SpyGlobal());
        for (var i = 0; i < 20; i++)
        {
            Assert.True(rig.Can("d-0"));
            await rig.WaitFrames(2);
        }
    }

    // A global whose ahead renders take a fixed minimum time, to hold a request open deterministically.
    private sealed class SleepyGlobal : IClockOnlyEffect
    {
        public string Name => "sleepy";
        public void RenderFrame(CanvasBuffer canvas, double tickMs)
        {
            if (tickMs < LiveClockFloorMs) Thread.Sleep(8);
            canvas.Fill(9, 9, 9);
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task A_tombstone_expiring_mid_request_does_not_abandon_the_window()
    {
        using var rig = new Rig(new SleepyGlobal());
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        Assert.True(await rig.RollsEventually("d-0", "d-1"));
        rig.Pins.Clear("d-0");
        // The engine must have seen the removal (and made its tombstone) before the request begins.
        Assert.True(await rig.BecomesFalse("d-0"));
        // Every ahead frame sleeps, so the request lasts at least frames times the sleep however fast the
        // machine is, which outlives the tombstone's expiry.
        var ticks = Enumerable.Range(1, 150).Select(i => (long)i).ToArray();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var req = rig.Engine.RequestAhead(new[] { "d-0", "d-2" }, ticks);
        Assert.True(req.Done.Wait(TimeSpan.FromSeconds(30)));
        Assert.True(watch.ElapsedMilliseconds > 700, $"request finished in {watch.ElapsedMilliseconds} ms, before the tombstone could expire");
        Assert.NotNull(req.Frames);
    }

    // Without GL the broken shader never reports a failure, so these tests have nothing to observe.
    private static bool GpuAvailable(GpuContext gpu)
    {
        if (!gpu.Available)
        {
            gpu.EnsureInitializedLocked();
            gpu.WaitForInit(TimeSpan.FromSeconds(20));
        }
        return gpu.Available;
    }

    private static ShaderEffect FailingShader(GpuContext gpu) => new("broken", gpu, "this is not glsl");

    [Fact]
    public async Task A_pinned_shader_that_failed_without_throwing_keeps_its_chain_live()
    {
        using var gpu = new GpuContext(160, 90);
        if (!GpuAvailable(gpu)) return;
        using var rig = new Rig(new RampEffect());
        rig.Build = _ => FailingShader(gpu);
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        Assert.True(await rig.RollsEventually("d-1"));
        await rig.WaitFrames(60);
        Assert.False(rig.Can("d-0"));
        Assert.True(rig.Can("d-1"));
    }

    [Fact]
    public async Task A_global_shader_that_failed_is_not_time_pure()
    {
        using var gpu = new GpuContext(160, 90);
        if (!GpuAvailable(gpu)) return;
        using var rig = new Rig(new RampEffect());
        Assert.True(await rig.RollsEventually("d-1"));
        rig.Engine.SetEffect(FailingShader(gpu));
        await rig.WaitFrames(60);
        Assert.False(rig.Can("d-1"));
    }

    [Fact]
    public async Task The_ahead_signature_moves_when_a_zone_gains_a_pin_or_its_pinned_look_changes()
    {
        using var rig = new Rig(new RampEffect());
        Assert.True(await rig.RollsEventually("d-1"));
        var ids = new[] { "d-0" };
        var followsGlobal = rig.Engine.AheadSignature(ids);
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        var pinned = await rig.SignatureChangesFrom(ids, followsGlobal);
        Assert.True(await rig.RollsEventually("d-0"));
        pinned = rig.Engine.AheadSignature(ids);
        rig.Tag = "t2";
        await rig.SignatureChangesFrom(ids, pinned);
    }

    [Fact]
    public async Task The_ahead_signature_of_a_pinned_zone_ignores_a_global_change_and_other_zones()
    {
        using var rig = new Rig(new RampEffect());
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        Assert.True(await rig.RollsEventually("d-0"));
        var before = rig.Engine.AheadSignature(new[] { "d-0" });
        rig.Pins.Set("d-1", Pin(DevicePinKinds.Animate, "plasma"));
        rig.Engine.SetEffect(new FlatColorEffect(255, 0, 0));
        await rig.WaitFrames(20);
        Assert.Equal(before, rig.Engine.AheadSignature(new[] { "d-0" }));
    }

    [Fact]
    public async Task Removing_a_pin_moves_the_ahead_signature()
    {
        using var rig = new Rig(new RampEffect());
        var ids = new[] { "d-0" };
        var start = rig.Engine.AheadSignature(ids);
        rig.Pins.Set("d-0", Pin(DevicePinKinds.Animate, "plasma"));
        var pinned = await rig.SignatureChangesFrom(ids, start);
        rig.Pins.Clear("d-0");
        await rig.SignatureChangesFrom(ids, pinned);
    }

    [Fact]
    public void The_params_digest_depends_on_values_not_on_the_dictionary_instance()
    {
        var a = new Dictionary<string, float> { ["u_aHue"] = 0.1f, ["u_bHue"] = 0.5f };
        var b = new Dictionary<string, float> { ["u_bHue"] = 0.5f, ["u_aHue"] = 0.1f };
        var c = new Dictionary<string, float> { ["u_aHue"] = 0.2f, ["u_bHue"] = 0.5f };
        Assert.Equal(LightingEngine.ParamsDigest(a), LightingEngine.ParamsDigest(b));
        Assert.NotEqual(LightingEngine.ParamsDigest(a), LightingEngine.ParamsDigest(c));
        Assert.NotEqual(LightingEngine.ParamsDigest(null), LightingEngine.ParamsDigest(a));
    }

    [Fact]
    public async Task An_in_place_shader_edit_moves_the_signature_and_an_identical_repost_does_not()
    {
        using var gpu = new GpuContext(160, 90);
        if (!GpuAvailable(gpu)) return;
        using var rig = new Rig(new RampEffect());
        var shader = new ShaderEffect("breathing", gpu, "")
        {
            TestRender = (canvas, _) => { canvas.Fill(1, 2, 3); return true; },
            ExtraParams = new Dictionary<string, float> { ["u_aHue"] = 0.1f },
        };
        rig.Engine.SetEffect(shader);
        await rig.WaitFrames(20);
        var ids = new[] { "d-1" };
        var before = rig.Engine.AheadSignature(ids);
        shader.ExtraParams = new Dictionary<string, float> { ["u_aHue"] = 0.1f };
        await rig.WaitFrames(20);
        Assert.Equal(before, rig.Engine.AheadSignature(ids));
        shader.ExtraParams = new Dictionary<string, float> { ["u_aHue"] = 0.2f };
        await rig.SignatureChangesFrom(ids, before);
    }

    // The writer needs no unit to compute its loop context, so the zone is a bare engine frame.
    [Fact]
    public async Task The_hydroshift_loop_context_changes_after_a_pin_is_applied()
    {
        var ring = Nexus.Service.Lighting.HydroShift2LightingDeviceProvider.RingZoneId;
        var pins = new DevicePinTracker();
        using var engine = new LightingEngine { Pins = pins, FrameIntervalMs = 10, PinLookTag = _ => "t", PinEffectFactory = (_, _) => new TickRedEffect() };
        engine.UpdateDevices(new[] { new DeviceFrame(0, ring, 24, x: 0, y: 0) });
        engine.SetEffect(new RampEffect());
        var writer = new HydroShift2LightingFrameWriter(engine, null!, null!, null!);
        var settings = new NexusSettings();
        var blocks = HydroShift2LightingFrameWriter.BlocksFor(_ => false, out var total);
        var hold = new HashSet<string>();
        var ids = new[] { ring };
        var before = writer.LoopContext(settings, blocks, hold, total, ids);
        Assert.Equal(before, writer.LoopContext(settings, blocks, hold, total, ids));
        pins.Set(ring, Pin(DevicePinKinds.Animate, "plasma"));
        var end = Environment.TickCount64 + 5000;
        while (writer.LoopContext(settings, blocks, hold, total, ids) == before && Environment.TickCount64 < end)
        {
            await Task.Delay(5);
        }
        Assert.NotEqual(before, writer.LoopContext(settings, blocks, hold, total, ids));
    }

    [Fact]
    public async Task Swapping_in_an_identical_shader_keeps_the_signature_but_restarts_the_settle_window()
    {
        using var gpu = new GpuContext(160, 90);
        if (!GpuAvailable(gpu)) return;
        using var rig = new Rig(new RampEffect());
        ShaderEffect Make() => new("breathing", gpu, "")
        {
            TestRender = (canvas, _) => { canvas.Fill(1, 2, 3); return true; },
            ExtraParams = new Dictionary<string, float> { ["u_aHue"] = 0.1f },
        };
        rig.Engine.SetEffect(Make());
        Assert.True(await rig.RollsEventually("d-1"));
        var ids = new[] { "d-1" };
        var before = rig.Engine.AheadSignature(ids);
        rig.Engine.SetEffect(Make());
        Assert.True(await rig.BecomesFalse("d-1"));
        Assert.Equal(before, rig.Engine.AheadSignature(ids));
        Assert.True(await rig.RollsEventually("d-1"));
    }

    [Fact]
    public void The_params_digest_treats_null_and_empty_alike()
    {
        Assert.Equal(LightingEngine.ParamsDigest(null), LightingEngine.ParamsDigest(new Dictionary<string, float>()));
    }
}
