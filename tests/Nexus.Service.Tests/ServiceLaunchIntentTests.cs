using Nexus.Service.Platform;

namespace Nexus.Service.Tests;

public class ServiceLaunchIntentTests
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void TakesSingleInstanceMutex_OnlyOnWindowsOutsideTheTestHost(bool isWindows, bool testHost, bool expected)
    {
        Assert.Equal(expected, ServiceLaunchIntent.TakesSingleInstanceMutex(isWindows, testHost));
    }

    [Fact]
    public void ResolveServiceUrl_DefaultsWhenNoArgs()
    {
        Assert.Equal(ServiceLaunchIntent.DefaultBindUrl, ServiceLaunchIntent.ResolveServiceUrl(Array.Empty<string>()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nexus://start")]
    [InlineData("NEXUS://open")]
    public void ResolveServiceUrl_DefaultsForProtocolOrBlankArgs(string arg)
    {
        Assert.Equal(ServiceLaunchIntent.DefaultBindUrl, ServiceLaunchIntent.ResolveServiceUrl(new[] { arg }));
    }

    [Fact]
    public void ResolveServiceUrl_KeepsExplicitBindUrl()
    {
        Assert.Equal("http://127.0.0.1:9500", ServiceLaunchIntent.ResolveServiceUrl(new[] { "http://127.0.0.1:9500" }));
    }

    [Theory]
    [InlineData("http://0.0.0.0:9400", 9400)]
    [InlineData("http://127.0.0.1:9500", 9500)]
    [InlineData("https://localhost:9443", 9443)]
    public void ResolveServicePort_ReadsExplicitPort(string url, int expectedPort)
    {
        Assert.Equal(expectedPort, ServiceLaunchIntent.ResolveServicePort(url));
    }

    [Fact]
    public void ResolveServicePort_FallsBackForInvalidUrl()
    {
        Assert.Equal(ServiceLaunchIntent.DefaultServicePort, ServiceLaunchIntent.ResolveServicePort("not a url"));
    }

    [Theory]
    [InlineData(9500, "http://localhost:9500/")]
    [InlineData(0, "http://localhost:9400/")]
    [InlineData(-1, "http://localhost:9400/")]
    public void LocalDashboardUrl_UsesLocalhostAndFallbackPort(int port, string expectedUrl)
    {
        Assert.Equal(expectedUrl, ServiceLaunchIntent.LocalDashboardUrl(port));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Auth)> Calls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body) =>
        new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) };

    [Fact]
    public void TryOpenWindowViaRunningService_PairsThenPostsOpenAppWithTheToken()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath == "/pair" ? Json("{\"token\":\"abc\"}") : Json("{}"));

        Assert.True(ServiceLaunchIntent.TryOpenWindowViaRunningService(9500, handler));

        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal((HttpMethod.Get, "http://127.0.0.1:9500/pair", null), handler.Calls[0]);
        Assert.Equal((HttpMethod.Post, "http://127.0.0.1:9500/service/open-app", "Bearer abc"), handler.Calls[1]);
    }

    [Fact]
    public void TryOpenWindowViaRunningService_FalseWhenOpenAppIsRefused()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath == "/pair"
            ? Json("{\"token\":\"abc\"}")
            : new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));

        Assert.False(ServiceLaunchIntent.TryOpenWindowViaRunningService(9500, handler));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"token\":\"\"}")]
    [InlineData("not json")]
    public void TryOpenWindowViaRunningService_FalseWithoutAUsableToken(string pairBody)
    {
        var handler = new StubHandler(_ => Json(pairBody));

        Assert.False(ServiceLaunchIntent.TryOpenWindowViaRunningService(9500, handler));
        Assert.Single(handler.Calls);
    }

    [Fact]
    public void TryOpenWindowViaRunningService_FalseWhenNothingAnswers()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("refused"));

        Assert.False(ServiceLaunchIntent.TryOpenWindowViaRunningService(9500, handler));
    }
}
