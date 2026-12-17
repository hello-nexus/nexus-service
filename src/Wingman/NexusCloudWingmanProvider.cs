using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cloud;
using Nexus.Service.Mcp;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Serialization;

namespace Nexus.Service.Wingman;

/// <summary>
/// Wingman Pro: the model runs behind nexus-api's metered route, on the
/// signed-in account's subscription. The tool loop runs here, so every tool
/// call goes through the <see cref="McpToolRegistry"/> and consent and audit
/// apply as they do for the local provider. The cloud picks the model and its
/// effort per feature; the selected effort is not sent.
/// </summary>
public sealed class NexusCloudWingmanProvider : IWingmanProvider
{
    public const string ProviderId = "nexus-cloud";
    public const string ModelId = "auto";

    /// <summary>The plan feature that grants Wingman Pro, as listed in the account's billing summary.</summary>
    public const string EntitlementFeature = "wingman_cloud";
    public const string FeatureChat = "wingman.chat";
    public const string FeatureWidget = "wingman.widget";
    public const string FeatureEffect = "wingman.effect";
    public const int MaxRounds = 30;

    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DefaultStreamIdleTimeout = TimeSpan.FromMinutes(3);

    // How long a server-side "disabled" answer is trusted before an ask may try again.
    private static readonly TimeSpan DisabledHold = TimeSpan.FromSeconds(60);

    // The longest wait the cloud may ask for that is still waited out inside a job; a longer one ends it.
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(5);

    // Kept under the size nexus-api accepts for one request, with room for its own framing.
    private const int DefaultMaxBodyBytes = 7_500_000;

    internal const string ImagePlaceholder = "[image removed to keep the request within the size limit]";

    private readonly ICloudAiClient _ai;
    private readonly CloudAccountService _accounts;
    private readonly CloudBillingService _billing;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _streamIdleTimeout;
    private readonly int _maxBodyBytes;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private long _disabledUntilTicks;

    public NexusCloudWingmanProvider(ICloudAiClient ai, CloudAccountService accounts, CloudBillingService billing)
        : this(ai, accounts, billing, TimeProvider.System, DefaultStreamIdleTimeout)
    {
    }

    internal NexusCloudWingmanProvider(
        ICloudAiClient ai, CloudAccountService accounts, CloudBillingService billing, TimeProvider clock, TimeSpan streamIdleTimeout,
        int maxBodyBytes = DefaultMaxBodyBytes, Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        _ai = ai;
        _accounts = accounts;
        _billing = billing;
        _clock = clock;
        _streamIdleTimeout = streamIdleTimeout;
        _maxBodyBytes = maxBodyBytes;
        _wait = wait ?? Task.Delay;
    }

    public string Id => ProviderId;
    public string Label => "Wingman Pro";
    public bool SupportsAuthoring => true;
    public string DefaultModel => ModelId;
    public IReadOnlyList<WingmanModelDto> Models { get; } = new[] { new WingmanModelDto { Id = ModelId, Label = "Automatic" } };

    /// <summary>From what is already known, without a request: an account that was never read counts as available.</summary>
    public bool IsAvailable =>
        !string.IsNullOrEmpty(_accounts.ActiveAccountId)
        && !Disabled
        && (_billing.LastSnapshot is not { } known || ReasonFor(known) is null);

    public CloudWingmanAllowance? Allowance => _billing.LastSnapshot?.Me?.WingmanCloud;

    private bool Disabled => _clock.GetUtcNow().UtcTicks < Interlocked.Read(ref _disabledUntilTicks);

