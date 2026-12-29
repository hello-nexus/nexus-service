using System;
using System.Buffers;
using System.Security.Cryptography;

namespace Nexus.Service.Assist.Crypto;

/// <summary>
/// Nexus Assist v3 channel identifier, associated data, transcript hashes,
/// signature preimages, and resumption transcript/MAC builders (Spec Sections 3.2, 3.5, 3.6, 4.1).
/// </summary>
public static class AssistTranscript
{
    public const ushort ProtocolVersion = AssistWireEncoding.ProtocolVersion;
    public const int HashLength = 32;
    public const int NonceLength = 16;
    public const int ShareLength = 32;
    public const int SidLength = 32;

    private static ReadOnlySpan<byte> LabelCi => "nexus-assist-cpace-v3"u8;
    private static ReadOnlySpan<byte> LabelAda => "nexus-assist-ada-v3"u8;
    private static ReadOnlySpan<byte> LabelAdb => "nexus-assist-adb-v3"u8;
    private static ReadOnlySpan<byte> LabelRolePc => "pc"u8;
    private static ReadOnlySpan<byte> LabelRoleConsole => "console"u8;
    private static ReadOnlySpan<byte> LabelInitTranscript => "nexus-assist-init-transcript-v3"u8;
    private static ReadOnlySpan<byte> LabelTranscript => "nexus-assist-transcript-v3"u8;
    private static ReadOnlySpan<byte> LabelClientInitSig => "nexus-assist-client-init-v3"u8;
    private static ReadOnlySpan<byte> LabelServerCPaceSig => "nexus-assist-server-cpace-v3"u8;
    private static ReadOnlySpan<byte> LabelConsoleSig => "nexus-assist-console-sig-v3"u8;
    private static ReadOnlySpan<byte> LabelDeviceSig => "nexus-assist-device-sig-v3"u8;
    private static ReadOnlySpan<byte> LabelResumeInit => "nexus-assist-resume-init-v3"u8;
    private static ReadOnlySpan<byte> LabelResumeTranscript => "nexus-assist-resume-v3"u8;

    public static byte[] BuildChannelIdentifier(
        string brandId,
        string locator4,
        ReadOnlySpan<byte> deviceKeyFp,
        ReadOnlySpan<byte> consoleKeyFp)
    {
        if (string.IsNullOrEmpty(brandId))
            throw new ArgumentException("brandId must not be empty.", nameof(brandId));
        ValidateLocator4(locator4);
        AssistWireEncoding.ValidateLength(deviceKeyFp, HashLength, nameof(deviceKeyFp));
        AssistWireEncoding.ValidateLength(consoleKeyFp, HashLength, nameof(consoleKeyFp));

        var brandBytes = AssistWireEncoding.EncodeUtf8NoNul(brandId, nameof(brandId));
        var locatorBytes = AssistWireEncoding.EncodeAsciiNoNul(locator4, nameof(locator4));

        var writer = new ArrayBufferWriter<byte>(128);
        AssistWireEncoding.WriteRaw(writer, LabelCi);
        AssistWireEncoding.WriteLv16U16Be(writer, ProtocolVersion);
        AssistWireEncoding.WriteLv16(writer, brandBytes);
        AssistWireEncoding.WriteLv16(writer, locatorBytes);
        AssistWireEncoding.WriteLv16(writer, deviceKeyFp);
        AssistWireEncoding.WriteLv16(writer, consoleKeyFp);
        AssistWireEncoding.WriteLv16(writer, LabelRolePc);
        AssistWireEncoding.WriteLv16(writer, LabelRoleConsole);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] BuildSid(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce)
    {
        AssistWireEncoding.ValidateLength(clientNonce, NonceLength, nameof(clientNonce));
        AssistWireEncoding.ValidateLength(serverNonce, NonceLength, nameof(serverNonce));

        var sid = new byte[SidLength];
        clientNonce.CopyTo(sid);
        serverNonce.CopyTo(sid.AsSpan(NonceLength));
        return sid;
    }

