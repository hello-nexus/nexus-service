using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.JpegPanels;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Thermalright Trofeo Vision 9.16 (see <see cref="TrofeoVisionProtocol"/>). The vendor app bakes
/// brightness and rotation into the JPEG, so rotation is the panel's software orientation and
/// there is no brightness control.
/// </summary>
public sealed class TrofeoVisionPanelDriver : IBulkPanelDriver
{
    public const string Id = "thermalright-trofeo-vision";

    private const int InitAttempts = 3;
    private const int InitReplyTimeoutMs = 1000;
    private const int AckTimeoutMs = 500;

    /// <summary>Quality the vendor app encodes at.</summary>
    private const int JpegQuality = 95;

    /// <summary>The vendor app resends an unchanged frame at about this cadence.</summary>
    private const int ResendMs = 200;

    /// <summary>Stale replies read out before a new exchange; bounded so a chatty pipe cannot hold the hub.</summary>
    private const int MaxDrainReads = 8;
    private const int DrainReadMs = 5;

    /// <summary>The transport only counts failed frames toward re-running the handshake; on static content only resends fail, so the driver counts those itself.</summary>
    private const int ResendFailuresBeforeReinit = 3;
    private const long ReinitGapMs = 5_000;

    private readonly byte[] _write = new byte[TrofeoVisionProtocol.WriteSize];
    private readonly byte[] _reply = new byte[TrofeoVisionProtocol.PacketSize];
    private BgraJpegEncoder? _jpeg;
    private byte[] _last = Array.Empty<byte>();
    private int _lastLength;
    private bool _drainFirst;
    private int _failedResends;
    private long _lastReinitMs;

    public string HandlerId => Id;
    public string Name => "Thermalright Trofeo Vision 9.16";
    public int VendorId => TrofeoVisionProtocol.VendorId;
    public IReadOnlyList<int> ProductIds { get; } = new[] { TrofeoVisionProtocol.ProductId };

    /// <summary>A standalone bar screen that carries a page of widgets, like the Universal Screen 8.8, not one cooler tile.</summary>
    public string Surface => Models.Panel.PanelSurfaces.Monitor;

    /// <summary>Density from the reported size and the physical diagonal; the monitor surface's desk-monitor estimate is far off for a bar.</summary>
    public double? Dpi => 216;

    public int KeepaliveMs => ResendMs;

    public int Fps => 30;
    public byte WritePipeId => TrofeoVisionProtocol.WritePipe;
    public byte ReadPipeId => TrofeoVisionProtocol.ReadPipe;
    public bool NeedsHidChannel => false;
    public bool RenegotiateOnRejectedFrames => true;

    public (int Width, int Height)? Connect(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        _drainFirst = false;
        var request = TrofeoVisionProtocol.EncodeInitRequest();
        for (int attempt = 0; attempt < InitAttempts; attempt++)
        {
            // A late ack from an earlier session would read as the init reply.
            Drain(pipe);
            if (!pipe.Write(request))
            {
                return null;
            }
            int read = pipe.Read(_reply, InitReplyTimeoutMs);
            if (read < 0)
            {
                return null;
            }
            if (TrofeoVisionProtocol.DecodeReportedSize(_reply.AsSpan(0, read)) is not { } reported)
            {
                continue;
            }
            ServiceLog.Info(
                $"[{HandlerId}] panel reports {reported.Width}x{reported.Height}; streaming "
                + $"{TrofeoVisionProtocol.FrameWidth}x{TrofeoVisionProtocol.FrameHeight} like the vendor app");
            _jpeg?.Dispose();
            _jpeg = new BgraJpegEncoder(TrofeoVisionProtocol.FrameWidth, TrofeoVisionProtocol.FrameHeight, JpegQuality);
            return (TrofeoVisionProtocol.FrameWidth, TrofeoVisionProtocol.FrameHeight);
        }
        ServiceLog.Info($"[{HandlerId}] no device-info reply");
        return null;
    }

    public bool SendFrame(IBulkUsbPipe pipe, IHidDevice? hid, ReadOnlySpan<byte> bgra)
    {
        if (_jpeg is null)
        {
            return false;
        }
        var jpeg = _jpeg.Encode(bgra);
        if (_last.Length < jpeg.Length)
        {
            _last = new byte[jpeg.Length];
        }
        jpeg.CopyTo(_last);
        _lastLength = jpeg.Length;
        return Send(pipe);
    }

    public bool Resend(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        if (_lastLength == 0 || Send(pipe))
        {
            _failedResends = 0;
            return true;
        }
        if (++_failedResends >= ResendFailuresBeforeReinit && Environment.TickCount64 - _lastReinitMs >= ReinitGapMs)
        {
            _failedResends = 0;
            _lastReinitMs = Environment.TickCount64;
            ServiceLog.Warn($"[{HandlerId}] resends keep failing; running the handshake again");
            Connect(pipe, hid);
        }
        return false;
    }

    private bool Send(IBulkUsbPipe pipe)
    {
        // A frame that went unacked may still be acked late; read that out so it is not taken
        // for this frame's ack, and the stream recovers on its own instead of owing it forever.
        if (_drainFirst)
        {
            Drain(pipe);
            _drainFirst = false;
        }

        var jpeg = _last.AsSpan(0, _lastLength);
        int count = TrofeoVisionProtocol.PacketCount(jpeg.Length);
        for (int first = 0; first < count; first += TrofeoVisionProtocol.PacketsPerWrite)
        {
            int length = TrofeoVisionProtocol.EncodeWrite(jpeg, count, first, _write);
            if (!pipe.Write(_write.AsSpan(0, length)))
            {
                // A stalled endpoint refuses every later write until it is reset.
                pipe.ClearHalt(WritePipeId);
                _drainFirst = true;
                return false;
            }
        }
        _drainFirst = !WaitForAck(pipe);
        return !_drainFirst;
    }

    public void Disconnect(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        _jpeg?.Dispose();
        _jpeg = null;
        _lastLength = 0;
        _drainFirst = false;
        _failedResends = 0;
    }

    private void Drain(IBulkUsbPipe pipe)
    {
        for (int i = 0; i < MaxDrainReads && pipe.Read(_reply, DrainReadMs) > 0; i++)
        {
        }
    }

    private bool WaitForAck(IBulkUsbPipe pipe)
    {
        var deadline = Environment.TickCount64 + AckTimeoutMs;
        while (true)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                return false;
            }
            int read = pipe.Read(_reply, (int)remaining);
            if (read < 0)
            {
                return false;
            }
            if (read > 0 && TrofeoVisionProtocol.IsFrameAck(_reply.AsSpan(0, read)))
            {
                return true;
            }
        }
    }
}