    public async Task<string?> UnavailableReasonAsync(string model, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_accounts.ActiveAccountId))
        {
            return WingmanReasons.SignedOut;
        }
        if (Disabled)
        {
            return WingmanReasons.AiDisabled;
        }
        return ReasonFor(await _billing.GetSnapshotAsync(ct).ConfigureAwait(false));
    }

    internal static string? ReasonFor(CloudBillingSnapshot snapshot) => snapshot.State switch
    {
        CloudBillingState.SignedOut => WingmanReasons.SignedOut,
        CloudBillingState.Offline => WingmanReasons.Offline,
        CloudBillingState.Unavailable => WingmanReasons.AiDisabled,
        // Billing switched off for this caller refuses every ask, whatever features the summary still lists.
        _ when snapshot.Me is not { Enabled: true } me || !me.Features.Contains(EntitlementFeature) => WingmanReasons.NotEntitled,
        _ when snapshot.Me?.WingmanCloud is { Exhausted: true } => WingmanReasons.AllowanceExhausted,
        _ => null,
    };

    /// <summary>One message of the conversation: its content blocks as JSON.</summary>
    internal sealed record Message(string Role, IReadOnlyList<string> Blocks);

    public async Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct)
    {
        var result = new WingmanJobResult();
        var accountId = _accounts.ActiveAccountId;
        if (string.IsNullOrEmpty(accountId))
        {
            result.UnavailableReason = WingmanReasons.SignedOut;
            return result;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(JobTimeout);
        // A tool that is mid-change must finish: a user cancel is honored between calls, only the job timeout cuts one.
        using var toolCts = new CancellationTokenSource(JobTimeout);

        var advertised = job.ToolsToAdvertise;
        var feature = job.SessionKind switch
        {
            WingmanSessionKind.Widget => FeatureWidget,
            WingmanSessionKind.Effect => FeatureEffect,
            _ => FeatureChat,
        };
        var messages = new List<Message>();
        foreach (var turn in job.History)
        {
            messages.Add(new Message("user", new[] { TextBlock(turn.Question) }));
            messages.Add(new Message("assistant", new[] { TextBlock(turn.Answer) }));
        }
        messages.Add(new Message("user", new[] { TextBlock(job.RequestText) }));

        var usage = new WingmanUsage { Requests = new List<WingmanUsage>() };
        result.Usage = usage;

        try
        {
            for (var round = 0; round < MaxRounds; round++)
            {
                var body = FitBody(feature, job.SystemPrompt, advertised, messages, _maxBodyBytes);
                var sent = await SendAsync(accountId, body, cts.Token).ConfigureAwait(false);
                AnthropicTurn reply;
                // Closed before any tool runs: a tool can take minutes and the stream is spent by then.
                using (var response = sent.Value)
                {
                    if (response?.Events is null || !sent.Success || sent.StatusCode is < 200 or >= 300)
                    {
                        Refuse(result, sent);
                        return result;
                    }
                    reply = await AnthropicTurnReader.ReadAsync(response.Events, _streamIdleTimeout, cts.Token).ConfigureAwait(false);
                }
                Add(usage, reply.Usage);
                result.Model = reply.Model ?? result.Model;
                if (reply.Allowance is { } allowance)
                {
                    _billing.ReportWingmanAllowance(accountId, allowance);
                }
                if (reply.Error is not null)
                {
                    result.Error = $"Wingman Pro failed: {reply.Error}";
                    return result;
                }
                if (!reply.Completed)
                {
                    result.Error = "The connection to Wingman Pro was lost.";
                    return result;
                }

                switch (reply.StopReason)
                {
                    case "tool_use" when reply.ToolCalls.Count > 0:
                        messages.Add(new Message("assistant", reply.Blocks));
                        var results = new List<string>(reply.ToolCalls.Count);
                        foreach (var call in reply.ToolCalls)
                        {
                            ct.ThrowIfCancellationRequested();
                            var (block, action) = await RunToolAsync(job.Tools, advertised, call, toolCts.Token).ConfigureAwait(false);
                            result.Actions.Add(action);
                            results.Add(block);
                        }
                        messages.Add(new Message("user", results));
                        continue;
                    case "pause_turn" when reply.Blocks.Count > 0:
                        // The cloud paused its own tool work mid-turn: sending the turn back resumes it.
                        messages.Add(new Message("assistant", reply.Blocks));
                        continue;
                    case "refusal":
                        result.Error = "Wingman Pro declined this request.";
                        return result;
                    case "max_tokens" when reply.Text.Length == 0:
                        result.Error = "The answer was cut off before it was complete. Try a narrower question.";
                        return result;
                    case "max_tokens":
                        result.Answer = reply.Text;
                        result.Truncated = true;
                        return result;
                    default:
                        result.Answer = reply.Text;
                        return result;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result.Error = "Wingman Pro timed out.";
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Stopped = true;
            return result;
        }
        catch (Exception ex)
        {
            result.Error = $"The Wingman Pro request failed: {ex.Message}";
            return result;
        }

        result.Answer = $"Reached the {MaxRounds}-round tool-call limit without a final answer. Try a narrower question.";
        return result;
    }

    /// <summary>
    /// Ends the job on a request the cloud did not accept. A state to wait out or fix elsewhere
    /// (sign in, subscribe, allowance reset) becomes the ask's unavailable reason when nothing ran
    /// yet, and the job's error once tools did.
    /// </summary>
    private void Refuse(WingmanJobResult result, CloudApiResult<CloudAiResponse> sent)
    {
        var (reason, error) = Classify(sent);
        if (reason == WingmanReasons.AllowanceExhausted)
        {
            result.ResetsAt = ErrorBody(sent)?.ResetsAt;
        }
        if (reason is WingmanReasons.NotEntitled or WingmanReasons.AllowanceExhausted)
        {
            _billing.Invalidate();
        }
        else if (reason == WingmanReasons.AiDisabled)
        {
            Interlocked.Exchange(ref _disabledUntilTicks, _clock.GetUtcNow().Add(DisabledHold).UtcTicks);
        }
        if (reason is not null && result.Actions.Count == 0)
        {
            result.UnavailableReason = reason;
        }
        else
        {
            result.Error = error ?? WingmanReasons.Message(reason!);
        }
    }

    /// <summary>Maps the AI route's answer to a <see cref="WingmanReasons"/> code, or to an error message for a failure worth retrying as is.</summary>
    internal static (string? Reason, string? Error) Classify(CloudApiResult<CloudAiResponse> sent)
    {
        if (sent.Offline)
        {
            return (WingmanReasons.Offline, null);
        }
        if (!sent.Success && sent.ErrorCode == CloudAiClient.TimedOutCode)
        {
            return (null, "Wingman Pro took too long to answer. Try again.");
        }
        if (!sent.Success || sent.StatusCode == 401)
        {
            return (WingmanReasons.SignedOut, null);
        }
        var body = ErrorBody(sent);
        var status = sent.StatusCode;
        switch (body?.Code)
        {
            case "not_entitled":
                return (WingmanReasons.NotEntitled, null);
            case "allowance_exhausted":
                return (WingmanReasons.AllowanceExhausted, null);
            case "ai_disabled":
                return (WingmanReasons.AiDisabled, null);
            case "rate_limited":
                return (null, RateLimited(body.RetryAfterSec));
            case "upstream_error":
                return (null, "Wingman Pro could not reach its model. Try again.");
        }
        return status switch
        {
            402 => (WingmanReasons.AllowanceExhausted, null),
            // Refused for something a subscription does not change, such as the build itself.
            403 => (WingmanReasons.AiDisabled, null),
            429 => (null, RateLimited(body?.RetryAfterSec)),
            >= 500 => (null, "Wingman Pro could not reach its model. Try again."),
            _ => (null, string.IsNullOrEmpty(body?.Message)
                ? $"Wingman Pro refused the request ({status})."
                : $"Wingman Pro refused the request ({status}): {body.Message}"),
        };
    }

    private static string RateLimited(double? retryAfterSec) => retryAfterSec is > 0
        ? $"Wingman Pro is busy. Try again in {Math.Ceiling(retryAfterSec.Value):0} seconds."
        : "Wingman Pro is busy. Try again shortly.";

    private static CloudAiErrorBody? ErrorBody(CloudApiResult<CloudAiResponse> sent)
    {
        try
        {
            return JsonSerializer.Deserialize(sent.Value?.ErrorBody ?? "", AppJsonContext.Default.CloudAiErrorBody);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Sends one round. A rate or concurrency refusal that names a short wait is waited out and the
    /// round sent once more; the tools that already ran are not thrown away over a limit that clears
    /// in seconds. Anything longer, or a second refusal, is returned as it is.
    /// </summary>
    private async Task<CloudApiResult<CloudAiResponse>> SendAsync(string accountId, string body, CancellationToken ct)
    {
        var sent = await _accounts.WithAuthAsync(accountId, token => _ai.PostMessagesAsync(token, body, ct), ct).ConfigureAwait(false);
        if (RetryWait(sent) is not { } wait)
        {
            return sent;
        }
        sent.Value?.Dispose();
        // The length is the cloud's own retry hint from the refusal body.
        await _wait(wait, ct).ConfigureAwait(false);
        return await _accounts.WithAuthAsync(accountId, token => _ai.PostMessagesAsync(token, body, ct), ct).ConfigureAwait(false);
    }

    /// <summary>The wait a rate-limited answer asks for, when it is short enough to sit out; null otherwise.</summary>
    internal static TimeSpan? RetryWait(CloudApiResult<CloudAiResponse> sent)
    {
        if (!sent.Success || sent.StatusCode != 429 || ErrorBody(sent) is not { } body)
        {
            return null;
        }
        // Both limits may be in play: the longer hint is the one that clears both.
        var seconds = Math.Max(body.RetryAfterSec ?? 0, body.ConcurrencyRetryAfterSec ?? 0);
        return seconds > 0 && seconds <= MaxRetryWait.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }

    private static void Add(WingmanUsage total, WingmanUsage request)
    {
        total.InputTokens += request.InputTokens;
        total.OutputTokens += request.OutputTokens;
        total.CacheReadTokens += request.CacheReadTokens;
        total.CacheWriteTokens += request.CacheWriteTokens;
        total.CacheWrite1hTokens += request.CacheWrite1hTokens;
        total.Requests!.Add(request);
    }

    private static async Task<(string Block, WingmanAction Action)> RunToolAsync(
        McpToolRegistry registry, IReadOnlyList<IMcpTool> advertised, AnthropicToolCall call, CancellationToken ct)
    {
        var action = new WingmanAction { Tool = call.Name, Ts = DateTimeOffset.UtcNow };
        string text;
        var ok = false;
        IReadOnlyList<McpImage>? images = null;
        if (call.InputJson is null)
        {
            text = $"The arguments for '{call.Name}' were not a JSON object. Send the call again with valid arguments.";
        }
        else if (!registry.TryGetTool(call.Name, out var tool) || !advertised.Contains(tool))
        {
            text = $"Unknown tool '{call.Name}'.";
        }
        else
        {
            using var args = JsonDocument.Parse(call.InputJson);
            action.Args = args.RootElement.Clone();
            try
            {
                var outcome = await registry.CallAsync(tool, action.Args, ct, wingman: true).ConfigureAwait(false);
                text = WingmanToolResult.Compact(tool, outcome);
                ok = !outcome.IsError;
                images = outcome.Images;
            }
            catch (McpToolExecutionException ex)
            {
                text = ex.Message;
            }
        }
        action.Ok = ok;
        action.Summary = OllamaWingmanProvider.Summarize(text);
        return (ToolResultBlock(call.Id, text, !ok, images), action);
    }

    // ── request body ────────────────────────────────────────────────────

    /// <summary>
    /// The request for one round, kept under <paramref name="maxBytes"/>. Rendered images returned by
    /// tools are what makes a job outgrow the limit, so the oldest are swapped for a text note, one
    /// tool result at a time, until the body fits. That rewrites turns already sent, which ends the
    /// validity of every thinking block signed over them: those are dropped from the history in the
    /// same step. <paramref name="messages"/> is changed in place, so later rounds send the same history.
    /// </summary>
    internal static string FitBody(string feature, string systemPrompt, IReadOnlyList<IMcpTool> tools, List<Message> messages, int maxBytes)
    {
        var body = RenderBody(feature, systemPrompt, tools, messages);
        var thinkingDropped = false;
        while (Encoding.UTF8.GetByteCount(body) > maxBytes && DropOldestImages(messages))
        {
            if (!thinkingDropped)
            {
                DropThinking(messages);
                thinkingDropped = true;
            }
            body = RenderBody(feature, systemPrompt, tools, messages);
        }
        return body;
    }

    /// <summary>Swaps the images of the oldest tool result that still carries any for a text note. False when none is left.</summary>
    private static bool DropOldestImages(List<Message> messages)
    {
        for (var m = 0; m < messages.Count; m++)
        {
            if (messages[m].Role != "user")
            {
                continue;
            }
            for (var b = 0; b < messages[m].Blocks.Count; b++)
            {
                if (WithoutImages(messages[m].Blocks[b]) is not { } stripped)
                {
                    continue;
                }
                var blocks = messages[m].Blocks.ToArray();
                blocks[b] = stripped;
                messages[m] = new Message("user", blocks);
                return true;
            }
        }
        return false;
    }

    /// <summary>The tool result with each image swapped for the placeholder, or null when the block holds no image.</summary>
    private static string? WithoutImages(string blockJson)
    {
        if (!blockJson.Contains("\"image\"", StringComparison.Ordinal))
        {
            return null;
        }
        using var doc = JsonDocument.Parse(blockJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array
            || !content.EnumerateArray().Any(IsImage))
        {
            return null;
        }
        return Render(w =>
        {
            w.WriteStartObject();
            foreach (var p in root.EnumerateObject())
            {
                if (!p.NameEquals("content"))
                {
                    p.WriteTo(w);
                    continue;
                }
                w.WriteStartArray("content");
                foreach (var item in content.EnumerateArray())
                {
                    if (IsImage(item))
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "text");
                        w.WriteString("text", ImagePlaceholder);
                        w.WriteEndObject();
                    }
                    else
                    {
                        item.WriteTo(w);
                    }
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        });
    }

    private static bool IsImage(JsonElement item) => TypeOf(item) == "image";

    private static string? TypeOf(JsonElement block) =>
        block.ValueKind == JsonValueKind.Object && block.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

    /// <summary>Removes every thinking block from the assistant turns. A turn that would be left empty keeps its blocks.</summary>
    private static void DropThinking(List<Message> messages)
    {
        for (var m = 0; m < messages.Count; m++)
        {
            if (messages[m].Role != "assistant")
            {
                continue;
            }
            var kept = messages[m].Blocks.Where(b =>
            {
                using var doc = JsonDocument.Parse(b);
                return TypeOf(doc.RootElement) is not ("thinking" or "redacted_thinking");
            }).ToArray();
            if (kept.Length > 0 && kept.Length < messages[m].Blocks.Count)
            {
                messages[m] = new Message("assistant", kept);
            }
        }
    }

    /// <summary>
    /// The request for one round. Tools and system never change within a job and every round only
    /// appends messages, so the cache marker on the system block covers the fixed prefix and the
    /// one on the newest user block lets the next round read everything before it from cache.
    /// </summary>
    internal static string RenderBody(string feature, string systemPrompt, IReadOnlyList<IMcpTool> tools, IReadOnlyList<Message> messages)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("feature", feature);
            w.WriteStartArray("system");
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", systemPrompt);
            WriteCacheControl(w);
            w.WriteEndObject();
            w.WriteEndArray();
            if (tools.Count > 0)
            {
                w.WriteStartArray("tools");
                foreach (var tool in tools)
                {
                    w.WriteStartObject();
                    w.WriteString("name", tool.Name);
                    w.WriteString("description", WingmanToolScope.DescriptionFor(tool));
                    w.WritePropertyName("input_schema");
                    w.WriteRawValue(WingmanToolScope.SchemaFor(tool));
                    // Large inputs (widget source) arrive as they are written, not after the API has buffered them.
                    w.WriteBoolean("eager_input_streaming", true);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteStartArray("messages");
            for (var i = 0; i < messages.Count; i++)
            {
                var (role, blocks) = messages[i];
                var markLast = i == messages.Count - 1 && role == "user";
                w.WriteStartObject();
                w.WriteString("role", role);
                w.WriteStartArray("content");
                for (var b = 0; b < blocks.Count; b++)
                {
                    if (markLast && b == blocks.Count - 1)
                    {
                        WriteWithCacheControl(w, blocks[b]);
                    }
                    else
                    {
                        w.WriteRawValue(blocks[b]);
                    }
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteCacheControl(Utf8JsonWriter w)
    {
        w.WriteStartObject("cache_control");
        w.WriteString("type", "ephemeral");
        w.WriteEndObject();
    }

    private static void WriteWithCacheControl(Utf8JsonWriter w, string blockJson)
    {
        using var doc = JsonDocument.Parse(blockJson);
        w.WriteStartObject();
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            p.WriteTo(w);
        }
        WriteCacheControl(w);
        w.WriteEndObject();
    }

    private static string TextBlock(string text) => Render(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "text");
        w.WriteString("text", text);
        w.WriteEndObject();
    });

    private static string ToolResultBlock(string toolUseId, string text, bool isError, IReadOnlyList<McpImage>? images) => Render(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "tool_result");
        w.WriteString("tool_use_id", toolUseId);
        w.WriteStartArray("content");
        w.WriteStartObject();
        w.WriteString("type", "text");
        // The API refuses an empty text block.
        w.WriteString("text", string.IsNullOrWhiteSpace(text) ? "(empty result)" : text);
        w.WriteEndObject();
        foreach (var image in images ?? Array.Empty<McpImage>())
        {
            w.WriteStartObject();
            w.WriteString("type", "image");
            w.WriteStartObject("source");
            w.WriteString("type", "base64");
            w.WriteString("media_type", image.MimeType);
            w.WriteBase64String("data", image.Data);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (isError)
        {
            w.WriteBoolean("is_error", true);
        }
        w.WriteEndObject();
    });

    private static string Render(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            write(w);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
