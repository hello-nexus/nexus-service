using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Session;

public enum HandshakeMessageType : byte
{
    ClientInit = 0x01,
    ServerCPace = 0x02,
    ClientCPace = 0x03,
    ServerFinish = 0x04,
    ResumptionInit = 0x11,
    ResumptionResponse = 0x12,
    ResumptionFinish = 0x13,
    HandshakeAbort = 0xFF,
}

public enum HandshakeAbortCode : byte
{
    ProtocolVersionUnsupported = 0x01,
    CredentialOrLeaseInvalid = 0x02,
    AuthenticationOrKeyConfirmationFailed = 0x03,
    OfferExpiredOrBurned = 0x04,
    InvalidPeerShareOrCryptoAbort = 0x05,
    ResumptionRejected = 0x07,
}

public sealed record ClientInitMessage(
    ushort ProtocolVersion,
    byte[] ClientNonce,
    byte[] RepCredentialEnvelope,
    byte[] LeaseEnvelope,
    byte[] ConsoleKeySpkiDer,
    byte[] InitSignature);

public sealed record ServerCPaceMessage(
    byte[] ServerNonce,
    byte[] Ya,
    byte[] AdA,
    byte[] ServerInitSignature);

public sealed record ClientCPaceMessage(
    byte[] Yb,
    byte[] AdB,
    byte[] KcB,
    byte[] ConsoleSignature);

public sealed record ServerFinishMessage(
    byte[] KcA,
    byte[] DeviceSignature);

public sealed record ResumptionInitMessage(
    ushort ProtocolVersion,
    string SessionId,
    uint Epoch,
    byte[] ClientNonce,
    byte[] ClientEphemeralPub,
    byte[] LeaseEnvelope,
    byte[] MacR1);

public sealed record ResumptionResponseMessage(
    byte[] ServerNonce,
    byte[] ServerEphemeralPub,
    byte[] KcAN);

public sealed record ResumptionFinishMessage(
    byte[] KcBN);

public sealed record ParsedInitiatorAd(
    ushort ProtocolVersion,
    string SessionId,
    string BrandId,
    byte[] DeviceKeyFp,
    byte[] DeviceKeySpkiDer,
    byte[] ConsoleKeyFp,
    string ServiceVersion,
    string WebCommit,
    byte[] RepCredHash,
    byte[] LeaseHash);

public sealed record ParsedResponderAd(
    ushort ProtocolVersion,
    string SessionId,
    string BrandId,
    byte[] DeviceKeyFp,
    byte[] ConsoleKeyFp,
    string WebCommit,
    byte[] RepCredHash,
    byte[] LeaseHash);

