using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Threading;

namespace Nexus.Service.Assist.Crypto;

public enum SupportLeg : byte
{
    Rest = 0x01,
    Live = 0x02,
}

public enum SupportDirection : byte
{
    HostToClient = 0x01,
    ClientToHost = 0x02,
}

/// <summary>
/// Dedicated AES-256-GCM AEAD framing channel for Nexus Assist v3 (Spec Section 3.8).
/// Enforces non-empty AAD, strict nonce/counter rules, exact sequential receive counters,
/// per-key frame and byte limits, and fail-closed behavior on any error.
/// </summary>
public sealed class SupportAeadChannel : IDisposable
{
    public const ushort ProtocolVersion = AssistWireEncoding.ProtocolVersion;
    public const int KeyLength = 32;
    public const int NonceLength = 12;
    public const int TagLength = 16;
    public const int FrameOverhead = NonceLength + TagLength;
    public const int MaxFrameBytes = 262_144;
    public const int MaxFramePlaintextBytes = MaxFrameBytes - FrameOverhead;
    public const ulong MaxFramesPerKey = 1UL << 24;
    public const ulong MaxBytesPerKey = 1UL << 36;
    public const ulong RekeyHeadroomFrames = 1UL;
    public const ulong RekeyHeadroomBytes = 256UL;

    private static ReadOnlySpan<byte> LabelAad => "nexus-assist-aead-v3"u8;

    private readonly Lock _sendLock = new();
    private readonly Lock _recvLock = new();
    private readonly AesGcm _sendAead;
    private readonly AesGcm _recvAead;
    private readonly byte[] _sendAad;
    private readonly byte[] _recvAad;
    private readonly SupportLeg _leg;
    private readonly SupportDirection _sendDir;
    private readonly SupportDirection _recvDir;

    private ulong _sendCounter;
    private ulong _bytesSent;
    private ulong _expectedRecvCounter;
    private ulong _bytesReceived;
    private int _failed;
    private int _disposed;

    public SupportLeg Leg => _leg;
    public SupportDirection SendDirection => _sendDir;
    public SupportDirection ReceiveDirection => _recvDir;
    public uint Epoch { get; }
    public bool IsFailed => Volatile.Read(ref _failed) != 0;

    public ulong SendCounter
    {
        get { lock (_sendLock) return _sendCounter; }
    }

    public ulong BytesSent
    {
        get { lock (_sendLock) return _bytesSent; }
    }

    public ulong ExpectedReceiveCounter
    {
        get { lock (_recvLock) return _expectedRecvCounter; }
    }

    public ulong BytesReceived
    {
        get { lock (_recvLock) return _bytesReceived; }
    }

    internal void SetSendCountersForTest(ulong sendCounter, ulong bytesSent)
    {
        lock (_sendLock)
        {
            _sendCounter = sendCounter;
            _bytesSent = bytesSent;
        }
    }

    internal void SetRecvCountersForTest(ulong expectedRecvCounter, ulong bytesReceived)
    {
        lock (_recvLock)
        {
            _expectedRecvCounter = expectedRecvCounter;
            _bytesReceived = bytesReceived;
        }
    }

    /// <summary>
    /// True when the channel has reached the per-key headroom threshold and must trigger rekey.
    /// </summary>
    public bool NeedsRekey
    {
        get
        {
            ulong sentFrames, sentBytes;
            lock (_sendLock)
            {
                sentFrames = _sendCounter;
                sentBytes = _bytesSent;
            }

            var frameLimit = _leg == SupportLeg.Rest ? MaxFramesPerKey - RekeyHeadroomFrames : MaxFramesPerKey;
            var byteLimit = _leg == SupportLeg.Rest ? MaxBytesPerKey - RekeyHeadroomBytes : MaxBytesPerKey;
            return sentFrames >= frameLimit || sentBytes >= byteLimit;
        }
    }

