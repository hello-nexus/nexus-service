using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Widgets;
using Xunit;

namespace Nexus.Service.Tests.Widgets;

public sealed class AppActionConfirmationsTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Dictionary<string, JsonElement> Args(string json)
    {
        var args = new Dictionary<string, JsonElement>();
        foreach (var p in JsonDocument.Parse(json).RootElement.EnumerateObject()) args[p.Name] = p.Value.Clone();
        return args;
    }

    private readonly ManualTime _time = new();
    private readonly AppActionConfirmations _confirmations;

    public AppActionConfirmationsTests() => _confirmations = new AppActionConfirmations(_time);

    [Fact]
    public void A_token_is_good_once_for_the_call_it_was_issued_for()
    {
        var token = _confirmations.Issue("com.test.app", "system.power", Args("{\"action\":\"lock\"}"));

        Assert.NotNull(token);
        Assert.True(_confirmations.TryConsume(token, "com.test.app", "system.power", Args("{\"action\":\"lock\"}")));
        Assert.False(_confirmations.TryConsume(token, "com.test.app", "system.power", Args("{\"action\":\"lock\"}")));
    }

    [Theory]
    [InlineData("com.test.other", "system.power", "{\"action\":\"lock\"}")]
    [InlineData("com.test.app", "system.sendKeys", "{\"action\":\"lock\"}")]
    [InlineData("com.test.app", "system.power", "{\"action\":\"shutdown\"}")]
    [InlineData("com.test.app", "system.power", "{}")]
    [InlineData("com.test.app", "system.power", "{\"action\":\"lock\",\"extra\":1}")]
    public void A_token_for_a_different_app_action_or_arguments_is_refused_and_spent(string appId, string action, string args)
    {
        var token = _confirmations.Issue("com.test.app", "system.power", Args("{\"action\":\"lock\"}"));

        Assert.False(_confirmations.TryConsume(token, appId, action, Args(args)));
        // A wrong presentation burns it: the right call cannot ride on a token a guess touched.
        Assert.False(_confirmations.TryConsume(token, "com.test.app", "system.power", Args("{\"action\":\"lock\"}")));
    }

    [Fact]
    public void Key_order_nesting_order_and_the_hosts_own_app_id_do_not_change_what_a_token_matches()
    {
        var token = _confirmations.Issue("com.test.app", "system.sendKeys", Args("{\"a\":1,\"b\":{\"x\":true,\"y\":[1,2]}}"));

        Assert.True(_confirmations.TryConsume(token, "com.test.app", "system.sendKeys",
            Args("{\"__appId\":\"com.test.app\",\"b\":{\"y\":[1,2],\"x\":true},\"a\":1}")));
    }

    [Fact]
    public void An_array_in_a_different_order_is_a_different_call()
    {
        var token = _confirmations.Issue("com.test.app", "x.y", Args("{\"a\":[1,2]}"));

        Assert.False(_confirmations.TryConsume(token, "com.test.app", "x.y", Args("{\"a\":[2,1]}")));
    }

    [Fact]
    public void A_token_expires()
    {
        var token = _confirmations.Issue("com.test.app", "system.power", null);

        _time.Now += AppActionConfirmations.Lifetime;

        Assert.False(_confirmations.TryConsume(token, "com.test.app", "system.power", null));
    }

    [Fact]
    public void A_token_just_inside_its_lifetime_still_works()
    {
        var token = _confirmations.Issue("com.test.app", "system.power", null);

        _time.Now += AppActionConfirmations.Lifetime - TimeSpan.FromMilliseconds(1);

        Assert.True(_confirmations.TryConsume(token, "com.test.app", "system.power", null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("never-issued")]
    public void A_missing_or_unknown_token_is_refused(string? token)
    {
        Assert.False(_confirmations.TryConsume(token, "com.test.app", "system.power", null));
    }

    [Fact]
    public void Outstanding_tokens_are_bounded_and_expired_ones_make_room()
    {
        for (var i = 0; i < AppActionConfirmations.MaxOutstanding; i++)
        {
            Assert.NotNull(_confirmations.Issue("com.test.app", "system.power", null));
        }
        Assert.Null(_confirmations.Issue("com.test.app", "system.power", null));

        _time.Now += AppActionConfirmations.Lifetime;

        Assert.NotNull(_confirmations.Issue("com.test.app", "system.power", null));
    }

    [Fact]
    public void Tokens_are_distinct()
    {
        Assert.NotEqual(_confirmations.Issue("a", "b", null), _confirmations.Issue("a", "b", null));
    }

    [Fact]
    public async System.Threading.Tasks.Task Concurrent_issuers_never_exceed_the_cap()
    {
        var granted = 0;
        await System.Threading.Tasks.Task.WhenAll(Enumerable.Range(0, 8).Select(_ => System.Threading.Tasks.Task.Run(() =>
        {
            for (var i = 0; i < AppActionConfirmations.MaxOutstanding; i++)
            {
                if (_confirmations.Issue("com.test.app", "system.power", null) is not null) System.Threading.Interlocked.Increment(ref granted);
            }
        })));

        Assert.Equal(AppActionConfirmations.MaxOutstanding, granted);
    }
}
