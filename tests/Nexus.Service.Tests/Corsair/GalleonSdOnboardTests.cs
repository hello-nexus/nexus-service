using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.Corsair.Galleon;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Corsair;

/// <summary>
/// Onboard saved-colors writer against a simulated board that keeps an object store and answers in the
/// layout the hardware probe captured (w3 command echo, w4 status, data from w5). Verifies the wire
/// order, that foreign objects are untouched, undo, debounce, abort handling and id verification.
/// No hardware: the simulator is the layer under test's only peer.
/// </summary>
public class GalleonSdOnboardTests
{
    private const ushort Registry = 0x000F;
    private const ushort Profile = 0x6D60;
    private const ushort FnLayer = 0x6D61;
    private const ushort ListRes = 0x6D62;

    private static readonly byte[] ProfileBytes = BuildProfile(0x6AF538B0);
    private static readonly ushort[] UserLayers = { 0x6D67, 0x6D66, 0x6D65, 0x6D64 };

    private static byte[] BuildProfile(uint ts)
    {
        var name = System.Text.Encoding.ASCII.GetBytes("GALLEON 100 SD Default Profile");
        var b = new List<byte> { 0x1E, 0xF1, (byte)ts, (byte)(ts >> 8), (byte)(ts >> 16), (byte)(ts >> 24) };
        ushort[] slots = { 0, FnLayer, 0, ListRes, 0x6D63, 0, 0, 0, 0, 0, 0, 0 };
        foreach (var s in slots)
        {
            b.Add((byte)s);
            b.Add((byte)(s >> 8));
        }
        b.Add((byte)name.Length);
        b.Add(0);
        b.AddRange(name);
        b.Add(0);
        return b.ToArray();
    }

    private sealed class Board : IHidDevice
    {
        public Dictionary<ushort, byte[]> Store { get; } = new();
        public List<byte[]> Writes { get; } = new();
        public List<ushort> Written { get; } = new();
        public int ActiveIndex { get; set; }
        public int StrayCloses { get; private set; }
        public List<string> Modes { get; } = new();
        public Func<ushort, int, bool>? RefuseOpen { get; set; }
        public Func<ushort, int, bool>? SilentOpen { get; set; }
        public Func<byte, bool>? ErrorStatusOn { get; set; }
        public bool CorruptWrites { get; set; }
        public Action? OnFirstWrite { get; set; }
        public HashSet<byte> BusyHandles { get; } = new();
        public bool GarbleCreateReply { get; set; }
        /// <summary>The next start of the direct resource on handle 0 answers one stale, unparsed reply and nothing else (a late reply to the earlier mode set).</summary>
        public bool StaleOnHandle0Start { get; set; }
        public bool DropContinuation { get; set; }
        /// <summary>The transport refuses every continuation packet.</summary>
        public bool RefuseContinuationWrite { get; set; }
        /// <summary>Close of a handle that has a write pending answers an error status (the write still commits).</summary>
        public bool FailWriteClose { get; set; }
        /// <summary>A handle turns busy once the total number of opens passes the count.</summary>
        public Dictionary<byte, int> BusyAfter { get; } = new();
        public int TotalOpens { get; private set; }
        /// <summary>The board goes quiet this long (virtual ms) after a hardware-mode set; replies queue up in order and arrive once it passes.</summary>
        public int QuietAfterHardwareMs { get; set; }
        /// <summary>Same, after the close that commits a write on handle 2 (the layer list).</summary>
        public int QuietAfterListCommitMs { get; set; }
        /// <summary>Quiet (virtual ms) after the nth create since the board was made; the create's reply queues behind it.</summary>
        public Func<int, int>? QuietAfterCreate { get; set; }
        public int Creates { get; private set; }
        /// <summary>The next close of a handle that committed a write answers an error status, once.</summary>
        public byte? FailNextCommitCloseOnHandle { get; set; }
        /// <summary>Active-profile replies served first, then the real index.</summary>
        public Queue<int> ActiveIndexSequence { get; } = new();
        public int PendingReplies => _replies.Count;
        private int _quietMs;
        public void Elapse(int ms) => _quietMs = Math.Max(0, _quietMs - ms);
        public void InjectReply(byte[] reply) => _replies.Enqueue(reply);
        public Action? OnAnyWrite { get; set; }
        /// <summary>Opens of these resources answer status 06 (handle error) and open nothing.</summary>
        public HashSet<ushort> HandleErrorOnOpen { get; } = new();
        public int HandleErrors { get; private set; }
        /// <summary>A close that commits a write is answered by a late 07 continuation reply first, then the close reply.</summary>
        public bool LateContinuationOnCommitClose { get; set; }
        public const byte NotFound = 1;
        public const byte Busy = 3;
        /// <summary>0B on an id that already exists; must never happen.</summary>
        public int CreatedExisting { get; private set; }
        /// <summary>0C on a resource some layer list still references; must never happen.</summary>
        public int DeletedWhileReferenced { get; private set; }

        public bool Referenced(ushort res)
        {
            foreach (var v in Store.Values)
            {
                if (GalleonSdOnboardCodec.TryParseLayerList(v, out var refs) && refs.Contains(res)) return true;
            }
            return false;
        }

        /// <summary>A second profile (6D80, list 6D82 holding layer 6D83) after the first in the registry.</summary>
        public void AddSecondProfile()
        {
            Store[Registry] = new byte[] { 0x13, 0x00, 0x02, 0x00, 0x60, 0x6D, 0x80, 0x6D };
            var p = BuildProfile(0x6AF538C0);
            p[6 + 2] = 0x81; p[6 + 3] = 0x6D; p[6 + 6] = 0x82; p[6 + 7] = 0x6D; p[6 + 8] = 0; p[6 + 9] = 0;
            Store[0x6D80] = p;
            Store[0x6D81] = new byte[] { 1, 1 };
            Store[0x6D82] = GalleonSdOnboardCodec.BuildLayerList(new ushort[] { 0x6D83 });
            Store[0x6D83] = new byte[] { 0x65, 0x00, 0x00, 0x09 };
        }

        private readonly Dictionary<ushort, int> _opens = new();
        private readonly Dictionary<byte, ushort> _open = new();
        private readonly Dictionary<byte, int> _readPos = new();
        private readonly Dictionary<byte, List<byte>> _pending = new();
        private readonly Dictionary<byte, int> _expect = new();
        private readonly Queue<byte[]> _replies = new();
        private bool _wrote;
        private bool _closedWithWrite;

        public int VendorId => GalleonSdProtocol.VendorId;
        public int ProductId => GalleonSdProtocol.ProductId;
        public string Path => "galleon";
        public string? Serial => "SN1";
        public int UsagePage => GalleonSdProtocol.VendorUsagePage;
        public int Usage => 1;

        public Board()
        {
            Store[Registry] = new byte[] { 0x13, 0x00, 0x01, 0x00, 0x60, 0x6D };
            Store[Profile] = ProfileBytes;
            Store[FnLayer] = new byte[] { 0x3D, 0xD4, 0x0D, 0x00, 0x49, 0x00, 0xFF, 0xFF, 0xFF, 0x00 };
            Store[ListRes] = GalleonSdOnboardCodec.BuildLayerList(UserLayers);
            Store[0x6D63] = new byte[] { 0x01, 0x02, 0x03 };
            Store[GalleonSdProtocol.DirectResource] = Array.Empty<byte>();
            foreach (var l in UserLayers) Store[l] = new byte[] { 0x65, 0x00, 0x00, 0x04, 0x04, 0x00, 0x00, 0x7D, (byte)l, 0x05, 0x06 };
        }

        private static byte[] Reply(byte cmd, byte status = 0, byte[]? data = null)
        {
            var r = new byte[GalleonSdProtocol.WireLength];
            r[3] = cmd;
            r[4] = status;
            data?.CopyTo(r, 5);
            return r;
        }

        public bool Write(ReadOnlySpan<byte> report)
        {
            var w = report[1..].ToArray();
            Writes.Add(w);
            OnAnyWrite?.Invoke();
            var cmd = w[3];
            if (cmd == GalleonSdProtocol.CmdBlockFirst && !_wrote)
            {
                _wrote = true;
                OnFirstWrite?.Invoke();
            }
            if (cmd == GalleonSdProtocol.CmdStartTx && HandleErrorOnOpen.Contains((ushort)(w[5] | (w[6] << 8))))
            {
                HandleErrors++;
                _replies.Enqueue(Reply(cmd, GalleonSdProtocol.StatusHandleError));
                return true;
            }
            if (cmd == GalleonSdProtocol.CmdBlockNext && RefuseContinuationWrite) return false;
            var forced = ErrorStatusOn?.Invoke(cmd) == true;
            switch (cmd)
            {
                case GalleonSdProtocol.CmdSet:
                    if (w[4] == GalleonSdProtocol.PropMode) Modes.Add(w[6] == 2 ? "02" : "01");
                    if (w[4] == GalleonSdProtocol.PropMode && w[6] == 1 && QuietAfterHardwareMs > 0) _quietMs = QuietAfterHardwareMs;
                    _replies.Enqueue(Reply(cmd, (byte)(forced ? 1 : 0)));
                    break;
                case GalleonSdProtocol.CmdGet:
                    var served = w[4] == GalleonSdProtocol.PropActiveProfile && ActiveIndexSequence.Count > 0 ? ActiveIndexSequence.Dequeue() : ActiveIndex;
                    _replies.Enqueue(Reply(cmd, 0, new[] { (byte)(w[4] == GalleonSdProtocol.PropActiveProfile ? served : 0) }));
                    break;
                case GalleonSdProtocol.CmdStartTx:
                {
                    var res = (ushort)(w[5] | (w[6] << 8));
                    _opens[res] = _opens.GetValueOrDefault(res) + 1;
                    TotalOpens++;
                    var n = _opens[res];
                    if (StaleOnHandle0Start && w[4] == 0 && res == GalleonSdProtocol.DirectResource)
                    {
                        StaleOnHandle0Start = false;
                        _replies.Enqueue(Reply(GalleonSdProtocol.CmdSet));
                        break;
                    }
                    if (SilentOpen?.Invoke(res, n) == true) break;
                    if (BusyHandles.Contains(w[4]) || _open.ContainsKey(w[4]) || (BusyAfter.TryGetValue(w[4], out var after) && TotalOpens > after))
                    {
                        _replies.Enqueue(Reply(cmd, Busy));
                        break;
                    }
                    if (forced || RefuseOpen?.Invoke(res, n) == true || !Store.ContainsKey(res))
                    {
                        _replies.Enqueue(Reply(cmd, NotFound));
                        break;
                    }
                    _open[w[4]] = res;
                    _readPos[w[4]] = 0;
                    _replies.Enqueue(Reply(cmd));
                    break;
                }
                case GalleonSdProtocol.CmdSize:
                {
                    var len = Store[_open[w[4]]].Length;
                    _replies.Enqueue(Reply(cmd, 0, new[] { (byte)(len >> 16), (byte)(len >> 8), (byte)len }));
                    break;
                }
                case GalleonSdProtocol.CmdRead:
                {
                    var data = Store[_open[w[4]]];
                    var pos = _readPos[w[4]];
                    if (pos >= data.Length)
                    {
                        _replies.Enqueue(Reply(cmd, 2));
                        break;
                    }
                    var take = Math.Min(123, data.Length - pos);
                    _readPos[w[4]] = pos + take;
                    _replies.Enqueue(Reply(cmd, 0, data.AsSpan(pos, take).ToArray()));
                    break;
                }
                case GalleonSdProtocol.CmdBlockFirst:
                {
                    var len = w[5] | (w[6] << 8);
                    var first = Math.Min(len, 119);
                    _pending[w[4]] = new List<byte>(w.AsSpan(9, first).ToArray());
                    _expect[w[4]] = len;
                    _replies.Enqueue(Reply(cmd, (byte)(forced ? 1 : 0)));
                    break;
                }
                case GalleonSdProtocol.CmdBlockNext:
                {
                    if (DropContinuation)
                    {
                        _replies.Enqueue(Reply(cmd));
                        break;
                    }
                    var buf = _pending[w[4]];
                    var take = Math.Min(123, _expect[w[4]] - buf.Count);
                    buf.AddRange(w.AsSpan(5, take).ToArray());
                    _replies.Enqueue(Reply(cmd));
                    break;
                }
                case GalleonSdProtocol.CmdStopTx:
                {
                    var h = w[5];
                    if (!_open.TryGetValue(h, out var res))
                    {
                        StrayCloses++;
                        _replies.Enqueue(Reply(cmd, 1));
                        break;
                    }
                    if (_pending.TryGetValue(h, out var buf))
                    {
                        if (LateContinuationOnCommitClose) _replies.Enqueue(Reply(GalleonSdProtocol.CmdBlockNext));
                        var data = buf.ToArray();
                        if (CorruptWrites && data.Length > 0) data[^1] ^= 0xFF;
                        Store[res] = data;
                        Written.Add(res);
                        _pending.Remove(h);
                        _closedWithWrite = true;
                    }
                    _open.Remove(h);
                    var failOnce = _closedWithWrite && FailNextCommitCloseOnHandle == h;
                    if (failOnce) FailNextCommitCloseOnHandle = null;
                    if (_closedWithWrite && h == 2 && QuietAfterListCommitMs > 0) _quietMs = QuietAfterListCommitMs;
                    _replies.Enqueue(Reply(cmd, (byte)(failOnce || (_closedWithWrite && FailWriteClose) ? 1 : 0)));
                    _closedWithWrite = false;
                    break;
                }
                case GalleonSdProtocol.CmdCreate:
                {
                    var res = (ushort)(w[4] | (w[5] << 8));
                    if (Store.ContainsKey(res)) CreatedExisting++;
                    if (!forced) Store[res] = Array.Empty<byte>();
                    _replies.Enqueue(GarbleCreateReply ? Reply(0x7F) : Reply(cmd, (byte)(forced ? 1 : 0)));
                    Creates++;
                    if (QuietAfterCreate?.Invoke(Creates) is > 0 and var quiet) _quietMs = quiet;
                    break;
                }
                case GalleonSdProtocol.CmdDelete:
                {
                    var res = (ushort)(w[4] | (w[5] << 8));
                    if (Referenced(res)) DeletedWhileReferenced++;
                    if (!forced) Store.Remove(res);
                    _replies.Enqueue(Reply(cmd, (byte)(forced ? 1 : 0)));
                    break;
                }
                default:
                    _replies.Enqueue(Reply(cmd));
                    break;
            }
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (_quietMs > 0)
            {
                if (timeoutMs < _quietMs)
                {
                    _quietMs -= timeoutMs;
                    return 0;
                }
                _quietMs = 0;
            }
            if (!_replies.TryDequeue(out var r)) return 0;
            r.CopyTo(buffer);
            return r.Length;
        }

