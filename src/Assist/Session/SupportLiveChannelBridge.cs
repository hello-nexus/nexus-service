using System;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Nexus.Service.Assist.Crypto;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// Dedicated WebSocket adapter bridging a rid_live <see cref="SupportAeadChannel"/> +
/// <see cref="ISupportRelayConnection"/> to <see cref="Sockets.MultiplexHub.HandleSupportClientAsync"/>
/// (Spec Section 0.2 &amp; 3.8). Does NOT reuse RelayWebSocket or SealedChannelKeys.
/// </summary>
public sealed class SupportLiveWebSocketAdapter : WebSocket
{
    private readonly ISupportRelayConnection _relayConn;
    private readonly SupportAeadChannel _aead;
    private readonly Action<string> _onTransportError;
    private readonly Func<(bool Allowed, string? TerminateReason)>? _validateActiveGate;
    private readonly Action<string>? _onTerminate;
    private readonly CancellationTokenSource _closeCts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Channel<byte[]> _inbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
    });

    private MemoryStream? _fragmentBuffer;
    private WebSocketState _state = WebSocketState.Open;
    private WebSocketCloseStatus? _closeStatus;
    private string? _closeDescription;
    private byte[]? _pendingRead;
    private int _pendingReadOffset;
    private int _disposed;

    public SupportLiveWebSocketAdapter(
        ISupportRelayConnection relayConn,
        SupportAeadChannel aead,
        Action<string> onTransportError,
        Func<(bool Allowed, string? TerminateReason)>? validateActiveGate = null,
        Action<string>? onTerminate = null,
        CancellationToken epochCt = default)
    {
        _relayConn = relayConn ?? throw new ArgumentNullException(nameof(relayConn));
        _aead = aead ?? throw new ArgumentNullException(nameof(aead));
        _onTransportError = onTransportError ?? throw new ArgumentNullException(nameof(onTransportError));
        _validateActiveGate = validateActiveGate;
        _onTerminate = onTerminate;
        _closeCts = epochCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(epochCt)
            : new CancellationTokenSource();
    }

    public override WebSocketCloseStatus? CloseStatus => _closeStatus;
    public override string? CloseStatusDescription => _closeDescription;
    public override WebSocketState State => _state;
    public override string? SubProtocol => WebSocketSupportRelayTransport.Subprotocol;

    /// <summary>
    /// Feeds a decrypted plaintext payload from the serialized rid_live receive loop into the hub.
    /// </summary>
    public async ValueTask EnqueueInboundPlaintextAsync(byte[] plaintext, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || _state != WebSocketState.Open)
            return;
        await _inbox.Writer.WriteAsync(plaintext, ct).ConfigureAwait(false);
    }

    public void CompleteInbound(WebSocketCloseStatus status = WebSocketCloseStatus.NormalClosure, string description = "closed")
    {
        _closeStatus ??= status;
        _closeDescription ??= description;
        if (_state == WebSocketState.Open)
            _state = WebSocketState.CloseReceived;
        _inbox.Writer.TryComplete();
    }

    /// <summary>
    /// Marks the adapter closed, cancels any in-flight SendBinaryAsync, and waits for an in-flight
    /// SendAsync (Seal + SendBinaryAsync) to complete within <paramref name="cancellationToken"/>.
    /// </summary>
    public async Task CloseAndDrainAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _disposed, 1);
        _inbox.Writer.TryComplete();
        _state = WebSocketState.Closed;
        try { _closeCts.Cancel(); } catch { }

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ClearFragmentBufferLocked();
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public override async Task SendAsync(
        ArraySegment<byte> buffer,
        WebSocketMessageType messageType,
        bool endOfMessage,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || _state != WebSocketState.Open)
            throw new WebSocketException(WebSocketError.InvalidState, "Support live socket is not open.");

        using var linkedCts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closeCts.Token)
            : null;
        var effectiveCt = linkedCts?.Token ?? _closeCts.Token;

        await _sendLock.WaitAsync(effectiveCt).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _state != WebSocketState.Open)
                throw new WebSocketException(WebSocketError.InvalidState, "Support live socket is not open.");

            // Spec Section 5.3 step 4: synchronous lease/ceiling/idle/directory guard on every /ws stream emission.
            if (_validateActiveGate is not null)
            {
                var (allowed, terminateReason) = _validateActiveGate();
                if (!allowed)
                {
                    ClearFragmentBufferLocked();
                    if (!string.IsNullOrEmpty(terminateReason))
                        _onTerminate?.Invoke(terminateReason);
                    throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "Support session is no longer active or has expired.");
                }
            }

            // Spec Section 3.8 rule 3: fail closed on any size violation (NEVER silently drop).
            long totalLength = (_fragmentBuffer?.Length ?? 0L) + buffer.Count;
            if (totalLength > SupportAeadChannel.MaxFramePlaintextBytes)
            {
                ClearFragmentBufferLocked();
                _onTransportError("rid_live_oversize");
                throw new WebSocketException(WebSocketError.InvalidMessageType, "Outbound rid_live frame exceeds MAX_FRAME_PLAINTEXT_BYTES.");
            }

            ReadOnlySpan<byte> payloadSpan;
            if (!endOfMessage)
            {
                _fragmentBuffer ??= new MemoryStream(Math.Min(Math.Max(buffer.Count * 2, 256), SupportAeadChannel.MaxFramePlaintextBytes));
                if (buffer.Count > 0)
                    _fragmentBuffer.Write(buffer.Array!, buffer.Offset, buffer.Count);
                return;
            }

            byte[]? assembled = null;
            if (_fragmentBuffer is not null)
            {
                if (buffer.Count > 0)
                    _fragmentBuffer.Write(buffer.Array!, buffer.Offset, buffer.Count);
                assembled = _fragmentBuffer.ToArray();
                ClearFragmentBufferLocked();
                payloadSpan = assembled;
            }
            else
            {
                payloadSpan = buffer.AsSpan();
            }

            if (!_aead.CanSeal(payloadSpan.Length))
            {
                _onTransportError("rid_live_key_limit");
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "rid_live per-key limit reached.");
            }

            var sealedFrame = _aead.Seal(payloadSpan);
            await _relayConn.SendBinaryAsync(sealedFrame, effectiveCt).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ClearFragmentBufferLocked();
            _onTransportError($"rid_live_send_error:{ex.GetType().Name}");
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, ex);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void ClearFragmentBufferLocked()
    {
        _fragmentBuffer?.Dispose();
        _fragmentBuffer = null;
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        if (_pendingRead is null)
        {
            if (!await _inbox.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) ||
                !_inbox.Reader.TryRead(out _pendingRead))
            {
                _state = WebSocketState.Closed;
                return new WebSocketReceiveResult(
                    0,
                    WebSocketMessageType.Close,
                    endOfMessage: true,
                    _closeStatus ?? WebSocketCloseStatus.NormalClosure,
                    _closeDescription ?? "closed");
            }
            _pendingReadOffset = 0;
        }

        var remaining = _pendingRead.Length - _pendingReadOffset;
        var toCopy = Math.Min(buffer.Count, remaining);
        Buffer.BlockCopy(_pendingRead, _pendingReadOffset, buffer.Array!, buffer.Offset, toCopy);
        _pendingReadOffset += toCopy;

        var endOfMessage = _pendingReadOffset >= _pendingRead.Length;
        if (endOfMessage)
        {
            _pendingRead = null;
            _pendingReadOffset = 0;
        }

        return new WebSocketReceiveResult(toCopy, WebSocketMessageType.Text, endOfMessage);
    }

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        CompleteInbound(closeStatus, statusDescription ?? "closed");
        _state = WebSocketState.Closed;
        return Task.CompletedTask;
    }

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        CloseAsync(closeStatus, statusDescription, cancellationToken);

    public override void Abort()
    {
        CompleteInbound(WebSocketCloseStatus.EndpointUnavailable, "aborted");
        _state = WebSocketState.Aborted;
        try { _closeCts.Cancel(); } catch { }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _inbox.Writer.TryComplete();
        _state = WebSocketState.Closed;
        try { _closeCts.Cancel(); } catch { }
    }
}

