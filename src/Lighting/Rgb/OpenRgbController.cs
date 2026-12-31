using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// TCP client for the bundled OpenRGB daemon, SDK protocol 6 only. One reader
/// task per connection drains everything the daemon sends (replies, an ACK for
/// every packet, controller update broadcasts for every write, device-list and
/// detection notifications); a daemon blocked sending to a client that stops
/// reading stalls its own threads, so nothing here may leave the socket unread.
///
/// Requests run one at a time and complete on their ACK, which the daemon sends
/// after the reply: a request whose reply never comes (an id that vanished)
/// still completes, and an ACK can never leak into the next request. Frame
/// pushes are writes only; a refused one surfaces as <see cref="WriteRejected"/>.
///
/// AOT: pure System.Net.Sockets + ArrayPool, zero reflection.
/// </summary>
public sealed class OpenRgbController : IRgbController, INexusCoolingTransport, IOpenRgbWriteHealthTransport, IOpenRgbDpiTransport
{
    private const string ClientName = "nexus";
    private const uint ClientFlags = OpenRgbProtocol.ClientFlagSupportsRgbController
        | OpenRgbProtocol.ClientFlagSupportsSettingsManager
        | OpenRgbProtocol.ClientFlagRequestLocalClient;
    private const uint MaxPacketSize = 8 * 1024 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    // A request's reply + ACK. The daemon answers from memory, so missing this means its listen thread is wedged.
    internal static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(3);
    // Each holder is bounded by IoTimeout; waiting longer means a queue behind a wedge.
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    private readonly string _host;
    private readonly int _port;
    private readonly Func<string?>? _authTokenProvider;
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    // Handlers run off the reader, so a slow subscriber can never stop the socket
    // draining, and in arrival order, so a STARTED is never handled after its COMPLETE.
    private readonly Channel<Action> _events = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });

    private Session? _session;
    private bool _disposed;
    private bool _oldDaemonLogged;
    // Pushes already queued when the socket drops all fail; only the first is logged.
    private int _pushFailureBurst;
    private static readonly TimeSpan FrameAckPoll = TimeSpan.FromMilliseconds(5);

    /// <summary>Pushes that failed since the last success; a frame dropped by a freeze is not one.</summary>
    internal int PushFailureBurst => Volatile.Read(ref _pushFailureBurst);

    /// <summary>Frames written, or being written, whose ACK has not arrived; zero without a session.</summary>
    internal int UnackedFrameCount => Volatile.Read(ref _session) is { } session ? Volatile.Read(ref session.UnackedFrames) : 0;

    private sealed class Session
    {
        public required TcpClient Tcp { get; init; }
        public required NetworkStream Stream { get; init; }
        public readonly CancellationTokenSource ReaderCts = new();
        public volatile Pending? Pending;
        public volatile bool Closed;
        // Set once the version is negotiated: the daemon reads a packet sent earlier at protocol 0, where the address is a list index.
        public volatile bool Ready;
        /// <summary>Set with the graceful-exit request: later frames are dropped instead of sent.</summary>
        public volatile bool Frozen;
        /// <summary>Set once the graceful-exit request is on the wire: the daemon exits with unread bytes turning into a reset, so nothing else may be sent.</summary>
        public volatile bool ExitRequested;
        /// <summary>Frames written whose ACK has not arrived yet.</summary>
        public int UnackedFrames;
        public bool LocalClient;
    }

    private sealed class Pending
    {
        public required OpenRgbProtocol.PacketId Request { get; init; }
        public required uint Address { get; init; }
        /// <summary>Reply packet expected before the ACK; null for an ACK-only request.</summary>
        public OpenRgbProtocol.PacketId? Reply { get; init; }
        /// <summary>Complete on the reply alone (the version handshake, before the daemon is known to ACK).</summary>
        public bool ReplyOnly { get; init; }
        public byte[]? Body;
        public readonly TaskCompletionSource<(byte[]? body, uint status)> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public OpenRgbController(string host = "127.0.0.1", int port = 6742, Func<string?>? authTokenProvider = null)
    {
        _host = host;
        _port = port;
        _authTokenProvider = authTokenProvider;
        _ = Task.Run(DispatchEventsAsync);
    }

    private async Task DispatchEventsAsync()
    {
        await foreach (var raise in _events.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            { raise(); }
            catch (Exception ex) { ServiceLog.Warn($"[openrgb] event handler threw: {ex.Message}"); }
        }
    }

    public bool IsConnected => Volatile.Read(ref _session) is { Closed: false, Tcp.Connected: true };

    public event Action? DeviceListChanged;
    public event Action<bool>? DetectionStateChanged;
    public event Action? DetectionProgress;
    public event Action<int, uint, uint>? WriteRejected;

    public Task<bool> TryConnectAsync(CancellationToken ct = default) => ConnectAsync(announce: true, ct);

    // A connect during a stop is not news to the bridge: no list change, so no refresh is scheduled while the daemon exits.
    public Task<bool> ReconnectForExitAsync(CancellationToken ct = default) => ConnectAsync(announce: false, ct);

    private async Task<bool> ConnectAsync(bool announce, CancellationToken ct)
    {
        if (_disposed)
        {
            return false;
        }
        if (IsConnected)
        {
            return true;
        }
        if (!await _requestLock.WaitAsync(LockWait, ct).ConfigureAwait(false))
        {
            return false;
        }
        try
        {
            // A concurrent caller may have connected while this one waited for the lock.
            if (IsConnected)
            {
                return true;
            }
            CloseSession();

            var tcp = new TcpClient { NoDelay = true };
            NetworkStream stream;
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(ConnectTimeout);
                await tcp.ConnectAsync(_host, _port, connectCts.Token).ConfigureAwait(false);
                stream = tcp.GetStream();
            }
            catch
            {
                tcp.Dispose();
                return false;
            }

            var session = new Session { Tcp = tcp, Stream = stream };
            Volatile.Write(ref _session, session);
            Interlocked.Increment(ref _connectionGeneration);
            _ = Task.Run(() => ReadLoopAsync(session));

            try
            {
                var authToken = _authTokenProvider?.Invoke();
                if (!string.IsNullOrEmpty(authToken))
                {
                    var (_, authStatus) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.NexusAuth, 0,
                        OpenRgbProtocol.BuildAuthBody(authToken), reply: null, replyOnly: false, ct).ConfigureAwait(false);
                    if (authStatus != OpenRgbProtocol.StatusOk)
                    {
                        CloseSession();
                        return false;
                    }
                }

                var (versionBody, _) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.RequestProtocolVersion, 0,
                    OpenRgbProtocol.BuildProtocolVersionBody(OpenRgbProtocol.CurrentProtocolVersion),
                    OpenRgbProtocol.PacketId.RequestProtocolVersion, replyOnly: true, ct).ConfigureAwait(false);
                var serverVersion = versionBody is { Length: >= 4 } ? BinaryPrimitives.ReadUInt32LittleEndian(versionBody) : 0;
                if (serverVersion < OpenRgbProtocol.CurrentProtocolVersion)
                {
                    if (!_oldDaemonLogged)
                    {
                        _oldDaemonLogged = true;
                        ServiceLog.Error($"[openrgb] daemon speaks SDK protocol {serverVersion}; Nexus needs {OpenRgbProtocol.CurrentProtocolVersion}. The bundled OpenRGB is out of date.");
                    }
                    CloseSession();
                    return false;
                }

                await RequestLockedAsync(session, OpenRgbProtocol.PacketId.SetClientName, 0,
                    OpenRgbProtocol.BuildSetClientNameBody(ClientName), reply: null, replyOnly: false, ct).ConfigureAwait(false);
                var (flagsBody, _) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.SetClientFlags, 0,
                    OpenRgbProtocol.BuildClientFlagsBody(ClientFlags), OpenRgbProtocol.PacketId.SetServerFlags, replyOnly: false, ct).ConfigureAwait(false);
                session.LocalClient = flagsBody is { Length: >= 4 }
                    && (BinaryPrimitives.ReadUInt32LittleEndian(flagsBody) & OpenRgbProtocol.ServerFlagLocalClient) != 0;
                session.Ready = true;
            }
            catch
            {
                CloseSession();
                return false;
            }

            var suppressed = _pushFailureBurst;
            _pushFailureBurst = 0;
            if (suppressed > 1)
            {
                ServiceLog.Warn($"[openrgb] reconnected; {suppressed - 1} further push-frame failure(s) were not logged");
            }
        }
        finally
        {
            _requestLock.Release();
        }

        if (announce)
        {
            Raise(() => DeviceListChanged?.Invoke());
        }
        return true;
    }

    public Task DisconnectAsync()
    {
        CloseSession();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Sends the graceful-exit request: the daemon stops taking device writes, waits for every controller
    /// thread to finish its pending write, answers, and exits. The body carries the daemon's own budget as a
    /// little-endian uint32 of milliseconds, taken from <paramref name="drainBudget"/> right before the packet is
    /// written, after every wait for the send lock and the request lock. A daemon without the request (an older
    /// build) is waited on the old way instead: until every frame written has been ACKed, bounded by <paramref name="ct"/>,
    /// so the kill that follows does not cut a transaction. <paramref name="release"/> asks the daemon to hand every
    /// device back to hardware mode before it exits. Never throws.
    /// </summary>
    public async Task<GracefulExitRequest> RequestGracefulExitAsync(Func<TimeSpan> drainBudget, CancellationToken ct = default, bool release = false)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed || !session.Ready)
        {
            return GracefulExitRequest.NotSent;
        }
        // Frames sent after the request would be refused anyway; none may queue behind it.
        session.Frozen = true;
        if (session.ExitRequested)
        {
            return GracefulExitRequest.Exiting;
        }
        var sent = false;
        try
        {
            // The daemon reads this request after every frame written before it and drains them itself, so
            // no ACK wait is needed; the send lock only has to be passed so no frame is half written.
            if (!await _sendLock.WaitAsync(LockWait, ct).ConfigureAwait(false))
            {
                return GracefulExitRequest.NotSent;
            }
            _sendLock.Release();
            await WaitRequestLockAsync(ct).ConfigureAwait(false);
            try
            {
                // A second stop that waited behind the first must not send another request into an exiting daemon.
                if (session.ExitRequested)
                {
                    return GracefulExitRequest.Exiting;
                }
                session.ExitRequested = true;
                // The flags word is present only when a release is asked for, so every other stop sends the drain-only body.
                var body = new byte[release ? 8 : 4];
                BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)Math.Clamp(drainBudget().TotalMilliseconds, 0, uint.MaxValue));
                if (release)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), OpenRgbProtocol.GracefulExitFlagRelease);
                }
                var (_, status) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.NexusGracefulExit, 0,
                    body, null, replyOnly: false, ct, onWritten: () => sent = true).ConfigureAwait(false);
                if (status == OpenRgbProtocol.StatusUnsupported)
                {
                    await WaitForFrameAcksAsync(session, ct).ConfigureAwait(false);
                    return GracefulExitRequest.Unsupported;
                }
                return status == OpenRgbProtocol.StatusOk ? GracefulExitRequest.Drained : GracefulExitRequest.Exiting;
            }
            finally
            {
                _requestLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return sent ? GracefulExitRequest.Exiting : GracefulExitRequest.NotSent;
        }
        catch (Exception)
        {
            // The daemon exits right behind its answer, so a connection that drops after the request left is the
            // expected shape of success as often as a failure; the caller waits for the exit either way.
            return sent && session.Closed ? GracefulExitRequest.Exiting : GracefulExitRequest.NotSent;
        }
    }

    // The daemon ACKs a frame once its packet queue took it; waiting for those ACKs is all an older daemon offers
    // short of the exit request, and keeps the kill that follows from cutting a write it is still handling.
    private static async Task WaitForFrameAcksAsync(Session session, CancellationToken ct)
    {
        try
        {
            while (Volatile.Read(ref session.UnackedFrames) > 0 && !session.Closed)
            {
                await Task.Delay(FrameAckPoll, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Out of time: the kill goes ahead.
        }
    }

    public async Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed)
        {
            return Array.Empty<int>();
        }
        await WaitRequestLockAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadAddressesLockedAsync(session, ct).ConfigureAwait(false);
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public async Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed)
        {
            return Array.Empty<RgbDevice>();
        }
        await WaitRequestLockAsync(ct).ConfigureAwait(false);
        try
        {
            var generation = ConnectionGeneration;
            var addresses = await ReadAddressesLockedAsync(session, ct).ConfigureAwait(false);
            var devices = new List<RgbDevice>(addresses.Count);
            var dataBody = OpenRgbProtocol.BuildRequestControllerDataBody(OpenRgbProtocol.CurrentProtocolVersion);
            for (var i = 0; i < addresses.Count; i++)
            {
                byte[]? body;
                try
                {
                    (body, _) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.RequestControllerData, (uint)addresses[i],
                        dataBody, OpenRgbProtocol.PacketId.RequestControllerData, replyOnly: false, ct, dropOnTimeout: false).ConfigureAwait(false);
                }
                catch (ControllerReplyTimeoutException)
                {
                    // The daemon answers each controller from its own queue, so one stuck behind a slow device write leaves the rest readable.
                    // Its last description keeps it, and every later device's slot, in place for this refresh.
                    var kept = generation == _lastDevicesGeneration && _lastDevices.TryGetValue(addresses[i], out var last) ? last : null;
                    ServiceLog.Warn($"[openrgb] controller id={addresses[i]} did not answer within {IoTimeout.TotalSeconds:F0}s; {(kept is null ? "skipped" : "kept its last description")} this refresh");
                    if (kept is not null)
                    {
                        kept.Index = i;
                        devices.Add(kept);
                    }
                    continue;
                }
                if (body is null)
                {
                    // Removed between the count and this request.
                    continue;
                }
                try
                {
                    var dev = OpenRgbProtocol.ParseControllerData(i, body, OpenRgbProtocol.CurrentProtocolVersion);
                    dev.Address = addresses[i];
                    devices.Add(dev);
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[openrgb] failed to parse controller id={addresses[i]} ({body.Length}B): {ex.GetType().Name}: {ex.Message}");
                }
            }
            _lastDevices = devices.ToDictionary(d => d.Address);
            _lastDevicesGeneration = generation;
            return devices;
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public async Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default)
    {
        var mode = device.FindCustomMode();
        if (mode is not null)
        {
            // UPDATE_MODE runs DeviceUpdateMode on the controller, which ENE-style
            // controllers need before they honour per-LED writes.
            await SendAsync((uint)device.Address, OpenRgbProtocol.PacketId.RgbControllerUpdateMode,
                OpenRgbProtocol.BuildUpdateModeBody(mode.Index, mode.Bytes), ct).ConfigureAwait(false);
        }
        else
        {
            await SendAsync((uint)device.Address, OpenRgbProtocol.PacketId.SetCustomMode, null, ct).ConfigureAwait(false);
        }
    }

    public Task<bool> UpdateModeAsync(int address, RgbMode mode, CancellationToken ct = default) =>
        SendModePacketAsync(address, mode, OpenRgbProtocol.PacketId.RgbControllerUpdateMode, "update mode", ct);

    public Task<bool> SaveModeAsync(int address, RgbMode mode, CancellationToken ct = default) =>
        SendModePacketAsync(address, mode, OpenRgbProtocol.PacketId.RgbControllerSaveMode, "save mode", ct);

    private async Task<bool> SendModePacketAsync(int address, RgbMode mode, OpenRgbProtocol.PacketId packetId, string verb, CancellationToken ct)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed || !session.Ready)
        {
            return false;
        }
        await WaitRequestLockAsync(ct).ConfigureAwait(false);
        try
        {
            // The daemon ACKs after the controller thread ran the request, so an OK status means it is applied.
            var (_, status) = await RequestLockedAsync(session, packetId, (uint)address,
                OpenRgbProtocol.BuildUpdateModeBody(mode.Index, mode.Bytes), reply: null, replyOnly: false, ct).ConfigureAwait(false);
            if (status != OpenRgbProtocol.StatusOk)
            {
                ServiceLog.Warn($"[openrgb] {verb} on controller {address} refused (status {status})");
            }
            return status == OpenRgbProtocol.StatusOk;
        }
        catch (IOException ex)
        {
            ServiceLog.Warn($"[openrgb] {verb} on controller {address} failed: {ex.Message}");
            return false;
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public async Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default)
    {
        if (colors.Length == 0)
        {
            return;
        }
        try
        {
            await SendAsync((uint)address, OpenRgbProtocol.PacketId.RgbControllerUpdateLeds,
                OpenRgbProtocol.BuildUpdateLedsBody(colors.Span), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            if (++_pushFailureBurst == 1)
            {
                ServiceLog.Warn($"[openrgb] push frame to controller {address} failed: {ex.Message}");
            }
        }
    }

    public async Task SetOffAsync(int address, int ledCount, CancellationToken ct = default)
    {
        if (ledCount <= 0)
        {
            return;
        }
        var pool = ArrayPool<RgbColor>.Shared.Rent(ledCount);
        try
        {
            Array.Clear(pool, 0, ledCount);
            await PushFrameAsync(address, pool.AsMemory(0, ledCount), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<RgbColor>.Shared.Return(pool);
        }
    }

    public async Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default)
    {
        if (colors.Length == 0 || zoneIndex < 0)
        {
            return;
        }
        try
        {
            await SendAsync((uint)address, OpenRgbProtocol.PacketId.RgbControllerUpdateZoneLeds,
                OpenRgbProtocol.BuildUpdateZoneLedsBody((uint)zoneIndex, colors.Span), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            ServiceLog.Warn($"[openrgb] push zone frame to controller {address} zone {zoneIndex} failed: {ex.Message}");
        }
    }

    public async Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default)
    {
        if (zoneIndex < 0 || newSize < 0)
        {
            return;
        }
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed)
        {
            return;
        }
        await WaitRequestLockAsync(ct).ConfigureAwait(false);
        try
        {
            // Awaited so the caller's re-fetch sees the new size.
            var (_, status) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.RgbControllerResizeZone, (uint)address,
                OpenRgbProtocol.BuildResizeZoneBody(zoneIndex, (uint)newSize), reply: null, replyOnly: false, ct).ConfigureAwait(false);
            if (status != OpenRgbProtocol.StatusOk)
            {
                ServiceLog.Warn($"[openrgb] resize controller {address} zone {zoneIndex} -> {newSize} refused (status {status})");
            }
        }
        catch (IOException ex)
        {
            ServiceLog.Warn($"[openrgb] resize controller {address} zone {zoneIndex} -> {newSize} failed: {ex.Message}");
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public async Task<bool> RescanAsync(CancellationToken ct = default)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed)
        {
            return false;
        }
        await WaitRequestLockAsync(ct).ConfigureAwait(false);
        try
        {
            var (_, status) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.RequestRescanDevices, 0,
                null, reply: null, replyOnly: false, ct).ConfigureAwait(false);
            return status == OpenRgbProtocol.StatusOk;
        }
        catch (IOException)
        {
            return false;
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default)
        => SetSettingsAsync(key, valueJson, static () => true, ct);

    public async Task<bool> SetSettingsAsync(string key, string valueJson, Func<bool> stillValid, CancellationToken ct = default)
    {
        // The session first: it belongs to one daemon, so a check made after it covers whatever is sent on it.
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed || !session.LocalClient || !stillValid())
        {
            return false;
        }
        // {"<key>": <value>}: the daemon replaces each top-level key it is sent.
        var body = Encoding.UTF8.GetBytes("{\"" + System.Text.Json.JsonEncodedText.Encode(key) + "\":" + valueJson + "}");
        await WaitRequestLockAsync(ct).ConfigureAwait(false);
        try
        {
            var (_, status) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.SettingsManagerSetSettings, 0,
                body, reply: null, replyOnly: false, ct).ConfigureAwait(false);
            return status == OpenRgbProtocol.StatusOk;
        }
        catch (IOException)
        {
            return false;
        }
        finally
        {
            _requestLock.Release();
        }
    }

    public async Task<NexusCoolingStatusResult> GetCoolingStatusAsync(int address, CancellationToken ct = default)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed || !session.Ready)
        {
            return new NexusCoolingStatusResult(NexusCoolingOutcome.Failed, null);
        }
        try
        {
            await WaitRequestLockAsync(ct).ConfigureAwait(false);
            try
            {
                var (body, status) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.NexusCoolingGetStatus, (uint)address,
                    null, OpenRgbProtocol.PacketId.NexusCoolingGetStatus, replyOnly: false, ct).ConfigureAwait(false);
                if (status == OpenRgbProtocol.StatusUnsupported)
                {
                    return new NexusCoolingStatusResult(NexusCoolingOutcome.Unsupported, null);
                }
                if (status != OpenRgbProtocol.StatusOk || body is null || !NexusCoolingProtocol.TryParseStatus(body, out var parsed))
                {
                    return new NexusCoolingStatusResult(NexusCoolingOutcome.Failed, null);
                }
                return new NexusCoolingStatusResult(NexusCoolingOutcome.Ok, parsed);
            }
            finally
            {
                _requestLock.Release();
            }
        }
        catch (IOException)
        {
            return new NexusCoolingStatusResult(NexusCoolingOutcome.Failed, null);
        }
    }

    private int _connectionGeneration;
    // Last GetDevicesAsync result by daemon address, for the connection it was read on; guarded by _requestLock.
    private Dictionary<int, RgbDevice> _lastDevices = new();
    private int _lastDevicesGeneration = -1;

    public int ConnectionGeneration => Volatile.Read(ref _connectionGeneration);

    public async Task<OpenRgbWriteHealthResult> GetWriteHealthAsync(int address, CancellationToken ct = default)
    {
        var failed = new OpenRgbWriteHealthResult(OpenRgbWriteHealthOutcome.Failed, default);
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed || !session.Ready)
        {
            return failed;
        }
        try
        {
            await WaitRequestLockAsync(ct).ConfigureAwait(false);
            try
            {
                var (body, status) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.NexusWriteHealth, (uint)address,
                    null, OpenRgbProtocol.PacketId.NexusWriteHealth, replyOnly: false, ct).ConfigureAwait(false);
                if (status == OpenRgbProtocol.StatusInvalidId)
                {
                    return new OpenRgbWriteHealthResult(OpenRgbWriteHealthOutcome.UnknownController, default);
                }
                if (status == OpenRgbProtocol.StatusUnsupported)
                {
                    return new OpenRgbWriteHealthResult(OpenRgbWriteHealthOutcome.Unsupported, default);
                }
                if (status != OpenRgbProtocol.StatusOk || body is null || !NexusWriteHealthProtocol.TryParse(body, out var health))
                {
                    return failed;
                }
                return new OpenRgbWriteHealthResult(OpenRgbWriteHealthOutcome.Ok, health);
            }
            finally
            {
                _requestLock.Release();
            }
        }
        catch (IOException)
        {
            return failed;
        }
    }

    public async Task<OpenRgbDpiInfoResult> GetDpiInfoAsync(int address, CancellationToken ct = default)
    {
        var failed = new OpenRgbDpiInfoResult(OpenRgbDpiOutcome.Failed, null);
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed || !session.Ready)
        {
            return failed;
        }
        try
        {
            await WaitRequestLockAsync(ct).ConfigureAwait(false);
            try
            {
                var (body, status) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.NexusDpiGetInfo, (uint)address,
                    null, OpenRgbProtocol.PacketId.NexusDpiGetInfo, replyOnly: false, ct).ConfigureAwait(false);
                if (status == OpenRgbProtocol.StatusInvalidId)
                {
                    return new OpenRgbDpiInfoResult(OpenRgbDpiOutcome.UnknownController, null);
                }
                if (status == OpenRgbProtocol.StatusUnsupported)
                {
                    return new OpenRgbDpiInfoResult(OpenRgbDpiOutcome.Unsupported, null);
                }
                if (status != OpenRgbProtocol.StatusOk || body is null || !NexusDpiProtocol.TryParseInfo(body, out var info))
                {
                    return failed;
                }
                return new OpenRgbDpiInfoResult(OpenRgbDpiOutcome.Ok, info);
            }
            finally
            {
                _requestLock.Release();
            }
        }
        catch (IOException)
        {
            return failed;
        }
    }

    public async Task<OpenRgbDpiOutcome> SetDpiStagesAsync(int address, IReadOnlyList<DpiStage> stages, CancellationToken ct = default)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed || !session.Ready)
        {
            return OpenRgbDpiOutcome.Failed;
        }
        try
        {
            await WaitRequestLockAsync(ct).ConfigureAwait(false);
            try
            {
                var (_, status) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.NexusDpiSetStages, (uint)address,
                    NexusDpiProtocol.BuildSetStagesBody(stages), reply: null, replyOnly: false, ct).ConfigureAwait(false);
                return status switch
                {
                    OpenRgbProtocol.StatusOk => OpenRgbDpiOutcome.Ok,
                    OpenRgbProtocol.StatusUnsupported => OpenRgbDpiOutcome.Unsupported,
                    OpenRgbProtocol.StatusInvalidData => OpenRgbDpiOutcome.InvalidData,
                    OpenRgbProtocol.StatusInvalidId => OpenRgbDpiOutcome.UnknownController,
                    _ => OpenRgbDpiOutcome.Failed,
                };
            }
            finally
            {
                _requestLock.Release();
            }
        }
        catch (IOException)
        {
            return OpenRgbDpiOutcome.Failed;
        }
    }

    public async Task<NexusCoolingOutcome> SetCoolingDutiesAsync(int address, IReadOnlyList<(int Channel, int Duty)> duties, CancellationToken ct = default)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed || !session.Ready)
        {
            return NexusCoolingOutcome.Failed;
        }
        try
        {
            await WaitRequestLockAsync(ct).ConfigureAwait(false);
            try
            {
                var (_, status) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.NexusCoolingSetDuties, (uint)address,
                    NexusCoolingProtocol.BuildSetDutiesBody(duties), reply: null, replyOnly: false, ct).ConfigureAwait(false);
                return status switch
                {
                    OpenRgbProtocol.StatusOk => NexusCoolingOutcome.Ok,
                    OpenRgbProtocol.StatusUnsupported => NexusCoolingOutcome.Unsupported,
                    _ => NexusCoolingOutcome.Failed,
                };
            }
            finally
            {
                _requestLock.Release();
            }
        }
        catch (IOException)
        {
            return NexusCoolingOutcome.Failed;
        }
    }

    // ── request / send plumbing ───────────────────────────────────────────

    private async Task WaitRequestLockAsync(CancellationToken ct)
    {
        if (!await _requestLock.WaitAsync(LockWait, ct).ConfigureAwait(false))
        {
            throw new IOException($"OpenRGB socket busy for {LockWait.TotalSeconds:F0}s");
        }
    }

    private async Task<IReadOnlyList<int>> ReadAddressesLockedAsync(Session session, CancellationToken ct)
    {
        var (body, _) = await RequestLockedAsync(session, OpenRgbProtocol.PacketId.RequestControllerCount, 0, null,
            OpenRgbProtocol.PacketId.RequestControllerCount, replyOnly: false, ct).ConfigureAwait(false);
        return body is null ? Array.Empty<int>() : OpenRgbProtocol.ParseControllerAddresses(body, OpenRgbProtocol.CurrentProtocolVersion);
    }

    /// <summary>Send one request and wait for its completion (caller holds <see cref="_requestLock"/>). A timeout drops the connection unless <paramref name="dropOnTimeout"/> is false.</summary>
    private async Task<(byte[]? body, uint status)> RequestLockedAsync(Session session, OpenRgbProtocol.PacketId request, uint address,
        byte[]? body, OpenRgbProtocol.PacketId? reply, bool replyOnly, CancellationToken ct, Action? onWritten = null, bool dropOnTimeout = true)
    {
        if (session.ExitRequested && request != OpenRgbProtocol.PacketId.NexusGracefulExit)
        {
            throw new IOException("daemon is exiting");
        }
        var pending = new Pending { Request = request, Address = address, Reply = reply, ReplyOnly = replyOnly };
        session.Pending = pending;
        try
        {
            await SendOnSessionAsync(session, address, request, body, ct).ConfigureAwait(false);
            onWritten?.Invoke();
            try
            {
                return await pending.Done.Task.WaitAsync(IoTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (!dropOnTimeout)
                {
                    // A late reply or ACK for this address finds no matching Pending and is discarded by Dispatch.
                    throw new ControllerReplyTimeoutException();
                }
                CloseSession(session);
                throw new IOException($"OpenRGB read timed out after {IoTimeout.TotalSeconds:F0}s");
            }
        }
        finally
        {
            session.Pending = null;
        }
    }

    private async Task SendAsync(uint address, OpenRgbProtocol.PacketId packetId, byte[]? body, CancellationToken ct)
    {
        var session = Volatile.Read(ref _session);
        if (session is null || session.Closed || !session.Ready)
        {
            return;
        }
        await SendOnSessionAsync(session, address, packetId, body, ct).ConfigureAwait(false);
    }

    private async Task SendOnSessionAsync(Session session, uint address, OpenRgbProtocol.PacketId packetId, byte[]? body, CancellationToken ct)
    {
        // A frame that misses the bound is dropped rather than queued behind a wedged peer.
        if (!await _sendLock.WaitAsync(LockWait, ct).ConfigureAwait(false))
        {
            throw new IOException($"OpenRGB socket busy for {LockWait.TotalSeconds:F0}s");
        }
        var bodyLen = body?.Length ?? 0;
        var total = OpenRgbProtocol.HeaderSize + bodyLen;
        // Frames are not refused here: Frozen below drops them silently once the exit is requested.
        if (session.ExitRequested && !IsFrame(packetId) && packetId != OpenRgbProtocol.PacketId.NexusGracefulExit)
        {
            _sendLock.Release();
            throw new IOException("daemon is exiting");
        }
        var buffer = ArrayPool<byte>.Shared.Rent(total);
        var timedOut = false;
        var countedFrame = false;
        var sent = false;
        try
        {
            if (session.Closed)
            {
                throw new IOException("not connected");
            }
            if (IsFrame(packetId))
            {
                if (session.Frozen)
                {
                    return;
                }
                Interlocked.Increment(ref session.UnackedFrames);
                countedFrame = true;
            }
            OpenRgbProtocol.WriteHeader(buffer.AsSpan(0, OpenRgbProtocol.HeaderSize), address, packetId, (uint)bodyLen);
            if (bodyLen > 0)
            {
                Buffer.BlockCopy(body!, 0, buffer, OpenRgbProtocol.HeaderSize, bodyLen);
            }
            var write = session.Stream.WriteAsync(buffer.AsMemory(0, total), ct);
            if (write.IsCompleted)
            {
                await write.ConfigureAwait(false);
            }
            else
            {
                // A write parks only once the peer stops draining and the send buffer is full.
                var pending = write.AsTask();
                try
                { await pending.WaitAsync(IoTimeout).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    timedOut = true;
                    // Closing the socket faults the abandoned write; read that fault so it never surfaces as unobserved.
                    _ = pending.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    CloseSession(session);
                    throw new IOException($"OpenRGB write timed out after {IoTimeout.TotalSeconds:F0}s");
                }
            }
            sent = true;
        }
        catch (Exception ex) when (ex is not IOException && ex is not OperationCanceledException)
        {
            CloseSession(session);
            throw new IOException(ex.Message, ex);
        }
        finally
        {
            if (countedFrame && !sent)
            {
                Interlocked.Decrement(ref session.UnackedFrames);
            }
            // An abandoned write still references the buffer until the socket is torn down.
            if (!timedOut)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            _sendLock.Release();
        }
    }

    // ── reader ────────────────────────────────────────────────────────────

    private async Task ReadLoopAsync(Session session)
    {
        var header = new byte[OpenRgbProtocol.HeaderSize];
        try
        {
            while (!session.Closed)
            {
                await ReadExactAsync(session, header, header.Length).ConfigureAwait(false);
                var (address, packetId, size) = OpenRgbProtocol.ReadHeader(header);
                if (size > MaxPacketSize)
                {
                    throw new IOException($"OpenRGB packet {(uint)packetId} claims {size} bytes; stream out of sync");
                }

                if (packetId == OpenRgbProtocol.PacketId.RgbControllerSignalUpdate)
                {
                    // Broadcast after every write, ours included; nothing here needs it.
                    var scratch = ArrayPool<byte>.Shared.Rent((int)Math.Max(size, 1));
                    try
                    { await ReadExactAsync(session, scratch, (int)size).ConfigureAwait(false); }
                    finally { ArrayPool<byte>.Shared.Return(scratch); }
                    continue;
                }

                var body = size == 0 ? Array.Empty<byte>() : new byte[size];
                if (size > 0)
                {
                    await ReadExactAsync(session, body, body.Length).ConfigureAwait(false);
                }
                Dispatch(session, address, packetId, body);
            }
        }
        catch (Exception ex)
        {
            // Info: a stop or restart kills the daemon under the reader, and a
            // crash is already reported by the process manager.
            if (!session.Closed)
            {
                ServiceLog.Info($"[openrgb] connection lost: {ex.Message}");
            }
        }
        finally
        {
            CloseSession(session);
        }
    }

    private void Dispatch(Session session, uint address, OpenRgbProtocol.PacketId packetId, byte[] body)
    {
        var pending = session.Pending;
        if (pending is not null && pending.Reply == packetId && pending.Address == address)
        {
            pending.Body = body;
            if (pending.ReplyOnly)
            {
                pending.Done.TrySetResult((body, OpenRgbProtocol.StatusOk));
            }
            return;
        }

        switch (packetId)
        {
            case OpenRgbProtocol.PacketId.Ack:
            {
                var (acked, status) = OpenRgbProtocol.ParseAck(body);
                if (IsFrame(acked) && Volatile.Read(ref session.UnackedFrames) > 0)
                {
                    Interlocked.Decrement(ref session.UnackedFrames);
                }
                if (pending is not null && !pending.ReplyOnly && pending.Request == acked && pending.Address == address)
                {
                    pending.Done.TrySetResult((pending.Body, status));
                    return;
                }
                if (status != OpenRgbProtocol.StatusOk && IsWrite(acked))
                {
                    Raise(() => WriteRejected?.Invoke((int)address, (uint)acked, status));
                }
                return;
            }
            case OpenRgbProtocol.PacketId.DeviceListUpdated:
                Raise(() => DeviceListChanged?.Invoke());
                return;
            case OpenRgbProtocol.PacketId.DetectionStarted:
                Raise(() => DetectionStateChanged?.Invoke(true));
                return;
            case OpenRgbProtocol.PacketId.DetectionProgressChanged:
                Raise(() => DetectionProgress?.Invoke());
                return;
            case OpenRgbProtocol.PacketId.DetectionComplete:
                Raise(() => DetectionStateChanged?.Invoke(false));
                return;
            default:
                // Server name, progress, profile/log broadcasts: nothing to act on.
                return;
        }
    }

    private sealed class ControllerReplyTimeoutException : IOException
    {
    }

    private static bool IsFrame(OpenRgbProtocol.PacketId id)
        => id is OpenRgbProtocol.PacketId.RgbControllerUpdateLeds or OpenRgbProtocol.PacketId.RgbControllerUpdateZoneLeds;

    private static bool IsWrite(OpenRgbProtocol.PacketId id) => id is OpenRgbProtocol.PacketId.RgbControllerUpdateLeds
        or OpenRgbProtocol.PacketId.RgbControllerUpdateZoneLeds
        or OpenRgbProtocol.PacketId.RgbControllerUpdateMode
        or OpenRgbProtocol.PacketId.SetCustomMode
        or OpenRgbProtocol.PacketId.RgbControllerResizeZone;

    private void Raise(Action raise) => _events.Writer.TryWrite(raise);

    private static async Task ReadExactAsync(Session session, byte[] buffer, int count)
    {
        var read = 0;
        while (read < count)
        {
            var n = await session.Stream.ReadAsync(buffer.AsMemory(read, count - read), session.ReaderCts.Token).ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException("OpenRGB connection closed");
            }
            read += n;
        }
    }

    private void CloseSession() => CloseSession(Volatile.Read(ref _session));

    private void CloseSession(Session? session)
    {
        if (session is null)
        {
            return;
        }
        Interlocked.CompareExchange(ref _session, null, session);
        if (session.Closed)
        {
            return;
        }
        session.Closed = true;
        if (session.Pending is { } pending && pending.Done.TrySetException(new IOException("OpenRGB connection closed")))
        {
            // The requester may have already left (send failure, cancel); a faulted
            // task nobody awaits surfaces as an unobserved exception.
            _ = pending.Done.Task.Exception;
        }
        try
        { session.ReaderCts.Cancel(); }
        catch { }
        try
        { session.Stream.Dispose(); }
        catch { }
        try
        { session.Tcp.Dispose(); }
        catch { }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        CloseSession();
        _events.Writer.TryComplete();
        return default;
    }
}
