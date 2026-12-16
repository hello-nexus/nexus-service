using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Identity;

namespace Nexus.Service.Assist.Session;

public enum RelayFrameKind
{
    Text = 1,
    Binary = 2,
    Close = 3,
}

public readonly record struct RelayIncomingFrame(
    RelayFrameKind Kind,
    byte[] Payload,
    int? CloseStatus = null,
    string? CloseDescription = null);

/// <summary>
/// Authenticated host-side connection to one Nexus Assist relay rendezvous leg (rid_rest or rid_live).
/// Strictly separated from legacy Pair RelayWebSocket / RelayChannel / SealedChannelKeys (Spec Section 0.2).
/// </summary>
public interface ISupportRelayConnection : IAsyncDisposable
{
    string Rid { get; }
    SupportLeg Leg { get; }
    bool IsOpen { get; }

    Task SendBinaryAsync(ReadOnlyMemory<byte> frame, CancellationToken ct);
    Task<RelayIncomingFrame> ReceiveAsync(CancellationToken ct);
    Task CloseAsync(int closeStatus = 1000, string reason = "closed", CancellationToken ct = default);
    void Abort();
}

public sealed record SupportRelayHostAuth(
    string SessionId,
    string Rid,
    SupportLeg Leg,
    string BuildCredential,
    byte[]? HostTicketEnvelope,
    byte[]? LeaseEnvelope,
    IDeviceIdentityKey? DeviceKey,
    long? TrustedNowUnixSeconds = null);

/// <summary>
/// Connects to a directory-allowlisted wss:// relay URL as a Nexus Assist v3 host,
/// completes the challenge-nonce hello (host_ticket during OFFER_OPEN on rid_rest, or
/// lease + K_dev host_pop during active sessions), and returns an authenticated link.
/// </summary>
public interface ISupportRelayTransport
{
    Task<ISupportRelayConnection> ConnectHostAsync(
        string relayUrl,
        SupportRelayHostAuth auth,
        CancellationToken ct);
}

/// <summary>
/// Production WebSocket relay transport for Nexus Assist v3 (Spec Sections 0.2, 5.3, 6.1).
/// - Validates relayUrl against IBrandDirectoryService.IsAllowedRelayUrl BEFORE connecting.
/// - Disables HTTP redirects (zero redirects permitted).
/// - Negotiates subprotocol "nexus-assist-v3".
/// - Enforces MAX_FRAME_BYTES (256 KiB) on receive before buffering.
/// </summary>
public sealed class WebSocketSupportRelayTransport : ISupportRelayTransport
{
    public const string Subprotocol = "nexus-assist-v3";

    private readonly IBrandDirectoryService _directoryService;
    private readonly IAssistClock _clock;
    private readonly Func<SocketsHttpHandler>? _handlerFactory;

    public WebSocketSupportRelayTransport(IBrandDirectoryService directoryService, IAssistClock? clock = null)
        : this(directoryService, clock, handlerFactory: null)
    {
    }

    internal WebSocketSupportRelayTransport(
        IBrandDirectoryService directoryService,
        IAssistClock? clock,
        Func<SocketsHttpHandler>? handlerFactory)
    {
        ArgumentNullException.ThrowIfNull(directoryService);
        _directoryService = directoryService;
        _clock = clock ?? SystemAssistClock.Instance;
        _handlerFactory = handlerFactory;
    }

    public async Task<ISupportRelayConnection> ConnectHostAsync(
        string relayUrl,
        SupportRelayHostAuth auth,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(auth);

        // Strict relay_allowlist check (Spec Section 6.1 & 6.3 step 5) using conservative trusted time when available.
        var trustedNow = auth.TrustedNowUnixSeconds ?? _clock.UtcNowUnixSeconds;
        if (!_directoryService.IsAllowedRelayUrl(relayUrl, trustedNow))
            throw new InvalidOperationException($"Relay URL '{relayUrl}' is not permitted by the verified brand directory relay_allowlist.");

        if (!RelayEndpoint.TryParseStrictWss(relayUrl, out _))
            throw new InvalidOperationException($"Relay URL '{relayUrl}' failed strict wss:// validation.");

        if (auth.HostTicketEnvelope is null && (auth.LeaseEnvelope is null || auth.DeviceKey is null))
            throw new ArgumentException("Host authentication requires either HostTicketEnvelope or LeaseEnvelope + DeviceKey.", nameof(auth));

        if (auth.HostTicketEnvelope is not null && auth.Leg != SupportLeg.Rest)
            throw new InvalidOperationException("host_ticket authentication is strictly restricted to rid_rest during OFFER_OPEN.");

        var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol(Subprotocol);
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);

        // Disable HTTP redirects (Spec Section 0.2 & 6.1: zero HTTP redirects permitted).
        var socketsHandler = _handlerFactory?.Invoke() ?? new SocketsHttpHandler();
        socketsHandler.AllowAutoRedirect = false;
        socketsHandler.ConnectTimeout = TimeSpan.FromSeconds(10);
        var invoker = new System.Net.Http.HttpMessageInvoker(socketsHandler, disposeHandler: true);

