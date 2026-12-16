using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Routes;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

/// <summary>The real /scan/seen mapping over a small test host.</summary>
public sealed class ScanSeenRouteTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-scan-seen-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private ScanFindingsStore _store = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _store = new ScanFindingsStore(Path.Combine(_dir, "scan-findings.json"));
        _store.Update(f => f.Items.Add(new ScanItem { Key = "|a.exe", Name = "a", Status = "present" }));
        var service = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), _store);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(service);
        _app = builder.Build();
        _app.MapScanEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private Task<HttpResponseMessage> Post(string body) =>
        _client.PostAsync("/scan/seen", new StringContent(body, Encoding.UTF8, "application/json"));

    private long? Seen() => _store.Read(f => f.Items.Single().SeenUtcMs);

    [Fact]
    public async Task A_valid_body_stamps_the_named_item()
    {
        var res = await Post("{\"keys\":[\"|a.exe\"]}");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(Seen() > 0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"keys\":null}")]
    [InlineData("{\"keys\":\"|a.exe\"}")]
    [InlineData("{\"keys\":[1]}")]
    [InlineData("{\"keys\":[null]}")]
    [InlineData("not json")]
    public async Task A_missing_or_malformed_body_is_a_400_and_changes_nothing(string body)
    {
        var res = await Post(body);

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Null(Seen());
    }

    [Fact]
    public async Task Too_many_keys_and_an_over_long_key_are_a_400()
    {
        var many = "{\"keys\":[" + string.Join(',', Enumerable.Repeat("\"|a.exe\"", ScanService.SeenKeysMax + 1)) + "]}";
        var longKey = "{\"keys\":[\"|a.exe\",\"" + new string('k', ScanService.SeenKeyMaxLength + 1) + "\"]}";

        Assert.Equal(HttpStatusCode.BadRequest, (await Post(many)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(longKey)).StatusCode);
        Assert.Null(Seen());
    }

    [Fact]
    public async Task The_largest_allowed_request_fits_the_body_limit_and_a_larger_one_does_not_stamp()
    {
        var biggest = "{\"keys\":[\"|a.exe\"," + string.Join(',', Enumerable.Repeat("\"" + new string('k', ScanService.SeenKeyMaxLength) + "\"", ScanService.SeenKeysMax - 1)) + "]}";
        Assert.True(biggest.Length < ScanRoutes.SeenBodyLimitBytes);
        Assert.Equal(HttpStatusCode.OK, (await Post(biggest)).StatusCode);
        Assert.True(Seen() > 0);

        _store.Update(f => f.Items.Single().SeenUtcMs = null);
        var huge = "{\"keys\":[\"|a.exe\"],\"pad\":\"" + new string('p', ScanRoutes.SeenBodyLimitBytes) + "\"}";
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(huge)).StatusCode);
        Assert.Null(Seen());
    }
}
