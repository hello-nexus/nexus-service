using System;
using System.Security.Cryptography;
using System.Threading;

namespace Nexus.Service.Assist.Crypto;

/// <summary>
/// Derived symmetric keys for a single Nexus Assist epoch (initial epoch 0 or resumed epoch N >= 1).
/// All secret key buffers are zeroized on ClearKeyConfirmationKeys and Dispose.
/// </summary>
public sealed class AssistEpochKeys : IDisposable
{
    private readonly Lock _lock = new();
    private readonly byte[] _kcKeyA;
    private readonly byte[] _kcKeyB;
    private readonly byte[] _restClientToHost;
    private readonly byte[] _restHostToClient;
    private readonly byte[] _liveClientToHost;
    private readonly byte[] _liveHostToClient;
    private readonly byte[] _resumeAuthKey;
    private readonly byte[] _resumptionSecret;
    private bool _kcCleared;
    private bool _disposed;

    public uint Epoch { get; }

    internal AssistEpochKeys(
        uint epoch,
        byte[] kcKeyA,
        byte[] kcKeyB,
        byte[] restClientToHost,
        byte[] restHostToClient,
        byte[] liveClientToHost,
        byte[] liveHostToClient,
        byte[] resumeAuthKey,
        byte[] resumptionSecret)
    {
        Epoch = epoch;
        _kcKeyA = kcKeyA;
        _kcKeyB = kcKeyB;
        _restClientToHost = restClientToHost;
        _restHostToClient = restHostToClient;
        _liveClientToHost = liveClientToHost;
        _liveHostToClient = liveHostToClient;
        _resumeAuthKey = resumeAuthKey;
        _resumptionSecret = resumptionSecret;
    }

    public void CopyKcKeyA(Span<byte> destination) => CopyKcKey(_kcKeyA, destination);
    public void CopyKcKeyB(Span<byte> destination) => CopyKcKey(_kcKeyB, destination);
    public void CopyRestClientToHost(Span<byte> destination) => CopyKey(_restClientToHost, destination);
    public void CopyRestHostToClient(Span<byte> destination) => CopyKey(_restHostToClient, destination);
    public void CopyLiveClientToHost(Span<byte> destination) => CopyKey(_liveClientToHost, destination);
    public void CopyLiveHostToClient(Span<byte> destination) => CopyKey(_liveHostToClient, destination);
    public void CopyResumeAuthKey(Span<byte> destination) => CopyKey(_resumeAuthKey, destination);
    public void CopyResumptionSecret(Span<byte> destination) => CopyKey(_resumptionSecret, destination);

    public byte[] ComputeKcA(ReadOnlySpan<byte> transcriptHash)
    {
        lock (_lock)
        {
            ThrowIfDisposedOrKcClearedLocked();
            return AssistKeySchedule.ComputeKcA(_kcKeyA, transcriptHash);
        }
    }

    public byte[] ComputeKcB(ReadOnlySpan<byte> transcriptHash)
    {
        lock (_lock)
        {
            ThrowIfDisposedOrKcClearedLocked();
            return AssistKeySchedule.ComputeKcB(_kcKeyB, transcriptHash);
        }
    }

    public bool VerifyKcA(ReadOnlySpan<byte> transcriptHash, ReadOnlySpan<byte> tag)
    {
        lock (_lock)
        {
            ThrowIfDisposedOrKcClearedLocked();
            return AssistKeySchedule.VerifyKcA(_kcKeyA, transcriptHash, tag);
        }
    }

    public bool VerifyKcB(ReadOnlySpan<byte> transcriptHash, ReadOnlySpan<byte> tag)
    {
        lock (_lock)
        {
            ThrowIfDisposedOrKcClearedLocked();
            return AssistKeySchedule.VerifyKcB(_kcKeyB, transcriptHash, tag);
        }
    }

    public byte[] ComputeResumeKcA(ReadOnlySpan<byte> resumptionHash)
    {
        lock (_lock)
        {
            ThrowIfDisposedOrKcClearedLocked();
            return AssistKeySchedule.ComputeResumeKcA(_kcKeyA, resumptionHash);
        }
    }

    public byte[] ComputeResumeKcB(ReadOnlySpan<byte> resumptionHash)
    {
        lock (_lock)
        {
            ThrowIfDisposedOrKcClearedLocked();
            return AssistKeySchedule.ComputeResumeKcB(_kcKeyB, resumptionHash);
        }
    }

