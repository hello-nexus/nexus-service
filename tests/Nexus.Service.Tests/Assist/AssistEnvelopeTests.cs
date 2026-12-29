using System;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Session;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistEnvelopeTests
{
    private static (ECDsa Key, AssistPublicKey Entry) CreateKey(string kid)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key, new AssistPublicKey(kid, key.ExportSubjectPublicKeyInfo()));
    }

    [Fact]
    public void SignedEnvelope_VerifiesValidEnvelope_AndRejectsBadSigWrongKidDomainAndTrailing()
    {
        var (key, entry) = CreateKey("api-p256-2026-01");
        using (key)
        {
            var payload = Encoding.UTF8.GetBytes("{\"v\":3,\"seq\":1}");
            var envelope = SignedEnvelope.Create(AssistDomainSeparators.Lease, entry.Kid, payload, key);

            var ok = SignedEnvelope.VerifyWithSpki(envelope, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid);
            Assert.True(ok.IsValid);
            Assert.Equal(entry.Kid, ok.Envelope!.Value.Kid);
            Assert.Equal(payload, ok.Envelope!.Value.Payload.ToArray());

            // Bad signature (flip last byte).
            var badSig = (byte[])envelope.Clone();
            badSig[^1] ^= 0xFF;
            Assert.Equal(EnvelopeVerificationFailure.InvalidSignature,
                SignedEnvelope.VerifyWithSpki(badSig, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);

            // Wrong domain separator.
            Assert.Equal(EnvelopeVerificationFailure.InvalidSignature,
                SignedEnvelope.VerifyWithSpki(envelope, AssistDomainSeparators.RepCredential, entry.SpkiDer.Span, entry.Kid).Failure);

            // Trailing bytes rejected.
            var withTrailing = new byte[envelope.Length + 1];
            envelope.CopyTo(withTrailing, 0);
            Assert.Equal(EnvelopeVerificationFailure.TrailingBytes,
                SignedEnvelope.VerifyWithSpki(withTrailing, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);

            // Wrong kid and malformed key.
            Assert.Equal(EnvelopeVerificationFailure.UnknownKid,
                SignedEnvelope.VerifyWithSpki(envelope, AssistDomainSeparators.Lease, entry.SpkiDer.Span, "wrong-kid").Failure);
            Assert.Equal(EnvelopeVerificationFailure.InvalidFormat,
                SignedEnvelope.VerifyWithSpki(envelope, AssistDomainSeparators.Lease, new byte[10], entry.Kid).Failure);
        }
    }

    [Fact]
    public void SignedEnvelope_RejectsInvalidKidBoundsPayloadBoundsAndTruncatedFrames()
    {
        var (key, entry) = CreateKey("k");
        using (key)
        {
            // Truncated < 69 bytes.
            Assert.Equal(EnvelopeVerificationFailure.InvalidFormat,
                SignedEnvelope.VerifyWithSpki(new byte[68], AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);

            // kid length 0.
            var zeroKid = new byte[70];
            zeroKid[0] = 0;
            Assert.Equal(EnvelopeVerificationFailure.InvalidKid,
                SignedEnvelope.VerifyWithSpki(zeroKid, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);

            // kid length > 64.
            var longKid = new byte[140];
            longKid[0] = 65;
            Assert.Equal(EnvelopeVerificationFailure.InvalidKid,
                SignedEnvelope.VerifyWithSpki(longKid, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);

            // kid with NUL byte and non-ASCII byte.
            var nulKid = new byte[72];
            nulKid[0] = 2;
            nulKid[1] = (byte)'a';
            nulKid[2] = 0x00;
            Assert.Equal(EnvelopeVerificationFailure.InvalidKid,
                SignedEnvelope.VerifyWithSpki(nulKid, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);

            var nonAsciiKid = new byte[72];
            nonAsciiKid[0] = 2;
            nonAsciiKid[1] = (byte)'a';
            nonAsciiKid[2] = 0x80;
            Assert.Equal(EnvelopeVerificationFailure.InvalidKid,
                SignedEnvelope.VerifyWithSpki(nonAsciiKid, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);

            // payload length 0 and > 65000.
            var zeroPayload = new byte[70];
            zeroPayload[0] = 1;
            zeroPayload[1] = (byte)'k';
            zeroPayload[2] = 0x00;
            zeroPayload[3] = 0x00;
            Assert.Equal(EnvelopeVerificationFailure.InvalidPayloadBounds,
                SignedEnvelope.VerifyWithSpki(zeroPayload, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);

            var hugePayload = new byte[70];
            hugePayload[0] = 1;
            hugePayload[1] = (byte)'k';
            hugePayload[2] = 0xFE; // 65024 > 65000
            hugePayload[3] = 0x00;
            Assert.Equal(EnvelopeVerificationFailure.InvalidPayloadBounds,
                SignedEnvelope.VerifyWithSpki(hugePayload, AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);

            // Truncated mid-payload / mid-signature.
            var valid = SignedEnvelope.Create(AssistDomainSeparators.Lease, "k", Encoding.UTF8.GetBytes("{\"ok\":true}"), key);
            Assert.Equal(EnvelopeVerificationFailure.InvalidFormat,
                SignedEnvelope.VerifyWithSpki(valid.AsSpan(0, valid.Length - 1), AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);
            Assert.Equal(EnvelopeVerificationFailure.InvalidFormat,
                SignedEnvelope.VerifyWithSpki(valid.AsSpan(0, 70), AssistDomainSeparators.Lease, entry.SpkiDer.Span, entry.Kid).Failure);
        }
    }

    [Fact]
    public void StrictJsonReader_RejectsAllMalformedFormsAndValidatesHelpers()
    {
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("   \t\r\n  "), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"a\":1,\"a\":2}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"nested\":{\"k\":1,\"k\":2}}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("/* comment */{}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"a\":1,}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{}{}"), out _));

        var withBom = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}' };
        Assert.False(StrictJsonReader.ValidateStructure(withBom, out _));
        Assert.False(StrictJsonReader.ValidateStructure(new byte[] { (byte)'{', 0xFF, (byte)'}' }, out _));

        // Float, exponent float, positive unsafe int, negative unsafe int (-2^53).
        foreach (var badNum in new[] { "12.0", "1e5", "1E2", "9007199254740992", "-9007199254740992" })
        {
            var r = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(badNum), StrictJsonReader.StrictOptions);
            Assert.True(r.Read());
            Assert.False(StrictJsonReader.TryReadSafeInt64(ref r, out _));
        }

        // Helpers: IsLowercaseHex, IsCanonicalUuid, SanitizeDisplayText.
        Assert.True(StrictJsonReader.IsLowercaseHex("0123456789abcdef", 16));
        Assert.False(StrictJsonReader.IsLowercaseHex("0123456789ABCDEF", 16));
        Assert.False(StrictJsonReader.IsLowercaseHex("0123456789abcdeg", 16));
        Assert.False(StrictJsonReader.IsLowercaseHex("0123", 16));

        Assert.True(StrictJsonReader.IsCanonicalUuid("550e8400-e29b-41d4-a716-446655440000"));
        Assert.False(StrictJsonReader.IsCanonicalUuid("550E8400-e29b-41d4-a716-446655440000"));
        Assert.False(StrictJsonReader.IsCanonicalUuid("550e8400e29b41d4a716446655440000"));

        // Strip Cc (control) and Cf (bidi RLO \u202E) and enforce maxLength.
        var sanitized = StrictJsonReader.SanitizeDisplayText("  iBUY\u202EPOWER\u0007 Support  ", maxLength: 16);
        Assert.Equal("iBUYPOWER Supp", sanitized);
    }

    [Fact]
    public void RelayEndpoint_RejectsControlCharsBackslashesTrailingDotLocalhostDotSegmentsAndPercentEncoding()
    {
        Assert.True(RelayEndpoint.TryParseStrictWss("wss://relay.hellonexus.com:443/ws/support", out var ok));
        Assert.Equal("relay.hellonexus.com", ok.Host);
        Assert.Equal(443, ok.Port);
        Assert.Equal("/ws/support", ok.Path);

        foreach (var badUrl in new[]
        {
            "ws://relay.hellonexus.com:443/ws/support",
            "wss://127.0.0.1:443/ws/support",
            "wss://[::1]:443/ws/support",
            "wss://localhost:443/ws/support",
            "wss://localhost.:443/ws/support",
            "wss://sub.localhost:443/ws/support",
            "wss://sub.localhost.:443/ws/support",
            "wss://relay.hellonexus.com:443/ws/support?q=1",
            "wss://relay.hellonexus.com:443/ws/support#frag",
            "wss://user:pass@relay.hellonexus.com:443/ws/support",
            "wss://relay.hellonexus.com\r\n:443/ws/support",
            "wss://relay.hellonexus.com\t:443/ws/support",
            "wss://relay.hellonexus.com\\ws\\support",
            "wss://relay.hellonexus.com:443/ws/../support",
            "wss://relay.hellonexus.com:443/ws/./support",
            "wss://relay.hellonexus.com:443/ws/%2e%2e/support",
            "wss://relay.hellonexus.com:443",
            "wss://relay.hellonexus.com:443/ws/other",
        })
        {
            Assert.False(RelayEndpoint.TryParseStrictWss(badUrl, out _), $"Expected rejection for '{badUrl}'");
        }
    }

    [Fact]
    public void StrictJsonReader_RejectsUnpairedSurrogatesAndValidatesExactSafeIntegerBoundaries()
    {
        // M1: Unpaired UTF-16 surrogate escapes in property names and string values must return false without throwing.
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"\\uD800\":1}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"\\uDC00\":1}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"k\":\"\\uD800\"}"), out _));
        Assert.False(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"k\":\"\\uDFFF\"}"), out _));
        Assert.True(StrictJsonReader.ValidateStructure(Encoding.UTF8.GetBytes("{\"k\":\"\\uD83D\\uDE00\"}"), out _));

        // Exact safe int64 boundaries: -(2^53 - 1) and +(2^53 - 1).
        foreach (var (raw, expected) in new[]
        {
            ("9007199254740991", StrictJsonReader.MaxSafeInteger),
            ("-9007199254740991", StrictJsonReader.MinSafeInteger),
            ("0", 0L),
        })
        {
            var r = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(raw), StrictJsonReader.StrictOptions);
            Assert.True(r.Read());
            Assert.True(StrictJsonReader.TryReadSafeInt64(ref r, out var parsed));
            Assert.Equal(expected, parsed);
        }

        // TryReadSafeUInt64 rejects negatives and accepts 0 and 2^53 - 1.
        {
            var rNeg = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes("-1"), StrictJsonReader.StrictOptions);
            Assert.True(rNeg.Read());
            Assert.False(StrictJsonReader.TryReadSafeUInt64(ref rNeg, out _));

            var rMax = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes("9007199254740991"), StrictJsonReader.StrictOptions);
            Assert.True(rMax.Read());
            Assert.True(StrictJsonReader.TryReadSafeUInt64(ref rMax, out var uMax));
            Assert.Equal(StrictJsonReader.MaxSafeUInt64, uMax);
        }

        // TryReadSafeInt32 rejects int32 overflow/underflow and accepts int.MinValue / int.MaxValue.
        foreach (var bad32 in new[] { "2147483648", "-2147483649" })
        {
            var r = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(bad32), StrictJsonReader.StrictOptions);
            Assert.True(r.Read());
            Assert.False(StrictJsonReader.TryReadSafeInt32(ref r, out _));
        }

        foreach (var (good32, expected32) in new[] { ("2147483647", int.MaxValue), ("-2147483648", int.MinValue) })
        {
            var r = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(good32), StrictJsonReader.StrictOptions);
            Assert.True(r.Read());
            Assert.True(StrictJsonReader.TryReadSafeInt32(ref r, out var parsed32));
            Assert.Equal(expected32, parsed32);
        }
    }

    [Fact]
    public void SignedEnvelope_CreateValidation_SpkiValidation_AndIndependentPythonWireVector()
    {
        var (key, entry) = CreateKey("api-p256-2026-01");
        using (key)
        {
            var payload = Encoding.UTF8.GetBytes("{\"v\":3,\"seq\":1}");

            // Input validation on SignedEnvelope.Create.
            Assert.Throws<ArgumentException>(() => SignedEnvelope.Create("", entry.Kid, payload, key));
            Assert.Throws<ArgumentException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, "", payload, key));
            Assert.Throws<ArgumentException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, new string('a', 65), payload, key));
            Assert.Throws<ArgumentException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, "bad\u0080kid", payload, key));
            Assert.Throws<ArgumentOutOfRangeException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, entry.Kid, Array.Empty<byte>(), key));
            Assert.Throws<ArgumentOutOfRangeException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, entry.Kid, new byte[SignedEnvelope.MaxPayloadLength + 1], key));
            Assert.Throws<CryptographicException>(() => SignedEnvelope.Create(AssistDomainSeparators.Lease, entry.Kid, payload, _ => new byte[63]));

            // Independent cross-language Python vector for SignedEnvelope wire framing and signature input.
            byte[]? capturedSigInput = null;
            var fixedSig = new byte[64];
            for (var i = 0; i < fixedSig.Length; i++) fixedSig[i] = (byte)(i + 1);
            var env = SignedEnvelope.Create(
                AssistDomainSeparators.Lease,
                "api-p256-2026-01",
                payload,
                sigInput =>
                {
                    capturedSigInput = sigInput.ToArray();
                    return fixedSig;
                });

            Assert.NotNull(capturedSigInput);
            Assert.Equal(55, capturedSigInput!.Length);
            Assert.Equal(
                "6e657875732d6173736973742d6c656173652d7633106170692d703235362d323032362d3031000f7b2276223a332c22736571223a317d",
                Convert.ToHexStringLower(capturedSigInput));
            Assert.Equal(
                "3b5e41504e4ec8f5117f03ac1690589e6737686c9febaa7bda0b96d12d8870ea",
                Convert.ToHexStringLower(SHA256.HashData(capturedSigInput)));
            Assert.Equal(
                "106170692d703235362d323032362d3031000f7b2276223a332c22736571223a317d",
                Convert.ToHexStringLower(env.AsSpan(0, env.Length - 64)));
            Assert.Equal(fixedSig, env.AsSpan(env.Length - 64).ToArray());
        }

        // AssistPublicKey.IsValidCanonicalP256Spki rejects P-384 and non-canonical / compressed P-256 SPKI.
        using (var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
        {
            Assert.False(AssistPublicKey.IsValidCanonicalP256Spki(p384.ExportSubjectPublicKeyInfo()));
        }

        var validSpki = entry.SpkiDer.ToArray();
        Assert.True(AssistPublicKey.IsValidCanonicalP256Spki(validSpki));

        // Compressed point indicator (0x02 instead of 0x04) at byte 26 rejected.
        var compressed = (byte[])validSpki.Clone();
        compressed[26] = 0x02;
        Assert.False(AssistPublicKey.IsValidCanonicalP256Spki(compressed));

        // Non-minimal DER prefix (mutated length byte) rejected.
        var nonMinimal = (byte[])validSpki.Clone();
        nonMinimal[1] = 0x58;
        Assert.False(AssistPublicKey.IsValidCanonicalP256Spki(nonMinimal));
    }

    [Fact]
    public void RelayEndpoint_RejectsIntegerHexAndOctalIpv4Literals()
    {
        foreach (var badUrl in new[]
        {
            "wss://2130706433/ws/support",
            "wss://2130706433:443/ws/support",
            "wss://0x7f000001/ws/support",
            "wss://0177.0.0.1/ws/support",
        })
        {
            Assert.False(RelayEndpoint.TryParseStrictWss(badUrl, out _), $"Expected rejection for '{badUrl}'");
        }
    }
}