/// <summary>
/// Strict binary wire codecs for Nexus Assist v3 initial handshake (Section 3.5),
/// resumption handshake (Section 4.1), and ADa/ADb parsers (Section 3.2).
/// Every decoder enforces exact bounds and zero trailing bytes.
/// </summary>
public static class AssistHandshakeWire
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static ReadOnlySpan<byte> LabelAda => "nexus-assist-ada-v3"u8;
    private static ReadOnlySpan<byte> LabelAdb => "nexus-assist-adb-v3"u8;

    public static byte[] EncodeClientInit(
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> repCredEnvelope,
        ReadOnlySpan<byte> leaseEnvelope,
        ReadOnlySpan<byte> consoleKeySpkiDer,
        ReadOnlySpan<byte> initSig,
        ushort protocolVersion = AssistWireEncoding.ProtocolVersion)
    {
        AssistWireEncoding.ValidateLength(clientNonce, AssistTranscript.NonceLength, nameof(clientNonce));
        AssistWireEncoding.ValidateLength(initSig, SignedEnvelope.SignatureLength, nameof(initSig));

        var writer = new ArrayBufferWriter<byte>(1 + 2 + 16 + 2 + repCredEnvelope.Length + 2 + leaseEnvelope.Length + 2 + consoleKeySpkiDer.Length + 64);
        AssistWireEncoding.WriteU8(writer, (byte)HandshakeMessageType.ClientInit);
        AssistWireEncoding.WriteU16Be(writer, protocolVersion);
        AssistWireEncoding.WriteRaw(writer, clientNonce);
        AssistWireEncoding.WriteLv16(writer, repCredEnvelope);
        AssistWireEncoding.WriteLv16(writer, leaseEnvelope);
        AssistWireEncoding.WriteLv16(writer, consoleKeySpkiDer);
        AssistWireEncoding.WriteRaw(writer, initSig);
        return writer.WrittenSpan.ToArray();
    }

    public static bool TryDecodeClientInit(
        ReadOnlySpan<byte> frame,
        out ClientInitMessage? message,
        out HandshakeAbortCode abortCode,
        out string? error)
    {
        message = null;
        abortCode = HandshakeAbortCode.ProtocolVersionUnsupported;
        if (frame.Length < 1 + 2 + AssistTranscript.NonceLength + 6 + SignedEnvelope.SignatureLength)
        {
            error = "ClientInit frame is truncated.";
            return false;
        }
        if (frame[0] != (byte)HandshakeMessageType.ClientInit)
        {
            error = "Unexpected message type for ClientInit.";
            return false;
        }

        var offset = 1;
        var version = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        offset += 2;
        if (version != AssistWireEncoding.ProtocolVersion)
        {
            error = $"Unsupported protocol version 0x{version:X4}.";
            abortCode = HandshakeAbortCode.ProtocolVersionUnsupported;
            return false;
        }

        var cNonce = frame.Slice(offset, AssistTranscript.NonceLength).ToArray();
        offset += AssistTranscript.NonceLength;

        if (!TryReadLv16(frame, ref offset, out var repCredEnv) || repCredEnv.Length == 0)
        {
            error = "ClientInit rep_credential_envelope is missing or truncated.";
            return false;
        }
        if (!TryReadLv16(frame, ref offset, out var leaseEnv) || leaseEnv.Length == 0)
        {
            error = "ClientInit lease_envelope is missing or truncated.";
            return false;
        }
        if (!TryReadLv16(frame, ref offset, out var consoleSpki) || consoleSpki.Length == 0)
        {
            error = "ClientInit console_key_spki_der is missing or truncated.";
            return false;
        }
        if (frame.Length - offset != SignedEnvelope.SignatureLength)
        {
            error = "ClientInit signature length mismatch or trailing bytes present.";
            abortCode = HandshakeAbortCode.ProtocolVersionUnsupported;
            return false;
        }

        var initSig = frame.Slice(offset, SignedEnvelope.SignatureLength).ToArray();
        message = new ClientInitMessage(
            version,
            cNonce,
            repCredEnv.ToArray(),
            leaseEnv.ToArray(),
            consoleSpki.ToArray(),
            initSig);
        error = null;
        return true;
    }

    public static byte[] EncodeServerCPace(
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> ya,
        ReadOnlySpan<byte> adA,
        ReadOnlySpan<byte> serverInitSig)
    {
        AssistWireEncoding.ValidateLength(serverNonce, AssistTranscript.NonceLength, nameof(serverNonce));
        AssistWireEncoding.ValidateLength(ya, AssistTranscript.ShareLength, nameof(ya));
        AssistWireEncoding.ValidateLength(serverInitSig, SignedEnvelope.SignatureLength, nameof(serverInitSig));

        var writer = new ArrayBufferWriter<byte>(1 + 16 + 32 + 2 + adA.Length + 64);
        AssistWireEncoding.WriteU8(writer, (byte)HandshakeMessageType.ServerCPace);
        AssistWireEncoding.WriteRaw(writer, serverNonce);
        AssistWireEncoding.WriteRaw(writer, ya);
        AssistWireEncoding.WriteLv16(writer, adA);
        AssistWireEncoding.WriteRaw(writer, serverInitSig);
        return writer.WrittenSpan.ToArray();
    }

    public static bool TryDecodeServerCPace(
        ReadOnlySpan<byte> frame,
        out ServerCPaceMessage? message,
        out string? error)
    {
        message = null;
        if (frame.Length < 1 + AssistTranscript.NonceLength + AssistTranscript.ShareLength + 2 + SignedEnvelope.SignatureLength)
        {
            error = "ServerCPace frame is truncated.";
            return false;
        }
        if (frame[0] != (byte)HandshakeMessageType.ServerCPace)
        {
            error = "Unexpected message type for ServerCPace.";
            return false;
        }

        var offset = 1;
        var sNonce = frame.Slice(offset, AssistTranscript.NonceLength).ToArray();
        offset += AssistTranscript.NonceLength;
        var ya = frame.Slice(offset, AssistTranscript.ShareLength).ToArray();
        offset += AssistTranscript.ShareLength;

        if (!TryReadLv16(frame, ref offset, out var adA) || adA.Length == 0)
        {
            error = "ServerCPace ADa is missing or truncated.";
            return false;
        }
        if (frame.Length - offset != SignedEnvelope.SignatureLength)
        {
            error = "ServerCPace signature length mismatch or trailing bytes present.";
            return false;
        }

        var sig = frame.Slice(offset, SignedEnvelope.SignatureLength).ToArray();
        message = new ServerCPaceMessage(sNonce, ya, adA.ToArray(), sig);
        error = null;
        return true;
    }

    public static byte[] EncodeClientCPace(
        ReadOnlySpan<byte> yb,
        ReadOnlySpan<byte> adB,
        ReadOnlySpan<byte> kcB,
        ReadOnlySpan<byte> consoleSig)
    {
        AssistWireEncoding.ValidateLength(yb, AssistTranscript.ShareLength, nameof(yb));
        AssistWireEncoding.ValidateLength(kcB, AssistKeySchedule.TagLength, nameof(kcB));
        AssistWireEncoding.ValidateLength(consoleSig, SignedEnvelope.SignatureLength, nameof(consoleSig));

        var writer = new ArrayBufferWriter<byte>(1 + 32 + 2 + adB.Length + 32 + 64);
        AssistWireEncoding.WriteU8(writer, (byte)HandshakeMessageType.ClientCPace);
        AssistWireEncoding.WriteRaw(writer, yb);
        AssistWireEncoding.WriteLv16(writer, adB);
        AssistWireEncoding.WriteRaw(writer, kcB);
        AssistWireEncoding.WriteRaw(writer, consoleSig);
        return writer.WrittenSpan.ToArray();
    }

    public static bool TryDecodeClientCPace(
        ReadOnlySpan<byte> frame,
        out ClientCPaceMessage? message,
        out string? error)
    {
        message = null;
        if (frame.Length < 1 + AssistTranscript.ShareLength + 2 + AssistKeySchedule.TagLength + SignedEnvelope.SignatureLength)
        {
            error = "ClientCPace frame is truncated.";
            return false;
        }
        if (frame[0] != (byte)HandshakeMessageType.ClientCPace)
        {
            error = "Unexpected message type for ClientCPace.";
            return false;
        }

        var offset = 1;
        var yb = frame.Slice(offset, AssistTranscript.ShareLength).ToArray();
        offset += AssistTranscript.ShareLength;

        if (!TryReadLv16(frame, ref offset, out var adB) || adB.Length == 0)
        {
            error = "ClientCPace ADb is missing or truncated.";
            return false;
        }
        if (frame.Length - offset != AssistKeySchedule.TagLength + SignedEnvelope.SignatureLength)
        {
            error = "ClientCPace tag/signature length mismatch or trailing bytes present.";
            return false;
        }

        var kcB = frame.Slice(offset, AssistKeySchedule.TagLength).ToArray();
        offset += AssistKeySchedule.TagLength;
        var consoleSig = frame.Slice(offset, SignedEnvelope.SignatureLength).ToArray();

        message = new ClientCPaceMessage(yb, adB.ToArray(), kcB, consoleSig);
        error = null;
        return true;
    }

    public static byte[] EncodeServerFinish(ReadOnlySpan<byte> kcA, ReadOnlySpan<byte> devSig)
    {
        AssistWireEncoding.ValidateLength(kcA, AssistKeySchedule.TagLength, nameof(kcA));
        AssistWireEncoding.ValidateLength(devSig, SignedEnvelope.SignatureLength, nameof(devSig));

        var frame = new byte[1 + AssistKeySchedule.TagLength + SignedEnvelope.SignatureLength];
        frame[0] = (byte)HandshakeMessageType.ServerFinish;
        kcA.CopyTo(frame.AsSpan(1, AssistKeySchedule.TagLength));
        devSig.CopyTo(frame.AsSpan(1 + AssistKeySchedule.TagLength, SignedEnvelope.SignatureLength));
        return frame;
    }

    public static bool TryDecodeServerFinish(
        ReadOnlySpan<byte> frame,
        out ServerFinishMessage? message,
        out string? error)
    {
        message = null;
        var expected = 1 + AssistKeySchedule.TagLength + SignedEnvelope.SignatureLength;
        if (frame.Length != expected)
        {
            error = $"ServerFinish frame length must be {expected} bytes.";
            return false;
        }
        if (frame[0] != (byte)HandshakeMessageType.ServerFinish)
        {
            error = "Unexpected message type for ServerFinish.";
            return false;
        }

        message = new ServerFinishMessage(
            frame.Slice(1, AssistKeySchedule.TagLength).ToArray(),
            frame.Slice(1 + AssistKeySchedule.TagLength, SignedEnvelope.SignatureLength).ToArray());
        error = null;
        return true;
    }

    public static byte[] EncodeResumptionInit(
        string sessionId,
        uint epoch,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> clientEphemeralPub,
        ReadOnlySpan<byte> leaseEnvelope,
        ReadOnlySpan<byte> macR1,
        ushort protocolVersion = AssistWireEncoding.ProtocolVersion)
    {
        AssistWireEncoding.ValidateLength(clientNonce, AssistTranscript.NonceLength, nameof(clientNonce));
        AssistWireEncoding.ValidateLength(clientEphemeralPub, AssistTranscript.ShareLength, nameof(clientEphemeralPub));
        AssistWireEncoding.ValidateLength(macR1, AssistKeySchedule.TagLength, nameof(macR1));
        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));

        var writer = new ArrayBufferWriter<byte>(1 + 2 + 2 + sessionBytes.Length + 4 + 16 + 32 + 2 + leaseEnvelope.Length + 32);
        AssistWireEncoding.WriteU8(writer, (byte)HandshakeMessageType.ResumptionInit);
        AssistWireEncoding.WriteU16Be(writer, protocolVersion);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteU32Be(writer, epoch);
        AssistWireEncoding.WriteRaw(writer, clientNonce);
        AssistWireEncoding.WriteRaw(writer, clientEphemeralPub);
        AssistWireEncoding.WriteLv16(writer, leaseEnvelope);
        AssistWireEncoding.WriteRaw(writer, macR1);
        return writer.WrittenSpan.ToArray();
    }

    public static bool TryDecodeResumptionInit(
        ReadOnlySpan<byte> frame,
        out ResumptionInitMessage? message,
        out string? error)
    {
        message = null;
        if (frame.Length < 1 + 2 + 2 + 4 + AssistTranscript.NonceLength + AssistTranscript.ShareLength + 2 + AssistKeySchedule.TagLength)
        {
            error = "ResumptionInit frame is truncated.";
            return false;
        }
        if (frame[0] != (byte)HandshakeMessageType.ResumptionInit)
        {
            error = "Unexpected message type for ResumptionInit.";
            return false;
        }

        var offset = 1;
        var version = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        offset += 2;
        if (!TryReadLv16Utf8(frame, ref offset, out var sessionId) || string.IsNullOrEmpty(sessionId))
        {
            error = "ResumptionInit session_id is invalid.";
            return false;
        }
        if (frame.Length - offset < 4 + AssistTranscript.NonceLength + AssistTranscript.ShareLength + 2 + AssistKeySchedule.TagLength)
        {
            error = "ResumptionInit frame is truncated after session_id.";
            return false;
        }

        var epoch = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4));
        offset += 4;
        var cNonce = frame.Slice(offset, AssistTranscript.NonceLength).ToArray();
        offset += AssistTranscript.NonceLength;
        var ec = frame.Slice(offset, AssistTranscript.ShareLength).ToArray();
        offset += AssistTranscript.ShareLength;

        if (!TryReadLv16(frame, ref offset, out var leaseEnv) || leaseEnv.Length == 0)
        {
            error = "ResumptionInit lease_envelope is missing or truncated.";
            return false;
        }
        if (frame.Length - offset != AssistKeySchedule.TagLength)
        {
            error = "ResumptionInit MAC_R1 length mismatch or trailing bytes present.";
            return false;
        }

        var macR1 = frame.Slice(offset, AssistKeySchedule.TagLength).ToArray();
        message = new ResumptionInitMessage(version, sessionId, epoch, cNonce, ec, leaseEnv.ToArray(), macR1);
        error = null;
        return true;
    }

    public static byte[] EncodeResumptionResponse(
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> serverEphemeralPub,
        ReadOnlySpan<byte> kcAN)
    {
        AssistWireEncoding.ValidateLength(serverNonce, AssistTranscript.NonceLength, nameof(serverNonce));
        AssistWireEncoding.ValidateLength(serverEphemeralPub, AssistTranscript.ShareLength, nameof(serverEphemeralPub));
        AssistWireEncoding.ValidateLength(kcAN, AssistKeySchedule.TagLength, nameof(kcAN));

        var frame = new byte[1 + AssistTranscript.NonceLength + AssistTranscript.ShareLength + AssistKeySchedule.TagLength];
        frame[0] = (byte)HandshakeMessageType.ResumptionResponse;
        serverNonce.CopyTo(frame.AsSpan(1, AssistTranscript.NonceLength));
        serverEphemeralPub.CopyTo(frame.AsSpan(1 + AssistTranscript.NonceLength, AssistTranscript.ShareLength));
        kcAN.CopyTo(frame.AsSpan(1 + AssistTranscript.NonceLength + AssistTranscript.ShareLength, AssistKeySchedule.TagLength));
        return frame;
    }

    public static bool TryDecodeResumptionResponse(
        ReadOnlySpan<byte> frame,
        out ResumptionResponseMessage? message,
        out string? error)
    {
        message = null;
        var expected = 1 + AssistTranscript.NonceLength + AssistTranscript.ShareLength + AssistKeySchedule.TagLength;
        if (frame.Length != expected)
        {
            error = $"ResumptionResponse length must be {expected} bytes.";
            return false;
        }
        if (frame[0] != (byte)HandshakeMessageType.ResumptionResponse)
        {
            error = "Unexpected message type for ResumptionResponse.";
            return false;
        }

        message = new ResumptionResponseMessage(
            frame.Slice(1, AssistTranscript.NonceLength).ToArray(),
            frame.Slice(1 + AssistTranscript.NonceLength, AssistTranscript.ShareLength).ToArray(),
            frame.Slice(1 + AssistTranscript.NonceLength + AssistTranscript.ShareLength, AssistKeySchedule.TagLength).ToArray());
        error = null;
        return true;
    }

    public static byte[] EncodeResumptionFinish(ReadOnlySpan<byte> kcBN)
    {
        AssistWireEncoding.ValidateLength(kcBN, AssistKeySchedule.TagLength, nameof(kcBN));
        var frame = new byte[1 + AssistKeySchedule.TagLength];
        frame[0] = (byte)HandshakeMessageType.ResumptionFinish;
        kcBN.CopyTo(frame.AsSpan(1, AssistKeySchedule.TagLength));
        return frame;
    }

    public static bool TryDecodeResumptionFinish(
        ReadOnlySpan<byte> frame,
        out ResumptionFinishMessage? message,
        out string? error)
    {
        message = null;
        var expected = 1 + AssistKeySchedule.TagLength;
        if (frame.Length != expected)
        {
            error = $"ResumptionFinish length must be {expected} bytes.";
            return false;
        }
        if (frame[0] != (byte)HandshakeMessageType.ResumptionFinish)
        {
            error = "Unexpected message type for ResumptionFinish.";
            return false;
        }

        message = new ResumptionFinishMessage(frame.Slice(1, AssistKeySchedule.TagLength).ToArray());
        error = null;
        return true;
    }

    public static byte[] EncodeHandshakeAbort(HandshakeAbortCode code) =>
        [(byte)HandshakeMessageType.HandshakeAbort, (byte)code];

    public static bool TryDecodeHandshakeAbort(ReadOnlySpan<byte> frame, out HandshakeAbortCode code)
    {
        code = default;
        if (frame.Length != 2 || frame[0] != (byte)HandshakeMessageType.HandshakeAbort)
            return false;

        code = (HandshakeAbortCode)frame[1];
        return true;
    }

    public static bool TryParseInitiatorAd(ReadOnlySpan<byte> adA, out ParsedInitiatorAd? parsed, out string? error)
    {
        parsed = null;
        if (adA.Length < LabelAda.Length + 2 || !adA.Slice(0, LabelAda.Length).SequenceEqual(LabelAda))
        {
            error = "ADa domain prefix mismatch.";
            return false;
        }

        var offset = LabelAda.Length;
        var version = BinaryPrimitives.ReadUInt16BigEndian(adA.Slice(offset, 2));
        offset += 2;
        if (!TryReadLv16Utf8(adA, ref offset, out var sessionId) ||
            !TryReadLv16Utf8(adA, ref offset, out var brandId) ||
            !TryReadFixed(adA, ref offset, AssistTranscript.HashLength, out var deviceKeyFp) ||
            !TryReadLv16(adA, ref offset, out var deviceKeySpkiDer) ||
            !TryReadFixed(adA, ref offset, AssistTranscript.HashLength, out var consoleKeyFp) ||
            !TryReadLv16Utf8(adA, ref offset, out var serviceVersion) ||
            !TryReadLv16Utf8(adA, ref offset, out var webCommit) ||
            !TryReadFixed(adA, ref offset, AssistTranscript.HashLength, out var repCredHash) ||
            !TryReadFixed(adA, ref offset, AssistTranscript.HashLength, out var leaseHash))
        {
            error = "ADa is truncated or malformed.";
            return false;
        }

        if (offset != adA.Length)
        {
            error = "ADa has trailing bytes.";
            return false;
        }

        parsed = new ParsedInitiatorAd(
            version,
            sessionId,
            brandId,
            deviceKeyFp.ToArray(),
            deviceKeySpkiDer.ToArray(),
            consoleKeyFp.ToArray(),
            serviceVersion,
            webCommit,
            repCredHash.ToArray(),
            leaseHash.ToArray());
        error = null;
        return true;
    }

    public static bool TryParseResponderAd(ReadOnlySpan<byte> adB, out ParsedResponderAd? parsed, out string? error)
    {
        parsed = null;
        if (adB.Length < LabelAdb.Length + 2 || !adB.Slice(0, LabelAdb.Length).SequenceEqual(LabelAdb))
        {
            error = "ADb domain prefix mismatch.";
            return false;
        }

        var offset = LabelAdb.Length;
        var version = BinaryPrimitives.ReadUInt16BigEndian(adB.Slice(offset, 2));
        offset += 2;
        if (!TryReadLv16Utf8(adB, ref offset, out var sessionId) ||
            !TryReadLv16Utf8(adB, ref offset, out var brandId) ||
            !TryReadFixed(adB, ref offset, AssistTranscript.HashLength, out var deviceKeyFp) ||
            !TryReadFixed(adB, ref offset, AssistTranscript.HashLength, out var consoleKeyFp) ||
            !TryReadLv16Utf8(adB, ref offset, out var webCommit) ||
            !TryReadFixed(adB, ref offset, AssistTranscript.HashLength, out var repCredHash) ||
            !TryReadFixed(adB, ref offset, AssistTranscript.HashLength, out var leaseHash))
        {
            error = "ADb is truncated or malformed.";
            return false;
        }

        if (offset != adB.Length)
        {
            error = "ADb has trailing bytes.";
            return false;
        }

        parsed = new ParsedResponderAd(
            version,
            sessionId,
            brandId,
            deviceKeyFp.ToArray(),
            consoleKeyFp.ToArray(),
            webCommit,
            repCredHash.ToArray(),
            leaseHash.ToArray());
        error = null;
        return true;
    }

    private static bool TryReadFixed(ReadOnlySpan<byte> src, ref int offset, int count, out ReadOnlySpan<byte> slice)
    {
        if (src.Length - offset < count)
        {
            slice = default;
            return false;
        }
        slice = src.Slice(offset, count);
        offset += count;
        return true;
    }

    private static bool TryReadLv16(ReadOnlySpan<byte> src, ref int offset, out ReadOnlySpan<byte> slice)
    {
        if (src.Length - offset < 2)
        {
            slice = default;
            return false;
        }
        var len = BinaryPrimitives.ReadUInt16BigEndian(src.Slice(offset, 2));
        offset += 2;
        if (src.Length - offset < len)
        {
            slice = default;
            return false;
        }
        slice = src.Slice(offset, len);
        offset += len;
        return true;
    }

    private static bool TryReadLv16Utf8(ReadOnlySpan<byte> src, ref int offset, out string value)
    {
        value = string.Empty;
        if (!TryReadLv16(src, ref offset, out var bytes))
            return false;

        try
        {
            var decoded = StrictUtf8.GetString(bytes);
            if (decoded.Contains('\0') || decoded.StartsWith('\uFEFF'))
                return false;
            value = decoded;
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
