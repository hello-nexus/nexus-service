using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Nexus.Service.Models.Panel;
using Nexus.Service.Net;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;

namespace Nexus.Service.Panel;

public sealed class PanelPhonePairingService
{
    public const string PresenceTopic = "panel/phone/presence";
    public const string SessionCookieName = "nexus_phone_token";
    public static readonly TimeSpan SessionIdle = TimeSpan.FromDays(30);
    /// <summary>
    /// Sessions claimed over plain HTTP (browser fallback) get a much
    /// shorter idle window than the SPKI-pinned HTTPS path, so a sniffed
    /// cookie expires in hours rather than weeks.
    /// </summary>
    public static readonly TimeSpan HttpSessionIdle = TimeSpan.FromHours(24);
    private const int PairTtlSeconds = 60;
    private const int MaxSessions = 12;
    /// <summary>
    /// Upper bound on an accepted client-provided <c>deviceId</c>. A UUID is 36
    /// chars; this leaves slack for a vendor-prefixed form while rejecting absurd
    /// values that a misbehaving / hostile client could use to bloat settings.json.
    /// An over-length id is treated as "no dedup id" (empty) rather than truncated.
    /// </summary>
    private const int MaxDeviceIdLength = 128;
    private const long LastSeenRefreshMs = 60_000;
    private const long RecentSessionWindowMs = LastSeenRefreshMs * 2 + 15_000;
    private static readonly long SessionIdleMs = (long)SessionIdle.TotalMilliseconds;
    private static readonly long HttpSessionIdleMs = (long)HttpSessionIdle.TotalMilliseconds;

    // Manual pair-code (BT-SSP-style numeric comparison) tunables. Matches
    // the QR TTL so both pairing paths feel identical from the dashboard.
    public const int PairCodeTtlSeconds = 60;
    /// <summary>
    /// Default window during which Wi-Fi pairing (<c>/pair-wifi/initiate</c>) is
    /// accepted after the user opens pairing on the PC (QR or code dialog).
    /// Covers the 60s QR refresh interval with margin while closing promptly
    /// once the pairing UI is dismissed.
    /// </summary>
    public const int PairArmWindowSeconds = 120;
    private const int PairArmMaxTtlSeconds = 600;
    private const int PairCodeMaxAttempts = 5;
    private const long PairCodeLockoutMs = 5 * 60 * 1000;
    internal const int UnarmedWifiMaxRequests = 20;
    internal const long UnarmedWifiWindowMs = 60_000;
    private static readonly byte[] SasInfoPrefix = Encoding.UTF8.GetBytes("nexus-pair-sas-v1|");

    private readonly IConfigStore _store;
    private readonly MultiplexHub _hub;
    private readonly Nexus.Service.Telemetry.ITelemetry? _telemetry;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTime> _pairTokens = new(StringComparer.Ordinal);

    // Pair-code state. _pairCode holds the one active code (replaced on
    // /start); _pairCodeAttempts tracks per-IP brute-force lockouts.
    private readonly object _pairCodeLock = new();
    private PairCodeState? _pairCode;
    // Unix ms until which unsolicited Wi-Fi pairing requests are accepted
    // (armed when the user opens pairing on the PC). Guarded by _pairCodeLock.
    private long _wifiPairArmedUntilMs;
    // Per-dialog arm windows keyed by the hold id each open Pair remote surface sends; guarded by _pairCodeLock.
    private readonly Dictionary<string, long> _wifiPairHoldsUntilMs = new(StringComparer.Ordinal);
    // Released hold ids, kept for one arm window so a QR or code request still in flight at close cannot re-arm them.
    private readonly Dictionary<string, long> _wifiPairReleasedHoldsUntilMs = new(StringComparer.Ordinal);
    private const int MaxWifiPairHolds = 32;
    // Relay pair tokens parked on a pending request (guarded by _lock). A held
    // token cannot be claimed again, so one photographed QR is one prompt.
    private readonly HashSet<string> _heldRelayTokens = new(StringComparer.Ordinal);
    // Unix ms of the last auto-open; at most one per AutoOpenMinIntervalMs overall.
    private long _lastAutoOpenMs;
    private readonly Dictionary<string, HashSet<string>> _seenRelaySalts = new(StringComparer.Ordinal);
    private const int MaxRelaySaltsPerToken = 64;
    private const long AutoOpenMinIntervalMs = 60_000;
    // Collection window an approved request keeps past its original expiry.
    private const long ApprovedCollectGraceMs = 15_000;
    private readonly Dictionary<string, PairCodeAttempt> _pairCodeAttempts = new(StringComparer.Ordinal);
    // Sliding-window flood guard for unarmed /pair-wifi/initiate probes, kept
    // separate from _pairCodeAttempts so closed-pairing taps never trigger the
    // 5-attempt failed-code lockout. Guarded by _pairCodeLock.
    private readonly Dictionary<string, Queue<long>> _unarmedWifiProbes = new(StringComparer.Ordinal);

    public int ServicePort { get; set; } = 9400;
    public int HttpsPort { get; set; }

    /// <summary>
    /// SHA-256(SPKI) of the local HTTPS cert, base64url-no-pad. Embedded in
    /// the pair QR's Universal Link as the `fp` query param so the iOS
    /// companion app can cert-pin before its first TLS handshake.
    /// </summary>
    public string SpkiFingerprint { get; set; } = string.Empty;

    /// <summary>
    /// Latency-nearest relay region tag (e.g. "ap"), stamped into the pair QR as
    /// the `r` query param so the phone connects to the SAME regional relay this
    /// host registered on. Empty ⇒ no tag ⇒ the phone uses the legacy default.
    /// Set by <c>RelayConnectionService</c> once the /relays directory resolves.
    /// </summary>
    public string RelayRegionTag { get; set; } = string.Empty;

    /// <summary>
    /// Public Universal Link host. The QR encodes
    /// `https://&lt;PublicLinkHost&gt;/r/pair?host=&lt;lan&gt;&port=&lt;p&gt;&pair=&lt;t&gt;&fp=&lt;spki&gt;`
    /// so iOS Camera + Universal Links + the app's in-app scanner all decode
    /// the same payload. The web fallback at /r/pair handles "no app installed"
    /// by redirecting to the LAN URL or linking to the App Store.
    /// </summary>
    public string PublicLinkHost { get; set; } = "hellonexus.com";

    /// <summary>
    /// Resolves the user-visible host PC name. Reads
    /// NexusSettings.HostDisplayName each call so a settings update is
    /// reflected immediately in the next QR / claim / /ping payload, then
    /// falls back to the OS-reported machine name when the override is empty.
    /// </summary>
    public string MachineName => ResolveMachineName();

    public PanelPhonePairingService(IConfigStore store, MultiplexHub hub, Nexus.Service.Telemetry.ITelemetry? telemetry = null)
    {
        _store = store;
        _hub = hub;
        _telemetry = telemetry;

        // Retain the currently-pending pair request so a dashboard that
        // connects mid-handshake (e.g. one opened from the tray pairing
        // notification, after the one-shot live broadcast already fired)
        // immediately receives it on subscribe and pops the Allow/Deny
        // modal. Returns null once the request is decided / denied /
        // expired so a late or reconnecting dashboard never resurrects a
        // dead prompt.
        _hub.RegisterSnapshotProvider(PanelTopics.PairCodeRequest, BuildPendingRequestSnapshot);
    }

    /// <summary>
    /// Fired when a phone submits a pair request but no dashboard is
    /// currently subscribed to surface the Allow/Deny modal - i.e. the
    /// Nexus window isn't open. The Windows tray host turns this into a
    /// native notification; clicking it opens the dashboard, which then
    /// receives the retained request via the snapshot provider. No-op on
    /// platforms / modes without a tray host subscribed.
    /// </summary>
    public event Action<PairAttentionNotice>? PairRequestNeedsAttention;

    /// <summary>
    /// Fired when the pending request reaches a terminal state (allowed,
    /// denied, cancelled, or expired) so the tray host can dismiss any
    /// notification it raised for it.
    /// </summary>
    public event Action? PairRequestResolved;

    /// <summary>
    /// Fired for every new pending host-approval request, whether or not a
    /// dashboard is subscribed. The host wires it to bring the desktop window
    /// forward so the retained request pops the Allow/Deny modal.
    /// </summary>
    public event Action? PairRequestCreated;

    /// <summary>Minimal payload for <see cref="PairRequestNeedsAttention"/>.</summary>
    public sealed record PairAttentionNotice(string DeviceLabel, string RemoteAddress = "")
    {
        public string FormatDisplayLabel(string fallback = "Phone remote")
        {
            var sanitized = SanitizeControlChars(DeviceLabel);
            var label = string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
            var ip = SanitizeControlChars(RemoteAddress);
            return string.IsNullOrWhiteSpace(ip)
                ? label
                : $"{label} ({ip})";
        }
    }

    /// <summary>
    /// Strips ASCII/Unicode control characters (including CR/LF/TAB) and
    /// collapses whitespace so a LAN caller cannot inject spoofed lines into
    /// tray balloons or pairing prompts.
    /// </summary>
    internal static string SanitizeControlChars(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        var sb = new StringBuilder(value.Length);
        var lastSpace = false;
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                if (!lastSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
                continue;
            }
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
                continue;
            }
            sb.Append(ch);
            lastSpace = false;
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// Fired whenever the set of outstanding (unconsumed, unexpired) QR pair
    /// tokens changes - a token is minted in <see cref="CreatePairQr"/>, consumed
    /// in <see cref="ClaimCore"/>, or reaped on expiry. <c>RelayConnectionService</c>
    /// listens on this to reconcile its per-token pair rendezvous links the same
    /// way it reconciles session links off <see cref="IConfigStore.OnChanged"/>:
    /// it desires one host link per outstanding pair token (keyed by rid_pair)
    /// when relay + remote control are on, and drops a link as soon as its token
    /// leaves the set. No poll loop; this is the push signal.
    /// </summary>
    public event Action? OutstandingPairTokensChanged;

    /// <summary>
    /// An outstanding QR pair token plus its derived <see cref="PairRoot"/>. The
    /// relay client uses <see cref="PairRoot"/> to derive the pair rendezvous id
    /// (rid_pair) and the per-connection claim AEAD key; the plaintext
    /// <see cref="Token"/> is what <see cref="ClaimCore"/> consumes once a phone
    /// proves possession by completing the sealed handshake.
    /// </summary>
    public readonly record struct OutstandingPairToken(string Token, byte[] PairRoot);

    /// <summary>
    /// Snapshot the live (unconsumed, unexpired) pair tokens, each with its
    /// derived pairRoot, for the relay client to register a pair rendezvous per
    /// token. Prunes expired tokens first so the relay never desires a link for a
    /// token that can no longer be claimed.
    /// </summary>
    public IReadOnlyList<OutstandingPairToken> GetOutstandingPairTokens()
    {
        List<string> tokens;
        int reaped;
        lock (_lock)
        {
            reaped = PruneExpiredPairsLocked();
            tokens = _pairTokens.Keys.ToList();
        }
        // If expiry shrank the set, push the change so any reconcile that raced
        // this read converges (and stale pair links get dropped) - no poll loop.
        if (reaped > 0)
            RaisePairTokensChanged();
        var result = new List<OutstandingPairToken>(tokens.Count);
        foreach (var token in tokens)
            result.Add(new OutstandingPairToken(token, Nexus.Service.Relay.RelayCrypto.DerivePairRoot(token)));
        return result;
    }

    private void RaisePairTokensChanged()
    {
        try { OutstandingPairTokensChanged?.Invoke(); }
        catch { /* listener is best-effort; never let it break a claim/mint */ }
    }

    /// <summary>
    /// Single chokepoint for every pair-code "request" and "cancelled"
    /// frame. Fans the frame out to live dashboard subscribers, and - for a
    /// fresh "request" with no subscriber listening - raises
    /// <see cref="PairRequestNeedsAttention"/> so the desktop surfaces a
    /// notification. "cancelled" frames resolve any raised notification.
    /// </summary>
    private void PublishPairCodeFrame(PanelPhonePairCodeRequestFrame frame)
    {
        PanelTopics.BroadcastPairCodeRequest(_hub, frame);

        if (string.Equals(frame.Kind, "request", StringComparison.Ordinal))
        {
            ScheduleRequestExpiry(frame.RequestId, frame.ExpiresAt);
            RaiseCreatedDebounced();

            // Gate on live subscribers: if a dashboard is connected it
            // shows the modal itself, so a notification would be redundant.
            if (!_hub.TopicHasSubscribers(PanelTopics.PairCodeRequest))
            {
                try { PairRequestNeedsAttention?.Invoke(new PairAttentionNotice(frame.DeviceLabel, frame.RemoteAddress)); }
                catch { /* notification is best-effort */ }
            }
        }
        else if (string.Equals(frame.Kind, "cancelled", StringComparison.Ordinal))
        {
            ResolvePairAttention();
        }
    }

