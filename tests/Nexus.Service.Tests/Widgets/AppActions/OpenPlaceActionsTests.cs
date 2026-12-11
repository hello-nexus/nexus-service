using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

public sealed class OpenPlaceActionsTests
{
    private readonly AppActionRegistry _registry = new();
    private readonly string _appId = "com.test.opener." + Guid.NewGuid().ToString("N")[..8];

    public OpenPlaceActionsTests() => OpenPlaceActions.RegisterAll(_registry);

    private Task<JsonElement?> Open(string args) =>
        Call(_registry, new ServiceCollection().BuildServiceProvider(), "nexus.open", $"{{\"__appId\":\"{_appId}\",{args}}}");

    [Fact]
    public async Task A_known_place_answers_with_only_the_whitelisted_params()
    {
        var r = (await Open("\"place\":\"Monitoring\",\"with\":{\"metric\":\"cpu\",\"range\":\"7d\",\"app\":\"Unity\",\"evil\":\"x\"}"))!.Value;

        Assert.True(r.GetProperty("ok").GetBoolean());
        Assert.Equal("monitoring", r.GetProperty("place").GetString());
        var with = r.GetProperty("with");
        Assert.Equal("7d", with.GetProperty("range").GetString());
        Assert.Equal("Unity", with.GetProperty("app").GetString());
        Assert.False(with.TryGetProperty("evil", out _));
    }

    [Fact]
    public async Task An_unknown_place_is_refused()
    {
        var r = (await Open("\"place\":\"http://evil\""))!.Value;

        Assert.False(r.GetProperty("ok").GetBoolean());
        Assert.False(r.TryGetProperty("place", out _));
    }

    [Fact]
    public async Task A_place_with_bad_params_still_opens_without_them()
    {
        var r = (await Open("\"place\":\"cooling\",\"with\":{\"fan\":5,\"x\":1}"))!.Value;

        Assert.True(r.GetProperty("ok").GetBoolean());
        Assert.Equal("5", r.GetProperty("with").GetProperty("fan").GetString());
        var none = (await Open("\"place\":\"profiles\",\"with\":{\"x\":1}"))!.Value;
        Assert.False(none.TryGetProperty("with", out _));
    }

    [Fact]
    public async Task Calls_beyond_the_per_minute_budget_are_refused()
    {
        for (var i = 0; i < 6; i++)
        {
            Assert.True((await Open("\"place\":\"profiles\""))!.Value.GetProperty("ok").GetBoolean());
        }

        Assert.False((await Open("\"place\":\"profiles\""))!.Value.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task A_refused_place_does_not_use_up_the_budget()
    {
        for (var i = 0; i < 10; i++)
        {
            Assert.False((await Open("\"place\":\"nowhere\""))!.Value.GetProperty("ok").GetBoolean());
        }

        Assert.True((await Open("\"place\":\"profiles\""))!.Value.GetProperty("ok").GetBoolean());
    }
}
