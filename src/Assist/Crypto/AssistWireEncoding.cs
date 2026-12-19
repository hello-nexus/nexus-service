using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Nexus.Service.Assist.Crypto;

/// <summary>
/// Spec Section 0.1 binary encoding helpers (big-endian integers, length-prefixed byte strings, NUL-free UTF-8/ASCII).
/// </summary>
internal static class AssistWireEncoding
{
    public const ushort ProtocolVersion = 0x0003;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static byte[] EncodeUtf8NoNul(string value, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        if (value.Contains('\0'))
            throw new ArgumentException("String must not contain NUL bytes.", paramName);
        if (value.StartsWith('\uFEFF'))
            throw new ArgumentException("String must not start with a UTF-8 BOM (U+FEFF).", paramName);

        try
        {
            return StrictUtf8.GetBytes(value);
        }
        catch (EncoderFallbackException ex)
        {
            throw new ArgumentException("String contains invalid UTF-16 surrogate code units.", paramName, ex);
        }
    }

    public static byte[] EncodeAsciiNoNul(string value, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '\0' || ch > 0x7F)
                throw new ArgumentException("String must be NUL-free ASCII.", paramName);
        }

        return Encoding.ASCII.GetBytes(value);
    }

    public static void WriteU8(IBufferWriter<byte> writer, byte value)
    {
        var span = writer.GetSpan(1);
        span[0] = value;
        writer.Advance(1);
    }

    public static void WriteU16Be(IBufferWriter<byte> writer, ushort value)
    {
        var span = writer.GetSpan(2);
        BinaryPrimitives.WriteUInt16BigEndian(span, value);
        writer.Advance(2);
    }

    public static void WriteU32Be(IBufferWriter<byte> writer, uint value)
    {
        var span = writer.GetSpan(4);
        BinaryPrimitives.WriteUInt32BigEndian(span, value);
        writer.Advance(4);
    }

    public static void WriteU64Be(IBufferWriter<byte> writer, ulong value)
    {
        var span = writer.GetSpan(8);
        BinaryPrimitives.WriteUInt64BigEndian(span, value);
        writer.Advance(8);
    }

    public static void WriteRaw(IBufferWriter<byte> writer, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return;

        var span = writer.GetSpan(bytes.Length);
        bytes.CopyTo(span);
        writer.Advance(bytes.Length);
    }

    public static void WriteLv8(IBufferWriter<byte> writer, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(bytes), "Length exceeds lv8 maximum (255).");

        WriteU8(writer, (byte)bytes.Length);
        WriteRaw(writer, bytes);
    }

    public static void WriteLv16(IBufferWriter<byte> writer, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(bytes), "Length exceeds lv16 maximum (65535).");

        WriteU16Be(writer, (ushort)bytes.Length);
        WriteRaw(writer, bytes);
    }

    public static void WriteLv16U16Be(IBufferWriter<byte> writer, ushort value)
    {
        WriteU16Be(writer, 2);
        WriteU16Be(writer, value);
    }

    public static void ValidateLength(ReadOnlySpan<byte> bytes, int expectedLength, string paramName)
    {
        if (bytes.Length != expectedLength)
            throw new ArgumentException($"Expected {expectedLength} bytes.", paramName);
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> data)
    {
        var b64 = Convert.ToBase64String(data);
        return b64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Strict RFC 4648 Section 5 unpadded canonical base64url decoder (Spec Section 0.1).
    /// Rejects '=', '+', '/', whitespace, invalid lengths, and non-zero unused trailing bits.
    /// </summary>
    public static bool TryBase64UrlDecode(string? input, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrEmpty(input))
            return false;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            var ok = (c >= 'A' && c <= 'Z')
                || (c >= 'a' && c <= 'z')
                || (c >= '0' && c <= '9')
                || c == '-'
                || c == '_';
            if (!ok)
                return false;
        }

        var rem = input.Length % 4;
        if (rem == 1)
            return false;

        var padded = input.Replace('-', '+').Replace('_', '/');
        if (rem == 2)
            padded += "==";
        else if (rem == 3)
            padded += "=";

        try
        {
            var decoded = Convert.FromBase64String(padded);
            if (!string.Equals(Base64UrlEncode(decoded), input, StringComparison.Ordinal))
                return false;
            bytes = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