    /// <summary>
    /// A request nobody decides would otherwise leave every subscriber's prompt
    /// up until the next touch; arm a one-shot that retires it at its TTL.
    /// </summary>
    private void ScheduleRequestExpiry(string requestId, long expiresAt)
    {
        var delayMs = Math.Max(0, expiresAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) + 250;
        _ = Task.Delay(TimeSpan.FromMilliseconds(delayMs))
            .ContinueWith(_ => ExpireIfStale(requestId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), TaskScheduler.Default);
    }

    /// <summary>
    /// Retire the pending request <paramref name="requestId"/> when its TTL has
    /// lapsed and the host never decided, and tell every subscriber to dismiss.
    /// A request the host already approved or denied was announced then.
    /// </summary>
    internal void ExpireIfStale(string requestId, long nowMs)
    {
        string? relayToken = null;
        lock (_pairCodeLock)
        {
            if (_pairCode is not { } state
                || !string.Equals(state.RequestId, requestId, StringComparison.Ordinal)
                || state.ExpiresAt > nowMs
                || state.HostApproved
                || state.HostDenied)
            {
                return;
            }
            relayToken = state.RelayPairToken;
            _pairCode = null;
        }
        DropRelayPairToken(relayToken);
        PublishPairCodeFrame(new PanelPhonePairCodeRequestFrame
        {
            Kind = "cancelled",
            RequestId = requestId,
            Reason = "expired",
        });
    }

    /// <summary>Remove a relay claim's held pair token once its request is decided, so the relay drops the pair rendezvous.</summary>
    private void DropRelayPairToken(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return;
        bool removed;
        lock (_lock)
        {
            _heldRelayTokens.Remove(token);
            _seenRelaySalts.Remove(token);
            removed = _pairTokens.Remove(token);
        }
        if (removed)
            RaisePairTokensChanged();
    }

    /// <summary>
    /// Bring the desktop window forward for a new request, debounced overall
    /// (a LAN host rotating addresses cannot pop it repeatedly)
    /// and off the calling thread: the Windows launcher blocks on schtasks and
    /// callers may hold the pair-code lock.
    /// </summary>
    private void RaiseCreatedDebounced()
    {
        var handler = PairRequestCreated;
        if (handler is null)
            return;
        var now = ClockMs();
        var last = Interlocked.Read(ref _lastAutoOpenMs);
        if (last != 0 && now - last < AutoOpenMinIntervalMs)
            return;
        if (Interlocked.CompareExchange(ref _lastAutoOpenMs, now, last) != last)
            return;
        AutoOpenDispatch(() =>
        {
            try { handler(); }
            catch { /* window open is best-effort */ }
        });
    }

