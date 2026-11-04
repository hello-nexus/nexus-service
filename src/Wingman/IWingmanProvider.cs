using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;

namespace Nexus.Service.Wingman;

/// <summary>A backend that can run one Wingman job. Local (Ollama) today; a
/// cloud implementation only has to implement this and register in DI.</summary>
public interface IWingmanProvider
{
    string Id { get; }
    string Label { get; }
    bool IsAvailable { get; }
    /// <summary>True when the provider turns on the MCP listener and consent flags itself, so the master toggle gate does not apply.</summary>
    bool EnablesAiIntegration => false;
    string DefaultModel { get; }
    IReadOnlyList<WingmanModelDto> Models { get; }
    Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct);
}

/// <summary>Everything a provider needs. Tool calls must go through
/// <see cref="Tools"/> so consent and audit apply.</summary>
public sealed record WingmanJob(
    string Question,
    string SystemPrompt,
    IReadOnlyList<WingmanTurn> History,
    string Model,
    string Effort,
    McpToolRegistry Tools);

public sealed class WingmanJobResult
{
    public string Answer { get; set; } = "";
    public List<WingmanAction> Actions { get; set; } = new();
    public WingmanUsage? Usage { get; set; }
    public string? Error { get; set; }
}
