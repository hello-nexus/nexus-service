using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Persistence;

namespace Nexus.Service.Wingman;

public enum WingmanAskKind { Done, Invalid, Busy, Unavailable }

/// <summary>Reason is the human message; Code is the WingmanReasons code, set for Unavailable.</summary>
public readonly record struct WingmanAskOutcome(WingmanAskKind Kind, WingmanExchange? Exchange, string? Reason, string? Code = null);

/// <summary>Owns the one-job-at-a-time rule, the persisted provider/model/effort
/// choice, context assembly and the stream. Providers do the model work.</summary>
public sealed class WingmanService
{
    public static readonly string[] Efforts = { "low", "medium", "high" };
    public const string DefaultEffort = "medium";

    private readonly IReadOnlyList<IWingmanProvider> _providers;
    private readonly IConfigStore _store;
    private readonly McpToolRegistry _tools;
    private readonly WingmanStreamStore _stream;
    private int _busy;
    private WingmanPending? _pending;

    public WingmanService(
        IEnumerable<IWingmanProvider> providers, IConfigStore store, McpToolRegistry tools, WingmanStreamStore stream)
    {
        _providers = providers.ToList();
        _store = store;
        _tools = tools;
        _stream = stream;
    }

    public WingmanStreamStore Stream => _stream;

    public (IWingmanProvider Provider, string Model, string Effort) Resolve()
    {
        var ai = _store.Load().AiIntegration;
        var provider = _providers.FirstOrDefault(p => p.Id == ai.WingmanProvider)
            ?? _providers.FirstOrDefault(p => p.Id == OllamaWingmanProvider.ProviderId)
            ?? _providers[0];
        var model = !string.IsNullOrEmpty(ai.WingmanModel) && provider.Models.Any(m => m.Id == ai.WingmanModel)
            ? ai.WingmanModel
            : provider.DefaultModel;
        var effort = Array.IndexOf(Efforts, ai.WingmanEffort) >= 0 ? ai.WingmanEffort : DefaultEffort;
        return (provider, model, effort);
    }

    public async Task<WingmanStatusResponse> GetStatusAsync(CancellationToken ct = default)
    {
        var (provider, model, effort) = Resolve();
        var enabled = _store.Load().AiIntegration.Enabled;
        var reason = enabled ? await provider.UnavailableReasonAsync(model, ct).ConfigureAwait(false) : WingmanReasons.Disabled;
        var status = new WingmanStatusResponse
        {
            Enabled = enabled,
            Available = reason is null,
            Reason = reason,
            Busy = Volatile.Read(ref _busy) != 0,
            Pending = Volatile.Read(ref _pending),
            Provider = provider.Id,
            Model = model,
            Effort = effort,
        };
        foreach (var p in _providers)
        {
            status.Providers.Add(new WingmanProviderDto
            {
                Id = p.Id,
                Label = p.Label,
                Available = p.IsAvailable,
                Models = p.Models.ToList(),
            });
        }
        return status;
    }

    /// <summary>Applies a partial config change. Returns an error message, or null on success.</summary>
    public string? SetConfig(WingmanConfigRequest req)
    {
        var current = Resolve();
        var provider = current.Provider;
        if (req.Provider is not null)
        {
            provider = _providers.FirstOrDefault(p => p.Id == req.Provider)!;
            if (provider is null)
            {
                return "Unknown provider.";
            }
        }
        string model;
        if (req.Model is not null)
        {
            if (!provider.Models.Any(m => m.Id == req.Model))
            {
                return "Unknown model for this provider.";
            }
            model = req.Model;
        }
        else
        {
            // A provider switch drops the old provider's model rather than carrying a foreign id over.
            model = provider.Id == current.Provider.Id ? current.Model : provider.DefaultModel;
        }
        if (req.Effort is not null && Array.IndexOf(Efforts, req.Effort) < 0)
        {
            return "Effort must be low, medium or high.";
        }
        var effort = req.Effort ?? current.Effort;
        _store.Update(s =>
        {
            s.AiIntegration.WingmanProvider = provider.Id;
            s.AiIntegration.WingmanModel = model;
            s.AiIntegration.WingmanEffort = effort;
        });
        return null;
    }

    public async Task<WingmanAskOutcome> AskAsync(string? text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new(WingmanAskKind.Invalid, null, "Text is required.");
        }
        if (text.Trim().Length > WingmanPrompt.MaxPromptChars)
        {
            return new(WingmanAskKind.Invalid, null, $"Text is too long. Keep it under {WingmanPrompt.MaxPromptChars} characters.");
        }
        if (!_store.Load().AiIntegration.Enabled)
        {
            return new(WingmanAskKind.Invalid, null, "AI Integration is turned off. Enable it in settings to use Wingman.");
        }
        var (provider, model, effort) = Resolve();
        var unavailable = await provider.UnavailableReasonAsync(model, ct).ConfigureAwait(false);
        if (unavailable is not null)
        {
            return new(WingmanAskKind.Unavailable, null, WingmanReasons.Message(unavailable), unavailable);
        }
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return new(WingmanAskKind.Busy, null, "Wingman is busy with another job.");
        }

        try
        {
            Volatile.Write(ref _pending, new WingmanPending { Question = text.Trim(), StartedAt = DateTimeOffset.UtcNow });
            var history = WingmanPrompt.BuildContext(_stream.Recent(WingmanPrompt.MaxContextExchanges * 2));
            var job = new WingmanJob(text.Trim(), WingmanPrompt.System, history, model, effort, _tools);
            var started = Stopwatch.StartNew();
            WingmanJobResult result;
            try
            {
                result = await provider.RunAsync(job, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = new WingmanJobResult { Error = $"Wingman failed: {ex.Message}" };
            }
            started.Stop();
            var (answer, options) = WingmanPrompt.ExtractOptions(result.Answer);

            if (result.Usage is { } usage && usage.CostUsd == 0)
            {
                usage.CostUsd = WingmanPricing.CostUsd(model, usage);
            }
            var exchange = new WingmanExchange
            {
                Id = Guid.NewGuid().ToString("N"),
                Ts = DateTimeOffset.UtcNow,
                Question = job.Question,
                Answer = answer,
                Options = options,
                Provider = provider.Id,
                Model = model,
                Effort = effort,
                Actions = result.Actions,
                Usage = result.Usage,
                Error = result.Error,
                DurationMs = started.ElapsedMilliseconds,
            };
            _stream.Append(exchange);
            return new(WingmanAskKind.Done, exchange, null);
        }
        finally
        {
            Volatile.Write(ref _pending, null);
            Volatile.Write(ref _busy, 0);
        }
    }
}