    /// <summary>
    /// True when the channel can seal a plaintext of <paramref name="plaintextLength"/> bytes
    /// without exceeding per-key frame or byte limits (respecting REST rekey headroom unless
    /// <paramref name="isRekeySignal"/> is true).
    /// </summary>
    public bool CanSeal(int plaintextLength, bool isRekeySignal = false)
    {
        if (plaintextLength < 0 || plaintextLength > MaxFramePlaintextBytes)
            return false;
        if (isRekeySignal && _leg != SupportLeg.Rest)
            return false;
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _failed) != 0)
            return false;

        lock (_sendLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _failed) != 0)
                return false;

            var maxFrames = (_leg == SupportLeg.Rest && !isRekeySignal)
                ? MaxFramesPerKey - RekeyHeadroomFrames
                : MaxFramesPerKey;
            var maxBytes = (_leg == SupportLeg.Rest && !isRekeySignal)
                ? MaxBytesPerKey - RekeyHeadroomBytes
                : MaxBytesPerKey;

            var ptLen = (ulong)plaintextLength;
            return _sendCounter < maxFrames && ptLen <= maxBytes && _bytesSent <= maxBytes - ptLen;
        }
    }

    public SupportAeadChannel(
        ReadOnlySpan<byte> sendKey,
        ReadOnlySpan<byte> recvKey,
        string sessionId,
        SupportLeg leg,
        SupportDirection sendDir,
        uint epoch)
        : this(sendKey, recvKey, sessionId, leg, sendDir, epoch, 0, 0, 0, 0)
    {
    }

    internal SupportAeadChannel(
        ReadOnlySpan<byte> sendKey,
        ReadOnlySpan<byte> recvKey,
        string sessionId,
        SupportLeg leg,
        SupportDirection sendDir,
        uint epoch,
        ulong initialSendCounter,
        ulong initialBytesSent,
        ulong initialRecvCounter,
        ulong initialBytesReceived)
    {
        AssistWireEncoding.ValidateLength(sendKey, KeyLength, nameof(sendKey));
        AssistWireEncoding.ValidateLength(recvKey, KeyLength, nameof(recvKey));
        ValidateLeg(leg);
        ValidateDirection(sendDir);

        _leg = leg;
        _sendDir = sendDir;
        _recvDir = sendDir == SupportDirection.HostToClient
            ? SupportDirection.ClientToHost
            : SupportDirection.HostToClient;
        Epoch = epoch;

        _sendAad = BuildAad(sessionId, _leg, _sendDir, epoch);
        _recvAad = BuildAad(sessionId, _leg, _recvDir, epoch);

        _sendCounter = initialSendCounter;
        _bytesSent = initialBytesSent;
        _expectedRecvCounter = initialRecvCounter;
        _bytesReceived = initialBytesReceived;

        Span<byte> sendKeyCopy = stackalloc byte[KeyLength];
        Span<byte> recvKeyCopy = stackalloc byte[KeyLength];
        sendKey.CopyTo(sendKeyCopy);
        recvKey.CopyTo(recvKeyCopy);
        try
        {
            _sendAead = new AesGcm(sendKeyCopy, TagLength);
            try
            {
                _recvAead = new AesGcm(recvKeyCopy, TagLength);
            }
            catch
            {
                _sendAead.Dispose();
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sendKeyCopy);
            CryptographicOperations.ZeroMemory(recvKeyCopy);
        }
    }

    public static byte[] BuildAad(string sessionId, SupportLeg leg, SupportDirection dir, uint epoch)
    {
        if (string.IsNullOrEmpty(sessionId))
            throw new ArgumentException("sessionId must not be empty.", nameof(sessionId));
        ValidateLeg(leg);
        ValidateDirection(dir);

        var sessionBytes = AssistWireEncoding.EncodeUtf8NoNul(sessionId, nameof(sessionId));
        var writer = new ArrayBufferWriter<byte>(LabelAad.Length + 2 + 2 + sessionBytes.Length + 1 + 1 + 4);
        AssistWireEncoding.WriteRaw(writer, LabelAad);
        AssistWireEncoding.WriteU16Be(writer, ProtocolVersion);
        AssistWireEncoding.WriteLv16(writer, sessionBytes);
        AssistWireEncoding.WriteU8(writer, (byte)leg);
        AssistWireEncoding.WriteU8(writer, (byte)dir);
        AssistWireEncoding.WriteU32Be(writer, epoch);
        return writer.WrittenSpan.ToArray();
    }

    public byte[] Seal(ReadOnlySpan<byte> plaintext, bool isRekeySignal = false)
    {
        if (isRekeySignal && _leg != SupportLeg.Rest)
            throw new InvalidOperationException("Rekey headroom is only reserved on the REST leg.");

        lock (_sendLock)
        {
            ThrowIfDisposedOrFailed();

            if (plaintext.Length > MaxFramePlaintextBytes)
                throw FailClosed($"Plaintext length {plaintext.Length} exceeds maximum {MaxFramePlaintextBytes} bytes.");

            var maxFrames = (_leg == SupportLeg.Rest && !isRekeySignal)
                ? MaxFramesPerKey - RekeyHeadroomFrames
                : MaxFramesPerKey;
            var maxBytes = (_leg == SupportLeg.Rest && !isRekeySignal)
                ? MaxBytesPerKey - RekeyHeadroomBytes
                : MaxBytesPerKey;

            var ptLen = (ulong)plaintext.Length;
            if (_sendCounter >= maxFrames)
                throw FailClosed("Per-key frame limit reached.");
            if (ptLen > maxBytes || _bytesSent > maxBytes - ptLen)
                throw FailClosed("Per-key byte limit reached.");

            var frame = new byte[FrameOverhead + plaintext.Length];
            var nonce = frame.AsSpan(0, NonceLength);
            nonce[0] = (byte)_sendDir;
            BinaryPrimitives.WriteUInt64BigEndian(nonce.Slice(1, 8), _sendCounter);
            nonce[9] = 0;
            nonce[10] = 0;
            nonce[11] = 0;

            var ciphertext = frame.AsSpan(NonceLength, plaintext.Length);
            var tag = frame.AsSpan(NonceLength + plaintext.Length, TagLength);

            try
            {
                _sendAead.Encrypt(nonce, plaintext, ciphertext, tag, _sendAad);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(frame);
                Volatile.Write(ref _failed, 1);
                throw;
            }

            _sendCounter++;
            _bytesSent += ptLen;
            return frame;
        }
    }

    public byte[] Open(ReadOnlySpan<byte> frame)
    {
        lock (_recvLock)
        {
            ThrowIfDisposedOrFailed();

            if (frame.Length < FrameOverhead || frame.Length > MaxFrameBytes)
                throw FailClosed($"Invalid AEAD frame length {frame.Length}.");

            Span<byte> nonce = stackalloc byte[NonceLength];
            frame.Slice(0, NonceLength).CopyTo(nonce);
            if (nonce[0] != (byte)_recvDir)
                throw FailClosed("AEAD frame direction mismatch.");

            if ((nonce[9] | nonce[10] | nonce[11]) != 0)
                throw FailClosed("AEAD frame reserved trailing nonce bytes must be zero.");

            // Check high 5 bytes of the 64-bit big-endian counter on raw bytes,
            // guaranteeing counter < 2^24 before numeric conversion.
            if ((nonce[1] | nonce[2] | nonce[3] | nonce[4] | nonce[5]) != 0)
                throw FailClosed("AEAD frame counter exceeds 2^24 bound.");

            var counter = BinaryPrimitives.ReadUInt64BigEndian(nonce.Slice(1, 8));
            if (_expectedRecvCounter >= MaxFramesPerKey || counter != _expectedRecvCounter)
                throw FailClosed("AEAD frame counter mismatch.");

            var plaintextLen = frame.Length - FrameOverhead;
            var ptLenU = (ulong)plaintextLen;
            if (ptLenU > MaxBytesPerKey || _bytesReceived > MaxBytesPerKey - ptLenU)
                throw FailClosed("Per-key receive byte limit exceeded.");

            var ciphertext = frame.Slice(NonceLength, plaintextLen);
            var tag = frame.Slice(NonceLength + plaintextLen, TagLength);
            var plaintext = new byte[plaintextLen];

            try
            {
                _recvAead.Decrypt(nonce, ciphertext, tag, plaintext, _recvAad);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(plaintext);
                Volatile.Write(ref _failed, 1);
                throw;
            }

            _expectedRecvCounter++;
            _bytesReceived += ptLenU;
            return plaintext;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_sendLock)
            _sendAead.Dispose();

        lock (_recvLock)
            _recvAead.Dispose();
    }

    private void ThrowIfDisposedOrFailed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _failed) != 0)
            throw new CryptographicException("SupportAeadChannel is permanently closed after a prior error.");
    }

    private CryptographicException FailClosed(string message)
    {
        Volatile.Write(ref _failed, 1);
        return new CryptographicException(message);
    }

    private static void ValidateLeg(SupportLeg leg)
    {
        if (leg != SupportLeg.Rest && leg != SupportLeg.Live)
            throw new ArgumentOutOfRangeException(nameof(leg), "Unknown support leg.");
    }

    private static void ValidateDirection(SupportDirection dir)
    {
        if (dir != SupportDirection.HostToClient && dir != SupportDirection.ClientToHost)
            throw new ArgumentOutOfRangeException(nameof(dir), "Unknown support direction.");
    }
}
