using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Enrollment;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Nexus.Service.Auth;
using Nexus.Service.Sockets;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// Owns at most one Nexus Assist v3 session at a time on the PC (Initiator A).
/// Implements Spec Sections 0.2, 2.1-2.2, 3.5, 3.8, 4, 5.1-5.4, 6.1, 7.1, 7.2 (liveness),
/// 7.5 (local audit chain), and Section 9 (abort table).
///
/// Concurrency invariant (Spec Sections 4 &amp; 7.2):
/// - All state, epoch, generation, deadline, and liveness transitions serialize under _gate.
/// - _gate is NEVER held across network sends or HTTP calls.
/// - Outbound sealed frames on rid_rest are enqueued under _gate into a single FIFO channel
///   per (epoch, resumption_generation) and drained outside _gate by one writer task.
/// </summary>
public sealed class AssistSessionCoordinator : IHostedService, IAsyncDisposable
{
    public const int OfferTtlSeconds = 600;
    public const int MaxCPaceAttempts = 3;
    public const int AttemptTimeoutSeconds = 30;
    public const int ClientReadyTimeoutSeconds = 10;
    public const int IdentityPromptTimeoutSeconds = 60;
    public const int ReconnectWindowSeconds = 60;
    public const int ResumptionStageTimeoutSeconds = 10;
    public const int MaxUncommittedR1Retries = 3;
    public const uint MaxReconnectEpochs = 20;
    public const int LivenessProbeIntervalSeconds = 15;
    public const int IdleTimeoutSeconds = 600;
    public const string OfferBurnedUiMessage = "Code expired after too many failed attempts";

    private enum RestWirePhase
    {
        None = 0,
        InitialHandshake = 1,
        AwaitingClientFinishAck = 2,
        ActiveAead = 3,
        ResumptionHandshake = 4,
        AwaitingResumeClientReady = 5,
    }

    private sealed class InFlightHandshakeAttempt : IDisposable
    {
        public required byte[] ClientNonce { get; init; }
        public required byte[] ClientInitBytes { get; init; }
        public required byte[] ServerCPaceBytes { get; init; }
        public required byte[] ServerNonce { get; init; }
        public required byte[] Sid { get; init; }
        public required byte[] Ci { get; init; }
        public required byte[] AdA { get; init; }
        public required byte[] Ya { get; init; }
        public required byte[] ConsoleKeySpkiDer { get; init; }
        public required RepCredentialPayload RepCredential { get; init; }
        public required LeasePayload InitialLease { get; init; }
        public required LeaseValidationResult LeaseValidation { get; init; }
        public required CPaceX25519Sha512.Party Party { get; init; }
        public required long AttemptDeadlineMono { get; init; }
        public bool ClientCPaceReceived { get; set; }

        public void Dispose()
        {
            Party.Dispose();
        }
    }

    private sealed class StagedResumption : IDisposable
    {
        public required uint TargetEpoch { get; init; }
        public required ulong Generation { get; init; }
        public required byte[] ResumptionHash { get; init; }
        public required LeasePayload Lease { get; init; }
        public required LeaseValidationResult LeaseValidation { get; init; }
        public required AssistEpochKeys StagedKeys { get; set; }
        public required long StageDeadlineMono { get; init; }

        public void Dispose()
        {
            StagedKeys.Dispose();
        }
    }

    private readonly record struct OutboundRestRecord(
        byte[] PlaintextUtf8,
        bool IsRekeySignal = false,
        bool IsTerminalEnd = false,
        TaskCompletionSource<bool>? SentCompletion = null);

    private enum ExtensionState
    {
        None = 0,
        PendingCommit = 1,
        Confirmed = 2,
    }

    private readonly Lock _gate = new();
    private readonly IBrandDirectoryService _directoryService;
    private readonly IDeviceIdentityKeyProvider _deviceKeyProvider;
    private readonly ISmbiosProofChecker _smbiosProofChecker;
    private readonly ILocalAuditChainStore _auditStore;
    private readonly IAssistApiClient _apiClient;
    private readonly ISupportRelayTransport _relayTransport;
    private readonly SupportHttpDispatcher _httpDispatcher;
    private readonly SupportSessionManager _authSessionManager;
    private readonly MultiplexHub? _multiplexHub;
    private readonly ISupportHostUiSink _uiSink;
    private readonly INativeApprovalService _nativeApproval;
    private readonly ISessionEnvironmentMonitor _environmentMonitor;
    private readonly IAppEligibilityChecker _appEligibility;
    private readonly IAssistClock _clock;
    private readonly Func<bool> _isWindows;
    private static readonly TimeSpan TeardownDrainTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PostAbortDrainTimeout = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan TerminalSessionEndSendTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan DeviceEndNotificationTimeout = TimeSpan.FromSeconds(3);
    private int _deadlineTaskWaitCountForTest;
    private Nexus.Service.Store.StoreProvenanceStore? _provenanceStore;
    private Action<string, string>? _provenanceRevokedHandler;

    private readonly AssistCoordinatorOptions _options;

    private readonly HashSet<string> _revokedSessionIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _completedClientNonces = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenResumptionNonces = new(StringComparer.Ordinal);

    // Core session state guarded by _gate
    private AssistProtocolState _state = AssistProtocolState.Off;
    private RestWirePhase _restPhase = RestWirePhase.None;
    private bool _startingOffer;
    private string? _startingOfferAppId;
    private bool _startingOfferAborted;
    private string? _startingOfferAbortReason;
    private CancellationTokenSource? _startingOfferCts;
    private string? _startingOfferOwnerUserId;
    private int? _startingOfferOwnerSessionId;
    private string? _ownerUserId;
    private int? _ownerSessionId;
    private string? _localSessionId;
    private string? _sessionId;
    private string? _appId;
    private BrandEntry? _brand;
    private string? _locator4;
    private string? _ridRest;
    private string? _ridLive;
    private string? _relayUrl;
    private HostTicketPayload? _hostTicket;
    private AssistServerClockAnchor? _clockAnchor;
    private byte[]? _prsBytes;
    private long _offerDeadlineMono;
    private bool _offerConsumed;
    private int _cpaceAttempts;
    private InFlightHandshakeAttempt? _inFlightAttempt;

    // Authenticated session state (after ClientCPace KC_B succeeds)
    private RepCredentialPayload? _repCredential;
    private byte[]? _consoleKeySpkiDer;
    private byte[]? _transcriptHash;
    private LeasePayload? _activeLease;
    private long _leaseDeadlineMono;
    private long _localMaxSessionMono;
    private long _initialMaxSessionExpUnix;
    private long _sessionStartExpBaseUnix;
    private long _idleDeadlineMono;
    private long _clientReadyDeadlineMono;
    private long _identityPromptDeadlineMono;
    private string? _pendingApprovalId;
    private long _activeStartedAtMono;

    // Single customer-approved extension state (Spec Sections 5.2, 5.3, 7.3)
    private const int ExtensionPromptTimeoutSeconds = 60;
    private ExtensionState _extensionState = ExtensionState.None;
    private long _pendingExtensionOldMaxExpUnix;
    private long _pendingExtensionMaxExpUnix;
    private long _pendingLocalMaxSessionMono;
    private string? _pendingExtensionNonce;
    private long _pendingExtensionIatUnix;
    private bool _pendingExtensionInFlight;
    private long _confirmedExtensionMaxExpUnix;
    private string? _pendingExtensionApprovalId;
    private long _extensionPromptDeadlineMono;

    // Epoch & resumption state
    private uint _currentEpoch;
    private ulong _resumptionGeneration;
    private AssistEpochKeys? _currentEpochKeys;
    private SupportAeadChannel? _restAead;
    private SupportAeadChannel? _liveAead;
    private long _reconnectDeadlineMono;
    private long _resumeReadyDeadlineMono;
    private int _uncommittedR1Retries;
    private int _consecutiveImmediateDisconnects;
    private StagedResumption? _stagedResumption;

    // Liveness state (Spec Section 7.2)
    private bool _livenessOutstanding;
    private string? _pendingLivenessChallengeId;
    private string? _pendingLivenessNonce;
    private long _livenessDeadlineMono;
    private long _nextLivenessProbeMono;

    // Live download indicator state and export audit barrier (Spec Sections 7.1, 7.5, PLAN Section 4.8)
    private readonly Lock _auditLifecycleLock = new();
    private static readonly AsyncLocal<bool> IsInsideExportHandler = new();
    private AssistExportActivitySnapshot? _activeExport;
    private readonly List<AssistExportActivitySnapshot> _completedExports = new();
    private readonly HashSet<Task> _activeExportTasks = new();
    private int _activeExportCount;
    private int _liveFramesReceivedForTest;
    internal Func<Task>? OnBeforeExportStartAuditForTest { get; set; }
    internal Func<Task>? OnBeforeExportCompletionAuditForTest { get; set; }
    internal Action? OnExportAuditBarrierWaitForTest { get; set; }
    internal event Action? ProgressChangedForTest;
    internal int LiveFramesReceivedForTest => Volatile.Read(ref _liveFramesReceivedForTest);
    internal bool HasActiveExportTasksForTest => Volatile.Read(ref _activeExportCount) > 0;

    // Transport & background loops
    private ISupportRelayConnection? _restConn;
    private ISupportRelayConnection? _liveConn;
    private SupportLiveWebSocketAdapter? _liveAdapter;
    private Channel<OutboundRestRecord>? _outboundQueue;
    private Task? _restWriterTask;
    private CancellationTokenSource? _epochIoCts;
    private CancellationTokenSource? _sessionLifetimeCts;
    private Task? _deadlineTask;
    private Task? _activeTerminationTask;
    private int _disposed;

    public AssistSessionCoordinator(
        IBrandDirectoryService directoryService,
        IDeviceIdentityKeyProvider deviceKeyProvider,
        ISmbiosProofChecker smbiosProofChecker,
        ILocalAuditChainStore auditStore,
        IAssistApiClient apiClient,
        ISupportRelayTransport relayTransport,
        SupportHttpDispatcher httpDispatcher,
        SupportSessionManager authSessionManager,
        AssistCoordinatorOptions options,
        MultiplexHub? multiplexHub = null,
        ISupportHostUiSink? uiSink = null,
        INativeApprovalService? nativeApproval = null,
        ISessionEnvironmentMonitor? environmentMonitor = null,
        IAppEligibilityChecker? appEligibility = null,
        IAssistClock? clock = null)
        : this(
            directoryService,
            deviceKeyProvider,
            smbiosProofChecker,
            auditStore,
            apiClient,
            relayTransport,
            httpDispatcher,
            authSessionManager,
            options,
            multiplexHub,
            uiSink,
            nativeApproval,
            environmentMonitor,
            appEligibility,
            clock,
            isWindows: null)
    {
    }

    internal AssistSessionCoordinator(
        IBrandDirectoryService directoryService,
        IDeviceIdentityKeyProvider deviceKeyProvider,
        ISmbiosProofChecker smbiosProofChecker,
        ILocalAuditChainStore auditStore,
        IAssistApiClient apiClient,
        ISupportRelayTransport relayTransport,
        SupportHttpDispatcher httpDispatcher,
        SupportSessionManager authSessionManager,
        AssistCoordinatorOptions options,
        MultiplexHub? multiplexHub,
        ISupportHostUiSink? uiSink,
        INativeApprovalService? nativeApproval,
        ISessionEnvironmentMonitor? environmentMonitor,
        IAppEligibilityChecker? appEligibility,
        IAssistClock? clock,
        Func<bool>? isWindows)
    {
        _directoryService = directoryService ?? throw new ArgumentNullException(nameof(directoryService));
        _deviceKeyProvider = deviceKeyProvider ?? throw new ArgumentNullException(nameof(deviceKeyProvider));
        _smbiosProofChecker = smbiosProofChecker ?? throw new ArgumentNullException(nameof(smbiosProofChecker));
        _auditStore = auditStore ?? throw new ArgumentNullException(nameof(auditStore));
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _relayTransport = relayTransport ?? throw new ArgumentNullException(nameof(relayTransport));
        _httpDispatcher = httpDispatcher ?? throw new ArgumentNullException(nameof(httpDispatcher));
        _authSessionManager = authSessionManager ?? throw new ArgumentNullException(nameof(authSessionManager));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _multiplexHub = multiplexHub;
        _uiSink = uiSink ?? NullSupportHostUiSink.Instance;
        _nativeApproval = nativeApproval ?? FailClosedNativeApprovalService.Instance;
        _environmentMonitor = environmentMonitor ?? NullSessionEnvironmentMonitor.Instance;
        _appEligibility = appEligibility ?? FailClosedAppEligibilityChecker.Instance;
        _clock = clock ?? SystemAssistClock.Instance;
        _isWindows = isWindows ?? OperatingSystem.IsWindows;

        _environmentMonitor.EnvironmentTriggered += OnEnvironmentTriggered;
    }

    public AssistProtocolState State
    {
        get { lock (_gate) return _state; }
    }

    public string? ActiveSessionId
    {
        get { lock (_gate) return _sessionId; }
    }

    public string? ActiveLocalSessionId
    {
        get { lock (_gate) return _localSessionId; }
    }

    public uint CurrentEpoch
    {
        get { lock (_gate) return _currentEpoch; }
    }

    public int CPaceAttempts
    {
        get { lock (_gate) return _cpaceAttempts; }
    }

    public long LeaseDeadlineMonoSeconds
    {
        get { lock (_gate) return _leaseDeadlineMono; }
    }

    public long ReconnectDeadlineMonoSeconds
    {
        get { lock (_gate) return _reconnectDeadlineMono; }
    }

    public long LivenessDeadlineMonoSeconds
    {
        get { lock (_gate) return _livenessDeadlineMono; }
    }

