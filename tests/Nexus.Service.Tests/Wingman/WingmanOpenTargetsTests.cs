using System;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

public sealed class WingmanOpenTargetsTests
{
    private static System.Collections.Generic.Dictionary<string, string>? Clean(string place, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return WingmanOpenTargets.Sanitize(place, doc.RootElement);
    }

    [Fact]
    public void Monitoring_keeps_metric_range_and_app_and_normalizes_them()
    {
        var p = Clean("monitoring", "{\"metric\":\"RAM\",\"range\":\"2W\",\"app\":\" Unity \"}")!;

        Assert.Equal("memory", p["metric"]);
        Assert.Equal("14d", p["range"]);
        Assert.Equal("Unity", p["app"]);
    }

    [Fact]
    public void A_relative_range_wins_over_an_absolute_one()
    {
        var p = Clean("monitoring", "{\"range\":\"24h\",\"from\":\"2026-12-01T00:00:00Z\",\"to\":\"2026-12-02T00:00:00Z\"}")!;

        Assert.Equal(new[] { "range" }, p.Keys.ToArray());
    }

    [Fact]
    public void An_absolute_range_is_normalized_to_utc_and_dropped_when_reversed_or_lacking_a_start()
    {
        var ok = Clean("monitoring", "{\"from\":\"2026-12-01T10:00:00+02:00\",\"to\":\"2026-12-02T00:00:00Z\"}")!;
        Assert.Equal("2026-12-01T08:00:00Z", ok["from"]);
        Assert.Equal("2026-12-02T00:00:00Z", ok["to"]);

        Assert.Null(Clean("monitoring", "{\"from\":\"2026-12-03T00:00:00Z\",\"to\":\"2026-12-02T00:00:00Z\"}"));
        Assert.Null(Clean("monitoring", "{\"to\":\"2026-12-02T00:00:00Z\"}"));
    }

    [Fact]
    public void An_offset_less_time_is_local_and_a_week_count_the_page_cannot_read_is_dropped()
    {
        var local = Clean("monitoring", "{\"from\":\"2026-12-01T10:00:00\"}")!;
        var expected = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 1, 10, 0, 0))).UtcDateTime;
        Assert.Equal(expected.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), local["from"]);

        Assert.Equal("994d", Clean("monitoring", "{\"range\":\"142w\"}")!["range"]);
        Assert.Null(Clean("monitoring", "{\"range\":\"143w\"}"));
    }

    [Theory]
    [InlineData("{\"range\":\"0d\"}")]
    [InlineData("{\"range\":\"7 days\"}")]
    [InlineData("{\"metric\":\"temps\"}")]
    [InlineData("{\"app\":\"\"}")]
    [InlineData("{\"app\":\"a\\u0007b\"}")]
    [InlineData("{\"app\":{\"x\":1}}")]
    public void Bad_values_are_dropped(string json)
    {
        Assert.Null(Clean("monitoring", json));
    }

    [Fact]
    public void Values_are_capped_and_unknown_keys_and_places_without_params_yield_nothing()
    {
        Assert.Null(Clean("monitoring", "{\"app\":\"" + new string('a', WingmanOpenTargets.MaxValueChars + 1) + "\"}"));
        Assert.Null(Clean("profiles", "{\"app\":\"x\"}"));
        Assert.Null(Clean("monitoring", "{\"nope\":\"x\"}"));
    }

    [Fact]
    public void A_game_key_must_be_a_store_and_slug_and_screentime_takes_its_tabs()
    {
        Assert.Equal("steam:730", Clean("frames", "{\"game\":\"steam:730\"}")!["game"]);
        Assert.Equal("epic:ヴァルハラ", Clean("frames", "{\"game\":\"epic:ヴァルハラ\"}")!["game"]);
        foreach (var bad in new[] { "../../store/x", "steam:1?a=b#c", "steam:1/2", "x", "steam:a b", "Steam:730" })
        {
            Assert.Null(Clean("frames", "{\"game\":\"" + bad + "\"}"));
        }
        Assert.Equal("week", Clean("screentime", "{\"section\":\"Week\"}")!["section"]);
        Assert.Null(Clean("screentime", "{\"section\":\"year\"}"));
    }

    [Fact]
    public void Diagnostics_and_settings_sections_resolve_aliases()
    {
        Assert.Equal("thermals", Clean("diagnostics", "{\"section\":\"Temps\"}")!["section"]);
        Assert.Equal("privacy", Clean("settings", "{\"section\":\"privacy\"}")!["section"]);
        Assert.Null(Clean("settings", "{\"section\":\"advanced\"}"));
        Assert.Equal("week", Clean("screentime", "{\"section\":\"Week\"}")!["section"]);
        Assert.Null(Clean("screentime", "{\"section\":\"year\"}"));
    }

    [Fact]
    public void An_option_carries_sanitized_with_and_no_with_for_a_prompt_option()
    {
        var r = WingmanPrompt.ExtractOptions("x <options>[{\"label\":\"Unity CPU\",\"open\":\"monitoring\",\"with\":{\"metric\":\"cpu\",\"range\":\"7d\",\"app\":\"Unity\",\"z\":1}},{\"label\":\"P\",\"prompt\":\"go\",\"with\":{\"app\":\"x\"}}]</options>");

        Assert.Equal(new[] { "metric", "range", "app" }, r.Options[0].With!.Keys.ToArray());
        Assert.Null(r.Options[1].With);
    }

    [Fact]
    public void The_system_prompt_teaches_every_place_and_every_param()
    {
        foreach (var place in WingmanOpenTargets.Places)
        {
            Assert.Contains(place, WingmanPrompt.System);
        }
        foreach (var key in new[] { "metric=", "range=", "from=", "app=", "section=", "fan=", "game=" })
        {
            Assert.Contains(key, WingmanPrompt.System);
        }
    }

    [Fact]
    public void The_with_object_round_trips_through_the_wire_contexts()
    {
        var exchange = new WingmanExchange { Id = "e", Options = { new WingmanOption { Label = "L", Open = "monitoring", With = new() { ["range"] = "7d" } } } };

        var wire = JsonSerializer.Serialize(new WingmanAskResponse { Exchange = exchange }, Nexus.Service.Serialization.AppJsonContext.Default.WingmanAskResponse);
        Assert.Contains("\"with\":{\"range\":\"7d\"}", wire);

        var persisted = JsonSerializer.Serialize(new System.Collections.Generic.List<WingmanExchange> { exchange }, Nexus.Service.Serialization.PersistenceJsonContext.Default.ListWingmanExchange);
        var back = JsonSerializer.Deserialize(persisted, Nexus.Service.Serialization.PersistenceJsonContext.Default.ListWingmanExchange)!;
        Assert.Equal("7d", back[0].Options[0].With!["range"]);
    }
}
