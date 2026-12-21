using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Effects;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3LightingFrameWriterTests
{
    [Fact]
    public void TryFitClock_recovers_the_rf_clock_line_and_rejects_implausible_slopes()
    {
        var samples = new List<(double Utc, double Rf)>();
        for (var i = 0; i < 8; i++)
        {
            var utc = 1_000_000.0 + i * 250;
            samples.Add((utc, 5_000 + 1.6002 * utc));
        }

        Assert.True(Slv3LightingFrameWriter.TryFitClock(samples, out var a, out var b));
        Assert.Equal(1.6002, b, 6);
        Assert.Equal(5_000, a, 3);

        Assert.False(Slv3LightingFrameWriter.TryFitClock(samples.GetRange(0, 3), out _, out _));
        var fast = samples.ConvertAll(x => (x.Utc, x.Rf * 2));
        Assert.False(Slv3LightingFrameWriter.TryFitClock(fast, out _, out _));
    }

    [Fact]
    public void WindowTickTimes_render_each_slot_at_the_middle_of_the_frame_it_plays()
    {
        const double A = 12_345, B = 1.6003;
        const long FirstFrame = 987_654;
        var ticks = Slv3LightingFrameWriter.WindowTickTimes(A, B, FirstFrame);

        Assert.Equal(Slv3LightingFrameWriter.WindowFrames, ticks.Length);
        var slots = new HashSet<int>();
        for (var k = 0; k < ticks.Length; k++)
        {
            var frame = (long)Math.Floor((A + B * ticks[k]) / Slv3LightingFrameWriter.WindowIntervalTicks);
            Assert.Equal(FirstFrame + k, frame);
            slots.Add(Slv3LightingFrameWriter.WindowSlot(frame));
        }
        Assert.Equal(Slv3LightingFrameWriter.WindowFrames, slots.Count);
    }

    private static readonly byte[] FanMac = Convert.FromHexString("112233445566");

    private static (Slv3Hub Hub, Slv3TestHub.FakeSlv3Network Net, Slv3TestHub.FakeTxTransport Tx,
        Slv3LightingDeviceProvider Provider, LightingEngine Engine, Slv3LightingFrameWriter Writer, List<DeviceFrame> Frames)
        CreateBoundSetup(Func<long>? clock = null)
    {
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
        Assert.True(hub.DriveTick());

        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var frames = new List<DeviceFrame>(provider.BuildFrames(0));

        var engine = new LightingEngine();
        engine.UpdateDevices(frames.ToArray());

        // Default clock advances 200 ms per tick (> the writer's
        // MinPushIntervalMs) so each Tick() is a fresh push - the RGB rate-limit
        // isn't what most tests exercise. Tick_rate_limits_* passes its own clock.
        var autoClock = 0L;
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider,
            clock ?? (() => { autoClock += 200 * TimeSpan.TicksPerMillisecond; return autoClock; }));
        return (hub, net, tx, provider, engine, writer, frames);
    }

    private static void FillAll(IReadOnlyList<DeviceFrame> frames, byte r, byte g, byte b)
    {
        foreach (var frame in frames)
        {
            frame.Fill(r, g, b);
            // The engine publishes at the end of its tick; the writer reads the
            // published frame, so a test that paints has to publish too.
            frame.Publish();
        }
    }

    private static List<byte[]> RgbSyncFrames(Slv3TestHub.FakeTxTransport tx) =>
        tx.SentFrames.FindAll(f => f.Length >= 6 && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync);

    [Fact]
    public void Tick_streams_composed_colors_to_a_bound_fan_chain()
    {
        var (_, _, tx, _, _, writer, frames) = CreateBoundSetup();
        FillAll(frames, 10, 20, 30);

        writer.Tick();

        // Header packet sent 4x plus at least one data packet.
        Assert.True(RgbSyncFrames(tx).Count >= 5);
    }

    // An engine with an effect set holds a chain whose frame is unrendered. The loop renders its first tick and then
    // sleeps for the long period, so frames the test swaps in stay exactly as the rebuild left them.
    private static async Task StartActiveEngine(LightingEngine engine)
    {
        engine.FrameIntervalMs = 600_000;
        var first = new TaskCompletionSource<bool>();
        engine.FramePublished += () => first.TrySetResult(true);
        engine.SetEffect(new FlatColorEffect(0, 0, 0));
        await Task.WhenAny(first.Task, Task.Delay(5000));
        Assert.True(first.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Tick_does_not_upload_black_for_a_chain_with_no_engine_frame()
    {
        var (_, _, tx, _, engine, writer, frames) = CreateBoundSetup();
        try
        {
            await StartActiveEngine(engine);
            // The engine's device list lacks this chain's frame (a rebuild is pending).
            engine.UpdateDevices(new[] { new DeviceFrame(0, "other-device", 4) });
            frames[0].Fill(159, 0, 113);
            frames[0].Publish();

            writer.Tick();

            Assert.Empty(RgbSyncFrames(tx));
        }
        finally
        {
            engine.Stop();
        }
    }

    [Fact]
    public async Task Tick_holds_a_chain_whose_rebuilt_frame_lands_before_the_engine_paints_it()
    {
        var (_, _, tx, _, engine, writer, frames) = CreateBoundSetup();
        try
        {
            await StartActiveEngine(engine);
            FillAll(frames, 159, 0, 113);
            writer.Tick();
            var sent = RgbSyncFrames(tx).Count;
            Assert.True(sent > 0);

            // A neighbor left and rejoined: the chain's frame is rebuilt zeroed and unpublished.
            var fresh = frames.ConvertAll(f => new DeviceFrame(f.Index, f.Id, f.LedCount));
            engine.UpdateDevices(fresh.ToArray());
            writer.Tick();
            writer.Tick();
            Assert.Equal(sent, RgbSyncFrames(tx).Count);

            // Once the engine paints it, the new color streams.
            FillAll(fresh, 0, 255, 0);
            writer.Tick();
            Assert.True(RgbSyncFrames(tx).Count > sent);
        }
        finally
        {
            engine.Stop();
        }
    }

    [Fact]
    public void Tick_streams_black_to_a_new_chain_while_lighting_is_off()
    {
        var (_, _, tx, _, engine, writer, frames) = CreateBoundSetup();
        // No effect (lighting Off): a chain that binds now gets black, as before.
        engine.UpdateDevices(frames.ConvertAll(f => new DeviceFrame(f.Index, f.Id, f.LedCount)).ToArray());

        writer.Tick();

        Assert.True(RgbSyncFrames(tx).Count > 0);
    }

    [Fact]
    public void Tick_still_sends_a_published_black_frame()
    {
        var (_, _, tx, _, _, writer, frames) = CreateBoundSetup();
        FillAll(frames, 159, 0, 113);
        writer.Tick();
        var sent = RgbSyncFrames(tx).Count;

        // The engine's suspend fade and a user-chosen black both publish zeros.
        FillAll(frames, 0, 0, 0);
        writer.Tick();

        Assert.True(RgbSyncFrames(tx).Count > sent);
    }

    [Fact]
    public void Tick_streams_a_bound_strimer_as_one_cable_in_wire_order()
    {
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 2, FanCount = 0 });
        Assert.True(hub.DriveTick());

        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var frame = Assert.Single(provider.BuildFrames(0));
        Assert.Equal(6 * 22, frame.LedCount);
        var engine = new LightingEngine();
        engine.UpdateDevices(new[] { frame });
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider, () => 200 * TimeSpan.TicksPerMillisecond);
        // LED n painted red = n so the wire order is checkable after decode.
        for (var n = 0; n < frame.LedCount; n++)
        {
            frame.SetLed(n, (byte)n, 0, 0);
        }
        frame.Publish();

        writer.Tick();

        // Header packet (RF payload index 0 in chunk-seq-0 USB frame): RF [18]
        // packet index at USB [22], RF [27] LED count at USB [31].
        var sync = RgbSyncFrames(tx);
        var header = sync.Find(f => f[22] == 0);
        Assert.NotNull(header);
        Assert.Equal(6 * 22, header![31]);

        // Reassemble the data parts and decode: LED n at n * 3, R,G,B
        // interleaved, through BuildFrameBuffer's full-brightness scale.
        var compressedLen = (header[24] << 24) | (header[25] << 16) | (header[26] << 8) | header[27];
        var payloads = ReassembleRfPayloads(tx);
        var compressed = new List<byte>();
        foreach (var payload in payloads)
        {
            if (payload[1] != Slv3Protocol.RfRgbSync || payload[18] == 0) continue;
            compressed.AddRange(payload.AsSpan(Slv3RgbFrame.DataPacketOffset, Slv3RgbFrame.DataPacketChunk).ToArray());
        }
        var (_, raw) = TinyUz.Decompress(compressed.ToArray().AsSpan(0, compressedLen));
        Assert.Equal(6 * 22 * 3, raw.Length);
        for (var n = 0; n < 6 * 22; n++)
        {
            Assert.Equal((byte)((n * 255) >> 8), raw[n * 3]);
            Assert.Equal(0, raw[n * 3 + 1]);
        }
    }

    [Fact]
    public void Tick_interleaves_uneven_rings_fan_by_fan_on_the_wire()
    {
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 3, FansType = 63 });
        Assert.True(hub.DriveTick());

        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var frames = provider.BuildFrames(0).ToArray();
        const int inner = 4, outer = 5, fans = 3;
        Assert.Equal(2, frames.Length);
        Assert.Equal(fans * inner, frames[0].LedCount);
        Assert.Equal(fans * outer, frames[1].LedCount);
        var engine = new LightingEngine();
        engine.UpdateDevices(frames);
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider, () => 200 * TimeSpan.TicksPerMillisecond);
        // Red numbers every ring LED: the inner zone's LEDs first, then the outer's.
        for (var n = 0; n < frames[0].LedCount; n++) frames[0].SetLed(n, (byte)n, 0, 0);
        for (var n = 0; n < frames[1].LedCount; n++) frames[1].SetLed(n, (byte)(fans * inner + n), 0, 0);
        frames[0].Publish();
        frames[1].Publish();

        writer.Tick();

        var sync = RgbSyncFrames(tx);
        var header = sync.Find(f => f[22] == 0);
        Assert.NotNull(header);
        var compressedLen = (header![24] << 24) | (header[25] << 16) | (header[26] << 8) | header[27];
        var compressed = new List<byte>();
        foreach (var payload in ReassembleRfPayloads(tx))
        {
            if (payload[1] != Slv3Protocol.RfRgbSync || payload[18] == 0) continue;
            compressed.AddRange(payload.AsSpan(Slv3RgbFrame.DataPacketOffset, Slv3RgbFrame.DataPacketChunk).ToArray());
        }
        var (_, raw) = TinyUz.Decompress(compressed.ToArray().AsSpan(0, compressedLen));
        Assert.Equal(fans * (inner + outer) * 3, raw.Length);
        for (var f = 0; f < fans; f++)
        {
            for (var i = 0; i < inner; i++)
            {
                Assert.Equal((byte)(((f * inner + i) * 255) >> 8), raw[(f * (inner + outer) + i) * 3]);
            }
            for (var i = 0; i < outer; i++)
            {
                var source = fans * inner + f * outer + i;
                Assert.Equal((byte)((source * 255) >> 8), raw[(f * (inner + outer) + inner + i) * 3]);
            }
        }
    }

    [Fact]
    public void Tick_streams_a_bound_lancool217_as_one_96_led_frame()
    {
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 65, FanCount = 2, FansType = 1 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var frame = Assert.Single(provider.BuildFrames(0));
        Assert.Equal(96, frame.LedCount);
        var engine = new LightingEngine();
        engine.UpdateDevices(new[] { frame });
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider, () => 200 * TimeSpan.TicksPerMillisecond);
        FillAll(new[] { frame }, 10, 20, 30);

        writer.Tick();

        var header = RgbSyncFrames(tx).Find(f => f[22] == 0);
        Assert.NotNull(header);
        Assert.Equal(96, header![31]);
    }

    [Fact]
    public void Tick_streams_a_lancool217_even_with_a_preset_stored_for_its_chain()
    {
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 65, FanCount = 2, FansType = 1 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        SetStrimer(store, ls => ls.Mode = "rainbow");
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var frame = Assert.Single(provider.BuildFrames(0));
        var engine = new LightingEngine();
        engine.UpdateDevices(new[] { frame });
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider, () => 200 * TimeSpan.TicksPerMillisecond);
        FillAll(new[] { frame }, 10, 20, 30);

        writer.Tick();

        Assert.NotEmpty(RgbSyncFrames(tx));
    }

    [Fact]
    public void Tick_streams_a_bound_hydroshift_pump_ring_as_one_24_led_frame()
    {
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 11, FanCount = 0, CoolantTempC = 29 });
        Assert.True(hub.DriveTick());

        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var frame = Assert.Single(provider.BuildFrames(0));
        Assert.Equal(24, frame.LedCount);
        var engine = new LightingEngine();
        engine.UpdateDevices(new[] { frame });
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider, () => 200 * TimeSpan.TicksPerMillisecond);
        FillAll(new[] { frame }, 10, 20, 30);

        writer.Tick();

        var header = RgbSyncFrames(tx).Find(f => f[22] == 0);
        Assert.NotNull(header);
        Assert.Equal(24, header![31]);
    }

    private static (Slv3Hub Hub, Slv3TestHub.FakeTxTransport Tx, InMemoryConfigStore Store, LightingEngine Engine, Slv3LightingFrameWriter Writer)
        CreateStrimerSetup(Func<long> clock) => CreateStrimerSetup(clock, new Np50IdentifyTracker());

    private static (Slv3Hub Hub, Slv3TestHub.FakeTxTransport Tx, InMemoryConfigStore Store, LightingEngine Engine, Slv3LightingFrameWriter Writer)
        CreateStrimerSetup(Func<long> clock, Np50IdentifyTracker identify)
    {
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 2, FanCount = 0 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var engine = new LightingEngine();
        var frames = provider.BuildFrames(0).ToArray();
        // The engine has rendered a first (black) frame by the time the writer streams from it.
        foreach (var frame in frames) frame.Publish();
        engine.UpdateDevices(frames);
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider, clock);
        return (hub, tx, store, engine, writer);
    }

    private static void SetStrimer(InMemoryConfigStore store, Action<LianLiWirelessChainLighting> edit) => store.Update(s =>
    {
        var key = Convert.ToHexString(FanMac);
        if (!s.Devices.LianLiWireless.Chains.TryGetValue(key, out var ls))
        {
            ls = new LianLiWirelessChainLighting();
            s.Devices.LianLiWireless.Chains[key] = ls;
        }
        edit(ls);
    });

    // RF header of the latest RgbSync upload: [25..26] frame count, [27] LED count.
    private static byte[] LastRgbHeader(Slv3TestHub.FakeTxTransport tx) =>
        ReassembleRfPayloads(tx).FindLast(p => p[1] == Slv3Protocol.RfRgbSync && p[18] == 0)!;

    [Fact]
    public void Tick_uploads_a_strimer_preset_as_one_multi_frame_loop()
    {
        var now = 0L;
        var (_, tx, store, _, writer) = CreateStrimerSetup(() => now);
        SetStrimer(store, ls => ls.Mode = "rainbow");

        writer.Tick();

        var header = LastRgbHeader(tx);
        Assert.True(((header[25] << 8) | header[26]) > 1);
        Assert.Equal(6 * 22, header[27]);
    }

    [Fact]
    public void Tick_does_not_reupload_an_unchanged_confirmed_preset()
    {
        var now = 0L;
        var (hub, tx, store, _, writer) = CreateStrimerSetup(() => now);
        SetStrimer(store, ls => ls.Mode = "rainbow");
        writer.Tick();
        Assert.True(hub.DriveTick());
        var count = tx.SentFrames.Count;

        now += 5_000 * TimeSpan.TicksPerMillisecond;
        writer.Tick();

        Assert.Equal(count, tx.SentFrames.Count);
    }

    [Fact]
    public void Tick_reuploads_a_preset_when_its_settings_change()
    {
        var now = 0L;
        var (hub, tx, store, _, writer) = CreateStrimerSetup(() => now);
        SetStrimer(store, ls => ls.Mode = "rainbow");
        writer.Tick();
        Assert.True(hub.DriveTick());
        var count = tx.SentFrames.Count;

        SetStrimer(store, ls => ls.Speed = 4);
        now += 1_000 * TimeSpan.TicksPerMillisecond;
        writer.Tick();

        Assert.True(tx.SentFrames.Count > count);
    }

    [Fact]
    public void Tick_holds_back_a_preset_reupload_during_rapid_edits()
    {
        var now = 0L;
        var (hub, tx, store, _, writer) = CreateStrimerSetup(() => now);
        SetStrimer(store, ls => ls.Mode = "rainbow");
        writer.Tick();
        Assert.True(hub.DriveTick());
        var count = tx.SentFrames.Count;

        SetStrimer(store, ls => ls.Brightness = 2);
        now += 100 * TimeSpan.TicksPerMillisecond;
        writer.Tick();

        Assert.Equal(count, tx.SentFrames.Count);
    }

    [Fact]
    public void Tick_blacks_out_a_preset_as_one_black_frame()
    {
        var now = 0L;
        var (_, tx, store, engine, writer) = CreateStrimerSetup(() => now);
        SetStrimer(store, ls => ls.Mode = "rainbow");
        engine.SetBlackout(true);

        writer.Tick();

        var header = LastRgbHeader(tx);
        Assert.Equal(1, (header[25] << 8) | header[26]);
        var compressedLen = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
        var compressed = new List<byte>();
        foreach (var payload in ReassembleRfPayloads(tx))
        {
            if (payload[1] != Slv3Protocol.RfRgbSync || payload[18] == 0) continue;
            compressed.AddRange(payload.AsSpan(Slv3RgbFrame.DataPacketOffset, Slv3RgbFrame.DataPacketChunk).ToArray());
        }
        var (_, raw) = TinyUz.Decompress(compressed.ToArray().AsSpan(0, compressedLen));
        Assert.All(raw, b => Assert.Equal(0, b));
    }

    [Fact]
    public void Tick_streams_a_preset_strimer_while_it_is_identifying()
    {
        var now = DateTime.UtcNow.Ticks;
        var identify = new Np50IdentifyTracker();
        var (hub, tx, store, _, writer) = CreateStrimerSetup(() => now, identify);
        SetStrimer(store, ls => ls.Mode = "rainbow");
        var zoneId = new Slv3LightingDeviceProvider(hub, store, identify).GetAll().Devices[0].Id;
        identify.Schedule(zoneId, 5_000);

        writer.Tick();

        var header = LastRgbHeader(tx);
        Assert.Equal(1, (header[25] << 8) | header[26]);
    }

    [Fact]
    public void Tick_retries_a_failed_preset_upload_no_faster_than_the_preset_floor()
    {
        var now = 0L;
        var (_, tx, store, _, writer) = CreateStrimerSetup(() => now);
        SetStrimer(store, ls => ls.Mode = "rainbow");
        tx.FailSends = true;

        writer.Tick();
        var afterFirstAttempt = RgbSyncFrames(tx).Count;
        Assert.True(afterFirstAttempt > 0);

        now += 100 * TimeSpan.TicksPerMillisecond;
        writer.Tick();
        Assert.Equal(afterFirstAttempt, RgbSyncFrames(tx).Count);

        now += 500 * TimeSpan.TicksPerMillisecond;
        writer.Tick();
        Assert.True(RgbSyncFrames(tx).Count > afterFirstAttempt);
    }

    [Fact]
    public void Tick_uploads_a_fan_chain_preset_sized_to_its_fans()
    {
        var now = 0L;
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 3, FansType = 24 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var engine = new LightingEngine();
        engine.UpdateDevices(provider.BuildFrames(0).ToArray());
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider, () => now);
        SetStrimer(store, ls => ls.Mode = "rainbow");

        writer.Tick();

        var header = LastRgbHeader(tx);
        Assert.True(((header[25] << 8) | header[26]) > 1);
        Assert.Equal(3 * Slv3Protocol.LedsPerFanFor(Slv3FanFamily.Slv3Lcd), header[27]);
    }

    [Fact]
    public void Tick_reuploads_a_fan_chain_preset_when_its_fan_count_changes()
    {
        var now = 0L;
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 3, FansType = 24 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var engine = new LightingEngine();
        engine.UpdateDevices(provider.BuildFrames(0).ToArray());
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider, () => now);
        SetStrimer(store, ls => ls.Mode = "rainbow");
        writer.Tick();
        Assert.True(hub.DriveTick());

        net.Fans[0].FanCount = 2;
        Assert.True(hub.DriveTick());
        now += 1_000 * TimeSpan.TicksPerMillisecond;
        writer.Tick();

        Assert.Equal(2 * Slv3Protocol.LedsPerFanFor(Slv3FanFamily.Slv3Lcd), LastRgbHeader(tx)[27]);
    }

    [Fact]
    public void Tick_streams_engine_frames_to_a_strimer_in_custom_mode()
    {
        var now = 0L;
        var (_, tx, store, _, writer) = CreateStrimerSetup(() => now);
        SetStrimer(store, ls => ls.Mode = LianLiWirelessChainLighting.ModeCustom);

        writer.Tick();

        var header = LastRgbHeader(tx);
        Assert.Equal(1, (header[25] << 8) | header[26]);
    }

    // Joins the 60-byte USB chunks (chunk seq at [1], RF bytes at [4..]) back
    // into the 240-byte RF payloads the hub sent, in send order.
    private static List<byte[]> ReassembleRfPayloads(Slv3TestHub.FakeTxTransport tx)
    {
        var payloads = new List<byte[]>();
        byte[]? current = null;
        foreach (var frame in tx.SentFrames)
        {
            if (frame.Length < 64 || frame[0] != Slv3Protocol.UsbSendRf) continue;
            if (frame[1] == 0)
            {
                current = new byte[Slv3Protocol.RfPayloadSize];
                payloads.Add(current);
            }
            if (current is null) continue;
            var offset = frame[1] * 60;
            var len = Math.Min(60, Slv3Protocol.RfPayloadSize - offset);
            if (len > 0) frame.AsSpan(4, len).CopyTo(current.AsSpan(offset));
        }
        return payloads;
    }

    [Fact]
    public void Tick_does_not_resend_once_content_is_unchanged_and_confirmed()
    {
        var (hub, _, tx, _, _, writer, frames) = CreateBoundSetup();
        FillAll(frames, 10, 20, 30);

        writer.Tick();
        Assert.True(hub.DriveTick()); // RX now echoes the effect_index we just sent

        var countAfterFirst = tx.SentFrames.Count;
        writer.Tick();

        Assert.Equal(countAfterFirst, tx.SentFrames.Count);
    }

    [Fact]
    public void Tick_resends_when_composed_content_changes()
    {
        var (hub, _, tx, _, _, writer, frames) = CreateBoundSetup();
        FillAll(frames, 10, 20, 30);
        writer.Tick();
        Assert.True(hub.DriveTick());
        var countAfterFirst = tx.SentFrames.Count;

        FillAll(frames, 200, 50, 5);
        writer.Tick();

        Assert.True(tx.SentFrames.Count > countAfterFirst);
    }

    private static double[] Estimated(params int[] leds) => leds.Select(l => l * Slv3LightingFrameWriter.EstimatedBytesPerLedFrame).ToArray();

    // Compressed bytes per frame from a window's data packets at its frame count.
    private static double Measured(int dataPackets, int frames) => dataPackets * Slv3RgbFrame.DataPacketChunk / (double)frames;

    private static double PlanAirPerSecond(IReadOnlyList<double> bytesPerFrame, (int Stretch, double CycleMs, int Frames, bool LatePasses) plan) =>
        bytesPerFrame.Sum(b => Slv3Hub.WindowAirCost(Slv3LightingFrameWriter.ClampedCompressedBytes(b, plan.Frames), plan.LatePasses)) / (plan.CycleMs / 1000);

    public static TheoryData<double[]> Setups() => new()
    {
        Estimated(26),
        Estimated(132),
        Estimated(174),
        Estimated(132, 132),
        Estimated(116, 132, 78, 78, 78, 26, 88),
        Estimated(100, 100, 100, 100, 100, 100, 100, 98),
        Estimated(174, 174, 174, 174, 174, 174, 174),
        // The Y70 Strimer chain on a Media GIF: 21 to 42 packet windows at 30 frames.
        new[] { Measured(21, 30) },
        new[] { Measured(32, 30) },
        new[] { Measured(42, 30) },
        // weebba_'s seven chains on one GIF, typical data packets of 60-frame windows.
        new[] { Measured(11, 60), Measured(7, 60), Measured(7, 60), Measured(8, 60), Measured(7, 60), Measured(14, 60), Measured(3, 60) },
    };

    [Theory]
    [MemberData(nameof(Setups))]
    public void WindowPlan_keeps_every_pass_of_a_round_within_its_share_of_the_tx_budget(double[] bytesPerFrame)
    {
        var plan = Slv3LightingFrameWriter.WindowPlan(bytesPerFrame);
        var air = PlanAirPerSecond(bytesPerFrame, plan);
        Assert.True(air <= Slv3TxBudget.PayloadsPerSecond * Slv3LightingFrameWriter.WindowAirShare + 0.01, $"average air {air:F1}/s");
        if (plan.Frames == Slv3LightingFrameWriter.LongWindowFrames && plan.LatePasses)
        {
            Assert.True(Slv3LightingFrameWriter.WindowMarginMs(plan.Stretch, plan.Frames, plan.CycleMs, 200) >= 1000);
            // A window holds more than the round it must outlast.
            Assert.True(plan.Frames * Slv3LightingFrameWriter.WindowIntervalTicks / 1.6 * plan.Stretch > plan.CycleMs);
        }
    }

    [Theory]
    [MemberData(nameof(Setups))]
    public void WindowPlan_picks_the_smallest_stretch_that_fits_the_round_and_keeps_a_margin(double[] bytesPerFrame)
    {
        var plan = Slv3LightingFrameWriter.WindowPlan(bytesPerFrame);
        if (plan.Stretch <= 1) return;
        var lower = plan.Stretch - 1;
        var fits = plan.CycleMs <= 750 * 2 * lower && Slv3LightingFrameWriter.WindowMarginMs(lower, plan.Frames, plan.CycleMs, 200) >= 1000;
        Assert.False(fits);
    }

    [Fact]
    public void WindowPlan_slows_a_lone_media_chain_whose_full_uploads_outrun_the_budget_at_full_rate()
    {
        var bytesPerFrame = new[] { Measured(36, 30) };
        var plan = Slv3LightingFrameWriter.WindowPlan(bytesPerFrame);
        Assert.Equal((2, 60, true), (plan.Stretch, plan.Frames, plan.LatePasses));
        // At full rate the chain needed more than the whole budget once late passes count.
        var fullRate = Slv3Hub.WindowAirCost(bytesPerFrame[0] * 30) / 0.72;
        Assert.True(fullRate > Slv3TxBudget.PayloadsPerSecond, $"{fullRate:F0}/s");
    }

    [Fact]
    public void WindowPlan_fits_seven_media_chains_from_their_measured_windows()
    {
        var bytesPerFrame = new[] { Measured(11, 60), Measured(7, 60), Measured(7, 60), Measured(8, 60), Measured(7, 60), Measured(14, 60), Measured(3, 60) };
        var plan = Slv3LightingFrameWriter.WindowPlan(bytesPerFrame);
        Assert.Equal((3, 60, true), (plan.Stretch, plan.Frames, plan.LatePasses));
        var expectedCycleMs = 7.0 * (Slv3TxBudget.WindowMs + Slv3LightingFrameWriter.UploadTimingSlackMs + 1) / 3;
        Assert.Equal(expectedCycleMs, plan.CycleMs, 1);
        var peak = Slv3LightingFrameWriter.PlanPeakAir(bytesPerFrame, plan.Frames, plan.CycleMs, plan.LatePasses);
        Assert.True(peak <= Slv3TxBudget.PayloadsPerSecond * Slv3LightingFrameWriter.WindowPeakShare, $"peak air {peak}/s");
    }

    [Fact]
    public void WindowPlan_prices_132_led_chain_for_clamped_window_from_the_start()
    {
        var bytesPerFrame = Estimated(132);
        Assert.True(bytesPerFrame[0] * Slv3LightingFrameWriter.LongWindowFrames > TinyUz.MaxCompressedLength);
        var clamped = Slv3LightingFrameWriter.ClampedCompressedBytes(bytesPerFrame[0], Slv3LightingFrameWriter.LongWindowFrames);
        Assert.Equal(bytesPerFrame[0] * (Slv3LightingFrameWriter.LongWindowFrames / 2), clamped, 6);

        var plan = Slv3LightingFrameWriter.WindowPlan(bytesPerFrame);
        Assert.Equal((2, 60, true), (plan.Stretch, plan.Frames, plan.LatePasses));
        // Priced for the clamped 30-frame window (132 payloads, 1000 + slack + 1 ms spacing), not the 12288-byte cap (232 payloads, 1611 ms).
        Assert.Equal(Slv3TxBudget.WindowMs + Slv3LightingFrameWriter.UploadTimingSlackMs + 1, plan.CycleMs, 1);
        Assert.Equal(132, Slv3LightingFrameWriter.PlanPeakAir(bytesPerFrame, plan.Frames, plan.CycleMs, plan.LatePasses));
    }

    public static TheoryData<string, double[], int, int> PeakAndStretchSetups() => new()
    {
        { "Y70 Measured(21,30)", new[] { Measured(21, 30) }, 2, 30 },
        { "Y70 Measured(22,30)", new[] { Measured(22, 30) }, 2, 30 },
        { "Y70 Est(132)", Estimated(132), 2, 60 },
        { "Y70 Measured(32,30)", new[] { Measured(32, 30) }, 2, 60 },
        { "2ch Est(70,70)", Estimated(70, 70), 3, 60 },
        { "Customer 7ch GIF", new[] { Measured(11, 60), Measured(7, 60), Measured(7, 60), Measured(8, 60), Measured(7, 60), Measured(14, 60), Measured(3, 60) }, 3, 60 },
        { "3ch Est(78x3)", Estimated(78, 78, 78), 3, 60 },
        { "3ch Est(26x3)", Estimated(26, 26, 26), 2, 60 },
    };

    [Theory]
    [MemberData(nameof(PeakAndStretchSetups))]
    public void WindowPlan_keeps_stretch_peak_and_average_within_limits(string name, double[] bytesPerFrame, int maxStretch, int expectedFrames)
    {
        var plan = Slv3LightingFrameWriter.WindowPlan(bytesPerFrame);
        var peak = Slv3LightingFrameWriter.PlanPeakAir(bytesPerFrame, plan.Frames, plan.CycleMs, plan.LatePasses);
        var avg = PlanAirPerSecond(bytesPerFrame, plan);
        Assert.True(plan.Stretch <= maxStretch, $"{name}: stretch {plan.Stretch} > {maxStretch}");
        Assert.Equal(expectedFrames, plan.Frames);
        Assert.True(peak <= Slv3TxBudget.PayloadsPerSecond * Slv3LightingFrameWriter.WindowPeakShare, $"{name}: peak {peak} > 162");
        Assert.True(avg <= Slv3TxBudget.PayloadsPerSecond * Slv3LightingFrameWriter.WindowAirShare + 0.01, $"{name}: avg {avg:F1} > 144");
    }

    [Theory]
    [MemberData(nameof(PeakAndStretchSetups))]
    public void Consecutive_uploads_with_timing_slack_never_exceed_peak_budget_in_any_tx_budget_window(string name, double[] bytesPerFrame, int maxStretch, int expectedFrames)
    {
        var plan = Slv3LightingFrameWriter.WindowPlan(bytesPerFrame);
        Assert.True(plan.Stretch <= maxStretch, $"{name}: stretch {plan.Stretch} > {maxStretch}");
        Assert.Equal(expectedFrames, plan.Frames);
        var costs = bytesPerFrame
            .Select(b => Slv3Hub.WindowAirCost(Slv3LightingFrameWriter.ClampedCompressedBytes(b, plan.Frames), plan.LatePasses))
            .OrderByDescending(c => c)
            .ToArray();
        var turnMs = plan.CycleMs / costs.Length;
        long nowMs = 0;
        var budget = new Slv3TxBudget(new object(), () => nowMs);

        // Worst-case clustering: upload 0 lands as late as UploadTimingSlackMs after nominal t=0,
        // and subsequent uploads land at their earliest nominal turn boundary i * turnMs.
        for (var i = 0; i < costs.Length * 2; i++)
        {
            var cost = costs[i % costs.Length];
            var firstCost = Slv3Hub.WindowAirCost(Slv3LightingFrameWriter.ClampedCompressedBytes(bytesPerFrame[0], plan.Frames), latePasses: false);
            if (i == 0)
            {
                nowMs = Slv3LightingFrameWriter.UploadTimingSlackMs;
                budget.Add(cost);
            }
            else
            {
                nowMs = (long)Math.Floor(i * turnMs);
                budget.Add(Math.Min(cost, firstCost));
                if (cost > firstCost) budget.Add(cost - firstCost);
            }
        }
        var airMax = budget.TakeStats().AirMax;
        Assert.True(airMax <= Slv3TxBudget.PayloadsPerSecond * Slv3LightingFrameWriter.WindowPeakShare,
            $"{name}: airMax {airMax} > 162 (turnMs={turnMs:F1})");
    }

    [Theory]
    [InlineData(60)]
    [InlineData(26)]
    public void WindowPlan_keeps_short_windows_when_the_frame_interval_is_not_stretched(int leds)
    {
        var plan = Slv3LightingFrameWriter.WindowPlan(Estimated(leds));
        Assert.Equal(1, plan.Stretch);
        Assert.Equal(Slv3LightingFrameWriter.WindowFrames, plan.Frames);
    }

    [Fact]
    public void WindowPlan_leaves_late_passes_to_spare_air_when_the_round_cannot_keep_its_margin_at_the_longest_interval()
    {
        var bytesPerFrame = Estimated(116, 116, 116, 116, 116, 116, 116);
        var plan = Slv3LightingFrameWriter.WindowPlan(bytesPerFrame);
        Assert.Equal((60, false), (plan.Frames, plan.LatePasses));
        Assert.True(Slv3LightingFrameWriter.WindowMarginMs(plan.Stretch, plan.Frames, plan.CycleMs, 200) >= 1000);
    }

    [Fact]
    public void New_content_drops_the_chain_size_estimate_and_a_plan_change_keeps_it()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = new Slv3LightingFrameWriter.ChainRolling();
        Assert.True(writer.ResetDivisorIfSizeChanged(mac, st, new Slv3LightingFrameWriter.SizeInputs(7, 132, 30, 1, false), 0));
        st.BytesPerFrame = 257;

        Assert.True(writer.ResetDivisorIfSizeChanged(mac, st, new Slv3LightingFrameWriter.SizeInputs(7, 132, 60, 2, false), 0));
        Assert.Equal(257, st.BytesPerFrame);

        Assert.True(writer.ResetDivisorIfSizeChanged(mac, st, new Slv3LightingFrameWriter.SizeInputs(8, 132, 60, 2, false), 0));
        Assert.Equal(0, st.BytesPerFrame);
    }

    [Fact]
    public async Task A_plan_without_late_passes_uploads_windows_without_them()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var full = new byte[30 * 40 * 3];
        new Random(7).NextBytes(full);
        hub.TakeLatePassCounts(mac);

        hub.WindowLatePassesPlanned = false;
        var st = new Slv3LightingFrameWriter.ChainRolling();
        st.Upload = writer.UploadWindowAsync(mac, st, full, 40, 1001, 1, 53);
        Assert.True(await st.Upload);
        Assert.Equal((0, 1), hub.TakeLatePassCounts(mac));
    }

    [Fact]
    public async Task A_landed_window_sets_the_chain_size_estimate_and_a_smaller_one_lowers_it_gradually()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var full = new byte[30 * 40 * 3];
        new Random(7).NextBytes(full);

        var st = new Slv3LightingFrameWriter.ChainRolling();
        st.Upload = writer.UploadWindowAsync(mac, st, full, 40, 1001, 1, 53);
        Assert.True(await st.Upload);
        st.UploadStretch = 1;
        st.UploadFirstFrame = 1001;
        writer.CollectUpload(mac, st);
        var measured = st.LastCompressedBytes / 30.0;
        Assert.True(measured > 0);
        Assert.Equal(measured, st.BytesPerFrame, 6);

        st.Upload = writer.UploadWindowAsync(mac, st, new byte[30 * 40 * 3], 40, 1031, 1, 53);
        Assert.True(await st.Upload);
        st.UploadFirstFrame = 1031;
        writer.CollectUpload(mac, st);
        Assert.Equal(measured * 0.9, st.BytesPerFrame, 6);
    }

    [Fact]
    public void WindowMargin_is_the_window_less_wrap_safety_round_and_upload()
    {
        // Stretch 1: 26 usable frames of 33.125 ms, two safety frames and two wrap frames already taken off.
        var margin = Slv3LightingFrameWriter.WindowMarginMs(1, 30, 700, 200);
        Assert.Equal(26 * 33.125 - 900, margin, 3);
    }

    [Theory]
    [InlineData(2, 60, 2642, 390, 744)]
    [InlineData(4, 60, 5283, 780, 1490)]
    [InlineData(5, 60, 7328, 780, 1333)]
    [InlineData(6, 60, 8141, 780, 2408)]
    public void WindowMargin_stays_positive_at_the_planned_cycle_with_a_slow_upload(int stretch, int frames, double cycleMs, double uploadMs, int marginMs)
    {
        Assert.Equal(marginMs, Slv3LightingFrameWriter.WindowMarginMs(stretch, frames, cycleMs, uploadMs), 0);
    }

    [Fact]
    public void ReduceWindow_keeps_the_loop_slots_of_a_long_window()
    {
        const int Leds = 2;
        const long First = 47;
        var full = new byte[Slv3LightingFrameWriter.LongWindowFrames * Leds * 3];
        for (var j = 0; j < Slv3LightingFrameWriter.LongWindowFrames; j++)
        {
            Array.Fill(full, (byte)j, Slv3LightingFrameWriter.WindowSlot(First + j, Slv3LightingFrameWriter.LongWindowFrames) * Leds * 3, Leds * 3);
        }
        var reduced = Slv3LightingFrameWriter.ReduceWindow(full, Leds, First, 2, Slv3LightingFrameWriter.LongWindowFrames);
        Assert.Equal(Slv3LightingFrameWriter.LongWindowFrames / 2 * Leds * 3, reduced.Length);
        // Loop slot = (frame / divisor) mod count: each group holds the frame at its centre.
        for (var group = (First + 1) / 2; group < (First + 1) / 2 + 30; group++)
        {
            var expected = (byte)Math.Clamp(group * 2 - First, 0, 59);
            Assert.Equal(expected, reduced[(int)(group % 30) * Leds * 3]);
        }
    }

    [Theory]
    [InlineData(30, 3)]
    [InlineData(60, 6)]
    public void Divisor_ladder_reaches_the_shortest_loop_a_short_window_falls_back_to(int frames, int maxDivisor)
    {
        Assert.Equal(maxDivisor, Slv3LightingFrameWriter.MaxDivisorFor(frames));
        Assert.Equal(10, frames / Slv3LightingFrameWriter.MaxDivisorFor(frames));
        for (var d = 1; d <= maxDivisor; d++)
        {
            Assert.Equal(0, frames % d);
        }
    }

    [Fact]
    public void LatestLoopStart_covers_every_divisor_of_a_long_window()
    {
        const long First = 101;
        var latest = Slv3LightingFrameWriter.LatestLoopStart(First, Slv3LightingFrameWriter.LongWindowFrames);
        for (var d = 1; d <= 6; d++)
        {
            Assert.True((First + d - 1) / d * d <= latest);
        }
    }

    [Fact]
    public void WindowTickTimes_cover_the_requested_frame_count()
    {
        var ticks = Slv3LightingFrameWriter.WindowTickTimes(0, 1.6, 100, 53 * 3, Slv3LightingFrameWriter.LongWindowFrames);
        Assert.Equal(60, ticks.Length);
        Assert.InRange(ticks[1] - ticks[0], 99, 100);
    }

    [Theory]
    [InlineData(1, 3, 2)]
    [InlineData(2, 2, 1)]
    [InlineData(3, 1, 1)]
    public void Window_lead_and_safety_keep_their_time_as_the_interval_stretches(int stretch, int lead, int safety)
    {
        Assert.Equal(lead, Slv3LightingFrameWriter.LeadFramesFor(stretch));
        Assert.Equal(safety, Slv3LightingFrameWriter.SafetyFramesFor(stretch));
    }

    [Fact]
    public void Tick_pushes_one_live_chain_per_tick_and_serves_the_longest_waiting_next()
    {
        var now = 0L;
        var (hub, net, tx) = Slv3TestHub.CreateConnected();
        var macs = new[] { "AA0000000001", "AA0000000002", "AA0000000003" };
        foreach (var mac in macs)
        {
            net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = Convert.FromHexString(mac), MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
        }
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var frames = new List<DeviceFrame>(provider.BuildFrames(0));
        var engine = new LightingEngine();
        engine.UpdateDevices(frames.ToArray());
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider, () => now);

        var counts = new List<int>();
        for (var tick = 0; tick < 3; tick++)
        {
            FillAll(frames, (byte)(10 + tick), 20, 30);
            now += 1000 * TimeSpan.TicksPerMillisecond;
            writer.Tick();
            counts.Add(RgbSyncFrames(tx).Count);
        }
        var perPush = counts[0];
        Assert.True(perPush > 0);
        Assert.Equal(new[] { perPush, 2 * perPush, 3 * perPush }, counts);
        var payloads = ReassembleRfPayloads(tx);
        foreach (var mac in macs)
        {
            var bytes = Convert.FromHexString(mac);
            Assert.Contains(payloads, p => p.AsSpan().IndexOf(bytes) >= 0);
        }
    }

    [Fact]
    public void Tick_rate_limits_rapid_pushes_on_the_shared_rf_link()
    {
        var now = 0L;
        var (_, _, tx, _, _, writer, frames) = CreateBoundSetup(() => now);
        FillAll(frames, 10, 20, 30);
        writer.Tick();
        var countAfterFirst = tx.SentFrames.Count;
        Assert.True(countAfterFirst > 0);

        // Content changes but less than the per-chain floor (100 ms for one
        // bound chain) elapsed: suppress the push so the fan's telemetry
        // beacon keeps RF air time (else the device list reads zero fans and
        // the controller looks "messed up").
        FillAll(frames, 200, 50, 5);
        now += 60 * TimeSpan.TicksPerMillisecond;
        writer.Tick();
        Assert.Equal(countAfterFirst, tx.SentFrames.Count);

        // Once the floor elapses, the latest frame goes out.
        now += 40 * TimeSpan.TicksPerMillisecond;
        writer.Tick();
        Assert.True(tx.SentFrames.Count > countAfterFirst);
    }

    [Fact]
    public void Tick_does_not_resend_unchanged_content_before_the_echo_had_time_to_arrive()
    {
        var now = 0L;
        var (_, net, tx, _, _, writer, frames) = CreateBoundSetup(() => now);
        FillAll(frames, 10, 20, 30);
        writer.Tick();
        var countAfterFirst = tx.SentFrames.Count;

        // The RX has not polled yet (the fake fan still reports the old
        // effect_index): inside the confirm window that is not drift.
        net.Fans[0].EffectIndex = new byte[4];
        now += 1000 * TimeSpan.TicksPerMillisecond;
        writer.Tick();
        Assert.Equal(countAfterFirst, tx.SentFrames.Count);
    }

    [Fact]
    public void Tick_resends_unchanged_content_once_the_echo_window_passes_without_a_match()
    {
        var now = 0L;
        var (hub, net, tx, _, _, writer, frames) = CreateBoundSetup(() => now);
        FillAll(frames, 10, 20, 30);
        writer.Tick();
        var countAfterFirst = tx.SentFrames.Count;

        // The chain reset (effect_index back to 0) and the device list said so;
        // past the confirm window the unchanged picture is pushed again.
        net.Fans[0].EffectIndex = new byte[4];
        Assert.True(hub.DriveTick());
        now += 2000 * TimeSpan.TicksPerMillisecond;
        var countBefore = tx.SentFrames.Count;
        writer.Tick();
        Assert.True(tx.SentFrames.Count > countBefore);
    }

    [Fact]
    public void Tick_does_nothing_when_engine_has_no_devices()
    {
        var (_, _, tx, _, engine, writer, _) = CreateBoundSetup();
        engine.UpdateDevices(Array.Empty<DeviceFrame>());

        writer.Tick();

        // The prior DriveTick() in CreateBoundSetup already sent bind/heartbeat
        // frames over the same fake TX; only RF_RgbSync frames are this writer's concern.
        Assert.Empty(RgbSyncFrames(tx));
    }

    [Fact]
    public void Tick_clears_cache_on_disconnect_so_reconnect_resends_unchanged_content()
    {
        var (hub, net, tx, _, _, writer, frames) = CreateBoundSetup();
        FillAll(frames, 10, 20, 30);
        writer.Tick();
        Assert.True(hub.DriveTick());
        var countAfterFirst = tx.SentFrames.Count;

        hub.Disconnect();
        writer.Tick(); // hub disconnected: no-op, but clears the writer's cache
        Assert.Equal(countAfterFirst, tx.SentFrames.Count);

        Assert.True(hub.EnsureConnected());
        net.Fans.Clear();
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
        Assert.True(hub.DriveTick());

        writer.Tick();
        Assert.True(tx.SentFrames.Count > countAfterFirst);
    }

    // Smooth gradients with noise: the shape of a plasma window, which barely compresses.
    private static byte[] NoisyGradientWindow(int leds)
    {
        var rng = new Random(11);
        var data = new byte[Slv3LightingFrameWriter.WindowFrames * leds * 3];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(((i / 3) * 5 + i / (leds * 3) * 17 + rng.Next(0, 160)) & 0xFF);
        }
        return data;
    }

    [Fact]
    public void ReduceWindow_keeps_the_loop_span_and_places_each_group_in_its_slot()
    {
        const int Leds = 2;
        const long First = 1001;
        var full = new byte[Slv3LightingFrameWriter.WindowFrames * Leds * 3];
        for (var j = 0; j < Slv3LightingFrameWriter.WindowFrames; j++)
        {
            Array.Fill(full, (byte)j, Slv3LightingFrameWriter.WindowSlot(First + j) * Leds * 3, Leds * 3);
        }

        var reduced = Slv3LightingFrameWriter.ReduceWindow(full, Leds, First, 2);

        Assert.Equal(15 * Leds * 3, reduced.Length);
        for (var group = 501L; group < 501 + 15; group++)
        {
            var sourceFrame = group * 2;
            var expected = (byte)(sourceFrame - First);
            Assert.Equal(expected, reduced[(int)(group % 15) * Leds * 3]);
        }
    }

    [Fact]
    public async Task A_plasma_like_174_led_window_steps_down_uploads_and_is_remembered()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var full = NoisyGradientWindow(174);
        Assert.Throws<InvalidOperationException>(() => TinyUz.Compress(full));

        var st = new Slv3LightingFrameWriter.ChainRolling();
        st.Upload = writer.UploadWindowAsync(mac, st, full, 174, 1001, 1, 53);
        Assert.True(await st.Upload);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, st.UploadResult);
        Assert.Equal(2, st.UploadDivisor);

        st.UploadStretch = 1;
        st.UploadFirstFrame = 1001;
        writer.CollectUpload(mac, st);
        Assert.Equal(1002, st.WindowFirstFrame);
        Assert.False(st.Failing);
    }

    [Fact]
    public void A_resend_request_marks_the_chain_for_the_next_window()
    {
        var st = new Slv3LightingFrameWriter.ChainRolling { UploadedWindowId = 5 };
        Slv3LightingFrameWriter.RequestResend(st, 1000);
        Assert.True(st.ForceResend);
        Assert.NotEqual(5, st.UploadedWindowId);
    }

    [Fact]
    public void A_replay_resend_reorders_the_turn_but_only_a_revert_resend_asks_for_priority()
    {
        var replay = new Slv3LightingFrameWriter.ChainRolling();
        Slv3LightingFrameWriter.RequestResend(replay, 1000, priority: false);
        Assert.True(replay.ForceResend);
        Assert.False(replay.ForcePriority);
        var revert = new Slv3LightingFrameWriter.ChainRolling();
        Slv3LightingFrameWriter.RequestResend(revert, 1000);
        Assert.True(revert.ForceResend);
        Assert.True(revert.ForcePriority);
    }

    [Fact]
    public void A_pending_oversize_backoff_survives_a_revert()
    {
        var st = new Slv3LightingFrameWriter.ChainRolling { RetryAtMs = 9_000, UploadedWindowId = 5 };
        Slv3LightingFrameWriter.RequestResend(st, 1000);
        Assert.False(st.ForceResend);
        Assert.Equal(9_000, st.RetryAtMs);
        Assert.Equal(5, st.UploadedWindowId);
        Slv3LightingFrameWriter.RequestResend(st, 9_000);
        Assert.True(st.ForceResend);
    }

    // One window per step: whichever chain IsNextToUpload picks starts, as TickRolling would.
    private static int StartNext(Slv3LightingFrameWriter writer, Slv3LightingFrameWriter.ChainRolling[] chains, int step)
    {
        var next = Array.FindAll(chains, c => writer.IsNextToUpload(c, 0));
        Assert.Single(next);
        var winner = next[0];
        writer.LastStartForced = winner.ForceResend;
        winner.ForceResend = false;
        winner.LastUploadStartMs = step;
        return Array.IndexOf(chains, winner);
    }

    [Fact]
    public void Forced_chains_never_delay_a_normal_turn_beyond_twice_the_round()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var chains = new Slv3LightingFrameWriter.ChainRolling[8];
        for (var i = 0; i < chains.Length; i++)
        {
            chains[i] = new Slv3LightingFrameWriter.ChainRolling { Joinable = true, LastUploadStartMs = i - 100 };
            writer._rolling["c" + i] = chains[i];
        }
        var last = new int[chains.Length];
        var maxGap = new int[chains.Length];
        for (var step = 1; step <= 200; step++)
        {
            for (var i = 0; i < 4; i++) chains[i].ForceResend = true;
            var idx = StartNext(writer, chains, step);
            maxGap[idx] = Math.Max(maxGap[idx], step - last[idx]);
            last[idx] = step;
        }
        for (var i = 4; i < chains.Length; i++)
        {
            Assert.True(maxGap[i] <= 2 * chains.Length, $"chain {i} waited {maxGap[i]} windows");
        }
    }

    [Fact]
    public void A_chain_whose_uploads_keep_failing_does_not_starve_forced_resends()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var chains = new Slv3LightingFrameWriter.ChainRolling[4];
        for (var i = 0; i < chains.Length; i++)
        {
            // Chain 0 never has a window, as after repeated failed uploads; its starts still stamp LastUploadStartMs.
            chains[i] = new Slv3LightingFrameWriter.ChainRolling { Joinable = true, LastUploadStartMs = i - 100, WindowFirstFrame = i == 0 ? long.MinValue : 1 };
            writer._rolling["c" + i] = chains[i];
        }
        var forcedStarts = 0;
        for (var step = 1; step <= 120; step++)
        {
            chains[1].ForceResend = true;
            chains[2].ForceResend = true;
            if (StartNext(writer, chains, step) is 1 or 2)
            {
                forcedStarts++;
            }
        }
        Assert.True(forcedStarts >= 120 / 3, $"forced starts {forcedStarts}");
    }

    [Fact]
    public void A_revert_during_an_oversize_backoff_drops_the_window_so_live_frames_carry_the_chain()
    {
        var st = new Slv3LightingFrameWriter.ChainRolling { RetryAtMs = 9_000, WindowFirstFrame = 1234 };
        Slv3LightingFrameWriter.RequestResend(st, 1000);
        Assert.Equal(long.MinValue, st.WindowFirstFrame);
        Assert.Equal(9_000, st.RetryAtMs);
        Assert.False(st.ForceResend);
    }

    [Fact]
    public void Among_forced_chains_the_longest_waiting_goes_first()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var a = new Slv3LightingFrameWriter.ChainRolling { Joinable = true, ForceResend = true, LastUploadStartMs = 20 };
        var b = new Slv3LightingFrameWriter.ChainRolling { Joinable = true, ForceResend = true, LastUploadStartMs = 10 };
        writer._rolling["a"] = a;
        writer._rolling["b"] = b;
        Assert.False(writer.IsNextToUpload(a, 0));
        Assert.True(writer.IsNextToUpload(b, 0));
    }

    [Fact]
    public void A_recovering_chain_waiting_out_its_pacing_does_not_take_the_turn_from_a_healthy_chain()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var paced = new Slv3LightingFrameWriter.ChainRolling { Joinable = true, Recovering = true, LastUploadStartMs = 10 };
        var healthy = new Slv3LightingFrameWriter.ChainRolling { Joinable = true, LastUploadStartMs = 20 };
        writer._rolling["paced"] = paced;
        writer._rolling["healthy"] = healthy;
        Assert.True(writer.IsNextToUpload(healthy, 0));

        paced.ForceResend = true;
        Assert.True(writer.IsNextToUpload(paced, 0));
        Assert.False(writer.IsNextToUpload(healthy, 0));
    }

    [Fact]
    public async Task A_recovery_upload_from_the_writer_lands_with_its_late_passes()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = new Slv3LightingFrameWriter.ChainRolling { UploadPriority = Slv3UploadPriority.Recovery };
        Assert.True(await writer.UploadWindowAsync(mac, st, new byte[30 * 40 * 3], 40, 1001, 1, 53));
        Assert.Equal((1, 0), hub.TakeLatePassCounts(mac));
    }

    [Theory]
    [InlineData(Slv3UploadPriority.Regular)]
    [InlineData(Slv3UploadPriority.Recovery)]
    public async Task An_upload_the_air_budget_did_not_admit_keeps_the_chain_window_and_is_not_a_failure(Slv3UploadPriority priority)
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        Slv3TestHub.FillAir(hub, Slv3TxBudget.PayloadsPerSecond);
        var st = new Slv3LightingFrameWriter.ChainRolling { UploadPriority = priority, WindowFirstFrame = 900, UploadedWindowId = 7 };
        st.Upload = writer.UploadWindowAsync(mac, st, new byte[30 * 40 * 3], 40, 1001, 1, 53, maxQueueMs: 50);
        Assert.False(await st.Upload);
        Assert.Equal(Slv3Hub.WindowUploadResult.NotAdmitted, st.UploadResult);

        writer.CollectUpload(mac, st);

        Assert.Equal(900, st.WindowFirstFrame);
        Assert.False(st.Failing);
        Assert.Equal(0, st.DiagFailed);
        Assert.Equal(priority == Slv3UploadPriority.Recovery, st.ForceResend);
        Assert.Equal(priority == Slv3UploadPriority.Recovery ? long.MinValue : 7, st.UploadedWindowId);
    }

    private static readonly Action<string> NoLog = _ => { };

    // The chain reports a window, then reverts: the state the writer's recovery starts from.
    private static void Revert(Slv3Hub hub, string mac, long atMs)
    {
        hub.DeviceWatch.NoteSent(mac, "02080801", atMs - 3_000, NoLog);
        hub.DeviceWatch.NoteReported(mac, "02080801", atMs - 2_600, NoLog);
        hub.DeviceWatch.NoteReported(mac, "00000000", atMs, NoLog);
    }

    private static Slv3LightingFrameWriter.ChainRolling Recovering(Slv3Hub hub, Slv3LightingFrameWriter writer, string mac, long atMs)
    {
        Revert(hub, mac, atMs);
        var st = new Slv3LightingFrameWriter.ChainRolling { UploadedWindowId = 4 };
        writer.TickRecovery(mac, st, atMs);
        Assert.True(st.Recovering);
        return st;
    }

    [Fact]
    public void A_revert_enters_recovery_and_queues_a_recovery_priority_window()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        Assert.True(st.ForceResend);
        Assert.True(st.ForcePriority);
        Assert.Equal(4, st.RecoveryWindowId);
    }

    [Fact]
    public void A_recovering_chain_gets_a_fresh_window_each_interval_until_a_window_echo()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        for (var round = 0; round < 3; round++)
        {
            // The armed window starts and is sent; the chain does not echo it.
            st.ForceResend = false;
            st.ForcePriority = false;
            st.RecoverySentMs = 10_000 + round * 10_000;
            hub.DeviceWatch.NoteSent(mac, $"0208080{round + 2}", (long)st.RecoverySentMs, NoLog);

            writer.TickRecovery(mac, st, st.RecoverySentMs + Slv3DeviceWatch.ResendMinIntervalMs - 1);
            Assert.False(st.ForceResend);
            writer.TickRecovery(mac, st, st.RecoverySentMs + Slv3DeviceWatch.ResendMinIntervalMs);
            Assert.True(st.ForceResend);
            Assert.True(st.ForcePriority);
            Assert.True(st.Recovering);
        }

        hub.DeviceWatch.NoteReported(mac, "02080804", 45_000, NoLog);
        writer.TickRecovery(mac, st, 45_000);
        Assert.False(st.Recovering);
        Assert.False(st.ForceResend);
    }

    [Fact]
    public void Exiting_recovery_cancels_an_unstarted_re_arm_and_restores_the_window_id_and_intent()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        st.RecoveryWindowId = 9;
        hub.DeviceWatch.NoteSent(mac, "02080802", 10_100, NoLog);
        hub.DeviceWatch.NoteReported(mac, "02080802", 10_300, NoLog);

        writer.TickRecovery(mac, st, 10_300);

        Assert.False(st.Recovering);
        Assert.False(st.ForceResend);
        Assert.False(st.ForcePriority);
        Assert.False(st.IntentPending);
        Assert.Equal(9, st.UploadedWindowId);
    }

    [Fact]
    public void Only_a_sent_recovery_priority_collect_refreshes_the_recovery_pacing()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        void Collect(Slv3UploadPriority priority, Slv3Hub.WindowUploadResult result)
        {
            st.UploadPriority = priority;
            st.UploadResult = result;
            st.UploadStretch = 1;
            st.UploadFrames = Slv3LightingFrameWriter.WindowFrames;
            st.UploadDivisor = 1;
            st.Upload = Task.FromResult(result == Slv3Hub.WindowUploadResult.Sent);
            writer.CollectUpload(mac, st);
        }

        Collect(Slv3UploadPriority.Regular, Slv3Hub.WindowUploadResult.Sent);
        Collect(Slv3UploadPriority.Recovery, Slv3Hub.WindowUploadResult.Failed);
        Collect(Slv3UploadPriority.Recovery, Slv3Hub.WindowUploadResult.NotAdmitted);
        Assert.Equal(0, st.RecoverySentMs);

        Collect(Slv3UploadPriority.Recovery, Slv3Hub.WindowUploadResult.Sent);
        Assert.True(st.RecoverySentMs > 0);
    }

    private static void CollectRecovery(Slv3LightingFrameWriter writer, Slv3LightingFrameWriter.ChainRolling st, string mac, Slv3Hub.WindowUploadResult result)
    {
        st.UploadPriority = Slv3UploadPriority.Recovery;
        st.UploadResult = result;
        st.UploadStretch = 1;
        st.UploadFrames = Slv3LightingFrameWriter.WindowFrames;
        st.UploadDivisor = 1;
        st.Upload = Task.FromResult(result == Slv3Hub.WindowUploadResult.Sent);
        writer.CollectUpload(mac, st);
        st.ForceResend = false;
        st.ForcePriority = false;
    }

    [Theory]
    [InlineData(1, 3_000)]
    [InlineData(3, 3_000)]
    [InlineData(4, 4_000)]
    [InlineData(5, 8_000)]
    [InlineData(6, 16_000)]
    [InlineData(7, 30_000)]
    [InlineData(40, 30_000)]
    public void The_recovery_interval_ladder_is_three_at_base_then_four_eight_sixteen_and_thirty_seconds(int sent, double expectedMs)
    {
        Assert.Equal(expectedMs, Slv3LightingFrameWriter.RecoveryIntervalMs(sent));
    }

    [Fact]
    public void Unechoed_sent_windows_back_the_next_re_arm_off_along_the_ladder_and_not_admitted_does_not_advance_it()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        for (var sent = 1; sent <= 8; sent++)
        {
            CollectRecovery(writer, st, mac, Slv3Hub.WindowUploadResult.NotAdmitted);
            Assert.Equal(sent - 1, st.RecoverySent);
            CollectRecovery(writer, st, mac, Slv3Hub.WindowUploadResult.Sent);
            Assert.Equal(sent, st.RecoverySent);

            var interval = Slv3LightingFrameWriter.RecoveryIntervalMs(sent);
            writer.TickRecovery(mac, st, st.RecoverySentMs + interval - 1);
            Assert.False(st.ForceResend);
            writer.TickRecovery(mac, st, st.RecoverySentMs + interval);
            Assert.True(st.ForceResend);
        }
    }

    [Fact]
    public void A_revert_while_already_recovering_is_logged_but_does_not_bypass_the_recovery_backoff()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        for (var i = 0; i < 5; i++) CollectRecovery(writer, st, mac, Slv3Hub.WindowUploadResult.Sent);
        Assert.Equal(5, st.RecoverySent);
        st.RecoverySentMs = 50_000;
        var interval = Slv3LightingFrameWriter.RecoveryIntervalMs(st.RecoverySent);
        Assert.Equal(8_000, interval);

        // Live frame echoes, then the chain reverts again well before the 8 s recovery backoff elapses.
        var logs = new List<string>();
        hub.DeviceWatch.NoteSent(mac, "72000001", 51_000, logs.Add, live: true);
        hub.DeviceWatch.NoteReported(mac, "72000001", 51_500, logs.Add);
        hub.DeviceWatch.NoteReported(mac, "00000000", 53_500, logs.Add);
        Assert.Contains(logs, l => l.Contains("[slv3-revert]", StringComparison.Ordinal));

        writer.TickRecovery(mac, st, 53_500);
        Assert.True(st.Recovering);
        Assert.False(st.ForceResend);
        Assert.False(st.ForcePriority);
        Assert.Equal(5, st.RecoverySent);
        Assert.False(hub.DeviceWatch.TakeResend(mac));

        writer.TickRecovery(mac, st, 50_000 + interval - 1);
        Assert.False(st.ForceResend);

        writer.TickRecovery(mac, st, 50_000 + interval);
        Assert.True(st.ForceResend);
        Assert.True(st.ForcePriority);
        Assert.True(st.Recovering);
    }

    [Fact]
    public void A_live_echo_after_a_silence_ends_the_backoff_but_not_the_least_interval()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        for (var i = 0; i < 7; i++) CollectRecovery(writer, st, mac, Slv3Hub.WindowUploadResult.Sent);
        st.RecoverySentMs = 50_000;
        hub.DeviceWatch.NoteSent(mac, "72000001", 48_000, NoLog, live: true);
        writer.TickRecovery(mac, st, 51_900);
        Assert.False(st.ForceResend);

        hub.DeviceWatch.NoteReported(mac, "72000001", 52_000, NoLog);
        writer.TickRecovery(mac, st, 50_000 + Slv3DeviceWatch.ResendMinIntervalMs - 1);
        Assert.False(st.ForceResend);
        Assert.Equal(0, st.RecoverySent);
        writer.TickRecovery(mac, st, 50_000 + Slv3DeviceWatch.ResendMinIntervalMs);
        Assert.True(st.ForceResend);
        Assert.True(st.ForcePriority);
        Assert.True(st.Recovering);
    }

    [Fact]
    public void A_chain_that_echoes_live_frames_all_along_but_ignores_windows_keeps_its_backoff()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        for (var i = 0; i < 7; i++) CollectRecovery(writer, st, mac, Slv3Hub.WindowUploadResult.Sent);
        st.RecoverySentMs = 50_000;
        hub.DeviceWatch.NoteSent(mac, "02080811", 50_000, NoLog);

        // The first live frame goes out only once the ignored window has played out.
        for (var t = 56_000; t < 79_000; t += 1_000)
        {
            hub.DeviceWatch.NoteSent(mac, $"72{t:X6}", t, NoLog, live: true);
            hub.DeviceWatch.NoteReported(mac, $"72{t:X6}", t + 400, NoLog);
            writer.TickRecovery(mac, st, t + 400);
            Assert.False(st.ForceResend);
        }
        Assert.Equal(7, st.RecoverySent);
    }

    [Fact]
    public void Same_tick_window_echo_then_revert_re_enters_recovery_and_revert_then_echo_exits_cleanly()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        for (var i = 0; i < 4; i++) CollectRecovery(writer, st, mac, Slv3Hub.WindowUploadResult.Sent);
        st.WindowFirstFrame = 900;

        // Window echo followed by a revert before the next TickRecovery must leave old recovery and re-enter fresh.
        hub.DeviceWatch.NoteSent(mac, "0208080A", 20_000, NoLog);
        hub.DeviceWatch.NoteReported(mac, "0208080A", 20_100, NoLog);
        hub.DeviceWatch.NoteReported(mac, "00000000", 20_200, NoLog);

        writer.TickRecovery(mac, st, 20_200);
        Assert.True(st.Recovering);
        Assert.Equal(0, st.RecoverySent);
        Assert.True(st.ForceResend);
        Assert.True(st.ForcePriority);
        Assert.Equal(long.MinValue, st.WindowFirstFrame);
        Assert.Equal(hub.DeviceWatch.WindowEchoCount(mac), st.RecoveryEchoBase);

        // Revert followed by a window echo before TickRecovery clears the stale resend and exits recovery cleanly.
        st.ForceResend = false;
        st.ForcePriority = false;
        hub.DeviceWatch.NoteSent(mac, "0208080B", 30_000, NoLog);
        hub.DeviceWatch.NoteSent(mac, "72000002", 30_050, NoLog, live: true);
        hub.DeviceWatch.NoteReported(mac, "72000002", 30_100, NoLog);
        hub.DeviceWatch.NoteReported(mac, "00000000", 30_200, NoLog);
        hub.DeviceWatch.NoteReported(mac, "0208080B", 30_300, NoLog);

        writer.TickRecovery(mac, st, 30_300);
        Assert.False(st.Recovering);
        Assert.False(st.ForceResend);
        Assert.False(hub.DeviceWatch.TakeResend(mac));
    }

    [Fact]
    public void A_revert_during_recovery_clears_window_coverage_without_forcing_a_resend()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        for (var i = 0; i < 5; i++) CollectRecovery(writer, st, mac, Slv3Hub.WindowUploadResult.Sent);
        st.RecoverySentMs = 50_000;
        st.WindowFirstFrame = 900;

        hub.DeviceWatch.NoteSent(mac, "72000001", 51_000, NoLog, live: true);
        hub.DeviceWatch.NoteReported(mac, "72000001", 51_500, NoLog);
        hub.DeviceWatch.NoteReported(mac, "00000000", 53_500, NoLog);

        writer.TickRecovery(mac, st, 53_500);
        Assert.True(st.Recovering);
        Assert.Equal(long.MinValue, st.WindowFirstFrame);
        Assert.False(st.ForceResend);
        Assert.False(st.ForcePriority);
        Assert.Equal(5, st.RecoverySent);
    }

    [Fact]
    public void A_window_slot_echo_ends_recovery_and_the_next_revert_starts_the_ladder_over_while_a_live_report_does_not()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        for (var i = 0; i < 5; i++) CollectRecovery(writer, st, mac, Slv3Hub.WindowUploadResult.Sent);
        Assert.Equal(5, st.RecoverySent);

        hub.DeviceWatch.NoteSent(mac, "0208080B", 20_000, NoLog, live: true);
        hub.DeviceWatch.NoteReported(mac, "0208080B", 20_100, NoLog);
        writer.TickRecovery(mac, st, 20_100);
        Assert.True(st.Recovering);
        Assert.Equal(5, st.RecoverySent);

        hub.DeviceWatch.NoteSent(mac, "02080C01", 20_200, NoLog);
        hub.DeviceWatch.NoteReported(mac, "02080C01", 20_400, NoLog);
        writer.TickRecovery(mac, st, 20_400);
        Assert.False(st.Recovering);

        Revert(hub, mac, 60_000);
        writer.TickRecovery(mac, st, 60_000);
        Assert.True(st.Recovering);
        Assert.Equal(0, st.RecoverySent);
    }

    [Fact]
    public void The_recovery_diag_line_is_limited_to_every_fifth_sent_window_and_one_per_period()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        // Uploads that fail or are not admitted do not advance RecoverySent, so they log at most once per period.
        Assert.False(writer.MaybeLogRecovery(mac, st, 10_000 + 1_000));
        Assert.False(writer.MaybeLogRecovery(mac, st, 10_000 + 29_999));
        Assert.True(writer.MaybeLogRecovery(mac, st, 10_000 + 30_000));
        Assert.False(writer.MaybeLogRecovery(mac, st, 10_000 + 31_000));

        st.RecoverySent = 5;
        Assert.True(writer.MaybeLogRecovery(mac, st, 10_000 + 32_000));
        Assert.False(writer.MaybeLogRecovery(mac, st, 10_000 + 33_000));
    }

    [Fact]
    public void The_chain_description_reports_the_receiver_record_and_echo_state()
    {
        var (hub, _, _, _, _, _, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        hub.DeviceWatch.NoteReported(mac, "02080801", 1_000, NoLog);
        Assert.Contains("idx=02080801", hub.DescribeChain(mac));
        Assert.Contains("sinceEchoMs=", hub.DescribeChain(mac));
    }

    [Fact]
    public void Leaving_recovery_keeps_an_intent_raised_after_the_revert()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        st.IntentPending = true;
        hub.DeviceWatch.NoteSent(mac, "02080802", 10_100, NoLog);
        hub.DeviceWatch.NoteReported(mac, "02080802", 10_300, NoLog);

        writer.TickRecovery(mac, st, 10_300);

        Assert.False(st.Recovering);
        Assert.True(st.IntentPending);
    }

    [Fact]
    public void A_watch_reset_ends_recovery_or_rebases_the_echo_count()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var gone = Recovering(hub, writer, mac, 10_000);
        hub.DeviceWatch.Remove(mac, 11_000, NoLog);
        writer.TickRecovery(mac, gone, 11_000);
        Assert.False(gone.Recovering);

        var (hub2, _, _, _, _, writer2, _) = CreateBoundSetup();
        var st = Recovering(hub2, writer2, mac, 10_000);
        Assert.Equal(1, st.RecoveryEchoBase);
        hub2.DeviceWatch.Remove(mac, 11_000, NoLog);
        hub2.DeviceWatch.NoteSent(mac, "02080803", 11_100, NoLog);
        writer2.TickRecovery(mac, st, 11_100);
        Assert.True(st.Recovering);
        Assert.Equal(0, st.RecoveryEchoBase);

        hub2.DeviceWatch.NoteReported(mac, "02080803", 11_300, NoLog);
        writer2.TickRecovery(mac, st, 11_300);
        Assert.False(st.Recovering);
    }

    [Fact]
    public void A_window_echo_is_matched_after_more_live_frames_than_the_ring_holds()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        hub.DeviceWatch.NoteSent(mac, "02080850", 10_100, NoLog);
        for (var i = 0; i < 9; i++)
        {
            hub.DeviceWatch.NoteSent(mac, $"0208086{i}", 10_200 + i, NoLog, live: true);
        }
        hub.DeviceWatch.NoteReported(mac, "02080850", 10_400, NoLog);
        Assert.Equal(st.RecoveryEchoBase + 1, hub.DeviceWatch.WindowEchoCount(mac));
        writer.TickRecovery(mac, st, 10_400);
        Assert.False(st.Recovering);
    }

    [Fact]
    public void A_live_frame_echo_does_not_end_recovery()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = Recovering(hub, writer, mac, 10_000);
        hub.DeviceWatch.NoteSent(mac, "0208080A", 10_100, NoLog, live: true);
        hub.DeviceWatch.NoteReported(mac, "0208080A", 10_300, NoLog);
        writer.TickRecovery(mac, st, 10_300);
        Assert.True(st.Recovering);
    }

    [Fact]
    public void No_recovery_window_starts_or_is_armed_during_a_busy_spell_and_one_is_never_in_flight_twice()
    {
        var now = 1_000_000 * TimeSpan.TicksPerMillisecond;
        var (hub, net, _) = Slv3TestHub.CreateConnected(() => now / TimeSpan.TicksPerMillisecond);
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var writer = new Slv3LightingFrameWriter(new LightingEngine(), hub, store, identify, new Slv3LightingDeviceProvider(hub, store, identify), () => now);
        var mac = Convert.ToHexString(FanMac);
        var ms = now / TimeSpan.TicksPerMillisecond;
        var st = Recovering(hub, writer, mac, ms);

        SpellOn(hub, net, ref now);
        // The armed window from the revert is held, and a new one is not armed.
        Assert.True(writer.HoldUploadForBusy(mac, st));
        st.ForceResend = false;
        writer.TickRecovery(mac, st, now / TimeSpan.TicksPerMillisecond);
        Assert.False(st.ForceResend);

        // Off the spell: a window in flight or queued blocks the next one, and a free chain gets one.
        net.RxBusy = false;
        now += 1_000 * TimeSpan.TicksPerMillisecond;
        Assert.True(hub.PollTick());
        Assert.False(hub.TxThrottled);
        var later = now / TimeSpan.TicksPerMillisecond;
        // The spell's end asks every chain for a replay resend; recovery owns this chain, so it must not take it.
        st.ForceResend = false;
        st.Upload = new TaskCompletionSource<bool>().Task;
        writer.TickRecovery(mac, st, later);
        Assert.False(st.ForceResend);
        st.Upload = null;
        writer.TickRecovery(mac, st, later);
        Assert.True(st.ForceResend);
    }

    [Fact]
    public async Task A_not_admitted_recovery_window_retries_without_failing_the_chain()
    {
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        Slv3TestHub.FillAir(hub, Slv3TxBudget.PayloadsPerSecond);
        var st = Recovering(hub, writer, mac, 10_000);
        st.UploadPriority = Slv3UploadPriority.Recovery;
        st.Upload = writer.UploadWindowAsync(mac, st, new byte[30 * 40 * 3], 40, 1001, 1, 53, maxQueueMs: 50);
        Assert.False(await st.Upload);
        writer.CollectUpload(mac, st);
        Assert.True(st.Recovering);
        Assert.True(st.ForceResend);
        Assert.False(st.Failing);
        Assert.Equal(0, st.DiagFailed);
    }

    [Fact]
    public void The_learned_divisor_survives_passes_with_unchanged_size_inputs_and_resets_when_one_changes()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = new Slv3LightingFrameWriter.ChainRolling();
        var inputs = new Slv3LightingFrameWriter.SizeInputs(7, 174, 30, 1, false);

        Assert.True(writer.ResetDivisorIfSizeChanged(mac, st, inputs, 0));
        st.ProbeFailures = 3;
        st.LastCompressedBytes = 999;
        // Settling and no-look-ahead passes with the same inputs.
        Assert.False(writer.ResetDivisorIfSizeChanged(mac, st, inputs, 100));
        Assert.False(writer.ResetDivisorIfSizeChanged(mac, st, inputs, 60_000));
        Assert.Equal(3, st.ProbeFailures);
        Assert.Equal(999, st.LastCompressedBytes);

        foreach (var changed in new[]
        {
            inputs with { Sig = 8 }, inputs with { Leds = 175 }, inputs with { Frames = 60 },
            inputs with { Stretch = 2 }, inputs with { Identifying = true },
        })
        {
            st.ProbeFailures = 3;
            Assert.True(writer.ResetDivisorIfSizeChanged(mac, st, changed, 0));
            Assert.Equal(0, st.ProbeFailures);
            Assert.False(writer.ResetDivisorIfSizeChanged(mac, st, changed, 0));
            Assert.True(writer.ResetDivisorIfSizeChanged(mac, st, inputs, 0));
        }
    }

    [Fact]
    public async Task A_small_chain_window_uploads_unchanged()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var st = new Slv3LightingFrameWriter.ChainRolling();
        Assert.True(await writer.UploadWindowAsync(Convert.ToHexString(FanMac), st, new byte[30 * 40 * 3], 40, 1001, 1, 53));
        Assert.Equal(1, st.UploadDivisor);
    }

    [Fact]
    public async Task A_size_refusal_at_the_floor_is_not_a_write_failure()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var chainKey = Slv3LightingDeviceProvider.DeviceIdFor(mac);
        LightingWriteHealth.Shared.Forget(chainKey);
        var full = new byte[Slv3LightingFrameWriter.WindowFrames * 800 * 3];
        new Random(3).NextBytes(full);

        var st = new Slv3LightingFrameWriter.ChainRolling();
        st.Upload = writer.UploadWindowAsync(mac, st, full, 800, 1001, 1, 53);
        Assert.False(await st.Upload);
        Assert.Equal(Slv3Hub.WindowUploadResult.TooLarge, st.UploadResult);
        writer.CollectUpload(mac, st);

        Assert.False(st.Failing);
        Assert.Equal(long.MinValue, st.WindowFirstFrame);
        Assert.False(LightingWriteHealth.Shared.IsFailing(chainKey));
    }

    [Fact]
    public void ReduceWindow_by_three_samples_the_group_midpoint_and_clamps_at_the_window_ends()
    {
        const long First = 1000;
        var full = new byte[Slv3LightingFrameWriter.WindowFrames * 3];
        for (var j = 0; j < Slv3LightingFrameWriter.WindowFrames; j++)
        {
            Array.Fill(full, (byte)j, Slv3LightingFrameWriter.WindowSlot(First + j) * 3, 3);
        }

        var reduced = Slv3LightingFrameWriter.ReduceWindow(full, 1, First, 3);

        Assert.Equal(10 * 3, reduced.Length);
        // The first group samples its midpoint frame; the last group runs past the window and clamps to its final frame.
        Assert.Equal(3, reduced[(int)(334 % 10) * 3]);
        Assert.Equal(29, reduced[(int)(343 % 10) * 3]);
    }

    private static Slv3LightingFrameWriter.ChainRolling Joinable(double lastUploadMs, double retryAtMs = 0) =>
        new() { Joinable = true, LastUploadStartMs = lastUploadMs, RetryAtMs = retryAtMs };

    [Fact]
    public void An_oversized_chain_waiting_out_its_retry_never_holds_the_upload_turn()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var oversized = Joinable(0, retryAtMs: 10_000);
        var rolling = new[] { oversized, Joinable(100), Joinable(200), Joinable(300) };
        for (var i = 0; i < rolling.Length; i++) writer._rolling["m" + i] = rolling[i];

        // The three normal chains take the turn in order of waiting even though the oversized one waited longest.
        Assert.True(writer.IsNextToUpload(rolling[1], 1000));
        Assert.False(writer.IsNextToUpload(rolling[2], 1000));
        rolling[1].LastUploadStartMs = 1000;
        Assert.True(writer.IsNextToUpload(rolling[2], 1000));
        rolling[2].LastUploadStartMs = 1100;
        Assert.True(writer.IsNextToUpload(rolling[3], 1000));
        rolling[3].LastUploadStartMs = 1200;
        Assert.True(writer.IsNextToUpload(rolling[1], 1300));

        // Once the retry time passes it competes again, as the longest waiting.
        Assert.True(writer.IsNextToUpload(oversized, 20_000));
        Assert.False(writer.IsNextToUpload(rolling[1], 20_000));
    }

    [Fact]
    public void A_divisor_learned_under_a_longer_plan_is_not_kept_after_the_plan_drops()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = new Slv3LightingFrameWriter.ChainRolling
        {
            UploadFrames = Slv3LightingFrameWriter.LongWindowFrames,
            UploadStretch = 1,
            UploadDivisor = 5,
            UploadResult = Slv3Hub.WindowUploadResult.Sent,
            Upload = Task.FromResult(true),
        };
        // The writer plans short windows, so an upload that settled at a long window's divisor must not teach it.
        writer.CollectUpload(mac, st);
        Assert.Equal(1, writer.StartDivisor(mac, st, 0));
    }

    [Fact]
    public async Task The_learned_divisor_resets_on_a_content_change_and_probes_one_step_lower_periodically()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var full = NoisyGradientWindow(174);
        var st = new Slv3LightingFrameWriter.ChainRolling();
        st.Upload = writer.UploadWindowAsync(mac, st, full, 174, 1001, 1, 53);
        await st.Upload;
        st.UploadStretch = 1;
        writer.CollectUpload(mac, st);
        // This content sits near the cap, which the size check would call hopeless; it is covered on its own.
        st.LastCompressedBytes = 0;
        Assert.Equal(2, writer.StartDivisor(mac, st, 0));

        // Within the probe period the remembered divisor is used; once due, one step lower is tried once.
        var probeAt = st.ProbeAtMs;
        Assert.Equal(2, writer.StartDivisor(mac, st, probeAt - 1));
        Assert.Equal(1, writer.StartDivisor(mac, st, probeAt));
        Assert.Equal(2, writer.StartDivisor(mac, st, probeAt + 1));

        writer.ResetWindowDivisor(mac, st);
        Assert.Equal(1, writer.StartDivisor(mac, st, probeAt + 2));
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(1001)]
    [InlineData(1002)]
    [InlineData(1003)]
    [InlineData(1004)]
    [InlineData(1005)]
    public void The_safety_margin_start_covers_every_divisor_an_upload_may_land_on(long first)
    {
        var latest = Slv3LightingFrameWriter.LatestLoopStart(first);
        for (var d = 1; d <= Slv3LightingFrameWriter.MaxWindowDivisor; d++)
        {
            Assert.True(latest >= (first + d - 1) / d * d);
        }
    }

    [Fact]
    public async Task A_refused_probe_steps_back_up_to_the_remembered_divisor_within_the_same_call()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var full = NoisyGradientWindow(174);
        var st = new Slv3LightingFrameWriter.ChainRolling();
        st.Upload = writer.UploadWindowAsync(mac, st, full, 174, 1001, 1, 53);
        await st.Upload;
        st.UploadStretch = 1;
        writer.CollectUpload(mac, st);
        st.LastCompressedBytes = 0;

        var probeStart = writer.StartDivisor(mac, st, st.ProbeAtMs);
        Assert.Equal(1, probeStart);
        st.Upload = writer.UploadWindowAsync(mac, st, full, 174, 1001, probeStart, 53);
        Assert.True(await st.Upload);
        Assert.Equal(2, st.UploadDivisor);
        writer.CollectUpload(mac, st);
        Assert.Equal(2, writer.StartDivisor(mac, st, 0));
    }

    private async Task<(Slv3LightingFrameWriter Writer, string Mac, Slv3LightingFrameWriter.ChainRolling St)> ChainReducedToTwo()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var st = new Slv3LightingFrameWriter.ChainRolling();
        st.Upload = writer.UploadWindowAsync(mac, st, NoisyGradientWindow(174), 174, 1001, 1, 53);
        await st.Upload;
        st.UploadStretch = 1;
        writer.CollectUpload(mac, st);
        Assert.Equal(2, st.UploadDivisor);
        return (writer, mac, st);
    }

    [Fact]
    public async Task A_probe_that_cannot_fit_is_skipped_without_compressing_a_window()
    {
        var (writer, mac, st) = await ChainReducedToTwo();
        // The last fit sat at the cap, so one divisor lower holds twice the bytes.
        st.LastCompressedBytes = TinyUz.MaxCompressedLength;
        var probeAt = st.ProbeAtMs;
        Assert.Equal(2, writer.StartDivisor(mac, st, probeAt));
        Assert.False(st.Probing);
        Assert.True(st.ProbeAtMs > probeAt);
        Assert.True(Slv3LightingFrameWriter.ProbeCannotFit(st, 2));
    }

    [Fact]
    public async Task A_probe_with_room_under_the_cap_is_tried()
    {
        var (writer, mac, st) = await ChainReducedToTwo();
        st.LastCompressedBytes = 4000;
        Assert.Equal(1, writer.StartDivisor(mac, st, st.ProbeAtMs));
        Assert.True(st.Probing);
    }

    [Fact]
    public async Task A_probe_that_falls_back_doubles_the_wait_at_once_and_one_that_lands_lower_clears_it()
    {
        var (writer, mac, st) = await ChainReducedToTwo();
        st.LastCompressedBytes = 4000;
        double start = st.ProbeAtMs;
        Assert.Equal(1, writer.StartDivisor(mac, st, start));
        var period = st.ProbeAtMs - start;

        // The probe came back at the remembered divisor: the very next wait is already doubled.
        st.Upload = Task.FromResult(true);
        st.UploadResult = Slv3Hub.WindowUploadResult.Sent;
        st.UploadStretch = 1;
        st.UploadDivisor = 2;
        writer.CollectUpload(mac, st);
        Assert.Equal(1, st.ProbeFailures);
        Assert.Equal(2 * period, st.ProbeAtMs - start);

        start = st.ProbeAtMs;
        st.LastCompressedBytes = 4000;
        Assert.Equal(1, writer.StartDivisor(mac, st, start));
        st.Upload = Task.FromResult(true);
        st.UploadResult = Slv3Hub.WindowUploadResult.Sent;
        st.UploadStretch = 1;
        st.UploadDivisor = 2;
        writer.CollectUpload(mac, st);
        Assert.Equal(4 * period, st.ProbeAtMs - start);

        // This probe fit one divisor lower.
        start = st.ProbeAtMs;
        st.LastCompressedBytes = 4000;
        Assert.Equal(1, writer.StartDivisor(mac, st, start));
        st.Upload = Task.FromResult(true);
        st.UploadResult = Slv3Hub.WindowUploadResult.Sent;
        st.UploadStretch = 1;
        st.UploadDivisor = 1;
        writer.CollectUpload(mac, st);
        Assert.Equal(0, st.ProbeFailures);
    }

    [Fact]
    public void The_busy_defer_deadline_leaves_a_render_wait_an_upload_a_turn_and_the_plan_margin()
    {
        // The seven-chain Media plan's turn, the render lead and the assumed upload.
        var plan = Slv3LightingFrameWriter.WindowPlan(new[] { Measured(11, 60), Measured(7, 60), Measured(7, 60), Measured(8, 60), Measured(7, 60), Measured(14, 60), Measured(3, 60) });
        var turn = plan.CycleMs / 7;
        var deadline = Slv3LightingFrameWriter.BusyDeferDeadlineMs(turn, 150, turn);
        Assert.Equal(turn + 100 + 200 + turn + 1000, deadline, 6);
        // A slower observed upload raises it.
        Assert.Equal(deadline + 300, Slv3LightingFrameWriter.BusyDeferDeadlineMs(turn, 500, turn), 6);
        // A turn arrives with more window left than the deadline, so a deferral has room and still leaves a retry.
        var turnWindowRemainingMs = Slv3LightingFrameWriter.WindowMarginMs(plan.Stretch, plan.Frames, plan.CycleMs, 200) + 400;
        Assert.True(turnWindowRemainingMs > deadline);
        // A released chain keeps a full retry: the deadline is at least what one retry takes.
        Assert.True(deadline >= turn + 100 + 200 + turn);
    }

    [Fact]
    public void Seven_chain_plan_holds_continuation_uploads_and_keeps_chain_covered_during_a_busy_spell()
    {
        var now = 1_000_000 * TimeSpan.TicksPerMillisecond;
        var (hub, net, _) = Slv3TestHub.CreateConnected(() => now / TimeSpan.TicksPerMillisecond);
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var writer = new Slv3LightingFrameWriter(new LightingEngine(), hub, store, identify, new Slv3LightingDeviceProvider(hub, store, identify), () => now);
        for (var i = 0; i < 8; i++)
        {
            var utc = 1_000_000.0 + i * 250;
            writer._clock.Add((utc, 5_000 + 1.6002 * utc));
        }

        SpellOn(hub, net, ref now);
        var mac = Convert.ToHexString(FanMac);
        var st = new Slv3LightingFrameWriter.ChainRolling { WindowFirstFrame = 0 };
        Assert.True(writer.HoldUploadForBusy(mac, st));
        Assert.True(writer.ChainCovered(st, 1_001_000));
    }

    [Fact]
    public void Per_chain_periodic_work_spreads_over_stable_slots()
    {
        var macs = new[] { "04EF71E566E1", "4ED271E566E1", "D716CCE566E1", "1150D8E566E1", "7F9987E566E1", "884713506CE1", "E300CCE566E1", "F7C806F517E1" };
        var slots = new HashSet<int>();
        foreach (var mac in macs)
        {
            var slot = Slv3LightingFrameWriter.StaggerSlot(mac, 8);
            Assert.InRange(slot, 0, 7);
            Assert.Equal(slot, Slv3LightingFrameWriter.StaggerSlot(mac, 8));
            slots.Add(slot);
        }
        Assert.True(slots.Count >= 4, $"only {slots.Count} distinct slots");
    }

    [Theory]
    // A long window just landed: plenty left, so the turn can wait.
    [InlineData(1000, 1000, 60, 4, true)]
    // About 2 s left at the stretch 4 step (15 frames): still beyond the deadline.
    [InlineData(1000, 1043, 60, 4, true)]
    // Under the deadline: the turn is due.
    [InlineData(1000, 1051, 60, 4, false)]
    // A window that is already past its wrap margin is never deferred.
    [InlineData(1000, 1058, 60, 4, false)]
    // A short window never holds more than the deadline.
    [InlineData(1000, 1000, 30, 1, false)]
    public void A_busy_rx_defers_a_turn_only_while_the_window_has_time_beyond_the_upload_deadline(long first, long current, int frames, int stretch, bool defer)
    {
        Assert.Equal(defer, Slv3LightingFrameWriter.WindowOutlastsBusyDeadline(first, current, frames, stretch, 1200));
    }

    [Fact]
    public void A_deferring_chain_does_not_hold_the_upload_turn()
    {
        var (_, _, _, _, _, writer, _) = CreateBoundSetup();
        var deferring = Joinable(0);
        deferring.BusyDeferred = true;
        var waiting = Joinable(100);
        writer._rolling["a"] = deferring;
        writer._rolling["b"] = waiting;

        Assert.True(writer.IsNextToUpload(waiting, 1000));
        deferring.BusyDeferred = false;
        Assert.False(writer.IsNextToUpload(waiting, 1000));
    }

    [Fact]
    public void A_landed_window_keeps_the_chain_covered_with_no_device_echo_consulted()
    {
        // During an RX busy spell the dongle reports no echoes; the writer takes only the upload outcome, so a sent window rolls on.
        var (hub, _, _, _, _, writer, _) = CreateBoundSetup();
        var st = new Slv3LightingFrameWriter.ChainRolling { UploadFirstFrame = 500, UploadStretch = 1, UploadFrames = Slv3LightingFrameWriter.WindowFrames, UploadDivisor = 1, Failing = true };
        st.Upload = Task.FromResult(true);
        st.UploadResult = Slv3Hub.WindowUploadResult.Sent;

        writer.CollectUpload(Convert.ToHexString(FanMac), st);

        Assert.False(st.Failing);
        Assert.Equal(500, st.WindowFirstFrame);
        Assert.False(hub.TxThrottled);
    }

    // A hub on the same manual clock as the writer (ticks), with the RX switchable to busy.
    private static void SpellOn(Slv3Hub hub, Slv3TestHub.FakeSlv3Network net, ref long now)
    {
        net.RxBusy = true;
        for (var i = 0; i < 5; i++)
        {
            now += 1_000 * TimeSpan.TicksPerMillisecond;
            Assert.True(hub.PollTick());
        }
        Assert.True(hub.TxThrottled);
    }

    [Fact]
    public void A_chain_with_a_window_stays_covered_past_its_end_while_uploads_are_held_and_live_again_for_intent_or_after_the_spell()
    {
        var now = 1_000_000 * TimeSpan.TicksPerMillisecond;
        var (hub, net, _) = Slv3TestHub.CreateConnected(() => now / TimeSpan.TicksPerMillisecond);
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var writer = new Slv3LightingFrameWriter(new LightingEngine(), hub, store, identify, new Slv3LightingDeviceProvider(hub, store, identify), () => now);
        for (var i = 0; i < 8; i++)
        {
            var utc = 1_000_000.0 + i * 250;
            writer._clock.Add((utc, 5_000 + 1.6002 * utc));
        }
        var mac = Convert.ToHexString(FanMac);
        // A window long past its end by the fitted clock.
        var expired = new Slv3LightingFrameWriter.ChainRolling { WindowFirstFrame = 0 };

        Assert.False(writer.ChainCovered(expired, 1_001_000));
        SpellOn(hub, net, ref now);
        Assert.True(writer.ChainCovered(expired, 1_001_000));
        Assert.True(writer.HoldUploadForBusy(mac, expired));
        // No window to loop: live frames carry the chain.
        Assert.False(writer.ChainCovered(new Slv3LightingFrameWriter.ChainRolling(), 1_001_000));
        // A user-intent change is neither held nor covered by the old window.
        expired.IntentPending = true;
        Assert.False(writer.ChainCovered(expired, 1_001_000));
        Assert.False(writer.HoldUploadForBusy(mac, expired));

        expired.IntentPending = false;
        net.RxBusy = false;
        now += 1_000 * TimeSpan.TicksPerMillisecond;
        Assert.True(hub.PollTick());
        Assert.False(writer.HoldUploadForBusy(mac, expired));
        Assert.False(writer.ChainCovered(expired, 1_001_000));
    }

    [Fact]
    public void A_brightness_only_preset_change_waits_for_the_end_of_a_busy_spell_but_a_setting_change_goes_out()
    {
        var now = 1_000_000 * TimeSpan.TicksPerMillisecond;
        var (hub, net, tx) = Slv3TestHub.CreateConnected(() => now / TimeSpan.TicksPerMillisecond);
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, DevType = 2, FanCount = 0 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var engine = new LightingEngine();
        var frames = provider.BuildFrames(0).ToArray();
        foreach (var frame in frames) frame.Publish();
        engine.UpdateDevices(frames);
        var writer = new Slv3LightingFrameWriter(engine, hub, store, identify, provider, () => now);
        SetStrimer(store, ls => ls.Mode = "rainbow");
        writer.Tick();
        var sent = tx.SentFrames.Count;
        Assert.True(sent > 0);

        SpellOn(hub, net, ref now);
        sent = tx.SentFrames.Count;
        store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
        now += 5_000 * TimeSpan.TicksPerMillisecond;
        writer.Tick();
        Assert.Equal(sent, tx.SentFrames.Count);

        SetStrimer(store, ls => ls.Speed = 4);
        now += 5_000 * TimeSpan.TicksPerMillisecond;
        writer.Tick();
        Assert.True(tx.SentFrames.Count > sent);

        // The brightness step reaches the chain once the spell is over.
        store.Update(s => s.Lighting.GlobalBrightness = 0.25f);
        net.RxBusy = false;
        now += 1_000 * TimeSpan.TicksPerMillisecond;
        Assert.True(hub.PollTick());
        sent = tx.SentFrames.Count;
        now += 5_000 * TimeSpan.TicksPerMillisecond;
        writer.Tick();
        Assert.True(tx.SentFrames.Count > sent);
    }

    private static Slv3LightingFrameWriter NewWriter(out string mac)
    {
        var now = 1_000_000 * TimeSpan.TicksPerMillisecond;
        var (hub, _, _) = Slv3TestHub.CreateConnected(() => now / TimeSpan.TicksPerMillisecond);
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        mac = Convert.ToHexString(FanMac);
        return new Slv3LightingFrameWriter(new LightingEngine(), hub, store, identify, new Slv3LightingDeviceProvider(hub, store, identify), () => now);
    }

    [Fact]
    public void A_failed_upload_drops_the_window_and_counts_as_intent_so_a_retry_is_not_held()
    {
        var writer = NewWriter(out var mac);
        var st = new Slv3LightingFrameWriter.ChainRolling { WindowFirstFrame = 5, Upload = Task.FromResult(false) };

        writer.CollectUpload(mac, st);

        Assert.Equal(long.MinValue, st.WindowFirstFrame);
        Assert.True(st.IntentPending);
        Assert.False(writer.ChainCovered(st, 1_001_000));
    }

    [Fact]
    public void A_successful_upload_clears_intent()
    {
        var writer = NewWriter(out var mac);
        var st = new Slv3LightingFrameWriter.ChainRolling
        {
            IntentPending = true,
            UploadIntentGen = 1,
            UploadPayload = new byte[3],
            UploadLedCount = 1,
            UploadDivisor = 1,
            Upload = Task.FromResult(true),
        };

        writer.CollectUpload(mac, st);

        Assert.False(st.IntentPending);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(5_000.0)]
    public void A_resend_always_drops_the_window_and_marks_intent(double retryAtMs)
    {
        var st = new Slv3LightingFrameWriter.ChainRolling { WindowFirstFrame = 5, RetryAtMs = retryAtMs };

        Slv3LightingFrameWriter.RequestResend(st, 1000);

        Assert.Equal(long.MinValue, st.WindowFirstFrame);
        Assert.True(st.IntentPending);
    }

    [Fact]
    public void Master_brightness_reaching_or_leaving_zero_is_intent_but_other_steps_are_not()
    {
        var st = new Slv3LightingFrameWriter.ChainRolling();

        Slv3LightingFrameWriter.NoteMasterLevel(st, 0.5f);
        Assert.False(st.IntentPending);
        Slv3LightingFrameWriter.NoteMasterLevel(st, 0.25f);
        Assert.False(st.IntentPending);
        Slv3LightingFrameWriter.NoteMasterLevel(st, 0f);
        Assert.True(st.IntentPending);
        st.IntentPending = false;
        Slv3LightingFrameWriter.NoteMasterLevel(st, 0f);
        Assert.False(st.IntentPending);
        Slv3LightingFrameWriter.NoteMasterLevel(st, 0.25f);
        Assert.True(st.IntentPending);
    }

    [Fact]
    public void A_window_upload_forgets_the_preset_base_signature()
    {
        var writer = NewWriter(out var mac);
        var field = typeof(Slv3LightingFrameWriter).GetField("_presetBaseSent", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var bases = (Dictionary<string, int>)field.GetValue(writer)!;
        bases[mac] = 7;
        var st = new Slv3LightingFrameWriter.ChainRolling { UploadPayload = new byte[3], UploadLedCount = 1, UploadDivisor = 1, Upload = Task.FromResult(true) };

        writer.CollectUpload(mac, st);

        Assert.False(bases.ContainsKey(mac));
    }

    [Fact]
    public void An_intent_that_arrives_during_an_upload_survives_its_success()
    {
        var writer = NewWriter(out var mac);
        var st = new Slv3LightingFrameWriter.ChainRolling { UploadPayload = new byte[3], UploadLedCount = 1, UploadDivisor = 1, Upload = Task.FromResult(true) };
        st.IntentPending = true;
        st.UploadIntentGen = st.IntentGen;
        st.IntentPending = true;

        writer.CollectUpload(mac, st);

        Assert.True(st.IntentPending);
    }

    [Fact]
    public void A_replay_resend_keeps_the_window_and_adds_no_intent()
    {
        var st = new Slv3LightingFrameWriter.ChainRolling { WindowFirstFrame = 5 };

        Slv3LightingFrameWriter.RequestResend(st, 1000, priority: false);

        Assert.Equal(5, st.WindowFirstFrame);
        Assert.False(st.IntentPending);
        Assert.True(st.ForceResend);
    }

    [Fact]
    public void A_failed_intent_upload_in_a_busy_spell_is_not_retried_and_leaves_no_retry_backoff()
    {
        var now = 1_000_000 * TimeSpan.TicksPerMillisecond;
        var (hub, net, _) = Slv3TestHub.CreateConnected(() => now / TimeSpan.TicksPerMillisecond);
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var writer = new Slv3LightingFrameWriter(new LightingEngine(), hub, store, identify, new Slv3LightingDeviceProvider(hub, store, identify), () => now);
        var mac = Convert.ToHexString(FanMac);
        var calm = new Slv3LightingFrameWriter.ChainRolling { WindowFirstFrame = 5, Upload = Task.FromResult(false) };
        calm.IntentPending = true;
        writer.CollectUpload(mac, calm);
        Assert.True(calm.IntentPending);

        SpellOn(hub, net, ref now);
        var busy = new Slv3LightingFrameWriter.ChainRolling { WindowFirstFrame = 5, Upload = Task.FromResult(false) };
        busy.IntentPending = true;
        busy.UploadIntentGen = busy.IntentGen;
        writer.CollectUpload(mac, busy);

        Assert.False(busy.IntentPending);
        Assert.Equal(long.MinValue, busy.WindowFirstFrame);
        Assert.Equal(0, busy.RetryAtMs);
        // A revert right after the failure is not swallowed.
        Slv3LightingFrameWriter.RequestResend(busy, 1000);
        Assert.True(busy.IntentPending);
        Assert.True(busy.ForceResend);
    }

    private static (Slv3LightingFrameWriter writer, string mac) SpellWriter()
    {
        var now = 1_000_000 * TimeSpan.TicksPerMillisecond;
        var (hub, net, _) = Slv3TestHub.CreateConnected(() => now / TimeSpan.TicksPerMillisecond);
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
        Assert.True(hub.DriveTick());
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var writer = new Slv3LightingFrameWriter(new LightingEngine(), hub, store, identify, new Slv3LightingDeviceProvider(hub, store, identify), () => now);
        SpellOn(hub, net, ref now);
        return (writer, Convert.ToHexString(FanMac));
    }

    [Fact]
    public void A_failed_intent_upload_in_a_busy_spell_keeps_an_intent_that_arrived_mid_flight()
    {
        var (writer, mac) = SpellWriter();
        var st = new Slv3LightingFrameWriter.ChainRolling { WindowFirstFrame = 5, Upload = Task.FromResult(false) };
        st.IntentPending = true;
        st.UploadIntentGen = st.IntentGen;
        st.IntentPending = true;

        writer.CollectUpload(mac, st);

        Assert.True(st.IntentPending);
    }

    [Fact]
    public void A_chain_held_for_a_busy_spell_does_not_win_the_forced_turn_over_an_intent_chain()
    {
        var (writer, _) = SpellWriter();
        var held = Joinable(0);
        held.ForceResend = true;
        var intent = Joinable(100);
        intent.IntentPending = true;
        writer._rolling["a"] = held;
        writer._rolling["b"] = intent;

        Assert.True(writer.IsNextToUpload(intent, 1000));
        Assert.True(writer.IsNextToUpload(held, 1000));
        held.IntentPending = true;
        Assert.False(writer.IsNextToUpload(intent, 1000));
    }

    private static List<byte[]> SelectFrames(Slv3TestHub.FakeTxTransport tx) =>
        tx.SentFrames.FindAll(f => f.Length >= 6 && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfSelect);

    private static bool SameFrames(List<byte[]> a, List<byte[]> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Length != b[i].Length) return false;
            for (var j = 0; j < a[i].Length; j++)
            {
                // Bytes 20 to 23 are the effect index, new on every push; the rest is the colors.
                if (j is < 20 or > 23 && a[i][j] != b[i][j]) return false;
            }
        }
        return true;
    }

    [Fact]
    public void IdentifyChain_flashes_the_streamed_frames_then_the_effect_resumes()
    {
        var now = DateTime.UtcNow.Ticks;
        var (_, _, tx, _, _, writer, frames) = CreateBoundSetup(() => now);
        FillAll(frames, 10, 20, 30);
        writer.Tick();
        var baseline = RgbSyncFrames(tx);
        Assert.NotEmpty(baseline);

        now += 500 * TimeSpan.TicksPerMillisecond;
        tx.SentFrames.Clear();
        writer.Tick();
        Assert.Empty(RgbSyncFrames(tx));

        Assert.True(writer.IdentifyChain(Convert.ToHexString(FanMac), 1_000));
        now += 500 * TimeSpan.TicksPerMillisecond;
        writer.Tick();
        var flash = RgbSyncFrames(tx);
        Assert.NotEmpty(flash);
        Assert.False(SameFrames(baseline, flash));

        // The flash counted from the tick that first rendered it, so it is still showing inside its duration.
        now += 600 * TimeSpan.TicksPerMillisecond;
        tx.SentFrames.Clear();
        writer.Tick();
        // Still inside the duration: the blinking flash keeps pushing, and none of it is the resumed effect.
        var during = RgbSyncFrames(tx);
        Assert.NotEmpty(during);
        Assert.False(SameFrames(baseline, during));

        now += 1_500 * TimeSpan.TicksPerMillisecond;
        tx.SentFrames.Clear();
        writer.Tick();
        Assert.True(SameFrames(baseline, RgbSyncFrames(tx)));
    }

    [Fact]
    public void Identify_duration_counts_from_the_push_not_from_the_request_or_a_read()
    {
        var tracker = new Np50IdentifyTracker();
        tracker.Schedule("z", 1_000, startOnShown: true);
        var later = DateTime.UtcNow.Ticks + TimeSpan.FromSeconds(10).Ticks;

        // Reads, however late, neither start nor spend the flash.
        Assert.True(tracker.TryGetActive("z", later, out _));
        Assert.True(tracker.TryGetActive("z", later + TimeSpan.FromSeconds(5).Ticks, out _));

        tracker.MarkShown("z", later);
        Assert.True(tracker.TryGetActive("z", later + 900 * TimeSpan.TicksPerMillisecond, out var start));
        Assert.Equal(later, start);
        Assert.False(tracker.TryGetActive("z", later + 1_100 * TimeSpan.TicksPerMillisecond, out _));
    }

    [Fact]
    public void An_unshown_flash_lapses_unseen_after_the_acceptance_window()
    {
        var tracker = new Np50IdentifyTracker();
        tracker.Schedule("z", 1_000, startOnShown: true);
        var now = DateTime.UtcNow.Ticks;

        Assert.True(tracker.TryGetActive("z", now + TimeSpan.FromSeconds(20).Ticks, out _));
        Assert.False(tracker.TryGetActive("z", now + TimeSpan.FromSeconds(40).Ticks, out _));
        // A late push finds nothing to start.
        tracker.MarkShown("z", now + TimeSpan.FromSeconds(41).Ticks);
        Assert.False(tracker.TryGetActive("z", now + TimeSpan.FromSeconds(41).Ticks, out _));
    }

    [Fact]
    public async Task A_held_chain_keeps_its_flash_until_a_frame_carrying_it_is_pushed()
    {
        var now = DateTime.UtcNow.Ticks;
        var (_, _, tx, _, engine, writer, frames) = CreateBoundSetup(() => now);
        try
        {
            await StartActiveEngine(engine);
            FillAll(frames, 159, 0, 113);
            writer.Tick();
            Assert.NotEmpty(RgbSyncFrames(tx));
            var baseline = RgbSyncFrames(tx);

            // The chain's frame is rebuilt unpainted, so the writer holds it back while the flash waits.
            var fresh = frames.ConvertAll(f => new DeviceFrame(f.Index, f.Id, f.LedCount));
            engine.UpdateDevices(fresh.ToArray());
            Assert.True(writer.IdentifyChain(Convert.ToHexString(FanMac), 1_000));
            tx.SentFrames.Clear();
            for (var i = 0; i < 4; i++)
            {
                now += 500 * TimeSpan.TicksPerMillisecond;
                writer.Tick();
            }
            Assert.Empty(RgbSyncFrames(tx));

            // Painted at last: the flash goes out, well past its duration since the request, and still shows afterwards.
            FillAll(fresh, 159, 0, 113);
            now += 500 * TimeSpan.TicksPerMillisecond;
            writer.Tick();
            var flash = RgbSyncFrames(tx);
            Assert.NotEmpty(flash);
            Assert.False(SameFrames(baseline, flash));

            now += 600 * TimeSpan.TicksPerMillisecond;
            tx.SentFrames.Clear();
            writer.Tick();
            var during = RgbSyncFrames(tx);
            Assert.NotEmpty(during);
            Assert.False(SameFrames(baseline, during));

            now += 1_000 * TimeSpan.TicksPerMillisecond;
            tx.SentFrames.Clear();
            writer.Tick();
            Assert.True(SameFrames(baseline, RgbSyncFrames(tx)));
        }
        finally
        {
            engine.Stop();
        }
    }

    [Fact]
    public void IdentifyChain_is_false_where_the_writer_would_not_render_the_flash()
    {
        var (hub, _, _, provider, engine, writer, _) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        Assert.True(writer.IdentifyChain(mac, 1_000));
        Assert.False(writer.IdentifyChain("AABBCCDDEEFF", 1_000));

        engine.UpdateDevices(Array.Empty<DeviceFrame>());
        Assert.False(writer.IdentifyChain(mac, 1_000));
    }

    [Fact]
    public void IdentifyChain_is_false_when_lighting_is_off_or_every_zone_is_uncontrolled()
    {
        var (hub, _, _, provider, engine, _, frames) = CreateBoundSetup();
        var mac = Convert.ToHexString(FanMac);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Features.Lighting = false);
        var off = new Slv3LightingFrameWriter(engine, hub, store, new Np50IdentifyTracker(), provider, null, new FeatureGates(store));
        Assert.False(off.IdentifyChain(mac, 1_000));

        var on = new Slv3LightingFrameWriter(engine, hub, store, new Np50IdentifyTracker(), provider);
        var zones = ZoneResolution.Resolve(Assert.Single(provider.BuildStructures()), store.Load());
        store.Update(s => s.Devices.UncontrolledLightingDevices = zones.Select(z => z.Id).ToList());
        Assert.False(on.IdentifyChain(mac, 1_000));
    }

    [Fact]
    public void Identify_route_flashes_a_driven_chain_without_RF_Select()
    {
        var (hub, _, tx, _, _, writer, _) = CreateBoundSetup();
        tx.SentFrames.Clear();

        Assert.True(Nexus.Service.Routes.Slv3Routes.Identify(Convert.ToHexString(FanMac), hub, writer));
        Assert.Empty(SelectFrames(tx));
    }

    [Fact]
    public void Identify_route_keeps_RF_Select_for_a_heard_chain_the_writer_does_not_drive()
    {
        var (hub, net, tx, _, _, writer, _) = CreateBoundSetup();
        var other = Convert.FromHexString("A1A2A3A4A5A6");
        net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = other, RxType = 2, FanCount = 1 });
        Assert.True(hub.DriveTick());
        tx.SentFrames.Clear();

        Assert.True(Nexus.Service.Routes.Slv3Routes.Identify(Convert.ToHexString(other), hub, writer));
        Assert.NotEmpty(SelectFrames(tx));
    }

    [Fact]
    public void A_failed_send_does_not_start_the_flash_clock()
    {
        var now = DateTime.UtcNow.Ticks;
        var (_, _, tx, _, _, writer, frames) = CreateBoundSetup(() => now);
        FillAll(frames, 10, 20, 30);
        writer.Tick();
        var baseline = RgbSyncFrames(tx);
        Assert.True(writer.IdentifyChain(Convert.ToHexString(FanMac), 1_000));

        tx.FailSends = true;
        for (var i = 0; i < 4; i++)
        {
            now += 500 * TimeSpan.TicksPerMillisecond;
            writer.Tick();
        }

        // Two seconds of failing pushes spent none of the 1 s flash: the first push that lands still carries it.
        tx.FailSends = false;
        tx.SentFrames.Clear();
        now += 500 * TimeSpan.TicksPerMillisecond;
        writer.Tick();
        var landed = RgbSyncFrames(tx);
        Assert.NotEmpty(landed);
        Assert.False(SameFrames(baseline, landed));
    }

    [Fact]
    public void A_flash_scheduled_while_a_push_is_in_flight_is_not_started_by_that_push()
    {
        var now = DateTime.UtcNow.Ticks;
        var (_, _, tx, _, _, writer, frames) = CreateBoundSetup(() => now);
        FillAll(frames, 10, 20, 30);
        writer.Tick();

        // The next push carries new colors and no flash; the flash is requested while that push is on the air.
        FillAll(frames, 20, 30, 40);
        now += 500 * TimeSpan.TicksPerMillisecond;
        tx.SentFrames.Clear();
        tx.OnSend = () =>
        {
            tx.OnSend = null;
            Assert.True(writer.IdentifyChain(Convert.ToHexString(FanMac), 1_000));
        };
        writer.Tick();
        var withoutFlash = RgbSyncFrames(tx);
        Assert.NotEmpty(withoutFlash);

        // The in-flight push is the plain 20,30,40 frame, not some other send and not a flash.
        var (_, _, refTx, _, _, refWriter, refFrames) = CreateBoundSetup(() => now);
        FillAll(refFrames, 20, 30, 40);
        refWriter.Tick();
        Assert.True(SameFrames(RgbSyncFrames(refTx), withoutFlash));

        // Well past the duration since that push, the flash has still not been shown, so it goes out now.
        now += 1_500 * TimeSpan.TicksPerMillisecond;
        tx.SentFrames.Clear();
        writer.Tick();
        var flash = RgbSyncFrames(tx);
        Assert.NotEmpty(flash);
        Assert.False(SameFrames(withoutFlash, flash));
    }
}