    public bool IsPrsPresentInMemory
    {
        get { lock (_gate) return _prsBytes is not null; }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _auditStore.RecoverUnclosedSessions(_clock.MonotonicNowMs, _clock.UtcNowUnixMs);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await TerminateSessionAsync("service_stop", sendSealedEnd: true, notifyApiDeviceEnd: true, apiEndCancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal void AttachProvenanceStore(Nexus.Service.Store.StoreProvenanceStore provenance)
    {
        ArgumentNullException.ThrowIfNull(provenance);
        lock (_gate)
        {
            if (_provenanceStore is not null && _provenanceRevokedHandler is not null)
            {
                _provenanceStore.CapabilityRevokedOrRemoved -= _provenanceRevokedHandler;
            }
            _provenanceStore = provenance;
            _provenanceRevokedHandler = (appId, reason) =>
                NotifyAppCapabilityRevokedOrRemoved(appId, string.Equals(reason, "app_removed", StringComparison.Ordinal));
            _provenanceStore.CapabilityRevokedOrRemoved += _provenanceRevokedHandler;
        }
    }

    /// <summary>
    /// Returns the OS user SID and WTS session id that opened the active offer/session, if any.
    /// </summary>
    public bool TryGetActiveSessionOwner(out string? ownerUserId, out int? ownerSessionId)
    {
        lock (_gate)
        {
            if (_startingOffer && !string.IsNullOrEmpty(_startingOfferOwnerUserId))
            {
                ownerUserId = _startingOfferOwnerUserId;
                ownerSessionId = _startingOfferOwnerSessionId;
                return true;
            }
            if (_state is not (AssistProtocolState.Off or AssistProtocolState.Ended)
                && !string.IsNullOrEmpty(_ownerUserId))
            {
                ownerUserId = _ownerUserId;
                ownerSessionId = _ownerSessionId;
                return true;
            }

            ownerUserId = null;
            ownerSessionId = null;
            return false;
        }
    }

    /// <summary>
    /// Returns true if the given OS caller identity matches the desktop caller that opened
    /// the current offer/session, or if no owner-bound offer/session is active.
    /// </summary>
    public bool IsCallerAuthorizedForActiveSession(string? callerUserId, int callerSessionId)
    {
        lock (_gate)
        {
            string? ownerUser;
            int? ownerSession;
            if (_startingOffer && !string.IsNullOrEmpty(_startingOfferOwnerUserId))
            {
                ownerUser = _startingOfferOwnerUserId;
                ownerSession = _startingOfferOwnerSessionId;
            }
            else if (_state is not (AssistProtocolState.Off or AssistProtocolState.Ended)
                && !string.IsNullOrEmpty(_ownerUserId))
            {
                ownerUser = _ownerUserId;
                ownerSession = _ownerSessionId;
            }
            else
            {
                return true;
            }

            if (string.IsNullOrEmpty(callerUserId)
                || !string.Equals(ownerUser, callerUserId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (ownerSession.HasValue && ownerSession.Value >= 0 && callerSessionId != ownerSession.Value)
            {
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Fixed format for consentVersion: YYYY-MM-DD-vN (e.g. "2026-12-15-v1"), max 32 ASCII chars,
    /// with a real calendar date validated via DateOnly.TryParseExact.
    /// </summary>
    internal static bool IsValidConsentVersion(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < 13 || value.Length > 32)
            return false;

        if (value[10] != '-' || value[11] != 'v')
            return false;
        if (value[12] < '1' || value[12] > '9')
            return false;
        for (int i = 13; i < value.Length; i++)
            if (value[i] < '0' || value[i] > '9') return false;

        return DateOnly.TryParseExact(
            value.AsSpan(0, 10),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out _);
    }

    /// <summary>
    /// Creates a new support offer at nexus-api, verifies the host ticket and relay URL against
    /// the K_dir brand directory, parks the host socket on rid_rest, and publishes code display data
    /// (Spec Sections 2.1, 2.2, 6.1, 6.3).
    /// </summary>
    public async Task<StartOfferResult> StartOfferAsync(
        string appId,
        CancellationToken ct = default,
        string? ownerUserId = null,
        int? ownerSessionId = null,
        string? consentVersion = null)
    {
        if (string.IsNullOrWhiteSpace(appId))
            return StartOfferResult.Fail("appId is required.");
        string? normalizedConsentVersion = null;
        if (consentVersion is not null)
        {
            var trimmed = consentVersion.Trim();
            if (!IsValidConsentVersion(trimmed))
                return StartOfferResult.Fail("Invalid consentVersion format.");
            normalizedConsentVersion = trimmed;
        }

        CancellationTokenSource startCts;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_startingOffer || _state is not (AssistProtocolState.Off or AssistProtocolState.Ended))
                return StartOfferResult.Fail($"A support offer or session is already active (state: {_state}).");
            _startingOffer = true;
            _startingOfferAppId = appId;
            _startingOfferAborted = false;
            _startingOfferAbortReason = null;
            _startingOfferOwnerUserId = ownerUserId;
            _startingOfferOwnerSessionId = ownerSessionId;
            startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _startingOfferCts = startCts;
        }

        var startCt = startCts.Token;
        byte[]? prsBytes = null;
        ISupportRelayConnection? parkedConn = null;

        try
        {
            // 0. Windows fail-closed guard: offers MUST be refused on Windows if native approval
            //    or OS session environment monitoring is not wired (null/fail-closed stubs).
            if (_isWindows())
            {
                if (_environmentMonitor is NullSessionEnvironmentMonitor)
                    return StartOfferResult.Fail("Session environment monitor is not configured on Windows (fail closed).");
                if (_nativeApproval is FailClosedNativeApprovalService)
                    return StartOfferResult.Fail("Native approval service is not configured on Windows (fail closed).");
            }

            // 1. App eligibility (Marketplace StoreSignature + support.assist capability).
            if (!_appEligibility.IsAppEligible(appId, out var appErr))
                return StartOfferResult.Fail(appErr ?? "Calling app is not eligible for Remote Assist.");

            // 2. Verify active, unexpired brand directory and entry point (Spec Section 6.1).
            var preNetNow = _clock.UtcNowUnixSeconds;
            if (!_directoryService.TryFindActiveBrandForApp(appId, preNetNow, out var brand, out var dirFailure) || brand is null)
                return StartOfferResult.Fail($"Brand directory rejected app '{appId}': {dirFailure}.");

            // 3. SMBIOS Method 1 PC proof (Spec Section 6.3).
            var proof = _smbiosProofChecker.Check(brand);
            if (!proof.IsMatched)
                return StartOfferResult.Fail(proof.FailureReason ?? "PC did not match brand SMBIOS proof policy.");

            // 4. Fail closed if local audit chain integrity is compromised.
            if (_auditStore.IsChainIntegrityCompromised)
                return StartOfferResult.Fail("Local audit chain integrity is compromised (fail closed).");

            if (!_deviceKeyProvider.TryGetOrCreateKey(out var deviceKey, out var keyStatus) || deviceKey is null)
                return StartOfferResult.Fail($"Device identity key unavailable: {keyStatus.Reason ?? keyStatus.State.ToString()}.");

            // 5. Generate PRS (6 secret digits via rejection sampling) and local_session_id.
            var localSessionId = Guid.NewGuid().ToString("D");
            prsBytes = SupportCodeGenerator.GenerateSecretPrsBytes();

            // 6. Request one-time offer challenge from nexus-api and sign offer registration.
            var challengeResp = await _apiClient.RequestOfferChallengeAsync(brand.BrandId, deviceKey.FingerprintHex, startCt).ConfigureAwait(false);
            var mfg = proof.ReportedManufacturer ?? string.Empty;
            var model = proof.ReportedModel ?? "Unknown";

            var offerSig = DeviceSignatureContracts.SignOfferRegistration(
                deviceKey,
                challengeResp.Challenge,
                brand.BrandId,
                appId,
                mfg,
                model,
                _options.ServiceVersion,
                _options.WebCommit);

            var monoReqStart = _clock.MonotonicNowSeconds;
            var offerResp = await _apiClient.CreateOfferAsync(
                new AssistCreateOfferRequest(
                    BrandId: brand.BrandId,
                    AppId: appId,
                    SmbiosManufacturer: mfg,
                    SmbiosModel: model,
                    ServiceVersion: _options.ServiceVersion,
                    WebCommit: _options.WebCommit,
                    DeviceKeySpkiDer: deviceKey.PublicKeySpkiDer.ToArray(),
                    DeviceKeyFp: deviceKey.FingerprintHex,
                    Challenge: challengeResp.Challenge,
                    OfferSignature: offerSig),
                startCt).ConfigureAwait(false);
            var monoReqEnd = _clock.MonotonicNowSeconds;

            // 7. Conservative monotonic clock anchor (rtt_sec <= 15).
            if (!AssistServerClockAnchor.TryCreate(monoReqStart, monoReqEnd, offerResp.ServerTimeUnixSeconds, out var clockAnchor, out var clockErr) || clockAnchor is null)
                return StartOfferResult.Fail(clockErr ?? "Clock anchor validation failed.");

            var estimatedNow = clockAnchor.EstimateServerNow(monoReqEnd);

            // 8. Re-verify directory freshness/kill switch against conservative server time (Spec Section 6.3 step 5).
            if (!_directoryService.TryFindActiveBrandForApp(appId, estimatedNow, out var verifiedBrand, out var recheckFail) ||
                verifiedBrand is null ||
                !string.Equals(verifiedBrand.BrandId, brand.BrandId, StringComparison.Ordinal))
            {
                return StartOfferResult.Fail($"Brand directory became invalid at offer creation: {recheckFail}.");
            }

            // 9. Verify HostTicket signature & exact bindings.
            if (!AssistProtocolPayloadParser.TryVerifyAndParseHostTicket(
                offerResp.HostTicketEnvelope,
                _directoryService,
                estimatedNow,
                out var hostTicket,
                out var ticketErr) || hostTicket is null)
            {
                return StartOfferResult.Fail(ticketErr ?? "Host ticket verification failed.");
            }

            if (!string.Equals(hostTicket.SessionId, offerResp.SessionId, StringComparison.Ordinal) ||
                !string.Equals(hostTicket.BrandId, verifiedBrand.BrandId, StringComparison.Ordinal) ||
                !string.Equals(hostTicket.DeviceKeyFp, deviceKey.FingerprintHex, StringComparison.Ordinal) ||
                !string.Equals(hostTicket.RidRest, offerResp.RidRest, StringComparison.Ordinal) ||
                !string.Equals(hostTicket.RidLive, offerResp.RidLive, StringComparison.Ordinal))
            {
                return StartOfferResult.Fail("Host ticket fields did not match offer response.");
            }

            // Anchor offer TTL to monoReqStart and cap by host_ticket.exp via conservative estimated_server_now (Spec 2.2, 5.3).
            var remainingTicket = Math.Clamp(checked(hostTicket.ExpiresAtUnixSeconds - estimatedNow), 0L, OfferTtlSeconds);
            var offerDeadlineMono = Math.Min(checked(monoReqStart + OfferTtlSeconds), checked(monoReqEnd + remainingTicket));
            if (remainingTicket <= 0 || _clock.MonotonicNowSeconds >= offerDeadlineMono)
                return StartOfferResult.Fail("Host ticket expired before offer could open.");

            // 10. Validate relay_url against K_dir relay_allowlist BEFORE connecting.
            if (!_directoryService.IsAllowedRelayUrl(offerResp.RelayUrl, estimatedNow))
                return StartOfferResult.Fail($"Relay URL '{offerResp.RelayUrl}' is not in the verified brand directory relay_allowlist.");

            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return StartOfferResult.Fail("Coordinator was disposed.");
                if (_revokedSessionIds.Contains(offerResp.SessionId))
                    return StartOfferResult.Fail("Session id is already revoked.");
            }

            // 11. Park host socket on rid_rest using host_ticket and conservative trusted time.
            parkedConn = await _relayTransport.ConnectHostAsync(
                offerResp.RelayUrl,
                new SupportRelayHostAuth(
                    SessionId: offerResp.SessionId,
                    Rid: offerResp.RidRest,
                    Leg: SupportLeg.Rest,
                    BuildCredential: _options.RelayBuildCredential,
                    HostTicketEnvelope: hostTicket.EnvelopeBytes,
                    LeaseEnvelope: null,
                    DeviceKey: null,
                    TrustedNowUnixSeconds: estimatedNow),
                startCt).ConfigureAwait(false);

            var displayCode = SupportCodeGenerator.FormatDisplayCode(offerResp.Locator4, prsBytes);
            var effectiveTtl = (int)Math.Clamp(offerDeadlineMono - monoReqStart, 0L, OfferTtlSeconds);
            var codeData = new SupportCodeDisplayData(
                SessionId: offerResp.SessionId,
                BrandId: verifiedBrand.BrandId,
                BrandName: verifiedBrand.SanitizedDisplayName,
                Locator4: offerResp.Locator4,
                DisplayCode: displayCode,
                OfferExpiresAtMonoSeconds: offerDeadlineMono,
                OfferTtlSeconds: effectiveTtl);

            // 12. Commit state and start local audit chain (offer_created) only after all checks pass.
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 || _state is not (AssistProtocolState.Off or AssistProtocolState.Ended))
                {
                    return StartOfferResult.Fail("Another support session became active concurrently or coordinator was disposed.");
                }

                if (_startingOfferAborted || startCt.IsCancellationRequested)
                {
                    return StartOfferResult.Fail($"Support offer was aborted while starting ({_startingOfferAbortReason ?? "cancelled"}).");
                }

                // Re-check app eligibility under _gate immediately before committing OfferOpen (TOCTOU guard).
                if (!_appEligibility.IsAppEligible(appId, out var finalAppErr))
                {
                    return StartOfferResult.Fail(finalAppErr ?? "Calling app is no longer eligible for Remote Assist.");
                }

                var offerSummary = normalizedConsentVersion is null
                    ? $"brand={verifiedBrand.BrandId};locator={offerResp.Locator4}"
                    : $"brand={verifiedBrand.BrandId};locator={offerResp.Locator4};consent={normalizedConsentVersion}";
                _auditStore.StartSession(
                    localSessionId,
                    new AuditEntryInput(
                        EventType: AuditEventTypes.OfferCreated,
                        TimestampMonoMs: _clock.MonotonicNowMs,
                        TimestampUtcMs: _clock.UtcNowUnixMs,
                        SessionId: offerResp.SessionId,
                        RedactedSummary: offerSummary));

                ResetSessionFieldsLocked();
                _state = AssistProtocolState.OfferOpen;
                _restPhase = RestWirePhase.InitialHandshake;
                _localSessionId = localSessionId;
                _sessionId = offerResp.SessionId;
                _appId = appId;
                _ownerUserId = ownerUserId;
                _ownerSessionId = ownerSessionId;
                _brand = verifiedBrand;
                _locator4 = offerResp.Locator4;
                _ridRest = offerResp.RidRest;
                _ridLive = offerResp.RidLive;
                _relayUrl = offerResp.RelayUrl;
                _hostTicket = hostTicket;
                _clockAnchor = clockAnchor;
                _prsBytes = prsBytes;
                prsBytes = null; // ownership transferred to _prsBytes
                _offerDeadlineMono = offerDeadlineMono;
                _restConn = parkedConn;
                parkedConn = null;
                _sessionLifetimeCts = new CancellationTokenSource();
                var sessionCt = _sessionLifetimeCts.Token;

                _authSessionManager.TransitionToOfferOpen(offerResp.SessionId);
                _deadlineTask = RunDeadlineWatcherAsync(sessionCt);
                _ = RunRestReceiveLoopAsync(_restConn, _resumptionGeneration, sessionCt);

                // Clear in-flight start state atomically with OfferOpen commit so CancelOfferAsync
                // never sees both _startingOffer == true and _state == OfferOpen.
                _startingOffer = false;
                _startingOfferAppId = null;
                _startingOfferAborted = false;
                _startingOfferAbortReason = null;
                _startingOfferOwnerUserId = null;
                _startingOfferOwnerSessionId = null;
                _startingOfferCts = null;
            }

            _uiSink.OnOfferCodeShown(codeData);
            _uiSink.OnSessionStateChanged(AssistProtocolState.OfferOpen, offerResp.SessionId);
            return StartOfferResult.Ok(codeData, localSessionId);
        }
        catch (Exception ex)
        {
            return StartOfferResult.Fail(ex.Message);
        }
        finally
        {
            if (prsBytes is not null)
                CryptographicOperations.ZeroMemory(prsBytes);
            if (parkedConn is not null)
            {
                try { await parkedConn.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            lock (_gate)
            {
                _startingOffer = false;
                _startingOfferAppId = null;
                _startingOfferAborted = false;
                _startingOfferAbortReason = null;
                _startingOfferOwnerUserId = null;
                _startingOfferOwnerSessionId = null;
                _startingOfferCts = null;
            }
            startCts.Dispose();
        }
    }

    /// <summary>
    /// Customer cancels an open offer ("Cancel" or "New code", Spec Section 2.2).
    /// Immediately wipes PRS, closes parked relay link, finalizes audit chain, and sends
    /// authenticated DELETE /assist/offers/:session_id to nexus-api.
    /// </summary>
    public async Task CancelOfferAsync(CancellationToken ct = default)
    {
        string? sessionId = null;
        CancellationTokenSource? inFlightStartCts = null;
        lock (_gate)
        {
            if (_startingOffer)
            {
                _startingOfferAborted = true;
                _startingOfferAbortReason = "offer_cancelled";
                inFlightStartCts = _startingOfferCts;
            }
            else if (_state == AssistProtocolState.OfferOpen)
            {
                sessionId = _sessionId;
            }
            else
            {
                return;
            }
        }

        if (inFlightStartCts is not null)
        {
            try { inFlightStartCts.Cancel(); } catch { }
            return;
        }

        var terminated = await TerminateSessionAsync(
            "offer_cancelled",
            sendSealedEnd: false,
            notifyApiDeviceEnd: false,
            expectedState: AssistProtocolState.OfferOpen).ConfigureAwait(false);

        if (terminated && !string.IsNullOrEmpty(sessionId))
        {
            try
            {
                var deviceKey = _deviceKeyProvider.GetOrCreateKey();
                var ch = await _apiClient.RequestOfferCancelChallengeAsync(sessionId, ct).ConfigureAwait(false);
                var sig = DeviceSignatureContracts.SignOfferCancel(deviceKey, sessionId, ch.Challenge);
                await _apiClient.CancelOfferAsync(sessionId, ch.Challenge, sig, ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cancellation to nexus-api; local PRS and socket are already destroyed.
            }
        }
    }

    /// <summary>
    /// Handles the customer's Allow / Decline decision on the native identity approval prompt
    /// (Spec Sections 5.1, 7.1, 7.4).
    /// </summary>
    public async Task<bool> SubmitIdentityDecisionAsync(string approvalId, bool allowed, CancellationToken ct = default)
    {
        string? sessionId;
        string? localSessionId;
        byte[]? transcriptHash;
        long leaseDeadlineMono;
        long localMaxSessionMono;
        AssistServerClockAnchor? clockAnchor;
        string? appId;
        BrandEntry? brand;

        lock (_gate)
        {
            if (_state != AssistProtocolState.AwaitingIdentityApproval ||
                string.IsNullOrEmpty(_pendingApprovalId) ||
                string.IsNullOrEmpty(approvalId) ||
                !CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(_pendingApprovalId),
                    System.Text.Encoding.UTF8.GetBytes(approvalId)))
            {
                return false;
            }

            var nowMono = _clock.MonotonicNowSeconds;
            if (nowMono >= _identityPromptDeadlineMono || nowMono >= Math.Min(_leaseDeadlineMono, _localMaxSessionMono))
            {
                _pendingApprovalId = null;
                _ = TerminateSessionAsync("identity_timeout", sendSealedEnd: true, notifyApiDeviceEnd: true);
                return false;
            }

            _pendingApprovalId = null;
            sessionId = _sessionId;
            localSessionId = _localSessionId;
            transcriptHash = _transcriptHash?.ToArray();
            leaseDeadlineMono = _leaseDeadlineMono;
            localMaxSessionMono = _localMaxSessionMono;
            clockAnchor = _clockAnchor;
            appId = _appId;
            brand = _brand;
        }

        if (!allowed)
        {
            try
            {
                if (!string.IsNullOrEmpty(localSessionId))
                {
                    lock (_auditLifecycleLock)
                    {
                        _auditStore.Append(
                            localSessionId,
                            new AuditEntryInput(
                                EventType: AuditEventTypes.IdentityDecision,
                                TimestampMonoMs: _clock.MonotonicNowMs,
                                TimestampUtcMs: _clock.UtcNowUnixMs,
                                SessionId: sessionId ?? string.Empty,
                                TranscriptHash: transcriptHash,
                                RedactedSummary: "declined"),
                            forceCheckpoint: true);
                    }
                }
            }
            catch
            {
                // Still terminate cleanly on decline.
            }

            await TerminateSessionAsync("identity_declined", sendSealedEnd: true, notifyApiDeviceEnd: true).ConfigureAwait(false);
            return true;
        }

        // Allowed: call nexus-api authenticated activation (claimed -> active, Spec Section 5.1).
        try
        {
            var deviceKey = _deviceKeyProvider.GetOrCreateKey();
            var ch = await _apiClient.RequestActivateChallengeAsync(sessionId!, ct).ConfigureAwait(false);
            var sig = DeviceSignatureContracts.SignSessionActivate(deviceKey, sessionId!, ch.Challenge);
            var activateResp = await _apiClient.ActivateSessionAsync(sessionId!, ch.Challenge, sig, ct).ConfigureAwait(false);
            if (!string.Equals(activateResp.SessionId, sessionId, StringComparison.Ordinal))
                throw new InvalidOperationException("Activate response session_id mismatch.");
        }
        catch
        {
            // Spec Section 5.1: fail closed to ENDED and send best-effort device End.
            await TerminateSessionAsync("local_error", sendSealedEnd: true, notifyApiDeviceEnd: true).ConfigureAwait(false);
            return false;
        }

        // Re-verify app eligibility, directory, and deadlines after HTTP round-trip, then flush durable audit checkpoint BEFORE entering ACTIVE_CONNECTED.
        var monoAfterActivate = _clock.MonotonicNowSeconds;
        var estNow = clockAnchor!.EstimateServerNow(monoAfterActivate);
        if (monoAfterActivate >= Math.Min(leaseDeadlineMono, localMaxSessionMono) ||
            !_appEligibility.IsAppEligible(appId!, out _) ||
            !_directoryService.TryFindActiveBrandForApp(appId!, estNow, out var activeBrand, out _) ||
            activeBrand is null ||
            !string.Equals(activeBrand.BrandId, brand!.BrandId, StringComparison.Ordinal))
        {
            await TerminateSessionAsync("lease_expired", sendSealedEnd: true, notifyApiDeviceEnd: true).ConfigureAwait(false);
            return false;
        }

        // Spec Section 7.5: flush signed audit checkpoint BEFORE acknowledging identity_decision.
        try
        {
            lock (_auditLifecycleLock)
            {
                _auditStore.Append(
                    localSessionId!,
                    new AuditEntryInput(
                        EventType: AuditEventTypes.IdentityDecision,
                        TimestampMonoMs: _clock.MonotonicNowMs,
                        TimestampUtcMs: _clock.UtcNowUnixMs,
                        SessionId: sessionId!,
                        TranscriptHash: transcriptHash,
                        RedactedSummary: "allowed"),
                    forceCheckpoint: true);
            }
        }
        catch
        {
            await TerminateSessionAsync("audit_flush_failed", sendSealedEnd: true, notifyApiDeviceEnd: true).ConfigureAwait(false);
            return false;
        }

        // Enter ACTIVE_CONNECTED and enqueue identity_decision + initial liveness_challenge under common lock.
        bool activated = false;
        CancellationToken epochCt = default;
        lock (_gate)
        {
            // Ignore delayed /activate 200 OK if local state already ended (Spec Section 5.1).
            if (_state == AssistProtocolState.AwaitingIdentityApproval &&
                string.Equals(_sessionId, sessionId, StringComparison.Ordinal) &&
                !_revokedSessionIds.Contains(sessionId!) &&
                _appEligibility.IsAppEligible(appId!, out _))
            {
                var nowMono = _clock.MonotonicNowSeconds;
                if (nowMono < Math.Min(_leaseDeadlineMono, _localMaxSessionMono))
                {
                    _state = AssistProtocolState.ActiveConnected;
                    _restPhase = RestWirePhase.ActiveAead;
                    _activeStartedAtMono = nowMono;
                    _idleDeadlineMono = checked(nowMono + IdleTimeoutSeconds);
                    _authSessionManager.ActivateViewOnly(sessionId!);
                    // The customer's Allow grants changes too; there is no separate write prompt.
                    _authSessionManager.GrantWrite(sessionId!);

                    EnqueueOutboundLocked(AssistControlMessages.SerializeIdentityDecision(allowed: true));
                    IssueLivenessChallengeLocked(nowMono, isInitialOrPostResume: true);
                    epochCt = _epochIoCts?.Token ?? CancellationToken.None;
                    activated = true;
                }
            }
        }

        if (!activated)
        {
            await TerminateSessionAsync("local_error", sendSealedEnd: false, notifyApiDeviceEnd: true).ConfigureAwait(false);
            return false;
        }

        _uiSink.OnSessionStateChanged(AssistProtocolState.ActiveConnected, sessionId);
        _ = AttachLiveChannelAsync(epochCt);
        return true;
    }

    /// <summary>
    /// Customer-initiated immediate session end (Spec Sections 4, 7.1, 7.3).
    /// Always wins over any pending resumption or activation.
    /// </summary>
    public Task EndSessionByCustomerAsync() =>
        TerminateSessionAsync("customer_end", sendSealedEnd: true, notifyApiDeviceEnd: true);

    /// <summary>
    /// Returns a read-only status snapshot for the host-owned ui-support-assist element.
    /// DisplayCode is returned only during OfferOpen; RepDisplayName/RepId are returned only after
    /// identity approval (ActiveConnected / FrozenForResumption).
    /// </summary>
    public AssistHostStatusSnapshot GetHostStatusSnapshot()
    {
        lock (_gate)
        {
            var nowMono = _clock.MonotonicNowSeconds;
            var isOfferOpen = _state == AssistProtocolState.OfferOpen;
            var isActive = _state is AssistProtocolState.ActiveConnected or AssistProtocolState.FrozenForResumption;

            string? displayCode = null;
            long offerRemaining = 0;
            if (isOfferOpen && _locator4 is not null && _prsBytes is not null)
            {
                displayCode = SupportCodeGenerator.FormatDisplayCode(_locator4, _prsBytes);
                offerRemaining = Math.Max(0L, _offerDeadlineMono - nowMono);
            }

            string? repDisplayName = isActive ? _repCredential?.SanitizedRepDisplayName : null;
            string? repId = isActive ? _repCredential?.RepId : null;
            long elapsed = isActive && _activeStartedAtMono > 0 ? Math.Max(0L, nowMono - _activeStartedAtMono) : 0L;
            long remainingSession = isActive && _localMaxSessionMono > 0 ? Math.Max(0L, _localMaxSessionMono - nowMono) : 0L;

            bool canExtend = false;
            if (_state == AssistProtocolState.ActiveConnected
                && (_extensionState == ExtensionState.None
                    || (_extensionState == ExtensionState.PendingCommit && !_pendingExtensionInFlight))
                && _brand is not null
                && _activeLease is not null
                && nowMono < Math.Min(_leaseDeadlineMono, _localMaxSessionMono))
            {
                var brandMaxSec = Math.Min((long)_brand.SessionPolicy.MaxDurationSeconds, AssistLeaseValidator.GlobalHardCapSeconds);
                var hardCeiling = checked(_sessionStartExpBaseUnix + brandMaxSec);
                canExtend = hardCeiling > _activeLease.MaxSessionExpUnixSeconds;
            }

            return new AssistHostStatusSnapshot(
                State: _state,
                LocalSessionId: _localSessionId,
                SessionId: _sessionId,
                BrandId: _brand?.BrandId,
                BrandName: _brand?.SanitizedDisplayName,
                DisplayCode: displayCode,
                OfferRemainingSeconds: offerRemaining,
                RepDisplayName: repDisplayName,
                RepId: repId,
                ElapsedSeconds: elapsed,
                RemainingSessionSeconds: remainingSession,
                Mode: isActive ? "view_only" : "none",
                CanExtend: canExtend,
                Extended: _extensionState == ExtensionState.Confirmed,
                ExtensionPending: (!string.IsNullOrEmpty(_pendingExtensionApprovalId) && nowMono < _extensionPromptDeadlineMono) || _pendingExtensionInFlight,
                ActiveExport: isActive ? _activeExport : null,
                CompletedExports: isActive && _completedExports.Count > 0 ? _completedExports.ToArray() : null);
        }
    }

    /// <summary>
    /// Initiates a customer-requested session extension by prompting through <see cref="INativeApprovalService"/>
    /// with a single-use 128-bit CSPRNG approval_id (Spec Sections 5.2, 7.3, 7.4).
    /// Fails closed when native approval is not wired (e.g. FailClosedNativeApprovalService on Windows).
    /// </summary>
    public RequestExtensionResult RequestSessionExtensionApproval()
    {
        NativeExtensionPromptRequest promptRequest;
        string approvalId;
        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected)
                return RequestExtensionResult.Fail($"Session cannot be extended in state {_state}.");
            if (_extensionState == ExtensionState.Confirmed)
                return RequestExtensionResult.Fail("Session has already been extended.");
            if (_extensionState == ExtensionState.PendingCommit && _pendingExtensionInFlight)
                return RequestExtensionResult.Fail("A session extension request is already in flight.");
            if (_brand is null || _activeLease is null || _clockAnchor is null || _sessionId is null || _repCredential is null)
                return RequestExtensionResult.Fail("Session state is incomplete.");

            var nowMono = _clock.MonotonicNowSeconds;
            if (nowMono >= Math.Min(_leaseDeadlineMono, _localMaxSessionMono))
            {
                ClearPendingExtensionLocked();
                return RequestExtensionResult.Fail("Session or lease has already expired.");
            }

            if (_nativeApproval is FailClosedNativeApprovalService)
                return RequestExtensionResult.Forbidden("Native approval service is not configured (fail closed).");

            if (!string.IsNullOrEmpty(_pendingExtensionApprovalId) && nowMono < _extensionPromptDeadlineMono)
                return RequestExtensionResult.Fail("An extension approval prompt is already pending.");

            long newMaxExp;
            long deltaSec;
            if (_extensionState == ExtensionState.PendingCommit)
            {
                newMaxExp = _pendingExtensionMaxExpUnix;
                deltaSec = newMaxExp - _pendingExtensionOldMaxExpUnix;
            }
            else
            {
                var brandMaxSec = Math.Min((long)_brand.SessionPolicy.MaxDurationSeconds, AssistLeaseValidator.GlobalHardCapSeconds);
                try
                {
                    var hardCeilingUnix = checked(_sessionStartExpBaseUnix + brandMaxSec);
                    var oldMaxExp = _activeLease.MaxSessionExpUnixSeconds;
                    newMaxExp = Math.Min(checked(oldMaxExp + 1800L), hardCeilingUnix);
                    deltaSec = newMaxExp - oldMaxExp;
                    if (deltaSec <= 0)
                        return RequestExtensionResult.Fail("Brand session policy leaves no headroom for an extension.");
                }
                catch (OverflowException)
                {
                    return RequestExtensionResult.Fail("Extension timestamp overflow.");
                }
            }

            approvalId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _pendingExtensionApprovalId = approvalId;
            _extensionPromptDeadlineMono = checked(nowMono + ExtensionPromptTimeoutSeconds);
            promptRequest = new NativeExtensionPromptRequest(
                ApprovalId: approvalId,
                SessionId: _sessionId,
                BrandName: _brand.SanitizedDisplayName,
                RepDisplayName: _repCredential.SanitizedRepDisplayName,
                RepId: _repCredential.RepId,
                ExtensionMinutes: (int)Math.Max(1L, (deltaSec + 59) / 60),
                NewMaxSessionExpUnixSeconds: newMaxExp,
                TimeoutSeconds: ExtensionPromptTimeoutSeconds);
        }

        if (!_nativeApproval.ShowExtensionPrompt(promptRequest))
        {
            lock (_gate)
            {
                if (string.Equals(_pendingExtensionApprovalId, approvalId, StringComparison.Ordinal))
                {
                    _pendingExtensionApprovalId = null;
                    _extensionPromptDeadlineMono = 0;
                }
            }
            return RequestExtensionResult.Forbidden("Native approval service refused extension prompt (fail closed).");
        }

        return RequestExtensionResult.PendingApproval();
    }

    /// <summary>
    /// Completes a pending native extension approval prompt using its single-use <paramref name="approvalId"/>
    /// (Spec Sections 5.2, 7.3, 7.4).
    /// </summary>
    public async Task<ExtendSessionResult> SubmitExtensionDecisionAsync(string approvalId, bool allowed, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
            return ExtendSessionResult.Fail("Invalid or missing extension approvalId.");

        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected || string.IsNullOrEmpty(_pendingExtensionApprovalId))
                return ExtendSessionResult.Fail("No pending extension approval prompt.");

            var providedBytes = System.Text.Encoding.UTF8.GetBytes(approvalId);
            var expectedBytes = System.Text.Encoding.UTF8.GetBytes(_pendingExtensionApprovalId);
            if (!CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
                return ExtendSessionResult.Fail("Extension approvalId mismatch.");

            // Single-use: consume immediately.
            var deadline = _extensionPromptDeadlineMono;
            _pendingExtensionApprovalId = null;
            _extensionPromptDeadlineMono = 0;

            var nowMono = _clock.MonotonicNowSeconds;
            if (nowMono >= deadline)
                return ExtendSessionResult.Fail("Extension approval prompt expired.");
            if (nowMono >= Math.Min(_leaseDeadlineMono, _localMaxSessionMono))
                return ExtendSessionResult.Fail("Session or lease has already expired.");

            if (!allowed)
                return ExtendSessionResult.Fail("Customer declined session extension.");

            if (_pendingExtensionInFlight)
                return ExtendSessionResult.Fail("A session extension request is already in flight.");

            // Hold _pendingExtensionInFlight across the hand-off into ExtendSessionByCustomerCoreAsync
            // so GET /assist/status never observes a false extensionPending gap between approval and commit.
            _pendingExtensionInFlight = true;
        }

        return await ExtendSessionByCustomerCoreAsync(alreadyMarkedInFlight: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Approves the single customer-initiated 30-minute session extension (Spec Sections 5.2, 5.3, 7.3).
    /// Stages PENDING_COMMIT without extending local deadlines until confirmed by /extend 200 OK
    /// or a reordered K_api-signed lease renewal carrying new_max_session_exp.
    /// </summary>
    public Task<ExtendSessionResult> ExtendSessionByCustomerAsync(CancellationToken ct = default)
        => ExtendSessionByCustomerCoreAsync(alreadyMarkedInFlight: false, ct);

    private async Task<ExtendSessionResult> ExtendSessionByCustomerCoreAsync(bool alreadyMarkedInFlight, CancellationToken ct)
    {
        string? sessionId = null;
        string localSessionId;
        string brandId;
        long oldMaxExp;
        long newMaxExp;
        long pendingLocalMaxMono;
        string? extNonce = null;
        long iatUnix;
        byte[]? transcriptHash;
        bool holdsInFlight = alreadyMarkedInFlight;

        try
        {
            lock (_gate)
            {
                if (_state != AssistProtocolState.ActiveConnected)
                    return ExtendSessionResult.Fail($"Session cannot be extended in state {_state}.");
                if (_extensionState == ExtensionState.Confirmed)
                    return ExtendSessionResult.Fail("Session has already been extended.");
                if (_brand is null || _activeLease is null || _clockAnchor is null || _sessionId is null || _localSessionId is null)
                    return ExtendSessionResult.Fail("Session state is incomplete.");

                var nowMono = _clock.MonotonicNowSeconds;
                if (nowMono >= Math.Min(_leaseDeadlineMono, _localMaxSessionMono))
                {
                    ClearPendingExtensionLocked();
                    holdsInFlight = false;
                    return ExtendSessionResult.Fail("Session or lease has already expired.");
                }

                if (_extensionState == ExtensionState.PendingCommit)
                {
                    if (!alreadyMarkedInFlight && _pendingExtensionInFlight)
                        return ExtendSessionResult.Fail("A session extension request is already in flight.");

                    // Spec Section 5.2: idempotent retry after ambiguous failure reuses the exact staged
                    // (old_max_session_exp, new_max_session_exp, ext_nonce, iat) tuple.
                    oldMaxExp = _pendingExtensionOldMaxExpUnix;
                    newMaxExp = _pendingExtensionMaxExpUnix;
                    pendingLocalMaxMono = _pendingLocalMaxSessionMono;
                    extNonce = _pendingExtensionNonce!;
                    iatUnix = _pendingExtensionIatUnix;
                    sessionId = _sessionId;
                    localSessionId = _localSessionId;
                    brandId = _brand.BrandId;
                    transcriptHash = _transcriptHash?.ToArray();
                    _pendingExtensionInFlight = true;
                    holdsInFlight = true;
                }
                else
                {
                    var brandMaxSec = Math.Min((long)_brand.SessionPolicy.MaxDurationSeconds, AssistLeaseValidator.GlobalHardCapSeconds);
                    long hardCeilingUnix;
                    try
                    {
                        hardCeilingUnix = checked(_sessionStartExpBaseUnix + brandMaxSec);
                        oldMaxExp = _activeLease.MaxSessionExpUnixSeconds;
                        newMaxExp = Math.Min(checked(oldMaxExp + 1800L), hardCeilingUnix);
                        if (newMaxExp <= oldMaxExp)
                            return ExtendSessionResult.Fail("Brand session policy leaves no headroom for an extension.");

                        var deltaFromInitial = checked(newMaxExp - _initialMaxSessionExpUnix);
                        pendingLocalMaxMono = checked(_localMaxSessionMono + (newMaxExp - oldMaxExp));
                        if (deltaFromInitial <= 0)
                            return ExtendSessionResult.Fail("Invalid extension ceiling computation.");
                    }
                    catch (OverflowException)
                    {
                        return ExtendSessionResult.Fail("Extension timestamp overflow.");
                    }

                    extNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    iatUnix = _clockAnchor.EstimateServerNow(nowMono);
                    sessionId = _sessionId;
                    localSessionId = _localSessionId;
                    brandId = _brand.BrandId;
                    transcriptHash = _transcriptHash?.ToArray();

                    // Stage PENDING_COMMIT without advancing _localMaxSessionMono or _leaseDeadlineMono yet.
                    _extensionState = ExtensionState.PendingCommit;
                    _pendingExtensionOldMaxExpUnix = oldMaxExp;
                    _pendingExtensionMaxExpUnix = newMaxExp;
                    _pendingLocalMaxSessionMono = pendingLocalMaxMono;
                    _pendingExtensionNonce = extNonce;
                    _pendingExtensionIatUnix = iatUnix;
                    _pendingExtensionInFlight = true;
                    holdsInFlight = true;
                }
            }

            if (!_deviceKeyProvider.TryGetOrCreateKey(out var deviceKey, out _) || deviceKey is null)
            {
                ClearPendingExtensionIfUnconfirmed(sessionId, extNonce);
                holdsInFlight = false;
                return ExtendSessionResult.Fail("Device identity key is unavailable.");
            }

            var payloadBytes = SerializeExtensionPayload(
                sessionId,
                brandId,
                deviceKey.FingerprintHex,
                oldMaxExp,
                newMaxExp,
                extNonce,
                iatUnix);
            var envelopeBytes = SignedEnvelope.Create(
                AssistDomainSeparators.SessionExtend,
                deviceKey.FingerprintHex,
                payloadBytes,
                input => deviceKey.SignData(input.Span));

            try
            {
                var resp = await _apiClient.ExtendSessionAsync(sessionId, envelopeBytes, ct).ConfigureAwait(false);
                if (resp.MaxSessionExpUnixSeconds != newMaxExp)
                {
                    ClearPendingExtensionIfUnconfirmed(sessionId, extNonce);
                    holdsInFlight = false;
                    return ExtendSessionResult.Fail("API returned unexpected max_session_exp for extension.");
                }
            }
            catch (AssistApiException apiEx) when (apiEx.StatusCode is >= 400 and < 500)
            {
                // Definitive 4xx from nexus-api proves the extension was not committed.
                ClearPendingExtensionIfUnconfirmed(sessionId, extNonce);
                holdsInFlight = false;
                return ExtendSessionResult.Fail($"Session extension rejected (HTTP {apiEx.StatusCode}): {apiEx.Message}");
            }
            catch (Exception ex)
            {
                // Spec Sections 5.2, 5.3, 7.3: ambiguous failure (transport error, timeout, 5xx) MUST keep
                // PENDING_COMMIT staged so either an idempotent retry with the same ext_nonce OR a
                // reordered K_api-signed lease carrying new_max_session_exp can confirm it.
                return ExtendSessionResult.Fail($"Session extension request failed (pending commit retained for retry): {ex.Message}");
            }

            long remainingAfterConfirm = 0;
            bool committedNow = false;
            bool alreadyConfirmed = false;
            lock (_gate)
            {
                // Ignore delayed /extend 200 OK if session ended or switched (Spec Section 5.2).
                if (_state is not (AssistProtocolState.ActiveConnected or AssistProtocolState.FrozenForResumption)
                    || !string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
                {
                    return ExtendSessionResult.Fail("Session ended before extension could be confirmed.");
                }

                if (_extensionState == ExtensionState.Confirmed && _confirmedExtensionMaxExpUnix == newMaxExp)
                {
                    _pendingExtensionInFlight = false;
                    holdsInFlight = false;
                    alreadyConfirmed = true;
                    remainingAfterConfirm = Math.Max(0L, _localMaxSessionMono - _clock.MonotonicNowSeconds);
                }
                else if (_extensionState == ExtensionState.PendingCommit && string.Equals(_pendingExtensionNonce, extNonce, StringComparison.Ordinal))
                {
                    var nowMono = _clock.MonotonicNowSeconds;
                    if (nowMono >= Math.Min(_leaseDeadlineMono, _localMaxSessionMono))
                    {
                        _pendingExtensionInFlight = false;
                        holdsInFlight = false;
                        return ExtendSessionResult.Fail("Session expired before extension was confirmed.");
                    }

                    // Clear _pendingExtensionInFlight in the SAME critical section that commits Confirmed.
                    _extensionState = ExtensionState.Confirmed;
                    _confirmedExtensionMaxExpUnix = newMaxExp;
                    _localMaxSessionMono = _pendingLocalMaxSessionMono;
                    _pendingExtensionOldMaxExpUnix = 0;
                    _pendingExtensionMaxExpUnix = 0;
                    _pendingLocalMaxSessionMono = 0;
                    _pendingExtensionNonce = null;
                    _pendingExtensionIatUnix = 0;
                    _pendingExtensionInFlight = false;
                    holdsInFlight = false;
                    remainingAfterConfirm = Math.Max(0L, _localMaxSessionMono - nowMono);

                    if (_state == AssistProtocolState.ActiveConnected)
                    {
                        EnqueueOutboundLocked(AssistControlMessages.SerializeExtensionApproved(newMaxExp));
                    }
                    committedNow = true;
                }
                else
                {
                    return ExtendSessionResult.Fail("Extension state was invalidated before confirmation.");
                }
            }

            if (committedNow)
            {
                try
                {
                    lock (_auditLifecycleLock)
                    {
                        _auditStore.Append(
                            localSessionId,
                            new AuditEntryInput(
                                EventType: AuditEventTypes.SessionExtended,
                                TimestampMonoMs: _clock.MonotonicNowMs,
                                TimestampUtcMs: _clock.UtcNowUnixMs,
                                SessionId: sessionId,
                                TranscriptHash: transcriptHash,
                                RedactedSummary: $"new_max_session_exp={newMaxExp}"),
                            forceCheckpoint: true);
                    }
                }
                catch
                {
                    // Best-effort audit append after confirmed commit; next checkpoint covers it.
                }
            }

            return committedNow || alreadyConfirmed
                ? ExtendSessionResult.Ok(newMaxExp, remainingAfterConfirm)
                : ExtendSessionResult.Fail("Extension was not confirmed.");
        }
        finally
        {
            if (holdsInFlight)
            {
                lock (_gate)
                {
                    if (extNonce is null
                        || (string.Equals(_sessionId, sessionId, StringComparison.Ordinal)
                            && string.Equals(_pendingExtensionNonce, extNonce, StringComparison.Ordinal)))
                    {
                        _pendingExtensionInFlight = false;
                    }
                }
            }
        }
    }

    private void ClearPendingExtensionIfUnconfirmed(string sessionId, string extNonce)
    {
        lock (_gate)
        {
            if (string.Equals(_sessionId, sessionId, StringComparison.Ordinal)
                && _extensionState == ExtensionState.PendingCommit
                && string.Equals(_pendingExtensionNonce, extNonce, StringComparison.Ordinal))
            {
                ClearPendingExtensionLocked();
            }
        }
    }

    private void ClearPendingExtensionLocked()
    {
        _extensionState = ExtensionState.None;
        _pendingExtensionOldMaxExpUnix = 0;
        _pendingExtensionMaxExpUnix = 0;
        _pendingLocalMaxSessionMono = 0;
        _pendingExtensionNonce = null;
        _pendingExtensionIatUnix = 0;
        _pendingExtensionInFlight = false;
    }

    private static byte[] SerializeExtensionPayload(
        string sessionId,
        string brandId,
        string deviceKeyFp,
        long oldMaxSessionExp,
        long newMaxSessionExp,
        string extNonce,
        long iat)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
        using (var w = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 3);
            w.WriteString("session_id", sessionId);
            w.WriteString("brand_id", brandId);
            w.WriteString("device_key_fp", deviceKeyFp);
            w.WriteNumber("old_max_session_exp", oldMaxSessionExp);
            w.WriteNumber("new_max_session_exp", newMaxSessionExp);
            w.WriteString("ext_nonce", extNonce);
            w.WriteNumber("iat", iat);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Processes a signed RevocationNotice delivered via relay or control channel (Spec Section 5.4).
    /// Verifies K_api signature, records local tombstone, and terminates matching session immediately.
    /// </summary>
    public async Task<bool> HandleRevocationNoticeAsync(ReadOnlyMemory<byte> noticeEnvelopeBytes)
    {
        var nowSec = GetTrustedNowSeconds();
        if (!AssistProtocolPayloadParser.TryVerifyAndParseRevocationNotice(
            noticeEnvelopeBytes.Span,
            _directoryService,
            nowSec,
            out var notice,
            out _) || notice is null)
        {
            return false;
        }

        bool matchesActive;
        lock (_gate)
        {
            _revokedSessionIds.Add(notice.SessionId);
            matchesActive = string.Equals(_sessionId, notice.SessionId, StringComparison.Ordinal) &&
                            _state is not (AssistProtocolState.Off or AssistProtocolState.Ended);
        }

        if (matchesActive)
        {
            await TerminateSessionAsync("revoked", sendSealedEnd: true, notifyApiDeviceEnd: false).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Re-evaluates the current offer or active session against the brand directory (Spec Section 6.1).
    /// Terminates immediately on directory expiration, global_kill_switch, brand suspension, or revoked_api_kids.
    /// </summary>
    public Task EvaluateDirectoryPolicyAsync() => EvaluateDirectoryPolicyInternalAsync(fromDeadlineWatcher: false);

    private async Task EvaluateDirectoryPolicyInternalAsync(bool fromDeadlineWatcher)
    {
        string? terminateReason = null;
        lock (_gate)
        {
            if (_state is AssistProtocolState.Off or AssistProtocolState.Ended)
                return;

            var trustedNow = GetTrustedNowSecondsLocked();
            if (!_directoryService.TryGetActiveDirectory(trustedNow, out var dir, out var failure) || dir is null)
            {
                terminateReason = failure == BrandDirectoryFailure.GlobalKillSwitchActive
                    ? "global_kill_switch"
                    : "directory_invalid";
            }
            else if (_brand is not null)
            {
                var currentBrand = dir.FindBrandById(_brand.BrandId);
                if (currentBrand is null || currentBrand.Status != BrandStatus.Active)
                {
                    terminateReason = "brand_suspended";
                }
                else if (IsSigningKidRevoked(dir, _repCredential?.SigningKid) ||
                         IsSigningKidRevoked(dir, _activeLease?.SigningKid) ||
                         IsSigningKidRevoked(dir, _hostTicket?.SigningKid))
                {
                    terminateReason = "api_key_revoked";
                }
            }
        }

        if (terminateReason is not null)
        {
            await TerminateSessionAsync(terminateReason, sendSealedEnd: true, notifyApiDeviceEnd: false, fromDeadlineWatcher: fromDeadlineWatcher).ConfigureAwait(false);
        }
    }

    internal void SetRestSendCountersForTest(ulong sendCounter, ulong bytesSent)
    {
        lock (_gate)
        {
            _restAead?.SetSendCountersForTest(sendCounter, bytesSent);
        }
    }

    internal bool HasLiveAeadForTest
    {
        get
        {
            lock (_gate)
                return _liveAead is not null;
        }
    }

    internal bool HasEpochKeysForTest
    {
        get
        {
            lock (_gate)
                return _currentEpochKeys is not null;
        }
    }

    internal int DeadlineTaskWaitCountForTest => Volatile.Read(ref _deadlineTaskWaitCountForTest);

    internal Action? OnDeadlineTaskWaitForTest { get; set; }

    /// <summary>
    /// Triggers a single deterministic deadline/liveness check (also invoked periodically by the deadline watcher).
    /// Exposed internally for deterministic testing with a fake clock.
    /// </summary>
    internal async Task CheckDeadlinesOnceAsync(bool fromDeadlineWatcher = false)
    {
        await EvaluateDirectoryPolicyInternalAsync(fromDeadlineWatcher).ConfigureAwait(false);

        string? termReason = null;
        string? expiredExtApprovalId = null;
        bool burnOffer = false;
        bool freezeForLiveness = false;
        long missedLivenessDeadline = 0;

        lock (_gate)
        {
            if (_state is AssistProtocolState.Off or AssistProtocolState.Ended)
                return;

            var nowMono = _clock.MonotonicNowSeconds;

            switch (_state)
            {
                case AssistProtocolState.OfferOpen:
                    if (nowMono >= _offerDeadlineMono)
                    {
                        termReason = "offer_expired";
                    }
                    else if (_inFlightAttempt is not null && nowMono >= _inFlightAttempt.AttemptDeadlineMono)
                    {
                        // 30-second attempt timeout counts as a failed attempt (Spec Section 2.2).
                        var timedOutNonce = Convert.ToHexStringLower(_inFlightAttempt.ClientNonce);
                        _completedClientNonces.Add(timedOutNonce);
                        _inFlightAttempt.Dispose();
                        _inFlightAttempt = null;
                        AppendAuditBestEffortLocked(AuditEventTypes.HandshakeFailed, "attempt_timeout");
                        if (_cpaceAttempts >= MaxCPaceAttempts)
                        {
                            burnOffer = true;
                            termReason = "offer_burned";
                        }
                    }
                    else if (_restPhase == RestWirePhase.AwaitingClientFinishAck && nowMono >= _clientReadyDeadlineMono)
                    {
                        termReason = "client_ready_timeout";
                    }
                    break;

                case AssistProtocolState.AwaitingIdentityApproval:
                    if (nowMono >= _identityPromptDeadlineMono)
                        termReason = "identity_timeout";
                    else if (nowMono >= _localMaxSessionMono)
                        termReason = "session_limit_reached";
                    else if (nowMono >= _leaseDeadlineMono)
                        termReason = "lease_expired";
                    break;

                case AssistProtocolState.ActiveConnected:
                    if (nowMono >= _localMaxSessionMono)
                    {
                        termReason = "session_limit_reached";
                    }
                    else if (nowMono >= _leaseDeadlineMono)
                    {
                        termReason = "lease_expired";
                    }
                    else if (nowMono >= _idleDeadlineMono)
                    {
                        termReason = "idle_timeout";
                    }
                    else
                    {
                        // Spec Section 7.2 rule 3: Check liveness_deadline_mono FIRST before either timer branch!
                        if (nowMono >= _livenessDeadlineMono)
                        {
                            freezeForLiveness = true;
                            missedLivenessDeadline = _livenessDeadlineMono;
                        }
                        else if (!_livenessOutstanding && nowMono >= _nextLivenessProbeMono)
                        {
                            IssueLivenessChallengeLocked(nowMono, isInitialOrPostResume: false);
                        }

                        if (!string.IsNullOrEmpty(_pendingExtensionApprovalId) && nowMono >= _extensionPromptDeadlineMono)
                        {
                            expiredExtApprovalId = _pendingExtensionApprovalId;
                            _pendingExtensionApprovalId = null;
                            _extensionPromptDeadlineMono = 0;
                        }
                    }
                    break;

                case AssistProtocolState.FrozenForResumption:
                    var combined = ComputeCombinedResumptionDeadlineLocked();
                    if (nowMono >= combined)
                    {
                        termReason = nowMono >= _leaseDeadlineMono
                            ? "lease_expired"
                            : nowMono >= _localMaxSessionMono
                                ? "session_limit_reached"
                                : nowMono >= _idleDeadlineMono
                                    ? "idle_timeout"
                                    : "reconnect_timeout";
                    }
                    else if (_restPhase == RestWirePhase.AwaitingResumeClientReady && nowMono >= _resumeReadyDeadlineMono)
                    {
                        termReason = "resume_ready_timeout";
                    }
                    else if (_stagedResumption is not null && nowMono >= _stagedResumption.StageDeadlineMono)
                    {
                        _stagedResumption.Dispose();
                        _stagedResumption = null;
                    }
                    break;
            }
        }

        if (!string.IsNullOrEmpty(expiredExtApprovalId))
        {
            _nativeApproval.CancelPrompt(expiredExtApprovalId, "extension_prompt_timeout");
        }

        if (burnOffer)
        {
            await BurnOfferAndTerminateAsync(fromDeadlineWatcher).ConfigureAwait(false);
        }
        else if (termReason is not null)
        {
            var notifyApi = termReason is "identity_timeout" or "local_error";
            await TerminateSessionAsync(termReason, sendSealedEnd: true, notifyApiDeviceEnd: notifyApi, fromDeadlineWatcher: fromDeadlineWatcher).ConfigureAwait(false);
        }
        else if (freezeForLiveness)
        {
            // Spec Section 7.2: reconnect_deadline_mono = liveness_deadline_mono + 60 (measured from missed deadline).
            await FreezeForResumptionAsync("liveness_timeout", checked(missedLivenessDeadline + ReconnectWindowSeconds), fromDeadlineWatcher: fromDeadlineWatcher).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _environmentMonitor.EnvironmentTriggered -= OnEnvironmentTriggered;
        lock (_gate)
        {
            if (_provenanceStore is not null && _provenanceRevokedHandler is not null)
            {
                _provenanceStore.CapabilityRevokedOrRemoved -= _provenanceRevokedHandler;
                _provenanceStore = null;
                _provenanceRevokedHandler = null;
            }
        }
        await TerminateSessionAsync("disposed", sendSealedEnd: false, notifyApiDeviceEnd: false).ConfigureAwait(false);
    }

    internal void NotifyAppCapabilityRevokedOrRemoved(string appId, bool removed)
    {
        bool matchesActive;
        CancellationTokenSource? inFlightStartCts = null;
        lock (_gate)
        {
            if (_startingOffer && string.Equals(_startingOfferAppId, appId, StringComparison.Ordinal))
            {
                _startingOfferAborted = true;
                _startingOfferAbortReason = removed ? "app_removed" : "app_capability_revoked";
                inFlightStartCts = _startingOfferCts;
            }

            matchesActive = _state is not (AssistProtocolState.Off or AssistProtocolState.Ended)
                && string.Equals(_appId, appId, StringComparison.Ordinal);
        }

        if (inFlightStartCts is not null)
        {
            try { inFlightStartCts.Cancel(); } catch { }
        }

        if (matchesActive)
        {
            OnEnvironmentTriggered(
                removed ? SessionEnvironmentEvent.AppRemoved : SessionEnvironmentEvent.AppCapabilityRevoked,
                appId);
        }
    }

    private void OnEnvironmentTriggered(SessionEnvironmentEvent ev, string? detail)
    {
        // Spec Section 7.3: lock, user switch, logoff, sleep, app capability withdrawal immediately end session.
        var reason = ev switch
        {
            SessionEnvironmentEvent.Lock => "os_lock",
            SessionEnvironmentEvent.UserSwitch => "os_user_switch",
            SessionEnvironmentEvent.Logoff => "os_logoff",
            SessionEnvironmentEvent.Sleep => "os_sleep",
            SessionEnvironmentEvent.AppCapabilityRevoked => "app_capability_revoked",
            SessionEnvironmentEvent.AppRemoved => "app_removed",
            SessionEnvironmentEvent.ServiceStopping => "service_stop",
            SessionEnvironmentEvent.ServiceUpdating => "service_update",
            _ => "environment_trigger",
        };
        CancellationTokenSource? inFlightStartCts = null;
        lock (_gate)
        {
            if (_startingOffer)
            {
                _startingOfferAborted = true;
                _startingOfferAbortReason = reason;
                inFlightStartCts = _startingOfferCts;
            }
        }
        if (inFlightStartCts is not null)
        {
            try { inFlightStartCts.Cancel(); } catch { }
        }
        _ = TerminateSessionAsync(reason, sendSealedEnd: true, notifyApiDeviceEnd: true);
    }

    private async Task RunDeadlineWatcherAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _clock.DelayAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                await CheckDeadlinesOnceAsync(fromDeadlineWatcher: true).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task RunRestReceiveLoopAsync(ISupportRelayConnection conn, ulong generation, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && conn.IsOpen)
            {
                var incoming = await conn.ReceiveAsync(ct).ConfigureAwait(false);
                if (incoming.Kind == RelayFrameKind.Close)
                    break;

                if (incoming.Kind == RelayFrameKind.Text)
                {
                    await HandleRelayTextFrameAsync(incoming.Payload).ConfigureAwait(false);
                    continue;
                }

                // Binary frame: route strictly by explicit phase (NEVER try both handshake and AEAD decoders).
                RestWirePhase phase;
                lock (_gate)
                {
                    if (_resumptionGeneration != generation || _state is AssistProtocolState.Off or AssistProtocolState.Ended)
                        return;
                    phase = _restPhase;
                }

                switch (phase)
                {
                    case RestWirePhase.InitialHandshake:
                        await HandleInitialHandshakeFrameAsync(conn, incoming.Payload).ConfigureAwait(false);
                        break;

                    case RestWirePhase.AwaitingClientFinishAck:
                        await HandleClientFinishAckFrameAsync(incoming.Payload).ConfigureAwait(false);
                        break;

                    case RestWirePhase.ActiveAead:
                        await HandleActiveRestAeadFrameAsync(incoming.Payload, ct).ConfigureAwait(false);
                        break;

                    case RestWirePhase.ResumptionHandshake:
                        await HandleResumptionHandshakeFrameAsync(conn, generation, incoming.Payload).ConfigureAwait(false);
                        break;

                    case RestWirePhase.AwaitingResumeClientReady:
                        await HandleResumeClientReadyFrameAsync(generation, incoming.Payload).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Socket error handled below.
        }

        // Socket closed or errored.
        await HandleRestDisconnectAsync(generation).ConfigureAwait(false);
    }

    private async Task HandleRelayTextFrameAsync(byte[] payload)
    {
        if (!AssistControlMessages.TryParseRelayTextEvent(payload, out var ev, out _) || ev is null)
            return;

        if (string.Equals(ev.EventType, "revoke", StringComparison.Ordinal) &&
            AssistControlMessages.TryBase64UrlDecode(ev.NoticeBase64Url, out var noticeBytes))
        {
            await HandleRevocationNoticeAsync(noticeBytes).ConfigureAwait(false);
        }
        else if (string.Equals(ev.EventType, "peer-down", StringComparison.Ordinal))
        {
            AssistProtocolState current;
            RestWirePhase phase;
            lock (_gate)
            {
                current = _state;
                phase = _restPhase;
            }

            if (current == AssistProtocolState.ActiveConnected)
            {
                await FreezeForResumptionAsync("peer_down").ConfigureAwait(false);
            }
            else if (current == AssistProtocolState.AwaitingIdentityApproval ||
                     (current == AssistProtocolState.OfferOpen && phase == RestWirePhase.AwaitingClientFinishAck))
            {
                await TerminateSessionAsync("peer_disconnected", sendSealedEnd: false, notifyApiDeviceEnd: true).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleRestDisconnectAsync(ulong generation)
    {
        AssistProtocolState state;
        RestWirePhase phase;
        bool hadStagedResumption;
        bool shouldReconnectForResumption = false;

        lock (_gate)
        {
            if (_resumptionGeneration != generation || _state is AssistProtocolState.Off or AssistProtocolState.Ended)
                return;

            state = _state;
            phase = _restPhase;
            hadStagedResumption = _stagedResumption is not null;
        }

        if (state == AssistProtocolState.ActiveConnected)
        {
            await FreezeForResumptionAsync("rest_disconnect").ConfigureAwait(false);
            return;
        }

        if (state == AssistProtocolState.AwaitingIdentityApproval ||
            (state == AssistProtocolState.OfferOpen && phase == RestWirePhase.AwaitingClientFinishAck))
        {
            // Spec Section 4: Any disconnect during AWAITING_IDENTITY_APPROVAL or before ClientFinishAck terminates immediately.
            await TerminateSessionAsync("disconnect_before_active", sendSealedEnd: false, notifyApiDeviceEnd: true).ConfigureAwait(false);
            return;
        }

        if (state == AssistProtocolState.OfferOpen && phase == RestWirePhase.InitialHandshake)
        {
            // Fail closed when the parked offer socket drops so PRS and the offer are never left stranded (H4).
            await TerminateSessionAsync("offer_disconnected", sendSealedEnd: false, notifyApiDeviceEnd: false).ConfigureAwait(false);
            return;
        }

        if (state == AssistProtocolState.FrozenForResumption)
        {
            if (phase == RestWirePhase.AwaitingResumeClientReady)
            {
                // Spec Section 4.1: Post-R3 disconnect before resume_client_ready -> terminal ENDED.
                await TerminateSessionAsync("resume_ready_disconnect", sendSealedEnd: false, notifyApiDeviceEnd: true).ConfigureAwait(false);
                return;
            }

            // Spec Section 4.1 step 6: socket drop while uncommitted before R3 -> clear staged keys,
            // retain epoch N-1 secrets and original reconnect_deadline_mono, wait for up to 3 authenticated R1 retries.
            int initialBackoffShift = 0;
            lock (_gate)
            {
                if (_state != AssistProtocolState.FrozenForResumption || _resumptionGeneration != generation)
                    return;

                if (hadStagedResumption)
                {
                    _stagedResumption?.Dispose();
                    _stagedResumption = null;
                    _consecutiveImmediateDisconnects = 0;
                }
                else
                {
                    _consecutiveImmediateDisconnects++;
                    initialBackoffShift = Math.Min(_consecutiveImmediateDisconnects, 4);
                }

                if (_clock.MonotonicNowSeconds < ComputeCombinedResumptionDeadlineLocked() &&
                    _uncommittedR1Retries < MaxUncommittedR1Retries)
                {
                    shouldReconnectForResumption = true;
                }
            }

            if (shouldReconnectForResumption)
            {
                await ReconnectRestForResumptionAsync(generation, initialBackoffShift).ConfigureAwait(false);
            }
            else
            {
                await TerminateSessionAsync("reconnect_exhausted", sendSealedEnd: false, notifyApiDeviceEnd: true).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleInitialHandshakeFrameAsync(ISupportRelayConnection conn, byte[] frame)
    {
        if (frame.Length == 0)
        {
            await SendHandshakeAbortBestEffortAsync(conn, HandshakeAbortCode.ProtocolVersionUnsupported).ConfigureAwait(false);
            return;
        }

        var msgType = (HandshakeMessageType)frame[0];
        switch (msgType)
        {
            case HandshakeMessageType.ClientInit:
                await HandleClientInitAsync(conn, frame).ConfigureAwait(false);
                break;

            case HandshakeMessageType.ClientCPace:
                await HandleClientCPaceAsync(conn, frame).ConfigureAwait(false);
                break;

            case HandshakeMessageType.HandshakeAbort:
                // Spec Sections 2.2, 3.5, 9: Unauthenticated HandshakeAbort frames from the relay
                // MUST NEVER destroy in-flight Party state or burn the customer's offer (H3).
                // Let the attempt resolve via ClientCPace, a new authenticated ClientInit, or the 30s timer.
                break;

            default:
                await SendHandshakeAbortBestEffortAsync(conn, HandshakeAbortCode.ProtocolVersionUnsupported).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleClientInitAsync(ISupportRelayConnection conn, byte[] frame)
    {
        if (!AssistHandshakeWire.TryDecodeClientInit(frame, out var msg, out var decodeAbort, out _) || msg is null)
        {
            await SendHandshakeAbortBestEffortAsync(conn, decodeAbort).ConfigureAwait(false);
            return;
        }

        byte[]? responseToSend = null;
        HandshakeAbortCode? abortToSend = null;
        bool closeRelay = false;
        bool shouldBurn = false;
        string? terminateReason = null;

        lock (_gate)
        {
            var nowMono = _clock.MonotonicNowSeconds;
            if (_state != AssistProtocolState.OfferOpen || _offerConsumed || _prsBytes is null || _clockAnchor is null || _brand is null)
            {
                abortToSend = HandshakeAbortCode.OfferExpiredOrBurned;
                closeRelay = true;
            }
            else if (nowMono >= _offerDeadlineMono)
            {
                abortToSend = HandshakeAbortCode.OfferExpiredOrBurned;
                terminateReason = "offer_expired";
            }
            else
            {
                var estNow = _clockAnchor.EstimateServerNow(nowMono);
                var deviceKey = _deviceKeyProvider.GetOrCreateKey();

                // Re-verify active brand directory status (catches brand suspension between deadline ticks, M1).
                if (!_directoryService.TryFindActiveBrandForApp(_appId!, estNow, out var activeBrand, out var dirFail) ||
                    activeBrand is null ||
                    !string.Equals(activeBrand.BrandId, _brand.BrandId, StringComparison.Ordinal))
                {
                    abortToSend = HandshakeAbortCode.OfferExpiredOrBurned;
                    terminateReason = dirFail == BrandDirectoryFailure.GlobalKillSwitchActive
                        ? "global_kill_switch"
                        : "brand_suspended";
                }
                // Steps 3-6 (Spec Section 3.5): verify rep_credential, console_key_spki_der, lease, and init_sig
                // BEFORE (offer, c_nonce) lookup or attempt slot charging.
                else if (!AssistProtocolPayloadParser.TryVerifyAndParseRepCredential(
                        msg.RepCredentialEnvelope,
                        _directoryService,
                        estNow,
                        out var repCred,
                        out _) ||
                    repCred is null ||
                    !string.Equals(repCred.SessionId, _sessionId, StringComparison.Ordinal) ||
                    !string.Equals(repCred.BrandId, _brand.BrandId, StringComparison.Ordinal) ||
                    !string.Equals(repCred.DeviceKeyFp, deviceKey.FingerprintHex, StringComparison.Ordinal) ||
                    !string.Equals(repCred.WebCommit, _options.WebCommit, StringComparison.Ordinal))
                {
                    abortToSend = HandshakeAbortCode.CredentialOrLeaseInvalid;
                }
                else if (!PinnedKeyEntry.IsValidCanonicalP256Spki(msg.ConsoleKeySpkiDer) ||
                         !string.Equals(Convert.ToHexStringLower(SHA256.HashData(msg.ConsoleKeySpkiDer)), repCred.ConsoleKeyFp, StringComparison.Ordinal))
                {
                    abortToSend = HandshakeAbortCode.CredentialOrLeaseInvalid;
                }
                else if (!AssistProtocolPayloadParser.TryVerifyAndParseLease(
                        msg.LeaseEnvelope,
                        _directoryService,
                        estNow,
                        out var lease,
                        out _) ||
                    lease is null)
                {
                    abortToSend = HandshakeAbortCode.CredentialOrLeaseInvalid;
                }
                else
                {
                    var leaseVal = AssistLeaseValidator.ValidateFirstLease(
                        lease,
                        _sessionId!,
                        _brand.BrandId,
                        repCred.RepId,
                        deviceKey.FingerprintHex,
                        repCred.ConsoleKeyFp,
                        _ridRest!,
                        _ridLive!,
                        _brand.SessionPolicy,
                        _clockAnchor,
                        nowMono);

                    var initSigInput = AssistTranscript.BuildClientInitSigInput(
                        msg.ClientNonce,
                        repCred.EnvelopeSha256,
                        lease.EnvelopeSha256);

                    if (!leaseVal.IsValid ||
                        !AssistProtocolPayloadParser.VerifyP256Signature(msg.ConsoleKeySpkiDer, initSigInput, msg.InitSignature))
                    {
                        abortToSend = HandshakeAbortCode.CredentialOrLeaseInvalid;
                    }
                    else
                    {
                        // Step 7 (Spec Section 3.5): Serialized (offer, c_nonce) lookup BEFORE attempts < 3 check!
                        var cNonceHex = Convert.ToHexStringLower(msg.ClientNonce);
                        if (_completedClientNonces.Contains(cNonceHex))
                        {
                            abortToSend = HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
                        }
                        else if (_inFlightAttempt is not null &&
                                 CryptographicOperations.FixedTimeEquals(_inFlightAttempt.ClientNonce, msg.ClientNonce))
                        {
                            if (nowMono >= _inFlightAttempt.AttemptDeadlineMono)
                            {
                                // 30-second attempt timer expired: never retransmit cached ServerCPace (H4).
                                FailInFlightAttemptLocked("attempt_timeout", out shouldBurn);
                                abortToSend = shouldBurn
                                    ? HandshakeAbortCode.OfferExpiredOrBurned
                                    : HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
                            }
                            else if (frame.AsSpan().SequenceEqual(_inFlightAttempt.ClientInitBytes))
                            {
                                // Exact retransmission of in-flight ClientInit: resend cached ServerCPace
                                // without regenerating shares, resetting timers, or consuming a slot (works even at attempts == 3).
                                responseToSend = _inFlightAttempt.ServerCPaceBytes;
                            }
                            else
                            {
                                // Modified field or signature bytes for in-flight c_nonce: reject without touching in-flight Party.
                                abortToSend = HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
                            }
                        }
                        else if (_cpaceAttempts >= MaxCPaceAttempts)
                        {
                            abortToSend = HandshakeAbortCode.OfferExpiredOrBurned;
                            closeRelay = true;
                        }
                        else
                        {
                            // Reserve attempt slot (1..3), dispose any prior in-flight Party (whose slot remains counted).
                            if (_inFlightAttempt is not null)
                            {
                                _completedClientNonces.Add(Convert.ToHexStringLower(_inFlightAttempt.ClientNonce));
                                _inFlightAttempt.Dispose();
                                _inFlightAttempt = null;
                            }

                            _cpaceAttempts++;

                            var sNonce = RandomNumberGenerator.GetBytes(AssistTranscript.NonceLength);
                            var sid = AssistTranscript.BuildSid(msg.ClientNonce, sNonce);
                            var consoleKeyFpBytes = SHA256.HashData(msg.ConsoleKeySpkiDer);
                            var ci = AssistTranscript.BuildChannelIdentifier(
                                _brand.BrandId,
                                _locator4!,
                                deviceKey.Fingerprint.Span,
                                consoleKeyFpBytes);
                            var adA = AssistTranscript.BuildInitiatorAd(
                                _sessionId!,
                                _brand.BrandId,
                                deviceKey.Fingerprint.Span,
                                deviceKey.PublicKeySpkiDer.Span,
                                consoleKeyFpBytes,
                                _options.ServiceVersion,
                                _options.WebCommit,
                                repCred.EnvelopeSha256,
                                lease.EnvelopeSha256);

                            var party = CPaceX25519Sha512.Party.CreateInitiator(_prsBytes, ci, sid, adA);
                            var ya = party.PublicShare.ToArray();
                            var tInitHash = AssistTranscript.ComputeInitTranscriptHash(ci, sid, ya, adA, frame);
                            var serverInitSigInput = AssistTranscript.BuildServerCPaceSigInput(tInitHash);
                            var serverInitSig = deviceKey.SignData(serverInitSigInput);
                            var serverCPaceBytes = AssistHandshakeWire.EncodeServerCPace(sNonce, ya, adA, serverInitSig);

                            _inFlightAttempt = new InFlightHandshakeAttempt
                            {
                                ClientNonce = msg.ClientNonce,
                                ClientInitBytes = frame.ToArray(),
                                ServerCPaceBytes = serverCPaceBytes,
                                ServerNonce = sNonce,
                                Sid = sid,
                                Ci = ci,
                                AdA = adA,
                                Ya = ya,
                                ConsoleKeySpkiDer = msg.ConsoleKeySpkiDer,
                                RepCredential = repCred,
                                InitialLease = lease,
                                LeaseValidation = leaseVal,
                                Party = party,
                                AttemptDeadlineMono = checked(nowMono + AttemptTimeoutSeconds),
                            };
                            responseToSend = serverCPaceBytes;
                        }
                    }
                }
            }
        }

        if (responseToSend is not null)
        {
            await conn.SendBinaryAsync(responseToSend, CancellationToken.None).ConfigureAwait(false);
        }
        else if (abortToSend is { } code)
        {
            await SendHandshakeAbortBestEffortAsync(conn, code).ConfigureAwait(false);
            if (shouldBurn)
            {
                await BurnOfferAndTerminateAsync().ConfigureAwait(false);
            }
            else if (terminateReason is not null)
            {
                await TerminateSessionAsync(terminateReason, sendSealedEnd: false, notifyApiDeviceEnd: false).ConfigureAwait(false);
            }
            else if (closeRelay)
            {
                using var closeCts = new CancellationTokenSource(TeardownDrainTimeout);
                await conn.CloseAsync(1000, "offer_closed", closeCts.Token).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientCPaceAsync(ISupportRelayConnection conn, byte[] frame)
    {
        byte[]? serverFinishToSend = null;
        HandshakeAbortCode? abortToSend = null;
        bool shouldBurn = false;
        string? terminateReason = null;
        bool startWriter = false;
        CancellationToken epochCt = default;
        Channel<OutboundRestRecord>? outboundQueue = null;
        SupportAeadChannel? restAead = null;
        ulong writerGen = 0;

        lock (_gate)
        {
            if (_state != AssistProtocolState.OfferOpen || _inFlightAttempt is null)
            {
                abortToSend = HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
            }
            else if (_inFlightAttempt.ClientCPaceReceived)
            {
                // Allow at most one ClientCPace per s_nonce (Spec Section 2.2).
                abortToSend = HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
            }
            else
            {
                var attempt = _inFlightAttempt;
                attempt.ClientCPaceReceived = true;
                var nowMono = _clock.MonotonicNowSeconds;

                if (nowMono >= _offerDeadlineMono)
                {
                    // Offer TTL expired: terminate cleanly instead of burning or leaving offer open (H5).
                    abortToSend = HandshakeAbortCode.OfferExpiredOrBurned;
                    terminateReason = "offer_expired";
                }
                else if (nowMono >= attempt.AttemptDeadlineMono)
                {
                    FailInFlightAttemptLocked("attempt_timeout", out shouldBurn);
                    abortToSend = HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
                }
                else if (!AssistHandshakeWire.TryDecodeClientCPace(frame, out var msg, out _) || msg is null)
                {
                    FailInFlightAttemptLocked("malformed_client_cpace", out shouldBurn);
                    abortToSend = HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
                }
                else if (!AssistHandshakeWire.TryParseResponderAd(msg.AdB, out var adB, out _) || adB is null)
                {
                    FailInFlightAttemptLocked("malformed_adb", out shouldBurn);
                    abortToSend = HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
                }
                else
                {
                    var deviceKey = _deviceKeyProvider.GetOrCreateKey();
                    var consoleKeyFpBytes = SHA256.HashData(attempt.ConsoleKeySpkiDer);

                    var brandId = _brand!.BrandId;
                    var adBValid = adB.ProtocolVersion == AssistWireEncoding.ProtocolVersion &&
                                   string.Equals(adB.SessionId, _sessionId, StringComparison.Ordinal) &&
                                   string.Equals(adB.BrandId, brandId, StringComparison.Ordinal) &&
                                   CryptographicOperations.FixedTimeEquals(adB.DeviceKeyFp, deviceKey.Fingerprint.Span) &&
                                   CryptographicOperations.FixedTimeEquals(adB.ConsoleKeyFp, consoleKeyFpBytes) &&
                                   string.Equals(adB.WebCommit, _options.WebCommit, StringComparison.Ordinal) &&
                                   CryptographicOperations.FixedTimeEquals(adB.RepCredHash, attempt.RepCredential.EnvelopeSha256) &&
                                   CryptographicOperations.FixedTimeEquals(adB.LeaseHash, attempt.InitialLease.EnvelopeSha256);

                    if (!adBValid)
                    {
                        FailInFlightAttemptLocked("adb_mismatch", out shouldBurn);
                        abortToSend = HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
                    }
                    else
                    {
                        var tHash = AssistTranscript.ComputeTranscriptHash(
                            attempt.Ci,
                            attempt.Sid,
                            attempt.Ya,
                            attempt.AdA,
                            msg.Yb,
                            msg.AdB);

                        var consoleSigInput = AssistTranscript.BuildConsoleSigInput(tHash, msg.KcB);
                        if (!AssistProtocolPayloadParser.VerifyP256Signature(attempt.ConsoleKeySpkiDer, consoleSigInput, msg.ConsoleSignature))
                        {
                            FailInFlightAttemptLocked("console_sig_invalid", out shouldBurn);
                            abortToSend = HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
                        }
                        else
                        {
                            byte[]? isk = null;
                            AssistEpochKeys? epoch0Keys = null;
                            try
                            {
                                try
                                {
                                    isk = attempt.Party.Finish(msg.Yb, msg.AdB);
                                    epoch0Keys = AssistKeySchedule.DeriveInitialKeys(isk, tHash);
                                }
                                catch (CryptographicException)
                                {
                                    FailInFlightAttemptLocked("low_order_share", out shouldBurn);
                                    abortToSend = HandshakeAbortCode.InvalidPeerShareOrCryptoAbort;
                                }
                                finally
                                {
                                    if (isk is not null)
                                        CryptographicOperations.ZeroMemory(isk);
                                }

                                if (abortToSend is null && epoch0Keys is not null)
                                {
                                    if (!epoch0Keys.VerifyKcB(tHash, msg.KcB))
                                    {
                                        FailInFlightAttemptLocked("kc_b_mismatch", out shouldBurn);
                                        abortToSend = HandshakeAbortCode.AuthenticationOrKeyConfirmationFailed;
                                    }
                                    else
                                    {
                                        // Step 7 (Spec Section 3.5): Re-verify offer TTL, rep_cred.exp, lease deadline, and directory.
                                        var estNow = _clockAnchor!.EstimateServerNow(nowMono);
                                        var stillValid = nowMono < _offerDeadlineMono &&
                                                         attempt.RepCredential.ExpiresAtUnixSeconds > estNow &&
                                                         nowMono < attempt.LeaseValidation.LeaseDeadlineMonoSeconds &&
                                                         nowMono < attempt.LeaseValidation.LocalMaxSessionMonoSeconds &&
                                                         _directoryService.TryFindActiveBrandForApp(_appId!, estNow, out var activeBrand, out _) &&
                                                         activeBrand is not null &&
                                                         string.Equals(activeBrand.BrandId, _brand.BrandId, StringComparison.Ordinal) &&
                                                         !_revokedSessionIds.Contains(_sessionId!);

                                        if (!stillValid)
                                        {
                                            // Offer/lease/directory expired at KC_B: terminate cleanly rather than burning or leaving open (H5).
                                            abortToSend = HandshakeAbortCode.OfferExpiredOrBurned;
                                            terminateReason = nowMono >= _offerDeadlineMono
                                                ? "offer_expired"
                                                : _revokedSessionIds.Contains(_sessionId!)
                                                    ? "revoked"
                                                    : (nowMono >= attempt.LeaseValidation.LeaseDeadlineMonoSeconds ||
                                                       nowMono >= attempt.LeaseValidation.LocalMaxSessionMonoSeconds)
                                                        ? "lease_expired"
                                                        : "directory_invalid";
                                        }
                                        else
                                        {
                                            // Consume offer and immediately zeroize PRS!
                                            _offerConsumed = true;
                                            WipePrsLocked();
                                            _completedClientNonces.Add(Convert.ToHexStringLower(attempt.ClientNonce));
                                            attempt.Dispose();
                                            _inFlightAttempt = null;

                                            var kcA = epoch0Keys.ComputeKcA(tHash);
                                            epoch0Keys.ClearKeyConfirmationKeys();

                                            var devSig = deviceKey.SignData(AssistTranscript.BuildDeviceSigInput(tHash));
                                            serverFinishToSend = AssistHandshakeWire.EncodeServerFinish(kcA, devSig);

                                            _repCredential = attempt.RepCredential;
                                            _consoleKeySpkiDer = attempt.ConsoleKeySpkiDer;
                                            _transcriptHash = tHash;
                                            _activeLease = attempt.InitialLease;
                                            _leaseDeadlineMono = attempt.LeaseValidation.LeaseDeadlineMonoSeconds;
                                            _localMaxSessionMono = attempt.LeaseValidation.LocalMaxSessionMonoSeconds;
                                            _initialMaxSessionExpUnix = attempt.LeaseValidation.InitialMaxSessionExpUnixSeconds;
                                            _sessionStartExpBaseUnix = attempt.LeaseValidation.SessionStartExpBaseUnixSeconds;
                                            _currentEpoch = 0;
                                            _currentEpochKeys = epoch0Keys;
                                            epoch0Keys = null; // Ownership transferred to _currentEpochKeys (L1).
                                            _restAead = _currentEpochKeys.CreateChannel(_sessionId!, SupportLeg.Rest, SupportDirection.HostToClient);
                                            _restPhase = RestWirePhase.AwaitingClientFinishAck;
                                            _clientReadyDeadlineMono = checked(nowMono + ClientReadyTimeoutSeconds);

                                            _epochIoCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionLifetimeCts!.Token);
                                            _outboundQueue = Channel.CreateUnbounded<OutboundRestRecord>(new UnboundedChannelOptions
                                            {
                                                SingleReader = true,
                                                SingleWriter = false,
                                            });
                                            epochCt = _epochIoCts.Token;
                                            outboundQueue = _outboundQueue;
                                            restAead = _restAead;
                                            writerGen = _resumptionGeneration;
                                            startWriter = true;

                                            var safeRepName = (attempt.RepCredential.SanitizedRepDisplayName ?? string.Empty).Replace(';', ' ').Trim();
                                            var hsSummary = string.IsNullOrEmpty(safeRepName)
                                                ? $"rep={attempt.RepCredential.RepId};epoch=0"
                                                : $"rep={attempt.RepCredential.RepId};epoch=0;rep_name={safeRepName}";
                                            AppendAuditBestEffortLocked(
                                                AuditEventTypes.HandshakeComplete,
                                                hsSummary);
                                        }
                                    }
                                }
                            }
                            finally
                            {
                                epoch0Keys?.Dispose();
                            }
                        }
                    }
                }
            }
        }

        if (serverFinishToSend is not null)
        {
            await conn.SendBinaryAsync(serverFinishToSend, CancellationToken.None).ConfigureAwait(false);
            if (startWriter && outboundQueue is not null && restAead is not null)
            {
                lock (_gate)
                {
                    if (_resumptionGeneration == writerGen && _restAead == restAead)
                    {
                        _restWriterTask = RunOutboundRestWriterAsync(conn, restAead, outboundQueue, writerGen, epochCt);
                    }
                }
            }
        }
        else if (abortToSend is { } code)
        {
            await SendHandshakeAbortBestEffortAsync(conn, code).ConfigureAwait(false);
            if (shouldBurn)
            {
                await BurnOfferAndTerminateAsync().ConfigureAwait(false);
            }
            else if (terminateReason is not null)
            {
                await TerminateSessionAsync(terminateReason, sendSealedEnd: false, notifyApiDeviceEnd: false).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientFinishAckFrameAsync(byte[] frame)
    {
        NativeIdentityPromptRequest? promptToShow = null;
        string? sessionIdForUi = null;
        bool terminate = false;
        string termReason = "client_ready_invalid";

        lock (_gate)
        {
            if (_state != AssistProtocolState.OfferOpen ||
                _restPhase != RestWirePhase.AwaitingClientFinishAck ||
                _restAead is null ||
                _repCredential is null ||
                _brand is null)
            {
                return;
            }

            var nowMono = _clock.MonotonicNowSeconds;
            if (nowMono >= _clientReadyDeadlineMono || nowMono >= Math.Min(_leaseDeadlineMono, _localMaxSessionMono))
            {
                terminate = true;
                termReason = "client_ready_timeout";
            }
            else
            {
                try
                {
                    if (_restAead.ExpectedReceiveCounter != 0)
                    {
                        terminate = true;
                    }
                    else
                    {
                        var plaintext = _restAead.Open(frame);
                        if (!AssistControlMessages.TryParseSealedRestFrame(plaintext, out var msg, out _) ||
                            msg is null ||
                            !string.Equals(msg.ControlType, "client_ready", StringComparison.Ordinal) ||
                            msg.Epoch != 0)
                        {
                            terminate = true;
                        }
                        else
                        {
                            _state = AssistProtocolState.AwaitingIdentityApproval;
                            _pendingApprovalId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                            _identityPromptDeadlineMono = checked(nowMono + IdentityPromptTimeoutSeconds);
                            _authSessionManager.TransitionToAwaitingApproval(_sessionId!);

                            promptToShow = new NativeIdentityPromptRequest(
                                ApprovalId: _pendingApprovalId,
                                SessionId: _sessionId!,
                                BrandName: _brand.SanitizedDisplayName,
                                RepDisplayName: _repCredential.SanitizedRepDisplayName,
                                RepId: _repCredential.RepId,
                                TimeoutSeconds: IdentityPromptTimeoutSeconds);
                            sessionIdForUi = _sessionId;
                        }
                    }
                }
                catch
                {
                    terminate = true;
                }
            }
        }

        if (terminate)
        {
            await TerminateSessionAsync(termReason, sendSealedEnd: false, notifyApiDeviceEnd: true).ConfigureAwait(false);
        }
        else if (promptToShow is not null)
        {
            _uiSink.OnSessionStateChanged(AssistProtocolState.AwaitingIdentityApproval, sessionIdForUi);
            _nativeApproval.ShowIdentityPrompt(promptToShow);
        }
    }

    private async Task HandleActiveRestAeadFrameAsync(byte[] frame, CancellationToken ct)
    {
        byte[] plaintext;
        SupportAeadChannel? aead;
        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected || _restPhase != RestWirePhase.ActiveAead || _restAead is null)
                return;
            aead = _restAead;
        }

        try
        {
            plaintext = aead.Open(frame);
        }
        catch
        {
            // Spec Section 3.8 & 9: Any AEAD error immediately freezes BOTH legs.
            await FreezeForResumptionAsync("rest_aead_error").ConfigureAwait(false);
            return;
        }

        if (!AssistControlMessages.TryParseSealedRestFrame(plaintext, out var msg, out _) || msg is null)
        {
            await FreezeForResumptionAsync("rest_frame_parse_error").ConfigureAwait(false);
            return;
        }

        if (msg.ControlType is not null)
        {
            await HandleSealedControlMessageAsync(msg).ConfigureAwait(false);
            return;
        }

        if (msg.HttpRequest is not null)
        {
            await HandleTunneledHttpRequestAsync(msg.HttpRequest, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleSealedControlMessageAsync(SealedRestMessage msg)
    {
        switch (msg.ControlType)
        {
            case "liveness_response":
                bool freezeDueToLate = false;
                long missedDeadline = 0;
                lock (_gate)
                {
                    if (_state != AssistProtocolState.ActiveConnected)
                        return;

                    var nowMono = _clock.MonotonicNowSeconds;
                    if (_livenessOutstanding &&
                        msg.Epoch == _currentEpoch &&
                        string.Equals(msg.ChallengeId, _pendingLivenessChallengeId, StringComparison.Ordinal) &&
                        string.Equals(msg.NonceBase64Url, _pendingLivenessNonce, StringComparison.Ordinal))
                    {
                        if (nowMono >= _livenessDeadlineMono)
                        {
                            freezeDueToLate = true;
                            missedDeadline = _livenessDeadlineMono;
                        }
                        else
                        {
                            // Spec Section 7.2 rule 2: timely exact match clears outstanding and advances deadline to next_probe + 15.
                            _livenessOutstanding = false;
                            _pendingLivenessChallengeId = null;
                            _pendingLivenessNonce = null;
                            _livenessDeadlineMono = checked(_nextLivenessProbeMono + LivenessProbeIntervalSeconds);
                            if (nowMono >= _nextLivenessProbeMono)
                            {
                                IssueLivenessChallengeLocked(nowMono, isInitialOrPostResume: false);
                            }
                        }
                    }
                }
                if (freezeDueToLate)
                {
                    await FreezeForResumptionAsync("liveness_timeout", checked(missedDeadline + ReconnectWindowSeconds)).ConfigureAwait(false);
                }
                ProgressChangedForTest?.Invoke();
                break;

            case "lease_update":
                bool expired = false;
                lock (_gate)
                {
                    if (_state != AssistProtocolState.ActiveConnected ||
                        _activeLease is null ||
                        _brand is null ||
                        _clockAnchor is null)
                    {
                        return;
                    }

                    var nowMono = _clock.MonotonicNowSeconds;
                    if (nowMono >= Math.Min(_leaseDeadlineMono, _localMaxSessionMono))
                    {
                        expired = true;
                    }
                    else if (!AssistControlMessages.TryBase64UrlDecode(msg.LeaseBase64Url, out var leaseBytes))
                    {
                        AppendAuditBestEffortLocked(AuditEventTypes.LeaseUpdate, "rejected:invalid_base64url");
                    }
                    else
                    {
                        var estNow = _clockAnchor.EstimateServerNow(nowMono);
                        if (!AssistProtocolPayloadParser.TryVerifyAndParseLease(leaseBytes, _directoryService, estNow, out var newLease, out var parseErr) ||
                            newLease is null)
                        {
                            AppendAuditBestEffortLocked(AuditEventTypes.LeaseUpdate, $"rejected:parse_failed");
                        }
                        else
                        {
                            var val = AssistLeaseValidator.ValidateSubsequentLease(
                                newLease,
                                _activeLease,
                                _leaseDeadlineMono,
                                _localMaxSessionMono,
                                _initialMaxSessionExpUnix,
                                _sessionStartExpBaseUnix,
                                _brand.SessionPolicy,
                                _clockAnchor,
                                nowMono,
                                pendingExtensionMaxExpUnixSeconds: _extensionState == ExtensionState.PendingCommit ? _pendingExtensionMaxExpUnix : null,
                                pendingLocalMaxSessionMonoSeconds: _extensionState == ExtensionState.PendingCommit ? _pendingLocalMaxSessionMono : null,
                                confirmedExtensionMaxExpUnixSeconds: _extensionState == ExtensionState.Confirmed ? _confirmedExtensionMaxExpUnix : null);

                            if (!val.IsValid)
                            {
                                AppendAuditBestEffortLocked(AuditEventTypes.LeaseUpdate, $"rejected:seq={newLease.Sequence}");
                            }
                            else if (!val.IsDuplicateIdentical)
                            {
                                if (val.ConfirmedPendingExtension)
                                {
                                    _extensionState = ExtensionState.Confirmed;
                                    _confirmedExtensionMaxExpUnix = newLease.MaxSessionExpUnixSeconds;
                                    _localMaxSessionMono = val.LocalMaxSessionMonoSeconds;
                                    _pendingExtensionOldMaxExpUnix = 0;
                                    _pendingExtensionMaxExpUnix = 0;
                                    _pendingLocalMaxSessionMono = 0;
                                    _pendingExtensionNonce = null;
                                    _pendingExtensionIatUnix = 0;
                                    _pendingExtensionInFlight = false;
                                    AppendAuditBestEffortLocked(AuditEventTypes.SessionExtended, $"new_max_session_exp={newLease.MaxSessionExpUnixSeconds}");
                                }
                                _activeLease = newLease;
                                _leaseDeadlineMono = val.LeaseDeadlineMonoSeconds;
                                AppendAuditBestEffortLocked(AuditEventTypes.LeaseUpdate, $"seq={newLease.Sequence}");
                            }
                        }
                    }
                }

                if (expired)
                {
                    await TerminateSessionAsync("lease_expired", sendSealedEnd: true, notifyApiDeviceEnd: false).ConfigureAwait(false);
                }
                ProgressChangedForTest?.Invoke();
                break;

            case "session_end":
                var reason = string.IsNullOrWhiteSpace(msg.Reason) ? "rep_end" : msg.Reason;
                await TerminateSessionAsync(reason, sendSealedEnd: false, notifyApiDeviceEnd: false).ConfigureAwait(false);
                break;

            case "rekey_required":
                await FreezeForResumptionAsync("peer_rekey_required").ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleTunneledHttpRequestAsync(Models.Panel.RelayHttpRequest request, CancellationToken ct)
    {
        SupportSessionPrincipal? principal;
        ulong generation;
        CancellationToken dispatchCt;
        long leaseMaxBytes = 0;
        string? terminateReason = null;

        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected || _repCredential is null || _brand is null || _clockAnchor is null || _activeLease is null)
                return;

            var nowMono = _clock.MonotonicNowSeconds;
            if (nowMono >= _localMaxSessionMono)
            {
                terminateReason = "session_limit_reached";
                principal = null;
                generation = 0;
                dispatchCt = CancellationToken.None;
            }
            else if (nowMono >= _leaseDeadlineMono)
            {
                terminateReason = "lease_expired";
                principal = null;
                generation = 0;
                dispatchCt = CancellationToken.None;
            }
            else if (nowMono >= _idleDeadlineMono)
            {
                terminateReason = "idle_timeout";
                principal = null;
                generation = 0;
                dispatchCt = CancellationToken.None;
            }
            else
            {
                var estNow = _clockAnchor.EstimateServerNow(nowMono);
                if (!_directoryService.TryFindActiveBrandForApp(_appId!, estNow, out var activeBrand, out _) ||
                    activeBrand is null ||
                    !string.Equals(activeBrand.BrandId, _brand.BrandId, StringComparison.Ordinal))
                {
                    terminateReason = "directory_invalid";
                    principal = null;
                    generation = 0;
                    dispatchCt = CancellationToken.None;
                }
                else
                {
                    // Spec Section 7.3: ONLY explicit interactive rep REST requests reset the 10-minute idle timer.
                    _idleDeadlineMono = checked(nowMono + IdleTimeoutSeconds);
                    principal = new SupportSessionPrincipal(_sessionId!, _brand.BrandId, _repCredential.RepId, GrantEpoch: 0);
                    generation = _resumptionGeneration;
                    dispatchCt = _epochIoCts?.Token ?? ct;
                    leaseMaxBytes = _activeLease.MaxBytes > (ulong)long.MaxValue ? long.MaxValue : (long)_activeLease.MaxBytes;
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

        // Chunked diagnostics exports (GET /diagnostics/support-bundle/download and GET /diagnostics/report.pdf)
        // use the bounded export_start/export_chunk sender with per-chunk lease/revocation/freeze/end gating (Spec Section 7.1).
        if (SupportHttpDispatcher.TryGetChunkedExportKind(request.Method, request.Path, out _, out _))
        {
            Interlocked.Increment(ref _activeExportCount);
            Task? exportTask = null;
            exportTask = Task.Run(async () =>
            {
                IsInsideExportHandler.Value = true;
                try
                {
                    await HandleChunkedExportRequestAsync(request, principal, generation, leaseMaxBytes, dispatchCt).ConfigureAwait(false);
                }
                finally
                {
                    IsInsideExportHandler.Value = false;
                    lock (_gate)
                    {
                        if (exportTask is not null)
                            _activeExportTasks.Remove(exportTask);
                    }
                    Interlocked.Decrement(ref _activeExportCount);
                    ProgressChangedForTest?.Invoke();
                }
            }, CancellationToken.None);
            lock (_gate)
            {
                _activeExportTasks.Add(exportTask);
            }
            return;
        }

        // Dispatch outside _gate; View concurrency is capped at 32 inside SupportHttpDispatcher.
        _ = Task.Run(async () =>
        {
            try
            {
                var outcome = await _httpDispatcher.DispatchAsync(request, principal, dispatchCt).ConfigureAwait(false);

                // Spec Section 7.5: only a COMMITTED Change (2xx response from a Change route under an active write grant)
                // takes the forced-checkpoint fail-closed path. Refused Change attempts (e.g. 403 in Phase 1 view-only)
                // stay on the best-effort route_request path so they cannot force K_dev/TPM signatures or end the session.
                var authSnap = _authSessionManager.GetSnapshot();
                var hasActiveWriteGrant = authSnap.State == Auth.SupportSessionState.ActiveWriteGranted
                    && authSnap.ActiveGrantEpoch > 0
                    && string.Equals(authSnap.ActiveSessionId, principal.SessionId, StringComparison.Ordinal);
                var isCommittedChange = string.Equals(outcome.RouteClass, AuditRouteClasses.Change, StringComparison.Ordinal)
                    && outcome.Response.Status is >= 200 and < 300
                    && hasActiveWriteGrant;

                if (isCommittedChange)
                {
                    // Spec Section 7.5: for an already-committed irreversible Change (route_request),
                    // flush the checkpointed audit entry BEFORE acknowledging; if flush fails, NEVER
                    // automatically retry the irreversible change, report audit_flush_failed, and terminate.
                    string? localSessionId;
                    string? sessionId;
                    byte[]? transcriptHash;
                    lock (_gate)
                    {
                        if (_state != AssistProtocolState.ActiveConnected || _resumptionGeneration != generation)
                            return;

                        localSessionId = _localSessionId;
                        sessionId = _sessionId;
                        transcriptHash = _transcriptHash?.ToArray();
                    }

                    if (!string.IsNullOrEmpty(localSessionId))
                    {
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
                                        RouteTemplate: outcome.RouteTemplate,
                                        RouteClass: outcome.RouteClass,
                                        GrantEpoch: authSnap.ActiveGrantEpoch,
                                        ChangeSeq: 0,
                                        ResultCode: (ushort)Math.Clamp(outcome.Response.Status, 0, ushort.MaxValue),
                                        RedactedSummary: $"{request.Method} {outcome.RouteTemplate}"),
                                    forceCheckpoint: true);
                            }
                        }
                        catch
                        {
                            await TerminateSessionAsync("audit_flush_failed", sendSealedEnd: true, notifyApiDeviceEnd: true).ConfigureAwait(false);
                            return;
                        }
                    }

                    lock (_gate)
                    {
                        if (_state != AssistProtocolState.ActiveConnected || _resumptionGeneration != generation)
                            return;

                        EnqueueOutboundLocked(outcome.SerializedPlaintextUtf8);
                    }
                    return;
                }

                lock (_gate)
                {
                    if (_state != AssistProtocolState.ActiveConnected || _resumptionGeneration != generation)
                        return;

                    AppendAuditBestEffortLocked(
                        AuditEventTypes.RouteRequest,
                        redactedSummary: $"{request.Method} {outcome.RouteTemplate}",
                        routeTemplate: outcome.RouteTemplate,
                        routeClass: outcome.RouteClass,
                        resultCode: (ushort)Math.Clamp(outcome.Response.Status, 0, ushort.MaxValue));

                    EnqueueOutboundLocked(outcome.SerializedPlaintextUtf8);
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled on freeze or session end.
            }
            catch (Exception)
            {
                // Defense-in-depth: never drop response or audit entry on unexpected dispatch exception (H11).
                var errResp = new Models.Panel.RelayHttpResponse
                {
                    Id = request.Id,
                    Status = 500,
                    Body = "{\"error\":\"dispatch_error\"}",
                    ContentType = "application/json",
                };
                var serialized = AssistControlMessages.SerializeRelayHttpResponse(errResp);
                lock (_gate)
                {
                    if (_state != AssistProtocolState.ActiveConnected || _resumptionGeneration != generation)
                        return;

                    AppendAuditBestEffortLocked(
                        AuditEventTypes.RouteRequest,
                        redactedSummary: $"{request.Method} dispatch_error",
                        routeTemplate: string.Empty,
                        routeClass: AuditRouteClasses.None,
                        resultCode: 500);

                    EnqueueOutboundLocked(serialized);
                }
            }
        }, CancellationToken.None);
    }

    private async Task HandleChunkedExportRequestAsync(
        Models.Panel.RelayHttpRequest request,
        SupportSessionPrincipal principal,
        ulong generation,
        long leaseMaxBytes,
        CancellationToken dispatchCt)
    {
        ulong startedAtUtcMs = 0;
        string? startedExportId = null;
        SupportExportStartedInfo? startedInfo = null;
        string? capturedLocalSessionId = null;
        string? capturedSessionId = null;
        byte[]? capturedTranscriptHash = null;

        try
        {
            var outcome = await _httpDispatcher.DispatchChunkedExportAsync(
                request,
                principal,
                leaseMaxBytes,
                sendFrameAsync: (frameBytes, frameCt) => SendExportFrameGatedAsync(frameBytes, principal.SessionId, generation, frameCt),
                onExportStartAsync: async (info, _) =>
                {
                    if (OnBeforeExportStartAuditForTest is { } startHook)
                        await startHook().ConfigureAwait(false);

                    string? localSessionId;
                    string? sessionId;
                    byte[]? transcriptHash;

                    lock (_gate)
                    {
                        if (_state != AssistProtocolState.ActiveConnected || _resumptionGeneration != generation)
                            return SupportExportStartAuditResult.StateChanged;

                        localSessionId = _localSessionId;
                        sessionId = _sessionId;
                        transcriptHash = _transcriptHash?.ToArray();
                    }

                    // Spec Section 7.5: flush checkpointed download-start audit entry BEFORE emitting export_start.
                    ulong startUtcMs = 0;
                    if (!string.IsNullOrEmpty(localSessionId))
                    {
                        try
                        {
                            lock (_auditLifecycleLock)
                            {
                                startUtcMs = _clock.UtcNowUnixMs;
                                var startMonoMs = _clock.MonotonicNowMs;
                                _auditStore.Append(
                                    localSessionId,
                                    new AuditEntryInput(
                                        EventType: AuditEventTypes.Download,
                                        TimestampMonoMs: startMonoMs,
                                        TimestampUtcMs: startUtcMs,
                                        SessionId: sessionId ?? string.Empty,
                                        TranscriptHash: transcriptHash,
                                        RouteTemplate: string.Empty,
                                        RouteClass: AuditRouteClasses.None,
                                        GrantEpoch: 0,
                                        ChangeSeq: 0,
                                        ResultCode: 0,
                                        RedactedSummary: $"status=started;kind={info.Kind};export_id={info.ExportId};total_bytes={info.TotalBytes};sha256={info.Sha256Digest}"));
                            }
                        }
                        catch
                        {
                            return SupportExportStartAuditResult.AuditFlushFailed;
                        }
                    }
                    else
                    {
                        startUtcMs = _clock.UtcNowUnixMs;
                    }

                    // Record that status=started was durably flushed so any subsequent state change writes status=aborted.
                    startedAtUtcMs = startUtcMs;
                    startedExportId = info.ExportId;
                    startedInfo = info;
                    capturedLocalSessionId = localSessionId;
                    capturedSessionId = sessionId;
                    capturedTranscriptHash = transcriptHash;

                    lock (_gate)
                    {
                        if (_state != AssistProtocolState.ActiveConnected || _resumptionGeneration != generation)
                            return SupportExportStartAuditResult.StateChanged;

                        _activeExport = new AssistExportActivitySnapshot(
                            ExportId: info.ExportId,
                            Kind: info.Kind,
                            Status: "in_progress",
                            TotalBytes: info.TotalBytes,
                            Sha256Digest: info.Sha256Digest,
                            StartedAtUtcMs: startedAtUtcMs,
                            CompletedAtUtcMs: null);
                    }

                    return SupportExportStartAuditResult.Allowed;
                },
                ct: dispatchCt).ConfigureAwait(false);

            if (outcome.Status == SupportExportOutcomeStatus.Completed)
            {
                if (OnBeforeExportCompletionAuditForTest is { } hook)
                    await hook().ConfigureAwait(false);

                ulong completedAtUtcMs = _clock.UtcNowUnixMs;
                string? localSessionId;
                string? sessionId;
                byte[]? transcriptHash;

                lock (_gate)
                {
                    if (_resumptionGeneration == generation
                        && _activeExport is not null
                        && string.Equals(_activeExport.ExportId, outcome.ExportId, StringComparison.Ordinal))
                    {
                        _activeExport = null;
                    }

                    if (_state == AssistProtocolState.ActiveConnected && _resumptionGeneration == generation)
                    {
                        _completedExports.Add(new AssistExportActivitySnapshot(
                            ExportId: outcome.ExportId!,
                            Kind: outcome.Kind!,
                            Status: "completed",
                            TotalBytes: outcome.TotalBytes,
                            Sha256Digest: outcome.Sha256Digest!,
                            StartedAtUtcMs: startedAtUtcMs > 0 ? startedAtUtcMs : completedAtUtcMs,
                            CompletedAtUtcMs: completedAtUtcMs));
                    }

                    localSessionId = _localSessionId ?? capturedLocalSessionId;
                    sessionId = _sessionId ?? capturedSessionId;
                    transcriptHash = _transcriptHash?.ToArray() ?? capturedTranscriptHash;
                }

                // Spec Section 7.5: record durable checkpointed download completion entry under audit lifecycle barrier (M3: sample monotonic timestamp inside lock).
                if (!string.IsNullOrEmpty(localSessionId))
                {
                    try
                    {
                        lock (_auditLifecycleLock)
                        {
                            var auditMonoMs = _clock.MonotonicNowMs;
                            var auditUtcMs = _clock.UtcNowUnixMs;
                            _auditStore.Append(
                                localSessionId,
                                new AuditEntryInput(
                                    EventType: AuditEventTypes.Download,
                                    TimestampMonoMs: auditMonoMs,
                                    TimestampUtcMs: auditUtcMs,
                                    SessionId: sessionId ?? string.Empty,
                                    TranscriptHash: transcriptHash,
                                    RouteTemplate: string.Empty,
                                    RouteClass: AuditRouteClasses.None,
                                    GrantEpoch: 0,
                                    ChangeSeq: 0,
                                    ResultCode: 0,
                                    RedactedSummary: $"status=completed;kind={outcome.Kind};export_id={outcome.ExportId};total_bytes={outcome.TotalBytes};sha256={outcome.Sha256Digest}"));
                        }
                    }
                    catch
                    {
                        await TerminateSessionAsync("audit_flush_failed", sendSealedEnd: true, notifyApiDeviceEnd: true).ConfigureAwait(false);
                    }
                }
            }
            else if (outcome.Status == SupportExportOutcomeStatus.RejectedBeforeStart && outcome.ErrorResponse is { } err)
            {
                lock (_gate)
                {
                    if (_resumptionGeneration == generation
                        && _activeExport is not null
                        && startedExportId is not null
                        && string.Equals(_activeExport.ExportId, startedExportId, StringComparison.Ordinal))
                    {
                        _activeExport = null;
                    }

                    if (_state != AssistProtocolState.ActiveConnected || _resumptionGeneration != generation)
                        return;

                    AppendAuditBestEffortLocked(
                        AuditEventTypes.RouteRequest,
                        redactedSummary: $"{request.Method} {err.RouteTemplate}",
                        routeTemplate: err.RouteTemplate,
                        routeClass: err.RouteClass,
                        resultCode: (ushort)Math.Clamp(err.Response.Status, 0, ushort.MaxValue));

                    EnqueueOutboundLocked(err.SerializedPlaintextUtf8);
                }
            }
            else
            {
                lock (_gate)
                {
                    if (_resumptionGeneration == generation
                        && _activeExport is not null
                        && startedExportId is not null
                        && string.Equals(_activeExport.ExportId, startedExportId, StringComparison.Ordinal))
                    {
                        _activeExport = null;
                    }
                }

                if (string.Equals(outcome.AbortReason, "audit_flush_failed", StringComparison.Ordinal))
                {
                    await TerminateSessionAsync("audit_flush_failed", sendSealedEnd: true, notifyApiDeviceEnd: true).ConfigureAwait(false);
                    return;
                }

                // Append download abort audit entry if a download-start entry was already flushed (Spec Section 7.5).
                if (startedExportId is not null && !string.IsNullOrEmpty(capturedLocalSessionId))
                {
                    AppendDownloadAbortedBestEffort(
                        capturedLocalSessionId,
                        capturedSessionId,
                        capturedTranscriptHash,
                        outcome.Kind ?? startedInfo?.Kind ?? string.Empty,
                        outcome.ExportId ?? startedExportId,
                        outcome.TotalBytes,
                        outcome.Sha256Digest ?? startedInfo?.Sha256Digest ?? string.Empty,
                        outcome.AbortReason ?? "aborted");
                }
            }
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (_resumptionGeneration == generation
                    && _activeExport is not null
                    && startedExportId is not null
                    && string.Equals(_activeExport.ExportId, startedExportId, StringComparison.Ordinal))
                {
                    _activeExport = null;
                }
            }

            if (startedExportId is not null && !string.IsNullOrEmpty(capturedLocalSessionId))
            {
                AppendDownloadAbortedBestEffort(
                    capturedLocalSessionId,
                    capturedSessionId,
                    capturedTranscriptHash,
                    startedInfo?.Kind ?? string.Empty,
                    startedExportId,
                    startedInfo?.TotalBytes ?? 0,
                    startedInfo?.Sha256Digest ?? string.Empty,
                    "cancelled");
            }
        }
        catch (Exception)
        {
            var errResp = new Models.Panel.RelayHttpResponse
            {
                Id = request.Id,
                Status = 500,
                Body = "{\"error\":\"dispatch_error\"}",
                ContentType = "application/json",
            };
            var serialized = AssistControlMessages.SerializeRelayHttpResponse(errResp);
            lock (_gate)
            {
                if (_resumptionGeneration == generation
                    && _activeExport is not null
                    && startedExportId is not null
                    && string.Equals(_activeExport.ExportId, startedExportId, StringComparison.Ordinal))
                {
                    _activeExport = null;
                }

                if (_state == AssistProtocolState.ActiveConnected
                    && _resumptionGeneration == generation
                    && startedExportId is null)
                {
                    AppendAuditBestEffortLocked(
                        AuditEventTypes.RouteRequest,
                        redactedSummary: $"{request.Method} dispatch_error",
                        routeTemplate: string.Empty,
                        routeClass: AuditRouteClasses.View,
                        resultCode: 500);

                    EnqueueOutboundLocked(serialized);
                }
            }

            if (startedExportId is not null && !string.IsNullOrEmpty(capturedLocalSessionId))
            {
                AppendDownloadAbortedBestEffort(
                    capturedLocalSessionId,
                    capturedSessionId,
                    capturedTranscriptHash,
                    startedInfo?.Kind ?? string.Empty,
                    startedExportId,
                    startedInfo?.TotalBytes ?? 0,
                    startedInfo?.Sha256Digest ?? string.Empty,
                    "dispatch_error");
            }
        }
    }

    private void AppendDownloadAbortedBestEffort(
        string localSessionId,
        string? sessionId,
        byte[]? transcriptHash,
        string kind,
        string exportId,
        long totalBytes,
        string sha256Digest,
        string reason)
    {
        try
        {
            lock (_auditLifecycleLock)
            {
                _auditStore.Append(
                    localSessionId,
                    new AuditEntryInput(
                        EventType: AuditEventTypes.Download,
                        TimestampMonoMs: _clock.MonotonicNowMs,
                        TimestampUtcMs: _clock.UtcNowUnixMs,
                        SessionId: sessionId ?? string.Empty,
                        TranscriptHash: transcriptHash,
                        RouteTemplate: string.Empty,
                        RouteClass: AuditRouteClasses.None,
                        GrantEpoch: 0,
                        ChangeSeq: 0,
                        ResultCode: 0,
                        RedactedSummary: $"status=aborted;kind={kind};export_id={exportId};total_bytes={totalBytes};sha256={sha256Digest};reason={reason}"));
            }
        }
        catch
        {
            // Audit session may already be closed during concurrent teardown.
        }
    }

    private async Task<bool> SendExportFrameGatedAsync(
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
            if (authSnap.State is not (Auth.SupportSessionState.ActiveViewOnly or Auth.SupportSessionState.ActiveWriteGranted)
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
                        if (!_outboundQueue.Writer.TryWrite(new OutboundRestRecord(framePlaintextUtf8, SentCompletion: sentTcs)))
                        {
                            sentTcs = null;
                            return false;
                        }
                    }
                }
            }
        }

        if (terminateReason is not null)
        {
            var reason = terminateReason;
            // M1: reset AsyncLocal so TerminateSessionAsync waits on the export audit barrier before FinalizeSession.
            _ = Task.Run(() =>
            {
                IsInsideExportHandler.Value = false;
                return TerminateSessionAsync(reason, sendSealedEnd: true, notifyApiDeviceEnd: false);
            });
            return false;
        }

        if (freezeReason is not null)
        {
            var fReason = freezeReason;
            var fDeadline = freezeDeadlineMono;
            _ = Task.Run(() =>
            {
                IsInsideExportHandler.Value = false;
                return FreezeForResumptionAsync(fReason, explicitReconnectDeadlineMono: fDeadline);
            });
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

    private async Task FreezeForResumptionAsync(string reason, long? explicitReconnectDeadlineMono = null, bool fromDeadlineWatcher = false)
    {
        ISupportRelayConnection? oldRest;
        ISupportRelayConnection? oldLive;
        SupportLiveWebSocketAdapter? oldAdapter;
        SupportAeadChannel? oldRestAead;
        SupportAeadChannel? oldLiveAead;
        Task? oldWriterTask;
        CancellationTokenSource? oldEpochCts;
        string? cancelledExtApprovalId = null;
        ulong newGen;
        bool shouldReconnect = false;

        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected)
                return;

            var nowMono = _clock.MonotonicNowSeconds;
            _state = AssistProtocolState.FrozenForResumption;
            _restPhase = RestWirePhase.ResumptionHandshake;
            _resumptionGeneration++;
            newGen = _resumptionGeneration;
            _reconnectDeadlineMono = explicitReconnectDeadlineMono ?? checked(nowMono + ReconnectWindowSeconds);
            _uncommittedR1Retries = 0;
            _consecutiveImmediateDisconnects = 0;

            // Invalidate liveness, in-flight export indicator, and pending prompts.
            _livenessOutstanding = false;
            _pendingLivenessChallengeId = null;
            _pendingLivenessNonce = null;
            cancelledExtApprovalId = _pendingExtensionApprovalId;
            _pendingExtensionApprovalId = null;
            _extensionPromptDeadlineMono = 0;
            _activeExport = null;

            _stagedResumption?.Dispose();
            _stagedResumption = null;

            // Extract old epoch AEAD channels for disposal AFTER writer/adapter drain (C1).
            // Keep _currentEpochKeys for resumption_secret_{N-1} / resume_auth_key_{N-1}.
            oldRestAead = _restAead;
            _restAead = null;
            oldLiveAead = _liveAead;
            _liveAead = null;

            _outboundQueue?.Writer.TryComplete();
            _outboundQueue = null;
            oldWriterTask = _restWriterTask;
            _restWriterTask = null;

            oldEpochCts = _epochIoCts;
            _epochIoCts = null;

            oldRest = _restConn;
            _restConn = null;
            oldLive = _liveConn;
            _liveConn = null;
            oldAdapter = _liveAdapter;
            _liveAdapter = null;

            shouldReconnect = nowMono < ComputeCombinedResumptionDeadlineLocked() && _currentEpoch < MaxReconnectEpochs;
        }

        if (!string.IsNullOrEmpty(cancelledExtApprovalId))
        {
            _nativeApproval.CancelPrompt(cancelledExtApprovalId, "frozen_for_resumption");
        }

        // Cancel epoch IO and wait for serialized senders to drain within a fixed bound BEFORE disposing AEAD keys (C1, H1).
        if (oldEpochCts is not null)
        {
            try { oldEpochCts.Cancel(); } catch { }
        }
        await DrainRestWriterBoundedAsync(oldWriterTask, oldRest).ConfigureAwait(false);
        await DrainLiveAdapterBoundedAsync(oldAdapter, oldLive).ConfigureAwait(false);

        oldRestAead?.Dispose();
        oldLiveAead?.Dispose();
        oldEpochCts?.Dispose();

        if (oldLive is not null)
            await oldLive.DisposeAsync().ConfigureAwait(false);
        if (oldRest is not null)
            await oldRest.DisposeAsync().ConfigureAwait(false);

        _uiSink.OnSessionStateChanged(AssistProtocolState.FrozenForResumption, ActiveSessionId);

        if (!shouldReconnect)
        {
            await TerminateSessionAsync("reconnect_impossible", sendSealedEnd: false, notifyApiDeviceEnd: true, fromDeadlineWatcher: fromDeadlineWatcher).ConfigureAwait(false);
            return;
        }

        await ReconnectRestForResumptionAsync(newGen).ConfigureAwait(false);
    }

    private async Task ReconnectRestForResumptionAsync(ulong generation, int initialBackoffShift = 0)
    {
        var baseDelayMs = Math.Max(1, _options.ReconnectBackoffBaseMs);
        var attempt = initialBackoffShift;

        while (true)
        {
            string? relayUrl;
            string? sessionId;
            string? ridRest;
            byte[]? leaseEnv;
            long trustedNow;
            CancellationToken sessionCt;

            lock (_gate)
            {
                if (_state != AssistProtocolState.FrozenForResumption ||
                    _resumptionGeneration != generation ||
                    _activeLease is null ||
                    _relayUrl is null ||
                    _sessionId is null ||
                    _ridRest is null ||
                    _sessionLifetimeCts is null ||
                    _clock.MonotonicNowSeconds >= ComputeCombinedResumptionDeadlineLocked())
                {
                    return;
                }

                relayUrl = _relayUrl;
                sessionId = _sessionId;
                ridRest = _ridRest;
                leaseEnv = _activeLease.EnvelopeBytes;
                trustedNow = GetTrustedNowSecondsLocked();
                sessionCt = _sessionLifetimeCts.Token;
            }

            if (attempt > 0)
            {
                var shift = Math.Min(attempt - 1, 3);
                var delayMs = Math.Min(baseDelayMs << shift, 2000);
                try
                {
                    await Task.Delay(delayMs, sessionCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                lock (_gate)
                {
                    if (_state != AssistProtocolState.FrozenForResumption ||
                        _resumptionGeneration != generation ||
                        _clock.MonotonicNowSeconds >= ComputeCombinedResumptionDeadlineLocked())
                    {
                        return;
                    }
                    trustedNow = GetTrustedNowSecondsLocked();
                }
            }

            attempt++;

            try
            {
                var deviceKey = _deviceKeyProvider.GetOrCreateKey();
                var conn = await _relayTransport.ConnectHostAsync(
                    relayUrl,
                    new SupportRelayHostAuth(
                        SessionId: sessionId,
                        Rid: ridRest,
                        Leg: SupportLeg.Rest,
                        BuildCredential: _options.RelayBuildCredential,
                        HostTicketEnvelope: null,
                        LeaseEnvelope: leaseEnv,
                        DeviceKey: deviceKey,
                        TrustedNowUnixSeconds: trustedNow),
                    sessionCt).ConfigureAwait(false);

                bool accepted = false;
                lock (_gate)
                {
                    if (_state == AssistProtocolState.FrozenForResumption &&
                        _resumptionGeneration == generation &&
                        _clock.MonotonicNowSeconds < ComputeCombinedResumptionDeadlineLocked())
                    {
                        _restConn = conn;
                        _restPhase = RestWirePhase.ResumptionHandshake;
                        accepted = true;
                        _ = RunRestReceiveLoopAsync(conn, generation, sessionCt);
                    }
                }

                if (!accepted)
                {
                    await conn.DisposeAsync().ConfigureAwait(false);
                }
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // Transient relay connect failure (e.g. relay restart): retry with bounded exponential backoff
                // until ComputeCombinedResumptionDeadlineLocked() elapses (H8).
            }
        }
    }

    private async Task HandleResumptionHandshakeFrameAsync(ISupportRelayConnection conn, ulong generation, byte[] frame)
    {
        if (frame.Length == 0)
        {
            await SendHandshakeAbortBestEffortAsync(conn, HandshakeAbortCode.ResumptionRejected).ConfigureAwait(false);
            return;
        }

        var msgType = (HandshakeMessageType)frame[0];
        if (msgType == HandshakeMessageType.ResumptionInit)
        {
            await HandleResumptionInitAsync(conn, generation, frame).ConfigureAwait(false);
        }
        else if (msgType == HandshakeMessageType.ResumptionFinish)
        {
            await HandleResumptionFinishAsync(conn, generation, frame).ConfigureAwait(false);
        }
        else
        {
            await SendHandshakeAbortBestEffortAsync(conn, HandshakeAbortCode.ResumptionRejected).ConfigureAwait(false);
        }
    }

    private async Task HandleResumptionInitAsync(ISupportRelayConnection conn, ulong generation, byte[] frame)
    {
        if (!AssistHandshakeWire.TryDecodeResumptionInit(frame, out var msg, out _) || msg is null)
        {
            await SendHandshakeAbortBestEffortAsync(conn, HandshakeAbortCode.ResumptionRejected).ConfigureAwait(false);
            return;
        }

        byte[]? r2ToSend = null;
        bool reject = false;

        lock (_gate)
        {
            var nowMono = _clock.MonotonicNowSeconds;
            if (_state != AssistProtocolState.FrozenForResumption ||
                _resumptionGeneration != generation ||
                _currentEpochKeys is null ||
                _activeLease is null ||
                _brand is null ||
                _clockAnchor is null ||
                _transcriptHash is null ||
                _revokedSessionIds.Contains(_sessionId!))
            {
                reject = true;
            }
            else if (nowMono >= ComputeCombinedResumptionDeadlineLocked())
            {
                reject = true;
            }
            else if (msg.ProtocolVersion != AssistWireEncoding.ProtocolVersion ||
                     !string.Equals(msg.SessionId, _sessionId, StringComparison.Ordinal) ||
                     msg.Epoch != _currentEpoch + 1 ||
                     msg.Epoch > MaxReconnectEpochs)
            {
                reject = true;
            }
            else if (!_currentEpochKeys.VerifyResumptionInitMac(
                msg.SessionId,
                msg.Epoch,
                msg.ClientNonce,
                msg.ClientEphemeralPub,
                msg.LeaseEnvelope,
                msg.MacR1))
            {
                // Spec Section 4.1 step 5 & 9: Bad MAC_R1 rejects immediately WITHOUT mutating or zeroizing epoch N-1 secrets.
                reject = true;
            }
            else if (_stagedResumption is not null ||
                     _uncommittedR1Retries >= MaxUncommittedR1Retries ||
                     !_seenResumptionNonces.Add(Convert.ToHexStringLower(msg.ClientNonce)))
            {
                reject = true;
            }
            else
            {
                var estNow = _clockAnchor.EstimateServerNow(nowMono);
                if (!_directoryService.TryFindActiveBrandForApp(_appId!, estNow, out var activeBrand, out _) ||
                    activeBrand is null ||
                    !string.Equals(activeBrand.BrandId, _brand.BrandId, StringComparison.Ordinal))
                {
                    reject = true;
                }
                else if (!AssistProtocolPayloadParser.TryVerifyAndParseLease(msg.LeaseEnvelope, _directoryService, estNow, out var lease, out _) ||
                    lease is null)
                {
                    reject = true;
                }
                else
                {
                    var leaseVal = AssistLeaseValidator.ValidateSubsequentLease(
                        lease,
                        _activeLease,
                        _leaseDeadlineMono,
                        _localMaxSessionMono,
                        _initialMaxSessionExpUnix,
                        _sessionStartExpBaseUnix,
                        _brand.SessionPolicy,
                        _clockAnchor,
                        nowMono,
                        pendingExtensionMaxExpUnixSeconds: _extensionState == ExtensionState.PendingCommit ? _pendingExtensionMaxExpUnix : null,
                        pendingLocalMaxSessionMonoSeconds: _extensionState == ExtensionState.PendingCommit ? _pendingLocalMaxSessionMono : null,
                        confirmedExtensionMaxExpUnixSeconds: _extensionState == ExtensionState.Confirmed ? _confirmedExtensionMaxExpUnix : null);

                    if (!leaseVal.IsValid)
                    {
                        reject = true;
                    }
                    else
                    {
                        var sNonce = RandomNumberGenerator.GetBytes(AssistTranscript.NonceLength);
                        Span<byte> eS = stackalloc byte[X25519.ScalarSize];
                        Span<byte> pubS = stackalloc byte[X25519.FieldSize];
                        try
                        {
                            RandomNumberGenerator.Fill(eS);
                            X25519.DerivePublicKey(eS, pubS);

                            var rHash = AssistTranscript.ComputeResumptionHash(
                                _sessionId!,
                                msg.Epoch,
                                _transcriptHash,
                                msg.ClientNonce,
                                sNonce,
                                msg.ClientEphemeralPub,
                                pubS,
                                msg.LeaseEnvelope);

                            AssistEpochKeys? stagedKeys = null;
                            try
                            {
                                stagedKeys = _currentEpochKeys.DeriveNextResumptionKeysWithX25519(
                                    msg.Epoch,
                                    eS,
                                    msg.ClientEphemeralPub,
                                    rHash);

                                var kcAN = stagedKeys.ComputeResumeKcA(rHash);
                                r2ToSend = AssistHandshakeWire.EncodeResumptionResponse(sNonce, pubS, kcAN);
                                _uncommittedR1Retries++;
                                _consecutiveImmediateDisconnects = 0;
                                _stagedResumption = new StagedResumption
                                {
                                    TargetEpoch = msg.Epoch,
                                    Generation = generation,
                                    ResumptionHash = rHash,
                                    Lease = lease,
                                    LeaseValidation = leaseVal,
                                    StagedKeys = stagedKeys,
                                    StageDeadlineMono = Math.Min(checked(nowMono + ResumptionStageTimeoutSeconds), ComputeCombinedResumptionDeadlineLocked()),
                                };
                                stagedKeys = null; // Ownership transferred to _stagedResumption (L1).
                            }
                            finally
                            {
                                stagedKeys?.Dispose();
                            }
                        }
                        catch (CryptographicException)
                        {
                            reject = true;
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(eS);
                        }
                    }
                }
            }
        }

        if (r2ToSend is not null)
        {
            await conn.SendBinaryAsync(r2ToSend, CancellationToken.None).ConfigureAwait(false);
        }
        else if (reject)
        {
            await SendHandshakeAbortBestEffortAsync(conn, HandshakeAbortCode.ResumptionRejected).ConfigureAwait(false);
        }
    }

    private async Task HandleResumptionFinishAsync(ISupportRelayConnection conn, ulong generation, byte[] frame)
    {
        bool hasStaged;
        lock (_gate)
        {
            hasStaged = _state == AssistProtocolState.FrozenForResumption &&
                        _resumptionGeneration == generation &&
                        _stagedResumption is not null &&
                        _stagedResumption.Generation == generation;
        }

        if (!hasStaged)
        {
            // No staged R1 exists: reject unauthenticated/unexpected R3 without terminating the session (H3).
            await SendHandshakeAbortBestEffortAsync(conn, HandshakeAbortCode.ResumptionRejected).ConfigureAwait(false);
            return;
        }

        if (!AssistHandshakeWire.TryDecodeResumptionFinish(frame, out var msg, out _) || msg is null)
        {
            await TerminateSessionAsync("resumption_malformed_r3", sendSealedEnd: false, notifyApiDeviceEnd: true).ConfigureAwait(false);
            return;
        }

        bool committed = false;
        Channel<OutboundRestRecord>? outboundQueue = null;
        SupportAeadChannel? restAead = null;
        CancellationToken epochCt = default;

        lock (_gate)
        {
            var nowMono = _clock.MonotonicNowSeconds;
            if (_state != AssistProtocolState.FrozenForResumption ||
                _resumptionGeneration != generation ||
                _stagedResumption is null ||
                _stagedResumption.Generation != generation ||
                _revokedSessionIds.Contains(_sessionId!) ||
                nowMono >= ComputeCombinedResumptionDeadlineLocked() ||
                nowMono >= _stagedResumption.StageDeadlineMono)
            {
                _stagedResumption?.Dispose();
                _stagedResumption = null;
            }
            else if (!_stagedResumption.StagedKeys.VerifyResumeKcB(_stagedResumption.ResumptionHash, msg.KcBN))
            {
                _stagedResumption.Dispose();
                _stagedResumption = null;
            }
            else
            {
                // Atomic commit under common lock (Spec Section 4.1 R3 step 3):
                var staged = _stagedResumption;
                _stagedResumption = null;

                _currentEpochKeys?.Dispose();
                staged.StagedKeys.ClearKeyConfirmationKeys();
                _currentEpochKeys = staged.StagedKeys;
                _currentEpoch = staged.TargetEpoch;

                if (!staged.LeaseValidation.IsDuplicateIdentical)
                {
                    if (staged.LeaseValidation.ConfirmedPendingExtension)
                    {
                        _extensionState = ExtensionState.Confirmed;
                        _confirmedExtensionMaxExpUnix = staged.Lease.MaxSessionExpUnixSeconds;
                        _localMaxSessionMono = staged.LeaseValidation.LocalMaxSessionMonoSeconds;
                        _pendingExtensionOldMaxExpUnix = 0;
                        _pendingExtensionMaxExpUnix = 0;
                        _pendingLocalMaxSessionMono = 0;
                        _pendingExtensionNonce = null;
                        _pendingExtensionIatUnix = 0;
                        _pendingExtensionInFlight = false;
                        AppendAuditBestEffortLocked(AuditEventTypes.SessionExtended, $"new_max_session_exp={staged.Lease.MaxSessionExpUnixSeconds};via=resumption");
                    }
                    _activeLease = staged.Lease;
                    _leaseDeadlineMono = staged.LeaseValidation.LeaseDeadlineMonoSeconds;
                    AppendAuditBestEffortLocked(AuditEventTypes.LeaseUpdate, $"seq={staged.Lease.Sequence};via=resumption");
                }

                _restAead?.Dispose();
                _restAead = _currentEpochKeys.CreateChannel(_sessionId!, SupportLeg.Rest, SupportDirection.HostToClient);
                _restPhase = RestWirePhase.AwaitingResumeClientReady;
                _resumeReadyDeadlineMono = Math.Min(checked(nowMono + ResumptionStageTimeoutSeconds), ComputeCombinedResumptionDeadlineLocked());

                _epochIoCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionLifetimeCts!.Token);
                _outboundQueue = Channel.CreateUnbounded<OutboundRestRecord>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false,
                });

                var remainingSec = (uint)Math.Max(0L, Math.Min(_localMaxSessionMono - nowMono, uint.MaxValue));
                EnqueueOutboundLocked(AssistControlMessages.SerializeResumeAck(
                    epoch: _currentEpoch,
                    granted: false,
                    grantEpoch: 0,
                    lastChangeSeq: 0,
                    remainingSessionSec: remainingSec));

                outboundQueue = _outboundQueue;
                restAead = _restAead;
                epochCt = _epochIoCts.Token;
                _restWriterTask = RunOutboundRestWriterAsync(conn, restAead, outboundQueue, generation, epochCt);
                committed = true;
            }
        }

        if (!committed)
        {
            // Spec Section 4.1: R3 verification failure or expired combined deadline -> terminal ENDED.
            await TerminateSessionAsync("resumption_failed", sendSealedEnd: false, notifyApiDeviceEnd: true).ConfigureAwait(false);
            return;
        }
    }

    private async Task HandleResumeClientReadyFrameAsync(ulong generation, byte[] frame)
    {
        bool ready = false;
        CancellationToken epochCt = default;
        string? sessionId = null;

        lock (_gate)
        {
            if (_state != AssistProtocolState.FrozenForResumption ||
                _restPhase != RestWirePhase.AwaitingResumeClientReady ||
                _resumptionGeneration != generation ||
                _restAead is null ||
                _clockAnchor is null ||
                _brand is null ||
                _revokedSessionIds.Contains(_sessionId!))
            {
                return;
            }

            var nowMono = _clock.MonotonicNowSeconds;
            var estNow = _clockAnchor.EstimateServerNow(nowMono);
            if (nowMono >= ComputeCombinedResumptionDeadlineLocked() ||
                nowMono >= _resumeReadyDeadlineMono ||
                !_directoryService.TryFindActiveBrandForApp(_appId!, estNow, out var activeBrand, out _) ||
                activeBrand is null ||
                !string.Equals(activeBrand.BrandId, _brand.BrandId, StringComparison.Ordinal))
            {
                // Spec Section 4.1 & 6.1: missed combined deadline or suspended/invalid brand -> terminal ENDED.
                ready = false;
            }
            else
            {
                try
                {
                    if (_restAead.ExpectedReceiveCounter == 0)
                    {
                        var plaintext = _restAead.Open(frame);
                        if (AssistControlMessages.TryParseSealedRestFrame(plaintext, out var msg, out _) &&
                            msg is not null &&
                            string.Equals(msg.ControlType, "resume_client_ready", StringComparison.Ordinal) &&
                            msg.Epoch == _currentEpoch)
                        {
                            _state = AssistProtocolState.ActiveConnected;
                            _restPhase = RestWirePhase.ActiveAead;
                            IssueLivenessChallengeLocked(nowMono, isInitialOrPostResume: true);
                            AppendAuditBestEffortLocked(AuditEventTypes.Resumption, $"epoch={_currentEpoch}");
                            epochCt = _epochIoCts?.Token ?? CancellationToken.None;
                            sessionId = _sessionId;
                            ready = true;
                        }
                    }
                }
                catch
                {
                    ready = false;
                }
            }
        }

        if (!ready)
        {
            await TerminateSessionAsync("resume_ready_failed", sendSealedEnd: false, notifyApiDeviceEnd: true).ConfigureAwait(false);
            return;
        }

        _uiSink.OnSessionStateChanged(AssistProtocolState.ActiveConnected, sessionId);
        _ = AttachLiveChannelAsync(epochCt);
    }

    private async Task RunOutboundRestWriterAsync(
        ISupportRelayConnection conn,
        SupportAeadChannel aead,
        Channel<OutboundRestRecord> queue,
        ulong generation,
        CancellationToken ct)
    {
        string? freezeReason = null;
        TaskCompletionSource<bool>? currentSentTcs = null;
        try
        {
            await foreach (var record in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                currentSentTcs = record.SentCompletion;
                if (record.IsTerminalEnd)
                {
                    // Best-effort terminal session_end serialized on the sole writer, bounded and cancellable (C1, M1).
                    if (aead.CanSeal(record.PlaintextUtf8.Length))
                    {
                        var endFrame = aead.Seal(record.PlaintextUtf8);
                        using var endSendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        endSendCts.CancelAfter(TerminalSessionEndSendTimeout);
                        await conn.SendBinaryAsync(endFrame, endSendCts.Token).ConfigureAwait(false);
                    }
                    currentSentTcs?.TrySetResult(true);
                    currentSentTcs = null;
                    return;
                }

                if (!aead.CanSeal(record.PlaintextUtf8.Length, record.IsRekeySignal))
                {
                    // Spec Section 3.8: approaching per-key cap -> use reserved headroom for rekey_required, else freeze immediately.
                    if (!record.IsRekeySignal && aead.NeedsRekey)
                    {
                        var rekeyPayload = AssistControlMessages.SerializeRekeyRequired("key_limit");
                        if (aead.CanSeal(rekeyPayload.Length, isRekeySignal: true))
                        {
                            var rekeyFrame = aead.Seal(rekeyPayload, isRekeySignal: true);
                            await conn.SendBinaryAsync(rekeyFrame, ct).ConfigureAwait(false);
                        }
                    }
                    currentSentTcs?.TrySetResult(false);
                    currentSentTcs = null;
                    freezeReason = "rest_key_limit";
                    break;
                }

                var sealedFrame = aead.Seal(record.PlaintextUtf8, record.IsRekeySignal);
                await conn.SendBinaryAsync(sealedFrame, ct).ConfigureAwait(false);
                currentSentTcs?.TrySetResult(true);
                currentSentTcs = null;
            }
        }
        catch (OperationCanceledException)
        {
            // Normal epoch rotation or session end.
            currentSentTcs?.TrySetResult(false);
            return;
        }
        catch
        {
            currentSentTcs?.TrySetResult(false);
            bool stillSameGen;
            lock (_gate)
            {
                stillSameGen = _resumptionGeneration == generation && _state == AssistProtocolState.ActiveConnected;
            }
            if (stillSameGen)
            {
                freezeReason = "rest_send_error";
            }
        }
        finally
        {
            currentSentTcs?.TrySetResult(false);
            while (queue.Reader.TryRead(out var leftover))
            {
                leftover.SentCompletion?.TrySetResult(false);
            }
        }

        if (freezeReason is not null)
        {
            // Dispatch freeze off the writer task so FreezeForResumptionAsync can safely await _restWriterTask without deadlocking (C1).
            var reason = freezeReason;
            _ = Task.Run(() => FreezeForResumptionAsync(reason));
        }
    }

    private (bool Allowed, string? TerminateReason) ValidateActiveLiveGate(ulong generation)
    {
        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected ||
                _resumptionGeneration != generation ||
                _clockAnchor is null ||
                _brand is null ||
                string.IsNullOrEmpty(_appId))
            {
                return (false, null);
            }

            var nowMono = _clock.MonotonicNowSeconds;
            if (nowMono >= _localMaxSessionMono)
                return (false, "session_limit_reached");
            if (nowMono >= _leaseDeadlineMono)
                return (false, "lease_expired");
            if (nowMono >= _idleDeadlineMono)
                return (false, "idle_timeout");

            var estNow = _clockAnchor.EstimateServerNow(nowMono);
            if (!_directoryService.TryGetActiveDirectory(estNow, out var dir, out var dirFail) || dir is null)
            {
                return (false, dirFail == BrandDirectoryFailure.GlobalKillSwitchActive ? "global_kill_switch" : "directory_invalid");
            }

            var currentBrand = dir.FindBrandById(_brand.BrandId);
            if (currentBrand is null || currentBrand.Status != BrandStatus.Active)
                return (false, "brand_suspended");

            if (IsSigningKidRevoked(dir, _repCredential?.SigningKid) ||
                IsSigningKidRevoked(dir, _activeLease?.SigningKid) ||
                IsSigningKidRevoked(dir, _hostTicket?.SigningKid))
            {
                return (false, "api_key_revoked");
            }

            return (true, null);
        }
    }

    private async Task AttachLiveChannelAsync(CancellationToken epochCt)
    {
        if (_multiplexHub is null)
            return;

        string? relayUrl;
        string? sessionId;
        string? ridLive;
        byte[]? leaseEnv;
        long trustedNow;
        SupportAeadChannel? liveAead = null;
        ulong generation;

        lock (_gate)
        {
            if (_state != AssistProtocolState.ActiveConnected ||
                _currentEpochKeys is null ||
                _activeLease is null ||
                _relayUrl is null ||
                _sessionId is null ||
                _ridLive is null)
            {
                return;
            }

            relayUrl = _relayUrl;
            sessionId = _sessionId;
            ridLive = _ridLive;
            leaseEnv = _activeLease.EnvelopeBytes;
            trustedNow = GetTrustedNowSecondsLocked();
            liveAead = _currentEpochKeys.CreateChannel(sessionId, SupportLeg.Live, SupportDirection.HostToClient);
            generation = _resumptionGeneration;
        }

        try
        {
            var deviceKey = _deviceKeyProvider.GetOrCreateKey();
            var liveConn = await _relayTransport.ConnectHostAsync(
                relayUrl,
                new SupportRelayHostAuth(
                    SessionId: sessionId,
                    Rid: ridLive,
                    Leg: SupportLeg.Live,
                    BuildCredential: _options.RelayBuildCredential,
                    HostTicketEnvelope: null,
                    LeaseEnvelope: leaseEnv,
                    DeviceKey: deviceKey,
                    TrustedNowUnixSeconds: trustedNow),
                epochCt).ConfigureAwait(false);

            var adapter = new SupportLiveWebSocketAdapter(
                liveConn,
                liveAead,
                reason => _ = Task.Run(() => FreezeForResumptionAsync(reason)),
                validateActiveGate: () => ValidateActiveLiveGate(generation),
                onTerminate: termReason => _ = Task.Run(() => TerminateSessionAsync(termReason, sendSealedEnd: true, notifyApiDeviceEnd: false)),
                epochCt: epochCt);

            bool attached = false;
            lock (_gate)
            {
                if (_state == AssistProtocolState.ActiveConnected && _resumptionGeneration == generation)
                {
                    _liveAead = liveAead;
                    _liveConn = liveConn;
                    _liveAdapter = adapter;
                    liveAead = null; // ownership transferred to _liveAead (M3)
                    attached = true;
                }
            }

            if (!attached)
            {
                await DrainLiveAdapterBoundedAsync(adapter, liveConn).ConfigureAwait(false);
                liveAead?.Dispose();
                await liveConn.DisposeAsync().ConfigureAwait(false);
                return;
            }

            var attachedAead = _liveAead!;
            var hubTask = _multiplexHub.HandleSupportClientAsync(adapter, sessionId, epochCt);
            var recvTask = RunLiveReceiveLoopAsync(liveConn, attachedAead, adapter, generation, epochCt);
            await Task.WhenAny(hubTask, recvTask).ConfigureAwait(false);

            // If either hubTask or recvTask exited unexpectedly while still active in this generation, freeze both legs (M3).
            if (!epochCt.IsCancellationRequested)
            {
                bool shouldFreeze;
                lock (_gate)
                {
                    shouldFreeze = _state == AssistProtocolState.ActiveConnected && _resumptionGeneration == generation;
                }
                if (shouldFreeze)
                {
                    await FreezeForResumptionAsync("live_channel_exited").ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            liveAead?.Dispose();
        }
        catch
        {
            liveAead?.Dispose();
            bool shouldFreeze;
            lock (_gate)
            {
                shouldFreeze = _state == AssistProtocolState.ActiveConnected && _resumptionGeneration == generation;
            }
            if (shouldFreeze)
            {
                await FreezeForResumptionAsync("live_connect_error").ConfigureAwait(false);
            }
        }
    }

    private async Task RunLiveReceiveLoopAsync(
        ISupportRelayConnection conn,
        SupportAeadChannel aead,
        SupportLiveWebSocketAdapter adapter,
        ulong generation,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && conn.IsOpen)
            {
                var incoming = await conn.ReceiveAsync(ct).ConfigureAwait(false);
                if (incoming.Kind == RelayFrameKind.Close)
                    break;

                if (incoming.Kind == RelayFrameKind.Text)
                {
                    await HandleRelayTextFrameAsync(incoming.Payload).ConfigureAwait(false);
                    continue;
                }

                // Spec Section 5.3 step 4: synchronous lease/ceiling/idle/directory guard on every /ws frame (H6).
                var (allowed, termReason) = ValidateActiveLiveGate(generation);
                if (!allowed)
                {
                    if (!string.IsNullOrEmpty(termReason))
                    {
                        await TerminateSessionAsync(termReason, sendSealedEnd: true, notifyApiDeviceEnd: false).ConfigureAwait(false);
                    }
                    return;
                }

                var plaintext = aead.Open(incoming.Payload);
                await adapter.EnqueueInboundPlaintextAsync(plaintext, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _liveFramesReceivedForTest);
                ProgressChangedForTest?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // AEAD or socket error triggers freeze below.
        }
        finally
        {
            adapter.CompleteInbound();
        }

        bool shouldFreeze;
        lock (_gate)
        {
            shouldFreeze = _state == AssistProtocolState.ActiveConnected && _resumptionGeneration == generation;
        }
        if (shouldFreeze)
        {
            await FreezeForResumptionAsync("live_disconnect_or_aead_error").ConfigureAwait(false);
        }
    }

    private async Task BurnOfferAndTerminateAsync(bool fromDeadlineWatcher = false)
    {
        string? sessionId;
        lock (_gate)
        {
            sessionId = _sessionId;
        }

        await TerminateSessionAsync("offer_burned", sendSealedEnd: false, notifyApiDeviceEnd: false, fromDeadlineWatcher: fromDeadlineWatcher).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(sessionId))
        {
            _uiSink.OnOfferBurned(sessionId, OfferBurnedUiMessage);
            try
            {
                var deviceKey = _deviceKeyProvider.GetOrCreateKey();
                var ch = await _apiClient.RequestOfferBurnChallengeAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
                var sig = DeviceSignatureContracts.SignOfferBurn(deviceKey, sessionId, ch.Challenge);
                await _apiClient.BurnOfferAsync(sessionId, ch.Challenge, sig, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort burn notification; local offer and PRS are already destroyed.
            }
        }
    }

    private async Task<bool> TerminateSessionAsync(
        string reason,
        bool sendSealedEnd,
        bool notifyApiDeviceEnd,
        bool fromDeadlineWatcher = false,
        AssistProtocolState? expectedState = null,
        CancellationToken apiEndCancellationToken = default)
    {
        ISupportRelayConnection? restConn;
        ISupportRelayConnection? liveConn;
        SupportLiveWebSocketAdapter? liveAdapter;
        SupportAeadChannel? restAeadToDispose;
        SupportAeadChannel? liveAeadToDispose;
        Task? writerTask;
        Task? deadlineTask;
        CancellationTokenSource? epochCts;
        CancellationTokenSource? lifetimeCts;
        string? sessionId;
        string? localSessionId;
        byte[]? transcriptHash;
        string? pendingApprovalId;
        string? pendingExtApprovalId = null;
        bool drainWriterForEnd = false;
        TaskCompletionSource? terminationTcs = null;
        Task? existingTermination = null;

        lock (_gate)
        {
            if (expectedState.HasValue && _state != expectedState.Value)
            {
                return false;
            }

            if (_state is AssistProtocolState.Off or AssistProtocolState.Ended)
            {
                existingTermination = _activeTerminationTask;
                restConn = null;
                liveConn = null;
                liveAdapter = null;
                restAeadToDispose = null;
                liveAeadToDispose = null;
                writerTask = null;
                deadlineTask = null;
                epochCts = null;
                lifetimeCts = null;
                sessionId = null;
                localSessionId = null;
                transcriptHash = null;
                pendingApprovalId = null;
            }
            else
            {
                terminationTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _activeTerminationTask = terminationTcs.Task;

                sessionId = _sessionId;
                localSessionId = _localSessionId;
                transcriptHash = _transcriptHash?.ToArray();
                pendingApprovalId = _pendingApprovalId;
                _pendingApprovalId = null;
                pendingExtApprovalId = _pendingExtensionApprovalId;
                _pendingExtensionApprovalId = null;
                _extensionPromptDeadlineMono = 0;
                _ownerUserId = null;
                _ownerSessionId = null;
                ClearPendingExtensionLocked();

                // C1: Route best-effort sealed session_end through the single serialized outbound writer
                // so no two tasks ever call Seal + SendBinaryAsync concurrently.
                if (sendSealedEnd &&
                    _restConn is { IsOpen: true } &&
                    _restAead is { IsFailed: false } &&
                    _outboundQueue is not null &&
                    _restWriterTask is not null &&
                    _restPhase is RestWirePhase.ActiveAead or RestWirePhase.AwaitingClientFinishAck)
                {
                    var endPayload = AssistControlMessages.SerializeSessionEnd(reason);
                    _outboundQueue.Writer.TryWrite(new OutboundRestRecord(endPayload, IsTerminalEnd: true));
                    drainWriterForEnd = true;
                }

                _outboundQueue?.Writer.TryComplete();
                _outboundQueue = null;

                _state = AssistProtocolState.Ended;
                _restPhase = RestWirePhase.None;
                _resumptionGeneration++;

                WipePrsLocked();
                _inFlightAttempt?.Dispose();
                _inFlightAttempt = null;
                _stagedResumption?.Dispose();
                _stagedResumption = null;

                _currentEpochKeys?.Dispose();
                _currentEpochKeys = null;

                // Extract AEAD channels to dispose AFTER writer and live adapter have completely drained (C1).
                restAeadToDispose = _restAead;
                _restAead = null;
                liveAeadToDispose = _liveAead;
                _liveAead = null;

                writerTask = _restWriterTask;
                _restWriterTask = null;
                deadlineTask = _deadlineTask;
                _deadlineTask = null;

                epochCts = _epochIoCts;
                _epochIoCts = null;
                lifetimeCts = _sessionLifetimeCts;
                _sessionLifetimeCts = null;

                restConn = _restConn;
                _restConn = null;
                liveConn = _liveConn;
                _liveConn = null;
                liveAdapter = _liveAdapter;
                _liveAdapter = null;

                _authSessionManager.EndSession(sessionId);
            }
        }

        if (terminationTcs is null)
        {
            if (existingTermination is not null)
                await existingTermination.ConfigureAwait(false);
            return false;
        }

        ProgressChangedForTest?.Invoke();

        try
        {
            if (!string.IsNullOrEmpty(pendingApprovalId))
            {
                _nativeApproval.CancelPrompt(pendingApprovalId, reason);
            }
            if (!string.IsNullOrEmpty(pendingExtApprovalId))
            {
                _nativeApproval.CancelPrompt(pendingExtApprovalId, reason);
            }

            // Wait for sole outbound writer to drain queued frames including terminal session_end BEFORE cancelling epochCts (C1, M1).
            if (drainWriterForEnd && writerTask is not null && !writerTask.IsCompleted)
            {
                using var endDrainCts = new CancellationTokenSource(TerminalSessionEndSendTimeout + TimeSpan.FromMilliseconds(100));
                try { await writerTask.WaitAsync(endDrainCts.Token).ConfigureAwait(false); } catch { }
            }

            if (epochCts is not null)
            {
                try { epochCts.Cancel(); } catch { }
            }
            if (lifetimeCts is not null)
            {
                try { lifetimeCts.Cancel(); } catch { }
            }

            // Ensure writer and live adapter have stopped or been aborted within a fixed bound before disposing keys (C1, H1, M1).
            await DrainRestWriterBoundedAsync(writerTask, restConn).ConfigureAwait(false);
            await DrainLiveAdapterBoundedAsync(liveAdapter, liveConn).ConfigureAwait(false);

            restAeadToDispose?.Dispose();
            liveAeadToDispose?.Dispose();
            epochCts?.Dispose();
            lifetimeCts?.Dispose();

            if (liveConn is not null)
                await liveConn.DisposeAsync().ConfigureAwait(false);
            if (restConn is not null)
                await restConn.DisposeAsync().ConfigureAwait(false);

            // Await deadline watcher exit only when not executing inside RunDeadlineWatcherAsync itself (M1, L1).
            if (deadlineTask is not null && !fromDeadlineWatcher && !deadlineTask.IsCompleted)
            {
                Interlocked.Increment(ref _deadlineTaskWaitCountForTest);
                OnDeadlineTaskWaitForTest?.Invoke();
                using var deadlineWaitCts = new CancellationTokenSource(TeardownDrainTimeout);
                try { await deadlineTask.WaitAsync(deadlineWaitCts.Token).ConfigureAwait(false); } catch { }
            }

            // Wait bounded for all in-flight export handlers to finish their audit append before finalizing the chain (Spec Section 7.5, H1, M1).
            Task[]? exportTasksToAwait = null;
            if (!IsInsideExportHandler.Value)
            {
                lock (_gate)
                {
                    if (_activeExportTasks.Count > 0)
                        exportTasksToAwait = _activeExportTasks.ToArray();
                }
            }
            if (exportTasksToAwait is not null && exportTasksToAwait.Length > 0)
            {
                OnExportAuditBarrierWaitForTest?.Invoke();
                using var exportWaitCts = new CancellationTokenSource(TeardownDrainTimeout);
                try { await Task.WhenAll(exportTasksToAwait).WaitAsync(exportWaitCts.Token).ConfigureAwait(false); } catch { }
            }

            // Finalize local audit chain with K_dev-signed terminal session_end checkpoint.
            if (!string.IsNullOrEmpty(localSessionId))
            {
                try
                {
                    lock (_auditLifecycleLock)
                    {
                        _auditStore.FinalizeSession(
                            localSessionId,
                            _clock.MonotonicNowMs,
                            _clock.UtcNowUnixMs,
                            sessionId ?? string.Empty,
                            transcriptHash,
                            reason);
                    }
                }
                catch
                {
                    // Audit store may already be closed or failed.
                }
            }

            // Best-effort K_dev-signed device End to nexus-api (Spec Section 5.1).
            if (notifyApiDeviceEnd && !string.IsNullOrEmpty(sessionId))
            {
                var apiReason = DeviceSignatureContracts.IsValidDeviceEndReason(reason) ? reason : "local_error";
                try
                {
                    using var endCts = CancellationTokenSource.CreateLinkedTokenSource(apiEndCancellationToken);
                    endCts.CancelAfter(DeviceEndNotificationTimeout);
                    var deviceKey = _deviceKeyProvider.GetOrCreateKey();
                    var ch = await _apiClient.RequestDeviceEndChallengeAsync(sessionId, endCts.Token).ConfigureAwait(false);
                    var sig = DeviceSignatureContracts.SignDeviceEnd(deviceKey, sessionId, apiReason, ch.Challenge);
                    await _apiClient.EndSessionByDeviceAsync(sessionId, apiReason, ch.Challenge, sig, endCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Spec Section 7.1: local customer End is authoritative; API lease expiry backstops delivery failure.
                }
            }

            _uiSink.OnSessionStateChanged(AssistProtocolState.Ended, sessionId);
            _uiSink.OnSessionEnded(sessionId, reason);
        }
        finally
        {
            terminationTcs.TrySetResult();
            lock (_gate)
            {
                if (ReferenceEquals(_activeTerminationTask, terminationTcs.Task))
                    _activeTerminationTask = null;
            }
        }
        return true;
    }

    private void IssueLivenessChallengeLocked(long nowMono, bool isInitialOrPostResume)
    {
        var challengeId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var nonce = AssistControlMessages.Base64UrlEncode(RandomNumberGenerator.GetBytes(16));

        _livenessOutstanding = true;
        _pendingLivenessChallengeId = challengeId;
        _pendingLivenessNonce = nonce;
        _livenessDeadlineMono = isInitialOrPostResume
            ? checked(nowMono + LivenessProbeIntervalSeconds)
            : Math.Min(_livenessDeadlineMono, checked(nowMono + LivenessProbeIntervalSeconds));
        _nextLivenessProbeMono = checked(nowMono + LivenessProbeIntervalSeconds);

        EnqueueOutboundLocked(AssistControlMessages.SerializeLivenessChallenge(_currentEpoch, challengeId, nonce));
    }

    private void EnqueueOutboundLocked(byte[] plaintextUtf8, bool isRekeySignal = false)
    {
        _outboundQueue?.Writer.TryWrite(new OutboundRestRecord(plaintextUtf8, isRekeySignal));
    }

    private void FailInFlightAttemptLocked(string reason, out bool shouldBurn)
    {
        if (_inFlightAttempt is not null)
        {
            _completedClientNonces.Add(Convert.ToHexStringLower(_inFlightAttempt.ClientNonce));
            _inFlightAttempt.Dispose();
            _inFlightAttempt = null;
        }
        AppendAuditBestEffortLocked(AuditEventTypes.HandshakeFailed, reason);
        shouldBurn = _cpaceAttempts >= MaxCPaceAttempts;
    }

    private long ComputeCombinedResumptionDeadlineLocked()
    {
        var combined = _reconnectDeadlineMono;
        if (_leaseDeadlineMono > 0)
            combined = Math.Min(combined, _leaseDeadlineMono);
        if (_localMaxSessionMono > 0)
            combined = Math.Min(combined, _localMaxSessionMono);
        if (_idleDeadlineMono > 0)
            combined = Math.Min(combined, _idleDeadlineMono);
        return combined;
    }

    private long GetTrustedNowSeconds()
    {
        lock (_gate)
            return GetTrustedNowSecondsLocked();
    }

    private long GetTrustedNowSecondsLocked()
    {
        if (_clockAnchor is not null)
            return _clockAnchor.EstimateServerNow(_clock.MonotonicNowSeconds);
        return _clock.UtcNowUnixSeconds;
    }

    private static bool IsSigningKidRevoked(BrandDirectory dir, string? kid)
    {
        if (string.IsNullOrEmpty(kid))
            return false;
        for (var i = 0; i < dir.RevokedApiKids.Count; i++)
        {
            if (string.Equals(dir.RevokedApiKids[i], kid, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void WipePrsLocked()
    {
        if (_prsBytes is not null)
        {
            CryptographicOperations.ZeroMemory(_prsBytes);
            _prsBytes = null;
        }
    }

    private void AppendAuditBestEffortLocked(
        string eventType,
        string redactedSummary,
        string routeTemplate = "",
        string routeClass = AuditRouteClasses.None,
        ushort resultCode = 0)
    {
        if (string.IsNullOrEmpty(_localSessionId))
            return;

        try
        {
            lock (_auditLifecycleLock)
            {
                _auditStore.Append(
                    _localSessionId,
                    new AuditEntryInput(
                        EventType: eventType,
                        TimestampMonoMs: _clock.MonotonicNowMs,
                        TimestampUtcMs: _clock.UtcNowUnixMs,
                        SessionId: _sessionId ?? string.Empty,
                        TranscriptHash: _transcriptHash?.ToArray(),
                        RouteTemplate: routeTemplate,
                        RouteClass: routeClass,
                        GrantEpoch: 0,
                        ChangeSeq: 0,
                        ResultCode: resultCode,
                        RedactedSummary: redactedSummary));
            }
        }
        catch
        {
            // Non-checkpoint audit events are best-effort; checkpointed transitions handle errors explicitly.
        }
    }

    private void ResetSessionFieldsLocked()
    {
        WipePrsLocked();
        _completedClientNonces.Clear();
        _seenResumptionNonces.Clear();
        _inFlightAttempt?.Dispose();
        _inFlightAttempt = null;
        _stagedResumption?.Dispose();
        _stagedResumption = null;
        _currentEpochKeys?.Dispose();
        _currentEpochKeys = null;
        _restAead?.Dispose();
        _restAead = null;
        _liveAead?.Dispose();
        _liveAead = null;
        _localSessionId = null;
        _sessionId = null;
        _appId = null;
        _ownerUserId = null;
        _ownerSessionId = null;
        _brand = null;
        _locator4 = null;
        _ridRest = null;
        _ridLive = null;
        _relayUrl = null;
        _hostTicket = null;
        _clockAnchor = null;
        _offerDeadlineMono = 0;
        _offerConsumed = false;
        _cpaceAttempts = 0;
        _repCredential = null;
        _consoleKeySpkiDer = null;
        _transcriptHash = null;
        _activeLease = null;
        _leaseDeadlineMono = 0;
        _activeExport = null;
        _completedExports.Clear();
        _localMaxSessionMono = 0;
        _initialMaxSessionExpUnix = 0;
        _sessionStartExpBaseUnix = 0;
        _idleDeadlineMono = 0;
        _clientReadyDeadlineMono = 0;
        _identityPromptDeadlineMono = 0;
        _pendingApprovalId = null;
        _activeStartedAtMono = 0;
        ClearPendingExtensionLocked();
        _confirmedExtensionMaxExpUnix = 0;
        _pendingExtensionApprovalId = null;
        _extensionPromptDeadlineMono = 0;
        _currentEpoch = 0;
        _reconnectDeadlineMono = 0;
        _resumeReadyDeadlineMono = 0;
        _uncommittedR1Retries = 0;
        _livenessOutstanding = false;
        _pendingLivenessChallengeId = null;
        _pendingLivenessNonce = null;
        _livenessDeadlineMono = 0;
        _nextLivenessProbeMono = 0;
    }

    private static async Task DrainRestWriterBoundedAsync(Task? writerTask, ISupportRelayConnection? restConn)
    {
        if (writerTask is null || writerTask.IsCompleted)
            return;

        using var drainCts = new CancellationTokenSource(TeardownDrainTimeout);
        try
        {
            await writerTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
            return;
        }
        catch
        {
            // Writer did not finish within bound; abort the underlying connection to unblock any stalled write.
        }

        restConn?.Abort();
        if (!writerTask.IsCompleted)
        {
            using var postAbortCts = new CancellationTokenSource(PostAbortDrainTimeout);
            try { await writerTask.WaitAsync(postAbortCts.Token).ConfigureAwait(false); } catch { }
        }
    }

    private static async Task DrainLiveAdapterBoundedAsync(SupportLiveWebSocketAdapter? liveAdapter, ISupportRelayConnection? liveConn)
    {
        if (liveAdapter is null)
            return;

        bool drained = false;
        using (var drainCts = new CancellationTokenSource(TeardownDrainTimeout))
        {
            try
            {
                await liveAdapter.CloseAndDrainAsync(drainCts.Token).ConfigureAwait(false);
                drained = true;
            }
            catch
            {
                // Bound elapsed while rid_live was stalled.
            }
        }

        if (!drained)
        {
            // Abort the live connection (do not gracefully close) when the drain bound passes (H1).
            liveConn?.Abort();
            using var postAbortCts = new CancellationTokenSource(PostAbortDrainTimeout);
            try { await liveAdapter.CloseAndDrainAsync(postAbortCts.Token).ConfigureAwait(false); } catch { }
        }
    }

    private static async Task SendHandshakeAbortBestEffortAsync(ISupportRelayConnection conn, HandshakeAbortCode code)
    {
        try
        {
            if (conn.IsOpen)
                await conn.SendBinaryAsync(AssistHandshakeWire.EncodeHandshakeAbort(code), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best effort.
        }
    }
}
