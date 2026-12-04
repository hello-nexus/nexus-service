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
            if (!limiter.TryAcquire(AppDispatchRateLimiter.BucketFor("com.example.w", live))) refused++;
        }

        Assert.True(refused > 0);
        Assert.True(limiter.TryAcquire(AppDispatchRateLimiter.BucketFor("com.example.w", commit)));
    }

    [Theory]
    [InlineData("{\"live\":false}")]
    [InlineData("{\"live\":\"true\"}")]
    [InlineData("{}")]
    public void Only_a_true_live_flag_selects_the_drag_bucket(string json)
    {
        Assert.Equal("com.example.w", AppDispatchRateLimiter.BucketFor("com.example.w", Args(json)));
        Assert.Equal("com.example.w", AppDispatchRateLimiter.BucketFor("com.example.w", null));
    }
}
