using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Serialization;

namespace Nexus.Service.Wingman;

/// <summary>A tool call the model asked for. InputJson is null when the streamed input was not a JSON object.</summary>
internal sealed record AnthropicToolCall(string Id, string Name, string? InputJson);

/// <summary>One assistant turn rebuilt from a Messages API event stream.</summary>
internal sealed class AnthropicTurn
{
    /// <summary>Each content block as JSON, in order, as it must be sent back in the next request.</summary>
    public List<string> Blocks { get; } = new();
    public List<AnthropicToolCall> ToolCalls { get; } = new();
    public string Text { get; set; } = "";
    public string? StopReason { get; set; }
    public string? Model { get; set; }
    public WingmanUsage Usage { get; } = new();

    /// <summary>True once message_stop arrived; a stream that ends without it was cut off.</summary>
    public bool Completed { get; set; }

    /// <summary>The message of an error event the stream carried, if any.</summary>
    public string? Error { get; set; }

    /// <summary>The allowance from the trailing nexus.usage event, if it arrived.</summary>
    public CloudWingmanAllowance? Allowance { get; set; }
}

/// <summary>
/// Reads the server-sent events of one streamed Messages API response. Blocks
/// are rebuilt from the start event plus its deltas and kept whole, including
/// kinds this reader has no use for (thinking and its signature, server tool
/// blocks): the next request must send the turn back unchanged.
/// </summary>
internal static class AnthropicTurnReader
{
    public const string UsageEvent = "nexus.usage";

    private sealed class Block
    {
        public JsonElement Start;
        public string Type = "";
        public StringBuilder? Text;
        public StringBuilder? Thinking;
        public StringBuilder? Signature;
        public StringBuilder? InputJson;
        public List<string>? Citations;
    }

