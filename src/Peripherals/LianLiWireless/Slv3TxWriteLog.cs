using System;
using System.Globalization;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Diagnostic only. Remembers what the TX dongle did lately (write results per second, the last write error, the last
/// reply bytes read from it, its resets) so a wedge line can say whether the TX side looked healthy. Nothing reads
/// this to decide behavior. Its lock is a leaf: nothing is called while it is held.
/// </summary>
internal sealed class Slv3TxWriteLog
{
    internal const int WindowSeconds = 10;
    private const int Buckets = 16;
    private const int ReplyKeepBytes = 16;

    private readonly object _gate = new();
    private readonly long[] _second = new long[Buckets];
    private readonly int[] _ok = new int[Buckets];
    private readonly int[] _fail = new int[Buckets];
    private int _lastError;
    private long _lastErrorMs = -1;
    private byte[] _lastReply = Array.Empty<byte>();
    private long _lastReplyMs = -1;
    private long _lastResetMs = -1;
    private int _resets;
    private long _lastOpenMs = -1;
    private int _opens;
    private uint _clock;
    private long _clockMs = -1;

    /// <summary>One USB frame write to the TX; <paramref name="error"/> is the OS error of a failed one, 0 when unknown.</summary>
    internal void NoteWrite(long nowMs, bool ok, int error)
    {
        lock (_gate)
        {
            var s = nowMs / 1000;
            var i = (int)(s % Buckets);
            if (_second[i] != s)
            {
                _second[i] = s;
                _ok[i] = 0;
                _fail[i] = 0;
            }
            if (ok)
            {
                _ok[i]++;
                return;
            }
            _fail[i]++;
            _lastError = error;
            _lastErrorMs = nowMs;
        }
    }

    /// <summary>The TX answered a read; only its first bytes are kept.</summary>
    internal void NoteReply(long nowMs, ReadOnlySpan<byte> reply)
    {
        lock (_gate)
        {
            _lastReply = reply[..Math.Min(reply.Length, ReplyKeepBytes)].ToArray();
            _lastReplyMs = nowMs;
            if (Slv3Protocol.TryParseGetMac(reply, out _, out var clock, out _))
            {
                _clock = clock;
                _clockMs = nowMs;
            }
        }
    }

    /// <summary>The TX was opened or reopened.</summary>
    internal void NoteOpen(long nowMs)
    {
        lock (_gate)
        {
            _lastOpenMs = nowMs;
            _opens++;
        }
    }

    /// <summary>The TX's own clock in ticks, from its last <see cref="Slv3Protocol.TryParseGetMac"/> reply, and how long ago it was opened.</summary>
    internal string DescribeClock(long nowMs)
    {
        var inv = CultureInfo.InvariantCulture;
        lock (_gate)
        {
            var clock = _clockMs < 0 ? "none" : string.Create(inv, $"{_clock} ticks read {nowMs - _clockMs} ms ago");
            var open = _lastOpenMs < 0 ? "never" : string.Create(inv, $"{nowMs - _lastOpenMs} ms ago");
            return string.Create(inv, $"tx clock={clock}, tx opened={open} opens={_opens}");
        }
    }

    /// <summary>A TX reset (the RX-written UsbResetAnother or a port cycle) went out.</summary>
    internal void NoteReset(long nowMs)
    {
        lock (_gate)
        {
            _lastResetMs = nowMs;
            _resets++;
        }
    }

    internal string Describe(long nowMs)
    {
        var inv = CultureInfo.InvariantCulture;
        lock (_gate)
        {
            var now = nowMs / 1000;
            var ok = 0;
            var fail = 0;
            for (var k = 0; k < WindowSeconds; k++)
            {
                var s = now - k;
                var i = (int)(((s % Buckets) + Buckets) % Buckets);
                if (s >= 0 && _second[i] == s)
                {
                    ok += _ok[i];
                    fail += _fail[i];
                }
            }
            var error = _lastErrorMs < 0 ? "none" : string.Create(inv, $"{_lastError} {nowMs - _lastErrorMs} ms ago");
            var reply = _lastReplyMs < 0 ? "none" : string.Create(inv, $"{Convert.ToHexString(_lastReply)} {nowMs - _lastReplyMs} ms ago");
            var reset = _lastResetMs < 0 ? "never" : string.Create(inv, $"{nowMs - _lastResetMs} ms ago");
            return string.Create(inv, $"tx writes {WindowSeconds}s ok={ok} fail={fail} lastError={error}, tx reply={reply}, tx reset={reset} resets={_resets}");
        }
    }
}
