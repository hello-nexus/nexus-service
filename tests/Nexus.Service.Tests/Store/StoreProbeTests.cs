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
    private const string NotFound = "{\"message\":\"app not found\",\"error\":\"Not Found\",\"statusCode\":404}";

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

    [Fact]
    public async Task A_known_app_reports_its_latest_signed_record()
    {
        var probe = await Probe(_ => Json(HttpStatusCode.OK, "{\"id\":\"com.dev.thing\",\"latest\":{\"version\":\"1.2.3\",\"sha256\":\"ab\",\"size\":1,\"signature\":\"sig\"}}"));

        Assert.Equal(StoreProbeOutcome.Known, probe.Outcome);
        Assert.Equal("1.2.3", probe.Latest!.Version);
    }

    [Fact]
    public async Task A_known_app_with_no_runnable_version_is_still_known()
    {
        var probe = await Probe(_ => Json(HttpStatusCode.OK, "{\"id\":\"com.dev.thing\",\"latest\":null}"));

        Assert.Equal(StoreProbeOutcome.Known, probe.Outcome);
        Assert.Null(probe.Latest);
    }

    [Fact]
    public async Task A_different_id_in_the_body_is_not_a_known_answer()
    {
        var probe = await Probe(_ => Json(HttpStatusCode.OK, "{\"id\":\"com.other.app\"}"));

        Assert.Equal(StoreProbeOutcome.Unavailable, probe.Outcome);
    }

    [Fact]
    public async Task The_apis_own_not_found_with_a_healthy_control_is_absent()
    {
        var probe = await Probe(path => path.EndsWith("/store/revoked") ? Json(HttpStatusCode.OK, "{\"revoked\":[]}") : Json(HttpStatusCode.NotFound, NotFound));

        Assert.Equal(StoreProbeOutcome.Absent, probe.Outcome);
    }

    [Fact]
    public async Task A_not_found_with_an_unhealthy_control_is_unavailable()
    {
        var probe = await Probe(path => path.EndsWith("/store/revoked") ? Json(HttpStatusCode.BadGateway, "{}") : Json(HttpStatusCode.NotFound, NotFound));

        Assert.Equal(StoreProbeOutcome.Unavailable, probe.Outcome);
    }

    [Theory]
    [InlineData("{\"status\":\"error\",\"code\":404,\"message\":\"Application not found\"}")]
    [InlineData("<html>404 Not Found</html>")]
    [InlineData("{\"message\":\"Cannot GET /store/apps/com.dev.thing\",\"error\":\"Not Found\",\"statusCode\":404}")]
    [InlineData("")]
    public async Task A_gateway_or_routing_404_is_not_the_stores_answer(string body)
    {
        var probe = await Probe(path => path.EndsWith("/store/revoked") ? Json(HttpStatusCode.OK, "{\"revoked\":[]}") : Json(HttpStatusCode.NotFound, body));

        Assert.Equal(StoreProbeOutcome.Unavailable, probe.Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Server_and_throttle_errors_are_unavailable(HttpStatusCode code)
    {
        var probe = await Probe(_ => Json(code, "{}"));

        Assert.Equal(StoreProbeOutcome.Unavailable, probe.Outcome);
    }

    [Fact]
    public async Task A_network_failure_is_unavailable()
    {
        var probe = await new StoreCatalogProxy(new HttpClient(new Routes(_ => throw new HttpRequestException("offline")))).ProbeAsync("com.dev.thing", CancellationToken.None);

        Assert.Equal(StoreProbeOutcome.Unavailable, probe.Outcome);
    }
}
