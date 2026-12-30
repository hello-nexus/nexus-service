using System;
using System.Diagnostics;
using System.Threading;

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

    // Sender thread only.
    private bool _frameSent;
    private long _lastFrameAt;
    private long _nextFrameAt;

    /// <param name="clock">Stopwatch ticks.</param>
    /// <param name="onWrite">Outcome of every port write, on the sender thread; never called after <see cref="Dispose"/>.</param>
    public NollieSerialSender(INollieLink link, NollieDevice spec, Func<long> clock, Action<TimeSpan> sleep, Action<bool> onWrite)
    {
        _link = link;
        _spec = spec;
        _clock = clock;
        _sleep = sleep;
        _onWrite = onWrite;
        _pending = new byte[NollieProtocol.SerialPacketCapacity(spec)];
        _sending = new byte[_pending.Length];
        new Thread(Run) { IsBackground = true, Name = $"nollie-serial {link.Path}" }.Start();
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

    private void Run()
    {
        while (true)
        {
            int length;
            int firstChannelLeds;
            lock (_gate)
            {
                while (!_hasPending && !_stopped) Monitor.Wait(_gate);
                if (_stopped) return;
                (_pending, _sending) = (_sending, _pending);
                length = _pendingLength;
                firstChannelLeds = _pendingFirstChannelLeds;
                _hasPending = false;
            }
            Send(length, firstChannelLeds);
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
            var ok = _link.Write(_sending.AsSpan(0, length));
            if (_stopped) return;
            _onWrite(ok);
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
