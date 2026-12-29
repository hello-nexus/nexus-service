using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// Generates and formats the 10-digit Nexus Assist support code (Spec Section 2.1):
/// 4 locator digits from nexus-api + 6 secret digits (PRS) generated on the PC via
/// CSPRNG with strict rejection sampling to eliminate modulo bias.
/// </summary>
public static class SupportCodeGenerator
{
    public const int LocatorLength = 4;
    public const int SecretLength = 6;
    private const uint SecretSpace = 1_000_000u;

    /// <summary>
    /// Largest multiple of 1,000,000 strictly representable in uint32:
    /// floor(2^32 / 10^6) * 10^6 = 4294 * 1_000_000 = 4_294_000_000.
    /// </summary>
    public const uint RejectionBound = 4_294_000_000u;

    /// <summary>
    /// Generates 6 ASCII decimal digits ('0'-'9') using CSPRNG rejection sampling.
    /// Caller owns the returned buffer and MUST zeroize it via CryptographicOperations.ZeroMemory
    /// as soon as the offer is consumed, burned, cancelled, or expired.
    /// </summary>
    public static byte[] GenerateSecretPrsBytes()
    {
        var value = SampleUniformSecret();
        return FormatSecretBytes(value);
    }

    /// <summary>
    /// Samples a uniform integer in [0, 999999] using exact rejection sampling
    /// over 32-bit CSPRNG values (Spec Section 2.1).
    /// </summary>
    public static uint SampleUniformSecret()
    {
        Span<byte> buf = stackalloc byte[4];
        try
        {
            while (true)
            {
                RandomNumberGenerator.Fill(buf);
                var sample = BinaryPrimitives.ReadUInt32BigEndian(buf);
                if (sample < RejectionBound)
                    return sample % SecretSpace;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buf);
        }
    }

    internal static uint SampleUniformSecret(Func<uint> nextU32)
    {
        ArgumentNullException.ThrowIfNull(nextU32);
        while (true)
        {
            var sample = nextU32();
            if (sample < RejectionBound)
                return sample % SecretSpace;
        }
    }

    public static byte[] FormatSecretBytes(uint secretValue)
    {
        if (secretValue >= SecretSpace)
            throw new ArgumentOutOfRangeException(nameof(secretValue), "Secret value must be in [0, 999999].");

        var bytes = new byte[SecretLength];
        var v = secretValue;
        for (var i = SecretLength - 1; i >= 0; i--)
        {
            bytes[i] = (byte)('0' + (v % 10));
            v /= 10;
        }
        return bytes;
    }

    public static bool IsValidLocator4(string? locator4)
    {
        if (string.IsNullOrEmpty(locator4) || locator4.Length != LocatorLength)
            return false;

        for (var i = 0; i < LocatorLength; i++)
        {
            if (locator4[i] < '0' || locator4[i] > '9')
                return false;
        }
        return true;
    }

    public static bool IsValidSecretPrs(ReadOnlySpan<byte> prs)
    {
        if (prs.Length != SecretLength)
            return false;

        for (var i = 0; i < SecretLength; i++)
        {
            if (prs[i] < (byte)'0' || prs[i] > (byte)'9')
                return false;
        }
        return true;
    }

    /// <summary>
    /// Formats the 10-digit support code as "LLLL SSS SSS" (Spec Section 2.1).
    /// </summary>
    public static string FormatDisplayCode(string locator4, ReadOnlySpan<byte> secretPrsBytes)
    {
        if (!IsValidLocator4(locator4))
            throw new ArgumentException("locator4 must be 4 ASCII digits.", nameof(locator4));
        if (!IsValidSecretPrs(secretPrsBytes))
            throw new ArgumentException("secretPrsBytes must be 6 ASCII digits.", nameof(secretPrsBytes));

        Span<char> chars = stackalloc char[12];
        try
        {
            for (var i = 0; i < 4; i++)
                chars[i] = locator4[i];
            chars[4] = ' ';
            chars[5] = (char)secretPrsBytes[0];
            chars[6] = (char)secretPrsBytes[1];
            chars[7] = (char)secretPrsBytes[2];
            chars[8] = ' ';
            chars[9] = (char)secretPrsBytes[3];
            chars[10] = (char)secretPrsBytes[4];
            chars[11] = (char)secretPrsBytes[5];
            return new string(chars);
        }
        finally
        {
            chars.Clear();
        }
    }
}