        try
        {
            await ws.ConnectAsync(new Uri(relayUrl, UriKind.Absolute), invoker, ct).ConfigureAwait(false);
            if (!string.Equals(ws.SubProtocol, Subprotocol, StringComparison.Ordinal))
                throw new InvalidOperationException($"Relay did not negotiate required subprotocol '{Subprotocol}' (got '{ws.SubProtocol ?? "<none>"}').");

            var conn = new WebSocketSupportRelayConnection(ws, invoker, auth.Rid, auth.Leg);

            // Step 1: Receive relay challenge TEXT frame {"e":"challenge","nonce":"<base64url(16B)>"}.
            var first = await conn.ReceiveAsync(ct).ConfigureAwait(false);
            string? err = null;
            if (first.Kind != RelayFrameKind.Text ||
                !AssistControlMessages.TryParseRelayTextEvent(first.Payload, out var ev, out err) ||
                ev is null ||
                !string.Equals(ev.EventType, "challenge", StringComparison.Ordinal) ||
                !AssistControlMessages.TryBase64UrlDecode(ev.NonceBase64Url, out var relayNonce) ||
                relayNonce.Length != DeviceSignatureContracts.RelayNonceLength)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"Relay did not send a valid 16-byte challenge frame: {err ?? first.Kind.ToString()}");
            }

            // Step 2: Send host hello (ticket OR lease + K_dev PoP).
            string helloJson;
            if (auth.HostTicketEnvelope is not null)
            {
                helloJson = AssistControlMessages.SerializeHostTicketHello(auth.Rid, auth.BuildCredential, auth.HostTicketEnvelope);
            }
            else
            {
                var popSig = DeviceSignatureContracts.SignRelayHostPop(auth.DeviceKey!, auth.SessionId, auth.Rid, relayNonce);
                helloJson = AssistControlMessages.SerializeHostLeaseHello(
                    auth.Rid,
                    auth.BuildCredential,
                    auth.LeaseEnvelope!,
                    auth.DeviceKey!.PublicKeySpkiDer.Span,
                    popSig);
            }

            await conn.SendTextAsync(helloJson, ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            ws.Dispose();
            invoker.Dispose();
            throw;
        }
    }

    private sealed class WebSocketSupportRelayConnection : ISupportRelayConnection
    {
        private static readonly TimeSpan DefaultCloseTimeout = TimeSpan.FromMilliseconds(250);

        private readonly ClientWebSocket _ws;
        private readonly System.Net.Http.HttpMessageInvoker _invoker;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private int _disposed;
        private int _aborted;

        public string Rid { get; }
        public SupportLeg Leg { get; }
        public bool IsOpen => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _aborted) == 0 && _ws.State == WebSocketState.Open;

        public WebSocketSupportRelayConnection(
            ClientWebSocket ws,
            System.Net.Http.HttpMessageInvoker invoker,
            string rid,
            SupportLeg leg)
        {
            _ws = ws;
            _invoker = invoker;
            Rid = rid;
            Leg = leg;
        }

        public async Task SendTextAsync(string text, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task SendBinaryAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
        {
            if (frame.Length > SupportAeadChannel.MaxFrameBytes)
                throw new InvalidOperationException($"Frame length {frame.Length} exceeds MAX_FRAME_BYTES ({SupportAeadChannel.MaxFrameBytes}).");

            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _ws.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task<RelayIncomingFrame> ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[8192];
            using var ms = new MemoryStream();
            WebSocketMessageType? messageType = null;

            while (true)
            {
                var res = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    return new RelayIncomingFrame(
                        RelayFrameKind.Close,
                        Array.Empty<byte>(),
                        (int?)res.CloseStatus,
                        res.CloseStatusDescription);
                }

                messageType ??= res.MessageType;
                if (ms.Length + res.Count > SupportAeadChannel.MaxFrameBytes)
                {
                    using var closeCts = new CancellationTokenSource(DefaultCloseTimeout);
                    await CloseAsync(1009, "frame too large", closeCts.Token).ConfigureAwait(false);
                    throw new InvalidOperationException("Inbound relay frame exceeded MAX_FRAME_BYTES (256 KiB).");
                }

                ms.Write(buffer, 0, res.Count);
                if (res.EndOfMessage)
                    break;
            }

            var kind = messageType == WebSocketMessageType.Text ? RelayFrameKind.Text : RelayFrameKind.Binary;
            return new RelayIncomingFrame(kind, ms.ToArray());
        }

        public async Task CloseAsync(int closeStatus = 1000, string reason = "closed", CancellationToken ct = default)
        {
            using var fallbackCts = ct.CanBeCanceled ? null : new CancellationTokenSource(DefaultCloseTimeout);
            var effectiveCt = fallbackCts?.Token ?? ct;
            try
            {
                if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await _ws.CloseOutputAsync((WebSocketCloseStatus)closeStatus, reason, effectiveCt).ConfigureAwait(false);
                }
            }
            catch
            {
                // Best-effort close.
            }
        }

        public void Abort()
        {
            Interlocked.Exchange(ref _aborted, 1);
            try
            {
                _ws.Abort();
            }
            catch
            {
                // Best-effort abort.
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (Volatile.Read(ref _aborted) == 0)
            {
                using var closeCts = new CancellationTokenSource(DefaultCloseTimeout);
                await CloseAsync(1000, "disposed", closeCts.Token).ConfigureAwait(false);
                if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived or WebSocketState.CloseSent)
                {
                    Abort();
                }
            }

            _ws.Dispose();
            _invoker.Dispose();
            // Do not dispose _sendLock here: an in-flight SendAsync may still release it in its finally block.
        }
    }
}
