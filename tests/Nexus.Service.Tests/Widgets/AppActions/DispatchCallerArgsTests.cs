using System.Collections.Generic;
using System.Text.Json;
using Nexus.Service.Routes;
using Xunit;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>The arg the dispatch gate adds after the app's own, so an app cannot claim another app's id.</summary>
public sealed class DispatchCallerArgsTests
{
    private static Dictionary<string, JsonElement> Body(string json)
    {
        var args = new Dictionary<string, JsonElement>();
        foreach (var p in JsonDocument.Parse(json).RootElement.EnumerateObject())
        {
            args[p.Name] = p.Value.Clone();
        }
        return args;
    }

    [Fact]
    public void An_app_cannot_claim_to_be_another_app()
    {
        var args = AppRoutes.EnrichArgs(Body("{\"__appId\":\"other.app\",\"page\":2}"), "local.app");

        Assert.Equal("local.app", args["__appId"].GetString());
        Assert.Equal(2, args["page"].GetInt32());
    }
}
