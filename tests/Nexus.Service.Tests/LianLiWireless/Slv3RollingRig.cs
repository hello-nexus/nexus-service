using System.Text;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Effects;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.LianLiWireless;

/// <summary>
/// The real writer, hub and engine rolling windows to seven simulated chains on a virtual clock. The chain model echoes
/// a fully received upload and falls back to its stored effect once its window has been over for a while, as the logs show.
/// No wait is real: the uploads' waits and header gaps run on the virtual clock, one upload at a time.
/// </summary>
internal sealed class Slv3RollingRig : IDisposable
{
    internal const int TickMs = 33;
    private const int PollEveryTicks = 11;
    private const int DriveEveryTicks = 30;
    // Below the live clock, so the effect can tell a window frame from a live one.
    internal const long StartMs = 1_000_000_000;
    // Field logs show a revert after the window's playback plus about this long.
    private const int RevertTailMs = 1_000;

    internal readonly record struct Sent(long Ms, string Mac, bool Window, bool Lost, int Part, int Parts, string Index, int DataHash);

    // Window frames follow their own tick; live frames are constant, since the engine renders them on the real clock.
    private sealed class SweepEffect(bool large, bool strimer, int noise, int cableLit) : IClockOnlyEffect
    {
        public string Name => "sweep";
        public void RenderFrame(CanvasBuffer canvas, double tickMs)
        {
            var step = tickMs > 1e11 ? 0 : (int)((long)tickMs / 40);
            for (var y = 0; y < canvas.Height; y++)
            {
                for (var x = 0; x < canvas.Width; x++)
                {
                    if (strimer || (large && x * 7 % 32 < noise))
                    {
                        // The cable lies along one row: noise in y would be averaged away and the windows compress too well.
                        var (cx, cy) = strimer ? (x, 0) : (x, y);
                        var h = unchecked(((uint)(cx * 73856093) ^ (uint)(cy * 19349663) ^ (uint)(step * 83492791)) * 2654435761u);
                        h ^= h >> 15;
                        if (strimer && x * 1000 / canvas.Width >= cableLit) h = 0;
                        canvas.SetPixel(x, y, (byte)(h >> 3), (byte)(h >> 11), (byte)(h >> 19));
                        continue;
                    }
                    canvas.SetPixel(x, y, (byte)((x / 6 + step) % 251), (byte)((y / 6 + 2 * step) % 241), (byte)(step % 239));
                }
            }
        }
        public void Dispose() { }
    }

    private sealed class RecordingTx(Slv3RollingRig rig, Slv3TestHub.FakeTxTransport inner) : ISlv3Transport
    {
        private bool _rgb;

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
                if (_rgb) rig.Hash(frame.Slice(4));
                return true;
            }
            if (rig._strimer) Volatile.Write(ref rig._nowMs, rig.NowMs + 2 + rig._writes++ % 2);
            rig.Payloads.Add((rig.NowMs, rig.Hub.TxBudget.LastResendMs == rig.NowMs, frame[5] == Slv3Protocol.RfRgbSync));
            _rgb = frame[5] == Slv3Protocol.RfRgbSync && rig.IsKnown(frame);
            return _rgb ? rig.OnRgbPart(frame, inner) : inner.RfSend(frame);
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

    private sealed record Wait(long DueMs, Task? Signal, TaskCompletionSource Due);

    private long _nowMs = StartMs;
    private int _tick;
    private readonly List<Wait> _waits = new();
    private readonly List<Task> _uploads = new();
    private readonly Dictionary<string, bool> _lostByIndex = new();
    private readonly Dictionary<string, long> _revertDueMs = new();
    private readonly Dictionary<string, bool> _playsWindow = new();
    private readonly DevicePinTracker _pins = new();
    private readonly bool _strimer;
    private int _writes;
    private int _windowsLanded;
    private string _strimerIndex = "";
    private readonly List<(long AtMs, Slv3TestHub.SimulatedFan Fan, byte[] Index)> _echoes = new();
    // Measured from an upload's first burst to the poll that shows it; about one in twenty comes only after the next upload.
    private static readonly int[] StrimerEchoMs = { 1_100, 1_100, 1_450, 800, 1_100, 1_450, 900, 1_100, 1_550, 2_000 };
    // A lost upload drops the chain to its stored effect this long after it was sent.
    private const int StrimerLostRevertMs = 1_900;

    internal long NowMs => Volatile.Read(ref _nowMs);
    internal long ElapsedMs => NowMs - StartMs;
    internal Slv3TestHub.FakeSlv3Network Net { get; } = new();
    internal Slv3Hub Hub { get; }
    internal LightingEngine Engine { get; }
    internal Slv3LightingFrameWriter Writer { get; }
    internal List<Sent> Parts { get; } = new();
    /// <summary>Every RF payload written to the TX, of any kind, and whether it belongs to a resend.</summary>
    internal List<(long Ms, bool Resend, bool Lighting)> Payloads { get; } = new();
    /// <summary>Virtual times at which a chain fell back to its stored effect.</summary>
    internal List<(long Ms, string Mac)> Reverts { get; } = new();
    /// <summary>Decides once per upload whether the air loses it: chain, is a window, virtual ms.</summary>
    internal Func<string, bool, long, bool> Lose { get; set; } = (_, _, _) => false;
    /// <summary>Whether the receiver answers without a device list at a virtual time since the start.</summary>
    internal Func<long, bool> ListGap { get; set; } = _ => false;
    internal InMemoryConfigStore Store { get; } = new();

