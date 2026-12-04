using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Store;
using Xunit;

namespace Nexus.Service.Tests.Store;

/// <summary>Absent needs the API's own "app not found" and a healthy control read; every other answer is Unavailable.</summary>
public class StoreProbeTests
{
    private sealed class Routes : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> _route;
        public Routes(Func<string, HttpResponseMessage> route) => _route = route;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(_route(request.RequestUri!.AbsolutePath));
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static Task<StoreProbe> Probe(Func<string, HttpResponseMessage> route) =>
        new StoreCatalogProxy(new HttpClient(new Routes(route))).ProbeAsync("com.dev.thing", CancellationToken.None);

    private const string Id = "com.dev.thing";
    private static string Exists(bool exists, string id = Id) => $"{{\"appId\":\"{id}\",\"exists\":{(exists ? "true" : "false")}}}";
    private static bool IsExists(string path) => path.EndsWith("/exists");
    private static bool IsControl(string path) => path.EndsWith("/store/revoked");

    [Fact]
    public async Task An_app_the_store_confirms_is_known_and_carries_its_latest_signed_record()
    {
        var probe = await Probe(path => IsExists(path)
            ? Json(HttpStatusCode.OK, Exists(true))
            : Json(HttpStatusCode.OK, "{\"id\":\"com.dev.thing\",\"latest\":{\"version\":\"1.2.3\",\"sha256\":\"ab\",\"size\":1,\"signature\":\"sig\"}}"));

        Assert.Equal(StoreProbeOutcome.Known, probe.Outcome);
        Assert.Equal("1.2.3", probe.Latest!.Version);
    }

    [Fact]
    public async Task A_known_app_is_known_even_when_its_detail_cannot_be_read()
    {
        var probe = await Probe(path => IsExists(path) ? Json(HttpStatusCode.OK, Exists(true)) : Json(HttpStatusCode.InternalServerError, "{}"));

        Assert.Equal(StoreProbeOutcome.Known, probe.Outcome);
        Assert.Null(probe.Latest);
    }

    [Fact]
    public async Task An_explicit_exists_false_with_a_healthy_control_is_absent()
    {
        var probe = await Probe(path => IsExists(path) ? Json(HttpStatusCode.OK, Exists(false)) : Json(HttpStatusCode.OK, "{\"revoked\":[]}"));

        Assert.Equal(StoreProbeOutcome.Absent, probe.Outcome);
    }

    [Fact]
    public async Task Exists_false_with_an_unhealthy_control_is_unavailable()
    {
        var probe = await Probe(path => IsExists(path) ? Json(HttpStatusCode.OK, Exists(false)) : Json(HttpStatusCode.BadGateway, "{}"));

        Assert.Equal(StoreProbeOutcome.Unavailable, probe.Outcome);
    }

    [Theory]
    [InlineData("{\"message\":\"app not found\",\"error\":\"Not Found\",\"statusCode\":404}")]
    [InlineData("{\"message\":\"Cannot GET /store/apps/com.dev.thing/exists\",\"error\":\"Not Found\",\"statusCode\":404}")]
    [InlineData("{\"appId\":\"com.other.app\",\"exists\":false}")]
    [InlineData("{\"appId\":\"com.dev.thing\"}")]
    [InlineData("{\"appId\":\"com.dev.thing\",\"exists\":\"no\"}")]
    [InlineData("<html>200 OK</html>")]
    [InlineData("")]
    public async Task Anything_but_the_exact_exists_answer_is_unavailable(string body)
    {
        var probe = await Probe(path => IsControl(path) ? Json(HttpStatusCode.OK, "{\"revoked\":[]}") : Json(HttpStatusCode.OK, body));

        Assert.Equal(StoreProbeOutcome.Unavailable, probe.Outcome);
    }

    [Fact]
    public async Task An_api_without_the_exists_route_never_yields_absent()
    {
        var probe = await Probe(path => IsControl(path)
            ? Json(HttpStatusCode.OK, "{\"revoked\":[]}")
            : Json(HttpStatusCode.NotFound, "{\"message\":\"app not found\",\"error\":\"Not Found\",\"statusCode\":404}"));

        Assert.Equal(StoreProbeOutcome.Unavailable, probe.Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Server_throttle_and_routing_errors_are_unavailable(HttpStatusCode code)
    {
        var probe = await Probe(_ => Json(code, "{}"));

        Assert.Equal(StoreProbeOutcome.Unavailable, probe.Outcome);
    }

    [Fact]
    public async Task A_network_failure_is_unavailable()
    {
        var probe = await new StoreCatalogProxy(new HttpClient(new Routes(_ => throw new HttpRequestException("offline")))).ProbeAsync(Id, CancellationToken.None);

        Assert.Equal(StoreProbeOutcome.Unavailable, probe.Outcome);
    }
}
