using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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
        for (var i = 0; i < 64; i++)
        {
            var prs = SupportCodeGenerator.GenerateSecretPrsBytes();
            Assert.True(SupportCodeGenerator.IsValidSecretPrs(prs));
            CryptographicOperations.ZeroMemory(prs);
        }
    }

    [Fact]
    public void DeviceSignatureContracts_OfferCancelAndBurn_MatchSpecPreimages()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = new TestDeviceKey(ecdsa);
        var sessionId = Guid.NewGuid().ToString("D");
        var challenge = RandomNumberGenerator.GetBytes(32);

        var cancelMsg = DeviceSignatureContracts.BuildOfferCancelMessage(sessionId, key.Fingerprint.Span, challenge);
        var cancelSig = DeviceSignatureContracts.SignOfferCancel(key, sessionId, challenge);
        Assert.True(key.VerifyData(cancelMsg, cancelSig));
        Assert.StartsWith("nexus-assist-offer-cancel-v3", Encoding.ASCII.GetString(cancelMsg, 0, 28));

        var burnMsg = DeviceSignatureContracts.BuildOfferBurnMessage(sessionId, key.Fingerprint.Span, challenge);
        var burnSig = DeviceSignatureContracts.SignOfferBurn(key, sessionId, challenge);
        Assert.True(key.VerifyData(burnMsg, burnSig));
        Assert.StartsWith("nexus-assist-offer-burn-v3", Encoding.ASCII.GetString(burnMsg, 0, 26));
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
              "spki_der": "{{Convert.ToBase64String(apiSpki)}}",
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
}
