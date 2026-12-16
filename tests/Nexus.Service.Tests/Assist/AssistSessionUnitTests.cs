using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Nexus.Service.Assist.Session;
using Nexus.Service.Auth;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Profiles;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistSessionUnitTests : IDisposable
{
    private const long BaseNow = 1_790_000_000L;
    private const string ValidWebCommit = "0123456789abcdef0123456789abcdef01234567";
    private const string ValidRelayUrl = "wss://relay.hellonexus.com:443/ws/support";

    private readonly string _tempRoot;

    public AssistSessionUnitTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "nexus-assist-session-unit-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_tempRoot))
                System.IO.Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void SupportCodeGenerator_RejectionSampling_RejectsAtAndAboveBound()
    {
        var samples = new[]
        {
            uint.MaxValue,
            SupportCodeGenerator.RejectionBound,
            SupportCodeGenerator.RejectionBound + 12345u,
            42_123_456u,
        };
        var idx = 0;
        var result = SupportCodeGenerator.SampleUniformSecret(() => samples[idx++]);

        Assert.Equal(4, idx);
        Assert.Equal(123_456u, result);

        var bytes = SupportCodeGenerator.FormatSecretBytes(result);
        Assert.Equal("123456", Encoding.ASCII.GetString(bytes));
        Assert.Equal("4829 123 456", SupportCodeGenerator.FormatDisplayCode("4829", bytes));
    }

    [Fact]
    public void SupportCodeGenerator_GenerateSecretPrsBytes_ProducesSixAsciiDigits()
    {
        // Verify rejection bound constant and boundary acceptance/rejection.
        Assert.Equal(4_294_000_000u, SupportCodeGenerator.RejectionBound);
        var boundarySamples = new[] { SupportCodeGenerator.RejectionBound, SupportCodeGenerator.RejectionBound - 1u };
        var bIdx = 0;
        Assert.Equal(999_999u, SupportCodeGenerator.SampleUniformSecret(() => boundarySamples[bIdx++]));
        Assert.Equal(2, bIdx);

        // Verify real CSPRNG output produces non-constant uniform 6-digit ASCII codes.
        var distinct = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 64; i++)
        {
            var prs = SupportCodeGenerator.GenerateSecretPrsBytes();
            Assert.True(SupportCodeGenerator.IsValidSecretPrs(prs));
            distinct.Add(Encoding.ASCII.GetString(prs));
            CryptographicOperations.ZeroMemory(prs);
        }
        Assert.True(distinct.Count >= 50, $"Expected high-entropy distinct 6-digit codes, got only {distinct.Count} distinct out of 64.");
    }

    [Fact]
    public void DeviceSignatureContracts_OfferCancelAndBurn_MatchSpecPreimages()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = new TestDeviceKey(ecdsa);
        var sessionId = Guid.NewGuid().ToString("D");
        var challenge = RandomNumberGenerator.GetBytes(32);

        // Independently construct exact expected binary preimage for offer cancel:
        // ascii("nexus-assist-offer-cancel-v3") || lv16("DELETE") || lv16("/assist/offers/" + session_id) || lv16(session_id) || device_key_fp(32B) || challenge(32B)
        var expectedCancel = BuildExpectedOfferPreimage("nexus-assist-offer-cancel-v3", "DELETE", $"/assist/offers/{sessionId}", sessionId, key.Fingerprint.Span, challenge);
        var cancelMsg = DeviceSignatureContracts.BuildOfferCancelMessage(sessionId, key.Fingerprint.Span, challenge);
        Assert.Equal(expectedCancel, cancelMsg);
        var cancelSig = DeviceSignatureContracts.SignOfferCancel(key, sessionId, challenge);
        Assert.True(key.VerifyData(expectedCancel, cancelSig));

        // Independently construct exact expected binary preimage for offer burn:
        // ascii("nexus-assist-offer-burn-v3") || lv16("POST") || lv16("/assist/offers/" + session_id + "/burn") || lv16(session_id) || device_key_fp(32B) || challenge(32B)
        var expectedBurn = BuildExpectedOfferPreimage("nexus-assist-offer-burn-v3", "POST", $"/assist/offers/{sessionId}/burn", sessionId, key.Fingerprint.Span, challenge);
        var burnMsg = DeviceSignatureContracts.BuildOfferBurnMessage(sessionId, key.Fingerprint.Span, challenge);
        Assert.Equal(expectedBurn, burnMsg);
        var burnSig = DeviceSignatureContracts.SignOfferBurn(key, sessionId, challenge);
        Assert.True(key.VerifyData(expectedBurn, burnSig));
    }

    private static byte[] BuildExpectedOfferPreimage(
        string domain,
        string method,
        string path,
        string sessionId,
        ReadOnlySpan<byte> deviceKeyFp,
        ReadOnlySpan<byte> challenge)
    {
        using var ms = new MemoryStream();
        void WriteRaw(byte[] b) => ms.Write(b, 0, b.Length);
        void WriteLv16(byte[] b)
        {
            ms.WriteByte((byte)(b.Length >> 8));
            ms.WriteByte((byte)(b.Length & 0xFF));
            ms.Write(b, 0, b.Length);
        }
        WriteRaw(Encoding.ASCII.GetBytes(domain));
        WriteLv16(Encoding.ASCII.GetBytes(method));
        WriteLv16(Encoding.UTF8.GetBytes(path));
        WriteLv16(Encoding.UTF8.GetBytes(sessionId));
        ms.Write(deviceKeyFp);
        ms.Write(challenge);
        return ms.ToArray();
    }

    [Fact]
    public void AssistHandshakeWire_RoundTripsAndRejectsTrailingBytesAndWrongVersion()
    {
        var cNonce = RandomNumberGenerator.GetBytes(16);
        var sNonce = RandomNumberGenerator.GetBytes(16);
        var ya = RandomNumberGenerator.GetBytes(32);
        var yb = RandomNumberGenerator.GetBytes(32);
        var kcA = RandomNumberGenerator.GetBytes(32);
        var kcB = RandomNumberGenerator.GetBytes(32);
        var sig = RandomNumberGenerator.GetBytes(64);
        var fakeEnv = new byte[] { 1, 2, 3, 4, 5 };
        var fakeSpki = new byte[91];

        var clientInit = AssistHandshakeWire.EncodeClientInit(cNonce, fakeEnv, fakeEnv, fakeSpki, sig);
        Assert.True(AssistHandshakeWire.TryDecodeClientInit(clientInit, out var decodedInit, out _, out _));
        Assert.NotNull(decodedInit);
        Assert.Equal((ushort)3, decodedInit!.ProtocolVersion);

        // Trailing byte rejected with 0x01
        var withTrailing = new byte[clientInit.Length + 1];
        Buffer.BlockCopy(clientInit, 0, withTrailing, 0, clientInit.Length);
        Assert.False(AssistHandshakeWire.TryDecodeClientInit(withTrailing, out _, out var trailCode, out _));
        Assert.Equal(HandshakeAbortCode.ProtocolVersionUnsupported, trailCode);

        // Wrong protocol version rejected with 0x01
        var badVersion = AssistHandshakeWire.EncodeClientInit(cNonce, fakeEnv, fakeEnv, fakeSpki, sig, protocolVersion: 2);
        Assert.False(AssistHandshakeWire.TryDecodeClientInit(badVersion, out _, out var verCode, out _));
        Assert.Equal(HandshakeAbortCode.ProtocolVersionUnsupported, verCode);

        // ServerCPace / ClientCPace / ServerFinish round-trip
        var sc = AssistHandshakeWire.EncodeServerCPace(sNonce, ya, new byte[] { 9, 8, 7 }, sig);
        Assert.True(AssistHandshakeWire.TryDecodeServerCPace(sc, out var scDec, out _));
        Assert.Equal(sNonce, scDec!.ServerNonce);

        var cc = AssistHandshakeWire.EncodeClientCPace(yb, new byte[] { 6, 5, 4 }, kcB, sig);
        Assert.True(AssistHandshakeWire.TryDecodeClientCPace(cc, out var ccDec, out _));
        Assert.Equal(kcB, ccDec!.KcB);

        var sf = AssistHandshakeWire.EncodeServerFinish(kcA, sig);
        Assert.True(AssistHandshakeWire.TryDecodeServerFinish(sf, out var sfDec, out _));
        Assert.Equal(kcA, sfDec!.KcA);
        Assert.False(AssistHandshakeWire.TryDecodeServerFinish(new byte[sf.Length + 1], out _, out _));

        // Resumption frames round-trip and reject trailing bytes
        var sessionId = Guid.NewGuid().ToString("D");
        var macR1 = RandomNumberGenerator.GetBytes(32);
        var r1 = AssistHandshakeWire.EncodeResumptionInit(sessionId, 1, cNonce, ya, fakeEnv, macR1);
        Assert.True(AssistHandshakeWire.TryDecodeResumptionInit(r1, out var r1Dec, out _));
        Assert.Equal(1u, r1Dec!.Epoch);
        Assert.False(AssistHandshakeWire.TryDecodeResumptionInit(new byte[r1.Length + 1], out _, out _));

        var r2 = AssistHandshakeWire.EncodeResumptionResponse(sNonce, yb, kcA);
        Assert.True(AssistHandshakeWire.TryDecodeResumptionResponse(r2, out var r2Dec, out _));
        Assert.Equal(kcA, r2Dec!.KcAN);

        var r3 = AssistHandshakeWire.EncodeResumptionFinish(kcB);
        Assert.True(AssistHandshakeWire.TryDecodeResumptionFinish(r3, out var r3Dec, out _));
        Assert.Equal(kcB, r3Dec!.KcBN);
    }

    [Fact]
    public void AssistServerClockAnchor_RejectsRttOver15sAndUsesConservativeStartAnchor()
    {
        Assert.False(AssistServerClockAnchor.TryCreate(100, 116, BaseNow, out _, out _));
        Assert.True(AssistServerClockAnchor.TryCreate(100, 115, BaseNow, out var anchor, out _));
        Assert.NotNull(anchor);

        // Anchored to mono_req_start (100), plus +2s drift margin:
        // at mono = 120 -> BaseNow + (120 - 100) + 2 = BaseNow + 22
        Assert.Equal(BaseNow + 22, anchor!.EstimateServerNow(120));
    }

    [Fact]
    public void AssistLeaseValidator_EnforcesFirstLeaseAndSubsequentContinuityRules()
    {
        var policy = new BrandSessionPolicy(DefaultDurationMin: 60, MaxDurationMin: 120, AllowedChangeGroups: []);
        Assert.True(AssistServerClockAnchor.TryCreate(100, 101, BaseNow, out var anchor, out _));
        var sessionId = Guid.NewGuid().ToString("D");
        var devFp = new string('a', 64);
        var conFp = new string('b', 64);

        LeasePayload MakeLease(ulong seq, long iat, long exp, long maxSessionExp, ulong maxBytes = 536_870_912, byte salt = 1)
        {
            var env = new byte[] { (byte)seq, salt, 0xAA };
            return new LeasePayload(
                3, sessionId, "ibuypower", "rep-1", devFp, conFp,
                "ridrest_1234567890abcd", "ridlive_1234567890abcd",
                seq, iat, exp, maxBytes, maxSessionExp, "api-1",
                env, SHA256.HashData(env));
        }

        // Initial lease exceeding brand_default_sec (60m) must fail even though brand_max_sec is 120m
        var tooLongInitial = MakeLease(1, BaseNow, BaseNow + 180, BaseNow + 3601);
        var failRes = AssistLeaseValidator.ValidateFirstLease(
            tooLongInitial, sessionId, "ibuypower", "rep-1", devFp, conFp,
            "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, monotonicNowSeconds: 101);
        Assert.False(failRes.IsValid);

        // Initial lease with seq != 1 must fail
        var badSeq = MakeLease(2, BaseNow, BaseNow + 180, BaseNow + 3600);
        Assert.False(AssistLeaseValidator.ValidateFirstLease(
            badSeq, sessionId, "ibuypower", "rep-1", devFp, conFp,
            "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, monotonicNowSeconds: 101).IsValid);

        // Valid initial lease
        var lease1 = MakeLease(1, BaseNow, BaseNow + 180, BaseNow + 3600);
        var ok1 = AssistLeaseValidator.ValidateFirstLease(
            lease1, sessionId, "ibuypower", "rep-1", devFp, conFp,
            "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, monotonicNowSeconds: 101);
        Assert.True(ok1.IsValid);
        // estimated_server_now at 101 is BaseNow + 1 + 2 = BaseNow + 3 -> remaining lease = 177s -> deadline = 278
        Assert.Equal(278, ok1.LeaseDeadlineMonoSeconds);

        // Identical duplicate seq == 1 is allowed and MUST NOT move deadline
        var dup1 = AssistLeaseValidator.ValidateSubsequentLease(
            lease1, lease1, ok1.LeaseDeadlineMonoSeconds, ok1.LocalMaxSessionMonoSeconds,
            ok1.InitialMaxSessionExpUnixSeconds, ok1.SessionStartExpBaseUnixSeconds,
            policy, anchor!, monotonicNowSeconds: 150);
        Assert.True(dup1.IsValid);
        Assert.True(dup1.IsDuplicateIdentical);
        Assert.Equal(ok1.LeaseDeadlineMonoSeconds, dup1.LeaseDeadlineMonoSeconds);

        // Conflicting digest for seq == 1 rejected
        var conflict1 = MakeLease(1, BaseNow, BaseNow + 180, BaseNow + 3600, salt: 2);
        Assert.False(AssistLeaseValidator.ValidateSubsequentLease(
            conflict1, lease1, ok1.LeaseDeadlineMonoSeconds, ok1.LocalMaxSessionMonoSeconds,
            ok1.InitialMaxSessionExpUnixSeconds, ok1.SessionStartExpBaseUnixSeconds,
            policy, anchor!, monotonicNowSeconds: 150).IsValid);

        // Valid renewal seq == 2 at mono=160
        var lease2 = MakeLease(2, BaseNow + 60, BaseNow + 240, BaseNow + 3600);
        var ok2 = AssistLeaseValidator.ValidateSubsequentLease(
            lease2, lease1, ok1.LeaseDeadlineMonoSeconds, ok1.LocalMaxSessionMonoSeconds,
            ok1.InitialMaxSessionExpUnixSeconds, ok1.SessionStartExpBaseUnixSeconds,
            policy, anchor!, monotonicNowSeconds: 160);
        Assert.True(ok2.IsValid);
        Assert.False(ok2.IsDuplicateIdentical);
        Assert.True(ok2.LeaseDeadlineMonoSeconds > ok1.LeaseDeadlineMonoSeconds);

        // Sequence rollback (seq 1 after seq 2) rejected
        Assert.False(AssistLeaseValidator.ValidateSubsequentLease(
            lease1, lease2, ok2.LeaseDeadlineMonoSeconds, ok2.LocalMaxSessionMonoSeconds,
            ok2.InitialMaxSessionExpUnixSeconds, ok2.SessionStartExpBaseUnixSeconds,
            policy, anchor!, monotonicNowSeconds: 165).IsValid);

        // Renewal after expiry cannot revive an expired lease
        var lease3 = MakeLease(3, BaseNow + 400, BaseNow + 580, BaseNow + 3600);
        Assert.False(AssistLeaseValidator.ValidateSubsequentLease(
            lease3, lease2, ok2.LeaseDeadlineMonoSeconds, ok2.LocalMaxSessionMonoSeconds,
            ok2.InitialMaxSessionExpUnixSeconds, ok2.SessionStartExpBaseUnixSeconds,
            policy, anchor!, monotonicNowSeconds: ok2.LeaseDeadlineMonoSeconds).IsValid);

        // Unauthorized max_session_exp increase rejected
        var extendedLease = MakeLease(3, BaseNow + 70, BaseNow + 250, BaseNow + 5400);
        Assert.False(AssistLeaseValidator.ValidateSubsequentLease(
            extendedLease, lease2, ok2.LeaseDeadlineMonoSeconds, ok2.LocalMaxSessionMonoSeconds,
            ok2.InitialMaxSessionExpUnixSeconds, ok2.SessionStartExpBaseUnixSeconds,
            policy, anchor!, monotonicNowSeconds: 170).IsValid);

        // max_bytes change rejected
        var changedMaxBytes = MakeLease(3, BaseNow + 70, BaseNow + 250, BaseNow + 3600, maxBytes: 1_000_000);
        Assert.False(AssistLeaseValidator.ValidateSubsequentLease(
            changedMaxBytes, lease2, ok2.LeaseDeadlineMonoSeconds, ok2.LocalMaxSessionMonoSeconds,
            ok2.InitialMaxSessionExpUnixSeconds, ok2.SessionStartExpBaseUnixSeconds,
            policy, anchor!, monotonicNowSeconds: 170).IsValid);

        // exp - iat > 180 rejected (both first and subsequent)
        var over180First = MakeLease(1, BaseNow, BaseNow + 181, BaseNow + 3600);
        Assert.False(AssistLeaseValidator.ValidateFirstLease(
            over180First, sessionId, "ibuypower", "rep-1", devFp, conFp,
            "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, monotonicNowSeconds: 101).IsValid);
        var over180Sub = MakeLease(3, BaseNow + 70, BaseNow + 251, BaseNow + 3600);
        Assert.False(AssistLeaseValidator.ValidateSubsequentLease(
            over180Sub, lease2, ok2.LeaseDeadlineMonoSeconds, ok2.LocalMaxSessionMonoSeconds,
            ok2.InitialMaxSessionExpUnixSeconds, ok2.SessionStartExpBaseUnixSeconds,
            policy, anchor!, monotonicNowSeconds: 170).IsValid);

        // exp > max_session_exp rejected
        var expOverMax = MakeLease(1, BaseNow, BaseNow + 180, BaseNow + 100);
        Assert.False(AssistLeaseValidator.ValidateFirstLease(
            expOverMax, sessionId, "ibuypower", "rep-1", devFp, conFp,
            "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, monotonicNowSeconds: 101).IsValid);

        // iat > estimated_server_now + 30 rejected (at mono=101, estNow = BaseNow + 3, so BaseNow + 34 fails)
        var futureIat = MakeLease(1, BaseNow + 34, BaseNow + 214, BaseNow + 3600);
        Assert.False(AssistLeaseValidator.ValidateFirstLease(
            futureIat, sessionId, "ibuypower", "rep-1", devFp, conFp,
            "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, monotonicNowSeconds: 101).IsValid);

        // Tuple field mismatches rejected on both first and subsequent leases
        var otherSession = Guid.NewGuid().ToString("D");
        Assert.False(AssistLeaseValidator.ValidateFirstLease(lease1, otherSession, "ibuypower", "rep-1", devFp, conFp, "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, 101).IsValid);
        Assert.False(AssistLeaseValidator.ValidateFirstLease(lease1, sessionId, "otherbrand", "rep-1", devFp, conFp, "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, 101).IsValid);
        Assert.False(AssistLeaseValidator.ValidateFirstLease(lease1, sessionId, "ibuypower", "rep-2", devFp, conFp, "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, 101).IsValid);
        Assert.False(AssistLeaseValidator.ValidateFirstLease(lease1, sessionId, "ibuypower", "rep-1", new string('c', 64), conFp, "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, 101).IsValid);
        Assert.False(AssistLeaseValidator.ValidateFirstLease(lease1, sessionId, "ibuypower", "rep-1", devFp, new string('d', 64), "ridrest_1234567890abcd", "ridlive_1234567890abcd", policy, anchor!, 101).IsValid);
        Assert.False(AssistLeaseValidator.ValidateFirstLease(lease1, sessionId, "ibuypower", "rep-1", devFp, conFp, "ridrest_other123456789", "ridlive_1234567890abcd", policy, anchor!, 101).IsValid);
        Assert.False(AssistLeaseValidator.ValidateFirstLease(lease1, sessionId, "ibuypower", "rep-1", devFp, conFp, "ridrest_1234567890abcd", "ridlive_other123456789", policy, anchor!, 101).IsValid);

        LeasePayload[] mismatchedSubsequent =
        [
            lease2 with { SessionId = otherSession, Sequence = 3 },
            lease2 with { BrandId = "otherbrand", Sequence = 3 },
            lease2 with { RepId = "rep-2", Sequence = 3 },
            lease2 with { DeviceKeyFp = new string('c', 64), Sequence = 3 },
            lease2 with { ConsoleKeyFp = new string('d', 64), Sequence = 3 },
            lease2 with { RidRest = "ridrest_other123456789", Sequence = 3 },
            lease2 with { RidLive = "ridlive_other123456789", Sequence = 3 },
        ];
        foreach (var bad in mismatchedSubsequent)
        {
            Assert.False(AssistLeaseValidator.ValidateSubsequentLease(
                bad, lease2, ok2.LeaseDeadlineMonoSeconds, ok2.LocalMaxSessionMonoSeconds,
                ok2.InitialMaxSessionExpUnixSeconds, ok2.SessionStartExpBaseUnixSeconds,
                policy, anchor!, monotonicNowSeconds: 170).IsValid);
        }
    }

    [Fact]
    public void AssistProtocolPayloadParser_ValidatesRepCredentialAndRevocationNotice()
    {
        using var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var apiKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var dirService = CreateBrandDirectoryService(dirKey, apiKey, "api-k1");
        var sessionId = Guid.NewGuid().ToString("D");
        var devFp = new string('1', 64);
        var conFp = new string('2', 64);

        var repJson = $$"""
        {
          "v": 3,
          "session_id": "{{sessionId}}",
          "brand_id": "ibuypower",
          "brand_name": "iBUYPOWER",
          "rep_id": "rep-42",
          "rep_display_name": "Jane D.",
          "device_key_fp": "{{devFp}}",
          "console_key_fp": "{{conFp}}",
          "web_commit": "{{ValidWebCommit}}",
          "auth_method": "webauthn_passkey",
          "auth_time": {{BaseNow - 10}},
          "iat": {{BaseNow}},
          "exp": {{BaseNow + 180}}
        }
        """;
        var repEnv = SignEnvelope(apiKey, "api-k1", AssistDomainSeparators.RepCredential, repJson);

        Assert.True(AssistProtocolPayloadParser.TryVerifyAndParseRepCredential(repEnv, dirService, BaseNow + 5, out var cred, out _));
        Assert.Equal("Jane D.", cred!.RepDisplayName);

        // Reject wrong auth_method (no TOTP fallback)
        var totpJson = repJson.Replace("webauthn_passkey", "totp");
        var totpEnv = SignEnvelope(apiKey, "api-k1", AssistDomainSeparators.RepCredential, totpJson);
        Assert.False(AssistProtocolPayloadParser.TryVerifyAndParseRepCredential(totpEnv, dirService, BaseNow + 5, out _, out _));

        // Revocation notice verifies cleanly
        var revJson = $$"""{"v":3,"session_id":"{{sessionId}}","reason":"rep_suspended","iat":{{BaseNow}}}""";
        var revEnv = SignEnvelope(apiKey, "api-k1", AssistDomainSeparators.Revoke, revJson);
        Assert.True(AssistProtocolPayloadParser.TryVerifyAndParseRevocationNotice(revEnv, dirService, BaseNow + 5, out var notice, out _));
        Assert.Equal("rep_suspended", notice!.Reason);
    }

    [Fact]
    public async Task SupportHttpDispatcher_EnforcesViewOnlyAuthOversizeCapAndRedaction()
    {
        using var authMgr = new SupportSessionManager();
        var sessionId = Guid.NewGuid().ToString("D");
        authMgr.ActivateViewOnly(sessionId);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<ISupportSessionState>(authMgr);
        builder.Services.AddSingleton<SupportHttpDispatcher>();
        await using var app = builder.Build();

        var dispatcher = app.Services.GetRequiredService<SupportHttpDispatcher>();
        app.Use(async (ctx, next) =>
        {
            if (!dispatcher.IsReady)
                dispatcher.SetPipeline(c => next(c));
            await next(ctx);
        });
        app.UseRouting();
        app.UseNexusPathAuth();

        app.MapGet("/test/view", () => Results.Text(
            "{\"email\":\"alice@example.com\",\"path\":\"C:\\\\Users\\\\Alice\\\\doc\",\"key\":\"BBBBB-CCCCC-DDDDD-FFFFF-GGGGG\",\"ip\":\"192.168.1.42\"}",
            "application/json")).SupportView();
        app.MapPost("/test/change", () => Results.Ok()).SupportChange();
        app.MapGet("/test/never", () => Results.Ok()).SupportNever();
        app.MapGet("/test/oversize", () => Results.Text(new string('x', SupportHttpDispatcher.MaxPlaintextFrameBytes + 100), "text/plain")).SupportView();

        // Start host so WebApplication appends the endpoint execution terminal before priming
        await app.StartAsync();
        var primeCtx = new DefaultHttpContext { RequestServices = app.Services };
        primeCtx.Request.Method = "GET";
        primeCtx.Request.Path = "/__prime__";
        primeCtx.Response.Body = Stream.Null;
        SupportSessionContext.AttachPrincipal(primeCtx, new SupportSessionPrincipal("prime", "prime", "prime"));
        var appDelegate = ((IApplicationBuilder)app).Build();
        await appDelegate(primeCtx);

        var principal = new SupportSessionPrincipal(sessionId, "ibuypower", "rep-1", GrantEpoch: 0);

        // View route succeeds and redacts sensitive fields
        var viewOut = await dispatcher.DispatchAsync(new RelayHttpRequest { Id = 1, Method = "GET", Path = "/test/view" }, principal, CancellationToken.None);
        Assert.Equal(200, viewOut.Response.Status);
        Assert.DoesNotContain("alice@example.com", viewOut.Response.Body);
        Assert.DoesNotContain("Alice", viewOut.Response.Body);
        Assert.DoesNotContain("BBBBB-CCCCC-DDDDD-FFFFF-GGGGG", viewOut.Response.Body);
        Assert.DoesNotContain("192.168.1.42", viewOut.Response.Body);

        // Change route denied with 403 WriteGrantRequired
        var changeOut = await dispatcher.DispatchAsync(new RelayHttpRequest { Id = 2, Method = "POST", Path = "/test/change" }, principal, CancellationToken.None);
        Assert.Equal(403, changeOut.Response.Status);
        Assert.Contains("WriteGrantRequired", changeOut.Response.Body);

        // Never route denied with 403
        var neverOut = await dispatcher.DispatchAsync(new RelayHttpRequest { Id = 3, Method = "GET", Path = "/test/never" }, principal, CancellationToken.None);
        Assert.Equal(403, neverOut.Response.Status);

        // Oversized non-export response rejected cleanly with 413 {"error":"response_too_large"}
        var overOut = await dispatcher.DispatchAsync(new RelayHttpRequest { Id = 4, Method = "GET", Path = "/test/oversize" }, principal, CancellationToken.None);
        Assert.Equal(413, overOut.Response.Status);
        Assert.Equal("{\"error\":\"response_too_large\"}", overOut.Response.Body);
        Assert.True(overOut.SerializedPlaintextUtf8.Length <= SupportHttpDispatcher.MaxPlaintextFrameBytes);
    }

    [Fact]
    public void AssistControlMessages_RejectsNonCanonicalBase64UrlAndMixedControlHttpFrames()
    {
        // Canonical base64url for single byte 0xFF is "_w" (trailing 4 bits are 0).
        // "_x" has non-zero unused trailing bits and MUST be rejected (L3).
        Assert.True(AssistControlMessages.TryBase64UrlDecode("_w", out var okBytes));
        Assert.Equal(new byte[] { 0xFF }, okBytes);
        Assert.False(AssistControlMessages.TryBase64UrlDecode("_x", out _));
        Assert.False(AssistControlMessages.TryBase64UrlDecode("_w==", out _));

        // Frame carrying both control "t" and HTTP request fields MUST be rejected (L3).
        var mixed = Encoding.UTF8.GetBytes("{\"t\":\"session_end\",\"reason\":\"x\",\"id\":1,\"method\":\"GET\",\"path\":\"/ping\"}");
        Assert.False(AssistControlMessages.TryParseSealedRestFrame(mixed, out _, out _));

        var mixedReverse = Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"GET\",\"path\":\"/ping\",\"epoch\":0}");
        Assert.False(AssistControlMessages.TryParseSealedRestFrame(mixedReverse, out _, out _));
    }

    [Fact]
    public void AssistProtocolPayloadParser_HostTicket_RejectsFutureIat()
    {
        using var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var apiKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var dirService = CreateBrandDirectoryService(dirKey, apiKey, "api-k1");
        var sessionId = Guid.NewGuid().ToString("D");
        var devFp = new string('1', 64);

        string MakeTicketJson(long iat, long exp) => $$"""
        {
          "v": 3,
          "session_id": "{{sessionId}}",
          "brand_id": "ibuypower",
          "device_key_fp": "{{devFp}}",
          "rid_rest": "ridrest_1234567890abcd",
          "rid_live": "ridlive_1234567890abcd",
          "iat": {{iat}},
          "exp": {{exp}}
        }
        """;

        // iat == trustedNow + 30 is allowed; iat == trustedNow + 31 MUST be rejected (M6).
        var okEnv = SignEnvelope(apiKey, "api-k1", AssistDomainSeparators.HostTicket, MakeTicketJson(BaseNow + 30, BaseNow + 630));
        Assert.True(AssistProtocolPayloadParser.TryVerifyAndParseHostTicket(okEnv, dirService, BaseNow, out _, out _));

        var futureEnv = SignEnvelope(apiKey, "api-k1", AssistDomainSeparators.HostTicket, MakeTicketJson(BaseNow + 31, BaseNow + 631));
        Assert.False(AssistProtocolPayloadParser.TryVerifyAndParseHostTicket(futureEnv, dirService, BaseNow, out _, out var err));
        Assert.Contains("future", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RelayHostWireContract_TicketAndLeaseHelloAndPop_MatchContract()
    {
        // Pins the exact JSON shapes and PoP preimage documented in plans/remote-assist/relay-host-wire.md.
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var devKey = new TestDeviceKey(ecdsa);
        var sessionId = Guid.NewGuid().ToString("D");
        var rid = "ridrest_1234567890abcd";
        var cred = "official-build-token";
        var ticketBytes = new byte[] { 0x01, 0x02, 0x03, 0x04 };
        var leaseBytes = new byte[] { 0x05, 0x06, 0x07, 0x08 };
        var relayNonce = RandomNumberGenerator.GetBytes(16);

        var ticketJson = AssistControlMessages.SerializeHostTicketHello(rid, cred, ticketBytes);
        using (var doc = JsonDocument.Parse(ticketJson))
        {
            var root = doc.RootElement;
            Assert.Equal("host", root.GetProperty("role").GetString());
            Assert.Equal(rid, root.GetProperty("rid").GetString());
            Assert.Equal(cred, root.GetProperty("cred").GetString());
            Assert.Equal(AssistControlMessages.Base64UrlEncode(ticketBytes), root.GetProperty("ticket").GetString());
            Assert.False(root.TryGetProperty("v", out _));
            Assert.Equal(4, root.EnumerateObject().Count());
        }

        var popSig = DeviceSignatureContracts.SignRelayHostPop(devKey, sessionId, rid, relayNonce);
        Assert.Equal(64, popSig.Length);
        var leaseJson = AssistControlMessages.SerializeHostLeaseHello(rid, cred, leaseBytes, devKey.PublicKeySpkiDer.Span, popSig);
        using (var doc = JsonDocument.Parse(leaseJson))
        {
            var root = doc.RootElement;
            Assert.Equal("host", root.GetProperty("role").GetString());
            Assert.Equal(rid, root.GetProperty("rid").GetString());
            Assert.Equal(cred, root.GetProperty("cred").GetString());
            Assert.Equal(AssistControlMessages.Base64UrlEncode(leaseBytes), root.GetProperty("lease").GetString());
            Assert.Equal(AssistControlMessages.Base64UrlEncode(devKey.PublicKeySpkiDer.Span), root.GetProperty("device_key_spki_der").GetString());
            Assert.Equal(AssistControlMessages.Base64UrlEncode(popSig), root.GetProperty("host_pop").GetString());
            Assert.False(root.TryGetProperty("v", out _));
            Assert.Equal(6, root.EnumerateObject().Count());
        }

        // Verify independent PoP preimage matches Spec Section 5.3 & relay-host-wire.md:
        // ascii("nexus-assist-relay-host-v3") || lv16(utf8(session_id)) || lv16(utf8(rid)) || relay_nonce(16B)
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("nexus-assist-relay-host-v3"));
        var sidBytes = Encoding.UTF8.GetBytes(sessionId);
        ms.WriteByte((byte)(sidBytes.Length >> 8));
        ms.WriteByte((byte)(sidBytes.Length & 0xFF));
        ms.Write(sidBytes);
        var ridBytes = Encoding.UTF8.GetBytes(rid);
        ms.WriteByte((byte)(ridBytes.Length >> 8));
        ms.WriteByte((byte)(ridBytes.Length & 0xFF));
        ms.Write(ridBytes);
        ms.Write(relayNonce);
        Assert.True(devKey.VerifyData(ms.ToArray(), popSig));
    }

    [Fact]
    public async Task WebSocketSupportRelayTransport_EnforcesAllowlistTrustedTimeSubprotocolNoRedirectsAndChallengeHelloPop()
    {
        using var dirKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var apiKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var devEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var devKey = new TestDeviceKey(devEcdsa);
        var dirService = CreateBrandDirectoryService(dirKey, apiKey, "api-k1");
        var sessionId = Guid.NewGuid().ToString("D");

        // 1. Disallowed URL shapes rejected before connecting (ws://, IP literal, localhost, userinfo, port/path mismatch, query).
        var rawTransport = new WebSocketSupportRelayTransport(dirService, new FixedClock(BaseNow));
        string[] badUrls =
        [
            "ws://relay.hellonexus.com:443/ws/support",
            "wss://127.0.0.1:443/ws/support",
            "wss://localhost:443/ws/support",
            "wss://user:pass@relay.hellonexus.com:443/ws/support",
            "wss://relay.hellonexus.com:8443/ws/support",
            "wss://relay.hellonexus.com:443/ws/other",
            "wss://relay.hellonexus.com:443/ws/support?x=1",
            "wss://relay.hellonexus.com:443/ws/../ws/support",
        ];
        foreach (var bad in badUrls)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => rawTransport.ConnectHostAsync(
                bad,
                new SupportRelayHostAuth(sessionId, "ridrest_1234567890abcd", SupportLeg.Rest, "cred", new byte[] { 1, 2 }, null, null, TrustedNowUnixSeconds: BaseNow),
                CancellationToken.None));
        }

        // 2. TrustedNowUnixSeconds overrides skewed local clock (H10).
        // Local clock is expired (BaseNow + 200_000), but TrustedNowUnixSeconds is valid (BaseNow + 10) -> allowlist passes and proceeds to connect.
        // Local clock is valid (BaseNow), but TrustedNowUnixSeconds is expired (BaseNow + 200_000) -> rejected by allowlist!
        var validClockTransport = new WebSocketSupportRelayTransport(dirService, new FixedClock(BaseNow));
        await Assert.ThrowsAsync<InvalidOperationException>(() => validClockTransport.ConnectHostAsync(
            ValidRelayUrl,
            new SupportRelayHostAuth(sessionId, "ridrest_1234567890abcd", SupportLeg.Rest, "cred", new byte[] { 1, 2 }, null, null, TrustedNowUnixSeconds: BaseNow + 200_000),
            CancellationToken.None));

        // 3. Real local TLS Kestrel WebSocket server to verify subprotocol negotiation, no-redirect, challenge, and hello JSON/PoP.
        using var certKey = RSA.Create(2048);
        var certReq = new CertificateRequest("CN=relay.hellonexus.com", certKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("relay.hellonexus.com");
        certReq.CertificateExtensions.Add(san.Build());
        using var cert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));

        var mode = "ticket";
        var receivedHelloTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] lastNonce = Array.Empty<byte>();

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0, lo => lo.UseHttps(cert));
        });
        await using var app = builder.Build();
        app.UseWebSockets();
        app.Map("/ws/support", async ctx =>
        {
            if (mode == "redirect")
            {
                ctx.Response.StatusCode = 302;
                ctx.Response.Headers.Location = "https://evil.example.com/ws/support";
                return;
            }
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            var acceptedSubprotocol = mode == "no_subprotocol" ? null : WebSocketSupportRelayTransport.Subprotocol;
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync(acceptedSubprotocol);
            if (mode == "no_subprotocol")
            {
                try { await ws.ReceiveAsync(new byte[16], ctx.RequestAborted); } catch { }
                return;
            }

            lastNonce = RandomNumberGenerator.GetBytes(16);
            var challenge = $"{{\"e\":\"challenge\",\"nonce\":\"{AssistControlMessages.Base64UrlEncode(lastNonce)}\"}}";
            await ws.SendAsync(Encoding.UTF8.GetBytes(challenge), WebSocketMessageType.Text, true, ctx.RequestAborted);

            var buf = new byte[4096];
            var res = await ws.ReceiveAsync(buf, ctx.RequestAborted);
            receivedHelloTcs.TrySetResult(Encoding.UTF8.GetString(buf, 0, res.Count));
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        });
        await app.StartAsync();
        var serverPort = new Uri(app.Urls.First()).Port;

        // Route relay.hellonexus.com:443 to our local Kestrel TLS listener via SocketsHttpHandler.ConnectCallback.
        var transport = new WebSocketSupportRelayTransport(
            dirService,
            new FixedClock(BaseNow + 200_000), // skewed local clock proves TrustedNowUnixSeconds is used!
            handlerFactory: () => new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
                ConnectCallback = async (_, ct) =>
                {
                    var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    await sock.ConnectAsync(IPAddress.Loopback, serverPort, ct);
                    return new NetworkStream(sock, ownsSocket: true);
                },
            });

        // 3a. HTTP 302 redirect rejected (AllowAutoRedirect = false).
        mode = "redirect";
        await Assert.ThrowsAsync<WebSocketException>(() => transport.ConnectHostAsync(
            ValidRelayUrl,
            new SupportRelayHostAuth(sessionId, "ridrest_1234567890abcd", SupportLeg.Rest, "cred", new byte[] { 1, 2 }, null, null, TrustedNowUnixSeconds: BaseNow),
            CancellationToken.None));

        // 3b. Missing negotiated subprotocol rejected (H10).
        mode = "no_subprotocol";
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.ConnectHostAsync(
            ValidRelayUrl,
            new SupportRelayHostAuth(sessionId, "ridrest_1234567890abcd", SupportLeg.Rest, "cred", new byte[] { 1, 2 }, null, null, TrustedNowUnixSeconds: BaseNow),
            CancellationToken.None));

        // 3c. Ticket hello succeeds and sends exact wire contract JSON.
        mode = "ticket";
        receivedHelloTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var conn = await transport.ConnectHostAsync(
            ValidRelayUrl,
            new SupportRelayHostAuth(sessionId, "ridrest_1234567890abcd", SupportLeg.Rest, "build-cred-1", new byte[] { 9, 8, 7 }, null, null, TrustedNowUnixSeconds: BaseNow),
            CancellationToken.None))
        {
            var hello = await receivedHelloTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var doc = JsonDocument.Parse(hello);
            Assert.Equal("host", doc.RootElement.GetProperty("role").GetString());
            Assert.Equal("ridrest_1234567890abcd", doc.RootElement.GetProperty("rid").GetString());
            Assert.Equal("build-cred-1", doc.RootElement.GetProperty("cred").GetString());
            Assert.Equal(AssistControlMessages.Base64UrlEncode(new byte[] { 9, 8, 7 }), doc.RootElement.GetProperty("ticket").GetString());
        }

        // 3d. Lease + K_dev host_pop hello succeeds and verifies signature against relay_nonce.
        mode = "lease";
        receivedHelloTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var conn = await transport.ConnectHostAsync(
            ValidRelayUrl,
            new SupportRelayHostAuth(sessionId, "ridlive_1234567890abcd", SupportLeg.Live, "build-cred-1", null, new byte[] { 5, 4, 3 }, devKey, TrustedNowUnixSeconds: BaseNow),
            CancellationToken.None))
        {
            var hello = await receivedHelloTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var doc = JsonDocument.Parse(hello);
            Assert.Equal("host", doc.RootElement.GetProperty("role").GetString());
            Assert.Equal("ridlive_1234567890abcd", doc.RootElement.GetProperty("rid").GetString());
            Assert.True(AssistControlMessages.TryBase64UrlDecode(doc.RootElement.GetProperty("host_pop").GetString(), out var popSig));
            var expectedPreimage = DeviceSignatureContracts.BuildRelayHostPopMessage(sessionId, "ridlive_1234567890abcd", lastNonce);
            Assert.True(devKey.VerifyData(expectedPreimage, popSig));
        }
    }

    [Fact]
    public async Task HttpAssistApiClient_EnforcesHttpsNoRedirectsAnd128KiBResponseCap()
    {
        // Reject non-https base URL
        Assert.Throws<ArgumentException>(() => new HttpAssistApiClient("http://api.hellonexus.com"));

        // Enforce 128 KiB response cap (M4)
        var oversizeBody = new string('a', HttpAssistApiClient.MaxResponseBytes + 1024);
        using var oversizeHttp = new HttpClient(new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"challenge\":\"{oversizeBody}\",\"expires_at\":{BaseNow + 60}}}", Encoding.UTF8, "application/json"),
            }));
        using var oversizeClient = new HttpAssistApiClient("https://api.hellonexus.com", oversizeHttp);
        var ex = await Assert.ThrowsAsync<AssistApiException>(() =>
            oversizeClient.RequestOfferChallengeAsync("ibuypower", new string('a', 64), CancellationToken.None));
        Assert.Equal(502, ex.StatusCode);

        // Redirect (302) via HttpAssistApiClient's OWN default SocketsHttpHandler (AllowAutoRedirect = false) against a real HTTPS endpoint.
        var redirectTargetHits = 0;
        using var certKey = RSA.Create(2048);
        var certReq = new CertificateRequest("CN=127.0.0.1", certKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(System.Net.IPAddress.Loopback);
        certReq.CertificateExtensions.Add(san.Build());
        using var serverCert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(System.Net.IPAddress.Loopback, 0, lo => lo.UseHttps(serverCert));
        });
        await using var app = builder.Build();
        app.MapPost("/assist/offers/challenge", (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status302Found;
            ctx.Response.Headers.Location = "/redirected";
            return Task.CompletedTask;
        });
        app.Map("/redirected", (HttpContext ctx) =>
        {
            Interlocked.Increment(ref redirectTargetHits);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return ctx.Response.WriteAsync("{\"challenge\":\"AAAA\",\"expires_at\":9999999999}");
        });
        await app.StartAsync();
        var serverUri = new Uri(app.Urls.First());

        using var defaultHandlerClient = new HttpAssistApiClient(
            $"https://127.0.0.1:{serverUri.Port}",
            handler => handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true);
        var redEx = await Assert.ThrowsAsync<AssistApiException>(() =>
            defaultHandlerClient.RequestOfferChallengeAsync("ibuypower", new string('a', 64), CancellationToken.None));
        Assert.Equal(302, redEx.StatusCode);
        Assert.Equal(0, Volatile.Read(ref redirectTargetHits));

        // Valid challenge response round-trips cleanly
        var challenge = RandomNumberGenerator.GetBytes(32);
        using var okHttp = new HttpClient(new StubHttpHandler(req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/assist/offers/challenge", req.RequestUri!.AbsolutePath);
            var json = $"{{\"challenge\":\"{AssistControlMessages.Base64UrlEncode(challenge)}\",\"expires_at\":{BaseNow + 60}}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }));
        using var okClient = new HttpAssistApiClient("https://api.hellonexus.com", okHttp);
        var chResp = await okClient.RequestOfferChallengeAsync("ibuypower", new string('a', 64), CancellationToken.None);
        Assert.Equal(challenge, chResp.Challenge);
        Assert.Equal(BaseNow + 60, chResp.ExpiresAtUnixSeconds);
    }

    [Fact]
    public async Task SupportHttpDispatcher_EnforcesInvalidPathExport501Request413AdminLocalhostDenyRedactorAndConcurrency32()
    {
        using var authMgr = new SupportSessionManager();
        var sessionId = Guid.NewGuid().ToString("D");
        authMgr.ActivateViewOnly(sessionId);

        var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = 0;
        var maxObserved = 0;
        var all32Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<ISupportSessionState>(authMgr);
        builder.Services.AddSingleton<SupportHttpDispatcher>();
        await using var app = builder.Build();

        var dispatcher = app.Services.GetRequiredService<SupportHttpDispatcher>();
        app.Use(async (ctx, next) =>
        {
            if (!dispatcher.IsReady)
                dispatcher.SetPipeline(c => next(c));
            await next(ctx);
        });
        app.UseRouting();
        app.UseNexusPathAuth();

        app.MapGet("/admin/secret", () => Results.Ok()).RequireAdmin();
        app.MapGet("/local/only", () => Results.Ok()).LocalhostOnly();
        app.MapGet("/diagnostics/support-bundle/download", () => Results.Ok("bundle")).LocalhostOnly().SupportView();
        app.MapGet("/diagnostics/report.pdf", () => Results.Ok("pdf")).LocalhostOnly().SupportView();
        app.MapGet("/test/redacted-route", (HttpContext ctx) =>
        {
            var redacted = SupportResponseRedactor.Redact(ctx, new ListProfilesResponse
            {
                ForAccountId = "acct-secret-123",
                LibraryDecisionAccountId = "lib-secret-456",
            });
            return Results.Text(
                $"{{\"forAccountId\":\"{redacted.ForAccountId ?? ""}\",\"libAccountId\":\"{redacted.LibraryDecisionAccountId ?? ""}\"}}",
                "application/json");
        }).SupportView();
        app.MapGet("/test/slow", async () =>
        {
            var cur = Interlocked.Increment(ref inFlight);
            while (true)
            {
                var prev = Volatile.Read(ref maxObserved);
                if (cur <= prev || Interlocked.CompareExchange(ref maxObserved, cur, prev) == prev)
                    break;
            }
            if (cur == SupportHttpDispatcher.MaxConcurrentViewRequests)
                all32Entered.TrySetResult();
            await gateRelease.Task;
            Interlocked.Decrement(ref inFlight);
            return Results.Ok();
        }).SupportView();

        await app.StartAsync();
        var primeCtx = new DefaultHttpContext { RequestServices = app.Services };
        primeCtx.Request.Method = "GET";
        primeCtx.Request.Path = "/__prime__";
        primeCtx.Response.Body = Stream.Null;
        SupportSessionContext.AttachPrincipal(primeCtx, new SupportSessionPrincipal("prime", "prime", "prime"));
        await ((IApplicationBuilder)app).Build()(primeCtx);

        var principal = new SupportSessionPrincipal(sessionId, "ibuypower", "rep-1", GrantEpoch: 0);

        // 1. Invalid paths without leading '/' or with backslash/control chars return bounded 400 (H11)
        foreach (var badPath in new[] { "ping", "http://127.0.0.1/admin", "/a\\b", "/a\nb", "" })
        {
            var badOut = await dispatcher.DispatchAsync(new RelayHttpRequest { Id = 10, Method = "GET", Path = badPath }, principal, CancellationToken.None);
            Assert.Equal(400, badOut.Response.Status);
            Assert.Equal("{\"error\":\"invalid_path\"}", badOut.Response.Body);
        }

        // 2. Chunked export routes require DispatchChunkedExportAsync (never return 501) and emit export_start + export_chunk
        var bundleFrames = new List<byte[]>();
        var bundleExport = await dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 11, Method = "GET", Path = "/diagnostics/support-bundle/download" },
            principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxSupportBundleBytes,
            sendFrameAsync: (frame, _) => { bundleFrames.Add(frame); return Task.FromResult(true); },
            ct: CancellationToken.None);
        Assert.Equal(SupportExportOutcomeStatus.Completed, bundleExport.Status);
        Assert.Equal(2, bundleFrames.Count);
        var pdfFrames = new List<byte[]>();
        var pdfExport = await dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 12, Method = "GET", Path = "/diagnostics/report.pdf" },
            principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxDiagnosticsReportBytes,
            sendFrameAsync: (frame, _) => { pdfFrames.Add(frame); return Task.FromResult(true); },
            ct: CancellationToken.None);
        Assert.Equal(SupportExportOutcomeStatus.Completed, pdfExport.Status);
        Assert.Equal(2, pdfFrames.Count);

        // 3. Oversized request body returns 413 request_too_large
        var bigReqOut = await dispatcher.DispatchAsync(
            new RelayHttpRequest { Id = 13, Method = "POST", Path = "/test/redacted-route", Body = new string('x', SupportHttpDispatcher.MaxRequestBodyBytes + 1) },
            principal,
            CancellationToken.None);
        Assert.Equal(413, bigReqOut.Response.Status);
        Assert.Equal("{\"error\":\"request_too_large\"}", bigReqOut.Response.Body);

        // 4. RequireAdmin and LocalhostOnly denied with 403
        var adminOut = await dispatcher.DispatchAsync(new RelayHttpRequest { Id = 14, Method = "GET", Path = "/admin/secret" }, principal, CancellationToken.None);
        Assert.Equal(403, adminOut.Response.Status);
        var localOut = await dispatcher.DispatchAsync(new RelayHttpRequest { Id = 15, Method = "GET", Path = "/local/only" }, principal, CancellationToken.None);
        Assert.Equal(403, localOut.Response.Status);

        // 5. Real SupportResponseRedactor integration triggers via SupportSessionPrincipal
        var redOut = await dispatcher.DispatchAsync(new RelayHttpRequest { Id = 16, Method = "GET", Path = "/test/redacted-route" }, principal, CancellationToken.None);
        Assert.Equal(200, redOut.Response.Status);
        Assert.DoesNotContain("acct-secret-123", redOut.Response.Body);
        Assert.DoesNotContain("lib-secret-456", redOut.Response.Body);

        // 6. MaxConcurrentViewRequests = 32 enforced
        var tasks = new Task<SupportDispatchOutcome>[SupportHttpDispatcher.MaxConcurrentViewRequests + 4];
        for (var i = 0; i < tasks.Length; i++)
            tasks[i] = dispatcher.DispatchAsync(new RelayHttpRequest { Id = 100 + i, Method = "GET", Path = "/test/slow" }, principal, CancellationToken.None);

        await all32Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.Equal(SupportHttpDispatcher.MaxConcurrentViewRequests, Volatile.Read(ref maxObserved));

        gateRelease.TrySetResult();
        var outcomes = await Task.WhenAll(tasks);
        Assert.All(outcomes, o => Assert.Equal(200, o.Response.Status));
    }

    [Fact]
    public async Task SupportLiveWebSocketAdapter_FailsClosedOnOversizeBuffersFragmentsAndEnforcesActiveGate()
    {
        var sendKey = RandomNumberGenerator.GetBytes(32);
        var recvKey = RandomNumberGenerator.GetBytes(32);
        var sessionId = Guid.NewGuid().ToString("D");
        var sentFrames = new List<byte[]>();
        var relayConn = new RecordingRelayConnection(sentFrames);
        using var hostAead = new SupportAeadChannel(sendKey, recvKey, sessionId, SupportLeg.Live, SupportDirection.HostToClient, 0);
        using var clientAead = new SupportAeadChannel(recvKey, sendKey, sessionId, SupportLeg.Live, SupportDirection.ClientToHost, 0);

        string? transportError = null;
        string? termReason = null;
        var gateAllowed = true;
        var adapter = new SupportLiveWebSocketAdapter(
            relayConn,
            hostAead,
            err => transportError = err,
            validateActiveGate: () => gateAllowed ? (true, null) : (false, "lease_expired"),
            onTerminate: r => termReason = r);

        // 1. Fragmented message (endOfMessage: false then true) is assembled and sealed as ONE frame (H7).
        await adapter.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes("hello ")), WebSocketMessageType.Text, endOfMessage: false, CancellationToken.None);
        Assert.Empty(sentFrames);
        await adapter.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes("world")), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        Assert.Single(sentFrames);
        Assert.Equal("hello world", Encoding.UTF8.GetString(clientAead.Open(sentFrames[0])));

        // 2. Oversized frame fails closed (triggers transport error and throws WebSocketException, H7).
        var oversize = new byte[SupportAeadChannel.MaxFramePlaintextBytes + 1];
        await Assert.ThrowsAsync<WebSocketException>(() =>
            adapter.SendAsync(new ArraySegment<byte>(oversize), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None));
        Assert.Equal("rid_live_oversize", transportError);

        // 3. Expired active gate drops frame, triggers termination, and throws WebSocketException (H6).
        gateAllowed = false;
        await Assert.ThrowsAsync<WebSocketException>(() =>
            adapter.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes("blocked")), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None));
        Assert.Equal("lease_expired", termReason);
        Assert.Single(sentFrames); // Still only the 1 valid frame was sent!
    }

    private BrandDirectoryService CreateBrandDirectoryService(ECDsa dirKey, ECDsa apiKey, string apiKid)
    {
        var dirSpki = dirKey.ExportSubjectPublicKeyInfo();
        var apiSpki = apiKey.ExportSubjectPublicKeyInfo();
        var rootKeys = new PinnedKeySet([
            new PinnedKeyEntry("dir-root-1", dirSpki, BaseNow - 3600, BaseNow + 86400, [AssistKeyPurposes.BrandDirectory]),
        ]);
        var svc = new BrandDirectoryService(rootKeys, pinnedMinVersion: 1, protectedDataRoot: _tempRoot);
        var json = $$"""
        {
          "version": 1,
          "issued_at": {{BaseNow - 60}},
          "expires_at": {{BaseNow + 86400}},
          "global_kill_switch": false,
          "relay_allowlist": ["{{ValidRelayUrl}}"],
          "api_keys": [
            {
              "kid": "{{apiKid}}",
              "spki_der": "{{AssistControlMessages.Base64UrlEncode(apiSpki)}}",
              "not_before": {{BaseNow - 60}},
              "not_after": {{BaseNow + 86400}},
              "purposes": ["rep_cred", "lease", "host_ticket", "revoke"]
            }
          ],
          "revoked_api_kids": [],
          "console_bundles": {
            "min_security_version": 1,
            "allowed_bundles": [
              {
                "web_commit": "{{ValidWebCommit}}",
                "security_version": 1,
                "bundle_integrity_digest": "sha384-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
              }
            ],
            "revoked_web_commits": []
          },
          "brands": [
            {
              "brand_id": "ibuypower",
              "brand_name": "iBUYPOWER",
              "status": "active",
              "entry_point_app_ids": ["com.ibuypower.control"],
              "pc_proof": {
                "min_level": 1,
                "smbios_manufacturers": ["iBUYPOWER"],
                "attestation_pubkeys": []
              },
              "session_policy": {
                "default_duration_min": 60,
                "max_duration_min": 120,
                "allowed_change_groups": ["lighting", "cooling"]
              }
            }
          ]
        }
        """;
        var env = SignEnvelope(dirKey, "dir-root-1", AssistDomainSeparators.BrandDirectory, json);
        var applied = svc.ApplySignedDirectory(env, BaseNow);
        Assert.True(applied.IsValid, applied.Error);
        return svc;
    }

    private static byte[] SignEnvelope(ECDsa key, string kid, string domainSep, string payloadJson)
    {
        return SignedEnvelope.Create(
            domainSep,
            kid,
            Encoding.UTF8.GetBytes(payloadJson),
            sigInput => key.SignData(sigInput.Span, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    private sealed class TestDeviceKey : IDeviceIdentityKey
    {
        private readonly ECDsa _ecdsa;
        private readonly byte[] _spki;
        private readonly byte[] _fp;

        public TestDeviceKey(ECDsa ecdsa)
        {
            _ecdsa = ecdsa;
            _spki = ecdsa.ExportSubjectPublicKeyInfo();
            _fp = SHA256.HashData(_spki);
        }

        public ReadOnlyMemory<byte> PublicKeySpkiDer => _spki;
        public ReadOnlyMemory<byte> Fingerprint => _fp;
        public string FingerprintHex => Convert.ToHexStringLower(_fp);
        public DeviceKeyStorageBackend StorageBackend => DeviceKeyStorageBackend.Ephemeral;
        public string ProviderName => "Test";
        public bool IsHardwareBacked => false;
        public bool IsExportable => false;

        public byte[] SignData(ReadOnlySpan<byte> data) =>
            _ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        public bool VerifyData(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature) =>
            _ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private sealed class FixedClock : IAssistClock
    {
        private readonly long _unixSec;
        public FixedClock(long unixSec) => _unixSec = unixSec;
        public ulong MonotonicNowMs => 1_000_000UL;
        public long MonotonicNowSeconds => 1000L;
        public long UtcNowUnixSeconds => _unixSec;
        public ulong UtcNowUnixMs => (ulong)_unixSec * 1000UL;
        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }

    private sealed class RecordingRelayConnection : ISupportRelayConnection
    {
        private readonly List<byte[]> _sent;
        public RecordingRelayConnection(List<byte[]> sent) => _sent = sent;
        public string Rid => "ridlive_1234567890abcd";
        public SupportLeg Leg => SupportLeg.Live;
        public bool IsOpen => true;
        public Task SendBinaryAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
        {
            _sent.Add(frame.ToArray());
            return Task.CompletedTask;
        }
        public Task<RelayIncomingFrame> ReceiveAsync(CancellationToken ct) =>
            Task.FromResult(new RelayIncomingFrame(RelayFrameKind.Close, Array.Empty<byte>(), 1000, "closed"));
        public Task CloseAsync(int closeStatus = 1000, string reason = "closed", CancellationToken ct = default) => Task.CompletedTask;
        public void Abort() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
