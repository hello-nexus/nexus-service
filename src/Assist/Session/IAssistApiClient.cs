using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Session;

public sealed record AssistChallengeResponse(byte[] Challenge, long ExpiresAtUnixSeconds);

public sealed record AssistCreateOfferRequest(
    string BrandId,
    string AppId,
    string SmbiosManufacturer,
    string SmbiosModel,
    string ServiceVersion,
    string WebCommit,
    byte[] DeviceKeySpkiDer,
    string DeviceKeyFp,
    byte[] Challenge,
    byte[] OfferSignature);

public sealed record AssistCreateOfferResponse(
    string SessionId,
    string Locator4,
    string RidRest,
    string RidLive,
    string RelayUrl,
    byte[] HostTicketEnvelope,
    long ServerTimeUnixSeconds);

public sealed record AssistActivateResponse(
    string Status,
    string SessionId,
    long ServerTimeUnixSeconds);

public sealed record AssistExtendResponse(
    string Status,
    long MaxSessionExpUnixSeconds);

/// <summary>
/// PC-side client for nexus-api Remote Assist v3 endpoints (nexus-api assist-offer.controller.ts).
/// </summary>
public interface IAssistApiClient
{
    /// <summary>The brand behind a support app, or null when the app is not a support entry point or its brand is off.</summary>
    Task<AssistBrand?> GetBrandAsync(string appId, CancellationToken ct);
    Task<AssistChallengeResponse> RequestOfferChallengeAsync(string brandId, string deviceKeyFp, CancellationToken ct);
    Task<AssistCreateOfferResponse> CreateOfferAsync(AssistCreateOfferRequest request, CancellationToken ct);
    Task<AssistChallengeResponse> RequestOfferCancelChallengeAsync(string sessionId, CancellationToken ct);
    Task CancelOfferAsync(string sessionId, byte[] challenge, byte[] cancelSig, CancellationToken ct);
    Task<AssistChallengeResponse> RequestOfferBurnChallengeAsync(string sessionId, CancellationToken ct);
    Task BurnOfferAsync(string sessionId, byte[] challenge, byte[] burnSig, CancellationToken ct);
    Task<AssistChallengeResponse> RequestActivateChallengeAsync(string sessionId, CancellationToken ct);
    Task<AssistActivateResponse> ActivateSessionAsync(string sessionId, byte[] activateChallenge, byte[] activateSig, CancellationToken ct);
    Task<AssistChallengeResponse> RequestDeviceEndChallengeAsync(string sessionId, CancellationToken ct);
    Task EndSessionByDeviceAsync(string sessionId, string endReason, byte[] endChallenge, byte[] deviceEndSig, CancellationToken ct);
    Task<AssistExtendResponse> ExtendSessionAsync(string sessionId, byte[] extensionEnvelope, CancellationToken ct) =>
        throw new NotSupportedException("Session extension is not implemented by this API client.");
}

public sealed class AssistApiException : Exception
{
    public int StatusCode { get; }
    public AssistApiException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Build credential for the assist API and relay. Empty in a build we did not publish, where every /assist route answers 404.</summary>
public sealed record AssistBuildCredential(string Value)
{
    public bool IsPresent => !string.IsNullOrEmpty(Value);
}

/// <summary>
/// AOT-safe (zero-reflection) HTTPS client for nexus-api assist endpoints.
/// Enforces https:// base URL, disables HTTP redirects, and validates responses with StrictJsonReader.
/// </summary>
public sealed class HttpAssistApiClient : IAssistApiClient, IDisposable
{
    public const int MaxResponseBytes = 128 * 1024; // 128 KiB hard cap on API JSON responses.

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _baseUri;
    private readonly string _buildCredential;

    public HttpAssistApiClient(string baseUrl, HttpClient? httpClient = null, string buildCredential = "")
        : this(baseUrl, httpClient, configureDefaultHandler: null, buildCredential)
    {
    }

    internal HttpAssistApiClient(string baseUrl, Action<SocketsHttpHandler>? configureDefaultHandler)
        : this(baseUrl, httpClient: null, configureDefaultHandler, buildCredential: "")
    {
    }

