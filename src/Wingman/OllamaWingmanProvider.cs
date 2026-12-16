using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Assistant;
using Nexus.Service.Persistence;

namespace Nexus.Service.Wingman;

/// <summary>
/// Local provider: drives Ollama's /api/chat tool-calling protocol and runs
/// every requested tool call THROUGH the <see cref="McpToolRegistry"/> so
/// consent + audit apply exactly as they do for the MCP listener. Bounded by a
/// hard round cap and a per-job timeout so a looping model can't hang a
/// request forever. Effort has no local equivalent and is ignored.
/// </summary>
public sealed class OllamaWingmanProvider : IWingmanProvider
{
    public const string ProviderId = "ollama";

    /// <summary>Local models do not author widgets; that needs Wingman Pro.</summary>
    public bool SupportsAuthoring => false;
    public const int MaxRounds = 6;
    private const int SummaryChars = 200;
    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(3);

    private readonly OllamaRuntimeManager _runtime;
    private readonly IConfigStore _store;

    public OllamaWingmanProvider(OllamaRuntimeManager runtime, IConfigStore store)
    {
        _runtime = runtime;
        _store = store;
    }

    public string Id => ProviderId;
    public string Label => "Local (Ollama)";
    public bool IsAvailable => _runtime.State == AssistantRuntimeState.Running && _runtime.Client is not null;

    public async Task<string?> UnavailableReasonAsync(string model, CancellationToken ct)
    {
        var snap = _runtime.GetSnapshot();
        var pulling = _runtime.QueuedPullModel is not null || snap.BusyKind == OllamaRuntimeManager.BusyKindPullingModel;
        if (snap.State != AssistantRuntimeState.Running || _runtime.Client is null)
        {
            return snap.State switch
            {
                AssistantRuntimeState.Downloading => WingmanReasons.RuntimeInstalling,
                AssistantRuntimeState.Installed or AssistantRuntimeState.Starting => WingmanReasons.RuntimeStarting,
                AssistantRuntimeState.Error => WingmanReasons.RuntimeError,
                // A queued pull installs the runtime first, so NotInstalled while queued is an install in flight.
                _ => pulling ? WingmanReasons.RuntimeInstalling : WingmanReasons.RuntimeNotInstalled,
            };
        }
        // A failed /api/tags is not "not installed": the runtime is up but not answering.
        var installed = await _runtime.TryListInstalledModelsAsync(ct).ConfigureAwait(false);
        if (installed is null)
        {
            return WingmanReasons.RuntimeUnreachable;
        }
        if (installed.Any(m => string.Equals(OllamaRuntimeManager.LoadedId(m), model, StringComparison.Ordinal)))
        {
            return null;
        }
        if (pulling)
        {
            return WingmanReasons.ModelDownloading;
        }
        return installed.Count == 0 ? WingmanReasons.NoModel : WingmanReasons.ModelNotInstalled;
    }

    public string DefaultModel
    {
        get
        {
            var active = _store.Load().AiIntegration.AssistantActiveModel;
            return string.IsNullOrEmpty(active) ? AssistantModelCatalog.DefaultModel : active;
        }
    }

    public IReadOnlyList<WingmanModelDto> Models { get; } = BuildModels();

    private static List<WingmanModelDto> BuildModels()
    {
        var list = new List<WingmanModelDto>(AssistantModelCatalog.Models.Count);
        foreach (var m in AssistantModelCatalog.Models)
        {
            list.Add(new WingmanModelDto { Id = m.Id, Label = m.Label });
        }
        return list;
    }

