using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Routes;
using Xunit;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>The two args the dispatch gate adds after the app's own, so an app cannot claim either.</summary>
public sealed class DispatchCallerArgsTests
{
    private static HttpContext From(IPAddress? remote) => new DefaultHttpContext { Connection = { RemoteIpAddress = remote } };

    private static Dictionary<string, JsonElement> Body(string json)
    {
        var args = new Dictionary<string, JsonElement>();
        foreach (var p in JsonDocument.Parse(json).RootElement.EnumerateObject())
        {
            args[p.Name] = p.Value.Clone();
        }
        return args;
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("192.168.1.20", false)]
    public void Local_is_true_only_for_a_loopback_caller(string remote, bool local)
    {
        var args = AppRoutes.EnrichArgs(null, "local.app", From(IPAddress.Parse(remote)));

        Assert.Equal(local, args["__local"].GetBoolean());
        Assert.Equal("local.app", args["__appId"].GetString());
    }

    [Fact]
    public void A_caller_with_no_address_is_not_local()
    {
        Assert.False(AppRoutes.EnrichArgs(null, "local.app", From(null))["__local"].GetBoolean());
    }

    [Fact]
    public void An_app_cannot_claim_to_be_local_or_another_app()
    {
        var args = AppRoutes.EnrichArgs(Body("{\"__local\":true,\"__appId\":\"other.app\",\"page\":2}"), "local.app", From(IPAddress.Parse("10.0.0.5")));

        Assert.False(args["__local"].GetBoolean());
        Assert.Equal("local.app", args["__appId"].GetString());
        Assert.Equal(2, args["page"].GetInt32());
    }
}