    private HttpAssistApiClient(string baseUrl, HttpClient? httpClient, Action<SocketsHttpHandler>? configureDefaultHandler, string buildCredential)
    {
        _buildCredential = buildCredential;
        if (string.IsNullOrWhiteSpace(baseUrl) ||
            !Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("nexus-api baseUrl must be a valid https:// URL.", nameof(baseUrl));
        }

        _baseUri = uri;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
            };
            configureDefaultHandler?.Invoke(handler);
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            _ownsHttp = true;
        }
    }

    public async Task<AssistBrand?> GetBrandAsync(string appId, CancellationToken ct)
    {
        try
        {
            return ParseBrand(await SendJsonAsync(HttpMethod.Get, $"assist/apps/{Uri.EscapeDataString(appId)}", body: null, ct).ConfigureAwait(false));
        }
        catch (AssistApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<AssistChallengeResponse> RequestOfferChallengeAsync(string brandId, string deviceKeyFp, CancellationToken ct)
    {
        var body = WriteJson(w =>
        {
            w.WriteString("brand_id", brandId);
            w.WriteString("device_key_fp", deviceKeyFp);
        });
        var respBytes = await SendJsonAsync(HttpMethod.Post, "assist/offers/challenge", body, ct).ConfigureAwait(false);
        return ParseChallengeResponse(respBytes, "challenge");
    }

    public async Task<AssistCreateOfferResponse> CreateOfferAsync(AssistCreateOfferRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = WriteJson(w =>
        {
            w.WriteString("brand_id", request.BrandId);
            w.WriteString("app_id", request.AppId);
            w.WriteString("smbios_manufacturer", request.SmbiosManufacturer);
            w.WriteString("smbios_model", request.SmbiosModel);
            w.WriteString("service_version", request.ServiceVersion);
            w.WriteString("web_commit", request.WebCommit);
            w.WriteString("device_key_spki_der", AssistControlMessages.Base64UrlEncode(request.DeviceKeySpkiDer));
            w.WriteString("device_key_fp", request.DeviceKeyFp);
            w.WriteString("challenge", AssistControlMessages.Base64UrlEncode(request.Challenge));
            w.WriteString("offer_sig", AssistControlMessages.Base64UrlEncode(request.OfferSignature));
        });

        var respBytes = await SendJsonAsync(HttpMethod.Post, "assist/offers", body, ct).ConfigureAwait(false);
        return ParseCreateOfferResponse(respBytes);
    }

    public async Task<AssistChallengeResponse> RequestOfferCancelChallengeAsync(string sessionId, CancellationToken ct)
    {
        var respBytes = await SendJsonAsync(HttpMethod.Post, $"assist/offers/{sessionId}/cancel/challenge", null, ct).ConfigureAwait(false);
        return ParseChallengeResponse(respBytes, "challenge");
    }

    public async Task CancelOfferAsync(string sessionId, byte[] challenge, byte[] cancelSig, CancellationToken ct)
    {
        var body = WriteJson(w =>
        {
            w.WriteString("challenge", AssistControlMessages.Base64UrlEncode(challenge));
            w.WriteString("cancel_sig", AssistControlMessages.Base64UrlEncode(cancelSig));
        });
        _ = await SendJsonAsync(HttpMethod.Delete, $"assist/offers/{sessionId}", body, ct).ConfigureAwait(false);
    }

    public async Task<AssistChallengeResponse> RequestOfferBurnChallengeAsync(string sessionId, CancellationToken ct)
    {
        var respBytes = await SendJsonAsync(HttpMethod.Post, $"assist/offers/{sessionId}/burn/challenge", null, ct).ConfigureAwait(false);
        return ParseChallengeResponse(respBytes, "challenge");
    }

    public async Task BurnOfferAsync(string sessionId, byte[] challenge, byte[] burnSig, CancellationToken ct)
    {
        var body = WriteJson(w =>
        {
            w.WriteString("challenge", AssistControlMessages.Base64UrlEncode(challenge));
            w.WriteString("burn_sig", AssistControlMessages.Base64UrlEncode(burnSig));
        });
        _ = await SendJsonAsync(HttpMethod.Post, $"assist/offers/{sessionId}/burn", body, ct).ConfigureAwait(false);
    }

    public async Task<AssistChallengeResponse> RequestActivateChallengeAsync(string sessionId, CancellationToken ct)
    {
        var respBytes = await SendJsonAsync(HttpMethod.Post, $"assist/sessions/{sessionId}/activate/challenge", null, ct).ConfigureAwait(false);
        return ParseChallengeResponse(respBytes, "activate_challenge");
    }

    public async Task<AssistActivateResponse> ActivateSessionAsync(string sessionId, byte[] activateChallenge, byte[] activateSig, CancellationToken ct)
    {
        var body = WriteJson(w =>
        {
            w.WriteString("activate_challenge", AssistControlMessages.Base64UrlEncode(activateChallenge));
            w.WriteString("activate_sig", AssistControlMessages.Base64UrlEncode(activateSig));
        });
        var respBytes = await SendJsonAsync(HttpMethod.Post, $"assist/sessions/{sessionId}/activate", body, ct).ConfigureAwait(false);
        return ParseActivateResponse(respBytes);
    }

    public async Task<AssistChallengeResponse> RequestDeviceEndChallengeAsync(string sessionId, CancellationToken ct)
    {
        var respBytes = await SendJsonAsync(HttpMethod.Post, $"assist/sessions/{sessionId}/end/device/challenge", null, ct).ConfigureAwait(false);
        return ParseChallengeResponse(respBytes, "end_challenge");
    }

    public async Task EndSessionByDeviceAsync(string sessionId, string endReason, byte[] endChallenge, byte[] deviceEndSig, CancellationToken ct)
    {
        var body = WriteJson(w =>
        {
            w.WriteString("end_reason", endReason);
            w.WriteString("end_challenge", AssistControlMessages.Base64UrlEncode(endChallenge));
            w.WriteString("device_end_sig", AssistControlMessages.Base64UrlEncode(deviceEndSig));
        });
        _ = await SendJsonAsync(HttpMethod.Post, $"assist/sessions/{sessionId}/end/device", body, ct).ConfigureAwait(false);
    }

    public async Task<AssistExtendResponse> ExtendSessionAsync(string sessionId, byte[] extensionEnvelope, CancellationToken ct)
    {
        var body = WriteJson(w =>
        {
            w.WriteString("extension_envelope", AssistControlMessages.Base64UrlEncode(extensionEnvelope));
        });
        var respBytes = await SendJsonAsync(HttpMethod.Post, $"assist/sessions/{sessionId}/extend", body, ct).ConfigureAwait(false);
        return ParseExtendResponse(respBytes);
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }

    private async Task<byte[]> SendJsonAsync(HttpMethod method, string relativePath, byte[]? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, new Uri(_baseUri, relativePath));
        Nexus.Service.Common.ClientCredential.Apply(req, _buildCredential);
        if (body is not null)
        {
            req.Content = new ByteArrayContent(body);
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.Content.Headers.ContentLength is > MaxResponseBytes)
            throw new AssistApiException(502, $"nexus-api {method} /{relativePath} response exceeded maximum allowed size ({MaxResponseBytes} bytes).");

        var bytes = await ReadBoundedResponseBytesAsync(resp.Content, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new AssistApiException((int)resp.StatusCode, $"nexus-api {method} /{relativePath} failed with HTTP {(int)resp.StatusCode}.");

        return bytes;
    }

    private static async Task<byte[]> ReadBoundedResponseBytesAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new System.IO.MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            if (ms.Length + read > MaxResponseBytes)
                throw new AssistApiException(502, $"nexus-api response exceeded maximum allowed size ({MaxResponseBytes} bytes).");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static byte[] WriteJson(Action<Utf8JsonWriter> writeProps)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            writeProps(w);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    internal static AssistBrand ParseBrand(byte[] bytes)
    {
        if (!StrictJsonReader.ValidateStructure(bytes, out var err))
            throw new AssistApiException(502, $"Invalid JSON in brand response: {err}");

        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && Text(root, "brand_id") is { Length: > 0 and <= 64 } brandId
            && Text(root, "brand_name") is { } brandName && !string.IsNullOrWhiteSpace(StrictJsonReader.SanitizeDisplayText(brandName, 64))
            && root.TryGetProperty("smbios_manufacturers", out var makers) && makers.ValueKind == JsonValueKind.Array
            && root.TryGetProperty("default_duration_min", out var def) && def.ValueKind == JsonValueKind.Number && def.TryGetInt32(out var defaultMin)
            && root.TryGetProperty("max_duration_min", out var max) && max.ValueKind == JsonValueKind.Number && max.TryGetInt32(out var maxMin)
            && defaultMin >= 1 && maxMin >= defaultMin && maxMin <= AssistBrand.MaxDurationLimitMinutes
            && root.TryGetProperty("api_key", out var key) && key.ValueKind == JsonValueKind.Object
            && Text(key, "kid") is { } kid && AssistPublicKey.IsValidKid(kid)
            && AssistPublicKey.TryDecodeSpkiBase64Url(Text(key, "spki_der"), out var spki))
        {
            var manufacturers = new List<string>();
            foreach (var maker in makers.EnumerateArray())
            {
                if (maker.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(maker.GetString()))
                    manufacturers.Add(maker.GetString()!);
            }
            return new AssistBrand(brandId, brandName, manufacturers, defaultMin, maxMin, new AssistPublicKey(kid, spki));
        }
        throw new AssistApiException(502, "Brand response is missing required valid fields.");

        static string? Text(JsonElement owner, string name) =>
            owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static AssistChallengeResponse ParseChallengeResponse(byte[] bytes, string challengeFieldName)
    {
        if (!StrictJsonReader.ValidateStructure(bytes, out var err))
            throw new AssistApiException(502, $"Invalid JSON in challenge response: {err}");

        var reader = new Utf8JsonReader(bytes, StrictJsonReader.StrictOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new AssistApiException(502, "Challenge response is not a JSON object.");

        string? challengeB64 = null;
        long? expiresAt = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new AssistApiException(502, "Malformed challenge response.");
            var prop = reader.GetString()!;
            if (!reader.Read()) throw new AssistApiException(502, "Truncated challenge response.");
            if (prop == challengeFieldName && reader.TokenType == JsonTokenType.String)
                challengeB64 = reader.GetString();
            else if (prop == "expires_at" && StrictJsonReader.TryReadSafeInt64(ref reader, out var exp))
                expiresAt = exp;
            else
                reader.Skip();
        }

        if (!AssistControlMessages.TryBase64UrlDecode(challengeB64, out var challengeBytes) || challengeBytes.Length != 32 || expiresAt is null)
            throw new AssistApiException(502, $"Challenge response missing valid 32-byte '{challengeFieldName}' or 'expires_at'.");

        return new AssistChallengeResponse(challengeBytes, expiresAt.Value);
    }

    private static AssistCreateOfferResponse ParseCreateOfferResponse(byte[] bytes)
    {
        if (!StrictJsonReader.ValidateStructure(bytes, out var err))
            throw new AssistApiException(502, $"Invalid JSON in create offer response: {err}");

        var reader = new Utf8JsonReader(bytes, StrictJsonReader.StrictOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new AssistApiException(502, "Create offer response is not a JSON object.");

        string? sessionId = null, locator4 = null, ridRest = null, ridLive = null, relayUrl = null, hostTicketB64 = null;
        long? serverTime = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new AssistApiException(502, "Malformed create offer response.");
            var prop = reader.GetString()!;
            if (!reader.Read()) throw new AssistApiException(502, "Truncated create offer response.");

            switch (prop)
            {
                case "session_id" when reader.TokenType == JsonTokenType.String: sessionId = reader.GetString(); break;
                case "locator_4" when reader.TokenType == JsonTokenType.String: locator4 = reader.GetString(); break;
                case "rid_rest" when reader.TokenType == JsonTokenType.String: ridRest = reader.GetString(); break;
                case "rid_live" when reader.TokenType == JsonTokenType.String: ridLive = reader.GetString(); break;
                case "relay_url" when reader.TokenType == JsonTokenType.String: relayUrl = reader.GetString(); break;
                case "host_ticket" when reader.TokenType == JsonTokenType.String: hostTicketB64 = reader.GetString(); break;
                case "server_time" when StrictJsonReader.TryReadSafeInt64(ref reader, out var st): serverTime = st; break;
                default: reader.Skip(); break;
            }
        }

        if (!StrictJsonReader.IsCanonicalUuid(sessionId) ||
            !SupportCodeGenerator.IsValidLocator4(locator4) ||
            !AssistProtocolPayloadParser.IsValidRid(ridRest) ||
            !AssistProtocolPayloadParser.IsValidRid(ridLive) ||
            string.IsNullOrWhiteSpace(relayUrl) ||
            !AssistControlMessages.TryBase64UrlDecode(hostTicketB64, out var hostTicketBytes) ||
            hostTicketBytes.Length == 0 ||
            serverTime is null)
        {
            throw new AssistApiException(502, "Create offer response is missing required valid fields.");
        }

        return new AssistCreateOfferResponse(sessionId!, locator4!, ridRest!, ridLive!, relayUrl!, hostTicketBytes, serverTime.Value);
    }

    private static AssistActivateResponse ParseActivateResponse(byte[] bytes)
    {
        if (!StrictJsonReader.ValidateStructure(bytes, out var err))
            throw new AssistApiException(502, $"Invalid JSON in activate response: {err}");

        var reader = new Utf8JsonReader(bytes, StrictJsonReader.StrictOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new AssistApiException(502, "Activate response is not a JSON object.");

        string? status = null, sessionId = null;
        long? serverTime = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new AssistApiException(502, "Malformed activate response.");
            var prop = reader.GetString()!;
            if (!reader.Read()) throw new AssistApiException(502, "Truncated activate response.");

            switch (prop)
            {
                case "status" when reader.TokenType == JsonTokenType.String: status = reader.GetString(); break;
                case "session_id" when reader.TokenType == JsonTokenType.String: sessionId = reader.GetString(); break;
                case "server_time" when StrictJsonReader.TryReadSafeInt64(ref reader, out var st): serverTime = st; break;
                default: reader.Skip(); break;
            }
        }

        if (!string.Equals(status, "active", StringComparison.Ordinal) ||
            !StrictJsonReader.IsCanonicalUuid(sessionId) ||
            serverTime is null)
        {
            throw new AssistApiException(502, "Activate response did not confirm active session.");
        }

        return new AssistActivateResponse(status!, sessionId!, serverTime.Value);
    }

    private static AssistExtendResponse ParseExtendResponse(byte[] bytes)
    {
        if (!StrictJsonReader.ValidateStructure(bytes, out var err))
            throw new AssistApiException(502, $"Invalid JSON in extend response: {err}");

        var reader = new Utf8JsonReader(bytes, StrictJsonReader.StrictOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new AssistApiException(502, "Extend response is not a JSON object.");

        string? status = null;
        long? maxSessionExp = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new AssistApiException(502, "Malformed extend response.");
            var prop = reader.GetString()!;
            if (!reader.Read()) throw new AssistApiException(502, "Truncated extend response.");
            if (prop == "status" && reader.TokenType == JsonTokenType.String)
                status = reader.GetString();
            else if (prop == "max_session_exp" && StrictJsonReader.TryReadSafeInt64(ref reader, out var exp))
                maxSessionExp = exp;
            else
                reader.Skip();
        }

        if (string.IsNullOrEmpty(status) || maxSessionExp is null)
            throw new AssistApiException(502, "Extend response missing required fields.");

        return new AssistExtendResponse(status, maxSessionExp.Value);
    }
}
