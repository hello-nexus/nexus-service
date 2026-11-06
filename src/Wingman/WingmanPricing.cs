using System;
using System.Collections.Generic;

namespace Nexus.Service.Wingman;

/// <summary>USD per million tokens for the cloud models Wingman can bill, from the
/// provider price list. A model with no entry (every local model) has no cost:
/// the result is null, never a guess. Each request is priced on its own, so a
/// long-prompt tier applies per request and a job's cost is the sum.</summary>
public static class WingmanPricing
{
    private readonly record struct Price(double Input, double CacheWrite5m, double CacheWrite1h, double CacheRead, double Output);

    /// <summary>A model's price, plus the optional higher tier once a request's whole prompt (input,
    /// cache reads and cache writes) passes the threshold.</summary>
    private readonly record struct Entry(Price Base, long LongPromptTokens = 0, Price LongPrompt = default);

    private static readonly Dictionary<string, Entry> Table = new(StringComparer.Ordinal)
    {
        ["claude-haiku-5-5"] = new(new(0.10, 0.125, 0.20, 0.01, 0.50), 100_000, new(0.50, 0.625, 1.00, 0.05, 2.50)),
        ["claude-sonnet-5-5"] = new(new(2, 2.50, 4, 0.10, 10)),
        ["claude-opus-5-5"] = new(new(4, 5, 8, 0.20, 20)),
        ["claude-sonnet-5"] = new(new(2, 2.50, 4, 0.20, 10)),
        ["claude-opus-5"] = new(new(5, 6.25, 10, 0.50, 25)),
        ["claude-haiku-4-5"] = new(new(1, 1.25, 2, 0.10, 5)),
        ["claude-fable-5-1"] = new(new(10, 12.50, 20, 0.25, 50)),
    };

    /// <summary>Cost of one request, or null when the model has no price.</summary>
    public static double? RequestCostUsd(string model, WingmanUsage request)
    {
        if (!Table.TryGetValue(model, out var entry))
        {
            return null;
        }
        var prompt = request.InputTokens + request.CacheReadTokens + request.CacheWriteTokens;
        var p = entry.LongPromptTokens > 0 && prompt > entry.LongPromptTokens ? entry.LongPrompt : entry.Base;
        var write1h = Math.Clamp(request.CacheWrite1hTokens, 0, request.CacheWriteTokens);
        var write5m = request.CacheWriteTokens - write1h;
        return (request.InputTokens * p.Input
            + write5m * p.CacheWrite5m
            + write1h * p.CacheWrite1h
            + request.CacheReadTokens * p.CacheRead
            + request.OutputTokens * p.Output) / 1_000_000d;
    }

    /// <summary>Sum of the per-request costs, or null when the model has no price.</summary>
    public static double? CostUsd(string model, IEnumerable<WingmanUsage> requests)
    {
        double total = 0;
        foreach (var r in requests)
        {
            if (RequestCostUsd(model, r) is not { } c)
            {
                return null;
            }
            total += c;
        }
        return total;
    }

    /// <summary>The job's cost: per-request when the provider reported each request, else the
    /// totals as one request.</summary>
    public static double? CostUsd(string model, WingmanUsage total) =>
        CostUsd(model, total.Requests is { Count: > 0 } r ? r : new[] { total });
}