    /// <summary>With a <paramref name="preset"/> the last <paramref name="presets"/> chains play that stored effect and the others roll windows; <paramref name="large"/> makes those compress badly.
    /// <paramref name="strimer"/> replaces the chains by one 132 LED cable and one bound chain without fans, with the write
    /// time, echo delay and revert time a hardware run measured for them. <paramref name="noise"/> (of 32 columns) and
    /// <paramref name="cableLit"/> (thousandths of the cable) set how badly the windows compress.</summary>
    internal Slv3RollingRig(int chains = 7, string? preset = null, bool large = false, bool strimer = false, int presets = 1, int noise = 32, int cableLit = 1000)
    {
        _strimer = strimer;
        if (strimer)
        {
            Net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = Convert.FromHexString("112233445560"), MasterMac = Net.MasterMac, RxType = 2, DevType = 2, FanCount = 0 });
            Net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = Convert.FromHexString("112233445561"), MasterMac = Net.MasterMac, RxType = 1, FanCount = 0 });
        }
        for (var i = 0; !strimer && i < chains; i++)
        {
            Net.Fans.Add(new Slv3TestHub.SimulatedFan
            {
                Mac = Convert.FromHexString($"1122334455{0x60 + i:X2}"), MasterMac = Net.MasterMac, RxType = (byte)(i + 1), FanCount = 3, FansType = (byte)(preset is not null && i >= chains - presets ? 36 : 34),
            });
        }
        var tx = new RecordingTx(this, new Slv3TestHub.FakeTxTransport(Net));
        var rx = new Slv3TestHub.FakeRxTransport(Net);
        Hub = new Slv3Hub(new Slv3TestHub.FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx, () => NowMs) { ConfirmNewChains = false };
        Hub.TxBudget.Wait = WaitVirtual;
        Hub.HeaderGap = Advance;
        Hub.UtcTicks = () => DateTime.UnixEpoch.Ticks + NowMs * TimeSpan.TicksPerMillisecond;
        Assert.True(Hub.EnsureConnected());
        Assert.True(Hub.DriveTick());

        if (preset is not null)
        {
            foreach (var fan in Net.Fans.TakeLast(presets)) Store.Load().Devices.LianLiWireless.Chains[Convert.ToHexString(fan.Mac)] = new LianLiWirelessChainLighting { Mode = preset };
        }
        Store.Load().Features.Lighting = true;
        Store.Load().FeaturesOnboardingCompleted = true;
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(Hub, Store, identify);
        // Across the whole canvas, so neighbouring LEDs do not share a pixel and the windows compress as badly as measured.
        if (strimer) Store.Load().Lighting.DeviceLayouts[provider.BuildFrames(0).Single().Id] = new DeviceLayout { X = 0, Y = 0, W = 1280, H = 720 };
        var frames = provider.BuildFrames(0).ToArray();
        Engine = new LightingEngine
        {
            Pins = _pins, FrameIntervalMs = 5, PinLookTag = _ => "t", PinEffectFactory = (_, _) => new SweepEffect(large, strimer, noise, cableLit),
            StaticPinEffectFactory = _ => new FlatColorEffect(0, 0, 255),
        };
        Engine.UpdateDevices(frames);
        Engine.SetEffect(new FlatColorEffect(0, 255, 0));
        foreach (var f in frames) _pins.Set(f.Id, new DevicePin { Kind = DevicePinKinds.Animate, Effect = "sweep" });
        Writer = new Slv3LightingFrameWriter(Engine, Hub, Store, identify, provider, () => NowMs * TimeSpan.TicksPerMillisecond, new FeatureGates(Store)) { Started = Track, UtcNowMs = () => NowMs };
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
        if (_strimer && window) return OnStrimerWindow(fan, mac, index, lost);
        if (lost) return true;
        if (frame[22] == 0)
        {
            var playMs = ((frame[29] << 8) | frame[30]) * ((frame[36] << 8) | frame[37]) / 1.6;
            _revertDueMs[mac] = NowMs + (long)playMs + RevertTailMs;
        }
        _playsWindow[mac] = window;
        return inner.RfSend(frame);
    }

    private bool OnStrimerWindow(Slv3TestHub.SimulatedFan fan, string mac, string index, bool lost)
    {
        if (_strimerIndex == index) return true;
        _strimerIndex = index;
        if (lost)
        {
            _revertDueMs[mac] = NowMs + StrimerLostRevertMs;
            return true;
        }
        _echoes.Add((NowMs + StrimerEchoMs[_windowsLanded++ % StrimerEchoMs.Length], fan, Convert.FromHexString(index)));
        _revertDueMs[mac] = long.MaxValue;
        _playsWindow[mac] = true;
        return true;
    }

    // FNV over the data bytes, stable across processes and platforms.
    private void Hash(ReadOnlySpan<byte> bytes)
    {
        var last = Parts[^1];
        var h = unchecked((uint)last.DataHash);
        foreach (var b in bytes) h = unchecked((h ^ b) * 16777619u);
        Parts[^1] = last with { DataHash = unchecked((int)h) };
    }

    /// <summary>Runs an upload of the test's own, like the writer starts one.</summary>
    internal Task<T> Start<T>(Func<Task<T>> upload)
    {
        var task = Task.Run(upload);
        Track(task);
        return task;
    }

    private void Track(Task upload)
    {
        _uploads.Add(upload);
        Settle();
    }

    private async Task WaitVirtual(Task? signal, int ms)
    {
        var wait = new Wait(NowMs + ms, signal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_waits) _waits.Add(wait);
        await (signal is null ? wait.Due.Task : Task.WhenAny(signal, wait.Due.Task)).ConfigureAwait(false);
        lock (_waits) _waits.Remove(wait);
    }

    // Returns once every upload is done or parked on a wait nothing has ended yet.
    private void Settle()
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            lock (_waits)
            {
                _uploads.RemoveAll(t => t.IsCompleted);
                return _waits.Count(w => w.Signal is not { IsCompleted: true }) == _uploads.Count;
            }
        }, 10_000), "an upload never settled");
    }

    /// <summary>Moves the clock on and wakes each wait at its own due time.</summary>
    internal void Advance(int ms)
    {
        var target = NowMs + ms;
        while (true)
        {
            Settle();
            Wait? next;
            lock (_waits)
            {
                next = _waits.Where(w => w.DueMs <= target).MinBy(w => w.DueMs);
                if (next is not null) _waits.Remove(next);
            }
            if (next is null) break;
            Volatile.Write(ref _nowMs, Math.Max(NowMs, next.DueMs));
            next.Due.SetResult();
        }
        Volatile.Write(ref _nowMs, Math.Max(NowMs, target));
    }

    /// <summary>Runs the writer for <paramref name="ms"/> of virtual time.</summary>
    internal void Run(int ms)
    {
        var end = NowMs + ms;
        while (NowMs < end)
        {
            Advance(TickMs - (int)(ElapsedMs % TickMs));
            _tick++;
            Net.RxBusy = ListGap(ElapsedMs);
            foreach (var echo in _echoes.Where(e => e.AtMs <= NowMs).ToArray())
            {
                echo.Fan.EffectIndex = echo.Index;
                _echoes.Remove(echo);
            }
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
            if (Writer._windowPending is { } pending) Assert.True(Engine.Blackout || pending.Done.Wait(10_000), "a look-ahead render never finished");
        }
        Settle();
    }

    /// <summary>One line per upload: virtual ms, chain, kind, payloads sent, payloads per pass, content hash without the effect index.</summary>
    internal string Describe()
    {
        var sb = new StringBuilder();
        foreach (var upload in Parts.GroupBy(p => (p.Mac, p.Index, p.Window)))
        {
            var hash = 2166136261u;
            foreach (var p in upload) hash = unchecked((hash ^ (uint)p.DataHash ^ (uint)p.Part ^ (uint)(p.Ms - upload.First().Ms)) * 16777619u);
            var first = upload.First();
            sb.Append(first.Ms - StartMs).Append(' ').Append(first.Mac[^2..]).Append(first.Window ? " window " : " live ")
                .Append(upload.Count()).Append('/').Append(first.Parts).Append(' ').Append(hash.ToString("X8")).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>FNV over the time of every payload and the <see cref="Describe"/> lines.</summary>
    internal string TrafficHash()
    {
        var h = 2166136261u;
        foreach (var p in Payloads) h = unchecked((h ^ (uint)(p.Ms - StartMs)) * 16777619u);
        foreach (var c in Describe()) h = unchecked((h ^ c) * 16777619u);
        return h.ToString("X8");
    }

    /// <summary>Most RF payloads written within a sliding second of virtual time, over all of them or only those a resend falls in.</summary>
    internal int PeakPerSecond(bool aroundResends = false) => Peak(Payloads, aroundResends);

    /// <summary>The same without control frames, which the limit does not hold back.</summary>
    internal int LightingPeakPerSecond() => Peak(Payloads.FindAll(p => p.Lighting), aroundResends: false);

    private static int Peak(List<(long Ms, bool Resend, bool Lighting)> payloads, bool aroundResends)
    {
        var peak = 0;
        var resends = 0;
        for (int lo = 0, hi = 0; hi < payloads.Count; hi++)
        {
            if (payloads[hi].Resend) resends++;
            for (; payloads[hi].Ms - payloads[lo].Ms > Slv3TxBudget.WindowMs; lo++)
            {
                if (payloads[lo].Resend) resends--;
            }
            if (!aroundResends || resends > 0) peak = Math.Max(peak, hi - lo + 1);
        }
        return peak;
    }

    public void Dispose()
    {
        Engine.Stop();
        Engine.Dispose();
    }
}
