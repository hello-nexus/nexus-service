using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Session;

public enum CobrowseSendResult
{
    Sent,
    NoSession,
    TooLarge,
}

/// <summary>
/// The co-browse pipe. A <c>cb</c> frame is <c>{"t":"cb","d":"&lt;base64&gt;"}</c> on the sealed rest leg and one binary
/// message on the page's local socket; the bytes inside are opaque to the service and forwarded unchanged in both
/// directions. Memory is bounded by the message cap, a fixed number of frames in flight toward the rep (the page is not
/// read while they are all in flight) and a fixed-depth drop-oldest queue toward the page.
/// </summary>
public sealed partial class AssistSessionCoordinator
{
    /// <summary>Largest raw cb message the service accepts from the page. Its base64 form and the JSON envelope fit one sealed frame.</summary>
    public const int MaxCobrowseMessageBytes = 190_000;

    /// <summary>The page's socket was replaced by a newer dashboard document.</summary>
    public const int CobrowseCloseHostReplaced = 4001;

    /// <summary>The session ended.</summary>
    public const int CobrowseCloseSessionEnded = 4002;

    /// <summary>There was no active session when the socket opened.</summary>
    public const int CobrowseCloseNoSession = 4003;

    /// <summary>The page sent a message over the cap.</summary>
    public const int CobrowseCloseMessageTooLarge = 4004;

    private const int CobrowseCredits = 8;
    private const int CobrowseInputQueueDepth = 256;

    private readonly SemaphoreSlim _cobrowseCredits = new(CobrowseCredits, CobrowseCredits);
    private readonly Channel<byte[]> _cobrowseToPage = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(CobrowseInputQueueDepth)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    private int _cobrowsePumpStarted;
    private WebSocket? _cobrowseHost;

    private static int MaxCobrowseEncodedChars => (MaxCobrowseMessageBytes + 2) / 3 * 4;

