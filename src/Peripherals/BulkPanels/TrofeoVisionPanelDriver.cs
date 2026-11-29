using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.JpegPanels;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Thermalright Trofeo Vision 9.16 (see <see cref="TrofeoVisionProtocol"/>). Brightness and
/// rotation are not device commands; the vendor app bakes both into the JPEG, so rotation is
/// the panel's software orientation and there is no brightness control here.
/// </summary>
public sealed class TrofeoVisionPanelDriver : IBulkPanelDriver
{
    private const int InitAttempts = 3;
    private const int InitReplyTimeoutMs = 1000;
    private const int AckTimeoutMs = 500;

    /// <summary>JPEG quality the vendor app encodes at.</summary>
    private const int JpegQuality = 95;

    private readonly byte[] _write = new byte[TrofeoVisionProtocol.WriteSize];
    private readonly byte[] _reply = new byte[TrofeoVisionProtocol.PacketSize];
    private BgraJpegEncoder? _jpeg;
    private bool _ackOwed;

    public string HandlerId => "thermalright-trofeo-vision";
    public string Name => "Thermalright Trofeo Vision 9.16";
    public int VendorId => TrofeoVisionProtocol.VendorId;
    public IReadOnlyList<int> ProductIds { get; } = new[] { TrofeoVisionProtocol.ProductId };
    public string Surface => Models.Panel.PanelSurfaces.LcdWide;
    public int Fps => 30;
    public byte WritePipeId => TrofeoVisionProtocol.WritePipe;
    public byte ReadPipeId => TrofeoVisionProtocol.ReadPipe;
    public bool NeedsHidChannel => false;
    public bool RenegotiateOnRejectedFrames => true;

    public (int Width, int Height)? Connect(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        _ackOwed = false;
        var request = TrofeoVisionProtocol.EncodeInitRequest();
        for (int attempt = 0; attempt < InitAttempts; attempt++)
        {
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
        // A frame whose ack never came may still be acknowledged late; that ack must not be
        // taken for the next frame's, so it is read out first.
        if (_ackOwed)
        {
            _ackOwed = !WaitForAck(pipe);
            if (_ackOwed)
            {
                return false;
            }
        }

        var jpeg = _jpeg.Encode(bgra);
        int count = TrofeoVisionProtocol.PacketCount(jpeg.Length);
        for (int first = 0; first < count; first += TrofeoVisionProtocol.PacketsPerWrite)
        {
            int length = TrofeoVisionProtocol.EncodeWrite(jpeg, count, first, _write);
            if (!pipe.Write(_write.AsSpan(0, length)))
            {
                // A stalled endpoint refuses every later write until it is reset.
                pipe.ClearHalt(WritePipeId);
                return false;
            }
        }
        _ackOwed = !WaitForAck(pipe);
        return !_ackOwed;
    }

    public void Disconnect(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        _jpeg?.Dispose();
        _jpeg = null;
        _ackOwed = false;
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
