using System.Collections.Generic;

namespace Nexus.Service.Mcp.Assistant;

/// <summary>One model the assistant picker offers. <see cref="DownloadBytes"/> is the Ollama
/// library download size, shown before the user commits to a pull.
/// <see cref="RequiredGpuMemoryGb"/> is the loaded footprint: weights plus the KV cache at the
/// chat context window plus desktop headroom. <see cref="Tier"/> orders models by capability
/// class (the GPU size each was picked for) and decides which one is recommended.</summary>
public sealed class AssistantCatalogModel
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public long DownloadBytes { get; init; }
    public string RamHint { get; init; } = "";
    public int Tier { get; init; }
    public int RequiredGpuMemoryGb { get; init; }
}

/// <summary>
/// Fixed catalog of assistant models: the best tool-capable Gemma 4 / Qwen builds per GPU
/// class. Every entry carries Ollama's "tools" and "thinking" capabilities; thinking must
/// stay on (Gemma 4 stops calling tools without it), so the chat request never sets it.
/// </summary>
public static class AssistantModelCatalog
{
    public const string Qwen35Id = "qwen3.5:9b";
    public const string Gemma4SmallId = "gemma4:12b-it-qat";
    public const string Gemma4Id = "gemma4:26b-a4b-it-qat";

    /// <summary>Which model wins the recommendation when both smallest-tier models fit.
    /// Flip this single constant to prefer the other one.</summary>
    public const string PreferredSmallTierModel = Gemma4SmallId;

    public const string DefaultModel = PreferredSmallTierModel;

    // requiredGpuMemoryGb: measured footprint above the desktop baseline at OllamaClient.ChatContextTokens
    // for the 16 GB tier; the 32 GB entry is a provisional estimate (it spills to CPU on 16 GB).
    public static readonly IReadOnlyList<AssistantCatalogModel> Models = new[]
    {
        new AssistantCatalogModel
        {
            Id = Gemma4SmallId,
            Label = "Gemma 4 12B",
            DownloadBytes = 8_000_000_000,
            RamHint = "~9 GB GPU memory",
            Tier = 16,
            RequiredGpuMemoryGb = 9,
        },
        new AssistantCatalogModel
        {
            Id = Qwen35Id,
            Label = "Qwen3.5 9B",
            DownloadBytes = 6_600_000_000,
            RamHint = "~8 GB GPU memory",
            Tier = 16,
            RequiredGpuMemoryGb = 8,
        },
        new AssistantCatalogModel
        {
            Id = Gemma4Id,
            Label = "Gemma 4 26B (A4B)",
            DownloadBytes = 16_000_000_000,
            RamHint = "~20 GB GPU memory",
            Tier = 32,
            RequiredGpuMemoryGb = 20,
        },
    };

    public static bool IsKnownModel(string id) => Find(id) is not null;

    public static AssistantCatalogModel? Find(string id)
    {
        foreach (var m in Models)
        {
            if (string.Equals(m.Id, id, System.StringComparison.Ordinal))
            {
                return m;
            }
        }
        return null;
    }

    /// <summary>True/false when the GPU memory is known; null when it is not (install stays allowed).</summary>
    public static bool? FitsGpu(AssistantCatalogModel model, double? gpuMemoryGb) =>
        gpuMemoryGb is { } gb ? model.RequiredGpuMemoryGb <= gb : null;

    /// <summary>Id of the single recommended model: the highest tier that fits, the preferred
    /// model within the smallest tier. Null when the GPU memory is unknown or nothing fits.</summary>
    public static string? RecommendedId(double? gpuMemoryGb)
    {
        if (gpuMemoryGb is not { } gb)
        {
            return null;
        }
        AssistantCatalogModel? best = null;
        foreach (var m in Models)
        {
            if (m.RequiredGpuMemoryGb > gb)
            {
                continue;
            }
            if (best is null
                || m.Tier > best.Tier
                || (m.Tier == best.Tier && string.Equals(m.Id, PreferredSmallTierModel, System.StringComparison.Ordinal)))
            {
                best = m;
            }
        }
        return best?.Id;
    }
}
