using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Envelope;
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

        var apiSpkiB64 = Convert.ToBase64String(apiSpkiDer);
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

            // Corrupt brand-directory-state.json fails closed instead of resetting anti-rollback to 0!
            var statePath = Path.Combine(_tempRoot, "assist", "brand-directory-state.json");
            File.WriteAllText(statePath, "{corrupt-state");
            var svcCorrupt = new BrandDirectoryService(dirKeySet, pinnedMinVersion: 1, protectedDataRoot: _tempRoot);
            Assert.True(svcCorrupt.IsPersistedStateCorrupt);
            Assert.False(svcCorrupt.TryGetActiveDirectory(BaseNow, out _, out var corruptGetFail));
            Assert.Equal(BrandDirectoryFailure.PersistenceFailed, corruptGetFail);
            var v5Payload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(5, BaseNow, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var v5Env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v5Payload, dirKey);
            Assert.Equal(BrandDirectoryFailure.PersistenceFailed, svcCorrupt.ApplySignedDirectory(v5Env, BaseNow).Failure);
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
}