    public bool VerifyResumeKcA(ReadOnlySpan<byte> resumptionHash, ReadOnlySpan<byte> tag)
    {
        lock (_lock)
        {
            ThrowIfDisposedOrKcClearedLocked();
            return AssistKeySchedule.VerifyResumeKcA(_kcKeyA, resumptionHash, tag);
        }
    }

    public bool VerifyResumeKcB(ReadOnlySpan<byte> resumptionHash, ReadOnlySpan<byte> tag)
    {
        lock (_lock)
        {
            ThrowIfDisposedOrKcClearedLocked();
            return AssistKeySchedule.VerifyResumeKcB(_kcKeyB, resumptionHash, tag);
        }
    }

    public SupportAeadChannel CreateChannel(string sessionId, SupportLeg leg, SupportDirection sendDir)
    {
        lock (_lock)
        {
            ThrowIfDisposedLocked();
            var (sendKey, recvKey) = (leg, sendDir) switch
            {
                (SupportLeg.Rest, SupportDirection.HostToClient) => (_restHostToClient, _restClientToHost),
                (SupportLeg.Rest, SupportDirection.ClientToHost) => (_restClientToHost, _restHostToClient),
                (SupportLeg.Live, SupportDirection.HostToClient) => (_liveHostToClient, _liveClientToHost),
                (SupportLeg.Live, SupportDirection.ClientToHost) => (_liveClientToHost, _liveHostToClient),
                _ => throw new ArgumentOutOfRangeException(nameof(leg), "Unknown support leg or direction."),
            };
            return new SupportAeadChannel(sendKey, recvKey, sessionId, leg, sendDir, Epoch);
        }
    }

    public byte[] ComputeResumptionInitMac(
        string sessionId,
        uint nextEpoch,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> clientEphemeralPub,
        ReadOnlySpan<byte> leaseEnvelopeBytes)
    {
        lock (_lock)
        {
            ThrowIfDisposedLocked();
            return AssistTranscript.ComputeResumptionInitMac(
                _resumeAuthKey, sessionId, nextEpoch, clientNonce, clientEphemeralPub, leaseEnvelopeBytes);
        }
    }

    public bool VerifyResumptionInitMac(
        string sessionId,
        uint nextEpoch,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> clientEphemeralPub,
        ReadOnlySpan<byte> leaseEnvelopeBytes,
        ReadOnlySpan<byte> mac)
    {
        lock (_lock)
        {
            ThrowIfDisposedLocked();
            return AssistTranscript.VerifyResumptionInitMac(
                _resumeAuthKey, sessionId, nextEpoch, clientNonce, clientEphemeralPub, leaseEnvelopeBytes, mac);
        }
    }

    public AssistEpochKeys DeriveNextResumptionKeysWithX25519(
        uint nextEpoch,
        ReadOnlySpan<byte> localEphemeralScalar,
        ReadOnlySpan<byte> peerEphemeralPublic,
        ReadOnlySpan<byte> resumptionHash)
    {
        lock (_lock)
        {
            ThrowIfDisposedLocked();
            return AssistKeySchedule.DeriveResumptionKeysWithX25519(
                nextEpoch, _resumptionSecret, localEphemeralScalar, peerEphemeralPublic, resumptionHash);
        }
    }

    public void ClearKeyConfirmationKeys()
    {
        lock (_lock)
        {
            if (!_kcCleared)
            {
                _kcCleared = true;
                CryptographicOperations.ZeroMemory(_kcKeyA);
                CryptographicOperations.ZeroMemory(_kcKeyB);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            if (!_kcCleared)
            {
                _kcCleared = true;
                CryptographicOperations.ZeroMemory(_kcKeyA);
                CryptographicOperations.ZeroMemory(_kcKeyB);
            }
            CryptographicOperations.ZeroMemory(_restClientToHost);
            CryptographicOperations.ZeroMemory(_restHostToClient);
            CryptographicOperations.ZeroMemory(_liveClientToHost);
            CryptographicOperations.ZeroMemory(_liveHostToClient);
            CryptographicOperations.ZeroMemory(_resumeAuthKey);
            CryptographicOperations.ZeroMemory(_resumptionSecret);
        }
    }

    private void CopyKey(byte[] source, Span<byte> destination)
    {
        AssistWireEncoding.ValidateLength(destination, AssistKeySchedule.KeyLength, nameof(destination));
        lock (_lock)
        {
            ThrowIfDisposedLocked();
            source.CopyTo(destination);
        }
    }

    private void CopyKcKey(byte[] source, Span<byte> destination)
    {
        AssistWireEncoding.ValidateLength(destination, AssistKeySchedule.KeyLength, nameof(destination));
        lock (_lock)
        {
            ThrowIfDisposedOrKcClearedLocked();
            source.CopyTo(destination);
        }
    }

    private void ThrowIfDisposedLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void ThrowIfDisposedOrKcClearedLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_kcCleared)
            throw new InvalidOperationException("Key confirmation keys have already been cleared.");
    }
}

