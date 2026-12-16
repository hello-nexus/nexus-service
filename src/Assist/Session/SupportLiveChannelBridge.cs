using System;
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
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Channel<byte[]> _inbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
    });

    private WebSocketState _state = WebSocketState.Open;
    private WebSocketCloseStatus? _closeStatus;
    private string? _closeDescription;
    private byte[]? _pendingRead;
    private int _pendingReadOffset;
    private int _disposed;

    public SupportLiveWebSocketAdapter(
        ISupportRelayConnection relayConn,
        SupportAeadChannel aead,
        Action<string> onTransportError)
    {
        _relayConn = relayConn ?? throw new ArgumentNullException(nameof(relayConn));
        _aead = aead ?? throw new ArgumentNullException(nameof(aead));
        _onTransportError = onTransportError ?? throw new ArgumentNullException(nameof(onTransportError));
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

    public override async Task SendAsync(
        ArraySegment<byte> buffer,
        WebSocketMessageType messageType,
        bool endOfMessage,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || _state != WebSocketState.Open)
            throw new WebSocketException(WebSocketError.InvalidState, "Support live socket is not open.");

        if (buffer.Count > SupportAeadChannel.MaxFramePlaintextBytes)
        {
            // Refuse oversized outbound frame without breaking the session unless channel fails.
            return;
        }

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _state != WebSocketState.Open)
                return;

            if (!_aead.CanSeal(buffer.Count))
            {
                _onTransportError("rid_live_key_limit");
                return;
            }

            var sealedFrame = _aead.Seal(buffer.AsSpan());
            await _relayConn.SendBinaryAsync(sealedFrame, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _onTransportError($"rid_live_send_error:{ex.GetType().Name}");
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely, ex);
        }
        finally
        {
            _sendLock.Release();
        }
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
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _inbox.Writer.TryComplete();
        _state = WebSocketState.Closed;
        _sendLock.Dispose();
    }
}