    /// <exception cref="TimeoutException">No bytes arrived for <paramref name="idleTimeout"/> before the turn completed.</exception>
    public static async Task<AnthropicTurn> ReadAsync(Stream events, TimeSpan idleTimeout, CancellationToken ct)
    {
        var turn = new AnthropicTurn();
        var blocks = new SortedDictionary<int, Block>();
        var text = new StringBuilder();
        using var reader = new StreamReader(events, Encoding.UTF8);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string? eventName = null;
        var data = new StringBuilder();

        while (true)
        {
            idle.CancelAfter(idleTimeout);
            string? line;
            try
            {
                line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (turn.Completed)
                {
                    break;
                }
                throw new TimeoutException("The stream stalled.");
            }
            if (line is null)
            {
                break;
            }
            if (line.Length > 0)
            {
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    eventName = line[6..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0)
                    {
                        data.Append('\n');
                    }
                    data.Append(line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5));
                }
                continue;
            }
            if (data.Length > 0)
            {
                var done = Dispatch(turn, blocks, text, eventName, data.ToString());
                data.Clear();
                eventName = null;
                if (done)
                {
                    break;
                }
            }
            eventName = null;
        }
        if (data.Length > 0)
        {
            Dispatch(turn, blocks, text, eventName, data.ToString());
        }

        foreach (var block in blocks.Values)
        {
            Finish(turn, block);
        }
        turn.Text = text.ToString().Trim();
        return turn;
    }

    /// <summary>Applies one event. True when nothing more is expected on the stream.</summary>
    private static bool Dispatch(AnthropicTurn turn, SortedDictionary<int, Block> blocks, StringBuilder text, string? eventName, string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return false;
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            if (eventName == UsageEvent)
            {
                try
                {
                    turn.Allowance = root.Deserialize(AppJsonContext.Default.CloudWingmanAllowance);
                }
                catch (JsonException)
                {
                }
                // The proxy sends it last; a completed turn has nothing after it.
                return turn.Completed;
            }
            switch (eventName ?? Str(root, "type"))
            {
                case "message_start":
                    if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                    {
                        turn.Model = Str(message, "model");
                        ReadUsage(turn.Usage, message);
                    }
                    break;
                case "content_block_start":
                    if (root.TryGetProperty("content_block", out var start) && start.ValueKind == JsonValueKind.Object)
                    {
                        blocks[Index(root)] = new Block { Start = start.Clone(), Type = Str(start, "type") ?? "" };
                    }
                    break;
                case "content_block_delta":
                    if (blocks.TryGetValue(Index(root), out var block) && root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        ApplyDelta(block, delta, text);
                    }
                    break;
                case "message_delta":
                    if (root.TryGetProperty("delta", out var md) && md.ValueKind == JsonValueKind.Object)
                    {
                        turn.StopReason = Str(md, "stop_reason") ?? turn.StopReason;
                    }
                    ReadUsage(turn.Usage, root);
                    break;
                case "message_stop":
                    turn.Completed = true;
                    break;
                case "error":
                    turn.Error = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                        ? Str(error, "message") ?? Str(error, "type") ?? "unknown error"
                        : "unknown error";
                    return true;
            }
            return false;
        }
    }

    private static void ApplyDelta(Block block, JsonElement delta, StringBuilder text)
    {
        switch (Str(delta, "type"))
        {
            case "text_delta":
                var piece = Str(delta, "text") ?? "";
                (block.Text ??= new StringBuilder()).Append(piece);
                text.Append(piece);
                break;
            case "input_json_delta":
                (block.InputJson ??= new StringBuilder()).Append(Str(delta, "partial_json"));
                break;
            case "thinking_delta":
                (block.Thinking ??= new StringBuilder()).Append(Str(delta, "thinking"));
                break;
            case "signature_delta":
                (block.Signature ??= new StringBuilder()).Append(Str(delta, "signature"));
                break;
            case "citations_delta":
                if (delta.TryGetProperty("citation", out var citation))
                {
                    (block.Citations ??= new List<string>()).Add(citation.GetRawText());
                }
                break;
        }
    }

    private static void Finish(AnthropicTurn turn, Block block)
    {
        string? input = null;
        var inputValid = true;
        if (block.InputJson is { Length: > 0 } streamed)
        {
            input = streamed.ToString();
            inputValid = IsJsonObject(input);
        }
        var startText = Str(block.Start, "text") ?? "";
        var fullText = block.Text is null ? startText : startText + block.Text;
        // The API refuses a text block with nothing but whitespace when the turn is sent back.
        if (block.Type == "text" && string.IsNullOrWhiteSpace(fullText))
        {
            return;
        }

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            var wroteSignature = false;
            var wroteCitations = false;
            var wroteInput = false;
            foreach (var p in block.Start.EnumerateObject())
            {
                if (p.NameEquals("text") && block.Type == "text")
                {
                    w.WriteString("text", fullText);
                }
                else if (p.NameEquals("thinking") && block.Thinking is not null)
                {
                    w.WriteString("thinking", (p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : "") + block.Thinking);
                }
                else if (p.NameEquals("signature") && block.Signature is not null)
                {
                    w.WriteString("signature", (p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : "") + block.Signature);
                    wroteSignature = true;
                }
                else if (p.NameEquals("input") && input is not null)
                {
                    WriteInput(w, input, inputValid);
                    wroteInput = true;
                }
                else if (p.NameEquals("citations") && block.Citations is not null)
                {
                    w.WriteStartArray("citations");
                    if (p.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var existing in p.Value.EnumerateArray())
                        {
                            existing.WriteTo(w);
                        }
                    }
                    foreach (var added in block.Citations)
                    {
                        w.WriteRawValue(added);
                    }
                    w.WriteEndArray();
                    wroteCitations = true;
                }
                else
                {
                    p.WriteTo(w);
                }
            }
            if (input is not null && !wroteInput)
            {
                WriteInput(w, input, inputValid);
            }
            if (block.Signature is not null && !wroteSignature)
            {
                w.WriteString("signature", block.Signature.ToString());
            }
            if (block.Citations is not null && !wroteCitations)
            {
                w.WriteStartArray("citations");
                foreach (var added in block.Citations)
                {
                    w.WriteRawValue(added);
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        turn.Blocks.Add(Encoding.UTF8.GetString(ms.ToArray()));

        if (block.Type == "tool_use")
        {
            var argsJson = input ?? (block.Start.TryGetProperty("input", out var given) && given.ValueKind == JsonValueKind.Object ? given.GetRawText() : "{}");
            turn.ToolCalls.Add(new AnthropicToolCall(Str(block.Start, "id") ?? "", Str(block.Start, "name") ?? "", inputValid ? argsJson : null));
        }
    }

    /// <summary>An input that is not a JSON object goes back as an empty one: the request must stay valid JSON.</summary>
    private static void WriteInput(Utf8JsonWriter w, string input, bool valid)
    {
        w.WritePropertyName("input");
        if (valid)
        {
            w.WriteRawValue(input);
        }
        else
        {
            w.WriteStartObject();
            w.WriteEndObject();
        }
    }

    /// <summary>Token counts arrive at message start and are restated, cumulative, on message_delta.</summary>
    private static void ReadUsage(WingmanUsage usage, JsonElement holder)
    {
        if (!holder.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        usage.InputTokens = Long(u, "input_tokens") ?? usage.InputTokens;
        usage.OutputTokens = Long(u, "output_tokens") ?? usage.OutputTokens;
        usage.CacheReadTokens = Long(u, "cache_read_input_tokens") ?? usage.CacheReadTokens;
        usage.CacheWriteTokens = Long(u, "cache_creation_input_tokens") ?? usage.CacheWriteTokens;
        if (u.TryGetProperty("cache_creation", out var tiers) && tiers.ValueKind == JsonValueKind.Object)
        {
            usage.CacheWrite1hTokens = Long(tiers, "ephemeral_1h_input_tokens") ?? usage.CacheWrite1hTokens;
        }
    }

    private static bool IsJsonObject(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int Index(JsonElement root) =>
        root.TryGetProperty("index", out var i) && i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out var n) ? n : 0;

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
}
