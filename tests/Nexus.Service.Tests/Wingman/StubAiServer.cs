using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace Nexus.Service.Tests.Wingman;

/// <summary>
/// A loopback stand-in for nexus-api's AI route on a raw TCP listener, so the
/// Wingman Cloud provider is exercised through its real HTTP and event-stream
/// path. Each request takes the next scripted reply.
/// </summary>
internal sealed class StubAiServer : IDisposable
{
    public sealed record Request(string Line, string Headers, string Body);

    /// <param name="HoldOpen">Keep the connection open after the body, as a server that stopped sending would.</param>
    /// <param name="Silent">Accept the request and send nothing back, not even headers.</param>
    public sealed record Reply(int Status, string ContentType, string Body, bool HoldOpen = false, bool Silent = false);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly object _lock = new();
    private readonly List<Request> _requests = new();
    private readonly Queue<Reply> _replies = new();
    private readonly TaskCompletionSource _firstRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public StubAiServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public string BaseUrl { get; }

    /// <summary>Used once the script runs out.</summary>
    public Reply Fallback { get; set; } = new(500, "application/json", "{\"code\":\"unscripted\",\"message\":\"no reply scripted\"}");

    /// <summary>Completes once a request has been read, before its reply is written.</summary>
    public Task FirstRequest => _firstRequest.Task;

    public IReadOnlyList<Request> Requests
    {
        get { lock (_lock) { return _requests.ToArray(); } }
    }

    public StubAiServer Enqueue(Reply reply)
    {
        lock (_lock) { _replies.Enqueue(reply); }
        return this;
    }

    public StubAiServer EnqueueStream(params string[] events) => Enqueue(new Reply(200, "text/event-stream", string.Concat(events)));

    public StubAiServer EnqueueError(int status, string json) => Enqueue(new Reply(status, "application/json", json));

    public static string Event(string name, string json) => $"event: {name}\ndata: {json}\n\n";

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var request = await ReadRequestAsync(stream).ConfigureAwait(false);
                Reply reply;
                lock (_lock)
                {
                    _requests.Add(request);
                    reply = _replies.Count > 0 ? _replies.Dequeue() : Fallback;
                }
                _firstRequest.TrySetResult();
                if (reply.Silent)
                {
                    await Task.Delay(Timeout.Infinite, _cts.Token).ConfigureAwait(false);
                }
                var body = Encoding.UTF8.GetBytes(reply.Body);
                var length = reply.ContentType == "text/event-stream" ? "" : $"Content-Length: {body.Length}\r\n";
                var head = $"HTTP/1.1 {reply.Status} X\r\nContent-Type: {reply.ContentType}\r\n{length}Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(head)).ConfigureAwait(false);
                // In two writes, so an event split across reads is part of every streamed test.
                var half = body.Length / 2;
                await stream.WriteAsync(body.AsMemory(0, half)).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                await stream.WriteAsync(body.AsMemory(half)).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                if (reply.HoldOpen)
                {
                    await Task.Delay(Timeout.Infinite, _cts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private static async Task<Request> ReadRequestAsync(NetworkStream stream)
    {
        var buffer = new byte[16384];
        using var received = new MemoryStream();
        var headerEnd = -1;
        var contentLength = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            received.Write(buffer, 0, read);
            var bytes = received.GetBuffer().AsSpan(0, (int)received.Length);
            if (headerEnd < 0)
            {
                headerEnd = bytes.IndexOf("\r\n\r\n"u8);
                if (headerEnd >= 0)
                {
                    foreach (var line in Encoding.ASCII.GetString(bytes[..headerEnd]).Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            contentLength = int.Parse(line["Content-Length:".Length..].Trim());
                        }
                    }
                }
            }
            if (headerEnd >= 0 && received.Length >= headerEnd + 4 + contentLength)
            {
                break;
            }
        }
        var all = received.ToArray();
        var headers = headerEnd < 0 ? "" : Encoding.ASCII.GetString(all, 0, headerEnd);
        var body = headerEnd < 0 ? "" : Encoding.UTF8.GetString(all, headerEnd + 4, Math.Min(contentLength, all.Length - headerEnd - 4));
        var firstLineEnd = headers.IndexOf("\r\n", StringComparison.Ordinal);
        return new Request(firstLineEnd < 0 ? headers : headers[..firstLineEnd], headers, body);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            _acceptLoop.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
        _cts.Dispose();
    }
}

internal sealed class PlainHttpClientFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new();
}
