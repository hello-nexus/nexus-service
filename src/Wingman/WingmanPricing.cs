using System;
using System.Collections.Generic;

namespace Nexus.Service.Wingman;

/// <summary>USD per million tokens for the cloud models Wingman can bill. A
/// model with no entry (every local model) costs zero.</summary>
public static class WingmanPricing
{
    private readonly record struct Price(double Input, double Output, double CacheRead, double CacheWrite);

    private static readonly Dictionary<string, Price> Table = new(StringComparer.Ordinal)
    {
        ["claude-haiku-5-5"] = new(0.10, 0.50, 0.01, 0.125),
        ["claude-sonnet-5-5"] = new(2, 10, 0.20, 2.5),
        ["claude-opus-5-5"] = new(4, 20, 0.20, 5),
    };

    public static double CostUsd(string model, WingmanUsage usage)
    {
        if (!Table.TryGetValue(model, out var p))
        {
            return 0;
        }
        return (usage.InputTokens * p.Input
            + usage.OutputTokens * p.Output
            + usage.CacheReadTokens * p.CacheRead
            + usage.CacheWriteTokens * p.CacheWrite) / 1_000_000d;
    }
}
