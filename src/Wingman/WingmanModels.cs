using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexus.Service.Wingman;

/// <summary>One question and everything Wingman did about it. Persisted in the
/// stream file and sent verbatim to the web client.</summary>
public sealed class WingmanExchange
{
    public string Id { get; set; } = "";
    public System.DateTimeOffset Ts { get; set; }
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Effort { get; set; } = "";
    public List<WingmanAction> Actions { get; set; } = new();
    public List<WingmanOption> Options { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public WingmanUsage? Usage { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Error { get; set; }

    /// <summary>The user cancelled the ask. Actions that already ran stay listed; there is no answer or error.</summary>
    public bool Stopped { get; set; }

    /// <summary>The answer was cut off at the model's output limit.</summary>
    public bool Truncated { get; set; }

    public long DurationMs { get; set; }
}

/// <summary>A tappable choice offered with an answer. Exactly one of Prompt (sent as the next
/// question when tapped) or Open (a <see cref="WingmanPrompt.OpenDestinations"/> id the web maps to a route).</summary>
public sealed class WingmanOption
{
    public string Label { get; set; } = "";
    public string? Prompt { get; set; }
    public string? Open { get; set; }

    /// <summary>Sanitized parameters for Open (see <see cref="WingmanOpenTargets"/>); null when none apply.</summary>
    public Dictionary<string, string>? With { get; set; }
}

/// <summary>The job currently running, so a remounted UI can show it without holding a request open.</summary>
public sealed class WingmanPending
{
    /// <summary>The ask's id; a cancel must name it.</summary>
    public string Id { get; set; } = "";
    public string Question { get; set; } = "";
    public System.DateTimeOffset StartedAt { get; set; }

    /// <summary>The widget or lighting effect session the ask belongs to; null for the main stream.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? SessionId { get; set; }
}

/// <summary>One tool call Wingman made while handling an exchange.</summary>
public sealed class WingmanAction
{
    private static readonly JsonElement EmptyArgs = JsonDocument.Parse("{}").RootElement.Clone();

    public string Tool { get; set; } = "";
    public JsonElement Args { get; set; } = EmptyArgs;
    public bool Ok { get; set; }
    public string Summary { get; set; } = "";
    public System.DateTimeOffset Ts { get; set; }
}

public sealed class WingmanUsage
{
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheReadTokens { get; set; }

    /// <summary>All cache-write tokens (the short and long cache-write tiers together), as stored before the split.</summary>
    public long CacheWriteTokens { get; set; }

    /// <summary>The part of CacheWriteTokens written to the long tier; the rest is the short tier.</summary>
    public long CacheWrite1hTokens { get; set; }

    /// <summary>Computed from the price list; 0 when the model has no price.</summary>
    public double CostUsd { get; set; }

    /// <summary>The cost the provider itself reported, kept for comparison only.</summary>
    public double? ProviderCostUsd { get; set; }

    /// <summary>Per-request usage behind the totals, so a tiered price applies per request. Not persisted.</summary>
    [JsonIgnore]
    public List<WingmanUsage>? Requests { get; set; }
}

public sealed class WingmanModelDto
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class WingmanProviderDto
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Available { get; set; }
    public bool SupportsAuthoring { get; set; }
    public List<WingmanModelDto> Models { get; set; } = new();

    /// <summary>The provider's metered allowance as last reported; absent for a provider without one or before the first read.</summary>
    public Nexus.Service.Models.Cloud.CloudWingmanAllowance? Allowance { get; set; }
}

public sealed class WingmanStatusResponse
{
    public bool Enabled { get; set; }
    public bool Available { get; set; }
    /// <summary>Why Available is false (see WingmanReasons); null when available.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Reason { get; set; }
    public bool Busy { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public WingmanPending? Pending { get; set; }
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Effort { get; set; } = "";
    public List<WingmanProviderDto> Providers { get; set; } = new();
}

/// <summary>The ask refusal for a state to wait out: the ApiResponse envelope plus the machine-readable reason.</summary>
public sealed class WingmanUnavailableResponse : Nexus.Service.Models.ApiResponse
{
    public string Reason { get; set; } = "";

    /// <summary>For a used-up allowance: when it resets. Absent for every other reason, or when the cloud did not say.</summary>
    public string? ResetsAt { get; set; }
}

public sealed class WingmanConfigRequest
{
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public string? Effort { get; set; }
}

public sealed class WingmanAskRequest
{
    public string Text { get; set; } = "";

    /// <summary>Optional client-chosen id for this ask, so the client can cancel it before the first status read.</summary>
    public string? AskId { get; set; }

    /// <summary>A widget or lighting effect session key (a widget id, effect-&lt;id&gt;, or draft token). Null asks in the main stream.</summary>
    public string? SessionId { get; set; }
}

public sealed class WingmanCancelRequest
{
    public string AskId { get; set; } = "";
}

public sealed class WingmanActionRunRequest
{
    public string ExchangeId { get; set; } = "";
    public int Index { get; set; }
}

public sealed class WingmanActionRunResponse
{
    public bool Ok { get; set; }
    public string Summary { get; set; } = "";
}

public sealed class WingmanAskResponse
{
    public WingmanExchange Exchange { get; set; } = new();

    /// <summary>The session the exchange landed in: for a draft that saved a widget or effect, that item's session key; null if the owner was deleted mid-turn or for the main stream.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? SessionId { get; set; }
}

public sealed class WingmanStreamResponse
{
    public List<WingmanExchange> Exchanges { get; set; } = new();
    public bool HasMore { get; set; }

    /// <summary>For a session read: the key the session lives under now. A draft that saved a widget or effect
    /// answers with that item's session key. Null for the main stream.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? SessionId { get; set; }
}
