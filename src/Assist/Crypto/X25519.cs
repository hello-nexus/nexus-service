using System;
using System.Security.Cryptography;

namespace Nexus.Service.Assist.Crypto;

/// <summary>
/// RFC 7748 X25519 Montgomery ladder and RFC 9380 / draft-irtf-cfrg-cpace-21
/// Elligator 2 map-to-curve over GF(2^255 - 19).
/// </summary>
internal static class X25519
{
    public const int ScalarSize = 32;
    public const int FieldSize = 32;

    private static ReadOnlySpan<byte> Basepoint =>
    [
        9, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
    ];

    private static ReadOnlySpan<byte> NeutralElement =>
    [
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
    ];

    public static bool IsNeutral(ReadOnlySpan<byte> point) =>
        point.Length == FieldSize && CryptographicOperations.FixedTimeEquals(point, NeutralElement);

    public static void DerivePublicKey(ReadOnlySpan<byte> scalar, Span<byte> output) =>
        ScalarMult(scalar, Basepoint, output);

    public static byte[] DerivePublicKey(ReadOnlySpan<byte> scalar)
    {
        var result = new byte[FieldSize];
        ScalarMult(scalar, Basepoint, result);
        return result;
    }

    public static void ScalarMult(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoordinate, Span<byte> output)
    {
        if (scalar.Length != ScalarSize)
            throw new ArgumentException("Scalar must be 32 bytes.", nameof(scalar));
        if (uCoordinate.Length != FieldSize)
            throw new ArgumentException("u-coordinate must be 32 bytes.", nameof(uCoordinate));
        if (output.Length != FieldSize)
            throw new ArgumentException("Output must be 32 bytes.", nameof(output));

        Span<byte> k = stackalloc byte[ScalarSize];
        try
        {
            scalar.CopyTo(k);
            k[0] &= 248;
            k[31] &= 127;
            k[31] |= 64;

            var x1 = Fe25519.FromBytes(uCoordinate);
            var x2 = Fe25519.One;
            var z2 = Fe25519.Zero;
            var x3 = x1;
            var z3 = Fe25519.One;

            ulong swap = 0;

            for (var t = 254; t >= 0; t--)
            {
                var kt = (ulong)((k[t >> 3] >> (t & 7)) & 1);
                swap ^= kt;
                Fe25519.CSwap(ref x2, ref x3, swap);
                Fe25519.CSwap(ref z2, ref z3, swap);
                swap = kt;

                var a = Fe25519.Add(in x2, in z2);
                var aa = Fe25519.Square(in a);
                var b = Fe25519.Sub(in x2, in z2);
                var bb = Fe25519.Square(in b);
                var e = Fe25519.Sub(in aa, in bb);
                var c = Fe25519.Add(in x3, in z3);
                var d = Fe25519.Sub(in x3, in z3);
                var da = Fe25519.Mul(in d, in a);
                var cb = Fe25519.Mul(in c, in b);
                var daPlusCb = Fe25519.Add(in da, in cb);
                var daMinusCb = Fe25519.Sub(in da, in cb);

                x3 = Fe25519.Square(in daPlusCb);
                var daMinusCbSq = Fe25519.Square(in daMinusCb);
                z3 = Fe25519.Mul(in x1, in daMinusCbSq);
                x2 = Fe25519.Mul(in aa, in bb);
                var a24e = Fe25519.Mul121665(in e);
                var aaPlusA24e = Fe25519.Add(in aa, in a24e);
                z2 = Fe25519.Mul(in e, in aaPlusA24e);
            }

            Fe25519.CSwap(ref x2, ref x3, swap);
            Fe25519.CSwap(ref z2, ref z3, swap);

            var z2Inv = Fe25519.Invert(in z2);
            var result = Fe25519.Mul(in x2, in z2Inv);
            result.ToBytes(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(k);
        }
    }

    public static byte[] ScalarMult(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoordinate)
    {
        var result = new byte[FieldSize];
        ScalarMult(scalar, uCoordinate, result);
        return result;
    }

    /// <summary>
    /// Mandatory X25519 DH wrapper that rejects all-zero (low-order) shared secrets.
    /// </summary>
    public static void ScalarMultVfy(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoordinate, Span<byte> output)
    {
        ScalarMult(scalar, uCoordinate, output);
        if (IsNeutral(output))
        {
            CryptographicOperations.ZeroMemory(output);
            throw new CryptographicException("X25519 abort: shared point is the neutral element (low-order peer share).");
        }
    }

    public static byte[] ScalarMultVfy(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoordinate)
    {
        var result = new byte[FieldSize];
        ScalarMultVfy(scalar, uCoordinate, result);
        return result;
    }

    public static void Elligator2(ReadOnlySpan<byte> rBytes, Span<byte> output)
    {
        if (rBytes.Length != FieldSize)
            throw new ArgumentException("Input field element must be 32 bytes.", nameof(rBytes));
        if (output.Length != FieldSize)
            throw new ArgumentException("Output must be 32 bytes.", nameof(output));

        var r = Fe25519.FromBytes(rBytes);
        var r2 = Fe25519.Square(in r);

        // denom = 1 + 2 * r^2 (never 0 in GF(2^255 - 19))
        var twoR2 = Fe25519.Add(in r2, in r2);
        var denom = Fe25519.Add(in Fe25519.One, in twoR2);
        var denomInv = Fe25519.Invert(in denom);

        var negA = Fe25519.Neg(in Fe25519.A);
        var v = Fe25519.Mul(in negA, in denomInv);

        // rhs = v^3 + A * v^2 + v
        var v2 = Fe25519.Square(in v);
        var v3 = Fe25519.Mul(in v2, in v);
        var av2 = Fe25519.Mul(in Fe25519.A, in v2);
        var rhs = Fe25519.Add(Fe25519.Add(in v3, in av2), in v);

        var epsilon = Fe25519.PowPMinus1Div2(in rhs);

        // Branchless draft-21 Appendix A.5 selection: x = epsilon * v - (1 - epsilon) * (A / 2)
        var epsV = Fe25519.Mul(in epsilon, in v);
        var oneMinusEps = Fe25519.Sub(in Fe25519.One, in epsilon);
        var corr = Fe25519.Mul(in oneMinusEps, in Fe25519.AHalf);
        var x = Fe25519.Sub(in epsV, in corr);

        x.ToBytes(output);
    }

    public static byte[] Elligator2(ReadOnlySpan<byte> rBytes)
    {
        var result = new byte[FieldSize];
        Elligator2(rBytes, result);
        return result;
    }
}