        public bool SetFeature(ReadOnlySpan<byte> report) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => true;
        public void Dispose() { }

        public string[] Tokens()
        {
            var t = new List<string>();
            foreach (var w in Writes)
            {
                switch (w[3])
                {
                    case GalleonSdProtocol.CmdSet: t.Add(w[4] == GalleonSdProtocol.PropMode ? $"SET:{w[6]:X2}" : $"SETP:{w[4]:X2}"); break;
                    case GalleonSdProtocol.CmdGet: t.Add($"GET:{w[4]:X2}"); break;
                    case GalleonSdProtocol.CmdStartTx: t.Add($"OPEN:h{w[4]}:{(w[5] | (w[6] << 8)):X4}"); break;
                    case GalleonSdProtocol.CmdSize: t.Add("SIZE"); break;
                    case GalleonSdProtocol.CmdRead: t.Add("READ"); break;
                    case GalleonSdProtocol.CmdStopTx: t.Add($"CLOSE:h{w[5]}"); break;
                    case GalleonSdProtocol.CmdBlockFirst: t.Add($"WRITE:h{w[4]}"); break;
                    case GalleonSdProtocol.CmdBlockNext: t.Add("CONT"); break;
                    case GalleonSdProtocol.CmdCreate: t.Add($"CREATE:{(w[4] | (w[5] << 8)):X4}"); break;
                    case GalleonSdProtocol.CmdDelete: t.Add($"DELETE:{(w[4] | (w[5] << 8)):X4}"); break;
                    default: t.Add($"?{w[3]:X2}"); break;
                }
            }
            return t.ToArray();
        }
    }

    private sealed class OneHid : IHidEnumerator
    {
        private readonly Board _board;
        public OneHid(Board board) => _board = board;
        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => FindAll();
        public IReadOnlyList<HidDeviceInfo> FindAll() => new[]
        {
            new HidDeviceInfo { VendorId = 0x1B1C, ProductId = 0x2B0C, Path = "galleon", Serial = "SN1", UsagePage = 0xFF42, OutputReportByteLength = 129, InputReportByteLength = 129 },
        };
        public IHidDevice? Open(string path, bool forInput = false) => _board;
    }

    private sealed class Rig
    {
        public Board Board { get; } = new();
        public InMemoryConfigStore Store { get; } = new();
        public GalleonSdHub Hub { get; }
        public long Clock { get; set; } = 1_000_000_000;

        /// <summary>Seconds the clock advances on every wire write, so the transaction budget is exercised.</summary>
        public double StepPerWrite { set { Board.OnAnyWrite = () => Clock += (long)(value * Stopwatch.Frequency); } }
        private int _seconds = 1_900_000_000;

        public Rig(bool verify = false)
        {
            Hub = new GalleonSdHub(new OneHid(Board), () => Clock, matchOnLinux: true, store: Store)
            {
                VerifyOnboardWrites = verify,
                PostTxProbe = false,
                UtcNow = () => DateTimeOffset.FromUnixTimeSeconds(_seconds++),
            };
            Hub.Reconcile(true);
            Board.Writes.Clear();
        }

        public void Advance(double seconds)
        {
            Clock += (long)(seconds * Stopwatch.Frequency);
            Board.Elapse((int)(seconds * 1000));
        }

        /// <summary>Presents the frame, lets it settle past the debounce, and presents it again so the transaction runs.</summary>
        public void Settle(RgbColor[] frame)
        {
            Hub.SetSavedToDevice(true, frame);
            Advance(5.1);
            Hub.SetSavedToDevice(true, frame);
        }

        public GalleonOnboardRecord? Record => Store.Load().Devices.GalleonOnboard.GetValueOrDefault("SN1");
    }

    private static RgbColor[] Solid(RgbColor c) => Enumerable.Repeat(c, GalleonSdProtocol.LedCount).ToArray();

    private static RgbColor[] Split(RgbColor a, RgbColor b)
    {
        var f = Solid(a);
        for (var i = f.Length / 2; i < f.Length; i++) f[i] = b;
        return f;
    }

    private static readonly RgbColor Red = new(255, 0, 0);
    private static readonly RgbColor Blue = new(0, 0, 255);

    // ---- live stream negotiation must not poison saved mode ----

    private static ushort[] OnboardWrites(Rig rig) => rig.Board.Written.Where(r => r != GalleonSdProtocol.DirectResource).ToArray();

    [Fact]
    public void Stale_handle_zero_reply_and_a_settled_handle_one_do_not_block_saved_writes()
    {
        var rig = new Rig();
        rig.Board.StaleOnHandle0Start = true;

        rig.Hub.WriteFrame(Solid(Red));
        rig.Settle(Solid(Blue));

        Assert.Null(rig.Hub.SavedBlockedReason);
        // The stale reply reads as another app, so the write waits for the quiet window.
        rig.Advance(GalleonSdHub.ForeignQuietMs / 1000);
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.NotEmpty(OnboardWrites(rig));
        Assert.NotNull(rig.Record);
    }

    [Fact]
    public void A_parsed_busy_answer_for_handle_zero_blocks_saved_writes_and_reports_the_reason()
    {
        var rig = new Rig();
        rig.Board.BusyHandles.Add(0);

        rig.Hub.WriteFrame(Solid(Red));
        rig.Settle(Solid(Blue));

        Assert.Equal(GalleonSdHub.SavedBlockedForeignHost, rig.Hub.SavedBlockedReason);
        Assert.Empty(OnboardWrites(rig));
    }

    [Fact]
    public void A_blocked_saved_mode_falls_back_to_live_frames_and_turning_it_off_clears_the_reason()
    {
        var rig = new Rig();
        rig.Board.BusyHandles.Add(0);
        rig.Hub.WriteFrame(Solid(Red));
        rig.Settle(Solid(Blue));
        Assert.Equal("01", rig.Board.Modes[^1]);
        rig.Board.Modes.Clear();

        rig.Hub.FallBackToLive();
        rig.Advance(1);
        rig.Hub.WriteFrame(Solid(Blue));

        Assert.Equal("02", rig.Board.Modes[^1]);
        Assert.Equal(GalleonSdHub.SavedBlockedForeignHost, rig.Hub.SavedBlockedReason);

        rig.Hub.SetSavedToDevice(false);
        Assert.Null(rig.Hub.SavedBlockedReason);
    }

    [Fact]
    public void The_foreign_state_clears_when_handle_zero_opens_again()
    {
        var rig = new Rig();
        rig.Board.BusyHandles.Add(0);
        rig.Hub.WriteFrame(Solid(Red));
        rig.Settle(Solid(Blue));
        Assert.Equal(GalleonSdHub.SavedBlockedForeignHost, rig.Hub.SavedBlockedReason);

        rig.Hub.FallBackToLive();
        rig.Board.BusyHandles.Clear();
        rig.Advance(31);
        rig.Hub.WriteFrame(Solid(Blue));

        Assert.Null(rig.Hub.SavedBlockedReason);
        rig.Settle(Solid(Blue));
        Assert.NotEmpty(OnboardWrites(rig));
    }

    [Fact]
    public void Giving_up_on_failed_writes_blocks_saved_mode_with_a_reason()
    {
        var rig = new Rig();
        rig.Board.ErrorStatusOn = cmd => cmd == GalleonSdProtocol.CmdBlockFirst;

        for (var i = 0; i < 12 && rig.Hub.SavedBlockedReason is null; i++)
        {
            rig.Settle(Solid(new RgbColor((byte)(20 + i * 10), 0, 0)));
            rig.Advance(120);
        }

        Assert.Equal(GalleonSdHub.SavedBlockedWriteFailed, rig.Hub.SavedBlockedReason);
    }