    public async Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct)
    {
        var result = new WingmanJobResult();
        var client = _runtime.Client;
        if (_runtime.State != AssistantRuntimeState.Running || client is null)
        {
            result.Error = "The local assistant runtime is not running.";
            return result;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(JobTimeout);

        // One model stays resident: a model left loaded by an earlier selection is evicted before this one loads.
        try
        {
            await _runtime.UnloadOtherModelsAsync(job.Model, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result.Stopped = true;
            return result;
        }

        // A tool that is mid-change must finish: a user cancel is honored between calls, only the job timeout cuts one.
        using var toolCts = new CancellationTokenSource(JobTimeout);

        var advertised = job.ToolsToAdvertise;
        var tools = BuildToolDefs(advertised);
        var messages = new List<OllamaChatMessage> { new() { Role = "system", Content = job.SystemPrompt } };
        foreach (var turn in job.History)
        {
            messages.Add(new OllamaChatMessage { Role = "user", Content = turn.Question });
            messages.Add(new OllamaChatMessage { Role = "assistant", Content = turn.Answer });
        }
        messages.Add(new OllamaChatMessage { Role = "user", Content = job.RequestText });

        var usage = new WingmanUsage();
        result.Usage = usage;

        try
        {
            for (var round = 0; round < MaxRounds; round++)
            {
                var response = await client.ChatAsync(job.Model, messages, tools, cts.Token).ConfigureAwait(false);
                usage.InputTokens += response.PromptEvalCount;
                usage.OutputTokens += response.EvalCount;
                var msg = response.Message;

                if (msg.ToolCalls is { Count: > 0 } calls)
                {
                    messages.Add(msg);
                    foreach (var call in calls)
                    {
                        ct.ThrowIfCancellationRequested();
                        var (text, ok) = await RunToolCallAsync(job.Tools, advertised, call, toolCts.Token).ConfigureAwait(false);
                        result.Actions.Add(new WingmanAction
                        {
                            Tool = call.Function.Name,
                            Args = call.Function.Arguments?.Clone() ?? new WingmanAction().Args,
                            Ok = ok,
                            Summary = Summarize(text),
                            Ts = DateTimeOffset.UtcNow,
                        });
                        messages.Add(new OllamaChatMessage { Role = "tool", ToolName = call.Function.Name, Content = text });
                    }
                    continue;
                }

                result.Answer = AssistantReasoningStripper.Strip(msg.Content ?? "");
                return result;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result.Error = "The assistant timed out.";
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Stopped = true;
            return result;
        }
        catch (Exception ex)
        {
            result.Error = $"The assistant request failed: {ex.Message}";
            return result;
        }

        result.Answer = $"Reached the {MaxRounds}-round tool-call limit without a final answer. Try a narrower question.";
        return result;
    }

    internal static string Summarize(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length > SummaryChars ? flat[..SummaryChars] : flat;
    }

    private static async Task<(string Text, bool Ok)> RunToolCallAsync(
        McpToolRegistry registry, IReadOnlyList<IMcpTool> advertised, OllamaToolCall call, CancellationToken ct)
    {
        var name = call.Function.Name;
        if (!registry.TryGetTool(name, out var tool) || !advertised.Contains(tool))
        {
            return ($"Unknown tool '{name}'.", false);
        }
        try
        {
            var result = await registry.CallAsync(tool, call.Function.Arguments, ct, wingman: true).ConfigureAwait(false);
            return (WingmanToolResult.Compact(tool, result), !result.IsError);
        }
        catch (McpToolExecutionException ex)
        {
            return (ex.Message, false);
        }
    }

    private static List<OllamaToolDef> BuildToolDefs(IReadOnlyList<IMcpTool> advertised)
    {
        var defs = new List<OllamaToolDef>();
        foreach (var tool in advertised)
        {
            using var doc = JsonDocument.Parse(WingmanToolScope.SchemaFor(tool));
            defs.Add(new OllamaToolDef
            {
                Type = "function",
                Function = new OllamaFunctionDef
                {
                    Name = tool.Name,
                    Description = WingmanToolScope.DescriptionFor(tool),
                    Parameters = doc.RootElement.Clone(),
                },
            });
        }
        return defs;
    }
}
