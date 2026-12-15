using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Nexus.Service.Assist.Crypto;

namespace Nexus.Service.Tests.Assist;

public class AssistSessionCryptoTests
{
    private const string ExpectedVectorsSha256 = "34464b2675f9d1e1a8cecb11d17abb570f4a8a252adfe0142ea9a46a1e07c0a5";
    private const string SessionId = "0195a3d4-7c2e-7b80-a910-3f4e5d6c7b8a";

    private static string VectorsFixturePath =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "Assist", "assist-v3-vectors.json");

    private static byte[] FromHex(string hex) => Convert.FromHexString(hex);
    private static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(data);

    private static JsonDocument LoadVectors() =>
        JsonDocument.Parse(File.ReadAllBytes(VectorsFixturePath));

    private static string CopyHex(Action<Span<byte>> copyAction)
    {
        var buf = new byte[AssistKeySchedule.KeyLength];
        try
        {
            copyAction(buf);
            return Hex(buf);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buf);
        }
    }

    private static void AssertEpochKeysMatchVector(AssistEpochKeys keys, JsonElement expectedKeys)
    {
        Assert.Equal(expectedKeys.GetProperty("kc_key_a").GetString(), CopyHex(keys.CopyKcKeyA));
        Assert.Equal(expectedKeys.GetProperty("kc_key_b").GetString(), CopyHex(keys.CopyKcKeyB));
        Assert.Equal(expectedKeys.GetProperty("k_rest_c2h").GetString(), CopyHex(keys.CopyRestClientToHost));
        Assert.Equal(expectedKeys.GetProperty("k_rest_h2c").GetString(), CopyHex(keys.CopyRestHostToClient));
        Assert.Equal(expectedKeys.GetProperty("k_live_c2h").GetString(), CopyHex(keys.CopyLiveClientToHost));
        Assert.Equal(expectedKeys.GetProperty("k_live_h2c").GetString(), CopyHex(keys.CopyLiveHostToClient));
        Assert.Equal(expectedKeys.GetProperty("resume_auth_key").GetString(), CopyHex(keys.CopyResumeAuthKey));
        Assert.Equal(expectedKeys.GetProperty("resumption_secret").GetString(), CopyHex(keys.CopyResumptionSecret));
    }

    private static void AssertAeadFramesMatchVector(
        AssistEpochKeys keys,
        string sessionId,
        uint epoch,
        JsonElement framesJson)
    {
        using var hostRest = keys.CreateChannel(sessionId, SupportLeg.Rest, SupportDirection.HostToClient);
        using var clientRest = keys.CreateChannel(sessionId, SupportLeg.Rest, SupportDirection.ClientToHost);
        using var hostLive = keys.CreateChannel(sessionId, SupportLeg.Live, SupportDirection.HostToClient);
        using var clientLive = keys.CreateChannel(sessionId, SupportLeg.Live, SupportDirection.ClientToHost);

        foreach (var frameVec in framesJson.EnumerateArray())
        {
            var leg = (SupportLeg)frameVec.GetProperty("leg").GetByte();
            var dir = (SupportDirection)frameVec.GetProperty("dir").GetByte();
            var vecEpoch = frameVec.GetProperty("epoch").GetUInt32();
            var vecCounter = frameVec.GetProperty("counter").GetUInt64();
            var plaintext = FromHex(frameVec.GetProperty("plaintext_hex").GetString()!);
            Assert.Equal(epoch, vecEpoch);
            Assert.Equal(frameVec.GetProperty("plaintext_utf8").GetString(), Encoding.UTF8.GetString(plaintext));

            var actualAad = SupportAeadChannel.BuildAad(sessionId, leg, dir, vecEpoch);
            Assert.Equal(frameVec.GetProperty("aad_hex").GetString(), Hex(actualAad));

            var (sender, receiver) = (leg, dir) switch
            {
                (SupportLeg.Rest, SupportDirection.HostToClient) => (hostRest, clientRest),
                (SupportLeg.Rest, SupportDirection.ClientToHost) => (clientRest, hostRest),
                (SupportLeg.Live, SupportDirection.HostToClient) => (hostLive, clientLive),
                (SupportLeg.Live, SupportDirection.ClientToHost) => (clientLive, hostLive),
                _ => throw new InvalidOperationException($"Unexpected leg/dir {leg}/{dir}."),
            };

            Assert.Equal(vecCounter, sender.SendCounter);
            var sealedFrame = sender.Seal(plaintext);

            Assert.Equal(frameVec.GetProperty("frame_hex").GetString(), Hex(sealedFrame));
            Assert.Equal(frameVec.GetProperty("nonce_hex").GetString(), Hex(sealedFrame.AsSpan(0, SupportAeadChannel.NonceLength)));
            Assert.Equal(
                frameVec.GetProperty("ciphertext_hex").GetString(),
                Hex(sealedFrame.AsSpan(SupportAeadChannel.NonceLength, plaintext.Length)));
            Assert.Equal(
                frameVec.GetProperty("tag_hex").GetString(),
                Hex(sealedFrame.AsSpan(SupportAeadChannel.NonceLength + plaintext.Length, SupportAeadChannel.TagLength)));

            var opened = receiver.Open(sealedFrame);
            Assert.Equal(plaintext, opened);
        }
    }

    [Fact]
    public void VectorsFixture_Sha256MatchesSpecRepoHash()
    {
        var bytes = File.ReadAllBytes(VectorsFixturePath);
        Assert.Equal(ExpectedVectorsSha256, Hex(SHA256.HashData(bytes)));
    }

    [Fact]
    public void CpaceInteropV0_MatchesIndependentReferenceVector()
    {
        using var doc = LoadVectors();
        var vec = doc.RootElement.GetProperty("cpace_interop_v0");
        var expected = vec.GetProperty("expected");

        var prs = FromHex(vec.GetProperty("prs_hex").GetString()!);
        var ci = FromHex(vec.GetProperty("ci_hex").GetString()!);
        var sid = FromHex(vec.GetProperty("sid_hex").GetString()!);
        var adA = FromHex(vec.GetProperty("ada_hex").GetString()!);
        var adB = FromHex(vec.GetProperty("adb_hex").GetString()!);
        var ya = FromHex(vec.GetProperty("ya_hex").GetString()!);
        var yb = FromHex(vec.GetProperty("yb_hex").GetString()!);

        Assert.Equal(expected.GetProperty("g_hex").GetString(), Hex(CPaceX25519Sha512.CalculateGenerator(prs, ci, sid)));

        using var initiator = CPaceX25519Sha512.Party.CreateInitiatorForTesting(prs, ci, sid, adA, ya);
        using var responder = CPaceX25519Sha512.Party.CreateResponderForTesting(prs, ci, sid, adB, yb);

        Assert.Equal(expected.GetProperty("ya_pub_hex").GetString(), Hex(initiator.PublicShare));
        Assert.Equal(expected.GetProperty("yb_pub_hex").GetString(), Hex(responder.PublicShare));
        Assert.Equal(expected.GetProperty("k_hex").GetString(), Hex(X25519.ScalarMultVfy(ya, responder.PublicShare)));

        var expectedIsk = expected.GetProperty("isk_hex").GetString();
        Assert.Equal(expectedIsk, Hex(initiator.Finish(responder.PublicShare, adB)));
        Assert.Equal(expectedIsk, Hex(responder.Finish(initiator.PublicShare, adA)));
    }

    [Fact]
    public void FullHandshake_KeySchedule_Signatures_AndAeadFrames_MatchIndependentVectors()
    {
        using var doc = LoadVectors();
        var hs = doc.RootElement.GetProperty("handshake_v3");
        var inputs = hs.GetProperty("inputs");
        var outputs = hs.GetProperty("outputs");

        var sessionId = inputs.GetProperty("session_id").GetString()!;
        var brandId = inputs.GetProperty("brand_id").GetString()!;
        var locator4 = inputs.GetProperty("locator_4").GetString()!;
        var serviceVersion = inputs.GetProperty("service_version").GetString()!;
        var webCommit = inputs.GetProperty("web_commit").GetString()!;
        var deviceSpki = FromHex(inputs.GetProperty("device_key_spki_der_hex").GetString()!);
        var consoleSpki = FromHex(inputs.GetProperty("console_key_spki_der_hex").GetString()!);
        var deviceKeyFp = FromHex(inputs.GetProperty("device_key_fp_hex").GetString()!);
        var consoleKeyFp = FromHex(inputs.GetProperty("console_key_fp_hex").GetString()!);
        var repCredHash = FromHex(inputs.GetProperty("rep_cred_hash_hex").GetString()!);
        var leaseHash = FromHex(inputs.GetProperty("lease_hash_hex").GetString()!);
        var cNonce = FromHex(inputs.GetProperty("c_nonce_hex").GetString()!);
        var sNonce = FromHex(inputs.GetProperty("s_nonce_hex").GetString()!);
        var clientInitBytes = FromHex(inputs.GetProperty("client_init_bytes_hex").GetString()!);
        var yaPub = FromHex(inputs.GetProperty("ya_pub_hex").GetString()!);
        var ybPub = FromHex(inputs.GetProperty("yb_pub_hex").GetString()!);
        var isk = FromHex(inputs.GetProperty("isk_hex").GetString()!);

        Assert.Equal(inputs.GetProperty("device_key_fp_hex").GetString(), Hex(SHA256.HashData(deviceSpki)));
        Assert.Equal(inputs.GetProperty("console_key_fp_hex").GetString(), Hex(SHA256.HashData(consoleSpki)));
        Assert.Equal(inputs.GetProperty("client_init_hash_hex").GetString(), Hex(SHA256.HashData(clientInitBytes)));

        var sid = AssistTranscript.BuildSid(cNonce, sNonce);
        Assert.Equal(inputs.GetProperty("sid_hex").GetString(), Hex(sid));

        var ci = AssistTranscript.BuildChannelIdentifier(brandId, locator4, deviceKeyFp, consoleKeyFp);
        Assert.Equal(outputs.GetProperty("ci_hex").GetString(), Hex(ci));

        var adA = AssistTranscript.BuildInitiatorAd(
            sessionId, brandId, deviceKeyFp, deviceSpki, consoleKeyFp, serviceVersion, webCommit, repCredHash, leaseHash);
        Assert.Equal(outputs.GetProperty("ada_hex").GetString(), Hex(adA));

        var adB = AssistTranscript.BuildResponderAd(
            sessionId, brandId, deviceKeyFp, consoleKeyFp, webCommit, repCredHash, leaseHash);
        Assert.Equal(outputs.GetProperty("adb_hex").GetString(), Hex(adB));

        var tInitHash = AssistTranscript.ComputeInitTranscriptHash(ci, sid, yaPub, adA, clientInitBytes);
        Assert.Equal(outputs.GetProperty("t_init_hash_hex").GetString(), Hex(tInitHash));

        var tHash = AssistTranscript.ComputeTranscriptHash(ci, sid, yaPub, adA, ybPub, adB);
        Assert.Equal(outputs.GetProperty("t_hash_hex").GetString(), Hex(tHash));

        // Signature preimages against independent vector + P-256 sign/verify with the right keys
        var sigPreimages = outputs.GetProperty("signature_preimages");
        using var deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var consoleKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var initSigInput = AssistTranscript.BuildClientInitSigInput(cNonce, repCredHash, leaseHash);
        Assert.Equal(sigPreimages.GetProperty("init_sig_msg_hex").GetString(), Hex(initSigInput));
        var initSig = consoleKey.SignData(initSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.Equal(64, initSig.Length);
        Assert.True(consoleKey.VerifyData(initSigInput, initSig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        var serverInitSigInput = AssistTranscript.BuildServerCPaceSigInput(tInitHash);
        Assert.Equal(sigPreimages.GetProperty("server_init_sig_msg_hex").GetString(), Hex(serverInitSigInput));
        var serverInitSig = deviceKey.SignData(serverInitSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.True(deviceKey.VerifyData(serverInitSigInput, serverInitSig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        // Epoch 0 derived keys
        using var epoch0Keys = AssistKeySchedule.DeriveInitialKeys(isk, tHash);
        Assert.Equal(0u, epoch0Keys.Epoch);
        AssertEpochKeysMatchVector(epoch0Keys, outputs.GetProperty("keys"));

        // Key confirmation tags + console_sig + dev_sig
        var kcB = epoch0Keys.ComputeKcB(tHash);
        Assert.Equal(outputs.GetProperty("kc_b_hex").GetString(), Hex(kcB));
        Assert.True(epoch0Keys.VerifyKcB(tHash, kcB));
        Assert.False(epoch0Keys.VerifyKcA(tHash, kcB));

        var consoleSigInput = AssistTranscript.BuildConsoleSigInput(tHash, kcB);
        Assert.Equal(sigPreimages.GetProperty("console_sig_msg_hex").GetString(), Hex(consoleSigInput));
        var consoleSig = consoleKey.SignData(consoleSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.True(consoleKey.VerifyData(consoleSigInput, consoleSig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        var kcA = epoch0Keys.ComputeKcA(tHash);
        Assert.Equal(outputs.GetProperty("kc_a_hex").GetString(), Hex(kcA));
        Assert.True(epoch0Keys.VerifyKcA(tHash, kcA));
        Assert.False(epoch0Keys.VerifyKcB(tHash, kcA));

        var devSigInput = AssistTranscript.BuildDeviceSigInput(tHash);
        Assert.Equal(sigPreimages.GetProperty("dev_sig_msg_hex").GetString(), Hex(devSigInput));
        var devSig = deviceKey.SignData(devSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.True(deviceKey.VerifyData(devSigInput, devSig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        // Clear KC keys immediately after confirmation
        epoch0Keys.ClearKeyConfirmationKeys();
        Assert.Throws<InvalidOperationException>(() => epoch0Keys.CopyKcKeyA(new byte[32]));
        Assert.Throws<InvalidOperationException>(() => epoch0Keys.CopyKcKeyB(new byte[32]));
        Assert.Throws<InvalidOperationException>(() => epoch0Keys.ComputeKcA(tHash));
        Assert.Throws<InvalidOperationException>(() => epoch0Keys.ComputeKcB(tHash));

        // All 5 epoch 0 AEAD frames (REST C2H counter 0 & 1, REST H2C counter 0, LIVE C2H & H2C counter 0)
        AssertAeadFramesMatchVector(epoch0Keys, sessionId, 0u, outputs.GetProperty("aead_frames"));
    }

    [Fact]
    public void ResumptionKeySchedule_Epoch1And2_MatchIndependentVectorsAndRejectLowOrder()
    {
        using var doc = LoadVectors();
        var hs = doc.RootElement.GetProperty("handshake_v3");
        var hsInputs = hs.GetProperty("inputs");
        var hsOutputs = hs.GetProperty("outputs");

        var isk = FromHex(hsInputs.GetProperty("isk_hex").GetString()!);
        var tHash = FromHex(hsOutputs.GetProperty("t_hash_hex").GetString()!);

        AssistEpochKeys prevKeys = AssistKeySchedule.DeriveInitialKeys(isk, tHash);
        try
        {
            var epochEntries = doc.RootElement.GetProperty("resumption_epochs").EnumerateArray().ToArray();
            Assert.Equal(2, epochEntries.Length);

            foreach (var entry in epochEntries)
            {
                var epoch = entry.GetProperty("epoch").GetUInt32();
                var inputs = entry.GetProperty("inputs");
                var outputs = entry.GetProperty("outputs");

                var sessionId = inputs.GetProperty("session_id").GetString()!;
                var cNonce = FromHex(inputs.GetProperty("c_nonce_hex").GetString()!);
                var sNonce = FromHex(inputs.GetProperty("s_nonce_hex").GetString()!);
                var eClientPriv = FromHex(inputs.GetProperty("e_c_priv_hex").GetString()!);
                var eServerPriv = FromHex(inputs.GetProperty("e_s_priv_hex").GetString()!);
                var expectedLeaseHashHex = inputs.GetProperty("lease_hash_hex").GetString()!;

                // Deterministic preimage used by gen_vectors.py; assert its SHA-256 equals the fixture's lease_hash_hex.
                var leaseEnvelope = Encoding.UTF8.GetBytes($"nexus-assist-v3-vector-lease-envelope-epoch-{epoch}");
                Assert.Equal(expectedLeaseHashHex, Hex(SHA256.HashData(leaseEnvelope)));

                var eClientPub = X25519.DerivePublicKey(eClientPriv);
                var eServerPub = X25519.DerivePublicKey(eServerPriv);
                Assert.Equal(inputs.GetProperty("e_c_pub_hex").GetString(), Hex(eClientPub));
                Assert.Equal(inputs.GetProperty("e_s_pub_hex").GetString(), Hex(eServerPub));

                var dhClient = X25519.ScalarMultVfy(eClientPriv, eServerPub);
                var dhServer = X25519.ScalarMultVfy(eServerPriv, eClientPub);
                Assert.Equal(outputs.GetProperty("dh_shared_hex").GetString(), Hex(dhClient));
                Assert.Equal(outputs.GetProperty("dh_shared_hex").GetString(), Hex(dhServer));

                // MAC_R1 + forged MAC_R1 rejection
                var macR1 = prevKeys.ComputeResumptionInitMac(sessionId, epoch, cNonce, eClientPub, leaseEnvelope);
                Assert.Equal(outputs.GetProperty("mac_r1_hex").GetString(), Hex(macR1));
                Assert.True(prevKeys.VerifyResumptionInitMac(sessionId, epoch, cNonce, eClientPub, leaseEnvelope, macR1));

                var forgedMac = (byte[])macR1.Clone();
                forgedMac[0] ^= 0x01;
                Assert.False(prevKeys.VerifyResumptionInitMac(sessionId, epoch, cNonce, eClientPub, leaseEnvelope, forgedMac));

                // R_hash and psk_salt
                var rHash = AssistTranscript.ComputeResumptionHash(
                    sessionId, epoch, tHash, cNonce, sNonce, eClientPub, eServerPub, leaseEnvelope);
                Assert.Equal(outputs.GetProperty("r_hash_hex").GetString(), Hex(rHash));

                var prevResumptionSecret = new byte[AssistKeySchedule.KeyLength];
                var actualPskSalt = new byte[AssistKeySchedule.KeyLength];
                try
                {
                    prevKeys.CopyResumptionSecret(prevResumptionSecret);
                    AssistKeySchedule.DerivePskSalt(prevResumptionSecret, rHash, actualPskSalt);
                    Assert.Equal(outputs.GetProperty("psk_salt_hex").GetString(), Hex(actualPskSalt));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(prevResumptionSecret);
                    CryptographicOperations.ZeroMemory(actualPskSalt);
                }

                // Derive epoch N keys on both PC and Console sides
                var nextPc = prevKeys.DeriveNextResumptionKeysWithX25519(epoch, eServerPriv, eClientPub, rHash);
                using var nextConsole = prevKeys.DeriveNextResumptionKeysWithX25519(epoch, eClientPriv, eServerPub, rHash);

                Assert.Equal(epoch, nextPc.Epoch);
                AssertEpochKeysMatchVector(nextPc, outputs.GetProperty("keys"));
                AssertEpochKeysMatchVector(nextConsole, outputs.GetProperty("keys"));

                // KC_A_N and KC_B_N
                var kcA = nextPc.ComputeResumeKcA(rHash);
                var kcB = nextConsole.ComputeResumeKcB(rHash);
                Assert.Equal(outputs.GetProperty("kc_a_hex").GetString(), Hex(kcA));
                Assert.Equal(outputs.GetProperty("kc_b_hex").GetString(), Hex(kcB));
                Assert.True(nextConsole.VerifyResumeKcA(rHash, kcA));
                Assert.True(nextPc.VerifyResumeKcB(rHash, kcB));
                Assert.False(nextConsole.VerifyResumeKcB(rHash, kcA));
                Assert.False(nextPc.VerifyResumeKcA(rHash, kcB));

                // All 4 AEAD frames for this epoch
                AssertAeadFramesMatchVector(nextPc, sessionId, epoch, outputs.GetProperty("aead_frames"));

                if (epoch == 1)
                {
                    // Low-order ephemeral peer share aborts resumption
                    var lowOrderZero = new byte[32];
                    var lowOrderBit255 = FromHex("edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff");
                    Assert.Throws<CryptographicException>(() =>
                        prevKeys.DeriveNextResumptionKeysWithX25519(1, eServerPriv, lowOrderZero, rHash));
                    Assert.Throws<CryptographicException>(() =>
                        prevKeys.DeriveNextResumptionKeysWithX25519(1, eServerPriv, lowOrderBit255, rHash));

                    // Epoch 0 rejected in resumption helpers
                    Assert.Throws<ArgumentOutOfRangeException>(() =>
                        prevKeys.DeriveNextResumptionKeysWithX25519(0, eServerPriv, eClientPub, rHash));
                    Assert.Throws<ArgumentOutOfRangeException>(() =>
                        prevKeys.ComputeResumptionInitMac(sessionId, 0, cNonce, eClientPub, leaseEnvelope));
                }

                prevKeys.Dispose();
                prevKeys = nextPc;
            }
        }
        finally
        {
            prevKeys.Dispose();
        }
    }

    [Fact]
    public void EpochKeys_Dispose_ZeroizesThrowsObjectDisposed_AndEnforcesSafeApiSurface()
    {
        var isk = Enumerable.Range(0, 64).Select(i => (byte)(i + 1)).ToArray();
        var tHash = SHA256.HashData("dispose-test"u8);
        var keys = AssistKeySchedule.DeriveInitialKeys(isk, tHash);
        keys.Dispose();

        var buf = new byte[AssistKeySchedule.KeyLength];
        Assert.Throws<ObjectDisposedException>(() => keys.CopyKcKeyA(buf));
        Assert.Throws<ObjectDisposedException>(() => keys.CopyKcKeyB(buf));
        Assert.Throws<ObjectDisposedException>(() => keys.CopyRestClientToHost(buf));
        Assert.Throws<ObjectDisposedException>(() => keys.CopyRestHostToClient(buf));
        Assert.Throws<ObjectDisposedException>(() => keys.CopyLiveClientToHost(buf));
        Assert.Throws<ObjectDisposedException>(() => keys.CopyLiveHostToClient(buf));
        Assert.Throws<ObjectDisposedException>(() => keys.CopyResumeAuthKey(buf));
        Assert.Throws<ObjectDisposedException>(() => keys.CopyResumptionSecret(buf));
        Assert.Throws<ObjectDisposedException>(() => keys.CreateChannel(SessionId, SupportLeg.Rest, SupportDirection.HostToClient));

        // API surface checks from security review:
        // - AssistEpochKeys must not expose ReadOnlySpan<byte> properties pointing to internal buffers
        var spanProps = typeof(AssistEpochKeys)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(ReadOnlySpan<byte>))
            .ToArray();
        Assert.Empty(spanProps);

        // - DeriveResumptionKeys (raw dhShared) must not be public; only DeriveResumptionKeysWithX25519 is public
        Assert.Null(typeof(AssistKeySchedule).GetMethod("DeriveResumptionKeys", BindingFlags.Public | BindingFlags.Static));
        Assert.NotNull(typeof(AssistKeySchedule).GetMethod("DeriveResumptionKeysWithX25519", BindingFlags.Public | BindingFlags.Static));
    }

    [Fact]
    public async Task EpochKeys_ConcurrentAccessAndDispose_NeverExposesZeroizedKeyMaterial()
    {
        var isk = Enumerable.Repeat((byte)0xCD, 64).ToArray();
        var tHash = SHA256.HashData("concurrent-dispose-test"u8);
        var expectedKey = new byte[AssistKeySchedule.KeyLength];
        using (var baseline = AssistKeySchedule.DeriveInitialKeys(isk, tHash))
        {
            baseline.CopyRestHostToClient(expectedKey);
        }

        for (var i = 0; i < 64; i++)
        {
            var keys = AssistKeySchedule.DeriveInitialKeys(isk, tHash);
            var tRead = Task.Run(() =>
            {
                var copy = new byte[AssistKeySchedule.KeyLength];
                try
                {
                    keys.CopyRestHostToClient(copy);
                    Assert.Equal(expectedKey, copy);
                }
                catch (ObjectDisposedException)
                {
                    // Expected if Dispose won the lock first
                }
            });
            var tDispose = Task.Run(() => keys.Dispose());

            await Task.WhenAll(tRead, tDispose);
        }
    }

    [Theory]
    [InlineData(SupportLeg.Rest, 0u)]
    [InlineData(SupportLeg.Rest, 1u)]
    [InlineData(SupportLeg.Live, 0u)]
    [InlineData(SupportLeg.Live, 1u)]
    public void AeadChannel_RoundTrip_EdgePayloadSizes_BothLegsBothDirectionsAndEpochs(SupportLeg leg, uint epoch)
    {
        var h2c = SHA256.HashData("key-h2c"u8);
        var c2h = SHA256.HashData("key-c2h"u8);

        using var host = new SupportAeadChannel(h2c, c2h, SessionId, leg, SupportDirection.HostToClient, epoch);
        using var client = new SupportAeadChannel(c2h, h2c, SessionId, leg, SupportDirection.ClientToHost, epoch);

        byte[][] payloads =
        [
            Array.Empty<byte>(),
            "hello-assist-v3"u8.ToArray(),
            new byte[SupportAeadChannel.MaxFramePlaintextBytes],
        ];

        for (var i = 0; i < payloads.Length; i++)
        {
            var hFrame = host.Seal(payloads[i]);
            Assert.Equal((byte)SupportDirection.HostToClient, hFrame[0]);
            Assert.Equal((ulong)i, BinaryPrimitives.ReadUInt64BigEndian(hFrame.AsSpan(1, 8)));
            Assert.Equal(0, hFrame[9] | hFrame[10] | hFrame[11]);
            Assert.Equal(payloads[i], client.Open(hFrame));

            var cFrame = client.Seal(payloads[i]);
            Assert.Equal((byte)SupportDirection.ClientToHost, cFrame[0]);
            Assert.Equal((ulong)i, BinaryPrimitives.ReadUInt64BigEndian(cFrame.AsSpan(1, 8)));
            Assert.Equal(payloads[i], host.Open(cFrame));
        }
    }

    [Fact]
    public async Task AeadChannel_ConcurrentSealAndOpen_PreservesIntegrityAndSequentialCounters()
    {
        var h2c = SHA256.HashData("key-h2c-conc"u8);
        var c2h = SHA256.HashData("key-c2h-conc"u8);

        using var host = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Live, SupportDirection.HostToClient, 0);
        using var client = new SupportAeadChannel(c2h, h2c, SessionId, SupportLeg.Live, SupportDirection.ClientToHost, 0);

        const int totalFrames = 128;
        var sealedByCounter = new ConcurrentDictionary<ulong, (byte[] Frame, byte[] Plaintext)>();

        await Task.WhenAll(Enumerable.Range(0, totalFrames).Select(i => Task.Run(() =>
        {
            var pt = Encoding.UTF8.GetBytes($"frame-{i}");
            var frame = host.Seal(pt);
            var ctr = BinaryPrimitives.ReadUInt64BigEndian(frame.AsSpan(1, 8));
            Assert.True(sealedByCounter.TryAdd(ctr, (frame, pt)));
        })));

        Assert.Equal((ulong)totalFrames, host.SendCounter);
        Assert.Equal(totalFrames, sealedByCounter.Count);

        for (ulong c = 0; c < totalFrames; c++)
        {
            var (frame, expectedPt) = sealedByCounter[c];
            Assert.Equal(expectedPt, client.Open(frame));
        }
        Assert.Equal((ulong)totalFrames, client.ExpectedReceiveCounter);
    }

    [Fact]
    public void AeadChannel_Misuse_WrongDirection_WrongAad_Replay_Skip_BadNonce_AndFailClosed()
    {
        var h2c = SHA256.HashData("key-h2c-neg"u8);
        var c2h = SHA256.HashData("key-c2h-neg"u8);

        // Wrong direction (host trying to open its own HostToClient frame)
        using (var host = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        {
            var f = host.Seal("msg"u8);
            Assert.Throws<CryptographicException>(() => host.Open(f));
            Assert.True(host.IsFailed);
            Assert.False(host.CanSeal(1));
            // Fail-closed: subsequent Seal also rejected
            Assert.Throws<CryptographicException>(() => host.Seal("after-fail"u8));
        }

        // Wrong leg (AAD mismatch)
        using (var sender = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        using (var wrongLeg = new SupportAeadChannel(c2h, h2c, SessionId, SupportLeg.Live, SupportDirection.ClientToHost, 0))
        {
            var f = sender.Seal("msg"u8);
            Assert.Throws<AuthenticationTagMismatchException>(() => wrongLeg.Open(f));
            Assert.True(wrongLeg.IsFailed);
        }

        // Wrong epoch (AAD mismatch)
        using (var sender = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        using (var wrongEpoch = new SupportAeadChannel(c2h, h2c, SessionId, SupportLeg.Rest, SupportDirection.ClientToHost, 1))
        {
            var f = sender.Seal("msg"u8);
            Assert.Throws<AuthenticationTagMismatchException>(() => wrongEpoch.Open(f));
        }

        // Wrong session_id (AAD mismatch)
        using (var sender = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        using (var wrongSession = new SupportAeadChannel(c2h, h2c, "other-session-id", SupportLeg.Rest, SupportDirection.ClientToHost, 0))
        {
            var f = sender.Seal("msg"u8);
            Assert.Throws<AuthenticationTagMismatchException>(() => wrongSession.Open(f));
        }

        // Counter replay (counter == 0 twice)
        using (var sender = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        using (var receiver = new SupportAeadChannel(c2h, h2c, SessionId, SupportLeg.Rest, SupportDirection.ClientToHost, 0))
        {
            var f0 = sender.Seal("frame-0"u8);
            Assert.Equal("frame-0"u8.ToArray(), receiver.Open(f0));
            Assert.Throws<CryptographicException>(() => receiver.Open(f0));
            Assert.True(receiver.IsFailed);
        }

        // Counter skip (deliver frame 1 before frame 0)
        using (var sender = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        using (var receiver = new SupportAeadChannel(c2h, h2c, SessionId, SupportLeg.Rest, SupportDirection.ClientToHost, 0))
        {
            _ = sender.Seal("frame-0"u8);
            var f1 = sender.Seal("frame-1"u8);
            Assert.Throws<CryptographicException>(() => receiver.Open(f1));
        }

        // Non-zero reserved trailing nonce bytes [9..11]
        using (var sender = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        using (var receiver = new SupportAeadChannel(c2h, h2c, SessionId, SupportLeg.Rest, SupportDirection.ClientToHost, 0))
        {
            var f = sender.Seal("msg"u8);
            f[11] = 1;
            Assert.Throws<CryptographicException>(() => receiver.Open(f));
        }

        // Non-zero high counter bytes [1..5] (counter >= 2^24)
        using (var sender = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        using (var receiver = new SupportAeadChannel(c2h, h2c, SessionId, SupportLeg.Rest, SupportDirection.ClientToHost, 0))
        {
            var f = sender.Seal("msg"u8);
            f[5] = 1;
            Assert.Throws<CryptographicException>(() => receiver.Open(f));
        }

        // Tampered tag
        using (var sender = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        using (var receiver = new SupportAeadChannel(c2h, h2c, SessionId, SupportLeg.Rest, SupportDirection.ClientToHost, 0))
        {
            var f = sender.Seal("msg"u8);
            f[^1] ^= 0x80;
            Assert.Throws<AuthenticationTagMismatchException>(() => receiver.Open(f));
        }

        // Oversize plaintext (> 262,116 bytes) and undersize/oversize frames
        using (var ch = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        {
            Assert.False(ch.CanSeal(SupportAeadChannel.MaxFramePlaintextBytes + 1));
            Assert.False(ch.CanSeal(-1));
            Assert.Throws<CryptographicException>(() => ch.Seal(new byte[SupportAeadChannel.MaxFramePlaintextBytes + 1]));
        }

        using (var ch = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        {
            Assert.Throws<CryptographicException>(() => ch.Open(new byte[SupportAeadChannel.FrameOverhead - 1]));
        }

        using (var ch = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0))
        {
            Assert.Throws<CryptographicException>(() => ch.Open(new byte[SupportAeadChannel.MaxFrameBytes + 1]));
        }

        // Use after Dispose
        var disposed = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0);
        disposed.Dispose();
        Assert.False(disposed.CanSeal(1));
        Assert.Throws<ObjectDisposedException>(() => disposed.Seal("x"u8));
        Assert.Throws<ObjectDisposedException>(() => disposed.Open(new byte[SupportAeadChannel.FrameOverhead]));
    }

    [Fact]
    public void AeadChannel_PerKeyFrameAndByteLimits_WithRestRekeyHeadroomAndCanSealLookahead()
    {
        var h2c = SHA256.HashData("key-h2c-lim"u8);
        var c2h = SHA256.HashData("key-c2h-lim"u8);

        // REST frame headroom: stops normal traffic at MaxFramesPerKey - 1, allows 1 rekey signal
        using (var ch = new SupportAeadChannel(
            h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0,
            initialSendCounter: SupportAeadChannel.MaxFramesPerKey - 1,
            initialBytesSent: 0,
            initialRecvCounter: 0,
            initialBytesReceived: 0))
        {
            Assert.True(ch.NeedsRekey);
            Assert.False(ch.CanSeal(1));
            Assert.True(ch.CanSeal(32, isRekeySignal: true));
            var rekeyFrame = ch.Seal("{\"t\":\"rekey_required\"}"u8, isRekeySignal: true);
            Assert.Equal(SupportAeadChannel.MaxFramesPerKey, ch.SendCounter);
            Assert.True(rekeyFrame.Length > SupportAeadChannel.FrameOverhead);
            Assert.False(ch.CanSeal(1, isRekeySignal: true));
            Assert.Throws<CryptographicException>(() => ch.Seal("over"u8, isRekeySignal: true));
        }

        using (var ch = new SupportAeadChannel(
            h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0,
            initialSendCounter: SupportAeadChannel.MaxFramesPerKey - 1,
            initialBytesSent: 0,
            initialRecvCounter: 0,
            initialBytesReceived: 0))
        {
            Assert.Throws<CryptographicException>(() => ch.Seal("normal-blocked-by-headroom"u8));
        }

        // REST byte headroom lookahead: CanSeal catches crossing MaxBytesPerKey - 256 without failing the channel,
        // so the caller can send rekey_required on the reserved headroom.
        using (var ch = new SupportAeadChannel(
            h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0,
            initialSendCounter: 0,
            initialBytesSent: SupportAeadChannel.MaxBytesPerKey - SupportAeadChannel.RekeyHeadroomBytes - 10,
            initialRecvCounter: 0,
            initialBytesReceived: 0))
        {
            Assert.False(ch.NeedsRekey);
            Assert.True(ch.CanSeal(10));
            Assert.False(ch.CanSeal(11));
            Assert.False(ch.IsFailed);

            var rekeyPayload = "{\"t\":\"rekey_required\",\"reason\":\"key_limit\"}"u8;
            Assert.True(ch.CanSeal(rekeyPayload.Length, isRekeySignal: true));
            var rekey = ch.Seal(rekeyPayload, isRekeySignal: true);
            Assert.True(rekey.Length > SupportAeadChannel.FrameOverhead);
        }

        // Prospective receive byte-cap overflow rejected before decrypt
        using (var sender = new SupportAeadChannel(h2c, c2h, SessionId, SupportLeg.Live, SupportDirection.HostToClient, 0))
        using (var receiver = new SupportAeadChannel(
            c2h, h2c, SessionId, SupportLeg.Live, SupportDirection.ClientToHost, 0,
            initialSendCounter: 0,
            initialBytesSent: 0,
            initialRecvCounter: 0,
            initialBytesReceived: SupportAeadChannel.MaxBytesPerKey - 4))
        {
            var frame = sender.Seal("12345"u8); // 5 bytes > 4 remaining
            Assert.Throws<CryptographicException>(() => receiver.Open(frame));
            Assert.True(receiver.IsFailed);
        }
    }

    [Fact]
    public void WireEncoding_RejectsUnpairedSurrogatesAndLeadingBom()
    {
        var unpairedHigh = "abc\uD800def";
        var unpairedLow = "abc\uDC00def";
        var leadingBom = "\uFEFF" + SessionId;

        Assert.Throws<ArgumentException>(() => SupportAeadChannel.BuildAad(unpairedHigh, SupportLeg.Rest, SupportDirection.HostToClient, 0));
        Assert.Throws<ArgumentException>(() => SupportAeadChannel.BuildAad(unpairedLow, SupportLeg.Rest, SupportDirection.HostToClient, 0));
        Assert.Throws<ArgumentException>(() => SupportAeadChannel.BuildAad(leadingBom, SupportLeg.Rest, SupportDirection.HostToClient, 0));

        var fp = new byte[32];
        Assert.Throws<ArgumentException>(() => AssistTranscript.BuildChannelIdentifier(unpairedHigh, "4821", fp, fp));
        Assert.Throws<ArgumentException>(() => AssistTranscript.BuildChannelIdentifier(leadingBom, "4821", fp, fp));
    }
}
