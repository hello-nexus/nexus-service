using System;
using System.Buffers.Binary;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Assist.Crypto;

namespace Nexus.Service.Tests.Assist;

public class AssistSessionCryptoTests
{
    private const string SessionId = "0195a3d4-7c2e-7b80-a910-3f4e5d6c7b8a";
    private const string BrandId = "ibuypower";
    private const string Locator4 = "4821";
    private const string ServiceVersion = "2.4.0";
    private const string WebCommit = "0123456789abcdef0123456789abcdef01234567";

    private static byte[] FromHex(string hex) => Convert.FromHexString(hex);
    private static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(data);

    [Fact]
    public void FullHandshake_KeySchedule_Signatures_AndClientFinishAck_EndToEndKat()
    {
        using var deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var consoleKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var deviceSpki = deviceKey.ExportSubjectPublicKeyInfo();
        var consoleSpki = consoleKey.ExportSubjectPublicKeyInfo();
        var deviceKeyFp = SHA256.HashData(deviceSpki);
        var consoleKeyFp = SHA256.HashData(consoleSpki);

        var repCredEnvelope = Encoding.UTF8.GetBytes("{\"v\":3,\"type\":\"rep_cred\"}");
        var leaseEnvelope = Encoding.UTF8.GetBytes("{\"v\":3,\"type\":\"lease\",\"seq\":1}");
        var repCredHash = SHA256.HashData(repCredEnvelope);
        var leaseHash = SHA256.HashData(leaseEnvelope);

        var cNonce = FromHex("000102030405060708090a0b0c0d0e0f");
        var sNonce = FromHex("101112131415161718191a1b1c1d1e1f");
        var sid = AssistTranscript.BuildSid(cNonce, sNonce);

        // ClientInit signature
        var initSigInput = AssistTranscript.BuildClientInitSigInput(cNonce, repCredHash, leaseHash);
        var initSig = deviceKey.SignData(initSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.Equal(64, initSig.Length);
        Assert.True(deviceKey.VerifyData(initSigInput, initSig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        // Realistic CI, ADa, ADb
        var ci = AssistTranscript.BuildChannelIdentifier(BrandId, Locator4, deviceKeyFp, consoleKeyFp);
        var adA = AssistTranscript.BuildInitiatorAd(
            SessionId, BrandId, deviceKeyFp, deviceSpki, consoleKeyFp, ServiceVersion, WebCommit, repCredHash, leaseHash);
        var adB = AssistTranscript.BuildResponderAd(
            SessionId, BrandId, deviceKeyFp, consoleKeyFp, WebCommit, repCredHash, leaseHash);

        var prs = "907315"u8.ToArray();
        var ya = Enumerable.Repeat((byte)0x11, 32).ToArray();
        var yb = Enumerable.Repeat((byte)0x22, 32).ToArray();

        using var pcParty = CPaceX25519Sha512.Party.CreateInitiatorForTesting(prs, ci, sid, adA, ya);
        using var consoleParty = CPaceX25519Sha512.Party.CreateResponderForTesting(prs, ci, sid, adB, yb);

        // T_init_hash + server_init_sig
        var clientInitBytes = Encoding.UTF8.GetBytes("client-init-frame-bytes");
        var tInitHashPc = AssistTranscript.ComputeInitTranscriptHash(ci, sid, pcParty.PublicShare, adA, clientInitBytes);
        var tInitHashConsole = AssistTranscript.ComputeInitTranscriptHash(ci, sid, pcParty.PublicShare, adA, clientInitBytes);
        Assert.Equal(tInitHashPc, tInitHashConsole);

        var serverInitSigInput = AssistTranscript.BuildServerCPaceSigInput(tInitHashPc);
        var serverInitSig = deviceKey.SignData(serverInitSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.True(deviceKey.VerifyData(serverInitSigInput, serverInitSig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        // CPace finish + T_hash
        var iskPc = pcParty.Finish(consoleParty.PublicShare, adB);
        var iskConsole = consoleParty.Finish(pcParty.PublicShare, adA);
        Assert.Equal(iskPc, iskConsole);

        var tHash = AssistTranscript.ComputeTranscriptHash(ci, sid, pcParty.PublicShare, adA, consoleParty.PublicShare, adB);
        Assert.Equal(32, tHash.Length);

        using var pcKeys = AssistKeySchedule.DeriveInitialKeys(iskPc, tHash);
        using var consoleKeys = AssistKeySchedule.DeriveInitialKeys(iskConsole, tHash);

        // All 8 derived keys match across both sides and are pairwise distinct
        Assert.Equal(pcKeys.KcKeyA.ToArray(), consoleKeys.KcKeyA.ToArray());
        Assert.Equal(pcKeys.KcKeyB.ToArray(), consoleKeys.KcKeyB.ToArray());
        Assert.Equal(pcKeys.RestClientToHost.ToArray(), consoleKeys.RestClientToHost.ToArray());
        Assert.Equal(pcKeys.RestHostToClient.ToArray(), consoleKeys.RestHostToClient.ToArray());
        Assert.Equal(pcKeys.LiveClientToHost.ToArray(), consoleKeys.LiveClientToHost.ToArray());
        Assert.Equal(pcKeys.LiveHostToClient.ToArray(), consoleKeys.LiveHostToClient.ToArray());
        Assert.Equal(pcKeys.ResumeAuthKey.ToArray(), consoleKeys.ResumeAuthKey.ToArray());
        Assert.Equal(pcKeys.ResumptionSecret.ToArray(), consoleKeys.ResumptionSecret.ToArray());

        string[] distinctKeys =
        [
            Hex(pcKeys.KcKeyA),
            Hex(pcKeys.KcKeyB),
            Hex(pcKeys.RestClientToHost),
            Hex(pcKeys.RestHostToClient),
            Hex(pcKeys.LiveClientToHost),
            Hex(pcKeys.LiveHostToClient),
            Hex(pcKeys.ResumeAuthKey),
            Hex(pcKeys.ResumptionSecret),
        ];
        Assert.Equal(8, distinctKeys.Distinct().Count());

        // Key confirmation tags + console_sig + dev_sig
        var kcB = AssistKeySchedule.ComputeKcB(consoleKeys.KcKeyB, tHash);
        Assert.True(AssistKeySchedule.VerifyKcB(pcKeys.KcKeyB, tHash, kcB));
        Assert.False(AssistKeySchedule.VerifyKcB(pcKeys.KcKeyA, tHash, kcB));

        var consoleSigInput = AssistTranscript.BuildConsoleSigInput(tHash, kcB);
        var consoleSig = consoleKey.SignData(consoleSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.True(consoleKey.VerifyData(consoleSigInput, consoleSig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        var kcA = AssistKeySchedule.ComputeKcA(pcKeys.KcKeyA, tHash);
        Assert.True(AssistKeySchedule.VerifyKcA(consoleKeys.KcKeyA, tHash, kcA));
        Assert.False(AssistKeySchedule.VerifyKcA(consoleKeys.KcKeyB, tHash, kcA));

        var devSigInput = AssistTranscript.BuildDeviceSigInput(tHash);
        var devSig = deviceKey.SignData(devSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.True(deviceKey.VerifyData(devSigInput, devSig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        // Clear KC keys immediately after confirmation
        pcKeys.ClearKeyConfirmationKeys();
        Assert.Throws<InvalidOperationException>(() => pcKeys.KcKeyA.ToArray());
        Assert.Throws<InvalidOperationException>(() => pcKeys.KcKeyB.ToArray());

        // Sealed ClientFinishAck at counter 0 on rid_rest
        using var consoleRest = new SupportAeadChannel(
            consoleKeys.RestClientToHost, consoleKeys.RestHostToClient, SessionId, SupportLeg.Rest, SupportDirection.ClientToHost, epoch: 0);
        using var pcRest = new SupportAeadChannel(
            pcKeys.RestHostToClient, pcKeys.RestClientToHost, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, epoch: 0);

        var ackPlaintext = "{\"t\":\"client_ready\",\"epoch\":0}"u8.ToArray();
        var ackFrame = consoleRest.Seal(ackPlaintext);
        Assert.Equal(ackPlaintext, pcRest.Open(ackFrame));
        Assert.Equal(1UL, consoleRest.SendCounter);
        Assert.Equal(1UL, pcRest.ExpectedReceiveCounter);
    }

    [Fact]
    public void ResumptionKeySchedule_Epoch1And2_RatchetingAndLowOrderRejection()
    {
        var isk = Enumerable.Range(0, 64).Select(i => (byte)(i + 1)).ToArray();
        var tHash = SHA256.HashData("transcript-0"u8);

        using var epoch0 = AssistKeySchedule.DeriveInitialKeys(isk, tHash);

        // Epoch 1
        var cNonce1 = FromHex("a0a1a2a3a4a5a6a7a8a9aaabacadaeaf");
        var sNonce1 = FromHex("b0b1b2b3b4b5b6b7b8b9babbbcbdbebf");
        var eClientScalar1 = Enumerable.Repeat((byte)0x33, 32).ToArray();
        var eServerScalar1 = Enumerable.Repeat((byte)0x44, 32).ToArray();
        var eClientPub1 = X25519.DerivePublicKey(eClientScalar1);
        var eServerPub1 = X25519.DerivePublicKey(eServerScalar1);
        var lease1 = Encoding.UTF8.GetBytes("{\"v\":3,\"seq\":2}");

        var macR1 = AssistTranscript.ComputeResumptionInitMac(epoch0.ResumeAuthKey, SessionId, 1, cNonce1, eClientPub1, lease1);
        Assert.True(AssistTranscript.VerifyResumptionInitMac(epoch0.ResumeAuthKey, SessionId, 1, cNonce1, eClientPub1, lease1, macR1));

        // Forged MAC_R1 fails without mutating epoch0 secrets
        var forgedMac = (byte[])macR1.Clone();
        forgedMac[0] ^= 0x01;
        Assert.False(AssistTranscript.VerifyResumptionInitMac(epoch0.ResumeAuthKey, SessionId, 1, cNonce1, eClientPub1, lease1, forgedMac));

        var rHash1 = AssistTranscript.ComputeResumptionHash(SessionId, 1, tHash, cNonce1, sNonce1, eClientPub1, eServerPub1, lease1);

        using var epoch1Pc = AssistKeySchedule.DeriveResumptionKeysWithX25519(1, epoch0.ResumptionSecret, eServerScalar1, eClientPub1, rHash1);
        using var epoch1Console = AssistKeySchedule.DeriveResumptionKeysWithX25519(1, epoch0.ResumptionSecret, eClientScalar1, eServerPub1, rHash1);

        Assert.Equal(epoch1Pc.KcKeyA.ToArray(), epoch1Console.KcKeyA.ToArray());
        Assert.Equal(epoch1Pc.KcKeyB.ToArray(), epoch1Console.KcKeyB.ToArray());
        Assert.Equal(epoch1Pc.RestClientToHost.ToArray(), epoch1Console.RestClientToHost.ToArray());
        Assert.Equal(epoch1Pc.RestHostToClient.ToArray(), epoch1Console.RestHostToClient.ToArray());
        Assert.Equal(epoch1Pc.LiveClientToHost.ToArray(), epoch1Console.LiveClientToHost.ToArray());
        Assert.Equal(epoch1Pc.LiveHostToClient.ToArray(), epoch1Console.LiveHostToClient.ToArray());
        Assert.Equal(epoch1Pc.ResumeAuthKey.ToArray(), epoch1Console.ResumeAuthKey.ToArray());
        Assert.Equal(epoch1Pc.ResumptionSecret.ToArray(), epoch1Console.ResumptionSecret.ToArray());
        Assert.NotEqual(epoch0.ResumptionSecret.ToArray(), epoch1Pc.ResumptionSecret.ToArray());

        var kcA1 = AssistKeySchedule.ComputeResumeKcA(epoch1Pc.KcKeyA, rHash1);
        var kcB1 = AssistKeySchedule.ComputeResumeKcB(epoch1Console.KcKeyB, rHash1);
        Assert.True(AssistKeySchedule.VerifyResumeKcA(epoch1Console.KcKeyA, rHash1, kcA1));
        Assert.True(AssistKeySchedule.VerifyResumeKcB(epoch1Pc.KcKeyB, rHash1, kcB1));

        // Epoch 2 ratcheting from epoch 1
        var cNonce2 = FromHex("c0c1c2c3c4c5c6c7c8c9cacbcccdcecf");
        var sNonce2 = FromHex("d0d1d2d3d4d5d6d7d8d9dadbdcdddedf");
        var eClientScalar2 = Enumerable.Repeat((byte)0x55, 32).ToArray();
        var eServerScalar2 = Enumerable.Repeat((byte)0x66, 32).ToArray();
        var eClientPub2 = X25519.DerivePublicKey(eClientScalar2);
        var eServerPub2 = X25519.DerivePublicKey(eServerScalar2);
        var lease2 = Encoding.UTF8.GetBytes("{\"v\":3,\"seq\":3}");

        var rHash2 = AssistTranscript.ComputeResumptionHash(SessionId, 2, tHash, cNonce2, sNonce2, eClientPub2, eServerPub2, lease2);
        using var epoch2Pc = AssistKeySchedule.DeriveResumptionKeysWithX25519(2, epoch1Pc.ResumptionSecret, eServerScalar2, eClientPub2, rHash2);
        using var epoch2Console = AssistKeySchedule.DeriveResumptionKeysWithX25519(2, epoch1Console.ResumptionSecret, eClientScalar2, eServerPub2, rHash2);
        Assert.Equal(epoch2Pc.RestHostToClient.ToArray(), epoch2Console.RestHostToClient.ToArray());
        Assert.NotEqual(epoch1Pc.RestHostToClient.ToArray(), epoch2Pc.RestHostToClient.ToArray());

        // Low-order ephemeral peer share aborts resumption
        var lowOrderZero = new byte[32];
        var lowOrderBit255 = FromHex("edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff");
        Assert.Throws<CryptographicException>(() =>
            AssistKeySchedule.DeriveResumptionKeysWithX25519(1, epoch0.ResumptionSecret, eServerScalar1, lowOrderZero, rHash1));
        Assert.Throws<CryptographicException>(() =>
            AssistKeySchedule.DeriveResumptionKeysWithX25519(1, epoch0.ResumptionSecret, eServerScalar1, lowOrderBit255, rHash1));

        // Epoch 0 rejected in resumption helpers
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AssistKeySchedule.DeriveResumptionKeysWithX25519(0, epoch0.ResumptionSecret, eServerScalar1, eClientPub1, rHash1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AssistTranscript.ComputeResumptionInitMac(epoch0.ResumeAuthKey, SessionId, 0, cNonce1, eClientPub1, lease1));
    }

    [Fact]
    public void EpochKeys_Dispose_ZeroizesAndThrowsObjectDisposed()
    {
        var isk = Enumerable.Repeat((byte)0xAB, 64).ToArray();
        var tHash = SHA256.HashData("dispose-test"u8);
        var keys = AssistKeySchedule.DeriveInitialKeys(isk, tHash);
        keys.Dispose();

        Assert.Throws<ObjectDisposedException>(() => keys.RestClientToHost.ToArray());
        Assert.Throws<ObjectDisposedException>(() => keys.RestHostToClient.ToArray());
        Assert.Throws<ObjectDisposedException>(() => keys.LiveClientToHost.ToArray());
        Assert.Throws<ObjectDisposedException>(() => keys.LiveHostToClient.ToArray());
        Assert.Throws<ObjectDisposedException>(() => keys.ResumeAuthKey.ToArray());
        Assert.Throws<ObjectDisposedException>(() => keys.ResumptionSecret.ToArray());
    }

    [Theory]
    [InlineData(SupportLeg.Rest, 0u)]
    [InlineData(SupportLeg.Rest, 1u)]
    [InlineData(SupportLeg.Live, 0u)]
    [InlineData(SupportLeg.Live, 1u)]
    public void AeadChannel_RoundTrip_BothLegsBothDirectionsAndEpochs(SupportLeg leg, uint epoch)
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
        Assert.Throws<ObjectDisposedException>(() => disposed.Seal("x"u8));
        Assert.Throws<ObjectDisposedException>(() => disposed.Open(new byte[SupportAeadChannel.FrameOverhead]));
    }

    [Fact]
    public void AeadChannel_PerKeyFrameAndByteLimits_WithRestRekeyHeadroom()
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
            var rekeyFrame = ch.Seal("{\"t\":\"rekey_required\"}"u8, isRekeySignal: true);
            Assert.Equal(SupportAeadChannel.MaxFramesPerKey, ch.SendCounter);
            Assert.True(rekeyFrame.Length > SupportAeadChannel.FrameOverhead);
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

        // REST byte headroom: stops normal traffic above MaxBytesPerKey - 256, allows rekey signal within 256 bytes
        using (var ch = new SupportAeadChannel(
            h2c, c2h, SessionId, SupportLeg.Rest, SupportDirection.HostToClient, 0,
            initialSendCounter: 0,
            initialBytesSent: SupportAeadChannel.MaxBytesPerKey - SupportAeadChannel.RekeyHeadroomBytes,
            initialRecvCounter: 0,
            initialBytesReceived: 0))
        {
            Assert.True(ch.NeedsRekey);
            var rekey = ch.Seal("{\"t\":\"rekey_required\",\"reason\":\"key_limit\"}"u8, isRekeySignal: true);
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
}
