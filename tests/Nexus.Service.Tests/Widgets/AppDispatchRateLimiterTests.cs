using System.Collections.Generic;
using System.Text.Json;
using Nexus.Service.Widgets;
using Xunit;

namespace Nexus.Service.Tests.Widgets;

public class AppDispatchRateLimiterTests
{
    private static Dictionary<string, JsonElement> Args(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<string, JsonElement>();
        foreach (var p in doc.RootElement.EnumerateObject()) result[p.Name] = p.Value.Clone();
        return result;
    }

    [Fact]
    public void A_drag_that_exhausts_its_own_budget_cannot_starve_the_commit()
    {
        var limiter = new AppDispatchRateLimiter();
        var live = Args("{\"id\":\"p\",\"value\":5,\"live\":true}");
        var commit = Args("{\"id\":\"p\",\"value\":5}");

        var refused = 0;
        for (var i = 0; i < 200; i++)
        {
            if (!limiter.TryAcquire(AppDispatchRateLimiter.BucketFor("com.example.w", true, live))) refused++;
        }

        Assert.True(refused > 0);
        Assert.True(limiter.TryAcquire(AppDispatchRateLimiter.BucketFor("com.example.w", true, commit)));
    }

    [Theory]
    [InlineData("{\"live\":false}")]
    [InlineData("{\"live\":\"true\"}")]
    [InlineData("{}")]
    public void Only_a_true_live_flag_selects_the_drag_bucket(string json)
    {
        Assert.Equal("com.example.w", AppDispatchRateLimiter.BucketFor("com.example.w", true, Args(json)));
        Assert.Equal("com.example.w", AppDispatchRateLimiter.BucketFor("com.example.w", true, null));
    }

    [Fact]
    public void A_live_flag_on_an_action_without_drag_steps_stays_in_the_main_bucket()
    {
        Assert.Equal("com.example.w", AppDispatchRateLimiter.BucketFor("com.example.w", false, Args("{\"live\":true}")));
    }

    [Fact]
    public void Only_the_brightness_action_is_marked_as_taking_drag_steps()
    {
        var registry = new AppActionRegistry();
        Nexus.Service.Widgets.AppActions.DisplayActions.RegisterAll(registry);
        Nexus.Service.Widgets.AppActions.LightingActions.RegisterAll(registry);

        Assert.True(registry.SupportsLive("displays.setBrightness"));
        Assert.False(registry.SupportsLive("lighting.setBrightness"));
        Assert.False(registry.SupportsLive("displays.list"));
    }
}
