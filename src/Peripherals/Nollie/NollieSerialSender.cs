using System;
using System.Diagnostics;
using System.Threading;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Nollie;

/// <summary>
/// One NollieOS 3 board's frame writer on its own thread, so the pacing wait
/// and a port write that blocks on a stalled board hold up neither the shared
/// Nollie frame writer nor a detach. Holds only the newest frame: one posted
/// while a send is in flight replaces any still waiting.
/// </summary>
internal sealed class NollieSerialSender : IDisposable
{
    private readonly INollieLink _link;
    private readonly NollieDevice _spec;
    private readonly Func<long> _clock;
    private readonly Action<TimeSpan> _sleep;
    private readonly Action<bool> _onWrite;
    private readonly object _gate = new();
    private byte[] _pending;
    private byte[] _sending;
    private int _pendingLength;
    private int _pendingFirstChannelLeds;
    private bool _hasPending;
    private volatile bool _stopped;
    private bool _failureLogged;

    // Sender thread only.
    private bool _frameSent;
    private long _lastFrameAt;
    private long _nextFrameAt;

    /// <param name="clock">Stopwatch ticks.</param>
    /// <param name="onWrite">Outcome of every port write, on the sender thread; never called once <see cref="Dispose"/> has returned.</param>
    /// <param name="startThread">False leaves sending to <see cref="SendPending"/> on the caller's thread.</param>
    public NollieSerialSender(INollieLink link, NollieDevice spec, Func<long> clock, Action<TimeSpan> sleep, Action<bool> onWrite, bool startThread = true)
    {
        _link = link;
        _spec = spec;
        _clock = clock;
        _sleep = sleep;
        _onWrite = onWrite;
        _pending = new byte[NollieProtocol.SerialPacketCapacity(spec)];
        _sending = new byte[_pending.Length];
        if (startThread) new Thread(Run) { IsBackground = true, Name = $"nollie-serial {link.Path}" }.Start();
    }

    /// <summary>Queues a packed frame; returns at once.</summary>
    public void Post(ReadOnlySpan<byte> packet, int firstChannelLeds)
    {
        lock (_gate)
        {
            if (_stopped) return;
            packet.CopyTo(_pending);
            _pendingLength = packet.Length;
            _pendingFirstChannelLeds = firstChannelLeds;
            _hasPending = true;
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>Sends the waiting frame on the caller's thread; false when none waits.</summary>
    internal bool SendPending()
    {
        if (!TryTake(wait: false, out var length, out var firstChannelLeds)) return false;
        SendGuarded(length, firstChannelLeds);
        return true;
    }

    private void Run()
    {
        while (TryTake(wait: true, out var length, out var firstChannelLeds))
            SendGuarded(length, firstChannelLeds);
    }

    private bool TryTake(bool wait, out int length, out int firstChannelLeds)
    {
        lock (_gate)
        {
            while (wait && !_hasPending && !_stopped) Monitor.Wait(_gate);
            length = _pendingLength;
            firstChannelLeds = _pendingFirstChannelLeds;
            if (_stopped || !_hasPending) return false;
            (_pending, _sending) = (_sending, _pending);
            _hasPending = false;
            return true;
        }
    }

    /// <summary>A throw counts as a failed write, so the thread keeps running and the board still reaches its detach.</summary>
    private void SendGuarded(int length, int firstChannelLeds)
    {
        try
        {
            Send(length, firstChannelLeds);
        }
        catch (Exception ex)
        {
            if (!_failureLogged)
            {
                _failureLogged = true;
                ServiceLog.Warn($"[nollie] {_link.Path} send failed ({ex.GetType().Name}: {ex.Message})");
            }
            // A throw from the report itself must not end the thread either.
            try { Report(false); }
            catch { }
        }
    }

    /// <summary>Under the gate, so a <see cref="Dispose"/> that returned has seen the last report.</summary>
    private void Report(bool ok)
    {
        lock (_gate)
        {
            if (!_stopped) _onWrite(ok);
        }
    }

    /// <summary>
    /// Sent twice after a pause, as the board drops the frames that arrive
    /// while it switches back to direct mode, and never before it has clocked
    /// the previous frame out; both per NollieCDCController::SendFrame.
    /// </summary>
    private void Send(int length, int firstChannelLeds)
    {
        var repeat = !_frameSent || ElapsedMs(_lastFrameAt, _clock()) > NollieProtocol.SerialResendAfterMs ? 2 : 1;
        var wireTicks = NollieProtocol.SerialWireTimeMicros(_spec, firstChannelLeds) * Stopwatch.Frequency / 1_000_000;
        for (var i = 0; i < repeat && !_stopped; i++)
        {
            var wait = _nextFrameAt - _clock();
            if (wait > 0) _sleep(TimeSpan.FromSeconds((double)wait / Stopwatch.Frequency));
            _nextFrameAt = _clock() + wireTicks;
            Report(_link.Write(_sending.AsSpan(0, length)));
        }
        _lastFrameAt = _clock();
        _frameSent = true;
    }

    private static long ElapsedMs(long from, long to) => (to - from) * 1000 / Stopwatch.Frequency;

    /// <summary>Stops the thread without waiting for it; disposing the link then fails a write stuck on the port.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _stopped = true;
            Monitor.PulseAll(_gate);
        }
    }
}
