using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Auth;

namespace Nexus.Service.Assist.Session;

public sealed partial class AssistSessionCoordinator
{
    private const int MaxConcurrentTunnelStreams = 128;

    /// <summary>Two-priority outbound queue: control, response heads and live-adjacent frames go ahead of bulk chunks.</summary>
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

    private sealed class TunnelStream : IDisposable
    {
        public TunnelStream(SupportTunnelFrame request, SupportSessionPrincipal principal, ulong generation, CancellationToken parentCt)
        {
            Request = request;
            Principal = principal;
            Generation = generation;
            Cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        }

        public SupportTunnelFrame Request { get; }
        public SupportSessionPrincipal Principal { get; }
        public ulong Generation { get; }
        public CancellationTokenSource Cts { get; }
        public SemaphoreSlim Credits { get; } = new(SupportTunnelWire.InitialCredit, int.MaxValue);
        public MemoryStream? Upload { get; set; }
        public uint NextSeq { get; set; }
        public Task? Run { get; set; }

        public void Dispose()
        {
            Cts.Dispose();
            Credits.Dispose();
            Upload?.Dispose();
        }
    }

    private async Task HandleTunnelFrameAsync(SupportTunnelFrame frame, CancellationToken ct)
    {
        switch (frame.Type)
        {
            case SupportTunnelTypes.Req:
                await StartTunnelRequestAsync(frame, ct).ConfigureAwait(false);
                break;

            case SupportTunnelTypes.Chunk:
                ReceiveUploadChunk(frame);
                break;

            case SupportTunnelTypes.End:
                FinishUpload(frame.Id);
                break;

            case SupportTunnelTypes.Cancel:
                if (_tunnelStreams.TryRemove(frame.Id, out var cancelled))
                    CancelTunnelStream(cancelled);
                break;

            case SupportTunnelTypes.Credit:
                if (_tunnelStreams.TryGetValue(frame.Id, out var credited))
                {
                    try { credited.Credits.Release(frame.Credit); }
                    catch (ObjectDisposedException) { }
                }
                break;
        }
    }

    private async Task StartTunnelRequestAsync(SupportTunnelFrame request, CancellationToken ct)
    {
        SupportSessionPrincipal? principal;
        ulong generation;
        CancellationToken dispatchCt;
        string? terminateReason = null;

        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected || _repCredential is null || _brand is null || _clockAnchor is null || _activeLease is null)
                return;

