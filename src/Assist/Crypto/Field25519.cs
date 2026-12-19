using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Nexus.Service.Assist.Crypto;

/// <summary>
/// Constant-time arithmetic in GF(2^255 - 19) using 5 radix-2^51 limbs.
/// Limb invariant: FromBytes and ToBytes canonicalize limbs to [0, 2^51 - 1];
/// Carry, Add, Sub, Mul, and Mul121665 produce limbs bounded by [0, 2^51 + 2^15),
/// keeping all intermediate sums and UInt128 products free of overflow.
/// </summary>
internal readonly struct Fe25519
{
    private const ulong Mask51 = (1UL << 51) - 1;
    // 4 * p in radix-2^51 limbs keeps Sub non-negative for limbs up to 2^52.
    private const ulong FourP0 = 4UL * ((1UL << 51) - 19);
    private const ulong FourP1234 = 4UL * ((1UL << 51) - 1);

    public readonly ulong F0;
    public readonly ulong F1;
    public readonly ulong F2;
    public readonly ulong F3;
    public readonly ulong F4;

    public static readonly Fe25519 Zero = new(0, 0, 0, 0, 0);
    public static readonly Fe25519 One = new(1, 0, 0, 0, 0);
    public static readonly Fe25519 A = new(486662, 0, 0, 0, 0);
    public static readonly Fe25519 AHalf = new(243331, 0, 0, 0, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Fe25519(ulong f0, ulong f1, ulong f2, ulong f3, ulong f4)
    {
        F0 = f0;
        F1 = f1;
        F2 = f2;
        F3 = f3;
        F4 = f4;
    }

    public static Fe25519 FromBytes(ReadOnlySpan<byte> s)
    {
        if (s.Length != 32)
            throw new ArgumentException("Expected 32 bytes.", nameof(s));

        var w0 = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(0, 8));
        var w1 = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(8, 8));
        var w2 = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(16, 8));
        // RFC 7748 decodeUCoordinate clears bit 255.
        var w3 = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(24, 8)) & 0x7FFF_FFFF_FFFF_FFFFUL;

        var f0 = w0 & Mask51;
        var f1 = ((w0 >> 51) | (w1 << 13)) & Mask51;
        var f2 = ((w1 >> 38) | (w2 << 26)) & Mask51;
        var f3 = ((w2 >> 25) | (w3 << 39)) & Mask51;
        var f4 = (w3 >> 12) & Mask51;

        return new Fe25519(f0, f1, f2, f3, f4);
    }

    public void ToBytes(Span<byte> dst)
    {
        if (dst.Length != 32)
            throw new ArgumentException("Expected 32 bytes.", nameof(dst));

        ulong f0 = F0, f1 = F1, f2 = F2, f3 = F3, f4 = F4;
        ulong c;

        c = f0 >> 51; f0 &= Mask51; f1 += c;
        c = f1 >> 51; f1 &= Mask51; f2 += c;
        c = f2 >> 51; f2 &= Mask51; f3 += c;
        c = f3 >> 51; f3 &= Mask51; f4 += c;
        c = f4 >> 51; f4 &= Mask51; f0 += c * 19;
        c = f0 >> 51; f0 &= Mask51; f1 += c;
        c = f1 >> 51; f1 &= Mask51; f2 += c;
        c = f2 >> 51; f2 &= Mask51; f3 += c;
        c = f3 >> 51; f3 &= Mask51; f4 += c;
        c = f4 >> 51; f4 &= Mask51; f0 += c * 19;

        // Canonical reduction: q = 1 if f >= 2^255 - 19, else 0.
        var q = (f0 + 19) >> 51;
        q = (f1 + q) >> 51;
        q = (f2 + q) >> 51;
        q = (f3 + q) >> 51;
        q = (f4 + q) >> 51;

        f0 += 19 * q;
        c = f0 >> 51; f0 &= Mask51; f1 += c;
        c = f1 >> 51; f1 &= Mask51; f2 += c;
        c = f2 >> 51; f2 &= Mask51; f3 += c;
        c = f3 >> 51; f3 &= Mask51; f4 += c;
        f4 &= Mask51;

        var w0 = f0 | (f1 << 51);
        var w1 = (f1 >> 13) | (f2 << 38);
        var w2 = (f2 >> 26) | (f3 << 25);
        var w3 = (f3 >> 39) | (f4 << 12);

        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(0, 8), w0);
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(8, 8), w1);
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(16, 8), w2);
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(24, 8), w3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Fe25519 Carry(ulong f0, ulong f1, ulong f2, ulong f3, ulong f4)
    {
        ulong c;
        c = f0 >> 51; f0 &= Mask51; f1 += c;
        c = f1 >> 51; f1 &= Mask51; f2 += c;
        c = f2 >> 51; f2 &= Mask51; f3 += c;
        c = f3 >> 51; f3 &= Mask51; f4 += c;
        c = f4 >> 51; f4 &= Mask51; f0 += c * 19;
        c = f0 >> 51; f0 &= Mask51; f1 += c;
        return new Fe25519(f0, f1, f2, f3, f4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fe25519 Add(in Fe25519 a, in Fe25519 b) =>
        Carry(a.F0 + b.F0, a.F1 + b.F1, a.F2 + b.F2, a.F3 + b.F3, a.F4 + b.F4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fe25519 Sub(in Fe25519 a, in Fe25519 b) =>
        Carry(
            a.F0 + FourP0 - b.F0,
            a.F1 + FourP1234 - b.F1,
            a.F2 + FourP1234 - b.F2,
            a.F3 + FourP1234 - b.F3,
            a.F4 + FourP1234 - b.F4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fe25519 Neg(in Fe25519 a) => Sub(in Zero, in a);

    public static Fe25519 Mul(in Fe25519 a, in Fe25519 b)
    {
        unchecked
        {
            ulong a0 = a.F0, a1 = a.F1, a2 = a.F2, a3 = a.F3, a4 = a.F4;
            ulong b0 = b.F0, b1 = b.F1, b2 = b.F2, b3 = b.F3, b4 = b.F4;

            var b1_19 = b1 * 19;
            var b2_19 = b2 * 19;
            var b3_19 = b3 * 19;
            var b4_19 = b4 * 19;

            var h0 = (UInt128)a0 * b0 + (UInt128)a1 * b4_19 + (UInt128)a2 * b3_19 + (UInt128)a3 * b2_19 + (UInt128)a4 * b1_19;
            var h1 = (UInt128)a0 * b1 + (UInt128)a1 * b0 + (UInt128)a2 * b4_19 + (UInt128)a3 * b3_19 + (UInt128)a4 * b2_19;
            var h2 = (UInt128)a0 * b2 + (UInt128)a1 * b1 + (UInt128)a2 * b0 + (UInt128)a3 * b4_19 + (UInt128)a4 * b3_19;
            var h3 = (UInt128)a0 * b3 + (UInt128)a1 * b2 + (UInt128)a2 * b1 + (UInt128)a3 * b0 + (UInt128)a4 * b4_19;
            var h4 = (UInt128)a0 * b4 + (UInt128)a1 * b3 + (UInt128)a2 * b2 + (UInt128)a3 * b1 + (UInt128)a4 * b0;

            var r0 = (ulong)h0 & Mask51; h1 += (ulong)(h0 >> 51);
            var r1 = (ulong)h1 & Mask51; h2 += (ulong)(h1 >> 51);
            var r2 = (ulong)h2 & Mask51; h3 += (ulong)(h2 >> 51);
            var r3 = (ulong)h3 & Mask51; h4 += (ulong)(h3 >> 51);
            var r4 = (ulong)h4 & Mask51;
            var carry4 = h4 >> 51;

            var t0 = (UInt128)r0 + carry4 * 19;
            r0 = (ulong)t0 & Mask51;
            var c = (ulong)(t0 >> 51);
            r1 += c;
            c = r1 >> 51; r1 &= Mask51; r2 += c;

            return new Fe25519(r0, r1, r2, r3, r4);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fe25519 Mul121665(in Fe25519 a)
    {
        unchecked
        {
            const ulong a24 = 121665;
            var h0 = (UInt128)a.F0 * a24;
            var h1 = (UInt128)a.F1 * a24;
            var h2 = (UInt128)a.F2 * a24;
            var h3 = (UInt128)a.F3 * a24;
            var h4 = (UInt128)a.F4 * a24;

            var r0 = (ulong)h0 & Mask51; h1 += (ulong)(h0 >> 51);
            var r1 = (ulong)h1 & Mask51; h2 += (ulong)(h1 >> 51);
            var r2 = (ulong)h2 & Mask51; h3 += (ulong)(h2 >> 51);
            var r3 = (ulong)h3 & Mask51; h4 += (ulong)(h3 >> 51);
            var r4 = (ulong)h4 & Mask51;
            var c4 = (ulong)(h4 >> 51);

            r0 += c4 * 19;
            var c0 = r0 >> 51; r0 &= Mask51; r1 += c0;
            return new Fe25519(r0, r1, r2, r3, r4);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fe25519 Square(in Fe25519 a) => Mul(in a, in a);

    private static Fe25519 SquareN(Fe25519 a, int n)
    {
        for (var i = 0; i < n; i++)
            a = Square(in a);
        return a;
    }

    private static (Fe25519 T250, Fe25519 Z2, Fe25519 Z11) Pow250Chain(in Fe25519 z)
    {
        var z2 = Square(in z);
        var t0 = Square(in z2);
        var z8 = Square(in t0);
        var z9 = Mul(in z8, in z);
        var z11 = Mul(in z9, in z2);
        var t1 = Square(in z11);
        var z5 = Mul(in t1, in z9);

        var z10 = Mul(SquareN(z5, 5), in z5);
        var z20 = Mul(SquareN(z10, 10), in z10);
        var z40 = Mul(SquareN(z20, 20), in z20);
        var z50 = Mul(SquareN(z40, 10), in z10);
        var z100 = Mul(SquareN(z50, 50), in z50);
        var z200 = Mul(SquareN(z100, 100), in z100);
        var z250 = Mul(SquareN(z200, 50), in z50);

        return (z250, z2, z11);
    }

    public static Fe25519 Invert(in Fe25519 z)
    {
        var (t250, _, z11) = Pow250Chain(in z);
        return Mul(SquareN(t250, 5), in z11);
    }

    public static Fe25519 PowPMinus1Div2(in Fe25519 z)
    {
        var (t250, z2, _) = Pow250Chain(in z);
        var z4 = Square(in z2);
        var z6 = Mul(in z4, in z2);
        return Mul(SquareN(t250, 4), in z6);
    }

    // NoInlining prevents JIT and NativeAOT from seeing the {0, 1} range of swap
    // at call sites and synthesizing a secret-dependent branch.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong SelectMask(ulong swap) => unchecked(0UL - swap);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void CSwap(ref Fe25519 a, ref Fe25519 b, ulong swap)
    {
        var mask = SelectMask(swap);
        var d0 = mask & (a.F0 ^ b.F0);
        var d1 = mask & (a.F1 ^ b.F1);
        var d2 = mask & (a.F2 ^ b.F2);
        var d3 = mask & (a.F3 ^ b.F3);
        var d4 = mask & (a.F4 ^ b.F4);

        a = new Fe25519(a.F0 ^ d0, a.F1 ^ d1, a.F2 ^ d2, a.F3 ^ d3, a.F4 ^ d4);
        b = new Fe25519(b.F0 ^ d0, b.F1 ^ d1, b.F2 ^ d2, b.F3 ^ d3, b.F4 ^ d4);
    }
}
