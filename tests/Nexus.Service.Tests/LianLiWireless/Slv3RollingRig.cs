using System.Collections.Concurrent;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Effects;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.LianLiWireless;

/// <summary>
/// The real writer, hub and engine rolling windows to seven simulated chains on a virtual clock. The chain model echoes
/// a fully received upload and falls back to its stored effect once its window has been over for a while, as the logs show.
/// </summary>
internal sealed class Slv3RollingRig : IDisposable
{
    internal const int TickMs = 33;
    private const int PollEveryTicks = 11;
    private const int DriveEveryTicks = 30;
    // Below the live clock, so the effect can tell a window frame from a live one.
    internal const long StartMs = 1_000_000_000;
    // Field logs show a revert 6.4 to 8.2 s after the last echo of a 6 s window: its playback plus about a second.
    private const int RevertTailMs = 1_000;

    internal readonly record struct Sent(long Ms, string Mac, bool Window, bool Lost, int Part, int Parts, string Index, int DataHash);

    // Window frames follow their own tick; live frames are constant, since the engine renders them on the real clock.
    private sealed class SweepEffect : IClockOnlyEffect
    {
        public string Name => "sweep";
        public void RenderFrame(CanvasBuffer canvas, double tickMs)
        {
            var step = tickMs > 1e11 ? 0 : (int)((long)tickMs / 40);
            for (var y = 0; y < canvas.Height; y++)
            {
                for (var x = 0; x < canvas.Width; x++)
                {
                    canvas.SetPixel(x, y, (byte)((x / 6 + step) % 251), (byte)((y / 6 + 2 * step) % 241), (byte)(step % 239));
                }
            }
        }
        public void Dispose() { }
    }

    private sealed class RecordingTx(Slv3RollingRig rig, Slv3TestHub.FakeTxTransport inner) : ISlv3Transport
    {
        public bool IsOpen => true;
        public Slv3DongleRole Role => Slv3DongleRole.Tx;
        public string PortName => inner.PortName;

        public bool RfSend(ReadOnlySpan<byte> frame)
        {
            if (frame[0] != Slv3Protocol.UsbSendRf || frame[4] != Slv3Protocol.RfFrameType)
            {
                return inner.RfSend(frame);
            }
            // One RF payload is four USB frames; the first carries the header fields.
            if (frame[1] != 0)
            {
                rig.NoteData(frame);
                return true;
            }
            rig.Payloads.Enqueue(rig.NowMs);
            return frame[5] != Slv3Protocol.RfRgbSync || !rig.IsKnown(frame) ? inner.RfSend(frame) : rig.OnRgbPart(frame, inner);
        }

        public byte[] RfRead(int expectedLen)
        {
            var reply = inner.RfRead(expectedLen);
            var rf = (uint)((rig.NowMs - StartMs) * 1.6) + 10_000;
            reply[7] = (byte)(rf >> 24);
            reply[8] = (byte)(rf >> 16);
            reply[9] = (byte)(rf >> 8);
            reply[10] = (byte)rf;
            return reply;
        }

        public void Dispose() { }
    }

    private long _nowMs = StartMs;
    private int _tick;
    private readonly Dictionary<string, bool> _lostByIndex = new();
    private readonly Dictionary<string, long> _revertDueMs = new();
    private readonly Dictionary<string, bool> _playsWindow = new();
    private readonly DevicePinTracker _pins = new();

    internal long NowMs => Volatile.Read(ref _nowMs);
    internal long ElapsedMs => NowMs - StartMs;
    internal Slv3TestHub.FakeSlv3Network Net { get; } = new();
    internal Slv3Hub Hub { get; }
    internal LightingEngine Engine { get; }
    internal Slv3LightingFrameWriter Writer { get; }
    internal List<Sent> Parts { get; } = new();
    /// <summary>Virtual time of every RF payload written to the TX, of any kind.</summary>
    internal ConcurrentQueue<long> Payloads { get; } = new();
    /// <summary>Virtual times at which a chain fell back to its stored effect.</summary>
    internal List<(long Ms, string Mac)> Reverts { get; } = new();
    /// <summary>Decides once per upload whether the air loses it: chain, is a window, virtual ms.</summary>
    internal Func<string, bool, long, bool> Lose { get; set; } = (_, _, _) => false;

    internal Slv3RollingRig(int chains = 7)
    {
        for (var i = 0; i < chains; i++)
        {
            Net.Fans.Add(new Slv3TestHub.SimulatedFan
            {
                Mac = Convert.FromHexString($"1122334455{0x60 + i:X2}"), MasterMac = Net.MasterMac, RxType = (byte)(i + 1), FanCount = 3, FansType = 34,
            });
        }
        var tx = new RecordingTx(this, new Slv3TestHub.FakeTxTransport(Net));
        var rx = new Slv3TestHub.FakeRxTransport(Net);
        Hub = new Slv3Hub(new Slv3TestHub.FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx, () => NowMs) { ConfirmNewChains = false };
        Hub.UtcTicks = () => DateTime.UnixEpoch.Ticks + NowMs * TimeSpan.TicksPerMillisecond;
        Assert.True(Hub.EnsureConnected());
        Assert.True(Hub.DriveTick());

        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(Hub, store, identify);
        var frames = provider.BuildFrames(0).ToArray();
        Engine = new LightingEngine
        {
            Pins = _pins, FrameIntervalMs = 5, PinLookTag = _ => "t", PinEffectFactory = (_, _) => new SweepEffect(),
            StaticPinEffectFactory = _ => new FlatColorEffect(0, 0, 255),
        };
        Engine.UpdateDevices(frames);
        Engine.SetEffect(new FlatColorEffect(0, 255, 0));
        foreach (var f in frames) _pins.Set(f.Id, new DevicePin { Kind = DevicePinKinds.Animate, Effect = "sweep" });
        Writer = new Slv3LightingFrameWriter(Engine, Hub, store, identify, provider, () => NowMs * TimeSpan.TicksPerMillisecond) { UtcNowMs = () => NowMs };
        var ids = frames.Select(f => f.Id).ToArray();
        Assert.True(SpinWait.SpinUntil(() => Engine.CanRenderAhead(ids), 10_000), "the engine never rendered ahead");
    }

