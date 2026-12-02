using System.Collections.Generic;
using System.Linq;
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
    string DefaultModel { get; }
    IReadOnlyList<WingmanModelDto> Models { get; }
    Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct);

    /// <summary>True for a provider that may author widgets (Wingman Cloud). Off by default: the widget tools are never advertised to a provider without it.</summary>
    bool SupportsAuthoring => false;

    /// <summary>Why a job on <paramref name="model"/> cannot run right now (a <see cref="WingmanReasons"/>
    /// code), or null when it can. A state to wait out, never an error.</summary>
    Task<string?> UnavailableReasonAsync(string model, CancellationToken ct) =>
        Task.FromResult<string?>(IsAvailable ? null : WingmanReasons.ProviderUnavailable);
}

/// <summary>Machine-readable codes for GET /wingman/status "reason" and the ask refusal.</summary>
public static class WingmanReasons
{
    public const string Disabled = "disabled";
    public const string ProviderUnavailable = "provider_unavailable";
    public const string RuntimeNotInstalled = "runtime_not_installed";
    public const string RuntimeInstalling = "runtime_installing";
    public const string RuntimeStarting = "runtime_starting";
    public const string RuntimeError = "runtime_error";
    public const string RuntimeUnreachable = "runtime_unreachable";
    public const string ModelDownloading = "model_downloading";
    public const string NoModel = "no_model";
    public const string ModelNotInstalled = "model_not_installed";

    public static string Message(string reason) => reason switch
    {
        Disabled => "AI Integration is turned off. Enable it in settings to use Wingman.",
        RuntimeNotInstalled => "The local assistant runtime is not installed yet.",
        RuntimeInstalling => "The local assistant runtime is being installed.",
        RuntimeStarting => "The local assistant runtime is starting.",
        RuntimeError => "The local assistant runtime failed to start.",
        ModelDownloading => "The model is still downloading.",
        RuntimeUnreachable => "The local assistant runtime is not answering.",
        NoModel => "No model is installed yet.",
        ModelNotInstalled => "The selected model is not installed.",
        _ => "Wingman is not available.",
    };
}

/// <summary>Everything a provider needs. Tool calls must go through
/// <see cref="Tools"/> so consent and audit apply.</summary>
/// <param name="AuthoringToken">The per-job token a provider's MCP client sends in <see cref="WingmanAuthoringGate.JobHeader"/>; null when the provider cannot author.</param>
public sealed record WingmanJob(
    string Question,
    string SystemPrompt,
    IReadOnlyList<WingmanTurn> History,
    string Model,
    string Effort,
    McpToolRegistry Tools,
    string? Snapshot = null,
    IReadOnlyList<IMcpTool>? AdvertisedTools = null,
    string? AuthoringToken = null)
{
    /// <summary>The tools to advertise to the model; every registered tool when the caller set no scope.</summary>
    public IReadOnlyList<IMcpTool> ToolsToAdvertise => AdvertisedTools ?? Tools.Tools.ToList();

    /// <summary>The user turn to send: the snapshot above the question.</summary>
    public string RequestText => WingmanPrompt.ComposeRequest(Question, Snapshot);
}

public sealed class WingmanJobResult
{
    public string Answer { get; set; } = "";
    public List<WingmanAction> Actions { get; set; } = new();
    public WingmanUsage? Usage { get; set; }
    public string? Error { get; set; }

    /// <summary>Set by a provider that ended early because the job token was cancelled.</summary>
    public bool Stopped { get; set; }
}
