using System;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.AsiahorseUmbra;

public enum UmbraRestartResult
{
    Reconnected,
    Busy,
    NoDevice,
    TimedOut,
}

public sealed class UmbraHub : IDisposable
{
    private const int ConnectReadTimeoutMs = 1000;
    private const int RequestReadTimeoutMs = 300;
    private const int MaxV1PortRetries = 15;
    // A request skips late replies to earlier timed-out requests, up to this many reads.
    private const int MaxReplyReads = 8;

    private enum ReplyStatus
    {
        Ok,
        Timeout,
        Gone,
    }

    private readonly object _lock = new();
    private readonly Action<string> _infoLog;
    private IHidDevice? _device;
    private bool _disposed;
    private TaskCompletionSource<bool>? _reconnect;
    private int _rejectedModel = -1;
    private int _v1PortRetriesLeft;
    private string? _lastConnectFailure;

    private volatile bool _isConnected;
    private volatile bool _isRestarting;
    private volatile int _productId;
    private volatile UmbraSnapshot _snapshot = UmbraSnapshot.Empty;
    private long _connectEpoch;

    public UmbraHub(Action<string>? infoLog = null)
    {
        _infoLog = infoLog ?? ServiceLog.Info;
    }

    public bool IsConnected => _isConnected;

    // True from the restart write until the device re-enumerates and reconnects.
    public bool IsRestarting => _isRestarting;

    // Increments on every successful connect so writers re-assert state after a reconnect.
    public long ConnectEpoch => Interlocked.Read(ref _connectEpoch);

    public int ProductId => _productId;

    public bool SupportsCooling => UmbraProtocol.SupportsCooling(_productId);

    public string ModelName => UmbraProtocol.ModelNameFor(_productId);

    public UmbraSnapshot Snapshot => _snapshot;

    public void Attach(IHidDevice device, int? productId = null)
    {
        lock (_lock)
        {
            _device?.Dispose();
            _device = device;
            _productId = productId is > 0 ? productId.Value : device.ProductId;
        }
    }

    // Reads the device info and the port config; called from the worker thread after Attach.
    public bool Connect()
    {
        lock (_lock)
        {
            if (_device is null)
            {
                return false;
            }
            var infoStatus = Request(UmbraProtocol.EncodeInfoRequest(), UmbraProtocol.CmdInfo, ConnectReadTimeoutMs, out var infoReply, out var infoRaw);
            if (infoStatus != ReplyStatus.Ok)
            {
                LogConnectFailure("info-request", $"status={infoStatus} raw={Convert.ToHexString(infoRaw)}");
                return false;
            }
            var info = UmbraProtocol.DecodeInfo(infoReply);
            if (info is null)
            {
                LogConnectFailure("info-decode", $"raw={Convert.ToHexString(infoReply)}");
                return false;
            }
            if (info.ModelCode != UmbraProtocol.ModelCode)
            {
                if (_rejectedModel != info.ModelCode)
                {
                    _rejectedModel = info.ModelCode;
                    ServiceLog.Warn($"[asiahorse-umbra] unsupported model code {info.ModelCode}, not connecting");
                }
                return false;
            }
            var portStatus = Request(UmbraProtocol.EncodePortConfigRequest(), UmbraProtocol.CmdReadPorts, ConnectReadTimeoutMs, out var portReply, out var portRaw);
            if (portStatus != ReplyStatus.Ok)
            {
                LogConnectFailure("port-request", $"status={portStatus} raw={Convert.ToHexString(portRaw)}");
                return false;
            }
            var config = UmbraProtocol.DecodePortConfig(portReply, ignoreOutOfRangeLedCounts: _productId == UmbraProtocol.ProductIdV1);
            if (config is null)
            {
                LogConnectFailure("port-decode", $"raw={Convert.ToHexString(portReply)}");
                return false;
            }
            _rejectedModel = -1;
            _lastConnectFailure = null;
            _snapshot = new UmbraSnapshot(info.DeviceId, info.Firmware, info.BootMemory, info.SelfCheck, config.Ports, config.BrightnessCap, -1, _productId);
            // The V1 can answer before it finishes detecting LEDs.
            _v1PortRetriesLeft = _productId == UmbraProtocol.ProductIdV1 && _snapshot.TotalLeds() == 0
                ? MaxV1PortRetries : 0;
            _isConnected = true;
            _isRestarting = false;
            Interlocked.Increment(ref _connectEpoch);
            var waiter = _reconnect;
            _reconnect = null;
            waiter?.TrySetResult(true);
            _infoLog($"[asiahorse-umbra] connected pid=0x{_productId:X4} model={info.ModelCode} id={info.DeviceId} fw={info.Firmware} info={Convert.ToHexString(infoReply)} ports={Convert.ToHexString(portReply)}");
            return true;
        }
    }

