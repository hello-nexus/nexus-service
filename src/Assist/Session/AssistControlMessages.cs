using System;
using System.Buffers;
using System.Text;
using System.Text.Json;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// AOT-safe (zero-reflection) serializers and strict RFC 8259 parsers for:
/// 1. Sealed JSON control &amp; REST messages on rid_rest (Spec Sections 3.5, 4.1, 5.3, 7.1, 7.2).
/// 2. Relay TEXT control frames (Spec Sections 5.3, 5.4).
/// </summary>
public static class AssistControlMessages
{
    public static byte[] SerializeIdentityDecision(bool allowed)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "identity_decision");
            w.WriteBoolean("allowed", allowed);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeSessionEnd(string reason)
    {
        var buffer = new ArrayBufferWriter<byte>(96);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "session_end");
            w.WriteString("reason", reason);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeExtensionApproved(long newMaxSessionExpUnixSeconds)
    {
        var buffer = new ArrayBufferWriter<byte>(96);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "extension_approved");
            w.WriteNumber("new_max_session_exp", newMaxSessionExpUnixSeconds);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeRekeyRequired(string reason = "key_limit")
    {
        var buffer = new ArrayBufferWriter<byte>(96);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "rekey_required");
            w.WriteString("reason", reason);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeResumeAck(uint epoch, uint remainingSessionSec)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "resume_ack");
            w.WriteNumber("epoch", epoch);
            w.WriteNumber("remaining_session_sec", remainingSessionSec);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeLivenessChallenge(uint epoch, string challengeIdHex, string nonceBase64Url)
    {
        var buffer = new ArrayBufferWriter<byte>(192);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "liveness_challenge");
            w.WriteNumber("epoch", epoch);
            w.WriteString("challenge_id", challengeIdHex);
            w.WriteString("nonce", nonceBase64Url);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeClientReady(uint epoch)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "client_ready");
            w.WriteNumber("epoch", epoch);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeResumeClientReady(uint epoch)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "resume_client_ready");
            w.WriteNumber("epoch", epoch);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeLivenessResponse(uint epoch, string challengeIdHex, string nonceBase64Url)
    {
        var buffer = new ArrayBufferWriter<byte>(160);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "liveness_response");
            w.WriteNumber("epoch", epoch);
            w.WriteString("challenge_id", challengeIdHex);
            w.WriteString("nonce", nonceBase64Url);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeLeaseUpdate(byte[] leaseEnvelopeBytes)
    {
        var buffer = new ArrayBufferWriter<byte>(64 + leaseEnvelopeBytes.Length * 2);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "lease_update");
            w.WriteString("lease", Base64UrlEncode(leaseEnvelopeBytes));
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static string SerializeHostTicketHello(string rid, string buildCred, byte[] hostTicketEnvelope)
    {
        var buffer = new ArrayBufferWriter<byte>(256 + hostTicketEnvelope.Length * 2);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("role", "host");
            w.WriteString("rid", rid);
            w.WriteString("cred", buildCred);
            w.WriteString("ticket", Base64UrlEncode(hostTicketEnvelope));
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string SerializeHostLeaseHello(
        string rid,
        string buildCred,
        byte[] leaseEnvelope,
        ReadOnlySpan<byte> deviceKeySpkiDer,
        ReadOnlySpan<byte> hostPopSig)
    {
        var buffer = new ArrayBufferWriter<byte>(384 + leaseEnvelope.Length * 2);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("role", "host");
            w.WriteString("rid", rid);
            w.WriteString("cred", buildCred);
            w.WriteString("lease", Base64UrlEncode(leaseEnvelope));
            w.WriteString("device_key_spki_der", Base64UrlEncode(deviceKeySpkiDer));
            w.WriteString("host_pop", Base64UrlEncode(hostPopSig));
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static bool TryParseSealedRestFrame(
        ReadOnlySpan<byte> plaintextUtf8,
        out SealedRestMessage? message,
        out string? error)
    {
        message = null;
        if (!StrictJsonReader.ValidateStructure(plaintextUtf8, out error))
            return false;

        var reader = new Utf8JsonReader(plaintextUtf8, StrictJsonReader.StrictOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Sealed REST frame must be a JSON object.";
            return false;
        }

        string? type = null;
        uint? epoch = null;
        string? reason = null;
        string? leaseB64 = null;
        string? challengeId = null;
        string? nonce = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in sealed REST frame.";
                return false;
            }

            var prop = reader.GetString()!;
            if (!reader.Read())
            {
                error = $"Unexpected end reading sealed frame property '{prop}'.";
                return false;
            }

            switch (prop)
            {
                case "t":
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        error = "Control message 't' must be a string.";
                        return false;
                    }
                    type = reader.GetString();
                    break;
                case "epoch":
                    if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var ep) || ep > uint.MaxValue)
                    {
                        error = "Control message 'epoch' must be a uint32.";
                        return false;
                    }
                    epoch = (uint)ep;
                    break;
                case "reason":
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        reason = reader.GetString();
                    }
                    else if (reader.TokenType != JsonTokenType.Null)
                    {
                        error = "Control message 'reason' must be a string.";
                        return false;
                    }
                    break;
                case "lease":
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        error = "Control message 'lease' must be a base64url string.";
                        return false;
                    }
                    leaseB64 = reader.GetString();
                    break;
                case "challenge_id":
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        error = "Control message 'challenge_id' must be a string.";
                        return false;
                    }
                    challengeId = reader.GetString();
                    break;
                case "nonce":
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        error = "Control message 'nonce' must be a string.";
                        return false;
                    }
                    nonce = reader.GetString();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (!string.IsNullOrEmpty(type))
        {
            message = new SealedRestMessage(
                ControlType: type,
                Epoch: epoch,
                Reason: reason,
                LeaseBase64Url: leaseB64,
                ChallengeId: challengeId,
                NonceBase64Url: nonce);
            error = null;
            return true;
        }

        error = "Sealed REST frame is not a control message.";
        return false;
    }

    public static bool TryParseRelayTextEvent(
        ReadOnlySpan<byte> utf8Json,
        out RelayTextEvent? relayEvent,
        out string? error)
    {
        relayEvent = null;
        if (!StrictJsonReader.ValidateStructure(utf8Json, out error))
            return false;

        var reader = new Utf8JsonReader(utf8Json, StrictJsonReader.StrictOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Relay text frame must be a JSON object.";
            return false;
        }

        string? ev = null;
        string? nonce = null;
        string? notice = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in relay text frame.";
                return false;
            }

            var prop = reader.GetString()!;
            if (!reader.Read())
            {
                error = $"Unexpected end reading relay event property '{prop}'.";
                return false;
            }

            switch (prop)
            {
                case "e":
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        error = "Relay event 'e' must be a string.";
                        return false;
                    }
                    ev = reader.GetString();
                    break;
                case "nonce":
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        nonce = reader.GetString();
                    }
                    else
                    {
                        error = "Relay challenge 'nonce' must be a string.";
                        return false;
                    }
                    break;
                case "notice":
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        notice = reader.GetString();
                    }
                    else
                    {
                        error = "Relay revoke 'notice' must be a string.";
                        return false;
                    }
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (string.IsNullOrEmpty(ev))
        {
            error = "Relay text frame missing 'e' event field.";
            return false;
        }

        relayEvent = new RelayTextEvent(ev, nonce, notice);
        error = null;
        return true;
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> data) =>
        AssistWireEncoding.Base64UrlEncode(data);

    public static bool TryBase64UrlDecode(string? input, out byte[] bytes) =>
        AssistWireEncoding.TryBase64UrlDecode(input, out bytes);
}

public sealed record SealedRestMessage(
    string? ControlType,
    uint? Epoch,
    string? Reason,
    string? LeaseBase64Url,
    string? ChallengeId,
    string? NonceBase64Url);

public sealed record RelayTextEvent(
    string EventType,
    string? NonceBase64Url,
    string? NoticeBase64Url);
