using System;
using System.Security.Cryptography;
using System.Threading;

namespace Nexus.Service.Assist.Crypto;

/// <summary>
/// CPace-X25519-SHA512 implementation per draft-irtf-cfrg-cpace-21 (Sections 7, 8.1, 8.2, Appendix A).
/// </summary>
public static class CPaceX25519Sha512
{
    public const string DraftVersion = "draft-irtf-cfrg-cpace-21";
    public const int Sha512BlockSize = 128;
    public const int FieldSizeBytes = 32;
    public const int IskSizeBytes = 64;

    private static ReadOnlySpan<byte> Dsi => "CPace255"u8;
    private static ReadOnlySpan<byte> DsiIsk => "CPace255_ISK"u8;
    private static ReadOnlySpan<byte> SidOutputPrefix => "CPaceSidOutput"u8;
    private static ReadOnlySpan<byte> OcPrefix => "oc"u8;

    internal static byte[] PrependLen(ReadOnlySpan<byte> data)
    {
        var len = data.Length;
        var lenBytes = Leb128Size(len);
        var result = new byte[lenBytes + len];
        WriteLeb128(len, result);
        data.CopyTo(result.AsSpan(lenBytes));
        return result;
    }

    private static int Leb128Size(int value)
    {
        var count = 1;
        var v = (uint)value;
        while (v >= 128)
        {
            v >>= 7;
            count++;
        }
        return count;
    }

    private static int WriteLeb128(int value, Span<byte> dst)
    {
        var pos = 0;
        var v = (uint)value;
        while (true)
        {
            if (v < 128)
            {
                dst[pos++] = (byte)v;
                break;
            }
            dst[pos++] = (byte)((v & 0x7Fu) | 0x80u);
            v >>= 7;
        }
        return pos;
    }

    internal static byte[] LvCat(params byte[][] items)
    {
        var total = 0;
        for (var i = 0; i < items.Length; i++)
            total += Leb128Size(items[i].Length) + items[i].Length;

        var result = new byte[total];
        var offset = 0;
        for (var i = 0; i < items.Length; i++)
        {
            offset += WriteLeb128(items[i].Length, result.AsSpan(offset));
            items[i].CopyTo(result.AsSpan(offset));
            offset += items[i].Length;
        }
        return result;
    }

    internal static byte[] LvCat2(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var total = Leb128Size(a.Length) + a.Length + Leb128Size(b.Length) + b.Length;
        var result = new byte[total];
        var pos = 0;
        pos += WriteLeb128(a.Length, result.AsSpan(pos));
        a.CopyTo(result.AsSpan(pos));
        pos += a.Length;
        pos += WriteLeb128(b.Length, result.AsSpan(pos));
        b.CopyTo(result.AsSpan(pos));
        return result;
    }

    internal static byte[] LvCat3(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
    {
        var total = Leb128Size(a.Length) + a.Length
                  + Leb128Size(b.Length) + b.Length
                  + Leb128Size(c.Length) + c.Length;
        var result = new byte[total];
        var pos = 0;
        pos += WriteLeb128(a.Length, result.AsSpan(pos));
        a.CopyTo(result.AsSpan(pos));
        pos += a.Length;
        pos += WriteLeb128(b.Length, result.AsSpan(pos));
        b.CopyTo(result.AsSpan(pos));
        pos += b.Length;
        pos += WriteLeb128(c.Length, result.AsSpan(pos));
        c.CopyTo(result.AsSpan(pos));
        return result;
    }

    internal static bool LexicographicallyLarger(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var minLen = Math.Min(a.Length, b.Length);
        for (var i = 0; i < minLen; i++)
        {
            if (a[i] > b[i]) return true;
            if (a[i] < b[i]) return false;
        }
        return a.Length > b.Length;
    }

    internal static byte[] OCat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var result = new byte[2 + a.Length + b.Length];
        OcPrefix.CopyTo(result);
        if (LexicographicallyLarger(a, b))
        {
            a.CopyTo(result.AsSpan(2));
            b.CopyTo(result.AsSpan(2 + a.Length));
        }
        else
        {
            b.CopyTo(result.AsSpan(2));
            a.CopyTo(result.AsSpan(2 + b.Length));
        }
        return result;
    }

    internal static byte[] TranscriptIr(
        ReadOnlySpan<byte> ya, ReadOnlySpan<byte> adA,
        ReadOnlySpan<byte> yb, ReadOnlySpan<byte> adB)
    {
        var first = LvCat2(ya, adA);
        var second = LvCat2(yb, adB);
        var result = new byte[first.Length + second.Length];
        first.CopyTo(result, 0);
        second.CopyTo(result, first.Length);
        return result;
    }