    private void LogConnectFailure(string step, string detail)
    {
        var msg = $"[asiahorse-umbra] connect failed step={step} pid=0x{_productId:X4} {detail}";
        if (_lastConnectFailure == msg)
        {
            return;
        }
        _lastConnectFailure = msg;
        _infoLog(msg);
    }

    // False only when the device appears gone; a read timeout is not a disconnect.
    public bool PollInfo() => PollInfo(lightingEnabled: false, out _);

    internal bool PollInfo(bool lightingEnabled, out bool portsChanged)
    {
        portsChanged = false;
        lock (_lock)
        {
            if (_device is null)
            {
                return false;
            }
            var status = Request(UmbraProtocol.EncodeInfoRequest(), UmbraProtocol.CmdInfo, RequestReadTimeoutMs, out var reply);
            if (status == ReplyStatus.Gone)
            {
                return false;
            }
            if (status == ReplyStatus.Ok && UmbraProtocol.DecodeInfo(reply) is { } info)
            {
                _snapshot = _snapshot.With(bootMemory: info.BootMemory, selfCheck: info.SelfCheck);
                if (lightingEnabled && _v1PortRetriesLeft > 0 && !_isRestarting)
                {
                    _v1PortRetriesLeft--;
                    portsChanged = RefreshPortsLocked() && _snapshot.TotalLeds() > 0;
                }
            }
            return true;
        }
    }

    public bool SendFrame(byte[] frame)
    {
        lock (_lock)
        {
            return _device is not null && _device.Write(UmbraProtocol.ToReport(frame));
        }
    }

    // Holds the lock across the whole set so a command cannot land between two packets of one frame.
    public bool SendFrames(params byte[][] frames)
    {
        lock (_lock)
        {
            if (_device is null)
            {
                return false;
            }
            foreach (var frame in frames)
            {
                if (!_device.Write(UmbraProtocol.ToReport(frame)))
                {
                    return false;
                }
            }
            return true;
        }
    }

    public bool SetFanSync(bool followMotherboard) => SendFrame(UmbraProtocol.EncodeFanSync(followMotherboard));

    public bool SetFanDuty(int percent)
    {
        var duty = Math.Clamp(percent, 0, 100);
        lock (_lock)
        {
            if (_device is null || !_device.Write(UmbraProtocol.ToReport(UmbraProtocol.EncodeFanDuty(duty))))
            {
                return false;
            }
            _snapshot = _snapshot.With(fanDuty: duty);
            return true;
        }
    }

    // Writes one port setting, then re-reads the config and publishes the device's values.
    internal bool WritePort(int port, UmbraPortField field, int value)
    {
        if (port < 0 || port >= UmbraProtocol.PortCount)
        {
            return false;
        }
        lock (_lock)
        {
            if (_device is null || !_device.Write(UmbraProtocol.ToReport(UmbraProtocol.EncodeSetPort(port, field, value))))
            {
                return false;
            }
            return RefreshPortsLocked();
        }
    }

    public bool RefreshPorts()
    {
        lock (_lock)
        {
            return _device is not null && RefreshPortsLocked();
        }
    }

    private bool RefreshPortsLocked()
    {
        if (Request(UmbraProtocol.EncodePortConfigRequest(), UmbraProtocol.CmdReadPorts, RequestReadTimeoutMs, out var reply) != ReplyStatus.Ok)
        {
            return false;
        }
        var config = UmbraProtocol.DecodePortConfig(reply, ignoreOutOfRangeLedCounts: _productId == UmbraProtocol.ProductIdV1);
        if (config is null)
        {
            return false;
        }
        _snapshot = _snapshot.With(ports: config.Ports);
        if (_v1PortRetriesLeft > 0 && _snapshot.TotalLeds() > 0)
        {
            _v1PortRetriesLeft = 0;
        }
        return true;
    }

    public bool SetBootMemory() => WriteThenRefreshInfo(UmbraProtocol.EncodeBootMemory());

    public bool SetBootFixed() => WriteThenRefreshInfo(UmbraProtocol.EncodeBootFixed());

