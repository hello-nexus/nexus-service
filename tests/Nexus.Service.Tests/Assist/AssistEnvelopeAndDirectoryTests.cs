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
    public void SignedEnvelope_VerifiesValidEnvelope_AndRejectsBadSigWrongKidRevokedDomainTrailing()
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
            var badSigRes = SignedEnvelope.Verify(badSig, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow);
            Assert.False(badSigRes.IsValid);
            Assert.Equal(EnvelopeVerificationFailure.InvalidSignature, badSigRes.Failure);

            // Wrong domain separator.
            var wrongDomain = SignedEnvelope.Verify(envelope, AssistDomainSeparators.RepCredential, AssistKeyPurposes.Lease, keySet, BaseNow);
            Assert.False(wrongDomain.IsValid);
            Assert.Equal(EnvelopeVerificationFailure.InvalidSignature, wrongDomain.Failure);

            // Wrong purpose.
            var wrongPurpose = SignedEnvelope.Verify(envelope, AssistDomainSeparators.Lease, AssistKeyPurposes.RepCred, keySet, BaseNow);
            Assert.False(wrongPurpose.IsValid);
            Assert.Equal(EnvelopeVerificationFailure.PurposeMismatch, wrongPurpose.Failure);

            // Wrong kid (not in keyset).
            var unknownKeySet = new PinnedKeySet(Array.Empty<PinnedKeyEntry>());
            var wrongKid = SignedEnvelope.Verify(envelope, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, unknownKeySet, BaseNow);
            Assert.False(wrongKid.IsValid);
            Assert.Equal(EnvelopeVerificationFailure.UnknownKid, wrongKid.Failure);

            // Revoked kid overrides active key.
            var revokedSet = new PinnedKeySet([entry], [entry.Kid]);
            var revokedRes = SignedEnvelope.Verify(envelope, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, revokedSet, BaseNow);
            Assert.False(revokedRes.IsValid);
            Assert.Equal(EnvelopeVerificationFailure.RevokedKid, revokedRes.Failure);

            // Key outside validity window.
            var expiredKeyRes = SignedEnvelope.Verify(envelope, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, entry.NotAfterUnixSeconds + 1);
            Assert.False(expiredKeyRes.IsValid);
            Assert.Equal(EnvelopeVerificationFailure.KeyOutsideValidityWindow, expiredKeyRes.Failure);

            // Trailing bytes rejected.
            var withTrailing = new byte[envelope.Length + 1];
            envelope.CopyTo(withTrailing, 0);
            var trailingRes = SignedEnvelope.Verify(withTrailing, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, keySet, BaseNow);
            Assert.False(trailingRes.IsValid);
            Assert.Equal(EnvelopeVerificationFailure.TrailingBytes, trailingRes.Failure);
        }
    }

    [Fact]
    public void StrictJsonReader_RejectsDuplicateKeysBomAndUnsafeIntegers()
    {
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"a\":1,\"a\":2}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"nested\":{\"k\":1,\"k\":2}}"), out _));

        var withBom = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}' };
        Assert.False(StrictJsonReader.ValidateStructure(withBom, out _));

        // Invalid UTF-8 byte sequence.
        Assert.False(StrictJsonReader.ValidateStructure(new byte[] { (byte)'{', 0xFF, (byte)'}' }, out _));

        // Float where integer required & out-of-safe-range integer.
        var floatReader = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes("12.0"), StrictJsonReader.StrictOptions);
        Assert.True(floatReader.Read());
        Assert.False(StrictJsonReader.TryReadSafeInt64(ref floatReader, out _));

        var unsafeIntReader = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes("9007199254740992"), StrictJsonReader.StrictOptions);
        Assert.True(unsafeIntReader.Read());
        Assert.False(StrictJsonReader.TryReadSafeInt64(ref unsafeIntReader, out _));
    }

    [Fact]
    public void BrandDirectory_VerifiesDelegatesAndEnforcesFreshnessExpiryRollbackAndRevocation()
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

            // Empty directory fails closed.
            Assert.False(svc.TryGetActiveDirectory(BaseNow, out _, out var missingFailure));
            Assert.Equal(BrandDirectoryFailure.MissingDirectory, missingFailure);

            // Version below pinned_min_version fails.
            var v1Payload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(1, BaseNow - 60, BaseNow + 3600, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var v1Env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v1Payload, dirKey);
            var v1Res = svc.ApplySignedDirectory(v1Env, BaseNow);
            Assert.False(v1Res.IsValid);
            Assert.Equal(BrandDirectoryFailure.VersionBelowFloor, v1Res.Failure);

            // Wrong domain separator fails BEFORE JSON parsing.
            var wrongDomainEnv = SignedEnvelope.Create(AssistDomainSeparators.Lease, dirEntry.Kid, v1Payload, dirKey);
            var wrongDomainRes = svc.ApplySignedDirectory(wrongDomainEnv, BaseNow);
            Assert.False(wrongDomainRes.IsValid);
            Assert.Equal(BrandDirectoryFailure.InvalidEnvelope, wrongDomainRes.Failure);

            // Bad signature with malformed JSON fails as InvalidEnvelope (signature checked before JSON parse).
            var malformedPayload = Encoding.UTF8.GetBytes("{not-valid-json");
            var badSigEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, malformedPayload, dirKey);
            badSigEnv[^1] ^= 0x01;
            var badSigRes = svc.ApplySignedDirectory(badSigEnv, BaseNow);
            Assert.False(badSigRes.IsValid);
            Assert.Equal(BrandDirectoryFailure.InvalidEnvelope, badSigRes.Failure);

            // Expired directory rejected.
            var expiredPayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(2, BaseNow - 7200, BaseNow - 1, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var expiredEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, expiredPayload, dirKey);
            var expiredRes = svc.ApplySignedDirectory(expiredEnv, BaseNow);
            Assert.False(expiredRes.IsValid);
            Assert.Equal(BrandDirectoryFailure.Expired, expiredRes.Failure);

            // Stale (> 30 days lifetime) rejected.
            var stalePayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(2, BaseNow - 60, BaseNow - 60 + BrandDirectory.MaxLifetimeSeconds + 1, false, apiEntry.Kid, apiEntry.SpkiDer.ToArray()));
            var staleEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, stalePayload, dirKey);
            var staleRes = svc.ApplySignedDirectory(staleEnv, BaseNow);
            Assert.False(staleRes.IsValid);
            Assert.Equal(BrandDirectoryFailure.InvalidValidityWindow, staleRes.Failure);

            // Valid v2 accepted, revoking bootstrap API key.
            var v2Payload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(
                version: 2,
                issuedAt: BaseNow - 60,
                expiresAt: BaseNow + 3600,
                globalKillSwitch: false,
                apiKid: apiEntry.Kid,
                apiSpkiDer: apiEntry.SpkiDer.ToArray(),
                revokedApiKids: [bootstrapEntry.Kid]));
            var v2Env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v2Payload, dirKey);
            var v2Res = svc.ApplySignedDirectory(v2Env, BaseNow);
            Assert.True(v2Res.IsValid);
            Assert.Equal(2UL, svc.HighWaterVersion);

            // Active brand and relay allowlist check.
            Assert.True(svc.TryFindActiveBrandForApp("com.ibuypower.control", BaseNow, out var brand, out _));
            Assert.Equal("ibuypower", brand!.BrandId);
            Assert.True(svc.IsAllowedRelayUrl("wss://relay.hellonexus.com:443/ws/support", BaseNow));
            Assert.True(svc.IsAllowedRelayUrl("wss://relay.hellonexus.com/ws/support", BaseNow));
            Assert.False(svc.IsAllowedRelayUrl("ws://relay.hellonexus.com/ws/support", BaseNow));
            Assert.False(svc.IsAllowedRelayUrl("wss://127.0.0.1:443/ws/support", BaseNow));
            Assert.False(svc.IsAllowedRelayUrl("wss://localhost:443/ws/support", BaseNow));
            Assert.False(svc.IsAllowedRelayUrl("wss://user:pass@relay.hellonexus.com:443/ws/support", BaseNow));

            // K_api delegation works for active api key and rejects revoked bootstrap key.
            var leasePayload = Encoding.UTF8.GetBytes("{\"v\":3}");
            var validLeaseEnv = SignedEnvelope.Create(AssistDomainSeparators.Lease, apiEntry.Kid, leasePayload, apiKey);
            var leaseVerify = svc.VerifyApiEnvelope(validLeaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow);
            Assert.True(leaseVerify.IsValid);

            var revokedLeaseEnv = SignedEnvelope.Create(AssistDomainSeparators.Lease, bootstrapEntry.Kid, leasePayload, bootstrapKey);
            var revokedVerify = svc.VerifyApiEnvelope(revokedLeaseEnv, AssistDomainSeparators.Lease, AssistKeyPurposes.Lease, BaseNow);
            Assert.False(revokedVerify.IsValid);
            Assert.Equal(EnvelopeVerificationFailure.RevokedKid, revokedVerify.Failure);

            // Same version with conflicting digest rejected.
            var v2ConflictPayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(
                version: 2,
                issuedAt: BaseNow - 50,
                expiresAt: BaseNow + 3600,
                globalKillSwitch: false,
                apiKid: apiEntry.Kid,
                apiSpkiDer: apiEntry.SpkiDer.ToArray()));
            var v2ConflictEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v2ConflictPayload, dirKey);
            var conflictRes = svc.ApplySignedDirectory(v2ConflictEnv, BaseNow);
            Assert.False(conflictRes.IsValid);
            Assert.Equal(BrandDirectoryFailure.SameVersionDigestConflict, conflictRes.Failure);

            // Expiry at trusted_now fails closed.
            Assert.False(svc.TryGetActiveDirectory(BaseNow + 3601, out _, out var expFail));
            Assert.Equal(BrandDirectoryFailure.Expired, expFail);

            // Persisted anti-rollback survives a new BrandDirectoryService instance.
            var svcReloaded = new BrandDirectoryService(
                directoryRootKeys: dirKeySet,
                pinnedMinVersion: 1,
                protectedDataRoot: _tempRoot);
            Assert.Equal(2UL, svcReloaded.HighWaterVersion);
            var rollbackRes = svcReloaded.ApplySignedDirectory(v1Env, BaseNow);
            Assert.False(rollbackRes.IsValid);
            Assert.Equal(BrandDirectoryFailure.VersionRollback, rollbackRes.Failure);

            // Global kill switch fails closed even on newer valid directory v3.
            var v3KillPayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(
                version: 3,
                issuedAt: BaseNow,
                expiresAt: BaseNow + 3600,
                globalKillSwitch: true,
                apiKid: apiEntry.Kid,
                apiSpkiDer: apiEntry.SpkiDer.ToArray()));
            var v3KillEnv = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, v3KillPayload, dirKey);
            Assert.True(svcReloaded.ApplySignedDirectory(v3KillEnv, BaseNow).IsValid);
            Assert.False(svcReloaded.TryGetActiveDirectory(BaseNow, out _, out var killFail));
            Assert.Equal(BrandDirectoryFailure.GlobalKillSwitchActive, killFail);
        }
    }

    [Fact]
    public void BrandDirectory_RejectsInvalidSessionPolicyBounds()
    {
        var (dirKey, dirEntry) = CreateKey("dir-root-2026-01", [AssistKeyPurposes.BrandDirectory]);
        var (apiKey, apiEntry) = CreateKey("api-p256-2026-01", [AssistKeyPurposes.Lease]);
        using (dirKey)
        using (apiKey)
        {
            var svc = new BrandDirectoryService(new PinnedKeySet([dirEntry]), pinnedMinVersion: 1, protectedDataRoot: _tempRoot);

            var badPolicyPayload = Encoding.UTF8.GetBytes(BuildDirectoryPayloadJson(
                version: 1,
                issuedAt: BaseNow - 60,
                expiresAt: BaseNow + 3600,
                globalKillSwitch: false,
                apiKid: apiEntry.Kid,
                apiSpkiDer: apiEntry.SpkiDer.ToArray(),
                defaultDurationMin: 90,
                maxDurationMin: 60));
            var env = SignedEnvelope.Create(AssistDomainSeparators.BrandDirectory, dirEntry.Kid, badPolicyPayload, dirKey);
            var res = svc.ApplySignedDirectory(env, BaseNow);
            Assert.False(res.IsValid);
            Assert.Equal(BrandDirectoryFailure.InvalidSchema, res.Failure);
        }
    }
}