/// <summary>
/// Nexus Assist v3 initial handshake key schedule (Spec Section 3.7) and
/// PSK+DH resumption key schedule (Spec Section 4.2).
/// </summary>
public static class AssistKeySchedule
{
    public const int KeyLength = 32;
    public const int TagLength = 32;
    public const int IskLength = 64;
    public const int HashLength = 32;

    // Section 3.7 initial epoch 0 HKDF info labels
    private static ReadOnlySpan<byte> InfoKcB => "nexus-assist-v3-kc-console-to-pc"u8;
    private static ReadOnlySpan<byte> InfoKcA => "nexus-assist-v3-kc-pc-to-console"u8;
    private static ReadOnlySpan<byte> InfoRestC2H => "nexus-assist-v3-rest-c2h"u8;
    private static ReadOnlySpan<byte> InfoRestH2C => "nexus-assist-v3-rest-h2c"u8;
    private static ReadOnlySpan<byte> InfoLiveC2H => "nexus-assist-v3-live-c2h"u8;
    private static ReadOnlySpan<byte> InfoLiveH2C => "nexus-assist-v3-live-h2c"u8;
    private static ReadOnlySpan<byte> InfoResumeAuth => "nexus-assist-v3-resume-auth"u8;
    private static ReadOnlySpan<byte> InfoResumption => "nexus-assist-v3-resumption"u8;

    private static ReadOnlySpan<byte> LabelKcB => "nexus-assist-kc-b-v3"u8;
    private static ReadOnlySpan<byte> LabelKcA => "nexus-assist-kc-a-v3"u8;

    // Section 4.2 resumption epoch N >= 1 HKDF info prefixes
    private static ReadOnlySpan<byte> InfoResumePskSalt => "nexus-assist-v3-resume-psk-salt"u8;
    private static ReadOnlySpan<byte> InfoResumeKcA => "nexus-assist-v3-resume-kc-pc-to-console"u8;
    private static ReadOnlySpan<byte> InfoResumeKcB => "nexus-assist-v3-resume-kc-console-to-pc"u8;
    private static ReadOnlySpan<byte> InfoResumeRestC2H => "nexus-assist-v3-resume-rest-c2h"u8;
    private static ReadOnlySpan<byte> InfoResumeRestH2C => "nexus-assist-v3-resume-rest-h2c"u8;
    private static ReadOnlySpan<byte> InfoResumeLiveC2H => "nexus-assist-v3-resume-live-c2h"u8;
    private static ReadOnlySpan<byte> InfoResumeLiveH2C => "nexus-assist-v3-resume-live-h2c"u8;

    private static ReadOnlySpan<byte> LabelResumeKcA => "nexus-assist-resume-kc-a-v3"u8;
    private static ReadOnlySpan<byte> LabelResumeKcB => "nexus-assist-resume-kc-b-v3"u8;

    private static ReadOnlySpan<byte> ZeroSalt32 =>
    [
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
    ];

