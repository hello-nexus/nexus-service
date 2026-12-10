using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Common;

namespace Nexus.Service.Cloud;

/// <summary>What nexus-api's AI route answered: an open event stream when it accepted the request, else its error body.</summary>
public sealed class CloudAiResponse : IDisposable
{
    private readonly IDisposable[] _owned;

    public CloudAiResponse(Stream events, params IDisposable[] owned)
    {
        Events = events;
        _owned = owned;
    }

    public CloudAiResponse(string errorBody)
    {
        ErrorBody = errorBody;
        _owned = Array.Empty<IDisposable>();
    }

    public Stream? Events { get; }
    public string ErrorBody { get; } = "";

    public void Dispose()
    {
        Events?.Dispose();
        foreach (var d in _owned)
        {
            d.Dispose();
        }
    }
}

/// <summary>Seam over nexus-api's metered model route, so the Wingman Cloud loop is testable without a server.</summary>
public interface ICloudAiClient
{
    /// <summary>
    /// Posts one Messages-shaped request. Success covers every response the cloud sent, with its real
    /// status: a stream on 2xx, the error body otherwise. Only a network failure sets Offline.
    /// </summary>
    Task<CloudApiResult<CloudAiResponse>> PostMessagesAsync(string accessToken, string rawJsonBody, CancellationToken ct);
}

public sealed class CloudAiClient : ICloudAiClient
{
    public const string MessagesPath = "/ai/v1/messages";

    // Bounds the wait for response headers only: the event stream is read after SendAsync returns.
    private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(60);

    private readonly IHttpClientFactory _http;
    private readonly string _baseUrl;

    public CloudAiClient(IHttpClientFactory http)
        : this(http, CloudApiEndpoint.BaseUrl)
    {
    }

    internal CloudAiClient(IHttpClientFactory http, string baseUrl)
    {
        _http = http;
        _baseUrl = baseUrl;
    }

    public async Task<CloudApiResult<CloudAiResponse>> PostMessagesAsync(string accessToken, string rawJsonBody, CancellationToken ct)
    {
        HttpClient? client = null;
        HttpResponseMessage? res = null;
        try
        {
            client = _http.CreateClient();
            client.Timeout = HeadersTimeout;
            ClientCredential.Apply(client);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + MessagesPath)
            {
                Content = new StringContent(rawJsonBody, Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            res = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (res.IsSuccessStatusCode)
            {
                var events = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var status = (int)res.StatusCode;
                var open = new CloudAiResponse(events, res, client);
                // Ownership moved to the response: the finally below must not close the stream under its reader.
                res = null;
                client = null;
                return CloudApiResult<CloudAiResponse>.Ok(open, status);
            }
            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return CloudApiResult<CloudAiResponse>.Ok(new CloudAiResponse(body), (int)res.StatusCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return CloudApiResult<CloudAiResponse>.NetworkError(ex.Message);
        }
        finally
        {
            res?.Dispose();
            client?.Dispose();
        }
    }
}
