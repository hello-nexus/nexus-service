namespace Nexus.Service.Platform;

public static class ServiceLaunchIntent
{
    public const int DefaultServicePort = 9400;
    public const string DefaultBindUrl = "http://0.0.0.0:9400";

    public static string ResolveServiceUrl(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return DefaultBindUrl;
        }

        var candidate = args[0];
        if (string.IsNullOrWhiteSpace(candidate) ||
            candidate.StartsWith("nexus://", StringComparison.OrdinalIgnoreCase))
        {
            return DefaultBindUrl;
        }

        return candidate;
    }

    public static int ResolveServicePort(string serviceUrl)
    {
        return Uri.TryCreate(serviceUrl, UriKind.Absolute, out var uri) && uri.Port > 0
            ? uri.Port
            : DefaultServicePort;
    }

    /// <summary>Windows only: a .NET 11 Unix named mutex lives under XDG_RUNTIME_DIR, which the Linux root daemon points at the user's /run/user/&lt;uid&gt; and the runtime then refuses.</summary>
    public static bool TakesSingleInstanceMutex(bool isWindows, bool testHost) => isWindows && !testHost;

    public static string LocalDashboardUrl(int servicePort)
    {
        var port = servicePort > 0 ? servicePort : DefaultServicePort;
        return $"http://localhost:{port}/";
    }

    /// <summary>
    /// Asks the Nexus already serving this port to open or focus its own dashboard window. A second
    /// launch uses it so the user gets the running instance's native window, not a browser window
    /// with a standard title bar. False when nothing answered, so the caller can fall back.
    /// </summary>
    public static bool TryOpenWindowViaRunningService(int servicePort, HttpMessageHandler? handler = null)
    {
        try
        {
            using var http = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(3),
            };
            var port = servicePort > 0 ? servicePort : DefaultServicePort;
            var baseUrl = $"http://127.0.0.1:{port}";

            // The loopback pairing endpoint hands this machine its desktop token, which open-app needs.
            var pair = http.GetStringAsync($"{baseUrl}/pair").GetAwaiter().GetResult();
            var token = ReadToken(pair);
            if (token is null)
            {
                return false;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/service/open-app")
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = http.SendAsync(request).GetAwaiter().GetResult();
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadToken(string pairJson)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(pairJson);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(prop.Name, "token", StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == System.Text.Json.JsonValueKind.String
                && prop.Value.GetString() is { Length: > 0 } token)
            {
                return token;
            }
        }

        return null;
    }
}