    /// <summary>Unix-ms clock for the auto-open debounce; replaced in tests.</summary>
    internal Func<long> ClockMs { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Runs the auto-open handler off the calling thread; replaced in tests so dispatch is observable.</summary>
    internal Action<Action> AutoOpenDispatch { get; set; } = work => _ = Task.Run(work);

    private void ResolvePairAttention()
    {
        try { PairRequestResolved?.Invoke(); }
        catch { /* best-effort */ }
    }

    /// <summary>
    /// Snapshot provider for <c>panel/phone/pair-code/request</c>. Returns
    /// the live request envelope only while it is still awaiting the
    /// host's Allow/Deny - a phone has submitted (RequestId set), the host
    /// hasn't decided, and the TTL hasn't lapsed. Any other state returns
    /// null so a connecting dashboard sees nothing stale.
    /// </summary>
    private ReadOnlyMemory<byte>? BuildPendingRequestSnapshot()
    {
        PanelPhonePairCodeRequestFrame frame;
        lock (_pairCodeLock)
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_pairCode is not { } state) return null;
            if (string.IsNullOrEmpty(state.RequestId)) return null; // no phone has submitted yet
            if (state.HostApproved || state.HostDenied) return null; // host already decided
            if (state.ExpiresAt <= nowMs) return null;               // expired

            frame = new PanelPhonePairCodeRequestFrame
            {
                Kind = "request",
                RequestId = state.RequestId,
                Sas = state.Sas,
                DeviceLabel = DescribeDevice(state.PhoneUserAgent),
                RemoteAddress = state.PhoneRemoteAddress,
                UserAgent = state.PhoneUserAgent,
                ExpiresAt = state.ExpiresAt,
                Source = state.Source,
                WifiDiscoveryOn = IsWifiDiscoveryOn(),
            };
        }
        return PanelTopics.BuildPairCodeRequestEnvelope(frame);
    }

    private string ResolveMachineName()
    {
        var settings = _store.Load();
        var overrideName = settings.HostDisplayName;
        if (!string.IsNullOrWhiteSpace(overrideName))
            return overrideName;
        return GetDefaultMachineName();
    }

    /// <summary>
    /// Persists the user-overridden host display name. Whitespace clears
    /// the override so subsequent reads fall back to the OS machine name.
    /// Input is trimmed, internal whitespace runs collapsed, and length
    /// capped at 64 chars (matching the QR/claim normalisation) so a
    /// LAN client can't bloat settings.json with arbitrary bytes.
    /// </summary>
    public string SetHostDisplayName(string? value)
    {
        string normalized;
        if (string.IsNullOrWhiteSpace(value))
        {
            normalized = "";
        }
        else
        {
            var collapsed = string.Join(
                " ",
                value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
            normalized = collapsed.Length <= 64 ? collapsed : collapsed[..64];
        }
        _store.Update(s =>
        {
            s.HostDisplayName = normalized;
        });
        return ResolveMachineName();
    }

    public PanelPhonePairQrResponse CreatePairQr(string? holdId = null)
    {
        var token = CreateToken(24);
        var expires = DateTime.UtcNow.AddSeconds(PairTtlSeconds);
        lock (_lock)
        {
            PruneExpiredPairsLocked();
            _pairTokens[token] = expires;
        }
        // Opening the Pair Remote QR dialog signals explicit user intent to pair.
        ArmWifiPairing(PairArmWindowSeconds, holdId);
        // A fresh outstanding token: the relay registers its pair rendezvous.
        RaisePairTokensChanged();

        var lanHost = LocalNetwork.GetLocalIp();
        var lanPort = HttpsPort > 0 ? HttpsPort : ServicePort;
        var machineName = NormalizeMachineName(MachineName);
        var url = BuildPairUrl(lanHost, lanPort, token, machineName);
        return new PanelPhonePairQrResponse
        {
            Url = url,
            QrDataUrl = LocalNetwork.GenerateQrSvgDataUrl(url),
            MachineName = machineName,
            TtlSeconds = PairTtlSeconds,
            ExpiresAt = new DateTimeOffset(expires).ToUnixTimeMilliseconds(),
            HttpPort = ServicePort,
        };
    }

    private string BuildPairUrl(string lanHost, int lanPort, string pairToken, string machineName)
    {
        // When the public link host is configured, emit the Universal Link
        // form so iOS hands the URL off to the installed app. When unset
        // (testing), fall back to the legacy direct LAN URL so phones on
        // the same network can still open the panel in Safari.
        // hellonexus.com/r/pair is ours, so a build with no credential emits the
        // direct LAN URL instead - the same fallback an unset host already uses.
        if (string.IsNullOrWhiteSpace(PublicLinkHost) || !Common.ClientCredential.IsOfficial)
        {
            var scheme = HttpsPort > 0 ? "https" : "http";
            return $"{scheme}://{lanHost}:{lanPort}/panel/phone?pair={Uri.EscapeDataString(pairToken)}&machineName={Uri.EscapeDataString(machineName)}";
        }

        var qs = new StringBuilder();
        qs.Append("host=").Append(Uri.EscapeDataString(lanHost));
        qs.Append("&port=").Append(lanPort);
        qs.Append("&pair=").Append(Uri.EscapeDataString(pairToken));
        qs.Append("&machineName=").Append(Uri.EscapeDataString(machineName));
        if (!string.IsNullOrEmpty(SpkiFingerprint))
        {
            qs.Append("&fp=").Append(Uri.EscapeDataString(SpkiFingerprint));
        }
        // Regional relay tag: the phone resolves `r` to the same relay this host
        // registered on (absent ⇒ legacy default). Optional + ignored by the LAN
        // path, so old clients are unaffected.
        if (!string.IsNullOrEmpty(RelayRegionTag))
        {
            qs.Append("&r=").Append(Uri.EscapeDataString(RelayRegionTag));
        }
        // Plain-HTTP port for the browser fallback at /r/pair (Continue in
        // browser). Native iOS uses `port` (HTTPS) + SPKI pinning instead.
        qs.Append("&httpPort=").Append(ServicePort);
        return $"https://{PublicLinkHost}/r/pair?{qs}";
    }

    public PanelPhoneClaimResponse Claim(string pairToken, HttpContext context)
        => Claim(pairToken, deviceId: "", deviceName: "", context);

    public PanelPhoneClaimResponse Claim(string pairToken, string? deviceId, HttpContext context)
        => Claim(pairToken, deviceId, deviceName: "", context);

    public PanelPhoneClaimResponse Claim(string pairToken, string? deviceId, string? deviceName, HttpContext context, bool supportsSasApproval = false)
    {
        var userAgent = context.Request.Headers["User-Agent"].ToString();
        var remoteAddress = RemoteKey(context);
        // A deviceId on the POST body wins; fall back to the ?deviceId= query
        // param. Both claim paths funnel the same stable id into ClaimCore.
        var effectiveDeviceId = string.IsNullOrWhiteSpace(deviceId)
            ? context.Request.Query["deviceId"].ToString()
            : deviceId;
        var presentedSessionId = ResolveValidSessionId(context);
        var result = ClaimCore(
            pairToken,
            // The client-detected class (iPad / Android tablet) wins; the UA guess
            // can't tell an iPad from a Mac or a Samsung tablet from a phone.
            // Blank falls back to DescribeDevice(UA) inside ClaimCore.
            deviceName: deviceName ?? "",
            userAgent: userAgent,
            remoteAddress: remoteAddress,
            deviceId: effectiveDeviceId,
            overRelay: false,
            claimedOverHttps: context.Request.IsHttps,
            supportsSasApproval: supportsSasApproval,
            presentedValidSession: !string.IsNullOrEmpty(presentedSessionId),
            presentedSessionId: presentedSessionId);

        if (!result.Ok)
        {
            return new PanelPhoneClaimResponse { Paired = false, Error = result.Error };
        }

        if (result.NeedsApproval)
        {
            return new PanelPhoneClaimResponse
            {
                Paired = false,
                NeedsApproval = true,
                RequestId = result.RequestId,
                Sas = result.Sas,
                SpkiFingerprint = result.Spki,
                MachineName = result.MachineName,
                ExpiresAt = result.ExpiresAt,
            };
        }

        return new PanelPhoneClaimResponse
        {
            Paired = true,
            Token = result.SessionToken,
            MachineName = result.MachineName,
            // The phone's paired-PC store dedups records by this fingerprint;
            // the relay claim path already returns it.
            SpkiFingerprint = string.IsNullOrEmpty(SpkiFingerprint) ? null : SpkiFingerprint,
        };
    }

    /// <summary>
    /// Outcome of <see cref="ClaimCore"/>. On success <see cref="SessionToken"/>
    /// is the plaintext token the caller hands back to the phone (it is gone from
    /// the PC afterward, hash-only), and <see cref="Spki"/> is the leaf SPKI
    /// fingerprint. On failure <see cref="Error"/> mirrors the HTTP claim's
    /// error sentinels.
    /// </summary>
    public readonly record struct ClaimResult(
        bool Ok, string SessionToken, string MachineName, string Spki, string Error,
        bool NeedsApproval, string RequestId, string Sas, long ExpiresAt)
    {
        public static ClaimResult Fail(string error) => new(false, "", "", "", error, false, "", "", 0);
    }

    /// <summary>True while a session is still inside its own idle limit (long for HTTPS-claimed, short for plain HTTP).</summary>
    internal static bool IsSessionLive(PanelPhoneSessionToken session, long nowMs)
    {
        var lastSeen = session.LastSeenAt > 0 ? session.LastSeenAt : session.CreatedAt;
        var idleLimit = session.ClaimedOverHttps ? SessionIdleMs : HttpSessionIdleMs;
        return lastSeen > 0 && nowMs - lastSeen <= idleLimit;
    }

    /// <summary>
    /// Remote address used to key lockouts and confirm matching. The tunnel's
    /// stand-in address counts only on a request the tunnel middleware marked;
    /// the same address from anywhere else is no identity at all.
    /// </summary>
    private static string RemoteKey(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is not null
            && PhoneTunnelPorts.IsStandInAddress(address)
            && !PhoneTunnelPorts.IsTunnelRequest(context))
        {
            return "";
        }
        return address?.ToString() ?? "";
    }

    /// <summary>
    /// Returns the authenticated session id when the request carries a live
    /// session token (bearer or cookie), or null otherwise. Binding re-pair
    /// SAS-bypass and permission preservation to this exact session id stops
    /// an unprivileged session from taking over or inheriting another device's
    /// permissions by supplying its deviceId or sharing an IP+UA fingerprint.
    /// </summary>
    private string? ResolveValidSessionId(HttpContext context)
    {
        var bearer = Nexus.Service.Auth.AuthRequestPolicy.ExtractBearerToken(context);
        if (TryValidateSessionToken(bearer, context, out var bearerSessionId) && !string.IsNullOrEmpty(bearerSessionId))
            return bearerSessionId;
        var cookie = context.Request.Cookies[SessionCookieName];
        if (!string.Equals(bearer, cookie, StringComparison.Ordinal)
            && TryValidateSessionToken(cookie, context, out var cookieSessionId)
            && !string.IsNullOrEmpty(cookieSessionId))
        {
            return cookieSessionId;
        }
        return null;
    }

    /// <summary>Test seam: runs between the early single-flight check and the locked recheck.</summary>
    internal Action? BeforeFlightRecheck { get; set; }

    /// <summary>Put a one-shot token back when the claim that consumed it lost the single-flight race.</summary>
    internal void RestoreConsumedToken(string pairToken, bool consumed, DateTime expiry, HashSet<string>? salts)
    {
        // A token that lapsed while the claim ran stays dead.
        if (!consumed || expiry <= DateTime.UtcNow)
            return;
        lock (_lock)
        {
            _pairTokens[pairToken] = expiry;
            // Consuming left the salts to a later prune; hand them back so a restored token still refuses replays.
            if (salts is not null)
                _seenRelaySalts[pairToken] = salts;
        }
        RaisePairTokensChanged();
    }

    /// <summary>
    /// Record a relay connSalt for a pair token; false when it was already used (or the
    /// per-token cap is reached). The relay picks the salt and the AEAD nonce is only
    /// dir||counter, so a salt may key a channel once, however often the link is rebuilt.
    /// </summary>
    public bool TryRegisterRelaySalt(string pairToken, string salt)
    {
        lock (_lock)
        {
            // A dead or empty token is never keyed.
            if (!_pairTokens.TryGetValue(pairToken, out var liveUntil) || liveUntil <= DateTime.UtcNow)
                return false;
            // The cap bounds memory; a relay burning it only refuses its own channels.
            if (!_seenRelaySalts.TryGetValue(pairToken, out var set))
                _seenRelaySalts[pairToken] = set = new HashSet<string>(StringComparer.Ordinal);
            return set.Count < MaxRelaySaltsPerToken && set.Add(salt);
        }
    }

    /// <summary>True while a request is pending, or approved and not yet collected. A denied request is final for its token but frees the host.</summary>
    private bool PairFlightBusy()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_pairCodeLock)
            return _pairCode is { RequestId: { Length: > 0 }, HostDenied: false } state && state.ExpiresAt > nowMs;
    }

    /// <summary>
    /// Single chokepoint for minting + storing a paired-phone session, shared by
    /// the LAN HTTP <see cref="Claim"/> and the claim-over-relay path. Validates
    /// the pair token (exists, not expired), CONSUMES it single-use (firing the
    /// outstanding-token-changed event so the relay drops its pair rendezvous and
    /// picks up the new session's runtime rendezvous), then mints a session token,
    /// derives + stores its RelayKey, and returns the plaintext token once.
    ///
    /// <paramref name="overRelay"/> records the provenance; a relay-claimed
    /// session is end-to-end authenticated (the AEAD decrypt of the claim request
    /// already proves token possession), so it is stored
    /// <see cref="PanelPhoneSessionToken.ClaimedOverHttps"/>=true to get the long
    /// 30-day idle window, exactly like an SPKI-pinned HTTPS claim. There is no
    /// remote IP / per-request UA bind on a relayed session - the relay obscures
    /// the client address and a hard bind would 401 the app on every reconnect -
    /// so it follows the same skip the HTTPS path uses.
    /// </summary>
    public ClaimResult ClaimCore(
        string pairToken,
        string deviceName,
        string userAgent,
        string remoteAddress,
        string deviceId,
        bool overRelay,
        bool claimedOverHttps,
        bool supportsSasApproval = false,
        bool presentedValidSession = false,
        string? presentedSessionId = null)
    {
        if (!GetRemoteControlEnabled())
            return ClaimResult.Fail("remote-disabled");

        if (string.IsNullOrWhiteSpace(pairToken))
            return ClaimResult.Fail("missing pairing token");

        // Only a device presenting its own live session skips host approval.
        var needsApproval = !presentedValidSession;

        // Single-flight, like the code and Wi-Fi flows: no claim may replace a
        // request that is pending or approved and not yet collected.
        // Non-consuming look at the token first, so an expired token reports
        // expired and a relay token with a request parked on it admits no second claim.
        lock (_lock)
        {
            PruneExpiredPairsLocked();
            if (!_pairTokens.TryGetValue(pairToken, out var peekExpiry) || peekExpiry <= DateTime.UtcNow)
            {
                _pairTokens.Remove(pairToken);
                return ClaimResult.Fail("pairing token expired");
            }
            if (needsApproval && overRelay && _heldRelayTokens.Contains(pairToken))
                return ClaimResult.Fail("claim-in-progress");
        }

        if (needsApproval && PairFlightBusy())
            return ClaimResult.Fail("code-in-use");

        bool consumed = false;
        DateTime tokenExpiry;
        HashSet<string>? saltSnapshot = null;
        lock (_lock)
        {
            PruneExpiredPairsLocked();
            if (!_pairTokens.TryGetValue(pairToken, out tokenExpiry) || tokenExpiry <= DateTime.UtcNow)
            {
                _pairTokens.Remove(pairToken);
                return ClaimResult.Fail("pairing token expired");
            }
            // A client that cannot render the SAS prompt can never be approved.
            // The token stays valid so the user can retry from an updated app.
            if (needsApproval && !supportsSasApproval)
                return ClaimResult.Fail("update_required");
            // A relay claim keeps its token (and so its pair rendezvous) until
            // the host decides, because the phone has no session to poll with.
            if (!(needsApproval && overRelay))
            {
                _seenRelaySalts.TryGetValue(pairToken, out saltSnapshot);
                _pairTokens.Remove(pairToken);
                consumed = true;
            }
        }

        // The token is gone from the outstanding set: tell the relay so it tears
        // down the pair rendezvous (and, once the session below is persisted,
        // brings up that session's runtime rendezvous on the next reconcile).
        if (consumed)
        {
            RaisePairTokensChanged();
        }

        // Host-approval gate: every claim without a presented live session.
        var normalizedDeviceIdForGate = NormalizeDeviceId(deviceId);
        if (needsApproval)
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var expires = nowMs + PairCodeTtlSeconds * 1000L;
            var nonce = RandomNumberGenerator.GetBytes(16);
            var requestId = CreateToken(16);
            var sas = ComputeSas(string.Empty, nonce, SpkiFingerprint);
            var sanitizedName = SanitizeControlChars(deviceName);
            var deviceLabel = string.IsNullOrWhiteSpace(sanitizedName) ? DescribeDevice(userAgent) : sanitizedName;
            if (deviceLabel.Length > 64)
            {
                deviceLabel = deviceLabel[..64];
            }
            var normalizedRemote = NormalizeRemoteAddress(remoteAddress);

            string? supersededRelayToken = null;
            BeforeFlightRecheck?.Invoke();
            lock (_pairCodeLock)
            {
                // Lost a race with another request since the early check.
                if (_pairCode is { RequestId: { Length: > 0 }, HostDenied: false } && _pairCode.ExpiresAt > nowMs)
                {
                    RestoreConsumedToken(pairToken, consumed, tokenExpiry, saltSnapshot);
                    return ClaimResult.Fail("code-in-use");
                }

                // Overwriting a denied relay request: its token dies with it.
                supersededRelayToken = _pairCode?.RelayPairToken;
                _pairCode = new PairCodeState
                {
                    Code = string.Empty,
                    Nonce = nonce,
                    ExpiresAt = expires,
                    RequestId = requestId,
                    Sas = sas,
                    PhoneRemoteAddress = normalizedRemote,
                    PhoneUserAgent = userAgent,
                    DeviceId = normalizedDeviceIdForGate,
                    DeviceName = deviceName ?? "",
                    // A relayed claim is E2E-authenticated, like a pinned HTTPS one.
                    ClaimedOverHttps = claimedOverHttps || overRelay,
                    RelayPairToken = overRelay ? pairToken : "",
                    Source = "qr",
                };
            }

            if (supersededRelayToken != pairToken)
                DropRelayPairToken(supersededRelayToken);

            if (overRelay)
            {
                // Hold the token for the request's lifetime, not its own shorter TTL.
                lock (_lock)
                {
                    if (_pairTokens.ContainsKey(pairToken))
                    {
                        _pairTokens[pairToken] = DateTimeOffset.FromUnixTimeMilliseconds(expires).UtcDateTime;
                        _heldRelayTokens.Add(pairToken);
                    }
                }
            }

            PublishPairCodeFrame(new PanelPhonePairCodeRequestFrame
            {
                Kind = "request",
                RequestId = requestId,
                Sas = sas,
                DeviceLabel = deviceLabel,
                RemoteAddress = normalizedRemote,
                UserAgent = userAgent,
                ExpiresAt = expires,
                Source = "qr",
                WifiDiscoveryOn = IsWifiDiscoveryOn(),
            });

            return new ClaimResult(
                Ok: true,
                SessionToken: "",
                MachineName: NormalizeMachineName(MachineName),
                Spki: SpkiFingerprint,
                Error: "",
                NeedsApproval: true,
                RequestId: requestId,
                Sas: sas,
                ExpiresAt: expires);
        }

        var sessionToken = CreateToken(32);
        var hash = HashToken(sessionToken);
        var relayKey = ComputeRelayKey(sessionToken);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var normalizedName = NormalizeSessionDisplayName(deviceName, userAgent);
        // A relayed claim is E2E-authenticated and carries no usable client IP,
        // so it skips the IP+UA bind - same treatment as an HTTPS-pinned claim.
        var effectiveHttps = overRelay || claimedOverHttps;
        var deviceFingerprint = overRelay ? "" : BuildDeviceFingerprint(userAgent, remoteAddress);
        var normalizedDeviceId = NormalizeDeviceId(deviceId);

        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.PanelPhoneSessions ??= new List<PanelPhoneSessionToken>();
            // Dedup = by deviceId OR by fingerprint. The client-provided
            // deviceId covers the relay path (no usable IP/UA ⇒ empty
            // fingerprint), while the fingerprint still covers LAN where IP/UA
            // are available. Either match drops the prior session for this
            // device so re-pairing replaces rather than accumulates.
            bool? preservedAllowPower = null;
            bool? preservedAllowScreenCapture = null;
            if (presentedValidSession && !string.IsNullOrEmpty(presentedSessionId))
            {
                // Preserve permissions and replace ONLY the exact session that
                // authenticated this request - never another device's session
                // matched by attacker-supplied deviceId or shared IP+UA.
                var prior = s.Auth.PanelPhoneSessions.FirstOrDefault(session =>
                    string.Equals(session.Id, presentedSessionId, StringComparison.Ordinal));
                if (prior is not null)
                {
                    preservedAllowPower = prior.AllowPower ?? true;
                    preservedAllowScreenCapture = prior.AllowScreenCapture ?? true;
                    s.Auth.PanelPhoneSessions.Remove(prior);
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(normalizedDeviceId))
                {
                    s.Auth.PanelPhoneSessions.RemoveAll(session =>
                        string.Equals(session.DeviceId, normalizedDeviceId, StringComparison.Ordinal));
                }
                if (!string.IsNullOrEmpty(deviceFingerprint))
                {
                    s.Auth.PanelPhoneSessions.RemoveAll(session =>
                        string.Equals(GetSessionFingerprint(session), deviceFingerprint, StringComparison.Ordinal));
                }
            }
            s.Auth.PanelPhoneSessions.Insert(0, new PanelPhoneSessionToken
            {
                Id = CreateToken(9),
                Hash = hash,
                RelayKey = relayKey,
                Name = normalizedName,
                // Device class frozen at claim time. Name can later be renamed by
                // the user; DeviceType stays the original class so the session
                // list's type line survives a rename (and reflects the client's
                // detection, which beats the UA guess).
                DeviceType = normalizedName,
                UserAgent = userAgent,
                RemoteAddress = remoteAddress,
                DeviceFingerprint = deviceFingerprint,
                DeviceId = normalizedDeviceId,
                CreatedAt = now,
                LastSeenAt = now,
                ClaimedOverHttps = effectiveHttps,
                AllowPower = preservedAllowPower ?? true,
                AllowScreenCapture = preservedAllowScreenCapture ?? true,
            });
            NormalizeSessionList(s.Auth.PanelPhoneSessions, now);
        });

        _telemetry?.Capture(Nexus.Service.Telemetry.TelemetryEvents.PairCompleted, ("transport", overRelay ? "relay" : "lan"));

        return new ClaimResult(
            Ok: true,
            SessionToken: sessionToken,
            MachineName: NormalizeMachineName(MachineName),
            Spki: SpkiFingerprint,
            Error: "",
            NeedsApproval: false,
            RequestId: "",
            Sas: "",
            ExpiresAt: 0);
    }

    /// <summary>
    /// Pick a stored session display name: a non-blank explicit device name wins
    /// (the relay claim carries the phone's own label), otherwise fall back to
    /// the UA-derived descriptor the HTTP claim has always used. Trimmed + capped
    /// to match the QR/claim normalisation.
    /// </summary>
    private static string NormalizeSessionDisplayName(string? deviceName, string? userAgent)
    {
        var candidate = string.IsNullOrWhiteSpace(deviceName) ? DescribeDevice(userAgent ?? "") : deviceName.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = DescribeDevice(userAgent ?? "");
        return candidate.Length <= 64 ? candidate : candidate[..64];
    }

    public PanelPhoneServiceInfoResponse GetServiceInfo()
        => new() { MachineName = NormalizeMachineName(MachineName) };

    /// <summary>
    /// Device class + display label for one stored session. Persisted class wins
    /// (client-detected at claim); legacy sessions stored before DeviceType
    /// existed fall back to the UA descriptor. A custom name wins over the class
    /// unless it is the legacy generic "Phone remote" placeholder.
    /// </summary>
    private static (string DeviceType, string DisplayName) DescribeSession(PanelPhoneSessionToken s)
    {
        var deviceType = string.IsNullOrWhiteSpace(s.DeviceType)
            ? DescribeDevice(s.UserAgent)
            : s.DeviceType;
        var displayName = string.IsNullOrWhiteSpace(s.Name) ||
            (string.Equals(s.Name, "Phone remote", StringComparison.Ordinal) && deviceType != "Phone remote")
            ? deviceType
            : s.Name;
        return (deviceType, displayName);
    }

    /// <summary>Display label for a paired session, used to attribute phone→PC transfers. Empty when the id is unknown.</summary>
    public string GetSessionDisplayName(string id)
    {
        var s = SnapshotSessionList()?.FirstOrDefault(t => t.Id == id);
        return s is null ? "" : DescribeSession(s).DisplayName;
    }

    public PanelPhoneSessionsResponse GetSessions(int connectedCount)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sessions = GetNormalizedSessionSnapshot(now);
        var items = sessions
            .OrderByDescending(GetSessionActivity)
            .Select(s =>
            {
                var lastSeen = GetSessionActivity(s);
                var (deviceType, displayName) = DescribeSession(s);
                return new PanelPhoneSessionDto
                {
                    Id = s.Id,
                    Name = displayName,
                    DeviceType = deviceType,
                    UserAgent = s.UserAgent,
                    RemoteAddress = s.RemoteAddress,
                    CreatedAt = s.CreatedAt,
                    LastSeenAt = lastSeen,
                    ExpiresAt = lastSeen > 0 ? lastSeen + SessionIdleMs : 0,
                    RecentlyActive = lastSeen > 0 && now - lastSeen <= RecentSessionWindowMs,
                    // Live transport for this session: "relay" if a relay-bridged
                    // hub client is up, "lan" for a direct /ws client, null if not
                    // currently connected.
                    ConnectedVia = _hub.GetConnectedTransport(s.Id ?? ""),
                    AllowPower = s.AllowPower ?? true,
                    AllowScreenCapture = s.AllowScreenCapture ?? true,
                };
            })
            .ToList();

        return new PanelPhoneSessionsResponse
        {
            ConnectedCount = connectedCount,
            AuthorizedCount = items.Count,
            SessionIdleMs = SessionIdleMs,
            Now = now,
            Sessions = items,
        };
    }

    /// <summary>
    /// A paired phone session with the bytes the relay client needs to bring
    /// up an end-to-end-encrypted host socket: the opaque <paramref name="Id"/>
    /// (passed into the hub so the killswitch can close the relayed session)
    /// and the decoded <paramref name="RelayRoot"/> (used to derive the rid and
    /// per-connection AEAD key).
    /// </summary>
    public readonly record struct ActiveRelaySession(string Id, byte[] RelayRoot);

    /// <summary>
    /// Enumerate live sessions that can be relayed: every non-expired session
    /// that carries a <see cref="PanelPhoneSessionToken.RelayKey"/> (sessions
    /// paired before the relay feature shipped have none and are skipped - they
    /// must re-pair). Returns each session's id plus the decoded relay root.
    /// The plaintext token is never involved; the relay never sees the root.
    /// </summary>
    public IReadOnlyList<ActiveRelaySession> GetActiveRelaySessions()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sessions = GetNormalizedSessionSnapshot(now);
        var result = new List<ActiveRelaySession>(sessions.Count);
        foreach (var session in sessions)
        {
            if (string.IsNullOrEmpty(session.Id) || string.IsNullOrEmpty(session.RelayKey))
                continue;
            byte[] relayRoot;
            try { relayRoot = Convert.FromBase64String(session.RelayKey); }
            catch (FormatException) { continue; }
            if (relayRoot.Length != Nexus.Service.Relay.RelayCrypto.RelayRootLength)
                continue;
            result.Add(new ActiveRelaySession(session.Id, relayRoot));
        }
        return result;
    }

    public async Task<bool> RevokeSessionAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        var removed = false;
        _store.Update(s =>
        {
            var sessions = s.Auth?.PanelPhoneSessions;
            if (sessions is null)
                return;
            removed = sessions.RemoveAll(session =>
                string.Equals(session.Id, id, StringComparison.Ordinal)) > 0;
        });
        // The session is already gone from the store; kicking the live client is
        // best-effort cleanup. Never let a close failure (e.g. a relay-bridged
        // client whose transport already faulted) turn a successful revoke into
        // an HTTP 500 - the device list would show it removed yet the request
        // would report failure.
        if (removed)
        {
            try { await _hub.KickPhoneSessionsAsync(new[] { id }).ConfigureAwait(false); }
            catch { /* removal succeeded; kick is best-effort */ }
        }
        return removed;
    }

    public bool RenameSession(string id, string name)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            return false;

        var nextName = name.Trim();
        if (nextName.Length > 40)
            nextName = nextName[..40];

        var updated = false;
        _store.Update(s =>
        {
            var sessions = s.Auth?.PanelPhoneSessions;
            if (sessions is null)
                return;

            foreach (var session in sessions)
            {
                if (!string.Equals(session.Id, id, StringComparison.Ordinal))
                    continue;

                session.Name = nextName;
                updated = true;
                break;
            }
        });
        return updated;
    }

    /// <summary>Stores (or with null clears) the Sentry push target on one phone session. False when the session no longer exists.</summary>
    public bool SetPushTarget(string sessionId, PanelPhonePushTarget? target)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        var found = false;
        _store.Update(s =>
        {
            var session = s.Auth?.PanelPhoneSessions?.FirstOrDefault(t =>
                string.Equals(t.Id, sessionId, StringComparison.Ordinal));
            if (session is null)
                return;
            session.PushTarget = target;
            found = true;
        });
        return found;
    }

    /// <summary>Every registered push target, one per distinct token, in session order.</summary>
    public IReadOnlyList<PanelPhonePushTarget> GetPushTargets()
    {
        var sessions = SnapshotSessionList();
        if (sessions is null)
            return Array.Empty<PanelPhonePushTarget>();

        return sessions
            .Select(session => session.PushTarget)
            .Where(target => target is not null && !string.IsNullOrEmpty(target.Token))
            .GroupBy(target => target!.Token, StringComparer.Ordinal)
            .Select(group => group.First()!)
            .ToList();
    }

    /// <summary>Drops every push target holding one of <paramref name="tokens"/>; the cloud reported them dead.</summary>
    public void RemovePushTargets(IReadOnlyCollection<string> tokens)
    {
        if (tokens.Count == 0)
            return;

        _store.Update(s =>
        {
            var sessions = s.Auth?.PanelPhoneSessions;
            if (sessions is null)
                return;
            foreach (var session in sessions)
            {
                if (session.PushTarget is not null && tokens.Contains(session.PushTarget.Token))
                    session.PushTarget = null;
            }
        });
    }

    public async Task<int> RevokeAllSessionsAsync()
    {
        var removed = 0;
        _store.Update(s =>
        {
            var sessions = s.Auth?.PanelPhoneSessions;
            if (sessions is null)
                return;

            removed = sessions.Count;
            sessions.Clear();
        });
        if (removed > 0)
        {
            try { await _hub.KickAllPhoneAsync().ConfigureAwait(false); }
            catch { /* removal succeeded; kick is best-effort */ }
        }
        return removed;
    }

    /// <summary>
    /// Returns true if Pair Remote requests are accepted. When false, the
    /// auth middleware rejects any phone-session-authenticated request with
    /// 403 RemoteDisabled and the claim endpoint refuses new pairings.
    /// </summary>
    public bool GetRemoteControlEnabled()
    {
        var auth = _store.Load().Auth;
        return auth?.RemoteControlEnabled ?? true;
    }

    /// <summary>
    /// Whether Nexus is reachable from the local subnet on Windows networks
    /// marked as Public. Defaults to <c>true</c> so existing installs upgrade
    /// with it enabled.
    /// </summary>
    public bool GetPublicNetworkAllowed()
    {
        var auth = _store.Load().Auth;
        return auth?.AllowPublicNetworkLocalSubnet ?? true;
    }

    /// <summary>
    /// Test seam for applying the Windows Firewall rule change when
    /// <see cref="UpdatePublicNetworkAllowed"/> is invoked.
    /// </summary>
    internal Func<bool, bool>? ApplyPublicNetworkFirewall { get; set; }

    private readonly object _publicNetworkLock = new();

    /// <summary>
    /// Persists the Public-network setting and immediately updates the Windows
    /// Firewall rules without a reinstall. Serialized so concurrent toggles
    /// cannot interleave firewall mutations and settings persistence. Fails
    /// closed on unsupported platforms (macOS/Linux) without mutating settings.
    /// </summary>
    public PublicNetworkStateResponse UpdatePublicNetworkAllowed(bool enabled)
    {
        lock (_publicNetworkLock)
        {
            var supported = OperatingSystem.IsWindows();
            var previous = GetPublicNetworkAllowed();

            if (!supported && ApplyPublicNetworkFirewall is null)
            {
                return new PublicNetworkStateResponse
                {
                    Enabled = previous,
                    Supported = false,
                    Applied = false,
                    Error = "unsupported",
                };
            }

            var applied = true;
            if (ApplyPublicNetworkFirewall is not null)
            {
                applied = ApplyPublicNetworkFirewall(enabled);
            }
#if WINDOWS
            else if (supported)
            {
                applied = Nexus.Service.Lifecycle.WindowsServiceInstaller.ApplyPublicNetworkSetting(
                    enabled,
                    Environment.ProcessPath,
                    msg => Nexus.Service.Platform.ServiceLog.Warn($"[firewall] {msg}"));
            }
#endif

            if (!applied)
            {
                return new PublicNetworkStateResponse
                {
                    Enabled = previous,
                    Supported = supported,
                    Applied = false,
                    Error = "firewall-update-failed",
                };
            }

            _store.Update(s =>
            {
                s.Auth ??= new AuthSettings();
                s.Auth.AllowPublicNetworkLocalSubnet = enabled;
            });

            return new PublicNetworkStateResponse
            {
                Enabled = enabled,
                Supported = supported,
                Applied = true,
            };
        }
    }

    /// <summary>
    /// Persists the killswitch state. On a true -> false transition every
    /// active phone-session WebSocket is closed immediately so the user's
    /// "OFF means OFF" expectation holds without waiting for cookie expiry
    /// or the next HTTP request.
    /// </summary>
    public async Task SetRemoteControlEnabledAsync(bool enabled)
    {
        var changed = false;
        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            if (s.Auth.RemoteControlEnabled == enabled)
                return;
            s.Auth.RemoteControlEnabled = enabled;
            changed = true;
        });
        if (!enabled)
        {
            DisarmWifiPairing();
        }
        if (changed && !enabled)
            await _hub.KickAllPhoneAsync();
    }

    /// <summary>
    /// Returns whether the opt-in cloud-relay transport is enabled. The relay
    /// connection is only held when this AND <see cref="GetRemoteControlEnabled"/>
    /// are both true. Default false.
    /// </summary>
    public bool GetRelayEnabled()
    {
        return _store.Load().Auth?.RelayEnabled ?? false;
    }

    /// <summary>
    /// Persists the relay opt-in. The write goes through
    /// <see cref="IConfigStore.Update"/>, which fires
    /// <see cref="IConfigStore.OnChanged"/>; <c>RelayConnectionService</c>
    /// listens on that signal and opens / tears down its host sockets - no
    /// poll loop. Turning the relay off therefore closes every relayed session
    /// as a side effect of the service reconciling to the new state.
    /// </summary>
    public void SetRelayEnabled(bool enabled)
    {
        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            if (s.Auth.RelayEnabled == enabled)
                return;
            s.Auth.RelayEnabled = enabled;
        });
    }

    /// <summary>
    /// Returns the current Wi-Fi discoverability preference. Reading
    /// passes through the persisted document and collapses an expired
    /// "until <ts>" window to "never" so callers see a single source of
    /// truth without having to check the timestamp themselves. Does not
    /// mutate the persisted state.
    /// </summary>
    public (string Mode, long UntilUnixSeconds) GetPairBroadcast()
    {
        var raw = _store.Load().Auth?.PairBroadcast ?? new PairBroadcastSettings();
        if (raw.Mode == "until" && raw.UntilUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            return ("never", 0);
        return (raw.Mode, raw.UntilUnixSeconds);
    }

    /// <summary>
    /// Persists a Wi-Fi discoverability preference. <paramref name="mode"/>
    /// must be "never", "always", or "until"; for "until" the caller passes
    /// a future Unix-seconds expiry (clamped to a maximum of 24h ahead so a
    /// stale write can't pin broadcast on forever).
    /// </summary>
    public void SetPairBroadcast(string mode, long untilUnixSeconds)
    {
        // Default unknown modes to "never" rather than "always": a misbehaving
        // client sending an unrecognised string should land in the safer state,
        // not silently enable LAN discoverability.
        var normalized = mode switch
        {
            "never" => ("never", 0L),
            "always" => ("always", 0L),
            "until" => ("until", Math.Min(
                untilUnixSeconds,
                DateTimeOffset.UtcNow.AddHours(24).ToUnixTimeSeconds())),
            _ => ("never", 0L)
        };
        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.PairBroadcast ??= new PairBroadcastSettings();
            s.Auth.PairBroadcast.Mode = normalized.Item1;
            s.Auth.PairBroadcast.UntilUnixSeconds = normalized.Item2;
        });
        var (storedMode, storedUntil) = GetPairBroadcast();
        PanelTopics.BroadcastPairBroadcast(_hub, new PairBroadcastStateResponse { Mode = storedMode, UntilUnixSeconds = storedUntil });

        // A timed discovery window ("until") is explicit user intent to pair;
        // turning broadcast off ("never") disarms Wi-Fi pairing immediately.
        if (normalized.Item1 == "until" && normalized.Item2 > 0)
        {
            var remainingSec = (int)Math.Clamp(
                normalized.Item2 - DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                0,
                PairArmMaxTtlSeconds);
            if (remainingSec > 0)
                ArmWifiPairing(remainingSec);
        }
        else if (normalized.Item1 == "never")
        {
            DisarmWifiPairing();
        }
    }

    /// <summary>
    /// Opens the Wi-Fi pairing arm window so <see cref="InitiatePairWifi"/>
    /// accepts requests while the user is actively pairing on the PC.
    /// </summary>
    /// <param name="holdId">Id of the Pair remote surface asking; its window is released alone by <see cref="ReleaseWifiPairingHold"/>. Null arms the shared window (timed broadcast, clients that send no id).</param>
    public PanelPhonePairArmResponse ArmWifiPairing(int? ttlSeconds = null, string? holdId = null)
    {
        if (!GetRemoteControlEnabled())
        {
            DisarmWifiPairing();
            return new PanelPhonePairArmResponse { Armed = false, ExpiresAt = 0 };
        }
        var clamped = Math.Clamp(ttlSeconds ?? PairArmWindowSeconds, 1, PairArmMaxTtlSeconds);
        var nowMs = ClockMs();
        lock (_pairCodeLock)
        {
            var expiresAt = ExtendArmLocked(nowMs, nowMs + clamped * 1000L, holdId);
            return new PanelPhonePairArmResponse { Armed = expiresAt > nowMs, ExpiresAt = expiresAt };
        }
    }

    /// <summary>Closes every Wi-Fi pairing arm window immediately, shared and per-dialog.</summary>
    public void DisarmWifiPairing()
    {
        lock (_pairCodeLock)
        {
            _wifiPairArmedUntilMs = 0;
            _wifiPairHoldsUntilMs.Clear();
        }
    }

    /// <summary>Ends one Pair remote surface's arm window; pairing stays armed while another surface or the shared window still holds it.</summary>
    public void ReleaseWifiPairingHold(string holdId)
    {
        if (!IsValidHoldId(holdId))
            return;
        var nowMs = ClockMs();
        lock (_pairCodeLock)
        {
            _wifiPairHoldsUntilMs.Remove(holdId);
            PruneAndCap(_wifiPairReleasedHoldsUntilMs, nowMs, holdId);
            _wifiPairReleasedHoldsUntilMs[holdId] = nowMs + PairArmWindowSeconds * 1000L;
        }
    }

    internal static bool IsValidHoldId(string? holdId)
        => holdId is { Length: > 0 and <= 64 } && holdId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // Caller holds _pairCodeLock. Returns the expiry of the window that was extended.
    private long ExtendArmLocked(long nowMs, long untilMs, string? holdId)
    {
        if (!IsValidHoldId(holdId))
        {
            if (untilMs > _wifiPairArmedUntilMs)
                _wifiPairArmedUntilMs = untilMs;
            return _wifiPairArmedUntilMs;
        }
        if (_wifiPairReleasedHoldsUntilMs.TryGetValue(holdId!, out var releasedUntil) && releasedUntil > nowMs)
            return 0;
        PruneAndCap(_wifiPairHoldsUntilMs, nowMs, holdId!);
        var held = _wifiPairHoldsUntilMs.TryGetValue(holdId!, out var prior) && prior > untilMs ? prior : untilMs;
        _wifiPairHoldsUntilMs[holdId!] = held;
        return held;
    }

    // Caller holds _pairCodeLock. Drops expired entries, then the earliest-expiring one if adding holdId would pass the cap.
    private static void PruneAndCap(Dictionary<string, long> windows, long nowMs, string holdId)
    {
        foreach (var expired in windows.Where(h => h.Value <= nowMs).Select(h => h.Key).ToList())
            windows.Remove(expired);
        if (!windows.ContainsKey(holdId) && windows.Count >= MaxWifiPairHolds)
            windows.Remove(windows.MinBy(h => h.Value).Key);
    }

    // Caller holds _pairCodeLock. Broadcast "always" (the default) keeps pairing armed; the PC's SAS approval still gates every pair.
    private bool IsWifiPairingArmedLocked(long nowMs)
        => _wifiPairArmedUntilMs > nowMs || _wifiPairHoldsUntilMs.Values.Any(until => until > nowMs)
            || GetPairBroadcast().Mode == "always";

    /// <summary>True while Find on Wi-Fi advertises this PC ("always" or an unexpired "until"), the state the settings control shows.</summary>
    public bool IsWifiDiscoveryOn() => GetPairBroadcast().Mode != "never";

    /// <summary>True while Wi-Fi pairing is actively armed on the PC.</summary>
    public bool IsWifiPairingArmed()
    {
        var nowMs = ClockMs();
        lock (_pairCodeLock)
        {
            return IsWifiPairingArmedLocked(nowMs);
        }
    }

    /// <summary>
    /// Checks whether a paired phone session is permitted to invoke a
    /// high-impact capability (power or screen capture). Legacy sessions with
    /// null fields keep them allowed so upgrades require no re-pairing.
    /// </summary>
    public bool HasSessionPermission(string? sessionId, Nexus.Service.Auth.PhoneSessionPermission permission)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;
        var session = SnapshotSessionList()?.FirstOrDefault(t => string.Equals(t.Id, sessionId, StringComparison.Ordinal));
        if (session is null)
            return false;
        return permission switch
        {
            Nexus.Service.Auth.PhoneSessionPermission.Power => session.AllowPower ?? true,
            Nexus.Service.Auth.PhoneSessionPermission.ScreenCapture => session.AllowScreenCapture ?? true,
            _ => false,
        };
    }

    /// <summary>
    /// Updates per-device permissions for a paired phone session. Desktop-only.
    /// Returns false when the session id is not found.
    /// </summary>
    public bool SetSessionPermissions(string id, bool? allowPower, bool? allowScreenCapture)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;
        var updated = false;
        _store.Update(s =>
        {
            var sessions = s.Auth?.PanelPhoneSessions;
            if (sessions is null)
                return;
            var match = sessions.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
            if (match is null)
                return;
            if (allowPower.HasValue)
                match.AllowPower = allowPower.Value;
            if (allowScreenCapture.HasValue)
                match.AllowScreenCapture = allowScreenCapture.Value;
            updated = true;
        });
        return updated;
    }

    public bool ValidateSessionToken(string? token)
        => TryValidateSessionToken(token, context: null, out _);

    public bool ValidateSessionToken(string? token, HttpContext? context)
        => TryValidateSessionToken(token, context, out _);

    /// <summary>
    /// Same as <see cref="ValidateSessionToken(string?, HttpContext?)"/> but
    /// returns the matched session id on success. The auth middleware uses
    /// this to stash the id on <see cref="HttpContext.Items"/> so the WS
    /// upgrade can tag the connection for the Pair Remote killswitch.
    /// </summary>
    public bool TryValidateSessionToken(string? token, HttpContext? context, out string sessionId)
    {
        sessionId = "";
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var hash = HashToken(token);
        var provided = Encoding.UTF8.GetBytes(hash);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sessions = SnapshotSessionList();
        if (sessions is null)
            return false;

        foreach (var session in sessions)
        {
            if (string.IsNullOrEmpty(session.Hash))
                continue;
            var expected = Encoding.UTF8.GetBytes(session.Hash);
            if (provided.Length == expected.Length &&
                CryptographicOperations.FixedTimeEquals(provided, expected))
            {
                var lastSeen = session.LastSeenAt > 0 ? session.LastSeenAt : session.CreatedAt;
                var idleLimit = session.ClaimedOverHttps ? SessionIdleMs : HttpSessionIdleMs;
                if (lastSeen <= 0 || now - lastSeen > idleLimit)
                {
                    PruneExpiredSessions(now);
                    return false;
                }

                // Sessions claimed over SPKI-pinned HTTPS must never be accepted
                // over cleartext LAN (:9400), preventing downgrade/sniffing of
                // native phone tokens. Wired USB ADB tunnels and loopback are
                // local-only and remain permitted.
                if (session.ClaimedOverHttps
                    && context is not null
                    && !context.Request.IsHttps
                    && !Nexus.Service.Auth.AuthRequestPolicy.IsLoopbackRemote(context)
                    && !PhoneTunnelPorts.IsTunnelRequest(context))
                {
                    return false;
                }

                // HTTP-claimed sessions get a hard IP+UA bind on every
                // request: a leaked cookie can't ride from a different
                // device. HTTPS-claimed sessions skip the check because
                // SPKI pinning already covers the threat and bind drift
                // (DHCP renewal, Wi-Fi roam, iOS UA bump) would 401 the
                // native app for no security gain.
                if (!session.ClaimedOverHttps && context is not null)
                {
                    var requestUserAgent = context.Request.Headers["User-Agent"].ToString();
                    var requestRemote = context.Connection.RemoteIpAddress?.ToString() ?? "";
                    var requestFingerprint = BuildDeviceFingerprint(requestUserAgent, requestRemote);
                    var sessionFingerprint = GetSessionFingerprint(session);
                    if (string.IsNullOrEmpty(requestFingerprint) ||
                        string.IsNullOrEmpty(sessionFingerprint) ||
                        !string.Equals(requestFingerprint, sessionFingerprint, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                if (now - lastSeen >= LastSeenRefreshMs)
                    TouchSession(hash, now);
                sessionId = session.Id ?? "";
                return true;
            }
        }

        return false;
    }

    /// <summary>Drop every lapsed pair token. Returns how many were removed so
    /// the caller can fire <see cref="OutstandingPairTokensChanged"/> after
    /// releasing <see cref="_lock"/> when the outstanding set actually shrank.</summary>
    private int PruneExpiredPairsLocked()
    {
        var now = DateTime.UtcNow;
        var expired = _pairTokens.Where(kvp => kvp.Value <= now).Select(kvp => kvp.Key).ToList();
        foreach (var token in expired)
            _pairTokens.Remove(token);
        _heldRelayTokens.RemoveWhere(t => !_pairTokens.ContainsKey(t));
        foreach (var stale in _seenRelaySalts.Keys.Where(t => !_pairTokens.ContainsKey(t)).ToList())
            _seenRelaySalts.Remove(stale);
        return expired.Count;
    }

    private void TouchSession(string hash, long now)
    {
        _store.Update(s =>
        {
            var sessions = s.Auth?.PanelPhoneSessions;
            if (sessions is null)
                return;
            foreach (var session in sessions)
            {
                if (session.Hash != hash)
                    continue;
                session.LastSeenAt = now;
                break;
            }
        });
    }

    private void PruneExpiredSessions(long now)
    {
        _store.Update(s =>
        {
            var sessions = s.Auth?.PanelPhoneSessions;
            if (sessions is null)
                return;
            sessions.RemoveAll(session =>
            {
                var lastSeen = GetSessionActivity(session);
                return lastSeen <= 0 || now - lastSeen > SessionIdleMs;
            });
        });
    }

    /// <summary>Copy of the live session list taken under the store lock, so callers can enumerate while Update mutates it. Only the list is copied: the elements are the live session objects. Null when the store has no auth section.</summary>
    private List<PanelPhoneSessionToken>? SnapshotSessionList()
    {
        List<PanelPhoneSessionToken>? copy = null;
        _store.Read(s => copy = s.Auth?.PanelPhoneSessions?.ToList());
        return copy;
    }

    private List<PanelPhoneSessionToken> GetNormalizedSessionSnapshot(long now)
    {
        // The live list is mutated under the store lock by Update; enumerate it under the
        // same lock via Read so a concurrent pair or revoke cannot invalidate the enumerator.
        List<PanelPhoneSessionToken>? clean = null;
        _store.Read(s =>
        {
            var sessions = s.Auth?.PanelPhoneSessions;
            if (sessions is null)
                clean = new List<PanelPhoneSessionToken>();
            else if (!NeedsSessionNormalization(sessions, now))
                clean = sessions.Select(CloneSession).ToList();
        });

        if (clean is not null)
            return clean;

        var snapshot = new List<PanelPhoneSessionToken>();
        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.PanelPhoneSessions ??= new List<PanelPhoneSessionToken>();
            NormalizeSessionList(s.Auth.PanelPhoneSessions, now);
            snapshot = s.Auth.PanelPhoneSessions.Select(CloneSession).ToList();
        });

        return snapshot;
    }

    private static bool ShouldPruneSession(PanelPhoneSessionToken session, long now)
    {
        var lastSeen = GetSessionActivity(session);
        return lastSeen <= 0 || now - lastSeen > SessionIdleMs;
    }

    private static bool NeedsSessionNormalization(List<PanelPhoneSessionToken> sessions, long now)
    {
        if (sessions.Count > MaxSessions)
            return true;

        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            var fingerprint = GetSessionFingerprint(session);
            if (ShouldPruneSession(session, now) ||
                string.IsNullOrWhiteSpace(session.Id) ||
                session.CreatedAt <= 0 ||
                session.LastSeenAt <= 0 ||
                string.IsNullOrWhiteSpace(session.Name) ||
                (string.IsNullOrWhiteSpace(session.DeviceFingerprint) && !string.IsNullOrEmpty(fingerprint)))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(fingerprint) && !fingerprints.Add(fingerprint))
                return true;
        }

        return false;
    }

    private static void NormalizeSessionList(List<PanelPhoneSessionToken> sessions, long now)
    {
        sessions.RemoveAll(session => ShouldPruneSession(session, now));
        foreach (var session in sessions)
        {
            if (string.IsNullOrWhiteSpace(session.Id))
                session.Id = CreateToken(9);
            if (session.CreatedAt <= 0)
                session.CreatedAt = GetSessionActivity(session);
            if (session.CreatedAt <= 0)
                session.CreatedAt = now;
            if (session.LastSeenAt <= 0)
                session.LastSeenAt = session.CreatedAt;
            if (string.IsNullOrWhiteSpace(session.Name))
                session.Name = DescribeDevice(session.UserAgent);
            if (string.IsNullOrWhiteSpace(session.DeviceType))
                session.DeviceType = DescribeDevice(session.UserAgent);
            if (string.IsNullOrWhiteSpace(session.DeviceFingerprint))
                session.DeviceFingerprint = BuildDeviceFingerprint(session.UserAgent, session.RemoteAddress);
        }

        sessions.Sort((a, b) => GetSessionActivity(b).CompareTo(GetSessionActivity(a)));

        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < sessions.Count;)
        {
            var fingerprint = GetSessionFingerprint(sessions[i]);
            if (!string.IsNullOrEmpty(fingerprint) && !fingerprints.Add(fingerprint))
            {
                sessions.RemoveAt(i);
                continue;
            }
            i++;
        }

        if (sessions.Count > MaxSessions)
            sessions.RemoveRange(MaxSessions, sessions.Count - MaxSessions);
    }

    private static long GetSessionActivity(PanelPhoneSessionToken session)
    {
        return session.LastSeenAt > 0 ? session.LastSeenAt : session.CreatedAt;
    }

    private static string GetSessionFingerprint(PanelPhoneSessionToken session)
    {
        return string.IsNullOrWhiteSpace(session.DeviceFingerprint)
            ? BuildDeviceFingerprint(session.UserAgent, session.RemoteAddress)
            : session.DeviceFingerprint;
    }

    private static PanelPhoneSessionToken CloneSession(PanelPhoneSessionToken session)
    {
        return new PanelPhoneSessionToken
        {
            Id = session.Id,
            Hash = session.Hash,
            RelayKey = session.RelayKey,
            Name = session.Name,
            DeviceType = session.DeviceType,
            UserAgent = session.UserAgent,
            RemoteAddress = session.RemoteAddress,
            DeviceFingerprint = session.DeviceFingerprint,
            DeviceId = session.DeviceId,
            CreatedAt = session.CreatedAt,
            LastSeenAt = session.LastSeenAt,
            ClaimedOverHttps = session.ClaimedOverHttps,
            AllowPower = session.AllowPower,
            AllowScreenCapture = session.AllowScreenCapture,
            PushTarget = session.PushTarget,
            ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(session.ExtensionData),
        };
    }

    internal static string DescribeDevice(string userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
            return "Phone remote";

        if (userAgent.Contains("iPad", StringComparison.OrdinalIgnoreCase))
            return "iPad";
        if (userAgent.Contains("iPhone", StringComparison.OrdinalIgnoreCase))
            return "iPhone";
        if (userAgent.Contains("Nexus/", StringComparison.OrdinalIgnoreCase) &&
            userAgent.Contains("CFNetwork", StringComparison.OrdinalIgnoreCase) &&
            userAgent.Contains("Darwin", StringComparison.OrdinalIgnoreCase))
        {
            return "iPhone";
        }
        if (userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase))
        {
            return userAgent.Contains("Mobile", StringComparison.OrdinalIgnoreCase)
                ? "Android phone"
                : "Android tablet";
        }
        if (userAgent.Contains("Macintosh", StringComparison.OrdinalIgnoreCase))
            return "Mac";
        if (userAgent.Contains("Windows", StringComparison.OrdinalIgnoreCase))
            return "Windows PC";

        return "Phone remote";
    }

    private static string BuildDeviceFingerprint(string? userAgent, string? remoteAddress)
    {
        var normalizedUserAgent = NormalizeFingerprintPart(userAgent);
        var normalizedRemoteAddress = NormalizeRemoteAddress(remoteAddress);
        if (string.IsNullOrEmpty(normalizedUserAgent) && string.IsNullOrEmpty(normalizedRemoteAddress))
            return "";

        return HashValue($"panel-phone-v1|{normalizedRemoteAddress}|{normalizedUserAgent}");
    }

    private static string NormalizeRemoteAddress(string? remoteAddress)
    {
        var value = (remoteAddress ?? "").Trim();
        if (value.Length == 0)
            return "";

        if (IPAddress.TryParse(value, out var address))
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            return address.ToString();
        }

        return NormalizeFingerprintPart(value);
    }

    private static string NormalizeFingerprintPart(string? value)
    {
        return string.Join(
            " ",
            (value ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Validate + normalize a client-provided device id for dedup. Trims
    /// surrounding whitespace; treats empty / whitespace-only as "no dedup id"
    /// (returns ""), and rejects (also returns "") absurdly long values rather
    /// than truncating - a truncated id could collide with a different device's
    /// id. Kept case-sensitive: the contract is an opaque persisted UUID, and
    /// the dedup compare is Ordinal.
    /// </summary>
    private static string NormalizeDeviceId(string? value)
    {
        var trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxDeviceIdLength)
            return "";
        return trimmed;
    }

    private static string NormalizeMachineName(string? value)
    {
        var normalized = string.Join(
            " ",
            (value ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length == 0)
            return "Nexus PC";
        return normalized.Length <= 64 ? normalized : normalized[..64];
    }

    private static string GetDefaultMachineName()
    {
        if (OperatingSystem.IsMacOS())
        {
            var computerName = ReadFirstOutputLine("/usr/sbin/scutil", "--get", "ComputerName");
            if (!string.IsNullOrWhiteSpace(computerName))
                return computerName;
        }

        if (!string.IsNullOrWhiteSpace(Environment.MachineName))
            return Environment.MachineName;

        try
        {
            var hostName = Dns.GetHostName();
            if (!string.IsNullOrWhiteSpace(hostName))
                return hostName;
        }
        catch
        {
            // Fall through to the product fallback below.
        }

        return "Nexus PC";
    }

    private static string? ReadFirstOutputLine(string fileName, params string[] arguments)
    {
        try
        {
            using var process = new Process();
            process.StartInfo.FileName = fileName;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            foreach (var argument in arguments)
                process.StartInfo.ArgumentList.Add(argument);

            if (!process.Start())
                return null;

            if (!process.WaitForExit(750))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort cleanup for a one-time platform name probe.
                }
                return null;
            }

            return process.ExitCode == 0
                ? process.StandardOutput.ReadLine()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string CreateToken(int byteCount)
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteCount))
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');
    }

    private static string HashToken(string token)
    {
        return HashValue(token);
    }

    /// <summary>
    /// Derive the per-session relay root from the transient plaintext token and
    /// encode it as standard (padded) base64 for storage in
    /// <see cref="PanelPhoneSessionToken.RelayKey"/>. Called only at claim time,
    /// while the plaintext token is still in hand; afterward the token is gone
    /// (hash-only) and this value is the sole way the relay client recovers the
    /// E2E key for the session.
    /// </summary>
    private static string ComputeRelayKey(string sessionToken)
    {
        var relayRoot = Nexus.Service.Relay.RelayCrypto.DeriveRelayRoot(sessionToken);
        return Convert.ToBase64String(relayRoot);
    }

    private static string HashValue(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToBase64String(hash)
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');
    }

    // -- Manual pair-code (BT-SSP-style Numeric Comparison) --------------

    /// <summary>
    /// Dashboard-side: mint a fresh 6-digit code, supersede any prior
    /// in-flight code (publishes a "cancelled" frame so an open dashboard
    /// shows the old code as expired). Returns a "remote-disabled" sentinel
    /// when the killswitch is off, so a code that would be rejected on
    /// submit is never minted.
    /// </summary>
    public PanelPhonePairCodeStartResponse StartPairCode(string? holdId = null)
    {
        if (!GetRemoteControlEnabled())
            return new PanelPhonePairCodeStartResponse { Code = "", TtlSeconds = 0 };
        var now = ClockMs();
        var expires = now + PairCodeTtlSeconds * 1000L;
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var nonce = RandomNumberGenerator.GetBytes(16);

        string? supersededRequestId = null;
        string? supersededRelayToken = null;
        lock (_pairCodeLock)
        {
            if (_pairCode is { RequestId: { Length: > 0 } prior })
            {
                supersededRequestId = prior;
                supersededRelayToken = _pairCode.RelayPairToken;
            }

            _pairCode = new PairCodeState
            {
                Code = code,
                Nonce = nonce,
                ExpiresAt = expires,
            };
            ExtendArmLocked(now, now + PairArmWindowSeconds * 1000L, holdId);
        }

        DropRelayPairToken(supersededRelayToken);
        if (supersededRequestId is not null)
        {
            PublishPairCodeFrame(new PanelPhonePairCodeRequestFrame
            {
                Kind = "cancelled",
                RequestId = supersededRequestId,
                Reason = "host-started-new-code",
            });
        }

        var lanHost = LocalNetwork.GetLocalIp();
        var lanPort = HttpsPort > 0 ? HttpsPort : ServicePort;
        return new PanelPhonePairCodeStartResponse
        {
            Host = lanHost,
            Port = lanPort,
            Code = code,
            TtlSeconds = PairCodeTtlSeconds,
            ExpiresAt = expires,
        };
    }

    /// <summary>
    /// Phone-side: submit the typed code. On match the server stashes a
    /// pending request keyed by a one-shot id and broadcasts the SAS to
    /// the dashboard so the user can compare. Rate-limited per remote IP
    /// (5 attempts / 5 min lockout). Single-use: while a request is in
    /// flight (RequestId already set), subsequent submits from a different
    /// remote are rejected so an attacker who guesses the code mid-flow
    /// can't steal the handshake.
    /// REQUIRES HTTPS: the SAS binds to the captured SPKI; over plain
    /// HTTP that binding is meaningless. Reject HTTP early.
    /// </summary>
    public PanelPhonePairCodeSubmitResponse SubmitPairCode(string code, HttpContext context)
    {
        if (!GetRemoteControlEnabled())
            return new PanelPhonePairCodeSubmitResponse { Error = "remote-disabled" };

        if (!context.Request.IsHttps)
            return new PanelPhonePairCodeSubmitResponse { Error = "https-required" };

        var remoteAddress = NormalizeRemoteAddress(RemoteKey(context));
        var nowMs = ClockMs();

        lock (_pairCodeLock)
        {
            PruneAttemptsLocked(nowMs);

            if (TryGetLockoutLocked(remoteAddress, nowMs) is { } lockoutSecondsRemaining)
            {
                return new PanelPhonePairCodeSubmitResponse
                {
                    Error = "rate-limited",
                    RetryAfterSeconds = lockoutSecondsRemaining,
                };
            }

            if (_pairCode is not { } state || state.ExpiresAt <= nowMs)
            {
                if (_pairCode is { RequestId: { Length: > 0 } prior })
                {
                    PublishPairCodeFrame(new PanelPhonePairCodeRequestFrame
                    {
                        Kind = "cancelled",
                        RequestId = prior,
                        Reason = "expired",
                    });
                }
                _pairCode = null;
                return new PanelPhonePairCodeSubmitResponse { Error = "no-active-code" };
            }

            // Single-use lock: a successful submit set RequestId; further
            // submits from any IP (including a second guesser) must fail
            // until /start mints a fresh code. Without this, a race
            // window between first-submit and dual-confirm lets a second
            // submitter overwrite RequestId/Sas/PhoneRemoteAddress and
            // hijack the in-flight handshake.
            if (!string.IsNullOrEmpty(state.RequestId))
            {
                RegisterFailedAttemptLocked(remoteAddress, nowMs);
                return new PanelPhonePairCodeSubmitResponse { Error = "code-in-use" };
            }

            if (string.IsNullOrEmpty(code) || code.Length != 6)
            {
                RegisterFailedAttemptLocked(remoteAddress, nowMs);
                return new PanelPhonePairCodeSubmitResponse { Error = "invalid-code" };
            }

            var providedBytes = Encoding.UTF8.GetBytes(code);
            var expectedBytes = Encoding.UTF8.GetBytes(state.Code);
            if (providedBytes.Length != expectedBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
            {
                RegisterFailedAttemptLocked(remoteAddress, nowMs);
                return new PanelPhonePairCodeSubmitResponse { Error = "invalid-code" };
            }

            // Code matched. Clear lockout counter for this IP so a single
            // typo on the next manual pair from the same device doesn't
            // accumulate against a prior session's attempts.
            _pairCodeAttempts.Remove(remoteAddress);

            var requestId = CreateToken(16);
            var sas = ComputeSas(state.Code, state.Nonce, SpkiFingerprint);
            var userAgent = context.Request.Headers["User-Agent"].ToString();
            var deviceLabel = DescribeDevice(userAgent);

            state.RequestId = requestId;
            state.Sas = sas;
            state.PhoneRemoteAddress = remoteAddress;
            state.PhoneUserAgent = userAgent;
            state.ClaimedOverHttps = context.Request.IsHttps;
            state.HostApproved = false;
            state.PhoneApproved = false;
            state.Source = "code";

            PublishPairCodeFrame(new PanelPhonePairCodeRequestFrame
            {
                Kind = "request",
                RequestId = requestId,
                Sas = sas,
                DeviceLabel = deviceLabel,
                RemoteAddress = remoteAddress,
                UserAgent = userAgent,
                ExpiresAt = state.ExpiresAt,
                Source = "code",
                WifiDiscoveryOn = IsWifiDiscoveryOn(),
            });

            return new PanelPhonePairCodeSubmitResponse
            {
                Accepted = true,
                RequestId = requestId,
                Sas = sas,
                SpkiFingerprint = SpkiFingerprint,
                MachineName = NormalizeMachineName(MachineName),
                ExpiresAt = state.ExpiresAt,
            };
        }
    }

    /// <summary>
    /// Phone-side: Wi-Fi-discovered pair handshake. Same SAS-comparison
    /// model as <see cref="SubmitPairCode"/> but with no out-of-band code
    /// - the phone found us via Bonjour, the user taps the discovered
    /// device, and the OOB authentication is the user's physical Allow
    /// click on the desktop (matching Bluetooth-style numeric comparison).
    ///
    /// Rate-limited per remote IP (same lockout as the code flow) so a
    /// malicious LAN host can't pop the pair modal in a tight loop. If a
    /// pair request is already in flight, returns "in-use"; user must
    /// resolve the existing one first.
    /// REQUIRES HTTPS for the same reason as SubmitPairCode: the SAS
    /// binds to the captured SPKI; over plain HTTP that binding is
    /// meaningless.
    /// </summary>
    public PanelPhonePairCodeSubmitResponse InitiatePairWifi(string deviceName, HttpContext context)
    {
        if (!GetRemoteControlEnabled())
            return new PanelPhonePairCodeSubmitResponse { Error = "remote-disabled" };

        if (!context.Request.IsHttps)
            return new PanelPhonePairCodeSubmitResponse { Error = "https-required" };

        var remoteAddress = NormalizeRemoteAddress(RemoteKey(context));
        var nowMs = ClockMs();
        var expires = nowMs + PairCodeTtlSeconds * 1000L;

        lock (_pairCodeLock)
        {
            PruneAttemptsLocked(nowMs);

            if (TryGetLockoutLocked(remoteAddress, nowMs) is { } lockoutSecondsRemaining)
            {
                return new PanelPhonePairCodeSubmitResponse
                {
                    Error = "rate-limited",
                    RetryAfterSeconds = lockoutSecondsRemaining,
                };
            }

            if (TryGetUnarmedWifiThrottleLocked(remoteAddress, nowMs) is { } floodRetrySeconds)
            {
                return new PanelPhonePairCodeSubmitResponse
                {
                    Error = "rate-limited",
                    RetryAfterSeconds = floodRetrySeconds,
                };
            }

            // Pairing must be armed on the PC (Pair remote open, or discovery
            // set to "always" or a timed window). Wired Android phones over USB ADB
            // (PhoneTunnelPorts.IsTunnelRequest) are exempt because physical USB
            // attachment + ADB RSA authorization + on-PC SAS Allow/Deny already
            // prove user presence, and IsTunnelRequest is unforgeable from LAN.
            // Unarmed requests carry no secret or code to guess, so they count
            // only toward the separate flood guard and never trip the 5-attempt
            // failed-code lockout.
            var overTunnel = PhoneTunnelPorts.IsTunnelRequest(context);
            if (!overTunnel && !IsWifiPairingArmedLocked(nowMs))
            {
                RecordUnarmedWifiProbeLocked(remoteAddress, nowMs);
                return new PanelPhonePairCodeSubmitResponse
                {
                    Error = "pairing-not-armed",
                };
            }

            // Single-flight: if a code-mode or wifi-mode request is in
            // flight, refuse the new initiate. Resolves the same race
            // SubmitPairCode guards against (in-flight handshake hijack).
            // Also count this as a failed attempt so a LAN scanner can't
            // spam /pair-wifi/initiate to probe whether a pair handshake
            // is in progress without hitting the rate-limit threshold.
            if (_pairCode is { ExpiresAt: var ttl } && ttl > nowMs && !string.IsNullOrEmpty(_pairCode.RequestId))
            {
                RegisterFailedAttemptLocked(remoteAddress, nowMs);
                return new PanelPhonePairCodeSubmitResponse { Error = "code-in-use" };
            }

            // Clear any leftover expired state.
            if (_pairCode is { ExpiresAt: var oldTtl } && oldTtl <= nowMs)
            {
                _pairCode = null;
            }

            // Armed Wi-Fi initiation succeeded; drop any earlier unarmed probe count.
            _unarmedWifiProbes.Remove(remoteAddress);

            // Mint a fresh SAS bound to the captured SPKI. The "code" in
            // PairCodeState is empty for wifi-initiated requests; ComputeSas
            // still derives a stable 6-digit SAS from (code || nonce || spki),
            // which the dashboard renders for the user to compare against
            // the value displayed on the phone.
            var nonce = RandomNumberGenerator.GetBytes(16);
            var requestId = CreateToken(16);
            var sas = ComputeSas(string.Empty, nonce, SpkiFingerprint);
            var userAgent = context.Request.Headers["User-Agent"].ToString();
            var sanitizedName = SanitizeControlChars(deviceName);
            var deviceLabel = string.IsNullOrWhiteSpace(sanitizedName) ? DescribeDevice(userAgent) : sanitizedName;
            if (deviceLabel.Length > 64) deviceLabel = deviceLabel[..64];

            _pairCode = new PairCodeState
            {
                Code = string.Empty,
                Nonce = nonce,
                ExpiresAt = expires,
                RequestId = requestId,
                Sas = sas,
                PhoneRemoteAddress = remoteAddress,
                PhoneUserAgent = userAgent,
                ClaimedOverHttps = context.Request.IsHttps,
                Source = overTunnel ? "usb" : "wifi",
            };

            PublishPairCodeFrame(new PanelPhonePairCodeRequestFrame
            {
                Kind = "request",
                RequestId = requestId,
                Sas = sas,
                DeviceLabel = deviceLabel,
                RemoteAddress = remoteAddress,
                UserAgent = userAgent,
                ExpiresAt = expires,
                Source = _pairCode.Source,
                WifiDiscoveryOn = IsWifiDiscoveryOn(),
            });

            return new PanelPhonePairCodeSubmitResponse
            {
                Accepted = true,
                RequestId = requestId,
                Sas = sas,
                SpkiFingerprint = SpkiFingerprint,
                MachineName = NormalizeMachineName(MachineName),
                ExpiresAt = expires,
            };
        }
    }

    /// <summary>
    /// Phone-side poll. The phone calls this repeatedly while the user is
    /// waiting for the host to click Allow on the dashboard. When the host
    /// has approved, the response carries the freshly-minted session token
    /// and the canonical SPKI fingerprint (so the phone can verify what it
    /// captured during the TLS handshake matches what the server says it
    /// presented). Pass <paramref name="approved"/> false to cancel a
    /// waiting request (the user closed the sheet).
    /// Requires HTTPS - the session token issued here is treated as
    /// ClaimedOverHttps so the long 30-day idle applies, and that's only
    /// safe if the channel was actually pinned.
    /// </summary>
    public PanelPhonePairCodeConfirmResponse ConfirmPairCode(string requestId, bool approved, HttpContext context)
        => ConfirmCore(
            requestId,
            approved,
            context.Request.IsHttps,
            NormalizeRemoteAddress(RemoteKey(context)),
            relayPairToken: null);

    /// <summary>
    /// Relay-side poll for a parked claim. Same state machine as
    /// <see cref="ConfirmPairCode"/>, authenticated by the claim's own pair
    /// token (the sealed rid_pair channel already proved possession) instead of
    /// a remote address, which a relayed request does not have.
    /// </summary>
    public PanelPhonePairCodeConfirmResponse ConfirmRelayClaim(string pairToken, string requestId, bool approved)
        => ConfirmCore(requestId, approved, isHttps: true, confirmRemote: "", relayPairToken: pairToken);

    internal PanelPhonePairCodeConfirmResponse ConfirmCore(
        string requestId, bool approved, bool isHttps, string confirmRemote, string? relayPairToken)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        PairCodeState? sessionToIssue = null;
        string? tokenToDrop = null;

        // Outcome decided inside the lock; any disk-I/O (token issuance via
        // _store.Update) happens after we drop the lock to match the
        // discipline of the QR-side Claim() flow.
        PanelPhonePairCodeConfirmResponse result;
        try
        {
            lock (_pairCodeLock)
            {
                // Plain HTTP may only confirm a request whose claim itself arrived
                // over plain HTTP; a pinned-HTTPS or relayed request needs its own channel.
                if (!isHttps
                    && relayPairToken is null
                    && !(_pairCode is { ClaimedOverHttps: false } httpState
                         && string.Equals(httpState.RequestId, requestId, StringComparison.Ordinal)))
                {
                    return new PanelPhonePairCodeConfirmResponse { Status = "https-required" };
                }

                if (_pairCode is not { } state || !string.Equals(state.RequestId, requestId, StringComparison.Ordinal))
                    return new PanelPhonePairCodeConfirmResponse { Status = "unknown" };

                if (relayPairToken is not null)
                {
                    // A relay poll may only touch the request parked on its own token.
                    if (state.RelayPairToken.Length == 0
                        || !string.Equals(state.RelayPairToken, relayPairToken, StringComparison.Ordinal))
                    {
                        return new PanelPhonePairCodeConfirmResponse { Status = "unknown" };
                    }
                }
                else
                {
                    // Only the device that submitted the code may confirm or cancel it.
                    // The request id also rides the dashboard's WebSocket frame, so on
                    // its own it does not prove the caller is that phone.
                    // A relayed request has no remote address; an empty address fails
                    // closed instead of matching another tunneled session's empty address.
                    if (state.RelayPairToken.Length > 0
                        || confirmRemote.Length == 0
                        || !string.Equals(state.PhoneRemoteAddress, confirmRemote, StringComparison.Ordinal))
                    {
                        return new PanelPhonePairCodeConfirmResponse { Status = "unknown" };
                    }
                }

                if (state.ExpiresAt <= nowMs)
                {
                    _pairCode = null;
                    tokenToDrop = state.RelayPairToken;
                    PublishPairCodeFrame(new PanelPhonePairCodeRequestFrame
                    {
                        Kind = "cancelled",
                        RequestId = requestId,
                        Reason = "expired",
                    });
                    return new PanelPhonePairCodeConfirmResponse { Status = "expired" };
                }

                // Host already denied (state retained so the phone learns the
                // canonical "denied" instead of "unknown"). Drop the state on
                // the phone's next touch and report the host's decision.
                if (state.HostDenied)
                {
                    _pairCode = null;
                    tokenToDrop = state.RelayPairToken;
                    return new PanelPhonePairCodeConfirmResponse { Status = "denied" };
                }

                // Phone user-cancel (closed the sheet or hit Cancel).
                if (!approved)
                {
                    _pairCode = null;
                    tokenToDrop = state.RelayPairToken;
                    PublishPairCodeFrame(new PanelPhonePairCodeRequestFrame
                    {
                        Kind = "cancelled",
                        RequestId = requestId,
                        Reason = "phone-denied",
                    });
                    return new PanelPhonePairCodeConfirmResponse { Status = "denied" };
                }

                // The phone's presence on this endpoint IS the confirmation -
                // the user typed the code, sees the SAS, and is alive on the
                // device. Only the host's Allow gates token issuance; this
                // matches the user-visible model "compare SAS, then click
                // Allow on the system."
                if (!state.HostApproved)
                    return new PanelPhonePairCodeConfirmResponse { Status = "waiting-host" };

                sessionToIssue = state;
                _pairCode = null;
                result = new PanelPhonePairCodeConfirmResponse { Status = "approved" };
            }
        }
        finally
        {
            // Outside the pair-code lock: the token change fans out to the relay.
            DropRelayPairToken(tokenToDrop);
        }

        if (sessionToIssue is null)
            return result;

        var (token, machineName) = IssuePairCodeSession(sessionToIssue, nowMs);
        // The session now exists, so the relay may drop the pair rendezvous.
        DropRelayPairToken(sessionToIssue.RelayPairToken);
        result.Token = token;
        result.MachineName = machineName;
        result.SpkiFingerprint = SpkiFingerprint;
        return result;
    }

    /// <summary>
    /// Dashboard-side approval. If the phone has already confirmed, this
    /// triggers the token issuance on the phone's next poll. The dashboard
    /// receives the SAS via the websocket frame; the session it's authed
    /// against is the desktop session, so the dashboard already proved
    /// physical presence at the PC.
    /// </summary>
    public PanelPhonePairCodeHostDecisionResponse HostDecisionPairCode(string requestId, bool approved)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string? tokenToDrop = null;
        string? approvedRelayToken = null;
        long approvedExpiresAt = 0;
        PanelPhonePairCodeHostDecisionResponse response;
        string frameReason;
        lock (_pairCodeLock)
        {
            if (_pairCode is not { } state || !string.Equals(state.RequestId, requestId, StringComparison.Ordinal))
                return new PanelPhonePairCodeHostDecisionResponse { Status = "unknown" };

            if (state.ExpiresAt <= nowMs)
            {
                _pairCode = null;
                tokenToDrop = state.RelayPairToken;
                response = new PanelPhonePairCodeHostDecisionResponse { Status = "expired" };
                frameReason = "expired";
            }
            else if (!approved)
            {
                // Keep state alive so the phone's next /confirm poll returns
                // the canonical "denied" instead of "unknown". TTL still
                // reaps it; ConfirmPairCode also clears it on the phone-side
                // touch.
                // A relay claim's token is dropped when its poll collects the
                // denial, so the phone learns it over the still-open channel.
                state.HostDenied = true;
                response = new PanelPhonePairCodeHostDecisionResponse { Status = "denied" };
                frameReason = "host-denied";
            }
            else
            {
                state.HostApproved = true;
                // An Allow given before expiry is honored: keep the request
                // collectable for a short grace past the original TTL.
                state.ExpiresAt = Math.Max(state.ExpiresAt, nowMs + ApprovedCollectGraceMs);
                approvedRelayToken = state.RelayPairToken;
                approvedExpiresAt = state.ExpiresAt;
                // Token issuance happens on the phone's next /confirm poll so
                // the cookie/token lives in that response - keeps the host
                // endpoint side-effect-free for the network stack. The phone
                // is already polling at 1 Hz, so the token arrives within a
                // second of the host pressing Allow.
                response = new PanelPhonePairCodeHostDecisionResponse { Status = "approved" };
                frameReason = "approved";
            }
        }

        // Every decision tells all subscribers (dashboard, touch panels) to
        // dismiss their prompt, whichever client pressed Allow or Deny.
        DropRelayPairToken(tokenToDrop);
        if (!string.IsNullOrEmpty(approvedRelayToken))
        {
            lock (_lock)
            {
                if (_pairTokens.ContainsKey(approvedRelayToken))
                    _pairTokens[approvedRelayToken] = DateTimeOffset.FromUnixTimeMilliseconds(approvedExpiresAt).UtcDateTime;
            }
        }
        PublishPairCodeFrame(new PanelPhonePairCodeRequestFrame
        {
            Kind = "cancelled",
            RequestId = requestId,
            Reason = frameReason,
        });
        return response;
    }

    private (string Token, string MachineName) IssuePairCodeSession(PairCodeState state, long nowMs)
    {
        var sessionToken = CreateToken(32);
        var hash = HashToken(sessionToken);
        var relayKey = ComputeRelayKey(sessionToken);
        var userAgent = state.PhoneUserAgent;
        var remoteAddress = state.PhoneRemoteAddress;
        // A relayed claim has no usable client address, so no fingerprint dedup.
        var deviceFingerprint = state.RelayPairToken.Length > 0 ? "" : BuildDeviceFingerprint(userAgent, remoteAddress);
        var claimedOverHttps = state.ClaimedOverHttps;
        var deviceId = state.DeviceId;
        var displayName = NormalizeSessionDisplayName(state.DeviceName, userAgent);

        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.PanelPhoneSessions ??= new List<PanelPhoneSessionToken>();
            if (!string.IsNullOrEmpty(deviceId))
            {
                s.Auth.PanelPhoneSessions.RemoveAll(session =>
                    string.Equals(session.DeviceId, deviceId, StringComparison.Ordinal));
            }
            if (!string.IsNullOrEmpty(deviceFingerprint))
            {
                s.Auth.PanelPhoneSessions.RemoveAll(session =>
                    string.Equals(GetSessionFingerprint(session), deviceFingerprint, StringComparison.Ordinal));
            }
            s.Auth.PanelPhoneSessions.Insert(0, new PanelPhoneSessionToken
            {
                Id = CreateToken(9),
                Hash = hash,
                RelayKey = relayKey,
                Name = displayName,
                // The class is frozen at claim time: the client-detected label
                // when the claim carried one, else the UA descriptor.
                DeviceType = displayName,
                UserAgent = userAgent,
                RemoteAddress = remoteAddress,
                DeviceFingerprint = deviceFingerprint,
                DeviceId = deviceId,
                CreatedAt = nowMs,
                LastSeenAt = nowMs,
                ClaimedOverHttps = claimedOverHttps,
                AllowPower = true,
                AllowScreenCapture = true,
            });
            NormalizeSessionList(s.Auth.PanelPhoneSessions, nowMs);
        });

        _telemetry?.Capture(Nexus.Service.Telemetry.TelemetryEvents.PairCompleted, ("transport", state.RelayPairToken.Length > 0 ? "relay" : "lan"));

        return (sessionToken, NormalizeMachineName(MachineName));
    }

    /// <summary>
    /// HKDF-SHA256(ikm = code, salt = nonce, info = "nexus-pair-sas-v1|" + spki)
    /// truncated to a 6-digit SAS via RFC-4226-style dynamic truncation
    /// (mask the high bit before mod 1e6 to remove the sign-bias). The
    /// security property is "binds the displayed digits to the SPKI the
    /// phone's TLS handshake actually saw" - an active MITM, who terminates
    /// TLS with a different cert, computes a different SAS, and the
    /// human-eyeballing-the-two-screens step catches the mismatch.
    /// Internal so tests can pin all three inputs and verify SPKI flip
    /// produces a different SAS.
    /// </summary>
    internal static string ComputeSas(string code, byte[] nonce, string spkiFingerprint)
    {
        var ikm = Encoding.UTF8.GetBytes(code);
        var spkiBytes = string.IsNullOrEmpty(spkiFingerprint)
            ? Array.Empty<byte>()
            : Encoding.UTF8.GetBytes(spkiFingerprint);
        var info = new byte[SasInfoPrefix.Length + spkiBytes.Length];
        Buffer.BlockCopy(SasInfoPrefix, 0, info, 0, SasInfoPrefix.Length);
        if (spkiBytes.Length > 0)
            Buffer.BlockCopy(spkiBytes, 0, info, SasInfoPrefix.Length, spkiBytes.Length);

        Span<byte> output = stackalloc byte[4];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, output, nonce, info);
        var truncated = BinaryPrimitives.ReadUInt32BigEndian(output) & 0x7FFFFFFF;
        return (truncated % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    private int? TryGetLockoutLocked(string remoteAddress, long nowMs)
    {
        if (!_pairCodeAttempts.TryGetValue(remoteAddress, out var attempt))
            return null;
        if (attempt.LockoutUntilMs <= 0)
            return null; // attempts accumulating but no lockout yet
        if (attempt.LockoutUntilMs <= nowMs)
        {
            _pairCodeAttempts.Remove(remoteAddress);
            return null;
        }
        var remainingMs = attempt.LockoutUntilMs - nowMs;
        return (int)Math.Max(1, (remainingMs + 999) / 1000);
    }

    private void RegisterFailedAttemptLocked(string remoteAddress, long nowMs)
    {
        if (_pairCodeAttempts.TryGetValue(remoteAddress, out var attempt))
        {
            attempt.Count += 1;
            attempt.LastAttemptMs = nowMs;
        }
        else
        {
            attempt = new PairCodeAttempt { Count = 1, LastAttemptMs = nowMs };
            _pairCodeAttempts[remoteAddress] = attempt;
        }

        if (attempt.Count >= PairCodeMaxAttempts)
            attempt.LockoutUntilMs = nowMs + PairCodeLockoutMs;
    }

    private int? TryGetUnarmedWifiThrottleLocked(string remoteAddress, long nowMs)
    {
        if (!_unarmedWifiProbes.TryGetValue(remoteAddress, out var timestamps))
            return null;

        var cutoff = nowMs - UnarmedWifiWindowMs;
        while (timestamps.Count > 0 && timestamps.Peek() <= cutoff)
            timestamps.Dequeue();

        if (timestamps.Count == 0)
        {
            _unarmedWifiProbes.Remove(remoteAddress);
            return null;
        }

        if (timestamps.Count < UnarmedWifiMaxRequests)
            return null;

        var remainingMs = timestamps.Peek() + UnarmedWifiWindowMs - nowMs;
        return (int)Math.Max(1, (remainingMs + 999) / 1000);
    }

    private void RecordUnarmedWifiProbeLocked(string remoteAddress, long nowMs)
    {
        if (!_unarmedWifiProbes.TryGetValue(remoteAddress, out var timestamps))
        {
            timestamps = new Queue<long>();
            _unarmedWifiProbes[remoteAddress] = timestamps;
        }

        var cutoff = nowMs - UnarmedWifiWindowMs;
        while (timestamps.Count > 0 && timestamps.Peek() <= cutoff)
            timestamps.Dequeue();

        timestamps.Enqueue(nowMs);
    }

    private void PruneAttemptsLocked(long nowMs)
    {
        if (_pairCodeAttempts.Count > 0)
        {
            var stale = _pairCodeAttempts
                .Where(kvp =>
                    // Expired lockouts.
                    (kvp.Value.LockoutUntilMs > 0 && kvp.Value.LockoutUntilMs <= nowMs)
                    // Accumulating attempts that never crossed the lockout
                    // threshold but have gone quiet for at least one lockout
                    // window. Without this the dictionary grows for the life
                    // of the process under sustained scan-then-give-up probing.
                    || (kvp.Value.LockoutUntilMs <= 0 && nowMs - kvp.Value.LastAttemptMs > PairCodeLockoutMs))
                .Select(kvp => kvp.Key)
                .ToList();
            foreach (var key in stale)
                _pairCodeAttempts.Remove(key);
        }

        if (_unarmedWifiProbes.Count > 0)
        {
            var cutoff = nowMs - UnarmedWifiWindowMs;
            List<string>? expiredProbes = null;
            foreach (var kvp in _unarmedWifiProbes)
            {
                while (kvp.Value.Count > 0 && kvp.Value.Peek() <= cutoff)
                    kvp.Value.Dequeue();
                if (kvp.Value.Count == 0)
                    (expiredProbes ??= new List<string>()).Add(kvp.Key);
            }
            if (expiredProbes is not null)
            {
                foreach (var key in expiredProbes)
                    _unarmedWifiProbes.Remove(key);
            }
        }
    }

    private sealed class PairCodeState
    {
        public string Code { get; set; } = "";
        public byte[] Nonce { get; set; } = Array.Empty<byte>();
        public long ExpiresAt { get; set; }
        public string RequestId { get; set; } = "";
        public string Sas { get; set; } = "";
        public string PhoneRemoteAddress { get; set; } = "";
        public string PhoneUserAgent { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public bool ClaimedOverHttps { get; set; }
        /// <summary>Client-supplied display label from a QR or relay claim; empty for code and Wi-Fi flows.</summary>
        public string DeviceName { get; set; } = "";
        /// <summary>Pair token a relay claim is parked on; empty for every LAN flow.</summary>
        public string RelayPairToken { get; set; } = "";
        /// <summary>Request source carried on the prompt frame; see <see cref="PanelPhonePairCodeRequestFrame.Source"/>.</summary>
        public string Source { get; set; } = "";
        public bool PhoneApproved { get; set; }
        public bool HostApproved { get; set; }
        public bool HostDenied { get; set; }
    }

    private sealed class PairCodeAttempt
    {
        public int Count { get; set; }
        public long LastAttemptMs { get; set; }
        public long LockoutUntilMs { get; set; }
    }
}
