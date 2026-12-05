using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3RollingReportTests
{
    private static readonly byte[] FanMac = Convert.FromHexString("112233445566");
    private static readonly string Mac = Convert.ToHexString(FanMac);

    private sealed class Rig
    {
        public Slv3LightingFrameWriter Writer = null!;
        public Slv3LightingDeviceProvider Provider = null!;
        public LightingEngine Engine = null!;
        public DeviceStructure Structure = null!;
        public IReadOnlyList<ResolvedZone> Zones = null!;
        public long LiveNow;
        public double NowMs = 1_000_000;

        public Rig()
        {
            var (hub, net, _) = Slv3TestHub.CreateConnected();
            net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
            Assert.True(hub.DriveTick());
            var store = new InMemoryConfigStore();
            var identify = new Np50IdentifyTracker();
            Provider = new Slv3LightingDeviceProvider(hub, store, identify);
            Engine = new LightingEngine();
            Engine.UpdateDevices(Provider.BuildFrames(0).ToArray());
            Writer = new Slv3LightingFrameWriter(Engine, hub, store, identify, Provider);
            Structure = Assert.Single(Provider.BuildStructures());
            Zones = ZoneResolution.Resolve(Structure, store.Load());
            Engine.Live.Enabled = true;
            Engine.Live.Clock = () => LiveNow;
            for (var i = 0; i < 8; i++)
            {
                var utc = 1_000_000.0 + i * 250;
                Writer._clock.Add((utc, 5_000 + 1.6002 * utc));
            }
        }

        // The writer's own fit, so a frame boundary rounds the same way.
        public long Current
        {
            get
            {
                Assert.True(Slv3LightingFrameWriter.TryFitClock(Writer._clock, out var a, out var b));
                return (long)Math.Floor((a + b * NowMs) / Slv3LightingFrameWriter.WindowIntervalTicks);
            }
        }

        // A window whose frame k paints every LED with value[k].
        public DeviceFrame[][] Window(Func<int, byte> value)
        {
            var window = new DeviceFrame[Slv3LightingFrameWriter.WindowFrames][];
            for (var k = 0; k < window.Length; k++)
            {
                // BuildFrames hands back shared frames, so each window frame gets its own.
                window[k] = Provider.BuildFrames(0).Select(f => new DeviceFrame(f.Index, f.Id, f.LedCount)).ToArray();
                foreach (var f in window[k])
                {
                    f.Fill(value(k), 0, 0);
                    f.Publish();
                }
            }
            return window;
        }

        public void Compose(Slv3LightingFrameWriter.ChainRolling st, DeviceFrame[][] window)
        {
            Assert.True(Writer.ComposeWindow(st, Mac, Structure, Zones, window, new List<string>(), new List<string>(),
                new Dictionary<string, LightingDevicePreference>(), new MasterLevel(1f, false), 0, out _, out _));
        }

        public void Land(Slv3LightingFrameWriter.ChainRolling st, bool ok)
        {
            st.UploadStretch = 1;
            st.UploadFrames = Slv3LightingFrameWriter.WindowFrames;
            st.UploadFirstFrame = 0;
            st.UploadDivisor = 1;
            st.UploadResult = ok ? Slv3Hub.WindowUploadResult.Sent : Slv3Hub.WindowUploadResult.Failed;
            st.Upload = Task.FromResult(ok);
            Writer.CollectUpload(Mac, st);
            st.WindowFirstFrame = Current;
        }

        public byte? Shown(string id)
        {
            var buf = new byte[3];
            return Engine.Live.CopyFresh(id, buf) < 0 ? null : buf[0];
        }
    }

    [Fact]
    public void A_playing_window_reports_the_frame_for_the_tick_and_stays_fresh_past_FreshMs()
    {
        var rig = new Rig();
        var st = new Slv3LightingFrameWriter.ChainRolling();
        rig.Compose(st, rig.Window(k => (byte)(k + 1)));
        rig.Land(st, true);
        var id = rig.Zones[0].Id;

        for (var i = 0; i < 6; i++)
        {
            rig.LiveNow += LiveLedSink.FreshMs - 100;
            rig.NowMs += 400;
            rig.Writer.ReportRolling(st, rig.Zones, rig.NowMs);
            Assert.Equal((byte)(rig.Current % Slv3LightingFrameWriter.WindowFrames + 1), rig.Shown(id));
        }
    }

    [Theory]
    [InlineData(30, 1)]
    [InlineData(30, 2)]
    [InlineData(30, 3)]
    [InlineData(60, 1)]
    [InlineData(60, 2)]
    [InlineData(60, 3)]
    [InlineData(60, 4)]
    public void The_reported_frame_is_the_one_the_reduced_loop_plays(int frames, int divisor)
    {
        const long First = 1001;
        var full = new byte[frames * 3];
        for (var j = 0; j < frames; j++)
        {
            Array.Fill(full, (byte)j, Slv3LightingFrameWriter.WindowSlot(First + j, frames) * 3, 3);
        }
        var reduced = Slv3LightingFrameWriter.ReduceWindow(full, 1, First, divisor, frames);
        var loop = new Slv3RollingLoop { Frames = frames, First = First, Divisor = divisor };

        // The loop start is rounded up to a group boundary, and playback wraps past the window end.
        for (var current = (First + divisor - 1) / divisor * divisor; current < First + frames * 3; current++)
        {
            var onAir = reduced[(int)(current / divisor % (frames / divisor)) * 3];
            Assert.Equal(onAir, (byte)loop.FrameFor(current));
        }
    }

    [Fact]
    public void A_new_window_swaps_the_reported_bytes_when_its_upload_lands()
    {
        var rig = new Rig();
        var st = new Slv3LightingFrameWriter.ChainRolling();
        var id = rig.Zones[0].Id;
        rig.Compose(st, rig.Window(_ => 11));
        rig.Land(st, true);
        rig.Writer.ReportRolling(st, rig.Zones, rig.NowMs);
        Assert.Equal((byte)11, rig.Shown(id));

        rig.Compose(st, rig.Window(_ => 22));
        rig.Writer.ReportRolling(st, rig.Zones, rig.NowMs);
        Assert.Equal((byte)11, rig.Shown(id));

        rig.Land(st, true);
        rig.Writer.ReportRolling(st, rig.Zones, rig.NowMs);
        Assert.Equal((byte)22, rig.Shown(id));
    }

    [Fact]
    public void Only_the_playing_and_pending_windows_are_held_and_buffers_are_reused()
    {
        var rig = new Rig();
        var st = new Slv3LightingFrameWriter.ChainRolling();
        rig.Compose(st, rig.Window(_ => 1));
        rig.Land(st, true);
        var first = st.Loop;
        rig.Compose(st, rig.Window(_ => 2));
        var second = st.UploadLoop;
        rig.Land(st, true);
        rig.Compose(st, rig.Window(_ => 3));

        Assert.Same(second, st.Loop);
        Assert.Same(first, st.UploadLoop);
        Assert.Null(st.SpareLoop);
    }

    [Fact]
    public void A_failed_upload_frees_the_loops_and_stops_reporting()
    {
        var rig = new Rig();
        var st = new Slv3LightingFrameWriter.ChainRolling();
        var id = rig.Zones[0].Id;
        rig.Compose(st, rig.Window(_ => 5));
        rig.Land(st, true);
        rig.Compose(st, rig.Window(_ => 6));
        rig.Land(st, false);

        Assert.Null(st.Loop);
        Assert.Null(st.UploadLoop);
        Assert.NotNull(st.SpareLoop);
        rig.LiveNow += 10_000;
        rig.Writer.ReportRolling(st, rig.Zones, rig.NowMs);
        Assert.Null(rig.Shown(id));
    }

    [Fact]
    public void An_upload_in_flight_keeps_the_last_reported_colors_fresh()
    {
        var rig = new Rig();
        var id = rig.Zones[0].Id;
        rig.Engine.Live.ReportSolid(id, 9, 8, 7, 4);
        var pending = new TaskCompletionSource<bool>();
        rig.Writer._rolling[Mac] = new Slv3LightingFrameWriter.ChainRolling { Upload = pending.Task };

        for (var i = 0; i < 4; i++)
        {
            rig.LiveNow += LiveLedSink.FreshMs - 100;
            rig.Writer.Tick();
            Assert.Equal((byte)9, rig.Shown(id));
        }
        pending.SetResult(true);
    }

    [Fact]
    public void Two_zones_with_a_device_pref_report_the_bytes_the_live_path_computes()
    {
        var zones = new List<ResolvedZone>
        {
            new() { Id = "z1", Slices = new[] { new ZoneSlice { Segment = 0, Start = 0, Count = 3 } } },
            new() { Id = "z2", Slices = new[] { new ZoneSlice { Segment = 0, Start = 3, Count = 4 } } },
        };
        var prefs = new Dictionary<string, LightingDevicePreference>
        {
            ["z2"] = new LightingDevicePreference { Brightness = 40, AdjustRed = 0.5f },
        };
        // z2's engine frame is shorter than its slices.
        var frames = new[] { new DeviceFrame(0, "z1", 3), new DeviceFrame(1, "z2", 3) };
        frames[0].Fill(200, 100, 50);
        frames[1].Fill(90, 180, 255);
        foreach (var f in frames) f.Publish();
        var master = new MasterLevel(0.8f, false);

        var loop = new Slv3RollingLoop { Divisor = 1 };
        loop.Begin(zones, frames, 1);
        loop.FillFrame(0, frames, new List<string>(), new List<string>(), prefs, master);
        loop.First = 0;
        var sink = new LiveLedSink { Enabled = true };
        loop.Report(sink, 0);

        var live = new LiveLedSink { Enabled = true };
        for (var i = 0; i < 2; i++)
        {
            var leds = zones[i].Slices[0].Count;
            var mul = SegmentFrameComposer.ComputeBrightnessMul(zones[i].Id, new List<string>(), new List<string>(), prefs, master, out var adjust);
            live.Report(zones[i].Id, frames[i].LedBytes, leds, mul, adjust, LiveScale.Banded);
            var expected = new byte[leds * 3];
            var got = new byte[leds * 3];
            var expectedPlain = new byte[leds * 3];
            var gotPlain = new byte[leds * 3];
            var n = live.CopyFresh(zones[i].Id, expected, expectedPlain);
            Assert.Equal(sink.CopyFresh(zones[i].Id, got, gotPlain), n);
            Assert.Equal(expected, got);
            Assert.Equal(expectedPlain, gotPlain);
        }
    }
}