    private bool IsKnown(ReadOnlySpan<byte> frame)
    {
        foreach (var fan in Net.Fans)
        {
            if (Slv3Protocol.MacEquals(fan.Mac, frame.Slice(6, 6))) return true;
        }
        return false;
    }

    private bool OnRgbPart(ReadOnlySpan<byte> frame, Slv3TestHub.FakeTxTransport inner)
    {
        var mac = Convert.ToHexString(frame.Slice(6, 6));
        var index = Convert.ToHexString(frame.Slice(18, 4));
        // The first three index bytes of a window are the chain's own slot, channel and ordinal; a live frame's is a time.
        var fan = Net.Fans.Find(f => Convert.ToHexString(f.Mac) == mac)!;
        var window = frame[18] == fan.RxType && frame[19] == fan.Channel;
        if (!_lostByIndex.TryGetValue(mac + index, out var lost))
        {
            _lostByIndex[mac + index] = lost = Lose(mac, window, NowMs);
        }
        Parts.Add(new Sent(NowMs, mac, window, lost, frame[22], frame[23], index, 0));
        Hash(frame.Slice(24));
        if (lost) return true;
        if (frame[22] == 0)
        {
            var playMs = ((frame[29] << 8) | frame[30]) * ((frame[36] << 8) | frame[37]) / 1.6;
            _revertDueMs[mac] = NowMs + (long)playMs + RevertTailMs;
        }
        _playsWindow[mac] = window;
        return inner.RfSend(frame);
    }

    // FNV over the data bytes, stable across processes and platforms.
    private void NoteData(ReadOnlySpan<byte> frame)
    {
        if (Parts.Count > 0) Hash(frame.Slice(4));
    }

    private void Hash(ReadOnlySpan<byte> bytes)
    {
        var last = Parts[^1];
        var h = unchecked((uint)last.DataHash);
        foreach (var b in bytes) h = unchecked((h ^ b) * 16777619u);
        Parts[^1] = last with { DataHash = unchecked((int)h) };
    }

    /// <summary>Runs the writer for <paramref name="ms"/> of virtual time, at most <paramref name="speed"/> times faster than real time (0 = as fast as uploads finish).</summary>
    internal async Task Run(int ms, double speed = 0)
    {
        var end = NowMs + ms;
        while (NowMs < end)
        {
            var began = Environment.TickCount64;
            Volatile.Write(ref _nowMs, _nowMs + TickMs);
            _tick++;
            foreach (var fan in Net.Fans)
            {
                var mac = Convert.ToHexString(fan.Mac);
                if (_playsWindow.GetValueOrDefault(mac) && NowMs > _revertDueMs[mac])
                {
                    fan.EffectIndex = new byte[4];
                    _playsWindow[mac] = false;
                    Reverts.Add((NowMs, mac));
                }
            }
            if (_tick % DriveEveryTicks == 0) Assert.True(Hub.DriveTick());
            else if (_tick % PollEveryTicks == 0) Assert.True(Hub.PollTick());
            Writer.Tick();
            if (Writer._windowPending is { } pending) Assert.True(pending.Done.Wait(10_000), "a look-ahead render never finished");
            if (speed > 0)
            {
                var spare = (int)(TickMs / speed) - (int)(Environment.TickCount64 - began);
                if (spare > 0) await Task.Delay(spare);
                continue;
            }
            foreach (var st in Writer._rolling.Values)
            {
                if (st.Upload is { } upload) await upload.WaitAsync(TimeSpan.FromSeconds(10));
                if (st.Resend is { } resend) await resend.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    /// <summary>Advances the clock by one tick of real time without running the writer.</summary>
    internal async Task Idle()
    {
        await Task.Delay(TickMs);
        Interlocked.Add(ref _nowMs, TickMs);
    }

    /// <summary>Most RF payloads written within any sliding second of virtual time.</summary>
    internal int PeakPerSecond()
    {
        var times = Payloads.ToArray();
        var peak = 0;
        for (int lo = 0, hi = 0; hi < times.Length; hi++)
        {
            while (times[hi] - times[lo] > Slv3TxBudget.WindowMs) lo++;
            peak = Math.Max(peak, hi - lo + 1);
        }
        return peak;
    }

    public void Dispose()
    {
        Engine.Stop();
        Engine.Dispose();
    }
}