    internal static byte[] TranscriptOc(
        ReadOnlySpan<byte> ya, ReadOnlySpan<byte> adA,
        ReadOnlySpan<byte> yb, ReadOnlySpan<byte> adB)
    {
        var first = LvCat2(ya, adA);
        var second = LvCat2(yb, adB);
        return OCat(first, second);
    }

    internal static byte[] GeneratorString(
        ReadOnlySpan<byte> prs, ReadOnlySpan<byte> ci, ReadOnlySpan<byte> sid)
    {
        var dsiPrepLen = Leb128Size(Dsi.Length) + Dsi.Length;
        var prsPrepLen = Leb128Size(prs.Length) + prs.Length;
        var lenZpad = Math.Max(0, Sha512BlockSize - 1 - prsPrepLen - dsiPrepLen);

        var total = dsiPrepLen + prsPrepLen
                  + Leb128Size(lenZpad) + lenZpad
                  + Leb128Size(ci.Length) + ci.Length
                  + Leb128Size(sid.Length) + sid.Length;

        var result = new byte[total];
        var pos = 0;

        pos += WriteLeb128(Dsi.Length, result.AsSpan(pos));
        Dsi.CopyTo(result.AsSpan(pos));
        pos += Dsi.Length;

        pos += WriteLeb128(prs.Length, result.AsSpan(pos));
        prs.CopyTo(result.AsSpan(pos));
        pos += prs.Length;

        pos += WriteLeb128(lenZpad, result.AsSpan(pos));
        pos += lenZpad;

        pos += WriteLeb128(ci.Length, result.AsSpan(pos));
        ci.CopyTo(result.AsSpan(pos));
        pos += ci.Length;

        pos += WriteLeb128(sid.Length, result.AsSpan(pos));
        sid.CopyTo(result.AsSpan(pos));

        return result;
    }

