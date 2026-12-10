using System.Text;
using System.Text.Json;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

public sealed class AnthropicTurnReaderTests
{
    private static Task<AnthropicTurn> Read(string sse) =>
        AnthropicTurnReader.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(sse)), TimeSpan.FromSeconds(30), CancellationToken.None);

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private const string TextTurn =
        "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"model\":\"claude-opus-5-5\",\"usage\":{\"input_tokens\":7,\"output_tokens\":1}}}\n\n" +
        "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
        "event: ping\ndata: {\"type\":\"ping\"}\n\n" +
        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Hel\"}}\n\n" +
        "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"lo\"}}\n\n" +
        "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
        "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":12}}\n\n" +
        "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";

    [Fact]
    public async Task Text_deltas_join_into_one_block_and_usage_takes_the_final_counts()
    {
        var turn = await Read(TextTurn);

        Assert.True(turn.Completed);
        Assert.Equal("end_turn", turn.StopReason);
        Assert.Equal("claude-opus-5-5", turn.Model);
        Assert.Equal("Hello", turn.Text);
        Assert.Equal("{\"type\":\"text\",\"text\":\"Hello\"}", Assert.Single(turn.Blocks));
        Assert.Equal(7, turn.Usage.InputTokens);
        Assert.Equal(12, turn.Usage.OutputTokens);
        Assert.Null(turn.Error);
        Assert.Null(turn.Allowance);
    }

    [Fact]
    public async Task Carriage_returns_comments_and_data_without_an_event_name_read_the_same()
    {
        var bare = string.Join("\n\n", TextTurn.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(e => e[(e.IndexOf('\n') + 1)..])) + "\n\n";
        var crlf = (": keep-alive\n\n" + bare).Replace("\n", "\r\n");

        var turn = await Read(crlf);

        Assert.True(turn.Completed);
        Assert.Equal("Hello", turn.Text);
        Assert.Equal(12, turn.Usage.OutputTokens);
    }

    [Fact]
    public async Task The_usage_event_is_read_after_the_turn_and_a_malformed_line_is_skipped()
    {
        var turn = await Read(
            TextTurn +
            "event: content_block_delta\ndata: {not json\n\n" +
            "event: nexus.usage\ndata: {\"usedPercent\":42,\"resetsAt\":\"2027-01-10T00:00:00Z\",\"exhausted\":false}\n\n");

        Assert.Equal(42, turn.Allowance!.UsedPercent);
        Assert.Equal("2027-01-10T00:00:00Z", turn.Allowance.ResetsAt);
        Assert.False(turn.Allowance.Exhausted);
        Assert.Equal("Hello", turn.Text);
    }

    [Fact]
    public async Task Cache_token_counts_are_read_including_the_long_tier()
    {
        var turn = await Read(
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5,\"cache_read_input_tokens\":800," +
            "\"cache_creation_input_tokens\":300,\"cache_creation\":{\"ephemeral_5m_input_tokens\":200,\"ephemeral_1h_input_tokens\":100},\"output_tokens\":1}}}\n\n" +
            "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":9}}\n\n" +
            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

        Assert.Equal(5, turn.Usage.InputTokens);
        Assert.Equal(800, turn.Usage.CacheReadTokens);
        Assert.Equal(300, turn.Usage.CacheWriteTokens);
        Assert.Equal(100, turn.Usage.CacheWrite1hTokens);
        Assert.Equal(9, turn.Usage.OutputTokens);
    }

    [Fact]
    public async Task Blocks_come_back_in_index_order_with_thinking_signature_tool_input_and_unknown_fields_intact()
    {
        var turn = await Read(
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"set_brightness\",\"input\":{},\"caller\":{\"type\":\"direct\"}}}\n\n" +
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"Dim \"}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"it.\"}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"c2ln\"}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"percent\\\"\"}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\": 20}\"}}\n\n" +
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":2,\"content_block\":{\"type\":\"redacted_thinking\",\"data\":\"b3BhcXVl\"}}\n\n" +
            "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":30}}\n\n" +
            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

        Assert.Equal(3, turn.Blocks.Count);
        var thinking = Parse(turn.Blocks[0]);
        Assert.Equal("Dim it.", thinking.GetProperty("thinking").GetString());
        Assert.Equal("c2ln", thinking.GetProperty("signature").GetString());
        var tool = Parse(turn.Blocks[1]);
        Assert.Equal(20, tool.GetProperty("input").GetProperty("percent").GetInt32());
        Assert.Equal("direct", tool.GetProperty("caller").GetProperty("type").GetString());
        Assert.Equal("{\"type\":\"redacted_thinking\",\"data\":\"b3BhcXVl\"}", turn.Blocks[2]);
        var call = Assert.Single(turn.ToolCalls);
        Assert.Equal(("toolu_1", "set_brightness", "{\"percent\": 20}"), (call.Id, call.Name, call.InputJson));
        Assert.Equal("", turn.Text);
    }

    [Theory]
    [InlineData("{\"percent\":")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    public async Task A_tool_input_that_is_not_a_json_object_is_flagged_and_sent_back_empty(string streamed)
    {
        var turn = await Read(
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"t\",\"input\":{}}}\n\n" +
            $"event: content_block_delta\ndata: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"input_json_delta\",\"partial_json\":{JsonSerializer.Serialize(streamed)}}}}}\n\n" +
            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

        Assert.Null(Assert.Single(turn.ToolCalls).InputJson);
        Assert.Equal("{}", Parse(turn.Blocks[0]).GetProperty("input").GetRawText());
    }

    [Fact]
    public async Task A_whitespace_only_text_block_is_dropped_from_the_turn()
    {
        var turn = await Read(
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"\\n\\n\"}}\n\n" +
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"t\",\"input\":{}}}\n\n" +
            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

        Assert.Equal("tool_use", Parse(Assert.Single(turn.Blocks)).GetProperty("type").GetString());
        Assert.Equal("{}", Assert.Single(turn.ToolCalls).InputJson);
    }

    [Fact]
    public async Task Citations_streamed_for_a_text_block_are_kept_on_it()
    {
        var turn = await Read(
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\",\"citations\":[]}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"citations_delta\",\"citation\":{\"type\":\"char_location\",\"cited_text\":\"x\"}}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Quoted.\"}}\n\n" +
            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

        var block = Parse(Assert.Single(turn.Blocks));
        Assert.Equal("Quoted.", block.GetProperty("text").GetString());
        Assert.Equal("x", Assert.Single(block.GetProperty("citations").EnumerateArray()).GetProperty("cited_text").GetString());
    }

    [Fact]
    public async Task An_error_event_ends_the_read_with_its_message()
    {
        var turn = await Read(
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
            "event: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n" +
            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

        Assert.Equal("Overloaded", turn.Error);
        Assert.False(turn.Completed);
    }

    [Fact]
    public async Task A_stream_that_ends_early_is_not_completed()
    {
        var turn = await Read(TextTurn[..TextTurn.IndexOf("event: message_delta", StringComparison.Ordinal)]);

        Assert.False(turn.Completed);
        Assert.Equal("Hello", turn.Text);
        Assert.Null(turn.StopReason);
    }

    [Fact]
    public async Task A_final_event_without_a_trailing_blank_line_still_counts()
    {
        var turn = await Read(TextTurn.TrimEnd('\n'));

        Assert.True(turn.Completed);
    }
}