/// <summary>
/// Feeds LightingOutputHub frames to the rep on rid_live as binary records (first byte is the frame
/// version, never '{', so the rep tells them from multiplex JSON). Drops frames that arrive too soon
/// or are too large rather than failing the session.
/// </summary>
public sealed class SupportLightingSocket : WebSocket
{
    private const long MinIntervalMs = 50;
    private readonly SupportLiveWebSocketAdapter _live;
    private readonly CancellationTokenSource _stop = new();
    private long _lastSentMs = long.MinValue / 2;
    private volatile bool _stopped;

    public SupportLightingSocket(SupportLiveWebSocketAdapter live) => _live = live;

    public void Stop()
    {
        if (_stopped)
            return;
        _stopped = true;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    public override WebSocketCloseStatus? CloseStatus => _stopped ? WebSocketCloseStatus.NormalClosure : null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => _stopped ? WebSocketState.Closed : WebSocketState.Open;
    public override string? SubProtocol => null;

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        if (_stopped || messageType != WebSocketMessageType.Binary || !endOfMessage
            || buffer.Count == 0 || buffer.Count > SupportAeadChannel.MaxFramePlaintextBytes - 64)
        {
            return;
        }
        if (_live.State != WebSocketState.Open)
        {
            Stop();
            return;
        }
        var now = Environment.TickCount64;
        if (now - _lastSentMs < MinIntervalMs)
            return;
        _lastSentMs = now;
        try
        {
            await _live.SendAsync(buffer, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            Stop();
        }
        catch (OperationCanceledException)
        {
            Stop();
        }
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        try
        {
            await Task.Delay(Timeout.Infinite, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _stopped = true;
        return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
    }

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        Stop();
        return Task.CompletedTask;
    }

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        Stop();
        return Task.CompletedTask;
    }

    public override void Abort() => Stop();

    public override void Dispose() => Stop();
}