    internal static void CalculateGenerator(
        ReadOnlySpan<byte> prs, ReadOnlySpan<byte> ci, ReadOnlySpan<byte> sid, Span<byte> destination)
    {
        if (destination.Length != FieldSizeBytes)
            throw new ArgumentException("Generator buffer must be 32 bytes.", nameof(destination));

        var genStr = GeneratorString(prs, ci, sid);
        Span<byte> hash = stackalloc byte[64];
        try
        {
            SHA512.HashData(genStr, hash);
            X25519.Elligator2(hash.Slice(0, FieldSizeBytes), destination);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(genStr);
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    internal static byte[] CalculateGenerator(
        ReadOnlySpan<byte> prs, ReadOnlySpan<byte> ci, ReadOnlySpan<byte> sid)
    {
        var g = new byte[FieldSizeBytes];
        CalculateGenerator(prs, ci, sid, g);
        return g;
    }

    internal static byte[] SampleScalar()
    {
        var s = new byte[FieldSizeBytes];
        RandomNumberGenerator.Fill(s);
        return s;
    }

    internal static byte[] ScalarMult(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> point) =>
        X25519.ScalarMult(scalar, point);

    internal static byte[] ScalarMultVfy(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> point) =>
        X25519.ScalarMultVfy(scalar, point);

    internal static bool IsNeutral(ReadOnlySpan<byte> point) =>
        X25519.IsNeutral(point);

    internal static byte[] BuildIskInput(
        ReadOnlySpan<byte> sid, ReadOnlySpan<byte> k, ReadOnlySpan<byte> transcript)
    {
        var prefix = LvCat3(DsiIsk, sid, k);
        try
        {
            var input = new byte[prefix.Length + transcript.Length];
            prefix.CopyTo(input, 0);
            transcript.CopyTo(input.AsSpan(prefix.Length));
            return input;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(prefix);
        }
    }

    internal static byte[] DeriveIsk(
        ReadOnlySpan<byte> sid, ReadOnlySpan<byte> k, ReadOnlySpan<byte> transcript)
    {
        var input = BuildIskInput(sid, k, transcript);
        try
        {
            return SHA512.HashData(input);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    internal static byte[] ComputeSidOutput(ReadOnlySpan<byte> transcript)
    {
        var input = new byte[SidOutputPrefix.Length + transcript.Length];
        SidOutputPrefix.CopyTo(input);
        transcript.CopyTo(input.AsSpan(SidOutputPrefix.Length));
        return SHA512.HashData(input);
    }

    /// <summary>
    /// Single-use CPace party with atomic ownership between Finish and Dispose.
    /// </summary>
    public sealed class Party : IDisposable
    {
        private const int StateActive = 0;
        private const int StateFinished = 1;
        private const int StateDisposed = 2;

        private readonly bool _isInitiator;
        private readonly bool _parallelMode;
        private readonly byte[] _sid;
        private readonly byte[] _ad;
        private readonly byte[] _scalar;
        private readonly byte[] _publicShare;
        private int _state = StateActive;

        public byte[] PublicShare => (byte[])_publicShare.Clone();

        private Party(
            bool isInitiator,
            bool parallelMode,
            ReadOnlySpan<byte> prs,
            ReadOnlySpan<byte> ci,
            ReadOnlySpan<byte> sid,
            ReadOnlySpan<byte> ad,
            ReadOnlySpan<byte> scalar)
        {
            if (prs.IsEmpty)
                throw new ArgumentException("PRS must not be empty.", nameof(prs));
            if (ci.IsEmpty)
                throw new ArgumentException("CI must not be empty.", nameof(ci));
            if (sid.IsEmpty)
                throw new ArgumentException("sid must not be empty.", nameof(sid));
            if (!scalar.IsEmpty && scalar.Length != FieldSizeBytes)
                throw new ArgumentException("Scalar must be 32 bytes.", nameof(scalar));

            _isInitiator = isInitiator;
            _parallelMode = parallelMode;
            _sid = sid.ToArray();
            _ad = ad.ToArray();
            _scalar = scalar.IsEmpty ? SampleScalar() : scalar.ToArray();

            var prsCopy = prs.ToArray();
            var ciCopy = ci.ToArray();
            Span<byte> g = stackalloc byte[FieldSizeBytes];
            var constructed = false;
            try
            {
                CalculateGenerator(prsCopy, ciCopy, _sid, g);
                _publicShare = X25519.ScalarMult(_scalar, g);
                constructed = true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(prsCopy);
                CryptographicOperations.ZeroMemory(g);
                if (!constructed)
                    CryptographicOperations.ZeroMemory(_scalar);
            }
        }

        public static Party CreateInitiator(
            ReadOnlySpan<byte> prs, ReadOnlySpan<byte> ci, ReadOnlySpan<byte> sid, ReadOnlySpan<byte> adA) =>
            new(true, false, prs, ci, sid, adA, default);

        public static Party CreateResponder(
            ReadOnlySpan<byte> prs, ReadOnlySpan<byte> ci, ReadOnlySpan<byte> sid, ReadOnlySpan<byte> adB) =>
            new(false, false, prs, ci, sid, adB, default);

        internal static Party CreateInitiatorForTesting(
            ReadOnlySpan<byte> prs, ReadOnlySpan<byte> ci, ReadOnlySpan<byte> sid,
            ReadOnlySpan<byte> adA, ReadOnlySpan<byte> explicitScalar, bool parallelMode = false) =>
            new(true, parallelMode, prs, ci, sid, adA, explicitScalar);

        internal static Party CreateResponderForTesting(
            ReadOnlySpan<byte> prs, ReadOnlySpan<byte> ci, ReadOnlySpan<byte> sid,
            ReadOnlySpan<byte> adB, ReadOnlySpan<byte> explicitScalar, bool parallelMode = false) =>
            new(false, parallelMode, prs, ci, sid, adB, explicitScalar);

        public byte[] Finish(ReadOnlySpan<byte> peerShare, ReadOnlySpan<byte> peerAd)
        {
            // Single-owner transition ensures Dispose never zeroes _scalar during Finish.
            var prev = Interlocked.CompareExchange(ref _state, StateFinished, StateActive);
            if (prev == StateDisposed)
                throw new ObjectDisposedException(nameof(Party));
            if (prev != StateActive)
                throw new InvalidOperationException("CPace party has already finished.");

            var peerShareCopy = peerShare.ToArray();
            var peerAdCopy = peerAd.ToArray();
            Span<byte> k = stackalloc byte[FieldSizeBytes];
            try
            {
                if (peerShareCopy.Length != FieldSizeBytes)
                    throw new ArgumentException("Peer share must be 32 bytes.", nameof(peerShare));

                X25519.ScalarMultVfy(_scalar, peerShareCopy, k);

                byte[] transcript;
                if (_parallelMode)
                {
                    transcript = _isInitiator
                        ? TranscriptOc(_publicShare, _ad, peerShareCopy, peerAdCopy)
                        : TranscriptOc(peerShareCopy, peerAdCopy, _publicShare, _ad);
                }
                else
                {
                    transcript = _isInitiator
                        ? TranscriptIr(_publicShare, _ad, peerShareCopy, peerAdCopy)
                        : TranscriptIr(peerShareCopy, peerAdCopy, _publicShare, _ad);
                }

                return DeriveIsk(_sid, k, transcript);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(_scalar);
                CryptographicOperations.ZeroMemory(k);
            }
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _state, StateDisposed, StateActive) == StateActive)
                CryptographicOperations.ZeroMemory(_scalar);
        }
    }
}