    public static byte[] BuildInitiatorAd(
        string sessionId,
        string brandId,
        ReadOnlySpan<byte> deviceKeyFp,
        ReadOnlySpan<byte> deviceKeySpkiDer,
        ReadOnlySpan<byte> consoleKeyFp,
        string serviceVersion,
        string webCommit,
        ReadOnlySpan<byte> repCredHash,
        ReadOnlySpan<byte> leaseHash)
    {
        if (string.IsNullOrEmpty(sessionId))
            throw new ArgumentException("sessionId must not be empty.", nameof(sessionId));
        if (string.IsNullOrEmpty(brandId))
            throw new ArgumentException("brandId must not be empty.", nameof(brandId));
        if (deviceKeySpkiDer.IsEmpty)
            throw new ArgumentException("deviceKeySpkiDer must not be empty.", nameof(deviceKeySpkiDer));
        if (string.IsNullOrEmpty(serviceVersion))
            throw new ArgumentException("serviceVersion must not be empty.", nameof(serviceVersion));
        if (string.IsNullOrEmpty(webCommit))
            throw new ArgumentException("webCommit must not be empty.", nameof(webCommit));

        AssistWireEncoding.ValidateLength(deviceKeyFp, HashLength, nameof(deviceKeyFp));
        AssistWireEncoding.ValidateLength(consoleKeyFp, HashLength, nameof(consoleKeyFp));
        AssistWireEncoding.ValidateLength(repCredHash, HashLength, nameof(repCredHash));
        AssistWireEncoding.ValidateLength(leaseHash, HashLength, nameof(leaseHash));

        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));
        var brandBytes = AssistWireEncoding.EncodeUtf8NoNul(brandId, nameof(brandId));
        var versionBytes = AssistWireEncoding.EncodeUtf8NoNul(serviceVersion, nameof(serviceVersion));
        var commitBytes = AssistWireEncoding.EncodeUtf8NoNul(webCommit, nameof(webCommit));

        var writer = new ArrayBufferWriter<byte>(384);
        AssistWireEncoding.WriteRaw(writer, LabelAda);
        AssistWireEncoding.WriteU16Be(writer, ProtocolVersion);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteLv16(writer, brandBytes);
        AssistWireEncoding.WriteRaw(writer, deviceKeyFp);
        AssistWireEncoding.WriteLv16(writer, deviceKeySpkiDer);
        AssistWireEncoding.WriteRaw(writer, consoleKeyFp);
        AssistWireEncoding.WriteLv16(writer, versionBytes);
        AssistWireEncoding.WriteLv16(writer, commitBytes);
        AssistWireEncoding.WriteRaw(writer, repCredHash);
        AssistWireEncoding.WriteRaw(writer, leaseHash);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] BuildResponderAd(
        string sessionId,
        string brandId,
        ReadOnlySpan<byte> deviceKeyFp,
        ReadOnlySpan<byte> consoleKeyFp,
        string webCommit,
        ReadOnlySpan<byte> repCredHash,
        ReadOnlySpan<byte> leaseHash)
    {
        if (string.IsNullOrEmpty(sessionId))
            throw new ArgumentException("sessionId must not be empty.", nameof(sessionId));
        if (string.IsNullOrEmpty(brandId))
            throw new ArgumentException("brandId must not be empty.", nameof(brandId));
        if (string.IsNullOrEmpty(webCommit))
            throw new ArgumentException("webCommit must not be empty.", nameof(webCommit));

        AssistWireEncoding.ValidateLength(deviceKeyFp, HashLength, nameof(deviceKeyFp));
        AssistWireEncoding.ValidateLength(consoleKeyFp, HashLength, nameof(consoleKeyFp));
        AssistWireEncoding.ValidateLength(repCredHash, HashLength, nameof(repCredHash));
        AssistWireEncoding.ValidateLength(leaseHash, HashLength, nameof(leaseHash));

        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));
        var brandBytes = AssistWireEncoding.EncodeUtf8NoNul(brandId, nameof(brandId));
        var commitBytes = AssistWireEncoding.EncodeUtf8NoNul(webCommit, nameof(webCommit));

        var writer = new ArrayBufferWriter<byte>(256);
        AssistWireEncoding.WriteRaw(writer, LabelAdb);
        AssistWireEncoding.WriteU16Be(writer, ProtocolVersion);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteLv16(writer, brandBytes);
        AssistWireEncoding.WriteRaw(writer, deviceKeyFp);
        AssistWireEncoding.WriteRaw(writer, consoleKeyFp);
        AssistWireEncoding.WriteLv16(writer, commitBytes);
        AssistWireEncoding.WriteRaw(writer, repCredHash);
        AssistWireEncoding.WriteRaw(writer, leaseHash);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] ComputeInitTranscriptHash(
        ReadOnlySpan<byte> ci,
        ReadOnlySpan<byte> sid,
        ReadOnlySpan<byte> ya,
        ReadOnlySpan<byte> adA,
        ReadOnlySpan<byte> clientInitBytes)
    {
        if (ci.IsEmpty)
            throw new ArgumentException("CI must not be empty.", nameof(ci));
        AssistWireEncoding.ValidateLength(sid, SidLength, nameof(sid));
        AssistWireEncoding.ValidateLength(ya, ShareLength, nameof(ya));
        if (adA.IsEmpty)
            throw new ArgumentException("ADa must not be empty.", nameof(adA));
        if (clientInitBytes.IsEmpty)
            throw new ArgumentException("ClientInit bytes must not be empty.", nameof(clientInitBytes));

        Span<byte> clientInitHash = stackalloc byte[HashLength];
        SHA256.HashData(clientInitBytes, clientInitHash);

        var writer = new ArrayBufferWriter<byte>(LabelInitTranscript.Length + ci.Length + sid.Length + ya.Length + adA.Length + HashLength + 16);
        AssistWireEncoding.WriteRaw(writer, LabelInitTranscript);
        AssistWireEncoding.WriteLv16(writer, ci);
        AssistWireEncoding.WriteLv16(writer, sid);
        AssistWireEncoding.WriteLv16(writer, ya);
        AssistWireEncoding.WriteLv16(writer, adA);
        AssistWireEncoding.WriteRaw(writer, clientInitHash);
        return SHA256.HashData(writer.WrittenSpan);
    }

    public static byte[] ComputeTranscriptHash(
        ReadOnlySpan<byte> ci,
        ReadOnlySpan<byte> sid,
        ReadOnlySpan<byte> ya,
        ReadOnlySpan<byte> adA,
        ReadOnlySpan<byte> yb,
        ReadOnlySpan<byte> adB)
    {
        if (ci.IsEmpty)
            throw new ArgumentException("CI must not be empty.", nameof(ci));
        AssistWireEncoding.ValidateLength(sid, SidLength, nameof(sid));
        AssistWireEncoding.ValidateLength(ya, ShareLength, nameof(ya));
        if (adA.IsEmpty)
            throw new ArgumentException("ADa must not be empty.", nameof(adA));
        AssistWireEncoding.ValidateLength(yb, ShareLength, nameof(yb));
        if (adB.IsEmpty)
            throw new ArgumentException("ADb must not be empty.", nameof(adB));

        var writer = new ArrayBufferWriter<byte>(LabelTranscript.Length + ci.Length + sid.Length + ya.Length + adA.Length + yb.Length + adB.Length + 16);
        AssistWireEncoding.WriteRaw(writer, LabelTranscript);
        AssistWireEncoding.WriteLv16(writer, ci);
        AssistWireEncoding.WriteLv16(writer, sid);
        AssistWireEncoding.WriteLv16(writer, ya);
        AssistWireEncoding.WriteLv16(writer, adA);
        AssistWireEncoding.WriteLv16(writer, yb);
        AssistWireEncoding.WriteLv16(writer, adB);
        return SHA256.HashData(writer.WrittenSpan);
    }

    public static byte[] BuildClientInitSigInput(
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> repCredHash,
        ReadOnlySpan<byte> leaseHash)
    {
        AssistWireEncoding.ValidateLength(clientNonce, NonceLength, nameof(clientNonce));
        AssistWireEncoding.ValidateLength(repCredHash, HashLength, nameof(repCredHash));
        AssistWireEncoding.ValidateLength(leaseHash, HashLength, nameof(leaseHash));

        var writer = new ArrayBufferWriter<byte>(LabelClientInitSig.Length + 2 + NonceLength + HashLength * 2);
        AssistWireEncoding.WriteRaw(writer, LabelClientInitSig);
        AssistWireEncoding.WriteU16Be(writer, ProtocolVersion);
        AssistWireEncoding.WriteRaw(writer, clientNonce);
        AssistWireEncoding.WriteRaw(writer, repCredHash);
        AssistWireEncoding.WriteRaw(writer, leaseHash);
        return writer.WrittenSpan.ToArray();
    }

    public static byte[] BuildServerCPaceSigInput(ReadOnlySpan<byte> initTranscriptHash)
    {
        AssistWireEncoding.ValidateLength(initTranscriptHash, HashLength, nameof(initTranscriptHash));

        var result = new byte[LabelServerCPaceSig.Length + HashLength];
        LabelServerCPaceSig.CopyTo(result);
        initTranscriptHash.CopyTo(result.AsSpan(LabelServerCPaceSig.Length));
        return result;
    }

    public static byte[] BuildConsoleSigInput(ReadOnlySpan<byte> transcriptHash, ReadOnlySpan<byte> kcB)
    {
        AssistWireEncoding.ValidateLength(transcriptHash, HashLength, nameof(transcriptHash));
        AssistWireEncoding.ValidateLength(kcB, HashLength, nameof(kcB));

        var result = new byte[LabelConsoleSig.Length + HashLength * 2];
        LabelConsoleSig.CopyTo(result);
        transcriptHash.CopyTo(result.AsSpan(LabelConsoleSig.Length));
        kcB.CopyTo(result.AsSpan(LabelConsoleSig.Length + HashLength));
        return result;
    }

    public static byte[] BuildDeviceSigInput(ReadOnlySpan<byte> transcriptHash)
    {
        AssistWireEncoding.ValidateLength(transcriptHash, HashLength, nameof(transcriptHash));

        var result = new byte[LabelDeviceSig.Length + HashLength];
        LabelDeviceSig.CopyTo(result);
        transcriptHash.CopyTo(result.AsSpan(LabelDeviceSig.Length));
        return result;
    }

    public static byte[] ComputeResumptionInitMac(
        ReadOnlySpan<byte> resumeAuthKey,
        string sessionId,
        uint epoch,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> clientEphemeralPub,
        ReadOnlySpan<byte> leaseEnvelopeBytes)
    {
        AssistWireEncoding.ValidateLength(resumeAuthKey, HashLength, nameof(resumeAuthKey));
        if (string.IsNullOrEmpty(sessionId))
            throw new ArgumentException("sessionId must not be empty.", nameof(sessionId));
        if (epoch == 0)
            throw new ArgumentOutOfRangeException(nameof(epoch), "Resumption epoch must be >= 1.");
        AssistWireEncoding.ValidateLength(clientNonce, NonceLength, nameof(clientNonce));
        AssistWireEncoding.ValidateLength(clientEphemeralPub, ShareLength, nameof(clientEphemeralPub));
        if (leaseEnvelopeBytes.IsEmpty)
            throw new ArgumentException("leaseEnvelopeBytes must not be empty.", nameof(leaseEnvelopeBytes));

        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));
        Span<byte> leaseHash = stackalloc byte[HashLength];
        SHA256.HashData(leaseEnvelopeBytes, leaseHash);

        var writer = new ArrayBufferWriter<byte>(LabelResumeInit.Length + sessionBytes.Length + 96);
        AssistWireEncoding.WriteRaw(writer, LabelResumeInit);
        AssistWireEncoding.WriteU16Be(writer, ProtocolVersion);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteU32Be(writer, epoch);
        AssistWireEncoding.WriteRaw(writer, clientNonce);
        AssistWireEncoding.WriteRaw(writer, clientEphemeralPub);
        AssistWireEncoding.WriteRaw(writer, leaseHash);

        return HMACSHA256.HashData(resumeAuthKey, writer.WrittenSpan);
    }

    public static bool VerifyResumptionInitMac(
        ReadOnlySpan<byte> resumeAuthKey,
        string sessionId,
        uint epoch,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> clientEphemeralPub,
        ReadOnlySpan<byte> leaseEnvelopeBytes,
        ReadOnlySpan<byte> mac)
    {
        if (mac.Length != HashLength)
            return false;

        var expected = ComputeResumptionInitMac(resumeAuthKey, sessionId, epoch, clientNonce, clientEphemeralPub, leaseEnvelopeBytes);
        return CryptographicOperations.FixedTimeEquals(expected, mac);
    }

    public static byte[] ComputeResumptionHash(
        string sessionId,
        uint epoch,
        ReadOnlySpan<byte> transcriptHash,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientEphemeralPub,
        ReadOnlySpan<byte> serverEphemeralPub,
        ReadOnlySpan<byte> leaseEnvelopeBytes)
    {
        if (string.IsNullOrEmpty(sessionId))
            throw new ArgumentException("sessionId must not be empty.", nameof(sessionId));
        if (epoch == 0)
            throw new ArgumentOutOfRangeException(nameof(epoch), "Resumption epoch must be >= 1.");
        AssistWireEncoding.ValidateLength(transcriptHash, HashLength, nameof(transcriptHash));
        AssistWireEncoding.ValidateLength(clientNonce, NonceLength, nameof(clientNonce));
        AssistWireEncoding.ValidateLength(serverNonce, NonceLength, nameof(serverNonce));
        AssistWireEncoding.ValidateLength(clientEphemeralPub, ShareLength, nameof(clientEphemeralPub));
        AssistWireEncoding.ValidateLength(serverEphemeralPub, ShareLength, nameof(serverEphemeralPub));
        if (leaseEnvelopeBytes.IsEmpty)
            throw new ArgumentException("leaseEnvelopeBytes must not be empty.", nameof(leaseEnvelopeBytes));

        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));
        Span<byte> leaseHash = stackalloc byte[HashLength];
        SHA256.HashData(leaseEnvelopeBytes, leaseHash);

        var writer = new ArrayBufferWriter<byte>(LabelResumeTranscript.Length + sessionBytes.Length + 176);
        AssistWireEncoding.WriteRaw(writer, LabelResumeTranscript);
        AssistWireEncoding.WriteU16Be(writer, ProtocolVersion);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteU32Be(writer, epoch);
        AssistWireEncoding.WriteRaw(writer, transcriptHash);
        AssistWireEncoding.WriteRaw(writer, clientNonce);
        AssistWireEncoding.WriteRaw(writer, serverNonce);
        AssistWireEncoding.WriteRaw(writer, clientEphemeralPub);
        AssistWireEncoding.WriteRaw(writer, serverEphemeralPub);
        AssistWireEncoding.WriteRaw(writer, leaseHash);

        return SHA256.HashData(writer.WrittenSpan);
    }

    private static void ValidateLocator4(string locator4)
    {
        ArgumentNullException.ThrowIfNull(locator4);
        if (locator4.Length != 4)
            throw new ArgumentException("locator4 must be exactly 4 ASCII digits.", nameof(locator4));

        for (var i = 0; i < 4; i++)
        {
            if (locator4[i] < '0' || locator4[i] > '9')
                throw new ArgumentException("locator4 must contain only ASCII digits '0'-'9'.", nameof(locator4));
        }
    }
}