    public static AssistEpochKeys DeriveInitialKeys(ReadOnlySpan<byte> isk, ReadOnlySpan<byte> transcriptHash)
    {
        AssistWireEncoding.ValidateLength(isk, IskLength, nameof(isk));
        AssistWireEncoding.ValidateLength(transcriptHash, HashLength, nameof(transcriptHash));

        Span<byte> prk = stackalloc byte[KeyLength];
        try
        {
            HKDF.Extract(HashAlgorithmName.SHA256, isk, transcriptHash, prk);

            var kcKeyB = ExpandKey(prk, InfoKcB);
            var kcKeyA = ExpandKey(prk, InfoKcA);
            var restC2H = ExpandKey(prk, InfoRestC2H);
            var restH2C = ExpandKey(prk, InfoRestH2C);
            var liveC2H = ExpandKey(prk, InfoLiveC2H);
            var liveH2C = ExpandKey(prk, InfoLiveH2C);
            var resumeAuth = ExpandKey(prk, InfoResumeAuth);
            var resumptionSecret = ExpandKey(prk, InfoResumption);

            return new AssistEpochKeys(
                epoch: 0,
                kcKeyA: kcKeyA,
                kcKeyB: kcKeyB,
                restClientToHost: restC2H,
                restHostToClient: restH2C,
                liveClientToHost: liveC2H,
                liveHostToClient: liveH2C,
                resumeAuthKey: resumeAuth,
                resumptionSecret: resumptionSecret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(prk);
        }
    }

    public static byte[] ComputeKcB(ReadOnlySpan<byte> kcKeyB, ReadOnlySpan<byte> transcriptHash) =>
        ComputeConfirmationTag(kcKeyB, LabelKcB, transcriptHash);

    public static byte[] ComputeKcA(ReadOnlySpan<byte> kcKeyA, ReadOnlySpan<byte> transcriptHash) =>
        ComputeConfirmationTag(kcKeyA, LabelKcA, transcriptHash);

    public static bool VerifyKcB(ReadOnlySpan<byte> kcKeyB, ReadOnlySpan<byte> transcriptHash, ReadOnlySpan<byte> tag) =>
        VerifyConfirmationTag(kcKeyB, LabelKcB, transcriptHash, tag);

    public static bool VerifyKcA(ReadOnlySpan<byte> kcKeyA, ReadOnlySpan<byte> transcriptHash, ReadOnlySpan<byte> tag) =>
        VerifyConfirmationTag(kcKeyA, LabelKcA, transcriptHash, tag);

    public static AssistEpochKeys DeriveResumptionKeysWithX25519(
        uint epoch,
        ReadOnlySpan<byte> previousResumptionSecret,
        ReadOnlySpan<byte> localEphemeralScalar,
        ReadOnlySpan<byte> peerEphemeralPublic,
        ReadOnlySpan<byte> resumptionHash)
    {
        Span<byte> dhShared = stackalloc byte[X25519.FieldSize];
        try
        {
            X25519.ScalarMultVfy(localEphemeralScalar, peerEphemeralPublic, dhShared);
            return DeriveResumptionKeys(epoch, previousResumptionSecret, dhShared, resumptionHash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dhShared);
        }
    }

    internal static AssistEpochKeys DeriveResumptionKeys(
        uint epoch,
        ReadOnlySpan<byte> previousResumptionSecret,
        ReadOnlySpan<byte> dhShared,
        ReadOnlySpan<byte> resumptionHash)
    {
        if (epoch == 0)
            throw new ArgumentOutOfRangeException(nameof(epoch), "Resumption epoch must be >= 1.");
        AssistWireEncoding.ValidateLength(previousResumptionSecret, KeyLength, nameof(previousResumptionSecret));
        AssistWireEncoding.ValidateLength(dhShared, KeyLength, nameof(dhShared));
        AssistWireEncoding.ValidateLength(resumptionHash, HashLength, nameof(resumptionHash));

        if (X25519.IsNeutral(dhShared))
            throw new CryptographicException("Resumption abort: DH shared secret is the neutral element.");

        Span<byte> pskSalt = stackalloc byte[KeyLength];
        Span<byte> prk = stackalloc byte[KeyLength];
        try
        {
            DerivePskSalt(previousResumptionSecret, resumptionHash, pskSalt);
            HKDF.Extract(HashAlgorithmName.SHA256, dhShared, pskSalt, prk);

            var kcKeyA = ExpandKeyWithHash(prk, InfoResumeKcA, resumptionHash);
            var kcKeyB = ExpandKeyWithHash(prk, InfoResumeKcB, resumptionHash);
            var restC2H = ExpandKeyWithHash(prk, InfoResumeRestC2H, resumptionHash);
            var restH2C = ExpandKeyWithHash(prk, InfoResumeRestH2C, resumptionHash);
            var liveC2H = ExpandKeyWithHash(prk, InfoResumeLiveC2H, resumptionHash);
            var liveH2C = ExpandKeyWithHash(prk, InfoResumeLiveH2C, resumptionHash);
            var resumeAuth = ExpandKeyWithHash(prk, InfoResumeAuth, resumptionHash);
            var resumptionSecret = ExpandKeyWithHash(prk, InfoResumption, resumptionHash);

            return new AssistEpochKeys(
                epoch: epoch,
                kcKeyA: kcKeyA,
                kcKeyB: kcKeyB,
                restClientToHost: restC2H,
                restHostToClient: restH2C,
                liveClientToHost: liveC2H,
                liveHostToClient: liveH2C,
                resumeAuthKey: resumeAuth,
                resumptionSecret: resumptionSecret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pskSalt);
            CryptographicOperations.ZeroMemory(prk);
        }
    }

    internal static void DerivePskSalt(
        ReadOnlySpan<byte> previousResumptionSecret,
        ReadOnlySpan<byte> resumptionHash,
        Span<byte> destination)
    {
        AssistWireEncoding.ValidateLength(previousResumptionSecret, KeyLength, nameof(previousResumptionSecret));
        AssistWireEncoding.ValidateLength(resumptionHash, HashLength, nameof(resumptionHash));
        AssistWireEncoding.ValidateLength(destination, KeyLength, nameof(destination));

        Span<byte> info = stackalloc byte[InfoResumePskSalt.Length + HashLength];
        InfoResumePskSalt.CopyTo(info);
        resumptionHash.CopyTo(info.Slice(InfoResumePskSalt.Length));
        HKDF.DeriveKey(HashAlgorithmName.SHA256, previousResumptionSecret, destination, ZeroSalt32, info);
    }

    public static byte[] ComputeResumeKcA(ReadOnlySpan<byte> kcKeyA, ReadOnlySpan<byte> resumptionHash) =>
        ComputeConfirmationTag(kcKeyA, LabelResumeKcA, resumptionHash);

    public static byte[] ComputeResumeKcB(ReadOnlySpan<byte> kcKeyB, ReadOnlySpan<byte> resumptionHash) =>
        ComputeConfirmationTag(kcKeyB, LabelResumeKcB, resumptionHash);

    public static bool VerifyResumeKcA(ReadOnlySpan<byte> kcKeyA, ReadOnlySpan<byte> resumptionHash, ReadOnlySpan<byte> tag) =>
        VerifyConfirmationTag(kcKeyA, LabelResumeKcA, resumptionHash, tag);

    public static bool VerifyResumeKcB(ReadOnlySpan<byte> kcKeyB, ReadOnlySpan<byte> resumptionHash, ReadOnlySpan<byte> tag) =>
        VerifyConfirmationTag(kcKeyB, LabelResumeKcB, resumptionHash, tag);

    private static byte[] ExpandKey(ReadOnlySpan<byte> prk, ReadOnlySpan<byte> info)
    {
        var output = new byte[KeyLength];
        HKDF.Expand(HashAlgorithmName.SHA256, prk, output, info);
        return output;
    }

    private static byte[] ExpandKeyWithHash(ReadOnlySpan<byte> prk, ReadOnlySpan<byte> label, ReadOnlySpan<byte> hash)
    {
        Span<byte> info = stackalloc byte[label.Length + HashLength];
        label.CopyTo(info);
        hash.CopyTo(info.Slice(label.Length));

        var output = new byte[KeyLength];
        HKDF.Expand(HashAlgorithmName.SHA256, prk, output, info);
        return output;
    }

    private static byte[] ComputeConfirmationTag(ReadOnlySpan<byte> key, ReadOnlySpan<byte> label, ReadOnlySpan<byte> hash)
    {
        AssistWireEncoding.ValidateLength(key, KeyLength, nameof(key));
        AssistWireEncoding.ValidateLength(hash, HashLength, nameof(hash));

        Span<byte> msg = stackalloc byte[label.Length + HashLength];
        label.CopyTo(msg);
        hash.CopyTo(msg.Slice(label.Length));
        return HMACSHA256.HashData(key, msg);
    }

    private static bool VerifyConfirmationTag(
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> label, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> tag)
    {
        if (tag.Length != TagLength)
            return false;

        var expected = ComputeConfirmationTag(key, label, hash);
        return CryptographicOperations.FixedTimeEquals(expected, tag);
    }
}
