using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Session;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistEnvelopeAndDirectoryTests : IDisposable
{
    private const long BaseNow = 1_790_000_000L;
    private readonly string _tempRoot;

    public AssistEnvelopeAndDirectoryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "nexus-assist-dir-tests-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_tempRoot))
                System.IO.Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup failures.
        }
    }

    private static (ECDsa Key, PinnedKeyEntry Entry) CreateKey(
        string kid,
        string[] purposes,
        long notBefore = BaseNow - 3600,
        long notAfter = BaseNow + 86_400)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = key.ExportSubjectPublicKeyInfo();
        var entry = new PinnedKeyEntry(kid, spki, notBefore, notAfter, purposes);
        return (key, entry);
    }

    private static string BuildDirectoryPayloadJson(
        ulong version,
        long issuedAt,
        long expiresAt,
        bool globalKillSwitch,
        string apiKid,
        byte[] apiSpkiDer,
        string[]? revokedApiKids = null,
        string brandStatus = "active",
        int defaultDurationMin = 60,
        int maxDurationMin = 120,
        string relayUrl = "wss://relay.hellonexus.com:443/ws/support")
    {
        var revokedJson = revokedApiKids is { Length: > 0 }
            ? "\"" + string.Join("\",\"", revokedApiKids) + "\""
            : string.Empty;

        var apiSpkiB64 = AssistControlMessages.Base64UrlEncode(apiSpkiDer);
        var commit = "0123456789abcdef0123456789abcdef01234567";

        return $$"""
        {
          "version": {{version}},
          "issued_at": {{issuedAt}},
          "expires_at": {{expiresAt}},
          "global_kill_switch": {{(globalKillSwitch ? "true" : "false")}},
          "relay_allowlist": ["{{relayUrl}}"],
          "api_keys": [
            {
              "kid": "{{apiKid}}",
              "spki_der": "{{apiSpkiB64}}",
              "not_before": {{issuedAt - 60}},
              "not_after": {{expiresAt + 60}},
              "purposes": ["rep_cred", "lease", "host_ticket", "revoke"]
            }
          ],
          "revoked_api_kids": [{{revokedJson}}],
          "console_bundles": {
            "min_security_version": 1,
            "allowed_bundles": [
              {
                "web_commit": "{{commit}}",
                "security_version": 1,
                "bundle_integrity_digest": "sha384-testdigest"
              }
            ],
            "revoked_web_commits": []
          },
          "brands": [
            {
              "brand_id": "ibuypower",
              "brand_name": "iBUYPOWER Support",
              "status": "{{brandStatus}}",
              "entry_point_app_ids": ["com.ibuypower.control"],
              "pc_proof": {
                "min_level": 1,
                "smbios_manufacturers": ["iBUYPOWER"],
                "attestation_pubkeys": []
              },
              "session_policy": {
                "default_duration_min": {{defaultDurationMin}},
                "max_duration_min": {{maxDurationMin}},
                "allowed_change_groups": ["lighting", "cooling"]
              }
            }
          ]
        }
        """;
    }

    [Fact]
    public void SignedEnvelope_VerifiesValidEnvelope_AndRejectsBadSigWrongKidRevokedDomainTrailingAndNotBefore()
    {
        var (key, entry) = CreateKey("api-p256-2026-01", [AssistKeyPurposes.Lease]);
        using (key)
        {
            var keySet = new PinnedKeySet([entry]);
            var payload = Encoding.UTF8.GetBytes("{\"v\":3,\"seq\":1}");
            var envelope = SignedEnvelope.Create(AssistDomainSeparators.Lease, entry.Kid, payload, key);

            var ok = SignedEnvelope.Verify(envelope, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow);
            Assert.True(ok.IsValid);
            Assert.Equal(entry.Kid, ok.Envelope!.Value.Kid);
            Assert.Equal(payload, ok.Envelope!.Value.Payload.ToArray());

            // Bad signature (flip last byte).
            var badSig = (byte[])envelope.Clone();
            badSig[^1] ^= 0xFF;
            Assert.Equal(EnvelopeVerificationFailure.InvalidSignature,
                SignedEnvelope.Verify(badSig, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);

            // Wrong domain separator.
            Assert.Equal(EnvelopeVerificationFailure.InvalidSignature,
                SignedEnvelope.Verify(envelope, AssistDomainSeparators.RepCredential, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);

            // Wrong purpose.
            Assert.Equal(EnvelopeVerificationFailure.PurposeMismatch,
                SignedEnvelope.Verify(envelope, AssistDomainSeparators.Lease, AssistKeyPurposes.RepCred, keySet, BaseNow).Failure);

            // Wrong kid (not in keyset).
            Assert.Equal(EnvelopeVerificationFailure.UnknownKid,
                SignedEnvelope.Verify(envelope, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, PinnedKeySet.Empty, BaseNow).Failure);

            // Revoked kid overrides active key.
            var revokedSet = new PinnedKeySet([entry], [entry.Kid]);
            Assert.Equal(EnvelopeVerificationFailure.RevokedKid,
                SignedEnvelope.Verify(envelope, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, revokedSet, BaseNow).Failure);

            // Key outside validity window (both not_before and not_after).
            Assert.Equal(EnvelopeVerificationFailure.KeyOutsideValidityWindow,
                SignedEnvelope.Verify(envelope, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, entry.NotBeforeUnixSeconds - 1).Failure);
            Assert.Equal(EnvelopeVerificationFailure.KeyOutsideValidityWindow,
                SignedEnvelope.Verify(envelope, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, entry.NotAfterUnixSeconds + 1).Failure);

            // Trailing bytes rejected.
            var withTrailing = new byte[envelope.Length + 1];
            envelope.CopyTo(withTrailing, 0);
            Assert.Equal(EnvelopeVerificationFailure.TrailingBytes,
                SignedEnvelope.Verify(withTrailing, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);

            // VerifyWithSpki direct positive and negative tests.
            Assert.True(SignedEnvelope.VerifyWithSpki(envelope, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).IsValid);
            Assert.Equal(EnvelopeVerificationFailure.UnknownKid,
                SignedEnvelope.VerifyWithSpki(envelope, AssistDomainSeparators.Lease, entry.SpkiDer.Span, "wrong-kid").Failure);
            Assert.Equal(EnvelopeVerificationFailure.InvalidFormat,
                SignedEnvelope.VerifyWithSpki(envelope, AssistDomainSeparators.Lease, new byte[10], entry.Kid).Failure);
            Assert.Equal(EnvelopeVerificationFailure.InvalidSignature,
                SignedEnvelope.VerifyWithSpki(badSig, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);
        }
    }

    [Fact]
    public void SignedEnvelope_RejectsInvalidKidBoundsPayloadBoundsAndTruncatedFrames()
    {
        var (key, entry) = CreateKey("k", [AssistKeyPurposes.Lease]);
        using (key)
        {
            var keySet = new PinnedKeySet([entry]);

            // Truncated < 69 bytes.
            Assert.Equal(EnvelopeVerificationFailure.InvalidFormat,
                SignedEnvelope.Verify(new byte[68], AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);

            // kid length 0.
            var zeroKid = new byte[70];
            zeroKid[0] = 0;
            Assert.Equal(EnvelopeVerificationFailure.InvalidKid,
                SignedEnvelope.Verify(zeroKid, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);

            // kid length > 64.
            var longKid = new byte[140];
            longKid[0] = 65;
            Assert.Equal(EnvelopeVerificationFailure.InvalidKid,
                SignedEnvelope.Verify(longKid, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);

            // kid with NUL byte and non-ASCII byte.
            var nulKid = new byte[72];
            nulKid[0] = 2;
            nulKid[1] = (byte)'a';
            nulKid[2] = 0x00;
            Assert.Equal(EnvelopeVerificationFailure.InvalidKid,
                SignedEnvelope.Verify(nulKid, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);

            var nonAsciiKid = new byte[72];
            nonAsciiKid[0] = 2;
            nonAsciiKid[1] = (byte)'a';
            nonAsciiKid[2] = 0x80;
            Assert.Equal(EnvelopeVerificationFailure.InvalidKid,
                SignedEnvelope.Verify(nonAsciiKid, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);

            // payload length 0 and > 65000.
            var zeroPayload = new byte[70];
            zeroPayload[0] = 1;
            zeroPayload[1] = (byte)'k';
            zeroPayload[2] = 0x00;
            zeroPayload[3] = 0x00;
            Assert.Equal(EnvelopeVerificationFailure.InvalidPayloadBounds,
                SignedEnvelope.Verify(zeroPayload, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);

            var hugePayload = new byte[70];
            hugePayload[0] = 1;
            hugePayload[1] = (byte)'k';
            hugePayload[2] = 0xFE; // 65024 > 65000
            hugePayload[3] = 0x00;
            Assert.Equal(EnvelopeVerificationFailure.InvalidPayloadBounds,
                SignedEnvelope.Verify(hugePayload, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);

            // Truncated mid-payload / mid-signature.
            var valid = SignedEnvelope.Create(AssistDomainSeparators.Lease, "k", Encoding.UTF8.GetBytes("{\"ok\":true}"), key);
            Assert.Equal(EnvelopeVerificationFailure.InvalidFormat,
                SignedEnvelope.Verify(valid.AsSpan(0, valid.Length - 1), AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);
            Assert.Equal(EnvelopeVerificationFailure.InvalidFormat,
                SignedEnvelope.Verify(valid.AsSpan(0, 70), AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow).Failure);
        }
    }

    [Fact]
    public void StrictJsonReader_RejectsAllMalformedFormsAndValidatesHelpers()
    {
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("   \t\r\n  "), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"a\":1,\"a\":2}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"nested\":{\"k\":1,\"k\":2}}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("/* comment */{}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"a\":1,}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{}{}"), out _));

        var withBom = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}' };
        Assert.False(StrictJsonReader.ValidateStructure(withBom, out _));
        Assert.False(StrictJsonReader.ValidateStructure(new byte[] { (byte)'{', 0xFF, (byte)'}' }, out _));

        // Float, exponent float, positive unsafe int, negative unsafe int (-2^53).
        foreach (var badNum in new[] { "12.0", "1e5", "1E2", "9007199254740992", "-9007199254740992" })
        {
            var r = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(badNum), StrictJsonReader.StrictOptions);
            Assert.True(r.Read());
            Assert.False(StrictJsonReader.TryReadSafeInt64(ref r, out _));
        }

        // Helpers: IsLowercaseHex, IsCanonicalUuid, SanitizeDisplayText.
        Assert.True(StrictJsonReader.IsLowercaseHex("0123456789abcdef", 16));
        Assert.False(StrictJsonReader.IsLowercaseHex("0123456789ABCDEF", 16));
        Assert.False(StrictJsonReader.IsLowercaseHex("0123456789abcdeg", 16));
        Assert.False(StrictJsonReader.IsLowercaseHex("0123", 16));

        Assert.True(StrictJsonReader.IsCanonicalUuid("550e8400-e29b-41d4-a716-446655440000"));
        Assert.False(StrictJsonReader.IsCanonicalUuid("550E8400-e29b-41d4-a716-446655440000"));
        Assert.False(StrictJsonReader.IsCanonicalUuid("550e8400e29b41d4a716446655440000"));

        // Strip Cc (control) and Cf (bidi RLO \u202E) and enforce maxLength.
        var sanitized = StrictJsonReader.SanitizeDisplayText("  iBUY\u202EPOWER\u0007 Support  ", maxLength: 16);
        Assert.Equal("iBUYPOWER Supp", sanitized);
    }

    [Fact]
    public void RelayEndpoint_RejectsControlCharsBackslashesTrailingDotLocalhostDotSegmentsAndPercentEncoding()
    {
        Assert.True(RelayEndpoint.TryParseStrictWss("wss://relay.hellonexus.com:443/ws/support", out var ok));
        Assert.Equal("relay.hellonexus.com", ok.Host);
        Assert.Equal(443, ok.Port);
        Assert.Equal("/ws/support", ok.Path);

        foreach (var badUrl in new[]
        {
            "ws://relay.hellonexus.com:443/ws/support",
            "wss://127.0.0.1:443/ws/support",
            "wss://[::1]:443/ws/support",
            "wss://localhost:443/ws/support",
            "wss://localhost.:443/ws/support",
            "wss://sub.localhost:443/ws/support",
            "wss://sub.localhost.:443/ws/support",
            "wss://relay.hellonexus.com:443/ws/support?q=1",
            "wss://relay.hellonexus.com:443/ws/support#frag",
            "wss://user:pass@relay.hellonexus.com:443/ws/support",
            "wss://relay.hellonexus.com\r\n:443/ws/support",
            "wss://relay.hellonexus.com\t:443/ws/support",
            "wss://relay.hellonexus.com\\ws\\support",
            "wss://relay.hellonexus.com:443/ws/../support",
            "wss://relay.hellonexus.com:443/ws/./support",
            "wss://relay.hellonexus.com:443/ws/%2e%2e/support",
            "wss://relay.hellonexus.com:443",
        })
        {
            Assert.False(RelayEndpoint.TryParseStrictWss(badUrl, out _), $"Expected rejection for '{badUrl}'");
        }
    }

    [Fact]
    public void BrandDirectory_VerifiesDelegatesAndEnforcesFreshnessExpiryRollbackRevocationAndCorruptState()
    {
        var (dirKey, dirEntry) = CreateKey("dir-root-2026-01", [AssistKeyPurposes.BrandDirectory]);
        var (apiKey, apiEntry) = CreateKey("api-p256-2026-01", [AssistKeyPurposes.Lease, AssistKeyPurposes.RepCred]);
        var (bootstrapKey, bootstrapEntry) = CreateKey("api-boot-2026-00", [AssistKeyPurposes.Lease]);

        using (dirKey)
        using (apiKey)
        using (bootstrapKey)
        {
            var dirKeySet = new PinnedKeySet([dirEntry]);
            var svc = new BrandDirectoryService(
                directoryRootKeys: dirKeySet,
                pinnedMinVersion: 2,
                bootstrapApiKeys: [bootstrapEntry],
                protectedDataRoot: _tempRoot);

            // Empty directory fails closed (including VerifyApiEnvelope).
            Assert.False(svc.TryGetActiveDirectory(BaseNow, out _, out var missingFailure));
            Assert.Equal(BrandDirectoryFailure.MissingDirectory, missingFailure);
            var leasePayload = Encoding.UTF8.GetBytes("{\"v\":3}");
            var validLeaseEnv = SignedEnvelope.Create(AssistDomainSeparators.Lease, apiEntry.Kid, leasePayload, apiKey);
            Assert.False(svc.VerifyApiEnvelope(validLeaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow).IsValid);

            // Version below pinned_min_version fails.
            var v1Payload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(1, BaseNow - 60, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var v1Env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v1Payload, dirKey);
            Assert.Equal(BrandDirectoryFailure.VersionBelowFloor, svc.ApplySignedDirectory(v1Env, BaseNow).Failure);

            // issued_at > trusted_now + 30 rejected (NotYetValid).
            var futurePayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(2, BaseNow + 31, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var futureEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, futurePayload, dirKey);
            Assert.Equal(BrandDirectoryFailure.NotYetValid, svc.ApplySignedDirectory(futureEnv, BaseNow).Failure);

            // expires_at <= issued_at rejected.
            var invertedPayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(2, BaseNow, BaseNow, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var invertedEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, invertedPayload, dirKey);
            Assert.Equal(BrandDirectoryFailure.InvalidValidityWindow, svc.ApplySignedDirectory(invertedEnv, BaseNow).Failure);

            // expires_at == trusted_now boundary rejected as Expired.
            var exactExpiryPayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(2, BaseNow - 60, BaseNow, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var exactExpiryEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, exactExpiryPayload, dirKey);
            Assert.Equal(BrandDirectoryFailure.Expired, svc.ApplySignedDirectory(exactExpiryEnv, BaseNow).Failure);

            // Wrong domain separator fails BEFORE JSON parsing.
            var wrongDomainEnv = SignedEnvelope.Create(AssistDomainSeparators.Lease, dirEntry.Kid, v1Payload, dirKey);
            Assert.Equal(BrandDirectoryFailure.InvalidEnvelope, svc.ApplySignedDirectory(wrongDomainEnv, BaseNow).Failure);

            // Bad signature with malformed JSON fails as InvalidEnvelope (verify before parse).
            var badSigEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes("{not-valid-json"), dirKey);
            badSigEnv[^1] ^= 0x01;
            Assert.Equal(BrandDirectoryFailure.InvalidEnvelope, svc.ApplySignedDirectory(badSigEnv, BaseNow).Failure);

            // Stale (> 30 days lifetime) rejected.
            var stalePayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(2, BaseNow - 60, BaseNow - 60 + BrandDirectory.MaxLifetimeSeconds + 1, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var staleEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, stalePayload, dirKey);
            Assert.Equal(BrandDirectoryFailure.InvalidValidityWindow, svc.ApplySignedDirectory(staleEnv, BaseNow).Failure);

            // Valid v2 accepted, revoking bootstrap API key.
            var v2Payload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(
                version: 2, issuedAt: BaseNow - 60, expiresAt: BaseNow + 3600, globalKillSwitch: false,
                apiKid: apiEntry.Kid, apiSpkiDer: apiEntry.SpkiDer.ToArray(), revokedApiKids: [bootstrapEntry.Kid]));
            var v2Env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v2Payload, dirKey);
            Assert.True(svc.ApplySignedDirectory(v2Env, BaseNow).IsValid);
            Assert.Equal(2UL, svc.HighWaterVersion);

            // Idempotent same-version reload succeeds.
            Assert.True(svc.ApplySignedDirectory(v2Env, BaseNow).IsValid);

            // Checked overflow in TryGetActiveDirectory does not throw.
            Assert.False(svc.TryGetActiveDirectory(long.MaxValue, out _, out var overflowFail));
            Assert.Equal(BrandDirectoryFailure.NotYetValid, overflowFail);

            // Active brand, unknown app, and wrong relay port/path.
            Assert.True(svc.TryFindActiveBrandForApp("com.ibuypower.control", BaseNow, out var brand, out _));
            Assert.Equal("ibuypower", brand!.BrandId);
            Assert.False(svc.TryFindActiveBrandForApp("com.unknown.app", BaseNow, out _, out var notFoundFail));
            Assert.Equal(BrandDirectoryFailure.BrandNotFound, notFoundFail);
            Assert.True(svc.IsAllowedRelayUrl("wss://relay.hellonexus.com:443/ws/support", BaseNow));
            Assert.True(svc.IsAllowedRelayUrl("wss://relay.hellonexus.com/ws/support", BaseNow));
            Assert.False(svc.IsAllowedRelayUrl("wss://relay.hellonexus.com:8443/ws/support", BaseNow));
            Assert.False(svc.IsAllowedRelayUrl("wss://relay.hellonexus.com:443/ws/other", BaseNow));

            // K_api delegation works for active api key and rejects revoked bootstrap key.
            Assert.True(svc.VerifyApiEnvelope(validLeaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow).IsValid);
            var revokedLeaseEnv = SignedEnvelope.Create(AssistDomainSeparators.Lease, bootstrapEntry.Kid, leasePayload, bootstrapKey);
            Assert.Equal(EnvelopeVerificationFailure.RevokedKid,
                svc.VerifyApiEnvelope(revokedLeaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow).Failure);

            // Same version with conflicting digest rejected.
            var v2ConflictPayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(2, BaseNow - 50, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var v2ConflictEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v2ConflictPayload, dirKey);
            Assert.Equal(BrandDirectoryFailure.SameVersionDigestConflict, svc.ApplySignedDirectory(v2ConflictEnv, BaseNow).Failure);

            // Expiry at trusted_now fails closed (including VerifyApiEnvelope).
            Assert.False(svc.TryGetActiveDirectory(BaseNow + 3600, out _, out var expFail));
            Assert.Equal(BrandDirectoryFailure.Expired, expFail);
            Assert.False(svc.VerifyApiEnvelope(validLeaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow + 3600).IsValid);

            // Persisted anti-rollback survives a new BrandDirectoryService instance.
            var svcReloaded = new BrandDirectoryService(dirKeySet, pinnedMinVersion: 1, protectedDataRoot: _tempRoot);
            Assert.Equal(2UL, svcReloaded.HighWaterVersion);
            Assert.Equal(BrandDirectoryFailure.VersionRollback, svcReloaded.ApplySignedDirectory(v1Env, BaseNow).Failure);

            // Suspended brand check + Global kill switch fails closed (including VerifyApiEnvelope).
            var v3SuspendedPayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(
                3, BaseNow, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray(), brandStatus: "suspended"));
            Assert.True(svcReloaded.ApplySignedDirectory(
                SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v3SuspendedPayload, dirKey), BaseNow).IsValid);
            Assert.False(svcReloaded.TryFindActiveBrandForApp("com.ibuypower.control", BaseNow, out _, out var suspFail));
            Assert.Equal(BrandDirectoryFailure.BrandSuspended, suspFail);

            var v4KillPayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(
                4, BaseNow, BaseNow + 3600, true, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            Assert.True(svcReloaded.ApplySignedDirectory(
                SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v4KillPayload, dirKey), BaseNow).IsValid);
            Assert.False(svcReloaded.TryGetActiveDirectory(BaseNow, out _, out var killFail));
            Assert.Equal(BrandDirectoryFailure.GlobalKillSwitchActive, killFail);
            Assert.False(svcReloaded.VerifyApiEnvelope(validLeaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow).IsValid);

            // A corrupt brand-directory-state.json is moved aside and the directory refetched; it does not disable Remote Assist for good.
            var statePath = Path.Combine(_tempRoot, "assist", "brand-directory-state.json");
            File.WriteAllText(statePath, "{corrupt-state");
            var svcCorrupt = new BrandDirectoryService(dirKeySet, pinnedMinVersion: 1, protectedDataRoot: _tempRoot);
            Assert.False(svcCorrupt.IsPersistedStateCorrupt);
            Assert.False(File.Exists(statePath));
            Assert.True(File.Exists(Path.Combine(_tempRoot, "assist", "brand-directory-state.corrupt")));
            Assert.False(svcCorrupt.TryGetActiveDirectory(BaseNow, out _, out var corruptGetFail));
            Assert.Equal(BrandDirectoryFailure.MissingDirectory, corruptGetFail);
            var v5Payload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(5, BaseNow, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var v5Env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v5Payload, dirKey);
            Assert.True(svcCorrupt.ApplySignedDirectory(v5Env, BaseNow).IsValid);
            Assert.True(svcCorrupt.TryGetActiveDirectory(BaseNow, out _, out _));

            // The last verified directory is reloaded at boot without a fetch.
            var svcBoot = new BrandDirectoryService(dirKeySet, pinnedMinVersion: 1, protectedDataRoot: _tempRoot, bootNowUnixSeconds: () => BaseNow);
            Assert.Equal(5UL, svcBoot.HighWaterVersion);
            Assert.True(svcBoot.TryGetActiveDirectory(BaseNow, out var bootDir, out _));
            Assert.Equal(5UL, bootDir!.Version);
            Assert.False(svcBoot.TryGetActiveDirectory(BaseNow + 3600, out _, out var bootExpired));
            Assert.Equal(BrandDirectoryFailure.Expired, bootExpired);

            // A tampered persisted envelope is ignored (the version floor stays) instead of trusted.
            File.WriteAllText(statePath, File.ReadAllText(statePath).Replace("\"envelope_b64\":\"", "\"envelope_b64\":\"AAAA", StringComparison.Ordinal));
            var svcTampered = new BrandDirectoryService(dirKeySet, pinnedMinVersion: 1, protectedDataRoot: _tempRoot, bootNowUnixSeconds: () => BaseNow);
            Assert.Equal(5UL, svcTampered.HighWaterVersion);
            Assert.False(svcTampered.TryGetActiveDirectory(BaseNow, out _, out var tamperedFail));
            Assert.Equal(BrandDirectoryFailure.MissingDirectory, tamperedFail);

            // A state file that cannot be read (an I/O error, not a parse failure) is never moved aside: it fails
            // closed, keeps the anti-rollback floor on disk, and is read again on the next call.
            File.Delete(Path.Combine(_tempRoot, "assist", "brand-directory-state.corrupt"));
            BrandDirectoryService svcLocked;
            using (new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                svcLocked = new BrandDirectoryService(dirKeySet, pinnedMinVersion: 1, protectedDataRoot: _tempRoot, bootNowUnixSeconds: () => BaseNow);
                Assert.True(svcLocked.IsPersistedStateCorrupt);
                Assert.Equal(BrandDirectoryFailure.PersistenceFailed, svcLocked.ApplySignedDirectory(v5Env, BaseNow).Failure);
            }
            Assert.False(File.Exists(Path.Combine(_tempRoot, "assist", "brand-directory-state.corrupt")));
            Assert.True(File.Exists(statePath));
            Assert.False(svcLocked.IsPersistedStateCorrupt);
            Assert.Equal(5UL, svcLocked.HighWaterVersion);
            Assert.Equal(BrandDirectoryFailure.VersionRollback, svcLocked.ApplySignedDirectory(v1Env, BaseNow).Failure);
        }
    }

    [Fact]
    public void BrandDirectory_RejectsInvalidSchemaVariantsAndOverridesBootstrapKid()
    {
        var (dirKey, dirEntry) = CreateKey("dir-root-2026-01", [AssistKeyPurposes.BrandDirectory]);
        var (apiKey, apiEntry) = CreateKey("api-shared-kid", [AssistKeyPurposes.Lease]);
        var (bootstrapKey, bootstrapEntry) = CreateKey("api-shared-kid", [AssistKeyPurposes.Lease]);
        using (dirKey)
        using (apiKey)
        using (bootstrapKey)
        {
            var svc = new BrandDirectoryService(
                new PinnedKeySet([dirEntry]),
                pinnedMinVersion: 1,
                bootstrapApiKeys: [bootstrapEntry],
                protectedDataRoot: _tempRoot);

            // Session policy bounds: default > max, default < 1, max > 120.
            foreach (var (defMin, maxMin) in new[] { (90, 60), (0, 60), (60, 121) })
            {
                var p = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(1, BaseNow - 60, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray(), defaultDurationMin: defMin, maxDurationMin: maxMin));
                var env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, p, dirKey);
                Assert.Equal(BrandDirectoryFailure.InvalidSchema, svc.ApplySignedDirectory(env, BaseNow).Failure);
            }

            // Invalid api_keys: brand_dir purpose disallowed in api_keys.
            var validJson = BuildDirectoryPayloadJson(1, BaseNow - 60, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray());
            var badPurposeJson = validJson.Replace("\"rep_cred\", \"lease\", \"host_ticket\", \"revoke\"", "\"brand_dir\"", StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(badPurposeJson), dirKey), BaseNow).Failure);

            // Invalid api_keys: not_after < not_before.
            var badWindowJson = validJson.Replace($"\"not_after\": {BaseNow + 3600 + 60}", $"\"not_after\": {BaseNow - 121}", StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(badWindowJson), dirKey), BaseNow).Failure);

            // Invalid console_bundles: bad web_commit length.
            var badBundleJson = validJson.Replace("0123456789abcdef0123456789abcdef01234567", "short", StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(badBundleJson), dirKey), BaseNow).Failure);

            // Duplicate brand_id or shared entry_point_app_id rejected.
            var dupBrandJson = validJson.Replace(
                "\"brands\": [\n    {\n      \"brand_id\": \"ibuypower\",",
                "\"brands\": [\n    {\n      \"brand_id\": \"ibuypower\",\n      \"brand_name\": \"Dup\",\n      \"status\": \"active\",\n      \"entry_point_app_ids\": [\"com.other.app\"],\n      \"pc_proof\": { \"min_level\": 1, \"smbios_manufacturers\": [\"X\"], \"attestation_pubkeys\": [] },\n      \"session_policy\": { \"default_duration_min\": 60, \"max_duration_min\": 120, \"allowed_change_groups\": [] }\n    },\n    {\n      \"brand_id\": \"ibuypower\",",
                StringComparison.Ordinal);
            Assert.NotEqual(validJson, dupBrandJson);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(dupBrandJson), dirKey), BaseNow).Failure);

            var sharedAppJson = dupBrandJson
                .Replace("\"brand_id\": \"ibuypower\",\n      \"brand_name\": \"Dup\"", "\"brand_id\": \"otherbrand\",\n      \"brand_name\": \"Other\"", StringComparison.Ordinal)
                .Replace("\"com.other.app\"", "\"com.ibuypower.control\"", StringComparison.Ordinal);
            Assert.NotEqual(dupBrandJson, sharedAppJson);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(sharedAppJson), dirKey), BaseNow).Failure);

            // Directory api_keys entry overrides bootstrap pin with the same kid.
            var validEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(validJson), dirKey);
            Assert.True(svc.ApplySignedDirectory(validEnv, BaseNow).IsValid);

            var payload = Encoding.UTF8.GetBytes("{\"v\":3}");
            var signedByDirApi = SignedEnvelope.Create(AssistDomainSeparators.Lease, "api-shared-kid", payload, apiKey);
            var signedByBootstrap = SignedEnvelope.Create(AssistDomainSeparators.Lease, "api-shared-kid", payload, bootstrapKey);
            Assert.True(svc.VerifyApiEnvelope(signedByDirApi, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow).IsValid);
            Assert.False(svc.VerifyApiEnvelope(signedByBootstrap, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow).IsValid);
        }
    }

    [Fact]
    public void StrictJsonReader_RejectsUnpairedSurrogatesAndValidatesExactSafeIntegerBoundaries()
    {
        // M1: Unpaired UTF-16 surrogate escapes in property names and string values must return false without throwing.
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"\\uD800\":1}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"\\uDC00\":1}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"k\":\"\\uD800\"}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"k\":\"\\uDFFF\"}"), out _));
        Assert.True(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"k\":\"\\uD83D\\uDE00\"}"), out _));

        // Exact safe int64 boundaries: -(2^53 - 1) and +(2^53 - 1).
        foreach (var (raw, expected) in new[]
        {
            ("9007199254740991", StrictJsonReader.MaxSafeInteger),
            ("-9007199254740991", StrictJsonReader.MinSafeInteger),
            ("0", 0L),
        })
        {
            var r = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(raw), StrictJsonReader.StrictOptions);
            Assert.True(r.Read());
            Assert.True(StrictJsonReader.TryReadSafeInt64(ref r, out var parsed));
            Assert.Equal(expected, parsed);
        }

        // TryReadSafeUInt64 rejects negatives and accepts 0 and 2^53 - 1.
        {
            var rNeg = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes("-1"), StrictJsonReader.StrictOptions);
            Assert.True(rNeg.Read());
            Assert.False(StrictJsonReader.TryReadSafeUInt64(ref rNeg, out _));

            var rMax = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes("9007199254740991"), StrictJsonReader.StrictOptions);
            Assert.True(rMax.Read());
            Assert.True(StrictJsonReader.TryReadSafeUInt64(ref rMax, out var uMax));
            Assert.Equal(StrictJsonReader.MaxSafeUInt64, uMax);
        }

        // TryReadSafeInt32 rejects int32 overflow/underflow and accepts int.MinValue / int.MaxValue.
        foreach (var bad32 in new[] { "2147483648", "-2147483649" })
        {
            var r = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(bad32), StrictJsonReader.StrictOptions);
            Assert.True(r.Read());
            Assert.False(StrictJsonReader.TryReadSafeInt32(ref r, out _));
        }

        foreach (var (good32, expected32) in new[] { ("2147483647", int.MaxValue), ("-2147483648", int.MinValue) })
        {
            var r = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(good32), StrictJsonReader.StrictOptions);
            Assert.True(r.Read());
            Assert.True(StrictJsonReader.TryReadSafeInt32(ref r, out var parsed32));
            Assert.Equal(expected32, parsed32);
        }
    }

    [Fact]
    public void SignedEnvelope_CreateValidation_SpkiValidation_AndIndependentPythonWireVector()
    {
        var (key, entry) = CreateKey("api-p256-2026-01", [AssistKeyPurposes.Lease]);
        using (key)
        {
            var payload = Encoding.UTF8.GetBytes("{\"v\":3,\"seq\":1}");

            // Input validation on SignedEnvelope.Create.
            Assert.Throws<ArgumentException>(() => SignedEnvelope.Create("", entry.Kid, payload, key));
            Assert.Throws<ArgumentException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, "", payload, key));
            Assert.Throws<ArgumentException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, new string('a', 65), payload, key));
            Assert.Throws<ArgumentException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, "bad\u0080kid", payload, key));
            Assert.Throws<ArgumentOutOfRangeException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, entry.Kid, Array.Empty<byte>(), key));
            Assert.Throws<ArgumentOutOfRangeException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, entry.Kid, new byte[SignedEnvelope.MaxPayloadLength + 1], key));
            Assert.Throws<CryptographicException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, entry.Kid, payload, _ => new byte[63]));

            // Independent cross-language Python vector for SignedEnvelope wire framing and signature input.
            byte[]? capturedSigInput = null;
            var fixedSig = new byte[64];
            for (var i = 0; i < fixedSig.Length; i++) fixedSig[i] = (byte)(i + 1);
            var env = SignedEnvelope.Create(
                AssistDomainSeparators.Lease,
                "api-p256-2026-01",
                payload,
                sigInput =>
                {
                    capturedSigInput = sigInput.ToArray();
                    return fixedSig;
                });

            Assert.NotNull(capturedSigInput);
            Assert.Equal(55, capturedSigInput!.Length);
            Assert.Equal(
                "6e657875732d6173736973742d6c656173652d7633106170692d703235362d323032362d3031000f7b2276223a332c22736571223a317d",
                Convert.ToHexStringLower(capturedSigInput));
            Assert.Equal(
                "3b5e41504e4ec8f5117f03ac1690589e6737686c9febaa7bda0b96d12d8870ea",
                Convert.ToHexStringLower(SHA256.HashData(capturedSigInput)));
            Assert.Equal(
                "106170692d703235362d323032362d3031000f7b2276223a332c22736571223a317d",
                Convert.ToHexStringLower(env.AsSpan(0, env.Length - 64)));
            Assert.Equal(fixedSig, env.AsSpan(env.Length - 64).ToArray());
        }

        // PinnedKeyEntry.IsValidCanonicalP256Spki rejects P-384 and non-canonical / compressed P-256 SPKI.
        using (var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
        {
            Assert.False(PinnedKeyEntry.IsValidCanonicalP256Spki(p384.ExportSubjectPublicKeyInfo()));
        }

        var validSpki = entry.SpkiDer.ToArray();
        Assert.True(PinnedKeyEntry.IsValidCanonicalP256Spki(validSpki));

        // Compressed point indicator (0x02 instead of 0x04) at byte 26 rejected.
        var compressed = (byte[])validSpki.Clone();
        compressed[26] = 0x02;
        Assert.False(PinnedKeyEntry.IsValidCanonicalP256Spki(compressed));

        // Non-minimal DER prefix (mutated length byte) rejected.
        var nonMinimal = (byte[])validSpki.Clone();
        nonMinimal[1] = 0x58;
        Assert.False(PinnedKeyEntry.IsValidCanonicalP256Spki(nonMinimal));
    }

    [Fact]
    public void RelayEndpoint_RejectsIntegerHexAndOctalIpv4Literals()
    {
        foreach (var badUrl in new[]
        {
            "wss://2130706433/ws/support",
            "wss://2130706433:443/ws/support",
            "wss://0x7f000001/ws/support",
            "wss://0177.0.0.1/ws/support",
        })
        {
            Assert.False(RelayEndpoint.TryParseStrictWss(badUrl, out _), $"Expected rejection for '{badUrl}'");
        }
    }

    [Fact]
    public void BrandDirectory_CoversMissingFieldsDuplicatesKeyExpiryBoundariesAndPersistFailure()
    {
        var (dirKey, dirEntry) = CreateKey("dir-root-2026-01", [AssistKeyPurposes.BrandDirectory], BaseNow - 100, BaseNow + 100);
        var (apiKey, apiEntry) = CreateKey("api-p256-2026-01", [AssistKeyPurposes.Lease], BaseNow - 60, BaseNow + 3600);
        using (dirKey)
        using (apiKey)
        {
            var validJson = BuildDirectoryPayloadJson(1, BaseNow - 60, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray());
            var dirKeySet = new PinnedKeySet([dirEntry]);
            var svc = new BrandDirectoryService(dirKeySet, pinnedMinVersion: 1, protectedDataRoot: _tempRoot);

            // Missing each required top-level field rejected as InvalidSchema.
            foreach (var fieldToRename in new[]
            {
                "\"version\":",
                "\"issued_at\":",
                "\"expires_at\":",
                "\"global_kill_switch\":",
                "\"relay_allowlist\":",
                "\"api_keys\":",
                "\"revoked_api_kids\":",
                "\"console_bundles\":",
                "\"brands\":",
            })
            {
                var mutated = validJson.Replace(fieldToRename, "\"_omitted_field\":", StringComparison.Ordinal);
                Assert.NotEqual(validJson, mutated);
                var env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(mutated), dirKey);
                Assert.Equal(BrandDirectoryFailure.InvalidSchema, svc.ApplySignedDirectory(env, BaseNow).Failure);
            }

            // Duplicate kid in api_keys[] rejected.
            var apiSpkiB64Url = AssistControlMessages.Base64UrlEncode(apiEntry.SpkiDer.Span);
            var dupApiKeyJson = validJson.Replace(
                "\"purposes\": [\"rep_cred\", \"lease\", \"host_ticket\", \"revoke\"]\n    }",
                "\"purposes\": [\"lease\"]\n    },\n    {\n      \"kid\": \"" + apiEntry.Kid + "\",\n      \"spki_der\": \"" + apiSpkiB64Url + "\",\n      \"not_before\": " + (BaseNow - 60) + ",\n      \"not_after\": " + (BaseNow + 3600) + ",\n      \"purposes\": [\"lease\"]\n    }",
                StringComparison.Ordinal);
            Assert.NotEqual(validJson, dupApiKeyJson);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(dupApiKeyJson), dirKey), BaseNow).Failure);

            // Invalid spki_der (bad base64url and wrong curve P-384) in api_keys[] rejected.
            var badB64Json = validJson.Replace(apiSpkiB64Url, "!!!not-base64!!!", StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(badB64Json), dirKey), BaseNow).Failure);

            using (var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
            {
                var p384Json = validJson.Replace(apiSpkiB64Url, AssistControlMessages.Base64UrlEncode(p384.ExportSubjectPublicKeyInfo()), StringComparison.Ordinal);
                Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                    svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(p384Json), dirKey), BaseNow).Failure);
            }

            // Invalid revoked_web_commits, invalid brand.status, pc_proof.min_level < 1.
            var badRevokedCommit = validJson.Replace("\"revoked_web_commits\": []", "\"revoked_web_commits\": [\"not-40-hex\"]", StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(badRevokedCommit), dirKey), BaseNow).Failure);

            var badBrandStatus = validJson.Replace("\"status\": \"active\"", "\"status\": \"retired\"", StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(badBrandStatus), dirKey), BaseNow).Failure);

            var badMinLevel = validJson.Replace("\"min_level\": 1", "\"min_level\": 0", StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(badMinLevel), dirKey), BaseNow).Failure);

            // L2: invalid revoked_api_kids entry and duplicate web_commit in allowed_bundles rejected.
            var badRevokedKid = validJson.Replace("\"revoked_api_kids\": []", $"\"revoked_api_kids\": [\"{new string('x', 65)}\"]", StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(badRevokedKid), dirKey), BaseNow).Failure);

            var dupBundleJson = validJson.Replace(
                "\"bundle_integrity_digest\": \"sha384-testdigest\"\n      }",
                "\"bundle_integrity_digest\": \"sha384-testdigest\"\n      },\n      {\n        \"web_commit\": \"0123456789abcdef0123456789abcdef01234567\",\n        \"security_version\": 2,\n        \"bundle_integrity_digest\": \"sha384-testdigest2\"\n      }",
                StringComparison.Ordinal);
            Assert.NotEqual(validJson, dupBundleJson);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                svc.ApplySignedDirectory(SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(dupBundleJson), dirKey), BaseNow).Failure);

            // L2: BrandDirectoryService constructor validates bootstrapApiKeys.
            Assert.Throws<ArgumentException>(() => new BrandDirectoryService(dirKeySet, 1, [apiEntry, apiEntry], _tempRoot));
            Assert.Throws<ArgumentException>(() => new BrandDirectoryService(dirKeySet, 1, [dirEntry], _tempRoot));
            Assert.Throws<ArgumentException>(() => new BrandDirectoryService(dirKeySet, 1, [null!], _tempRoot));

            // K_dir key expiry (not_before / not_after) and revoked K_dir key reject directory update.
            var validEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(validJson), dirKey);
            Assert.Equal(BrandDirectoryFailure.InvalidEnvelope, svc.ApplySignedDirectory(validEnv, dirEntry.NotBeforeUnixSeconds - 1).Failure);
            Assert.Equal(BrandDirectoryFailure.InvalidEnvelope, svc.ApplySignedDirectory(validEnv, dirEntry.NotAfterUnixSeconds + 1).Failure);

            var revokedDirSvc = new BrandDirectoryService(new PinnedKeySet([dirEntry], [dirEntry.Kid]), 1, protectedDataRoot: _tempRoot);
            Assert.Equal(BrandDirectoryFailure.InvalidEnvelope, revokedDirSvc.ApplySignedDirectory(validEnv, BaseNow).Failure);

            // Exact boundary acceptance: issued_at == trusted_now + 30 and expires_at - issued_at == 2_592_000.
            var boundaryIssued = BaseNow + BrandDirectory.IssuedAtFutureSkewSeconds;
            var boundaryExpires = boundaryIssued + BrandDirectory.MaxLifetimeSeconds;
            var boundaryJson = BuildDirectoryPayloadJson(1, boundaryIssued, boundaryExpires, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray());
            var boundaryEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(boundaryJson), dirKey);
            Assert.True(svc.ApplySignedDirectory(boundaryEnv, BaseNow).IsValid);

            // End-to-end api_keys not_before / not_after expiry and purpose mismatch via VerifyApiEnvelope.
            var shortApiPayload = BuildDirectoryPayloadJson(2, BaseNow - 60, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray())
                .Replace($"\"not_before\": {BaseNow - 120}", $"\"not_before\": {BaseNow + 10}", StringComparison.Ordinal)
                .Replace($"\"not_after\": {BaseNow + 3660}", $"\"not_after\": {BaseNow + 20}", StringComparison.Ordinal)
                .Replace("\"rep_cred\", \"lease\", \"host_ticket\", \"revoke\"", "\"lease\"", StringComparison.Ordinal);
            Assert.True(svc.ApplySignedDirectory(
                SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(shortApiPayload), dirKey), BaseNow).IsValid);

            var leaseEnv = SignedEnvelope.Create(AssistDomainSeparators.Lease, apiEntry.Kid, Encoding.UTF8.GetBytes("{\"v\":3}"), apiKey);
            Assert.Equal(EnvelopeVerificationFailure.KeyOutsideValidityWindow,
                svc.VerifyApiEnvelope(leaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow).Failure);
            Assert.True(svc.VerifyApiEnvelope(leaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow + 15).IsValid);
            Assert.Equal(EnvelopeVerificationFailure.KeyOutsideValidityWindow,
                svc.VerifyApiEnvelope(leaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow + 25).Failure);
            Assert.Equal(EnvelopeVerificationFailure.PurposeMismatch,
                svc.VerifyApiEnvelope(leaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.RepCred, BaseNow + 15).Failure);

            // TryPersistState failure leaves in-memory _current and _persistedVersion unchanged.
            var stateTmpPath = Path.Combine(_tempRoot, "assist", "brand-directory-state.json.tmp");
            System.IO.Directory.CreateDirectory(stateTmpPath); // blocks writing the temp file
            try
            {
                var v3Payload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(3, BaseNow - 60, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
                var v3Env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v3Payload, dirKey);
                Assert.Equal(BrandDirectoryFailure.PersistenceFailed, svc.ApplySignedDirectory(v3Env, BaseNow).Failure);
                Assert.Equal(2UL, svc.HighWaterVersion);
                Assert.True(svc.TryGetActiveDirectory(BaseNow, out var stillV2, out _));
                Assert.Equal(2UL, stillV2!.Version);
            }
            finally
            {
                if (System.IO.Directory.Exists(stateTmpPath))
                    System.IO.Directory.Delete(stateTmpPath, recursive: true);
            }
        }
    }

    [Fact]
    public void BrandDirectory_EnforcesAlignedVerifierRules_Rows1To11()
    {
        var (dirKey, dirEntry) = CreateKey("dir-root-2026-01", [AssistKeyPurposes.BrandDirectory], BaseNow - 100, BaseNow + 3600);
        var (apiKey, apiEntry) = CreateKey("api-p256-2026-01", [AssistKeyPurposes.Lease], BaseNow - 60, BaseNow + 3600);
        using (dirKey)
        using (apiKey)
        {
            var spkiBytes = apiEntry.SpkiDer.ToArray();
            Assert.Equal(91, spkiBytes.Length);
            var spkiB64Url = AssistControlMessages.Base64UrlEncode(spkiBytes);
            var spkiStdB64 = Convert.ToBase64String(spkiBytes);
            Assert.Equal(122, spkiB64Url.Length);
            Assert.Equal(124, spkiStdB64.Length);
            Assert.EndsWith("==", spkiStdB64, StringComparison.Ordinal);

            var validJson = BuildDirectoryPayloadJson(1, BaseNow - 60, BaseNow + 3600, false, apiEntry.Kid, spkiBytes);
            var dirKeySet = new PinnedKeySet([dirEntry]);

            BrandDirectoryUpdateResult Apply(string json, ulong minVer = 1)
            {
                var subRoot = Path.Combine(_tempRoot, "aligned-" + Guid.NewGuid().ToString("N"));
                var svc = new BrandDirectoryService(dirKeySet, pinnedMinVersion: minVer, protectedDataRoot: subRoot);
                var env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, Encoding.UTF8.GetBytes(json), dirKey);
                return svc.ApplySignedDirectory(env, BaseNow);
            }

            // Row 1: 91-byte SPKI as 122-char unpadded canonical base64url accepted; padded standard base64 and non-zero trailing bits rejected.
            Assert.True(Apply(validJson).IsValid);
            var paddedSpkiJson = validJson.Replace(spkiB64Url, spkiStdB64, StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema, Apply(paddedSpkiJson).Failure);
            const string b64UrlAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
            var lastIdx = b64UrlAlphabet.IndexOf(spkiB64Url[^1]);
            Assert.True(lastIdx >= 0 && (lastIdx & 0x0F) == 0);
            var nonCanonicalSpki = spkiB64Url[..^1] + b64UrlAlphabet[lastIdx + 1];
            Assert.Equal(122, nonCanonicalSpki.Length);
            var nonCanonicalSpkiJson = validJson.Replace(spkiB64Url, nonCanonicalSpki, StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema, Apply(nonCanonicalSpkiJson).Failure);
            // Pinned K_dir config decoder still accepts standard base64.
            Assert.True(PinnedKeyEntry.TryDecodeSpkiBase64(spkiStdB64, out var decodedCfg));
            Assert.Equal(spkiBytes, decodedCfg);

            // Row 2: version == 0 rejected.
            var v0Json = validJson.Replace("\"version\": 1,", "\"version\": 0,", StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema, Apply(v0Json).Failure);

            // Row 3: empty relay_allowlist, api_keys, brands each rejected.
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                Apply(validJson.Replace("\"relay_allowlist\": [\"wss://relay.hellonexus.com:443/ws/support\"]", "\"relay_allowlist\": []", StringComparison.Ordinal)).Failure);
            var apiKeysStart = validJson.IndexOf("\"api_keys\": [", StringComparison.Ordinal);
            var apiKeysEnd = validJson.IndexOf("\"revoked_api_kids\":", StringComparison.Ordinal);
            var emptyApiKeysJson = validJson[..apiKeysStart] + "\"api_keys\": [],\n  " + validJson[apiKeysEnd..];
            Assert.Equal(BrandDirectoryFailure.InvalidSchema, Apply(emptyApiKeysJson).Failure);
            var brandsStart = validJson.IndexOf("\"brands\": [", StringComparison.Ordinal);
            var emptyBrandsJson = validJson[..brandsStart] + "\"brands\": []\n}";
            Assert.Equal(BrandDirectoryFailure.InvalidSchema, Apply(emptyBrandsJson).Failure);

            // Row 4: relay_allowlist uppercase scheme, >512 chars, root path '/', '%', '\', and dot-segments rejected.
            var url513 = "wss://relay.hellonexus.com:443/ws/" + new string('a', 513 - "wss://relay.hellonexus.com:443/ws/".Length);
            Assert.Equal(513, url513.Length);
            foreach (var badRelay in new[]
            {
                "WSS://relay.hellonexus.com:443/ws/support",
                url513,
                "wss://relay.hellonexus.com:443/",
                "wss://relay.hellonexus.com:443/ws%2Fsupport",
                "wss://relay.hellonexus.com:443/ws\\\\support",
                "wss://relay.hellonexus.com:443/ws/./support",
                "wss://relay.hellonexus.com:443/ws/../support",
            })
            {
                var mutated = validJson.Replace("wss://relay.hellonexus.com:443/ws/support", badRelay, StringComparison.Ordinal);
                Assert.Equal(BrandDirectoryFailure.InvalidSchema, Apply(mutated).Failure);
            }

            // Row 5: api_keys[].not_after == not_before rejected.
            var zeroWidthApiKeyJson = validJson.Replace(
                $"\"not_after\": {BaseNow + 3660}",
                $"\"not_after\": {BaseNow - 120}",
                StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema, Apply(zeroWidthApiKeyJson).Failure);

            // Row 6: brands[].brand_name > 64 rejected, == 64 accepted.
            Assert.True(Apply(validJson.Replace("\"brand_name\": \"iBUYPOWER Support\"", $"\"brand_name\": \"{new string('A', 64)}\"", StringComparison.Ordinal)).IsValid);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                Apply(validJson.Replace("\"brand_name\": \"iBUYPOWER Support\"", $"\"brand_name\": \"{new string('A', 65)}\"", StringComparison.Ordinal)).Failure);

            // Row 7: brands[].pc_proof.min_level > 4 rejected, 4 accepted.
            Assert.True(Apply(validJson.Replace("\"min_level\": 1", "\"min_level\": 4", StringComparison.Ordinal)).IsValid);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                Apply(validJson.Replace("\"min_level\": 1", "\"min_level\": 5", StringComparison.Ordinal)).Failure);

            // Row 8: brands[].pc_proof.attestation_pubkeys item > 256 rejected, == 256 accepted.
            Assert.True(Apply(validJson.Replace("\"attestation_pubkeys\": []", $"\"attestation_pubkeys\": [\"{new string('k', 256)}\"]", StringComparison.Ordinal)).IsValid);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                Apply(validJson.Replace("\"attestation_pubkeys\": []", $"\"attestation_pubkeys\": [\"{new string('k', 257)}\"]", StringComparison.Ordinal)).Failure);

            // Row 9: duplicate brand_id, duplicate entry_point_app_ids across brands, duplicate web_commit rejected.
            var dupBrandIdJson = validJson.Replace(
                "\"allowed_change_groups\": [\"lighting\", \"cooling\"]\n      }\n    }",
                "\"allowed_change_groups\": [\"lighting\", \"cooling\"]\n      }\n    },\n    {\n      \"brand_id\": \"ibuypower\",\n      \"brand_name\": \"Other\",\n      \"status\": \"active\",\n      \"entry_point_app_ids\": [\"com.other.app\"],\n      \"pc_proof\": { \"min_level\": 1, \"smbios_manufacturers\": [\"Other\"], \"attestation_pubkeys\": [] },\n      \"session_policy\": { \"default_duration_min\": 30, \"max_duration_min\": 60, \"allowed_change_groups\": [\"lighting\"] }\n    }",
                StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema, Apply(dupBrandIdJson).Failure);

            var dupAppIdJson = dupBrandIdJson
                .Replace("\"brand_id\": \"ibuypower\",\n      \"brand_name\": \"Other\"", "\"brand_id\": \"other-brand\",\n      \"brand_name\": \"Other\"", StringComparison.Ordinal)
                .Replace("\"com.other.app\"", "\"com.ibuypower.control\"", StringComparison.Ordinal);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema, Apply(dupAppIdJson).Failure);

            // Row 10: directory kids enforce /^[a-zA-Z0-9._-]{1,64}$/, generic SignedEnvelope accepts Spec 3.3 NUL-free ASCII.
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                Apply(validJson.Replace($"\"kid\": \"{apiEntry.Kid}\"", "\"kid\": \"api:bad/kid\"", StringComparison.Ordinal)).Failure);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                Apply(validJson.Replace("\"revoked_api_kids\": []", "\"revoked_api_kids\": [\"bad kid!\"]", StringComparison.Ordinal)).Failure);
            var (badDirKey, badDirEntry) = CreateKey("dir:bad/kid", [AssistKeyPurposes.BrandDirectory], BaseNow - 100, BaseNow + 3600);
            using (badDirKey)
            {
                Assert.Throws<ArgumentException>(() => new BrandDirectoryService(new PinnedKeySet([badDirEntry]), 1, protectedDataRoot: _tempRoot));
                // Generic SignedEnvelope still accepts Spec 3.3 NUL-free ASCII kid.
                var genericEnv = SignedEnvelope.Create(AssistDomainSeparators.Lease, badDirEntry.Kid, Encoding.UTF8.GetBytes("{\"ok\":true}"), badDirKey);
                var genericKs = new PinnedKeySet([new PinnedKeyEntry(badDirEntry.Kid, badDirEntry.SpkiDer.Span, BaseNow - 100, BaseNow + 3600, [AssistKeyPurposes.Lease])]);
                Assert.True(SignedEnvelope.Verify(genericEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, genericKs, BaseNow).IsValid);
            }

            // Row 11: whitespace-only strings rejected in required non-empty fields.
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                Apply(validJson.Replace("\"brand_name\": \"iBUYPOWER Support\"", "\"brand_name\": \"   \"", StringComparison.Ordinal)).Failure);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema,
                Apply(validJson.Replace("\"sha384-testdigest\"", "\"   \"", StringComparison.Ordinal)).Failure);
        }
    }
}