            var nowMono = _clock.MonotonicNowSeconds;
            principal = null;
            generation = 0;
            dispatchCt = CancellationToken.None;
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
                    // Only interactive rep requests reset the idle timer.
                    _idleDeadlineMono = checked(nowMono + IdleTimeoutSeconds);
                    principal = new SupportSessionPrincipal(_sessionId!, _brand.BrandId, _repCredential.RepId);
                    generation = _resumptionGeneration;
                    dispatchCt = _epochIoCts?.Token ?? ct;
                }
            }
        }

        if (terminateReason is not null)
        {
            await TerminateSessionAsync(terminateReason, sendSealedEnd: true, notifyApiDeviceEnd: false).ConfigureAwait(false);
            return;
        }

        if (principal is null)
            return;

        if (_tunnelStreams.Count >= MaxConcurrentTunnelStreams)
        {
            EnqueueTunnelControl(SupportTunnelWire.SerializeJsonRes(request.Id, 429, "{\"error\":\"too_many_streams\"}"), generation);
            return;
        }

        var stream = new TunnelStream(request, principal, generation, dispatchCt);
        if (!_tunnelStreams.TryAdd(request.Id, stream))
        {
            stream.Dispose();
            return;
        }

        if (request.BodyLen > 0)
        {
            stream.Upload = new MemoryStream();
            return;
        }

        LaunchTunnelStream(stream, request.Body);
    }

    private void ReceiveUploadChunk(SupportTunnelFrame frame)
    {
        if (!_tunnelStreams.TryGetValue(frame.Id, out var stream) || stream.Upload is null || stream.Run is not null)
            return;

        var data = frame.Body ?? Array.Empty<byte>();
        if (frame.Seq != stream.NextSeq || stream.Upload.Length + data.Length > stream.Request.BodyLen)
        {
            RejectUpload(stream, 400, "{\"error\":\"bad_upload\"}");
            return;
        }

        stream.NextSeq++;
        stream.Upload.Write(data);
        EnqueueTunnelControl(SupportTunnelWire.SerializeCredit(frame.Id, 1), stream.Generation);
    }

    private void FinishUpload(int id)
    {
        if (!_tunnelStreams.TryGetValue(id, out var stream) || stream.Upload is null || stream.Run is not null)
            return;

        if (stream.Upload.Length != stream.Request.BodyLen)
        {
            RejectUpload(stream, 400, "{\"error\":\"bad_upload\"}");
            return;
        }

        LaunchTunnelStream(stream, stream.Upload.ToArray());
    }

    private void RejectUpload(TunnelStream stream, int status, string bodyJson)
    {
        if (_tunnelStreams.TryRemove(new KeyValuePair<int, TunnelStream>(stream.Request.Id, stream)))
        {
            EnqueueTunnelControl(SupportTunnelWire.SerializeJsonRes(stream.Request.Id, status, bodyJson), stream.Generation);
            CancelTunnelStream(stream);
        }
    }

    private void LaunchTunnelStream(TunnelStream stream, byte[]? body)
    {
        var request = stream.Request;
        stream.Run = Task.Run(async () =>
        {
            try
            {
                var outcome = await _httpDispatcher.DispatchStreamAsync(
                    request,
                    body,
                    stream.Principal,
                    stream.Credits,
                    (frameBytes, bulk, frameCt) => SendTunnelFrameGatedAsync(frameBytes, bulk, stream.Principal.SessionId, stream.Generation, frameCt),
                    stream.Cts.Token).ConfigureAwait(false);

                lock (_gate)
                {
                    if (_state == AssistProtocolState.ActiveConnected && _resumptionGeneration == stream.Generation)
                    {
                        AppendAuditBestEffortLocked(
                            AuditEventTypes.RouteRequest,
                            redactedSummary: $"{request.Method} {outcome.RouteTemplate}",
                            routeTemplate: outcome.RouteTemplate,
                            resultCode: (ushort)Math.Clamp(outcome.Status, 0, ushort.MaxValue));
                    }
                }
            }
            catch (Exception)
            {
                // Cancelled on freeze, session end or rep cancel; the rep already stopped listening.
            }
            finally
            {
                _tunnelStreams.TryRemove(new KeyValuePair<int, TunnelStream>(request.Id, stream));
                stream.Dispose();
                ProgressChangedForTest?.Invoke();
            }
        }, CancellationToken.None);
    }

    private static void CancelTunnelStream(TunnelStream stream)
    {
        try { _ = stream.Cts.CancelAsync(); }
        catch (ObjectDisposedException) { }
        if (stream.Run is null)
            stream.Dispose();
    }

    private void CancelAllTunnelStreams()
    {
        foreach (var id in _tunnelStreams.Keys)
        {
            if (_tunnelStreams.TryRemove(id, out var stream))
                CancelTunnelStream(stream);
        }
    }

    private void EnqueueTunnelControl(byte[] frame, ulong generation)
    {
        lock (_gate)
        {
            if (_state == AssistProtocolState.ActiveConnected && _resumptionGeneration == generation)
                EnqueueOutboundLocked(frame);
        }
    }

    /// <summary>Queues one tunnel frame. Bulk frames re-check lease and directory state and wait until written.</summary>
    private async Task<bool> SendTunnelFrameGatedAsync(
        byte[] framePlaintextUtf8,
        bool bulk,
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

            if (!bulk)
                return _outboundQueue.TryWrite(new OutboundRestRecord(framePlaintextUtf8));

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