    private static void Animate(Rig rig, double seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            rig.Hub.SetSavedToDevice(true, Solid(i % 2 == 0 ? Red : Blue));
            rig.Advance(1);
        }
    }

    [Fact]
    public void A_frame_that_keeps_changing_reports_animated_and_clears_once_a_frame_settles_and_is_written()
    {
        var rig = new Rig();

        Animate(rig, 10);
        Assert.Null(rig.Hub.SavedBlockedReason);
        Animate(rig, 8);

        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
        Assert.Empty(OnboardWrites(rig));

        rig.Settle(Solid(Blue));

        Assert.Null(rig.Hub.SavedBlockedReason);
        Assert.NotEmpty(OnboardWrites(rig));
        Assert.NotNull(rig.Record);
    }

    [Fact]
    public void No_frame_clears_the_animated_reason_and_a_new_run_sets_it_again()
    {
        var rig = new Rig();
        Animate(rig, 18);
        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);

        rig.Hub.SetSavedToDevice(true);
        Assert.Null(rig.Hub.SavedBlockedReason);

        Animate(rig, 18);
        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
        Assert.Empty(OnboardWrites(rig));
    }

    private sealed class FillEffect : IEffect
    {
        public string Name => "fill";
        public void RenderFrame(CanvasBuffer canvas, double tickMs) => canvas.Fill(0, 0, 255);
        public void Dispose() { }
    }

    private static void WaitFor(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(5);
        Assert.True(condition());
    }

    private static bool Lit(LightingEngine engine) => engine.Devices.Any(d => d.LedBytes.ToArray().Any(b => b != 0));

    // Every key painted, so a tick never reads a half-painted first frame.
    private static bool AllBlue(LightingEngine engine) => engine.Devices.All(d =>
    {
        var bytes = d.LedBytes.ToArray();
        for (var i = 0; i + 2 < bytes.Length; i += 3)
        {
            if (bytes[i] != 0 || bytes[i + 1] != 0 || bytes[i + 2] != 255) return false;
        }
        return true;
    });

    [Fact]
    public void A_lock_blackout_through_the_writer_keeps_the_saved_layers_and_unlock_rewrites_nothing()
    {
        var rig = new Rig();
        using var engine = new LightingEngine { FrameIntervalMs = 5 };
        var provider = new GalleonSdLightingDeviceProvider(rig.Hub, rig.Store, new Np50IdentifyTracker());
        engine.UpdateDevices(provider.BuildFrames(0).ToArray());
        engine.SetEffect(new FillEffect());
        var writer = new GalleonSdLightingFrameWriter(engine, rig.Hub, rig.Store, new Np50IdentifyTracker());
        rig.Store.Update(s => s.Devices.SaveToDeviceLightingDevices = new List<string> { rig.Hub.Attached!.DeviceId });
        WaitFor(() => AllBlue(engine));

        writer.Tick();
        rig.Advance(5.1);
        writer.Tick();
        var owned = rig.Record!.Owned.Select(o => (ushort)o.Id).ToArray();
        Assert.NotEmpty(owned);
        var writes = OnboardWrites(rig).Length;

        engine.SetBlackout(true);
        Assert.True(engine.WaitForBlackout(TimeSpan.FromSeconds(5)));
        WaitFor(() => !Lit(engine));
        for (var i = 0; i < 3; i++)
        {
            writer.Tick();
            rig.Advance(5.1);
        }
        writer.Tick();

        Assert.Equal(writes, OnboardWrites(rig).Length);
        Assert.All(owned, id => Assert.True(rig.Board.Store.ContainsKey(id)));

        engine.SetBlackout(false);
        WaitFor(() => AllBlue(engine));
        writer.Tick();
        rig.Advance(5.1);
        writer.Tick();

        Assert.Equal(writes, OnboardWrites(rig).Length);
        Assert.Equal(owned, rig.Record!.Owned.Select(o => (ushort)o.Id));
        Assert.All(owned, id => Assert.True(rig.Board.Store.ContainsKey(id)));
    }

    // ---- quantizer ----

    [Fact]
    public void Quantizer_caps_a_gradient_at_eight_colors_is_deterministic_and_skips_black()
    {
        var frame = new RgbColor[GalleonSdProtocol.LedCount];
        for (var i = 0; i < frame.Length; i++) frame[i] = i < 6 ? new RgbColor(0, 0, 0) : new RgbColor((byte)(i * 2), (byte)(255 - i), (byte)((i * 7) % 256));

        var a = GalleonSdOnboardCodec.Quantize(frame);
        var b = GalleonSdOnboardCodec.Quantize(frame);

        Assert.InRange(a.Count, 1, GalleonSdOnboardCodec.MaxLayers);
        Assert.Equal(a.Select(l => (l.Color, l.Keys.ToArray())), b.Select(l => (l.Color, l.Keys.ToArray())), new LayerComparer());
        var keys = a.SelectMany(l => l.Keys).ToArray();
        Assert.Equal(keys.Length, keys.Distinct().Count());
        Assert.Equal(GalleonSdProtocol.LedCount - 6, keys.Length);
        Assert.DoesNotContain(a, l => GalleonSdOnboardCodec.IsOff(l.Color));
        Assert.DoesNotContain(GalleonSdProtocol.KeyIds.Take(6), id => keys.Contains((byte)id));
    }

    private sealed class LayerComparer : IEqualityComparer<(RgbColor Color, byte[] Keys)>
    {
        public bool Equals((RgbColor Color, byte[] Keys) x, (RgbColor Color, byte[] Keys) y) => x.Color == y.Color && x.Keys.SequenceEqual(y.Keys);
        public int GetHashCode((RgbColor Color, byte[] Keys) o) => o.Color.GetHashCode();
    }

    [Fact]
    public void Quantizer_keeps_up_to_eight_exact_colors_and_all_black_makes_no_layer()
    {
        var frame = Solid(new RgbColor(0, 0, 0));
        Assert.Empty(GalleonSdOnboardCodec.Quantize(frame));

        for (var i = 0; i < frame.Length; i++) frame[i] = new RgbColor((byte)(10 + (i % 8)), 20, 30);
        var layers = GalleonSdOnboardCodec.Quantize(frame);

        Assert.Equal(8, layers.Count);
        Assert.All(layers, l => Assert.Equal(20, l.Color.G));
        Assert.Equal(GalleonSdProtocol.LedCount, layers.Sum(l => l.Keys.Length));
    }

    [Fact]
    public void Layer_body_for_a_full_frame_lists_all_126_key_ids_including_the_corsair_extras()
    {
        Assert.Equal(126, GalleonSdProtocol.LedCount);
        var layer = Assert.Single(GalleonSdOnboardCodec.Quantize(Solid(new RgbColor(0xFC, 0x98, 0x02))));

        var body = GalleonSdOnboardCodec.BuildLayerBody(layer);

        Assert.Equal(new byte[] { 0x7E, 0x20, 0x01, 0x00, 0x00, 0x00, 0x01, 0xFF, 0x02, 0x98, 0xFC, 0x7E }, body[..12]);
        Assert.Equal(GalleonSdProtocol.KeyIds.Select(i => (byte)i), body[12..]);
        Assert.Equal(138, body.Length);
        Assert.All(Enumerable.Range(0x81, 0x91 - 0x81 + 1).Where(id => GalleonSdProtocol.KeyIds.Contains(id)), id => Assert.Contains((byte)id, body[12..]));
    }

    // ---- wire order, ownership, undo ----

    [Fact]
    public void Turning_on_follows_the_web_hub_sequence_and_a_refused_probe_open_gets_no_close()
    {
        var rig = new Rig();

        rig.Settle(Solid(Red));

        var expected = new List<string> { "GET:6E" };
        void Read(string h, string res, int reads = 1) { expected.Add($"OPEN:h0:{res}"); expected.Add("SIZE"); for (var i = 0; i < reads; i++) expected.Add("READ"); expected.Add("CLOSE:h0"); }
        Read("0", "000F");
        Read("0", "6D60");
        Read("0", "6D62");
        foreach (var l in UserLayers) Read("0", l.ToString("X4"));
        expected.Add("SET:02");
        expected.AddRange(new[] { "OPEN:h1:6D62", "CLOSE:h1", "OPEN:h1:6D68", "OPEN:h1:6D62", "CLOSE:h1", "CREATE:6D68", "OPEN:h1:6D68", "WRITE:h1", "CONT", "CLOSE:h1" });
        expected.AddRange(new[] { "OPEN:h2:6D62", "WRITE:h2", "CLOSE:h2" });
        expected.Add("SET:02");
        Read("0", "6D60");
        expected.AddRange(new[] { "OPEN:h3:6D60", "WRITE:h3", "CLOSE:h3" });
        expected.Add("SET:01");
        expected.AddRange(new[] { "OPEN:h1:000F", "WRITE:h1", "CLOSE:h1" });
        expected.Add("SET:01");

        var tokens = rig.Board.Tokens().SkipWhile(t => t != "GET:6E").ToArray();
        Assert.Equal(expected, tokens);
        Assert.Equal(0, rig.Board.StrayCloses);
    }

    [Fact]
    public void Foreign_layers_the_fn_slot_and_the_registry_stay_byte_identical_and_ours_go_first()
    {
        var rig = new Rig();
        var before = rig.Board.Store.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());

        rig.Settle(Solid(Red));

        foreach (var l in UserLayers) Assert.Equal(before[l], rig.Board.Store[l]);
        Assert.Equal(before[FnLayer], rig.Board.Store[FnLayer]);
        Assert.Equal(before[0x6D63], rig.Board.Store[0x6D63]);
        Assert.Equal(before[Registry], rig.Board.Store[Registry]);
        Assert.Equal(new ushort[] { 0x6D68, Registry, ListRes, Profile }.OrderBy(x => x), rig.Board.Written.Distinct().OrderBy(x => x));
        Assert.DoesNotContain(rig.Board.Written, w => UserLayers.Contains(w) || w == FnLayer);

        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var list));
        Assert.Equal(new ushort[] { 0x6D68 }.Concat(UserLayers), list);

        var profileAfter = rig.Board.Store[Profile];
        Assert.Equal(before[Profile][..2], profileAfter[..2]);
        Assert.NotEqual(before[Profile][2..6], profileAfter[2..6]);
        Assert.Equal(before[Profile][6..], profileAfter[6..]);
        GalleonSdOnboardCodec.TryParseProfile(profileAfter, out var stamp, out _);
        GalleonSdOnboardCodec.TryParseProfile(before[Profile], out var oldStamp, out _);
        Assert.True(stamp > oldStamp);
        Assert.Equal(GalleonSdOnboardCodec.BuildLayerBody(GalleonSdOnboardCodec.Quantize(Solid(Red))[0]), rig.Board.Store[0x6D68]);
    }

    [Fact]
    public void The_backup_is_persisted_before_the_first_write_and_holds_the_raw_original_bytes()
    {
        var rig = new Rig();
        GalleonOnboardRecord? atFirstWrite = null;
        rig.Board.OnFirstWrite = () => atFirstWrite = rig.Record;
        var original = rig.Board.Store.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());

        rig.Settle(Solid(Red));

        Assert.NotNull(atFirstWrite);
        Assert.True(atFirstWrite!.HasBackup());
        Assert.Equal(original[Profile], Convert.FromBase64String(atFirstWrite.ProfileB64));
        Assert.Equal(original[ListRes], Convert.FromBase64String(atFirstWrite.ListB64));
        Assert.Equal(original[Registry], Convert.FromBase64String(atFirstWrite.RegistryB64));
        Assert.Equal(Profile, atFirstWrite.ProfileRes);
        Assert.Equal(ListRes, atFirstWrite.ListRes);
        Assert.Equal(new[] { 0x6D68 }, rig.Record!.Owned.Select(o => o.Id));
    }

    [Fact]
    public void Turning_off_deletes_our_layers_restores_the_original_list_clears_ids_and_resumes_streaming()
    {
        var rig = new Rig();
        var originalList = rig.Board.Store[ListRes].ToArray();
        rig.Settle(Split(Red, Blue));
        Assert.Equal(2, rig.Record!.Owned.Count);
        rig.Board.Writes.Clear();

        rig.Hub.SetSavedToDevice(false);

        var tokens = rig.Board.Tokens();
        Assert.Equal(2, tokens.Count(t => t.StartsWith("DELETE:", StringComparison.Ordinal)));
        Assert.Equal(originalList, rig.Board.Store[ListRes]);
        Assert.All(rig.Record!.Owned.Select(o => (ushort)o.Id), id => Assert.False(rig.Board.Store.ContainsKey(id)));
        Assert.Empty(rig.Record!.Owned);
        Assert.True(rig.Record!.HasBackup());
        Assert.Equal("SET:01", tokens[^1]);
        foreach (var l in UserLayers) Assert.True(rig.Board.Store.ContainsKey(l));
        Assert.Equal(0, rig.Board.DeletedWhileReferenced);
        Assert.True(Array.IndexOf(tokens, "WRITE:h2") < tokens.ToList().FindIndex(t => t.StartsWith("DELETE:", StringComparison.Ordinal)));

        var before = rig.Board.Writes.Count;
        rig.Hub.SetSavedToDevice(false);
        Assert.Equal(before, rig.Board.Writes.Count);

        rig.Advance(1);
        Assert.True(rig.Hub.WriteFrame(Solid(Red)));
        Assert.Contains(rig.Board.Tokens().Skip(tokens.Length), t => t == "SET:02");
        Assert.Contains(rig.Board.Writes, w => w[3] == GalleonSdProtocol.CmdBlockFirst && w[5] == (byte)GalleonSdProtocol.DirectPayloadLength);
    }

    [Fact]
    public void Undo_keeps_the_users_current_layers_when_the_list_changed_meanwhile()
    {
        var rig = new Rig();
        rig.Settle(Solid(Red));
        var userAdded = new ushort[] { 0x6D68, 0x6D70, 0x6D67, 0x6D66, 0x6D65, 0x6D64 };
        rig.Board.Store[0x6D70] = new byte[] { 9, 9, 9 };
        rig.Board.Store[ListRes] = GalleonSdOnboardCodec.BuildLayerList(userAdded);

        rig.Hub.SetSavedToDevice(false);

        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var list));
        Assert.Equal(new ushort[] { 0x6D70, 0x6D67, 0x6D66, 0x6D65, 0x6D64 }, list);
        Assert.Equal(new byte[] { 9, 9, 9 }, rig.Board.Store[0x6D70]);
    }

    // ---- update, debounce, skip ----

    [Fact]
    public void A_color_change_rewrites_only_the_changed_layers_and_creates_or_deletes_owned_ones()
    {
        var rig = new Rig();
        rig.Settle(Solid(Red));
        rig.Board.Written.Clear();
        rig.Board.Writes.Clear();

        rig.Settle(Split(Red, Blue));

        var created = rig.Board.Tokens().Where(t => t.StartsWith("CREATE:", StringComparison.Ordinal)).ToArray();
        Assert.Single(created);
        Assert.Equal(2, rig.Record!.Owned.Count);
        Assert.Contains(0x6D68, rig.Record.Owned.Select(o => o.Id));
        var red = rig.Board.Store[0x6D68];
        Assert.True(GalleonSdOnboardCodec.TryReadLayerColor(red, out var c));
        Assert.Equal(Red, c);
        Assert.Equal(GalleonSdProtocol.LedCount / 2, red[11]);

        rig.Board.Writes.Clear();
        rig.Settle(Solid(Red));

        Assert.Single(rig.Board.Tokens(), t => t.StartsWith("DELETE:", StringComparison.Ordinal));
        Assert.Equal(0, rig.Board.DeletedWhileReferenced);
        Assert.Equal(0, rig.Board.CreatedExisting);
        Assert.Single(rig.Record!.Owned);
        Assert.Equal(126, rig.Board.Store[0x6D68][11]);
        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var list));
        Assert.Equal(new ushort[] { 0x6D68 }.Concat(UserLayers), list);
    }

    [Fact]
    public void Nothing_is_written_before_the_frame_has_held_still_for_the_debounce_and_a_late_change_restarts_it()
    {
        var rig = new Rig();
        var frame = Solid(Red);

        rig.Hub.SetSavedToDevice(true, frame);
        rig.Advance(2.9);
        rig.Hub.SetSavedToDevice(true, frame);
        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("OPEN:", StringComparison.Ordinal));

        var other = Solid(Blue);
        rig.Hub.SetSavedToDevice(true, other);
        rig.Advance(2.9);
        rig.Hub.SetSavedToDevice(true, other);
        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("OPEN:", StringComparison.Ordinal));

        rig.Advance(0.2);
        rig.Hub.SetSavedToDevice(true, other);
        Assert.Contains("OPEN:h1:6D68", rig.Board.Tokens());
    }

    [Fact]
    public void An_animated_frame_never_settles_so_nothing_is_written()
    {
        var rig = new Rig();
        for (var i = 0; i < 40; i++)
        {
            rig.Hub.SetSavedToDevice(true, Solid(new RgbColor((byte)(10 + i), 0, 0)));
            rig.Advance(1);
        }

        Assert.DoesNotContain(rig.Board.Writes, w => w[3] is GalleonSdProtocol.CmdBlockFirst or GalleonSdProtocol.CmdCreate or GalleonSdProtocol.CmdStartTx);
    }

    [Fact]
    public void An_identical_or_equivalent_frame_is_skipped_with_no_traffic()
    {
        var rig = new Rig();
        var frame = Solid(Red);
        rig.Settle(frame);
        rig.Board.Writes.Clear();

        rig.Settle(frame);
        var nearBlack = Solid(Red);
        nearBlack[0] = new RgbColor(1, 0, 0);
        var withOff = Solid(Red);
        withOff[0] = new RgbColor(0, 0, 0);
        rig.Settle(withOff);
        rig.Settle(nearBlack);

        Assert.Equal(2, rig.Board.Tokens().Count(t => t == "SET:02"));
    }

    // ---- errors, backoff, ids ----

    [Fact]
    public void A_refused_write_open_aborts_restores_hardware_mode_sends_no_stray_close_and_backs_off()
    {
        var rig = new Rig();
        rig.Board.RefuseOpen = (res, n) => res == ListRes && n >= 2;
        var frame = Solid(Red);

        rig.Settle(frame);

        var tokens = rig.Board.Tokens();
        Assert.DoesNotContain("OPEN:h2:6D62", tokens.Skip(1).Where(t => t == "CLOSE:h2"));
        Assert.DoesNotContain("CLOSE:h2", tokens);
        Assert.Equal(0, rig.Board.StrayCloses);
        Assert.Equal("SET:01", tokens[^1]);
        Assert.Equal("01", rig.Board.Modes[^1]);
        Assert.DoesNotContain(tokens, t => t == "WRITE:h2");

        var seen = rig.Board.Writes.Count;
        rig.Advance(1);
        rig.Hub.SetSavedToDevice(true, frame);
        Assert.Equal(seen, rig.Board.Writes.Count);

        rig.Board.RefuseOpen = null;
        rig.Advance(5);
        rig.Hub.SetSavedToDevice(true, frame);
        Assert.True(rig.Board.Writes.Count > seen);
        Assert.Equal(0, rig.Board.StrayCloses);
    }

    [Fact]
    public void A_silent_open_aborts_without_a_close()
    {
        var rig = new Rig();
        rig.Board.SilentOpen = (res, n) => res == Profile && n >= 2;

        rig.Settle(Solid(Red));

        var tokens = rig.Board.Tokens();
        Assert.Equal("SET:01", tokens[^1]);
        Assert.DoesNotContain("WRITE:h3", tokens);
        Assert.Equal(0, rig.Board.StrayCloses);
        Assert.Equal(tokens.Count(t => t.StartsWith("OPEN:", StringComparison.Ordinal)), tokens.Count(t => t.StartsWith("CLOSE:", StringComparison.Ordinal)) + 2);
    }

    [Fact]
    public void An_error_status_on_the_layer_write_closes_only_the_handle_we_opened_and_restores_hardware()
    {
        var rig = new Rig();
        rig.Board.ErrorStatusOn = cmd => cmd == GalleonSdProtocol.CmdBlockFirst;

        rig.Settle(Solid(Red));

        var tokens = rig.Board.Tokens();
        var write = Array.IndexOf(tokens, "WRITE:h1");
        Assert.True(write > 0);
        Assert.Equal("CLOSE:h1", tokens[write + 1 + tokens.Skip(write + 1).TakeWhile(t => t == "CONT").Count()]);
        Assert.Equal("SET:01", tokens[^1]);
        Assert.DoesNotContain("WRITE:h2", tokens);
        Assert.Equal(0, rig.Board.StrayCloses);
    }

    [Fact]
    public void A_refused_create_aborts_before_any_list_write()
    {
        var rig = new Rig();
        rig.Board.ErrorStatusOn = cmd => cmd == GalleonSdProtocol.CmdCreate;
        var listBefore = rig.Board.Store[ListRes].ToArray();

        rig.Settle(Solid(Red));

        Assert.Equal(listBefore, rig.Board.Store[ListRes]);
        Assert.DoesNotContain("WRITE:h2", rig.Board.Tokens());
        Assert.Equal("SET:01", rig.Board.Tokens()[^1]);
    }

    [Fact]
    public void A_persisted_id_whose_body_changed_is_foreign_and_is_never_touched_or_reused()
    {
        var rig = new Rig();
        var stolen = new byte[] { 0x7E, 0x20, 0x01, 0x00, 0x00, 0x00, 0x01, 0xFF, 1, 2, 3, 1, 4 };
        rig.Board.Store[0x6D68] = stolen;
        rig.Store.Update(s => s.Devices.GalleonOnboard = new() { ["SN1"] = new GalleonOnboardRecord
        {
            Owned = new() { new GalleonOwnedLayer { Id = 0x6D68, BodyB64 = Convert.ToBase64String(new byte[] { 0x7E, 0x20, 0x01, 0x00, 0x00, 0x00, 0x01, 0xFF, 9, 9, 9, 1, 4 }) } },
        } });

        rig.Settle(Solid(Red));

        Assert.Equal(stolen, rig.Board.Store[0x6D68]);
        Assert.DoesNotContain(0x6D68, rig.Board.Tokens().Where(t => t.StartsWith("CREATE:", StringComparison.Ordinal)).Select(t => Convert.ToInt32(t[7..], 16)));
        Assert.DoesNotContain(rig.Board.Written, w => w == 0x6D68);
        Assert.Contains("CREATE:6D69", rig.Board.Tokens());
        Assert.Equal(new[] { 0x6D69 }, rig.Record!.Owned.Select(o => o.Id));
    }

    [Fact]
    public void A_persisted_id_that_still_matches_is_reused_in_place_with_no_create()
    {
        var rig = new Rig();
        rig.Settle(Solid(Red));
        var hub2 = new GalleonSdHub(new OneHid(rig.Board), () => rig.Clock, matchOnLinux: true, store: rig.Store) { VerifyOnboardWrites = false };
        hub2.Reconcile(true);
        rig.Board.Writes.Clear();

        hub2.SetSavedToDevice(true, Solid(Blue));
        rig.Advance(5.1);
        hub2.SetSavedToDevice(true, Solid(Blue));

        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("CREATE:", StringComparison.Ordinal));
        Assert.True(GalleonSdOnboardCodec.TryReadLayerColor(rig.Board.Store[0x6D68], out var c));
        Assert.Equal(Blue, c);
        Assert.Equal(new[] { 0x6D68 }, rig.Record!.Owned.Select(o => o.Id));
        hub2.Dispose();
    }

    [Fact]
    public void A_persisted_id_that_still_matches_is_undone_after_a_restart()
    {
        var rig = new Rig();
        var originalList = rig.Board.Store[ListRes].ToArray();
        rig.Settle(Solid(Red));
        var hub2 = new GalleonSdHub(new OneHid(rig.Board), () => rig.Clock, matchOnLinux: true, store: rig.Store) { VerifyOnboardWrites = false };
        hub2.Reconcile(true);

        hub2.SetSavedToDevice(false);

        Assert.Equal(originalList, rig.Board.Store[ListRes]);
        Assert.False(rig.Board.Store.ContainsKey(0x6D68));
        Assert.Empty(rig.Record!.Owned);
        hub2.Dispose();
    }

    [Fact]
    public void The_active_profile_index_picks_the_profile_to_edit_and_an_index_outside_the_registry_aborts()
    {
        var rig = new Rig();
        rig.Board.ActiveIndex = 3;

        rig.Settle(Solid(Red));

        Assert.DoesNotContain(rig.Board.Writes, w => w[3] is GalleonSdProtocol.CmdBlockFirst or GalleonSdProtocol.CmdCreate);
        Assert.DoesNotContain("SET:02", rig.Board.Tokens());
    }

    // ---- reply desync (customer bundle: the board goes quiet after a hardware-mode switch and a committed write) ----

    // Residue the board leaves behind the status of a reply: bytes of an earlier, longer report.
    private static byte[] PaddedReply(byte cmd)
    {
        var r = new byte[GalleonSdProtocol.WireLength];
        r[3] = cmd;
        var tail = System.Text.Encoding.ASCII.GetBytes("GALLEON 100 SD Default Profile");
        tail.CopyTo(r, 40);
        r[21] = 0x6D;
        return r;
    }

    [Fact]
    public void A_board_that_goes_quiet_after_the_hardware_switch_still_completes_the_whole_transaction()
    {
        var rig = new Rig();
        rig.Board.QuietAfterHardwareMs = 400;

        rig.Settle(Solid(Red));

        var tokens = rig.Board.Tokens();
        Assert.Contains("WRITE:h3", tokens);
        Assert.Contains("OPEN:h1:000F", tokens);
        Assert.Equal("SET:01", tokens[^1]);
        Assert.False(rig.Record!.TailPending);
        Assert.Equal(0, rig.Board.PendingReplies);
        Assert.Equal(1, tokens.Count(t => t == "OPEN:h2:6D62"));
    }

    [Fact]
    public void A_list_commit_that_answers_late_is_waited_for_and_does_not_abort()
    {
        var rig = new Rig();
        rig.Board.QuietAfterListCommitMs = 400;

        rig.Settle(Solid(Red));

        var tokens = rig.Board.Tokens();
        Assert.Contains("WRITE:h3", tokens);
        Assert.False(rig.Record!.TailPending);
        Assert.Equal(0, rig.Board.PendingReplies);
    }

    [Fact]
    public void Replies_still_queued_from_an_aborted_run_are_not_taken_for_answers_to_the_next_run()
    {
        var rig = new Rig();
        var frame = Solid(Red);
        rig.Hub.SetSavedToDevice(true, frame);
        rig.Advance(3.1);
        // Logged order after an abort: the hardware-mode answer, the registry open answer, the abort hardware-mode answer.
        rig.Board.InjectReply(PaddedReply(GalleonSdProtocol.CmdSet));
        rig.Board.InjectReply(PaddedReply(GalleonSdProtocol.CmdStartTx));
        rig.Board.InjectReply(PaddedReply(GalleonSdProtocol.CmdSet));
        rig.Board.Writes.Clear();

        rig.Hub.SetSavedToDevice(true, frame);

        var tokens = rig.Board.Tokens().SkipWhile(t => t != "SET:02").ToArray();
        Assert.Contains("WRITE:h3", tokens);
        Assert.Equal("SET:01", tokens[^1]);
        Assert.Equal(0, rig.Board.PendingReplies);
        Assert.Equal(0, rig.Board.StrayCloses);
        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var refs) && refs.Contains((ushort)0x6D68));
    }

    [Fact]
    public void A_tail_cut_short_at_the_list_close_is_finished_by_the_next_run_even_though_the_board_holds_the_layers()
    {
        var rig = new Rig();
        var frame = Solid(Red);
        rig.Board.FailNextCommitCloseOnHandle = 2;

        rig.Settle(frame);

        Assert.True(rig.Record!.TailPending);
        Assert.DoesNotContain("WRITE:h3", rig.Board.Tokens());
        Assert.Contains(0x6D68, GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var refs) ? refs.Select(r => (int)r) : Array.Empty<int>());

        rig.Board.Writes.Clear();
        rig.Advance(2);
        rig.Hub.SetSavedToDevice(true, frame);

        var tokens = rig.Board.Tokens();
        Assert.Contains("WRITE:h3", tokens);
        Assert.Contains("OPEN:h1:000F", tokens);
        Assert.DoesNotContain(tokens, t => t.StartsWith("CREATE:", StringComparison.Ordinal));
        Assert.False(rig.Record!.TailPending);
    }

    [Fact]
    public void A_failed_transaction_is_retried_after_a_short_backoff_not_a_long_one()
    {
        var rig = new Rig();
        rig.Board.RefuseOpen = (res, n) => res == ListRes && n >= 2;
        var frame = Solid(Red);
        rig.Settle(frame);
        rig.Board.RefuseOpen = null;
        var seen = rig.Board.Writes.Count;

        rig.Advance(1.0);
        rig.Hub.SetSavedToDevice(true, frame);
        Assert.Equal(seen, rig.Board.Writes.Count);

        rig.Advance(0.6);
        rig.Hub.SetSavedToDevice(true, frame);
        Assert.True(rig.Board.Writes.Count > seen);
    }

    [Fact]
    public void An_active_profile_reply_outside_the_registry_is_asked_again_and_a_valid_second_answer_is_used()
    {
        var rig = new Rig();
        rig.Board.ActiveIndexSequence.Enqueue(2);

        rig.Settle(Solid(Red));

        var tokens = rig.Board.Tokens();
        Assert.Equal(2, tokens.Count(t => t == "GET:6E"));
        Assert.Contains("WRITE:h3", tokens);
    }

    [Fact]
    public void An_active_profile_reply_outside_the_registry_twice_aborts_with_nothing_written()
    {
        var rig = new Rig();
        rig.Board.ActiveIndexSequence.Enqueue(2);
        rig.Board.ActiveIndexSequence.Enqueue(2);

        rig.Settle(Solid(Red));

        Assert.Equal(2, rig.Board.Tokens().Count(t => t == "GET:6E"));
        Assert.DoesNotContain(rig.Board.Writes, w => w[3] is GalleonSdProtocol.CmdBlockFirst or GalleonSdProtocol.CmdCreate);
        Assert.DoesNotContain("SET:02", rig.Board.Tokens());
    }

    // ---- review fixes ----

    [Fact]
    public void A_profile_switch_between_write_and_undo_undoes_on_the_recorded_profile_only()
    {
        var rig = new Rig();
        rig.Board.AddSecondProfile();
        var original = rig.Board.Store[ListRes].ToArray();
        var other = rig.Board.Store[0x6D82].ToArray();
        rig.Settle(Solid(Red));
        Assert.Equal(Profile, rig.Record!.ProfileRes);
        rig.Board.ActiveIndex = 1;
        rig.Board.Written.Clear();

        rig.Hub.SetSavedToDevice(false);

        Assert.Equal(original, rig.Board.Store[ListRes]);
        Assert.Equal(other, rig.Board.Store[0x6D82]);
        Assert.DoesNotContain(rig.Board.Written, w => w is 0x6D80 or 0x6D82 or 0x6D81);
        Assert.Empty(rig.Record!.Owned);
        Assert.Equal(0, rig.Board.DeletedWhileReferenced);
    }

    [Fact]
    public void An_update_after_a_profile_switch_undoes_the_old_profile_first_then_starts_fresh_on_the_active_one()
    {
        var rig = new Rig();
        rig.Board.AddSecondProfile();
        var original = rig.Board.Store[ListRes].ToArray();
        rig.Settle(Solid(Red));
        rig.Board.ActiveIndex = 1;

        rig.Settle(Solid(Blue));
        Assert.Equal(original, rig.Board.Store[ListRes]);
        Assert.Empty(rig.Record!.Owned);

        rig.Settle(Solid(Blue));

        Assert.Equal(original, rig.Board.Store[ListRes]);
        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[0x6D82], out var list));
        Assert.Equal(2, list.Length);
        Assert.Equal(0x6D83, list[1]);
        Assert.Equal(0x6D80, rig.Record.ProfileRes);
        Assert.Equal(0, rig.Board.DeletedWhileReferenced);
        Assert.Equal(0, rig.Board.CreatedExisting);
    }

    [Fact]
    public void An_owned_empty_layer_from_a_create_without_its_write_is_reused_not_fatal()
    {
        var rig = new Rig();
        rig.Board.Store[0x6D68] = Array.Empty<byte>();
        var red = GalleonSdOnboardCodec.BuildLayerBody(GalleonSdOnboardCodec.Quantize(Solid(Red))[0]);
        rig.Store.Update(s => s.Devices.GalleonOnboard = new() { ["SN1"] = new GalleonOnboardRecord
        {
            ProfileRes = Profile, ListRes = ListRes,
            Owned = new() { new GalleonOwnedLayer { Id = 0x6D68, PendingB64 = Convert.ToBase64String(red) } },
        } });

        rig.Settle(Solid(Red));

        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("CREATE:", StringComparison.Ordinal));
        Assert.Equal(red, rig.Board.Store[0x6D68]);
        Assert.Equal(0, rig.Board.CreatedExisting);
        Assert.Equal(new[] { 0x6D68 }, rig.Record!.Owned.Select(o => o.Id));
    }

    [Fact]
    public void An_empty_owned_layer_in_the_list_is_removed_from_the_list_then_deleted_on_undo()
    {
        var rig = new Rig();
        rig.Board.Store[0x6D68] = Array.Empty<byte>();
        rig.Board.Store[ListRes] = GalleonSdOnboardCodec.BuildLayerList(new ushort[] { 0x6D68 }.Concat(UserLayers).ToArray());
        rig.Store.Update(s => s.Devices.GalleonOnboard = new() { ["SN1"] = new GalleonOnboardRecord
        {
            ProfileRes = Profile, ListRes = ListRes,
            Owned = new() { new GalleonOwnedLayer { Id = 0x6D68, PendingB64 = "AQ==" } },
        } });

        rig.Hub.SetSavedToDevice(false);

        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var list));
        Assert.Equal(UserLayers, list);
        Assert.False(rig.Board.Store.ContainsKey(0x6D68));
        Assert.Equal(0, rig.Board.DeletedWhileReferenced);
    }

    [Fact]
    public void An_owned_id_that_vanished_is_dropped_from_the_list_and_never_written_back()
    {
        var rig = new Rig();
        rig.Settle(Solid(Red));
        rig.Board.Store.Remove(0x6D68);

        rig.Hub.SetSavedToDevice(false);

        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var list));
        Assert.Equal(UserLayers, list);
    }

    [Fact]
    public void An_unparsed_create_reply_aborts_cleanly_and_the_layer_stays_recorded_then_is_reused()
    {
        var rig = new Rig();
        rig.Board.GarbleCreateReply = true;

        rig.Settle(Solid(Red));

        var tokens = rig.Board.Tokens();
        Assert.Equal("SET:01", tokens[^1]);
        Assert.DoesNotContain("WRITE:h1", tokens);
        Assert.Equal(0x6D68, Assert.Single(rig.Record!.Owned).Id);
        Assert.Equal(0, rig.Board.StrayCloses);

        rig.Board.GarbleCreateReply = false;
        // The garbled reply reads as another app, so the retry waits for the quiet window.
        rig.Advance(GalleonSdHub.ForeignQuietMs / 1000 + 0.1);
        rig.Hub.SetSavedToDevice(true, Solid(Red));
        rig.Hub.SetSavedToDevice(true, Solid(Red));

        Assert.Equal(1, rig.Board.Tokens().Count(t => t.StartsWith("CREATE:", StringComparison.Ordinal)));
        Assert.Equal(0, rig.Board.CreatedExisting);
        Assert.True(GalleonSdOnboardCodec.TryReadLayerColor(rig.Board.Store[0x6D68], out var c));
        Assert.Equal(Red, c);
    }

    [Fact]
    public void Allocation_reserves_ids_from_every_profile()
    {
        var rig = new Rig();
        rig.Board.AddSecondProfile();

        rig.Settle(Solid(Red));

        Assert.Contains("CREATE:6D84", rig.Board.Tokens());
        Assert.Equal(0, rig.Board.CreatedExisting);
    }

    [Fact]
    public void A_busy_handle_refusal_is_not_taken_as_a_free_id()
    {
        var rig = new Rig();
        rig.Board.BusyHandles.Add(1);

        rig.Settle(Solid(Red));

        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("CREATE:", StringComparison.Ordinal));
        Assert.Equal("SET:01", rig.Board.Tokens()[^1]);
        Assert.Equal(0, rig.Board.StrayCloses);
    }

    [Fact]
    public void A_silent_probe_open_of_a_candidate_id_is_ambiguous_and_aborts_before_create()
    {
        var rig = new Rig();
        rig.Board.SilentOpen = (res, _) => res == 0x6D68;

        rig.Settle(Solid(Red));

        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("CREATE:", StringComparison.Ordinal));
        Assert.Equal("SET:01", rig.Board.Tokens()[^1]);
    }

    [Fact]
    public void A_pending_body_survives_a_crash_between_the_write_and_its_confirmation()
    {
        var rig = new Rig();
        rig.Settle(Solid(Red));
        var blue = GalleonSdOnboardCodec.BuildLayerBody(GalleonSdOnboardCodec.Quantize(Solid(Blue))[0]);
        var rec = rig.Record!.Clone();
        rec.Owned[0].PendingB64 = Convert.ToBase64String(blue);
        rig.Store.Update(s => s.Devices.GalleonOnboard = new() { ["SN1"] = rec });
        rig.Board.Store[0x6D68] = blue;
        var backupBefore = rec.ListB64;
        var hub2 = new GalleonSdHub(new OneHid(rig.Board), () => rig.Clock, matchOnLinux: true, store: rig.Store) { PostTxProbe = false };
        hub2.Reconcile(true);
        rig.Board.Written.Clear();
        rig.Board.Writes.Clear();

        hub2.SetSavedToDevice(true, Solid(Blue));
        rig.Advance(5.1);
        hub2.SetSavedToDevice(true, Solid(Blue));

        Assert.DoesNotContain(rig.Board.Written, w => w == 0x6D68);
        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("CREATE:", StringComparison.Ordinal));
        Assert.Equal(blue, rig.Board.Store[0x6D68]);
        Assert.Equal(backupBefore, rig.Record!.ListB64);
        hub2.Dispose();
    }

    [Fact]
    public void Transactions_are_capped_per_hour_and_resume_when_the_window_frees()
    {
        var rig = new Rig();
        for (var i = 0; i < 36; i++) rig.Settle(Solid(new RgbColor((byte)(20 + (i * 6)), 0, 0)));

        Assert.Equal(30, rig.Board.Tokens().Count(t => t == "GET:6E"));

        rig.Advance(3700);
        rig.Settle(Solid(new RgbColor(5, 200, 0)));
        Assert.Equal(31, rig.Board.Tokens().Count(t => t == "GET:6E"));
    }

    [Fact]
    public void Small_color_drift_does_not_commit_a_write()
    {
        var rig = new Rig();
        rig.Settle(Solid(new RgbColor(200, 100, 50)));
        var tx = rig.Board.Tokens().Count(t => t == "GET:6E");

        rig.Settle(Solid(new RgbColor(202, 99, 52)));
        Assert.Equal(tx, rig.Board.Tokens().Count(t => t == "GET:6E"));

        rig.Settle(Solid(new RgbColor(215, 99, 52)));
        Assert.Equal(tx + 1, rig.Board.Tokens().Count(t => t == "GET:6E"));
    }

    [Fact]
    public void Taking_the_device_out_of_control_does_not_undo_but_turning_the_switch_off_does()
    {
        var rig = new Rig();
        rig.Settle(Solid(Red));
        rig.Board.Writes.Clear();

        rig.Hub.SetSavedToDevice(false, undo: false);
        Assert.Empty(rig.Board.Tokens());
        Assert.Single(rig.Record!.Owned);

        rig.Hub.SetSavedToDevice(false);
        Assert.Contains(rig.Board.Tokens(), t => t.StartsWith("DELETE:", StringComparison.Ordinal));
        Assert.Empty(rig.Record!.Owned);
    }

    [Fact]
    public void A_post_transaction_probe_walk_runs_outside_the_write_bracket_by_default()
    {
        var rig = new Rig();
        rig.Hub.PostTxProbe = true;

        rig.Settle(Solid(Red));

        var tokens = rig.Board.Tokens();
        var lastWrite = Array.FindLastIndex(tokens, t => t.StartsWith("WRITE:", StringComparison.Ordinal));
        var after = tokens.Skip(lastWrite).ToArray();
        Assert.Contains("SET:01", after);
        Assert.Contains("GET:6E", after);
        Assert.DoesNotContain(after.SkipWhile(t => t != "GET:6E"), t => t.StartsWith("WRITE:", StringComparison.Ordinal) || t.StartsWith("CREATE:", StringComparison.Ordinal) || t.StartsWith("DELETE:", StringComparison.Ordinal));
        Assert.Equal("SET:01", tokens[^1]);
    }

    [Fact]
    public void Foreign_duplicate_list_entries_are_preserved_exactly()
    {
        var rig = new Rig();
        var dup = new ushort[] { 0x6D67, 0x6D66, 0x6D67, 0x6D64 };
        rig.Board.Store[ListRes] = GalleonSdOnboardCodec.BuildLayerList(dup);

        rig.Settle(Solid(Red));

        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var list));
        Assert.Equal(new ushort[] { 0x6D68 }.Concat(dup), list);
    }

    // ---- second review ----

    private static string[] TxTokens(Rig rig) => rig.Board.Tokens();

    [Fact]
    public void A_close_that_is_not_confirmed_aborts_the_transaction()
    {
        var rig = new Rig();
        rig.Board.FailWriteClose = true;

        rig.Settle(Solid(Red));

        var tokens = rig.Board.Tokens();
        Assert.Equal("SET:01", tokens[^1]);
        Assert.DoesNotContain("WRITE:h2", tokens);
        Assert.Equal(0, rig.Board.StrayCloses);
        Assert.Single(tokens, t => t == "WRITE:h1");
    }

    [Fact]
    public void Every_probe_open_is_preceded_by_a_handle_check_and_a_busy_handle_mid_transaction_is_not_free()
    {
        var rig = new Rig();
        rig.Board.Store[0x6D68] = new byte[] { 1 };
        rig.Settle(Solid(Red));

        var tokens = TxTokens(rig);
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] is "OPEN:h1:6D68" or "OPEN:h1:6D69" && !tokens[i - 1].StartsWith("CREATE:", StringComparison.Ordinal)) Assert.Equal(new[] { "OPEN:h1:6D62", "CLOSE:h1" }, tokens.Skip(i - 2).Take(2));
        }
        Assert.Contains("CREATE:6D69", tokens);
        Assert.Equal(0, rig.Board.CreatedExisting);

        var busy = new Rig();
        busy.Board.Store[0x6D68] = new byte[] { 1 };
        busy.Board.BusyAfter[1] = 8;
        busy.Settle(Solid(Red));

        Assert.DoesNotContain(busy.Board.Tokens(), t => t.StartsWith("CREATE:", StringComparison.Ordinal));
        Assert.Equal(0, busy.Board.CreatedExisting);
        Assert.Equal("SET:01", busy.Board.Tokens()[^1]);
    }

    [Fact]
    public void A_refused_owned_open_on_a_busy_handle_does_not_drop_the_id()
    {
        var rig = new Rig();
        rig.Settle(Solid(Red));
        var hub2 = new GalleonSdHub(new OneHid(rig.Board), () => rig.Clock, matchOnLinux: true, store: rig.Store) { PostTxProbe = false };
        hub2.Reconcile(true);
        rig.Board.BusyAfter[0] = rig.Board.TotalOpens + 7;
        rig.Board.Writes.Clear();
        rig.Board.Written.Clear();

        hub2.SetSavedToDevice(true, Solid(Blue));
        rig.Advance(5.1);
        hub2.SetSavedToDevice(true, Solid(Blue));

        Assert.Equal(0x6D68, Assert.Single(rig.Record!.Owned).Id);
        Assert.Empty(rig.Board.Written);
        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("WRITE:", StringComparison.Ordinal));
        Assert.DoesNotContain("SET:02", rig.Board.Tokens());
        hub2.Dispose();
    }

    [Fact]
    public void A_layer_another_profile_references_is_not_deleted_on_undo_and_stays_recorded()
    {
        var rig = new Rig();
        rig.Settle(Solid(Red));
        rig.Board.AddSecondProfile();
        rig.Board.Store[0x6D82] = GalleonSdOnboardCodec.BuildLayerList(new ushort[] { 0x6D83, 0x6D68 });
        var original = rig.Board.Store[ListRes].ToArray();

        rig.Hub.SetSavedToDevice(false);

        Assert.True(rig.Board.Store.ContainsKey(0x6D68));
        Assert.Equal(0, rig.Board.DeletedWhileReferenced);
        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("DELETE:", StringComparison.Ordinal));
        Assert.Equal(0x6D68, Assert.Single(rig.Record!.Owned).Id);
        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var list));
        Assert.DoesNotContain((ushort)0x6D68, list);
        Assert.Equal(UserLayers, list);
    }

    [Fact]
    public void A_layer_another_profile_references_is_not_rewritten_by_an_update()
    {
        var rig = new Rig();
        rig.Settle(Solid(Red));
        rig.Board.AddSecondProfile();
        rig.Board.Store[0x6D82] = GalleonSdOnboardCodec.BuildLayerList(new ushort[] { 0x6D83, 0x6D68 });
        var shared = rig.Board.Store[0x6D68].ToArray();
        rig.Board.Written.Clear();

        rig.Settle(Solid(Blue));

        Assert.Equal(shared, rig.Board.Store[0x6D68]);
        Assert.DoesNotContain(rig.Board.Written, w => w == 0x6D68);
        Assert.Equal(0, rig.Board.CreatedExisting);
        Assert.Equal(0, rig.Board.DeletedWhileReferenced);
    }

    [Fact]
    public void The_budget_stops_a_slow_transaction_before_it_writes_but_never_cuts_the_tail()
    {
        var probe = new Rig();
        probe.Settle(Solid(Red));
        var t = TxTokens(probe);
        var create = Array.FindIndex(t, x => x.StartsWith("CREATE:", StringComparison.Ordinal));
        var list = Array.IndexOf(t, "OPEN:h2:6D62");

        var early = new Rig();
        early.StepPerWrite = 7.0 / create;
        early.Settle(Solid(Red));
        Assert.DoesNotContain(early.Board.Tokens(), x => x.StartsWith("CREATE:", StringComparison.Ordinal));
        Assert.Equal("SET:01", early.Board.Tokens()[^1]);

        var late = new Rig();
        late.StepPerWrite = 6.0 / (list + 3);
        late.Settle(Solid(Red));
        Assert.Contains(0x6D68, late.Record!.Owned.Select(o => o.Id));
        Assert.Contains(Registry, late.Board.Written);
        Assert.Contains(ListRes, late.Board.Written);
        Assert.Equal("SET:01", late.Board.Tokens()[^1]);
        Assert.Equal(0, late.Board.StrayCloses);
    }

    [Fact]
    public void A_deadline_that_expires_after_the_first_packet_still_sends_every_continuation()
    {
        var probe = new Rig();
        probe.Settle(Solid(Red));
        var t = TxTokens(probe);
        var firstWrite = Array.IndexOf(t, "WRITE:h1");

        var rig = new Rig();
        rig.StepPerWrite = 6.0 / (firstWrite + 0.5);
        rig.Settle(Solid(Red));

        var tokens = rig.Board.Tokens();
        var w = Array.IndexOf(tokens, "WRITE:h1");
        Assert.Equal(new[] { "WRITE:h1", "CONT", "CLOSE:h1" }, tokens.Skip(w).Take(3));
        Assert.Equal("SET:01", tokens[^1]);
    }

    [Fact]
    public void A_dropped_continuation_packet_is_caught_by_the_read_back_diagnostic()
    {
        var rig = new Rig(verify: true);
        rig.Board.DropContinuation = true;

        rig.Settle(Solid(Red));

        Assert.True(rig.Hub.VerifyMismatchCount > 0);
        Assert.Contains("CONT", rig.Board.Tokens());
    }

    // ---- diagnostic read-back ----

    [Fact]
    public void Verify_mode_reads_every_write_back_and_counts_mismatches()
    {
        var rig = new Rig(verify: true);
        rig.Settle(Solid(Red));
        Assert.Equal(0, rig.Hub.VerifyMismatchCount);
        var tokens = rig.Board.Tokens();
        Assert.Equal(4, tokens.Count(t => t.StartsWith("WRITE:", StringComparison.Ordinal)));
        var firstClose = Array.IndexOf(tokens, "CLOSE:h1", Array.IndexOf(tokens, "WRITE:h1"));
        Assert.Equal(new[] { "OPEN:h0:6D68", "SIZE", "READ", "READ", "CLOSE:h0" }, tokens.Skip(firstClose + 1).Take(5));

        var bad = new Rig(verify: true);
        bad.Board.CorruptWrites = true;
        bad.Settle(Solid(Red));
        Assert.True(bad.Hub.VerifyMismatchCount > 0);
    }

    // ---- persistence ----

    [Fact]
    public void The_onboard_record_round_trips_through_the_settings_file()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-test-galleon-ob-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(dir);
        var path = System.IO.Path.Combine(dir, "settings.json");
        try
        {
            var store = new JsonConfigStore(path);
            try
            {
                store.Update(s => s.Devices.GalleonOnboard = new()
                {
                    ["SN1"] = new GalleonOnboardRecord
                    {
                        ProfileRes = 0x6D60, ProfileB64 = "AQI=", ListRes = 0x6D62, ListB64 = "AwQ=", RegistryB64 = "BQY=",
                        Owned = new() { new GalleonOwnedLayer { Id = 0x6D68, BodyB64 = "BwgJ" } },
                        WrittenListB64 = "CgsM",
                    },
                });
            }
            finally { store.Dispose(); }

            var reopened = new JsonConfigStore(path);
            try
            {
                var rec = reopened.Load().Devices.GalleonOnboard["SN1"];
                Assert.Equal(0x6D60, rec.ProfileRes);
                Assert.Equal("BQY=", rec.RegistryB64);
                Assert.Equal(0x6D68, Assert.Single(rec.Owned).Id);
                Assert.Equal("CgsM", rec.WrittenListB64);
                Assert.True(rec.HasBackup());
            }
            finally { reopened.Dispose(); }
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---- board edited behind our back: our profile gone, the new profile lists an entry that refuses open ----

    private const ushort NewProfile = 0x6D6C;
    private const ushort NewList = 0x6D6E;
    private const ushort Dangling = 0x6D71;

    private static void ReplaceBoardWithDanglingList(Board board)
    {
        board.Store.Remove(Profile);
        board.Store.Remove(ListRes);
        var p = (byte[])ProfileBytes.Clone();
        p[6 + (3 * 2)] = unchecked((byte)NewList);
        p[6 + (3 * 2) + 1] = unchecked((byte)(NewList >> 8));
        board.Store[NewProfile] = p;
        board.Store[NewList] = GalleonSdOnboardCodec.BuildLayerList(new[] { Dangling });
        board.Store[Registry] = new byte[] { 0x13, 0x00, 0x01, 0x00, unchecked((byte)NewProfile), unchecked((byte)(NewProfile >> 8)) };
    }

    private static void SeedStaleRecord(Rig rig) =>
        rig.Store.Update(s => s.Devices.GalleonOnboard = new() { ["SN1"] = new GalleonOnboardRecord
        {
            ProfileRes = Profile, ProfileB64 = "AQI=", ListRes = ListRes, ListB64 = "AwQ=", RegistryB64 = "BQY=",
            Owned = new() { new GalleonOwnedLayer { Id = 0x6D68, BodyB64 = "BwgJ" } },
            WrittenListB64 = "CgsM",
        } });

    [Fact]
    public void A_listed_entry_that_refuses_open_stays_in_the_list_untouched_while_the_write_succeeds()
    {
        var rig = new Rig();
        ReplaceBoardWithDanglingList(rig.Board);
        SeedStaleRecord(rig);
        var registryBefore = rig.Board.Store[Registry];
        var listBefore = rig.Board.Store[NewList];

        rig.Settle(Solid(Red));

        Assert.Null(rig.Hub.SavedBlockedReason);
        var refs = GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[NewList], out var parsed) ? parsed : Array.Empty<ushort>();
        Assert.Equal(2, refs.Length);
        Assert.Equal(Dangling, refs[^1]);
        Assert.DoesNotContain(Dangling, rig.Board.Written);
        Assert.False(rig.Board.Store.ContainsKey(Dangling));
        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("CREATE:6D71", StringComparison.Ordinal) || t.StartsWith("DELETE:6D71", StringComparison.Ordinal));
        Assert.Equal(registryBefore, rig.Board.Store[Registry]);
        Assert.Equal(refs[0], (ushort)Assert.Single(rig.Record!.Owned).Id);
        Assert.Equal(0, rig.Board.StrayCloses);

        // the stale backup is replaced by the current profile's bytes
        Assert.Equal(NewProfile, rig.Record.ProfileRes);
        Assert.Equal(NewList, rig.Record.ListRes);
        Assert.Equal(Convert.ToBase64String(listBefore), rig.Record.ListB64);
        Assert.Equal(Convert.ToBase64String(registryBefore), rig.Record.RegistryB64);
        Assert.NotEqual("AQI=", rig.Record.ProfileB64);
    }

    [Fact]
    public void Undo_after_a_gone_profile_restores_the_current_profiles_list_and_never_writes_the_old_profile()
    {
        var rig = new Rig();
        ReplaceBoardWithDanglingList(rig.Board);
        SeedStaleRecord(rig);
        var listBefore = rig.Board.Store[NewList];
        rig.Settle(Solid(Red));
        rig.Board.Written.Clear();

        rig.Hub.SetSavedToDevice(false);

        Assert.Equal(listBefore, rig.Board.Store[NewList]);
        Assert.DoesNotContain(Profile, rig.Board.Written);
        Assert.DoesNotContain(ListRes, rig.Board.Written);
        Assert.DoesNotContain(Dangling, rig.Board.Written);
        Assert.Empty(rig.Record!.Owned);
    }

    [Fact]
    public void Undo_after_a_gone_profile_clears_the_pending_tail_so_a_later_run_does_not_rewrite_the_profile()
    {
        var rig = new Rig();
        ReplaceBoardWithDanglingList(rig.Board);
        SeedStaleRecord(rig);
        rig.Store.Update(s => s.Devices.GalleonOnboard["SN1"].TailPending = true);

        rig.Hub.SetSavedToDevice(false);

        Assert.Empty(rig.Record!.Owned);
        Assert.False(rig.Record.TailPending);
    }

    private static void HitWriteCap(Rig rig)
    {
        for (var i = 0; i < 40 && rig.Hub.SavedBlockedReason is null; i++)
        {
            rig.Settle(Solid(new RgbColor((byte)(10 + ((i * 13) % 200)), 0, 0)));
        }
        Assert.Equal(GalleonSdHub.SavedBlockedWriteCap, rig.Hub.SavedBlockedReason);
    }

    [Fact]
    public void The_write_cap_block_clears_when_the_window_frees_and_saved_writes_resume()
    {
        var rig = new Rig();
        HitWriteCap(rig);
        rig.Hub.FallBackToLive();
        Assert.False(rig.Hub.TryClearWriteCap());
        Assert.Equal(GalleonSdHub.SavedBlockedWriteCap, rig.Hub.SavedBlockedReason);

        rig.Advance(3601);

        Assert.True(rig.Hub.TryClearWriteCap());
        Assert.Null(rig.Hub.SavedBlockedReason);
        rig.Board.Written.Clear();
        rig.Settle(Solid(Blue));
        Assert.NotEmpty(OnboardWrites(rig));
        Assert.Null(rig.Hub.SavedBlockedReason);
    }

    [Fact]
    public void Turning_saved_mode_off_and_on_does_not_reset_the_transaction_history()
    {
        var rig = new Rig();
        HitWriteCap(rig);

        rig.Hub.SetSavedToDevice(false);
        Assert.Null(rig.Hub.SavedBlockedReason);
        rig.Board.Written.Clear();
        rig.Board.Writes.Clear();
        rig.Settle(Solid(Blue));

        Assert.Equal(GalleonSdHub.SavedBlockedWriteCap, rig.Hub.SavedBlockedReason);
        Assert.DoesNotContain(rig.Board.Writes, w => w[3] is GalleonSdProtocol.CmdBlockFirst or GalleonSdProtocol.CmdCreate);
    }

    [Fact]
    public void A_blocked_reason_change_raises_the_changed_event_off_the_io_lock_and_coalesces()
    {
        var rig = new Rig();
        var raised = 0;
        var reentered = new ManualResetEventSlim();
        rig.Hub.SavedBlockedChanged += () =>
        {
            // Calls back into the hub; would deadlock if raised under its I/O lock on the writing thread.
            _ = rig.Hub.SavedBlockedReason;
            rig.Hub.FallBackToLive();
            Interlocked.Increment(ref raised);
            reentered.Set();
        };
        rig.Board.BusyHandles.Add(0);
        rig.Hub.WriteFrame(Solid(Red));

        rig.Settle(Solid(Blue));
        rig.Settle(Solid(Blue));

        Assert.True(reentered.Wait(5000));
        Assert.Equal(GalleonSdHub.SavedBlockedForeignHost, rig.Hub.SavedBlockedReason);
        Assert.InRange(Volatile.Read(ref raised), 1, 2);
    }

    [Fact]
    public void A_listed_entry_that_refuses_open_on_a_busy_handle_is_not_taken_for_opaque()
    {
        var rig = new Rig();
        ReplaceBoardWithDanglingList(rig.Board);
        rig.Board.BusyAfter[0] = rig.Board.TotalOpens + 4;

        rig.Settle(Solid(Red));

        Assert.Empty(rig.Board.Written);
        Assert.DoesNotContain("SET:02", rig.Board.Tokens());
    }

    [Fact]
    public void A_deterministic_failure_does_not_flip_modes_and_waits_long_before_retrying()
    {
        var rig = new Rig();
        ReplaceBoardWithDanglingList(rig.Board);
        rig.Board.RefuseOpen = (res, _) => res == NewProfile;
        var frame = Solid(Red);

        rig.Settle(frame);

        Assert.DoesNotContain("SET:02", rig.Board.Tokens());
        var seen = rig.Board.Writes.Count;

        for (var i = 0; i < 10; i++)
        {
            rig.Advance(5);
            rig.Hub.SetSavedToDevice(true, frame);
        }
        Assert.Equal(seen, rig.Board.Writes.Count);
        Assert.DoesNotContain("SET:02", rig.Board.Tokens());

        rig.Board.RefuseOpen = null;
        rig.Advance(15);
        rig.Hub.SetSavedToDevice(true, frame);
        Assert.True(rig.Board.Writes.Count > seen);
        Assert.Contains(NewList, rig.Board.Written);
    }

    // ---- Nexus's own onboard traffic is never another app ----

    private static GalleonSdDialsHub Dials(Rig rig, FakeLampArrayHid hid)
    {
        var dials = new GalleonSdDialsHub(hid, () => rig.Clock, sleep: _ => { }, logSink: null, keyboard: rig.Hub);
        dials.Reconcile(true);
        return dials;
    }

    private static RgbColor[] DialFrame(byte v) => Enumerable.Repeat(new RgbColor(v, v, v), 4).ToArray();

    private static int DialRanges(FakeLampArrayHid hid) => hid.Device.Sets.Count(x => x[0] == FakeLampArrayDevice.Range);

    [Fact]
    public void Status_06_replies_to_its_own_onboard_transaction_do_not_mark_another_app_and_dials_keep_updating()
    {
        var rig = new Rig();
        var dialsHid = new FakeLampArrayHid();
        using var dials = Dials(rig, dialsHid);
        // Two listed layers answer 06 within one transaction: optional reads the save continues past.
        rig.Board.HandleErrorOnOpen.Add(UserLayers[0]);
        rig.Board.HandleErrorOnOpen.Add(UserLayers[1]);

        rig.Settle(Solid(Blue));

        Assert.True(rig.Board.HandleErrors >= 2);
        Assert.NotEmpty(OnboardWrites(rig));
        Assert.False(rig.Hub.IsAnotherAppActive);

        var before = DialRanges(dialsHid);
        for (var i = 0; i < 3; i++)
        {
            rig.Advance(1);
            Assert.True(dials.WriteFrame(DialFrame((byte)(40 + i))));
        }
        Assert.True(DialRanges(dialsHid) > before);
    }

    [Fact]
    public void A_late_continuation_reply_to_its_own_write_close_does_not_mark_another_app()
    {
        var rig = new Rig();
        rig.Board.LateContinuationOnCommitClose = true;

        rig.Settle(Solid(Blue));

        Assert.NotEmpty(OnboardWrites(rig));
        Assert.Null(rig.Hub.SavedBlockedReason);
        Assert.False(rig.Hub.IsAnotherAppActive);
    }

    [Fact]
    public void Another_app_seen_while_saved_keeps_nexus_stepping_aside_after_save_is_turned_off_until_quiet()
    {
        var rig = new Rig();
        var foreign = new byte[GalleonSdProtocol.WireLength];
        foreign[2] = 0x01;
        foreign[3] = GalleonSdProtocol.CmdGet;
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        rig.Advance(5.1);
        rig.Board.InjectReply(foreign);
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.NotEmpty(OnboardWrites(rig));
        Assert.True(rig.Hub.IsAnotherAppActive);

        rig.Hub.SetSavedToDevice(false, undo: false);
        Assert.True(rig.Hub.IsAnotherAppActive);

        rig.Board.Writes.Clear();
        rig.Advance(0.1);
        Assert.True(rig.Hub.WriteFrame(Solid(Red)));
        Assert.DoesNotContain("SET:02", rig.Board.Tokens());

        rig.Advance(GalleonSdHub.ForeignQuietMs / 1000 + 0.5);
        Assert.True(rig.Hub.WriteFrame(Solid(Red)));
        Assert.Contains($"GET:{GalleonSdProtocol.PropMode:X2}", rig.Board.Tokens());
        Assert.Contains("SET:02", rig.Board.Tokens());
        Assert.False(rig.Hub.IsAnotherAppActive);
    }

    [Fact]
    public void Without_another_app_live_resumes_on_the_next_frame_after_save_is_turned_off()
    {
        var rig = new Rig();
        rig.Settle(Solid(Blue));
        Assert.False(rig.Hub.IsAnotherAppActive);

        rig.Hub.SetSavedToDevice(false, undo: false);

        rig.Board.Writes.Clear();
        rig.Advance(0.1);
        Assert.True(rig.Hub.WriteFrame(Solid(Red)));
        Assert.Contains("SET:02", rig.Board.Tokens());
        Assert.Contains("WRITE:h0", rig.Board.Tokens());
    }

    [Fact]
    public void Another_app_seen_while_saved_steps_the_dials_aside_only_until_quiet_with_no_keyboard_mode_write()
    {
        var rig = new Rig();
        var dialsHid = new FakeLampArrayHid();
        using var dials = Dials(rig, dialsHid);
        var foreign = new byte[GalleonSdProtocol.WireLength];
        foreign[2] = 0x01;
        foreign[3] = GalleonSdProtocol.CmdGet;
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        rig.Advance(5.1);
        rig.Board.InjectReply(foreign);
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.NotEmpty(OnboardWrites(rig));
        Assert.True(rig.Hub.IsAnotherAppActive);

        rig.Advance(1);
        var before = DialRanges(dialsHid);
        Assert.True(dials.WriteFrame(DialFrame(50)));
        Assert.Equal(before, DialRanges(dialsHid));

        rig.Board.Writes.Clear();
        rig.Advance(GalleonSdHub.ForeignQuietMs / 1000 + 0.5);
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.False(rig.Hub.IsAnotherAppActive);
        Assert.DoesNotContain(rig.Board.Tokens(), t => t.StartsWith("SET:", StringComparison.Ordinal) || t.StartsWith("GET:", StringComparison.Ordinal));

        rig.Advance(1);
        Assert.True(dials.WriteFrame(DialFrame(60)));
        Assert.True(DialRanges(dialsHid) > before);
    }

    [Fact]
    public void Turning_save_on_while_another_app_is_talking_keeps_the_dials_aside_until_quiet()
    {
        var rig = new Rig();
        var dialsHid = new FakeLampArrayHid();
        using var dials = Dials(rig, dialsHid);
        var foreign = new byte[GalleonSdProtocol.WireLength];
        foreign[2] = 0x01;
        foreign[3] = GalleonSdProtocol.CmdGet;
        Assert.True(rig.Hub.WriteFrame(Solid(Red)));
        rig.Board.InjectReply(foreign);
        Assert.True(rig.Hub.WriteFrame(Solid(Red)));
        Assert.True(rig.Hub.IsAnotherAppActive);

        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.True(rig.Hub.IsAnotherAppActive);
        rig.Advance(1);
        var before = DialRanges(dialsHid);
        Assert.True(dials.WriteFrame(DialFrame(50)));
        Assert.Equal(before, DialRanges(dialsHid));

        rig.Advance(GalleonSdHub.ForeignQuietMs / 1000 + 0.5);
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.False(rig.Hub.IsAnotherAppActive);
        rig.Advance(1);
        Assert.True(dials.WriteFrame(DialFrame(60)));
        Assert.True(DialRanges(dialsHid) > before);
    }

    [Fact]
    public void Another_app_still_talking_while_saved_keeps_the_dials_aside()
    {
        var rig = new Rig();
        var foreign = new byte[GalleonSdProtocol.WireLength];
        foreign[2] = 0x01;
        foreign[3] = GalleonSdProtocol.CmdGet;
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        rig.Advance(5.1);
        rig.Board.InjectReply(foreign);
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.True(rig.Hub.IsAnotherAppActive);

        for (var i = 0; i < 4; i++)
        {
            rig.Advance(2);
            rig.Board.InjectReply(foreign);
            rig.Hub.SetSavedToDevice(true, Solid(Blue));
            Assert.True(rig.Hub.IsAnotherAppActive);
        }
    }

    // ---- save still ----

    private static int Transactions(Rig rig) => rig.Board.Tokens().Count(t => t == "GET:6E");

    // Many dull colors a few keys each, and one bright red on more keys than any of them.
    private static RgbColor[] AccentFrame()
    {
        var f = new RgbColor[GalleonSdProtocol.LedCount];
        for (var i = 0; i < f.Length; i++) f[i] = new RgbColor((byte)(60 + ((i % 40) * 2)), (byte)(40 + (i % 13)), 30);
        for (var i = 0; i < 8; i++) f[i * 15] = Red;
        return f;
    }

    private static RgbColor[] Wave(int step)
    {
        var f = new RgbColor[GalleonSdProtocol.LedCount];
        for (var i = 0; i < f.Length; i++) f[i] = new RgbColor((byte)((i * 9 + step * 17) % 256), (byte)((i * 5 + step * 3) % 256), (byte)(255 - ((i * 7) % 200)));
        return f;
    }

    // Saving on with an animated effect: what the writer does once the hub reports animated.
    private static void StreamLive(Rig rig, RgbColor[] frame, bool lookAnimates = true)
    {
        rig.Hub.FallBackToLive();
        rig.Hub.NoteLiveFrame(frame, lookAnimates);
        rig.Hub.WriteFrame(frame);
    }

    private static Rig AnimatedRig()
    {
        var rig = new Rig();
        Animate(rig, 18);
        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
        return rig;
    }

    [Fact]
    public void Still_reduction_keeps_the_most_common_original_color_of_each_group_and_the_saved_colors_reduction_is_unchanged()
    {
        var frame = AccentFrame();

        var mean = GalleonSdOnboardCodec.Quantize(frame);
        var common = GalleonSdOnboardCodec.Quantize(frame, keepCommon: true);

        Assert.Equal(GalleonSdOnboardCodec.MaxLayers, common.Count);
        var originals = frame.ToHashSet();
        Assert.All(common, l => Assert.Contains(l.Color, originals));
        Assert.Contains(common, l => l.Color == Red);
        Assert.DoesNotContain(mean, l => l.Color == Red);
        Assert.Equal(mean.SelectMany(l => l.Keys).OrderBy(k => k), common.SelectMany(l => l.Keys).OrderBy(k => k));
        Assert.Equal(common.Select(l => (l.Color, l.Keys)), GalleonSdOnboardCodec.Quantize(frame, keepCommon: true).Select(l => (l.Color, l.Keys)), new LayerComparer());

        var few = new RgbColor[GalleonSdProtocol.LedCount];
        for (var i = 0; i < few.Length; i++) few[i] = new RgbColor((byte)(10 + (i % 8) * 30), 20, 30);
        Assert.Equal(GalleonSdOnboardCodec.Quantize(few).Select(l => (l.Color, l.Keys)), GalleonSdOnboardCodec.Quantize(few, keepCommon: true).Select(l => (l.Color, l.Keys)), new LayerComparer());
    }

    [Fact]
    public void An_animated_effect_streams_live_and_writes_nothing_on_its_own()
    {
        var rig = AnimatedRig();
        var before = Transactions(rig);
        rig.Board.Modes.Clear();

        for (var i = 0; i < 60; i++)
        {
            StreamLive(rig, Wave(i));
            rig.Advance(1);
        }

        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
        Assert.Equal(before, Transactions(rig));
        Assert.Equal("02", rig.Board.Modes[^1]);
        Assert.Contains(GalleonSdProtocol.DirectResource, rig.Board.Written);
    }

    [Fact]
    public void Saving_a_still_writes_the_previewed_layers_in_one_transaction_then_live_streaming_resumes()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        var before = Transactions(rig);

        var capture = rig.Hub.CaptureStill(out var error);
        Assert.Equal(GalleonStillCaptureError.None, error);
        Assert.NotNull(capture);
        Assert.Equal(GalleonSdOnboardCodec.Quantize(AccentFrame(), keepCommon: true).Select(l => (l.Color, l.Keys)), capture!.Layers.Select(l => (l.Color, l.Keys)), new LayerComparer());

        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(capture.Token));

        Assert.Equal(before + 1, Transactions(rig));
        Assert.Equal("01", rig.Board.Modes[^1]);
        var stored = rig.Record!.Owned.Select(o => Convert.FromBase64String(o.BodyB64)).ToList();
        var expected = capture.Layers.Select(GalleonSdOnboardCodec.BuildLayerBody).ToList();
        Assert.Equal(expected.Count, stored.Count);
        Assert.All(expected, body => Assert.Contains(stored, b => b.SequenceEqual(body)));
        Assert.All(rig.Record.Owned, o => Assert.True(rig.Board.Store[(ushort)o.Id].AsSpan().SequenceEqual(Convert.FromBase64String(o.BodyB64))));

        for (var i = 0; i < 20; i++)
        {
            rig.Advance(1);
            StreamLive(rig, Wave(i));
        }
        Assert.Equal(before + 1, Transactions(rig));
        Assert.Equal("02", rig.Board.Modes[^1]);
        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
    }

    [Fact]
    public void A_used_token_is_expired_and_saving_the_same_colors_again_writes_nothing()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        var first = rig.Hub.CaptureStill(out _)!;
        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(first.Token));
        var after = Transactions(rig);

        Assert.Equal(GalleonStillSaveResult.Expired, rig.Hub.SaveStill(first.Token));
        Assert.Equal(GalleonStillSaveResult.Expired, rig.Hub.SaveStill("not-a-token"));

        rig.Advance(1);
        StreamLive(rig, AccentFrame());
        var again = rig.Hub.CaptureStill(out _)!;
        Assert.Equal(GalleonStillSaveResult.Unchanged, rig.Hub.SaveStill(again.Token));
        Assert.Equal(after, Transactions(rig));
    }

    [Fact]
    public void A_second_save_while_one_is_writing_is_refused_as_busy()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        var capture = rig.Hub.CaptureStill(out _)!;
        GalleonStillSaveResult? inner = null;
        rig.Board.OnAnyWrite = () =>
        {
            if (inner is null) inner = rig.Hub.SaveStill(capture.Token);
        };

        Assert.True(rig.Hub.StillSaveInProgress == false);
        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(capture.Token));
        Assert.Equal(GalleonStillSaveResult.Busy, inner);
        Assert.False(rig.Hub.StillSaveInProgress);
    }

    [Fact]
    public void A_failed_still_write_reports_failure_restores_hardware_mode_and_keeps_the_animated_state()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        var capture = rig.Hub.CaptureStill(out _)!;
        rig.Board.RefuseOpen = (res, n) => res == ListRes;

        Assert.Equal(GalleonStillSaveResult.WriteFailed, rig.Hub.SaveStill(capture.Token));

        Assert.Equal("01", rig.Board.Modes[^1]);
        Assert.Equal(0, rig.Board.StrayCloses);
        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);

        rig.Board.RefuseOpen = null;
        rig.Advance(1);
        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(capture.Token));
    }

    [Fact]
    public void A_hardware_switch_answered_after_its_window_is_waited_out_before_the_still_reads_the_active_profile()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        var capture = rig.Hub.CaptureStill(out _)!;
        rig.Board.QuietAfterHardwareMs = 400;

        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(capture.Token));

        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var refs));
        Assert.All(rig.Record!.Owned, o => Assert.Contains((ushort)o.Id, refs));
    }

    [Fact]
    public void A_create_the_board_answers_slowly_is_waited_for_and_the_still_is_saved()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        var capture = rig.Hub.CaptureStill(out _)!;
        rig.Board.QuietAfterCreate = _ => 500;
        // Log timing: a create takes the board about half a second, other steps a few tens of ms.
        rig.Board.OnAnyWrite = () => rig.Clock += (long)((rig.Board.Writes[^1][3] == GalleonSdProtocol.CmdCreate ? 0.5 : 0.03) * Stopwatch.Frequency);
        var start = rig.Clock;

        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(capture.Token));

        Assert.True((rig.Clock - start) / (double)Stopwatch.Frequency > 6, "the still outlasts the saved-colors budget");

        Assert.Equal(capture.Layers.Count, rig.Record!.Owned.Count);
        Assert.All(rig.Record.Owned, o => Assert.True(rig.Board.Store[(ushort)o.Id].AsSpan().SequenceEqual(Convert.FromBase64String(o.BodyB64))));
        Assert.False(rig.Record.TailPending);
    }

    [Fact]
    public void A_saved_colors_create_keeps_the_short_reply_wait()
    {
        var rig = new Rig();
        rig.Board.QuietAfterCreate = _ => 500;

        rig.Settle(Solid(Blue));

        Assert.Single(rig.Board.Tokens(), t => t.StartsWith("CREATE:", StringComparison.Ordinal));
        Assert.DoesNotContain("WRITE:h1", rig.Board.Tokens());
    }

    [Fact]
    public void A_still_whose_layer_write_the_transport_refuses_removes_the_layer_it_created()
    {
        var rig = AnimatedRig();
        StreamLive(rig, Solid(Blue));
        var capture = rig.Hub.CaptureStill(out _)!;
        rig.Board.RefuseContinuationWrite = true;
        rig.Board.Writes.Clear();

        Assert.Equal(GalleonStillSaveResult.WriteFailed, rig.Hub.SaveStill(capture.Token));

        var created = Assert.Single(rig.Board.Tokens(), t => t.StartsWith("CREATE:", StringComparison.Ordinal));
        Assert.False(rig.Board.Store.ContainsKey(Convert.ToUInt16(created[7..], 16)));
        Assert.Empty(rig.Record!.Owned);
    }

    [Fact]
    public void A_still_that_fails_after_a_good_one_keeps_the_good_one_and_removes_only_what_it_created()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(rig.Hub.CaptureStill(out _)!.Token));
        var good = rig.Record!.Owned.ToDictionary(o => (ushort)o.Id, o => o.BodyB64);
        var goodList = rig.Board.Store[ListRes].ToArray();

        rig.Advance(1);
        StreamLive(rig, Split(Red, Blue));
        var second = rig.Hub.CaptureStill(out _)!;
        var createsBefore = rig.Board.Creates;
        rig.Board.QuietAfterCreate = n => n == createsBefore + 2 ? 2000 : 0;
        rig.Board.Writes.Clear();

        Assert.Equal(GalleonStillSaveResult.WriteFailed, rig.Hub.SaveStill(second.Token));

        var attempted = rig.Board.Tokens().Where(t => t.StartsWith("CREATE:", StringComparison.Ordinal)).Select(t => Convert.ToUInt16(t[7..], 16)).ToList();
        Assert.Equal(2, attempted.Count);
        Assert.Equal(goodList, rig.Board.Store[ListRes]);
        Assert.Equal(good.Keys.OrderBy(k => k), rig.Record!.Owned.Select(o => (ushort)o.Id).OrderBy(k => k));
        Assert.All(good, g => Assert.Equal(g.Value, Convert.ToBase64String(rig.Board.Store[g.Key])));
        Assert.All(attempted, id => Assert.False(rig.Board.Store.ContainsKey(id)));
        Assert.Equal(0, rig.Board.DeletedWhileReferenced);
        Assert.Equal("01", rig.Board.Modes[^1]);

        rig.Board.QuietAfterCreate = null;
        rig.Advance(2);
        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(second.Token));
        Assert.True(GalleonSdOnboardCodec.TryParseLayerList(rig.Board.Store[ListRes], out var refs));
        Assert.DoesNotContain(refs, r => good.ContainsKey(r));
        Assert.All(good.Keys, id => Assert.False(rig.Board.Store.ContainsKey(id)));
        Assert.Equal(0, rig.Board.DeletedWhileReferenced);
    }

    [Fact]
    public void A_capture_is_refused_with_no_live_frame_a_stale_one_or_an_all_off_one()
    {
        var rig = new Rig();
        Assert.Null(rig.Hub.CaptureStill(out var error));
        Assert.Equal(GalleonStillCaptureError.NotLive, error);

        rig = AnimatedRig();
        StreamLive(rig, Solid(new RgbColor(2, 1, 0)));
        Assert.Null(rig.Hub.CaptureStill(out error));
        Assert.Equal(GalleonStillCaptureError.AllOff, error);

        StreamLive(rig, AccentFrame());
        rig.Advance(2);
        Assert.Null(rig.Hub.CaptureStill(out error));
        Assert.Equal(GalleonStillCaptureError.NotLive, error);
        Assert.Equal(0, Transactions(rig));
    }

    [Fact]
    public void A_static_look_that_holds_still_returns_to_saved_colors_and_is_written_on_the_usual_debounce()
    {
        var rig = AnimatedRig();
        StreamLive(rig, Wave(1), lookAnimates: false);
        rig.Advance(1);
        StreamLive(rig, Solid(Blue), lookAnimates: false);
        rig.Advance(2.9);
        StreamLive(rig, Solid(Blue), lookAnimates: false);
        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);

        rig.Advance(0.2);
        StreamLive(rig, Solid(Blue), lookAnimates: false);
        Assert.Null(rig.Hub.SavedBlockedReason);
        Assert.Equal(0, Transactions(rig));

        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.Equal(1, Transactions(rig));
        Assert.Equal("01", rig.Board.Modes[^1]);
    }

    [Fact]
    public void A_capture_during_a_lock_blackout_through_the_writer_is_refused_and_the_stored_still_stays()
    {
        var rig = new Rig();
        using var engine = new LightingEngine { FrameIntervalMs = 5 };
        var provider = new GalleonSdLightingDeviceProvider(rig.Hub, rig.Store, new Np50IdentifyTracker());
        engine.UpdateDevices(provider.BuildFrames(0).ToArray());
        var effect = new StepEffect();
        engine.SetEffect(effect);
        var writer = new GalleonSdLightingFrameWriter(engine, rig.Hub, rig.Store, new Np50IdentifyTracker());
        rig.Store.Update(s => s.Devices.SaveToDeviceLightingDevices = new List<string> { rig.Hub.Attached!.DeviceId });

        for (var i = 0; i < 18; i++)
        {
            effect.Step++;
            var seen = Snapshot(engine);
            WaitFor(() => !Snapshot(engine).SequenceEqual(seen));
            writer.Tick();
            rig.Advance(1);
        }
        writer.Tick();
        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
        writer.Tick();
        Assert.Contains("02", rig.Board.Modes);

        var capture = rig.Hub.CaptureStill(out var error);
        Assert.Equal(GalleonStillCaptureError.None, error);
        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(capture!.Token));
        var owned = rig.Record!.Owned.Select(o => (ushort)o.Id).ToArray();
        var writes = Transactions(rig);

        engine.SetBlackout(true);
        Assert.True(engine.WaitForBlackout(TimeSpan.FromSeconds(5)));
        WaitFor(() => !Lit(engine));
        for (var i = 0; i < 3; i++)
        {
            writer.Tick();
            rig.Advance(1);
        }
        writer.Tick();

        Assert.Null(rig.Hub.CaptureStill(out error));
        Assert.Equal(GalleonStillCaptureError.NotLive, error);
        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
        Assert.Equal(writes, Transactions(rig));
        Assert.All(owned, id => Assert.True(rig.Board.Store.ContainsKey(id)));
    }

    [Fact]
    public void A_known_animated_look_streams_live_on_the_first_tick_and_stays_live_when_it_pauses()
    {
        var rig = new Rig();
        using var engine = new LightingEngine { FrameIntervalMs = 5 };
        var provider = new GalleonSdLightingDeviceProvider(rig.Hub, rig.Store, new Np50IdentifyTracker());
        engine.UpdateDevices(provider.BuildFrames(0).ToArray());
        var effect = new StepEffect("plasma");
        engine.SetEffect(effect);
        var writer = new GalleonSdLightingFrameWriter(engine, rig.Hub, rig.Store, new Np50IdentifyTracker());
        rig.Store.Update(s => s.Devices.SaveToDeviceLightingDevices = new List<string> { rig.Hub.Attached!.DeviceId });
        WaitFor(() => Lit(engine));

        writer.Tick();

        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
        Assert.Equal("02", rig.Board.Modes[^1]);
        for (var i = 0; i < 20; i++)
        {
            writer.Tick();
            rig.Advance(1);
        }
        writer.Tick();

        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
        Assert.Equal("02", rig.Board.Modes[^1]);
        Assert.Equal(0, Transactions(rig));
    }

    private static byte[] Snapshot(LightingEngine engine) => engine.Devices.SelectMany(d => d.LedBytes.ToArray()).ToArray();

    private sealed class StepEffect : IEffect
    {
        public StepEffect(string name = "step") => Name = name;
        public volatile int Step;
        public string Name { get; }
        public void RenderFrame(CanvasBuffer canvas, double tickMs) => canvas.Fill((byte)(40 + (Step * 23 % 200)), (byte)(Step * 11 % 256), 200);
        public void Dispose() { }
    }

    [Fact]
    public void A_paused_animated_look_keeps_streaming_live_and_never_overwrites_the_still()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(rig.Hub.CaptureStill(out _)!.Token));
        var after = Transactions(rig);

        foreach (var paused in new[] { Solid(new RgbColor(0, 0, 0)), Solid(Blue) })
        {
            for (var i = 0; i < 30; i++)
            {
                StreamLive(rig, paused);
                rig.Advance(1);
            }
        }

        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
        Assert.Equal(after, Transactions(rig));
    }

    [Fact]
    public void A_save_after_the_look_turned_static_is_refused_and_writes_nothing()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        var capture = rig.Hub.CaptureStill(out _)!;
        rig.Hub.EndAnimated();

        Assert.Equal(GalleonStillSaveResult.NotLive, rig.Hub.SaveStill(capture.Token));
        Assert.Equal(0, Transactions(rig));
    }

    [Fact]
    public void Unplugging_forgets_the_preview()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        var capture = rig.Hub.CaptureStill(out _)!;

        rig.Hub.Reconcile(false);
        rig.Hub.Reconcile(true);
        rig.Hub.MarkAnimated();

        Assert.NotEqual(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(capture.Token));
        Assert.Equal(0, Transactions(rig));
    }

    [Fact]
    public void Turning_saving_off_undoes_a_still_saved_when_saving_began_straight_into_a_live_look()
    {
        var rig = new Rig();
        rig.Hub.SetSavedToDevice(false);
        rig.Hub.MarkAnimated();
        StreamLive(rig, AccentFrame());
        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(rig.Hub.CaptureStill(out _)!.Token));
        var owned = rig.Record!.Owned.Select(o => (ushort)o.Id).ToArray();
        Assert.NotEmpty(owned);

        rig.Advance(1);
        rig.Hub.SetSavedToDevice(false);

        Assert.All(owned, id => Assert.False(rig.Board.Store.ContainsKey(id)));
        Assert.Empty(rig.Record!.Owned);

        rig.Hub.MarkAnimated();
        StreamLive(rig, AccentFrame());
        Assert.Equal(GalleonStillSaveResult.Saved, rig.Hub.SaveStill(rig.Hub.CaptureStill(out _)!.Token));
        Assert.NotEmpty(rig.Record!.Owned);
    }

    [Fact]
    public void Only_the_keyboard_card_offers_a_still()
    {
        var store = new InMemoryConfigStore();
        var rig = new Rig();
        var cards = GalleonSdLightingDeviceProvider.BuildCards(rig.Hub.Attached!, store.Load());
        Assert.All(cards, c => Assert.True(c.SaveStillSupported));
        Assert.True(GalleonSdLightingDeviceProvider.IsKeyboardId(rig.Hub.Attached!.DeviceId));
        Assert.False(GalleonSdLightingDeviceProvider.IsKeyboardId(GalleonSdProtocol.DialsDeviceIdPrefix + "SN1"));
        Assert.False(GalleonSdLightingDeviceProvider.IsKeyboardId("corsair-link:abc"));
        Assert.False(new Nexus.Service.Models.Devices.LightingDevice().SaveStillSupported);
    }

    [Fact]
    public void The_preview_lists_every_key_with_its_live_and_saved_color()
    {
        var rig = AnimatedRig();
        StreamLive(rig, AccentFrame());
        var capture = rig.Hub.CaptureStill(out _)!;

        var preview = GalleonSdLightingDeviceProvider.BuildStillPreview(capture);

        Assert.Equal(capture.Token, preview.Token);
        Assert.Equal(GalleonSdProtocol.KeyIds.Length, preview.Keys!.Count);
        Assert.Equal(capture.Layers.Count, preview.Colors!.Count);
        Assert.Equal("#ff0000", preview.Keys[0].Live);
        Assert.Equal("#ff0000", preview.Keys[0].Saved);
        Assert.All(preview.Keys, k => Assert.Contains(k.Saved, preview.Colors));
    }

    private static byte[] ForeignReport()
    {
        var foreign = new byte[GalleonSdProtocol.WireLength];
        foreign[2] = 0x01;
        foreign[3] = GalleonSdProtocol.CmdGet;
        return foreign;
    }

    [Fact]
    public void Saved_colors_are_not_written_while_another_app_is_active_and_are_written_once_it_is_quiet()
    {
        var rig = new Rig();
        rig.Board.InjectReply(ForeignReport());
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.True(rig.Hub.IsAnotherAppActive);

        rig.Advance(2);
        rig.Board.InjectReply(ForeignReport());
        rig.Hub.SetSavedToDevice(true, Solid(Blue));

        // Past the debounce, but the last foreign report is still inside the quiet window.
        rig.Advance(3.1);
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.Empty(OnboardWrites(rig));
        Assert.Null(rig.Hub.SavedBlockedReason);

        rig.Advance(GalleonSdHub.ForeignQuietMs / 1000);
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.False(rig.Hub.IsAnotherAppActive);
        Assert.NotEmpty(OnboardWrites(rig));
    }

    [Fact]
    public void A_mode_readback_that_throws_leaves_an_episode_that_the_quiet_window_ends()
    {
        var rig = new Rig();
        Assert.True(rig.Hub.WriteFrame(Solid(Red)));
        rig.Board.InjectReply(ForeignReport());
        Assert.True(rig.Hub.WriteFrame(Solid(Red)));

        rig.Advance(GalleonSdHub.ForeignQuietMs / 1000 + 0.1);
        rig.Board.OnAnyWrite = () => throw new IOException("write failed");
        rig.Hub.WriteFrame(Solid(Red));
        rig.Board.OnAnyWrite = null;
        Assert.True(rig.Hub.IsAnotherAppActive);

        rig.Hub.SetSavedToDevice(true);
        Assert.False(rig.Hub.IsAnotherAppActive);

        rig.Settle(Solid(Blue));
        Assert.NotEmpty(OnboardWrites(rig));
    }

    [Fact]
    public void Turning_saving_off_does_not_undo_while_another_app_is_active_and_undoes_once_it_is_quiet()
    {
        var rig = new Rig();
        rig.Settle(Solid(Blue));
        rig.Board.InjectReply(ForeignReport());
        rig.Hub.SetSavedToDevice(true, Solid(Blue));
        Assert.True(rig.Hub.IsAnotherAppActive);
        rig.Board.Written.Clear();

        rig.Hub.SetSavedToDevice(false);
        Assert.Empty(OnboardWrites(rig));

        rig.Advance(GalleonSdHub.ForeignQuietMs / 1000 + 0.5);
        rig.Hub.SetSavedToDevice(false);
        Assert.NotEmpty(OnboardWrites(rig));
    }
}