    public bool SetSelfCheck(bool on) => WriteThenRefreshInfo(UmbraProtocol.EncodeSelfCheck(on));

    private bool WriteThenRefreshInfo(params byte[][] frames)
    {
        lock (_lock)
        {
            if (_device is null)
            {
                return false;
            }
            foreach (var frame in frames)
            {
                if (!_device.Write(UmbraProtocol.ToReport(frame)))
                {
                    return false;
                }
            }
            return PollInfo();
        }
    }

    // Writes the before-frames, then the restart, under one lock, and completes when the re-enumerated device reconnects.
    public async Task<UmbraRestartResult> RestartAsync(TimeSpan timeout, CancellationToken ct, params byte[][] before)
    {
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (_isRestarting)
            {
                return UmbraRestartResult.Busy;
            }
            if (_device is null)
            {
                return UmbraRestartResult.NoDevice;
            }
            // Frames that must land before the restart, written under the same lock as the busy check.
            foreach (var frame in before)
            {
                if (!_device.Write(UmbraProtocol.ToReport(frame)))
                {
                    return UmbraRestartResult.NoDevice;
                }
            }
            if (!_device.Write(UmbraProtocol.ToReport(UmbraProtocol.EncodeRestart())))
            {
                return UmbraRestartResult.NoDevice;
            }
            _reconnect = waiter;
            _isRestarting = true;
        }
        // The restarting state outlives a cancelled caller: it ends on reconnect or when the timeout expires.
        var expiry = waiter.Task.WaitAsync(timeout);
        _ = expiry.ContinueWith(t =>
        {
            if (!t.IsFaulted)
            {
                return;
            }
            ClearRestart(waiter);
        }, TaskScheduler.Default);
        try
        {
            await expiry.WaitAsync(ct).ConfigureAwait(false);
            return UmbraRestartResult.Reconnected;
        }
        catch (TimeoutException)
        {
            ClearRestart(waiter);
            return UmbraRestartResult.TimedOut;
        }
    }

    private void ClearRestart(TaskCompletionSource<bool> waiter)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_reconnect, waiter))
            {
                _reconnect = null;
                _isRestarting = false;
            }
        }
    }

    // The controller holds the last streamed frame forever, so a release first replays a firmware effect.
    // Written and closed under one lock so no stream packet can land after the hand-back.
    public bool ReleaseWithHandBack(byte[][] frames)
    {
        var ok = true;
        lock (_lock)
        {
            if (_device is not null)
            {
                foreach (var frame in frames)
                {
                    if (!_device.Write(UmbraProtocol.ToReport(frame)))
                    {
                        ok = false;
                        break;
                    }
                }
            }
            _isConnected = false;
            _productId = 0;
            _snapshot = UmbraSnapshot.Empty;
            _device?.Dispose();
            _device = null;
        }
        return ok;
    }

    public void Detach()
    {
        lock (_lock)
        {
            _isConnected = false;
            _productId = 0;
            _snapshot = UmbraSnapshot.Empty;
            _device?.Dispose();
            _device = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _isConnected = false;
            _productId = 0;
            _snapshot = UmbraSnapshot.Empty;
            _device?.Dispose();
            _device = null;
        }
    }

    private ReplyStatus Request(byte[] frame, byte cmd, int timeoutMs, out byte[] reply) =>
        Request(frame, cmd, timeoutMs, out reply, out _);

    private ReplyStatus Request(byte[] frame, byte cmd, int timeoutMs, out byte[] reply, out byte[] lastRaw)
    {
        reply = Array.Empty<byte>();
        lastRaw = Array.Empty<byte>();
        if (!_device!.Write(UmbraProtocol.ToReport(frame)))
        {
            return ReplyStatus.Gone;
        }
        var buf = new byte[UmbraProtocol.FrameLength + 1];
        for (var i = 0; i < MaxReplyReads; i++)
        {
            var n = _device.Read(buf, timeoutMs);
            if (n < 0)
            {
                return ReplyStatus.Gone;
            }
            if (n == 0)
            {
                return ReplyStatus.Timeout;
            }
            lastRaw = buf.AsSpan(0, n).ToArray();
            var normalized = UmbraProtocol.Normalize(buf.AsSpan(0, n));
            if (UmbraProtocol.IsReplyTo(normalized, cmd))
            {
                reply = normalized.ToArray();
                return ReplyStatus.Ok;
            }
        }
        return ReplyStatus.Timeout;
    }
}