    /// <summary>
    /// Serves the dashboard document's co-browse socket until it closes. A newer socket replaces an older one;
    /// ending the session closes it. The caller has already authenticated the request as the local dashboard.
    /// </summary>
    public async Task RunCobrowseHostAsync(WebSocket socket, CancellationToken ct)
    {
        WebSocket? replaced = null;
        var inactive = false;
        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected)
            {
                inactive = true;
            }
            else
            {
                replaced = _cobrowseHost;
                _cobrowseHost = socket;
            }
        }

        if (inactive)
        {
            await CloseCobrowseSocketAsync(socket, CobrowseCloseNoSession, "no_session").ConfigureAwait(false);
            return;
        }
        if (replaced is not null)
            await CloseCobrowseSocketAsync(replaced, CobrowseCloseHostReplaced, "host_replaced").ConfigureAwait(false);
        EnsureCobrowsePump();

        var buffer = new byte[MaxCobrowseMessageBytes + 1];
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
                    length += result.Count;
                }
                while (!result.EndOfMessage && length < buffer.Length);

                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                if (!result.EndOfMessage || length > MaxCobrowseMessageBytes)
                {
                    await CloseCobrowseSocketAsync(socket, CobrowseCloseMessageTooLarge, "message_too_large").ConfigureAwait(false);
                    break;
                }
                if (result.MessageType != WebSocketMessageType.Binary || length == 0)
                    continue;
                await SendCobrowseToRepAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_cobrowseHost, socket))
                    _cobrowseHost = null;
            }
        }
    }

    private static async Task CloseCobrowseSocketAsync(WebSocket socket, int code, string reason)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Queues one opaque message to the rep. Waits for one of the in-flight credits, so a page that outruns the
    /// relay leg is not read until frames drain; the credit returns once the frame is written (or refused).
    /// </summary>
    public async Task<CobrowseSendResult> SendCobrowseToRepAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        if (message.Length == 0)
            return CobrowseSendResult.NoSession;
        if (message.Length > MaxCobrowseMessageBytes)
            return CobrowseSendResult.TooLarge;

        string sessionId;
        ulong generation;
        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected || _restPhase != RestWirePhase.ActiveAead || _sessionId is null)
                return CobrowseSendResult.NoSession;
            sessionId = _sessionId;
            generation = _resumptionGeneration;
        }

        await _cobrowseCredits.WaitAsync(ct).ConfigureAwait(false);
        byte[] frame;
        try
        {
            var buffer = new ArrayBufferWriter<byte>(message.Length * 4 / 3 + 32);
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                w.WriteString("t", "cb");
                w.WriteBase64String("d", message.Span);
                w.WriteEndObject();
            }
            frame = buffer.WrittenSpan.ToArray();
        }
        catch
        {
            _cobrowseCredits.Release();
            throw;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SendBulkFrameGatedAsync(frame, sessionId, generation, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
            finally
            {
                _cobrowseCredits.Release();
            }
        }, CancellationToken.None);
        return CobrowseSendResult.Sent;
    }

    /// <summary>Reads <c>d</c> from a rep <c>cb</c> frame (or its <c>cb_in</c> alias) without looking inside it.</summary>
    internal static bool TryParseCobrowseFrame(ReadOnlySpan<byte> plaintextUtf8, out byte[] input)
    {
        input = Array.Empty<byte>();
        // The type tag is the first member of every frame the page and the rep encode; a cheap prefix test keeps
        // every other frame (liveness, control) off the JSON parser.
        if (!plaintextUtf8.StartsWith("{\"t\":\"cb\""u8) && !plaintextUtf8.StartsWith("{\"t\":\"cb_in\""u8))
            return false;
        if (!StrictJsonReader.ValidateStructure(plaintextUtf8, out _))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(plaintextUtf8.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("t", out var t) || t.ValueKind != JsonValueKind.String
                || t.GetString() is not ("cb" or "cb_in")
                || !root.TryGetProperty("d", out var d) || d.ValueKind != JsonValueKind.String
                || d.GetString() is not { Length: > 0 } text
                || text.Length > MaxCobrowseEncodedChars)
            {
                return false;
            }
            var decoded = new byte[text.Length / 4 * 3 + 3];
            if (!Convert.TryFromBase64String(text, decoded, out var written) || written == 0)
                return false;
            input = decoded.AsSpan(0, written).ToArray();
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task HandleRepCobrowseFrameAsync(byte[] input, CancellationToken ct)
    {
        string? terminateReason = null;
        var accepted = false;

        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected || _repCredential is null || _brand is null || _clockAnchor is null || _activeLease is null)
                return;

            var nowMono = _clock.MonotonicNowSeconds;
            if (nowMono >= _localMaxSessionMono)
            {
                terminateReason = "session_limit_reached";
            }
            else if (nowMono >= _leaseDeadlineMono)
            {
                terminateReason = "lease_expired";
            }
            else if (nowMono >= _idleDeadlineMono)
            {
                terminateReason = "idle_timeout";
            }
            else
            {
                var estNow = _clockAnchor.EstimateServerNow(nowMono);
                if (!_directoryService.TryFindActiveBrandForApp(_appId!, estNow, out var activeBrand, out _) ||
                    activeBrand is null ||
                    !string.Equals(activeBrand.BrandId, _brand.BrandId, StringComparison.Ordinal))
                {
                    terminateReason = "directory_invalid";
                }
                else
                {
                    // Any rep frame is interactive activity.
                    _idleDeadlineMono = checked(nowMono + IdleTimeoutSeconds);
                    accepted = true;
                }
            }
        }

        if (terminateReason is not null)
        {
            await TerminateSessionAsync(terminateReason, sendSealedEnd: true, notifyApiDeviceEnd: false).ConfigureAwait(false);
            return;
        }

        if (accepted)
        {
            EnsureCobrowsePump();
            _cobrowseToPage.Writer.TryWrite(input);
        }
    }

    private void EnsureCobrowsePump()
    {
        if (Interlocked.Exchange(ref _cobrowsePumpStarted, 1) != 0)
            return;
        _ = Task.Run(PumpCobrowseToPageAsync);
    }

    private async Task PumpCobrowseToPageAsync()
    {
        try
        {
            await foreach (var message in _cobrowseToPage.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                WebSocket? host;
                lock (_gate)
                    host = _cobrowseHost;
                if (host is null || host.State != WebSocketState.Open)
                    continue;
                try
                {
                    await host.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
                {
                    // A closing page socket never stalls the rep's later frames.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Drops queued rep input so a new session never replays an old one's.</summary>
    private void ResetCobrowseLocked()
    {
        while (_cobrowseToPage.Reader.TryRead(out _))
        {
        }
    }

    /// <summary>Detaches the page's socket when the session ends; the caller closes it outside the lock.</summary>
    private WebSocket? TakeCobrowseHostLocked()
    {
        var host = _cobrowseHost;
        _cobrowseHost = null;
        return host;
    }

    /// <summary>Most one signed checkpoint per this many milliseconds for rep changes; the rest of a burst is written as one summary entry.</summary>
    private const ulong RepChangeCheckpointWindowMs = 3000;

    private const int MaxRepBatchSummaryChars = 480;

    private readonly Lock _repBatchLock = new();
    private readonly Dictionary<(string Method, string Template), int> _repPendingChanges = new();
    private ulong _repBatchLastFlushMonoMs;
    private bool _repBatchFlushedOnce;
    private Timer? _repBatchTimer;

    /// <summary>
    /// Records one rep-marked request that reached the service, so the receipt shows what the rep did.
    /// Only the method, the route template and the status are written. A successful change needs a signed
    /// checkpoint, and signing uses the device key, so changes inside the window are buffered and written as one entry.
    /// </summary>
    public void AuditRepRequest(string method, string routeTemplate, int status)
    {
        var isChange = !(string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase));
        var resultCode = (ushort)Math.Clamp(status, 0, ushort.MaxValue);
        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected)
                return;
            if (!isChange || status is < 200 or >= 300)
            {
                AppendAuditBestEffortLocked(
                    AuditEventTypes.RouteRequest,
                    redactedSummary: $"{method} {routeTemplate}",
                    routeTemplate: routeTemplate,
                    routeClass: isChange ? AuditRouteClasses.Change : AuditRouteClasses.View,
                    resultCode: resultCode);
                return;
            }

            bool flushNow;
            lock (_repBatchLock)
            {
                var key = (method, routeTemplate);
                _repPendingChanges[key] = _repPendingChanges.GetValueOrDefault(key) + 1;
                flushNow = !_repBatchFlushedOnce || _clock.MonotonicNowMs - _repBatchLastFlushMonoMs >= RepChangeCheckpointWindowMs;
                if (!flushNow)
                {
                    _repBatchTimer ??= new Timer(_ => OnRepBatchTimer());
                    _repBatchTimer.Change((int)RepChangeCheckpointWindowMs, Timeout.Infinite);
                }
            }
            if (flushNow)
                FlushRepChangeBatch(_localSessionId, _sessionId, _transcriptHash?.ToArray());
        }
    }

    private void OnRepBatchTimer()
    {
        lock (_gate)
        {
            if (_state == AssistProtocolState.ActiveConnected)
                FlushRepChangeBatch(_localSessionId, _sessionId, _transcriptHash?.ToArray());
        }
    }

    /// <summary>Writes the buffered rep changes as one signed entry. The end of a session calls it before the chain is finalized.</summary>
    private void FlushRepChangeBatch(string? localSessionId, string? sessionId, byte[]? transcriptHash, bool endOfSession = false)
    {
        List<KeyValuePair<(string Method, string Template), int>> batch;
        lock (_repBatchLock)
        {
            _repBatchTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            batch = [.. _repPendingChanges];
            _repPendingChanges.Clear();
            if (endOfSession)
            {
                _repBatchTimer?.Dispose();
                _repBatchTimer = null;
                _repBatchFlushedOnce = false;
            }
            else if (batch.Count > 0)
            {
                _repBatchFlushedOnce = true;
                _repBatchLastFlushMonoMs = _clock.MonotonicNowMs;
            }
        }
        if (batch.Count == 0 || string.IsNullOrEmpty(localSessionId))
            return;

        string template;
        string summary;
        if (batch.Count == 1 && batch[0].Value == 1)
        {
            template = batch[0].Key.Template;
            summary = $"{batch[0].Key.Method} {template}";
        }
        else
        {
            var total = 0;
            var parts = new List<string>(batch.Count);
            foreach (var entry in batch)
            {
                total += entry.Value;
                parts.Add(entry.Value == 1 ? $"{entry.Key.Method} {entry.Key.Template}" : $"{entry.Key.Method} {entry.Key.Template} x{entry.Value}");
            }
            template = "batch";
            summary = $"{total} changes: {string.Join(", ", parts)}";
            if (summary.Length > MaxRepBatchSummaryChars)
                summary = summary[..MaxRepBatchSummaryChars];
        }

        try
        {
            lock (_auditLifecycleLock)
            {
                _auditStore.Append(
                    localSessionId,
                    new AuditEntryInput(
                        EventType: AuditEventTypes.RouteRequest,
                        TimestampMonoMs: _clock.MonotonicNowMs,
                        TimestampUtcMs: _clock.UtcNowUnixMs,
                        SessionId: sessionId ?? string.Empty,
                        TranscriptHash: transcriptHash,
                        RouteTemplate: template,
                        RouteClass: AuditRouteClasses.Change,
                        ResultCode: 200,
                        RedactedSummary: summary));
            }
        }
        catch
        {
            // A failed signature leaves the chain as it was; the session end checkpoint still covers every earlier entry.
        }
    }

    /// <summary>Two-priority outbound queue: control and live-adjacent frames go ahead of bulk frames.</summary>
    private sealed class RestOutbox
    {
        private readonly ConcurrentQueue<OutboundRestRecord> _high = new();
        private readonly ConcurrentQueue<OutboundRestRecord> _bulk = new();
        private readonly SemaphoreSlim _signal = new(0);
        private volatile bool _completed;

        public bool TryWrite(OutboundRestRecord record)
        {
            if (_completed)
                return false;
            (record.IsBulk ? _bulk : _high).Enqueue(record);
            _signal.Release();
            return true;
        }

        public void TryComplete()
        {
            _completed = true;
            _signal.Release();
        }

        public bool TryRead(out OutboundRestRecord record) => _high.TryDequeue(out record) || _bulk.TryDequeue(out record);

        public async IAsyncEnumerable<OutboundRestRecord> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
        {
            while (true)
            {
                await _signal.WaitAsync(ct).ConfigureAwait(false);
                if (TryRead(out var record))
                    yield return record;
                else if (_completed)
                    yield break;
            }
        }
    }

    /// <summary>Queues one bulk frame after re-checking lease, ceilings and directory state, and waits until it is written.</summary>
    private async Task<bool> SendBulkFrameGatedAsync(
        byte[] framePlaintextUtf8,
        string sessionId,
        ulong generation,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return false;

        TaskCompletionSource<bool>? sentTcs = null;
        string? terminateReason = null;
        string? freezeReason = null;
        long? freezeDeadlineMono = null;

        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected
                || _resumptionGeneration != generation
                || _outboundQueue is null
                || _brand is null
                || _clockAnchor is null
                || !string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
            {
                return false;
            }

            var authSnap = _authSessionManager.GetSnapshot();
            if (authSnap.State != Auth.SupportSessionState.Active
                || !string.Equals(authSnap.ActiveSessionId, sessionId, StringComparison.Ordinal))
            {
                return false;
            }

            var nowMono = _clock.MonotonicNowSeconds;
            if (nowMono >= _localMaxSessionMono)
            {
                terminateReason = "session_limit_reached";
            }
            else if (nowMono >= _leaseDeadlineMono)
            {
                terminateReason = "lease_expired";
            }
            else if (nowMono >= _idleDeadlineMono)
            {
                terminateReason = "idle_timeout";
            }
            else if (_livenessDeadlineMono > 0 && nowMono >= _livenessDeadlineMono)
            {
                freezeReason = "liveness_timeout";
                freezeDeadlineMono = checked(_livenessDeadlineMono + ReconnectWindowSeconds);
            }
            else
            {
                var estNow = _clockAnchor.EstimateServerNow(nowMono);
                if (!_directoryService.TryGetActiveDirectory(estNow, out var dir, out var dirFail) || dir is null)
                {
                    terminateReason = dirFail == BrandDirectoryFailure.GlobalKillSwitchActive
                        ? "global_kill_switch"
                        : "directory_invalid";
                }
                else
                {
                    var currentBrand = dir.FindBrandById(_brand.BrandId);
                    if (currentBrand is null || currentBrand.Status != BrandStatus.Active)
                    {
                        terminateReason = "brand_suspended";
                    }
                    else if (IsSigningKidRevoked(dir, _repCredential?.SigningKid)
                        || IsSigningKidRevoked(dir, _activeLease?.SigningKid)
                        || IsSigningKidRevoked(dir, _hostTicket?.SigningKid))
                    {
                        terminateReason = "api_key_revoked";
                    }
                    else
                    {
                        sentTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (!_outboundQueue.TryWrite(new OutboundRestRecord(framePlaintextUtf8, SentCompletion: sentTcs, IsBulk: true)))
                            return false;
                    }
                }
            }
        }

        if (terminateReason is not null)
        {
            var reason = terminateReason;
            _ = Task.Run(() => TerminateSessionAsync(reason, sendSealedEnd: true, notifyApiDeviceEnd: false));
            return false;
        }

        if (freezeReason is not null)
        {
            var fReason = freezeReason;
            var fDeadline = freezeDeadlineMono;
            _ = Task.Run(() => FreezeForResumptionAsync(fReason, explicitReconnectDeadlineMono: fDeadline));
            return false;
        }

        if (sentTcs is null)
            return false;

        try
        {
            return await sentTcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
