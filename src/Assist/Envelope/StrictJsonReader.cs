using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Nexus.Service.Assist.Envelope;

/// <summary>
/// Strict RFC 8259 JSON validation and parsing helpers for Nexus Assist v3 payloads
/// (Spec Section 3.3 Rule 3).
/// Enforces: valid UTF-8 with no BOM, no comments/trailing commas, no duplicate object keys
/// at any nesting depth, IEEE-754 safe integer bounds, and canonical hex/UUID formats.
/// Fully Native AOT compatible (uses Utf8JsonReader only, zero reflection).
/// </summary>
public static class StrictJsonReader
{
    public const long MinSafeInteger = -9_007_199_254_740_991L; // -(2^53 - 1)
    public const long MaxSafeInteger = 9_007_199_254_740_991L;  // +(2^53 - 1)
    public const ulong MaxSafeUInt64 = 9_007_199_254_740_991UL;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static readonly JsonReaderOptions StrictOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 32,
    };

    /// <summary>
    /// Validates that <paramref name="utf8Json"/> is valid UTF-8 (no BOM), valid strict JSON,
    /// contains no duplicate keys at any object nesting level, and has no trailing tokens.
    /// </summary>
    public static bool ValidateStructure(ReadOnlySpan<byte> utf8Json, out string? error)
    {
        if (utf8Json.IsEmpty)
        {
            error = "JSON payload is empty.";
            return false;
        }

        // Reject UTF-8 BOM (EF BB BF).
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            error = "JSON payload must not start with a UTF-8 BOM.";
            return false;
        }

        // Reject invalid UTF-8 sequences explicitly.
        try
        {
            _ = StrictUtf8.GetCharCount(utf8Json);
        }
        catch (DecoderFallbackException)
        {
            error = "JSON payload contains invalid UTF-8 bytes.";
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(utf8Json, StrictOptions);
            var keyScopes = new Stack<HashSet<string>>();
            var hasTokens = false;

            while (reader.Read())
            {
                hasTokens = true;
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        keyScopes.Push(new HashSet<string>(StringComparer.Ordinal));
                        break;

                    case JsonTokenType.EndObject:
                        if (keyScopes.Count == 0)
                        {
                            error = "Unbalanced JSON object.";
                            return false;
                        }
                        keyScopes.Pop();
                        break;

                    case JsonTokenType.PropertyName:
                        if (keyScopes.Count == 0)
                        {
                            error = "Property name outside JSON object.";
                            return false;
                        }
                        var name = reader.GetString()!;
                        if (!keyScopes.Peek().Add(name))
                        {
                            error = $"Duplicate JSON object key '{name}'.";
                            return false;
                        }
                        break;

                    case JsonTokenType.String:
                        // Force string unescaping so unpaired UTF-16 surrogate escapes (\uD800..\uDFFF)
                        // are rejected up front rather than throwing in downstream parsers.
                        _ = reader.GetString();
                        break;
                }
            }

            if (!hasTokens)
            {
                error = "JSON payload contains no tokens.";
                return false;
            }

            if (reader.BytesConsumed != utf8Json.Length)
            {
                error = "JSON payload contains trailing bytes.";
                return false;
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            error = $"Invalid JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryReadSafeInt64(ref Utf8JsonReader reader, out long value)
    {
        value = 0;
        if (reader.TokenType != JsonTokenType.Number)
            return false;

        // Reject floats / exponents by inspecting the raw token bytes.
        var raw = reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan.ToArray();
        for (var i = 0; i < raw.Length; i++)
        {
            var b = raw[i];
            if (b is (byte)'.' or (byte)'e' or (byte)'E')
                return false;
        }

        if (!reader.TryGetInt64(out var parsed))
            return false;

        if (parsed < MinSafeInteger || parsed > MaxSafeInteger)
            return false;

        value = parsed;
        return true;
    }

    public static bool TryReadSafeUInt64(ref Utf8JsonReader reader, out ulong value)
    {
        value = 0;
        if (!TryReadSafeInt64(ref reader, out var signed) || signed < 0)
            return false;

        value = (ulong)signed;
        return true;
    }

    public static bool TryReadSafeInt32(ref Utf8JsonReader reader, out int value)
    {
        value = 0;
        if (!TryReadSafeInt64(ref reader, out var signed))
            return false;
        if (signed < int.MinValue || signed > int.MaxValue)
            return false;

        value = (int)signed;
        return true;
    }

    public static bool IsLowercaseHex(string? value, int expectedCharLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length != expectedCharLength)
            return false;

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        }

        return true;
    }

    public static bool IsCanonicalUuid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 36)
            return false;

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (i is 8 or 13 or 18 or 23)
            {
                if (c != '-')
                    return false;
            }
            else if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Strips Unicode control characters (Cc, Cf including bidi formatting characters)
    /// for safe display in native prompts (Spec Sections 3.4, 7.2, 7.4).
    /// </summary>
    public static string SanitizeDisplayText(string input, int maxLength = 64)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var sb = new StringBuilder(Math.Min(input.Length, maxLength));
        foreach (var rune in input.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(rune);
            if (cat is System.Globalization.UnicodeCategory.Control
                or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator
                or System.Globalization.UnicodeCategory.Surrogate
                or System.Globalization.UnicodeCategory.PrivateUse
                or System.Globalization.UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }

            if (sb.Length + rune.Utf16SequenceLength > maxLength)
                break;

            sb.Append(rune.ToString());
        }

        return sb.ToString().Trim();
    }
}
