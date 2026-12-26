using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Persistence;

namespace Nexus.Service.Wingman;

public enum WingmanAskKind { Done, Invalid, Busy, Unavailable }

public enum WingmanRunKind { Done, NotFound, NotAllowed, Disabled, Busy }

public readonly record struct WingmanRunOutcome(WingmanRunKind Kind, bool Ok = false, string Summary = "");

/// <summary>Reason is the human message; Code is the WingmanReasons code, set for Unavailable.</summary>
public readonly record struct WingmanAskOutcome(WingmanAskKind Kind, WingmanExchange? Exchange, string? Reason, string? Code = null, string? SessionId = null, string? ResetsAt = null);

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
    private readonly WingmanAuthoringGate _gate;
    private readonly WingmanSessionStore? _sessions;
    private readonly Nexus.Service.Widgets.Wingman.WingmanWidgetStore? _widgets;
    private readonly Nexus.Service.Lighting.CustomEffects.CustomEffectStore? _effects;
    private int _busy;
    private WingmanPending? _pending;
    private CancellationTokenSource? _jobCts;
    private string? _jobId;
    private readonly object _jobGate = new();

    public WingmanService(
        IEnumerable<IWingmanProvider> providers, IConfigStore store, McpToolRegistry tools, WingmanStreamStore stream,
        WingmanAuthoringGate? gate = null, WingmanSessionStore? sessions = null,
        Nexus.Service.Widgets.Wingman.WingmanWidgetStore? widgets = null,
        Nexus.Service.Lighting.CustomEffects.CustomEffectStore? effects = null)
    {
        _sessions = sessions;
        _widgets = widgets;
        _effects = effects;
        _gate = gate ?? new WingmanAuthoringGate();
        _providers = providers.ToList();
        _store = store;
        _tools = tools;
        _stream = stream;
    }

    public WingmanStreamStore Stream => _stream;

    public WingmanSessionStore? Sessions => _sessions;

    /// <summary>Names the widget or lighting effect a session belongs to, so "make it faster" in a bare or empty session
    /// still has a target. A draft has no item yet and adds nothing.</summary>
    private string? WithSessionTarget(string? snapshot, string? sessionId)
    {
        if (sessionId is null || WingmanSessionStore.IsDraft(sessionId))
        {
            return snapshot;
        }
        string line;
        if (WingmanSessionStore.EffectIdOf(sessionId) is { } effectId)
        {
            var effectName = _effects?.Get(effectId) is { } effect
                ? new string(effect.Name.Where(c => !char.IsControl(c)).ToArray())
                : null;
            line = effectName is { Length: > 0 }
                ? $"This chat is about the lighting effect \"{effectName}\" (id {effectId}). Changes asked for here mean this lighting effect."
                : $"This chat is about the lighting effect with id {effectId}. Changes asked for here mean this lighting effect.";
        }
        else
        {
            var name = _widgets is not null && _widgets.TryGet(sessionId, out var entry)
                ? new string(entry.Manifest.Name.Where(c => !char.IsControl(c)).ToArray())
                : null;
            line = name is { Length: > 0 }
                ? $"This chat is about the Wingman widget \"{name}\" (id {sessionId}). Changes asked for here mean this widget."
                : $"This chat is about the Wingman widget with id {sessionId}. Changes asked for here mean this widget.";
        }
        return string.IsNullOrEmpty(snapshot) ? line : line + "\n" + snapshot;
    }

    private bool WidgetExists(string id) => _widgets is null || _widgets.TryGet(id, out _);

    private bool EffectExists(string id) => _effects is null || _effects.Get(id) is not null;

    private bool SessionOwnerExists(string key) => WingmanSessionStore.EffectIdOf(key) is { } effectId
        ? EffectExists(effectId)
        : WidgetExists(key);

    /// <summary>A widget or lighting effect's session stream (migrating the old shared history first), or null for an unusable key.</summary>
    public WingmanStreamStore? SessionStream(string? key)
    {
        if (_sessions is null || !WingmanSessionStore.IsValidKey(key))
        {
            return null;
        }
        _sessions.EnsureMigrated(WidgetExists);
        var resolved = _sessions.ResolveKey(key!);
        // A widget or effect that does not exist has no session to open, and no store is cached for it.
        return WingmanSessionStore.IsDraft(resolved) || SessionOwnerExists(resolved) ? _sessions.Get(resolved) : null;
    }

    /// <summary>Cancels the ask <paramref name="askId"/> names, if it is the one in flight. A no-op when
    /// nothing runs or a different ask runs, so a late cancel never stops the next ask. The ask then ends
    /// with a stopped exchange and releases the one-job lock, unless the provider had already finished.</summary>
    public async Task CancelAskAsync(string? askId)
    {
        if (string.IsNullOrEmpty(askId))
        {
            return;
        }
        // The id and token are published together under the lock, so a cancel reads a matching pair.
        CancellationTokenSource? cts;
        lock (_jobGate)
        {
            cts = string.Equals(_jobId, askId, StringComparison.Ordinal) ? _jobCts : null;
        }
        try
        {
            // Async so the ask's continuations never run inline on the cancel request's thread.
            if (cts is not null)
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>A client-chosen ask id when it is short and plain, else a fresh one.</summary>
    internal static string ResolveAskId(string? requested) =>
        requested is { Length: > 0 and <= 64 } && requested.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? requested
            : Guid.NewGuid().ToString("N");

    /// <summary>Runs <paramref name="work"/> under the one-job lock, so it excludes asks and action
    /// re-runs (the runtime's own gate does not cover an ask). Acquired is false when the lock is held.</summary>
    public async Task<(bool Acquired, T? Result)> TryRunExclusiveAsync<T>(Func<Task<T>> work)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return (false, default);
        }
        try
        {
            return (true, await work().ConfigureAwait(false));
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    /// <summary>The mutating tools an Actions-panel entry may re-run. Read-only tools are history only.</summary>
    public static readonly IReadOnlySet<string> RerunnableTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "set_static_color", "set_brightness", "set_device_setting", "stop_lighting", "apply_lighting_scenario", "set_global_fan_speed",
        "set_fan_curve", "apply_cooling_preset", "calibrate_fans", "apply_profile",
    };

    /// <summary>
    /// An action stored before set_device_setting took typed fields holds {device, field, value}. On re-run only, the value moves
    /// to the field its own JSON kind names (boolean to on, number to number, string to option); the tool then checks that kind
    /// against the device field's type and refuses a mismatch as it would any call. Any other kind stays as stored and is refused.
    /// </summary>
    internal static JsonElement? TranslateLegacyArgs(string tool, JsonElement? args)
    {
        if (tool != "set_device_setting" || args is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty("value", out var value)
            || obj.TryGetProperty("on", out _) || obj.TryGetProperty("number", out _) || obj.TryGetProperty("option", out _))
        {
            return args;
        }
        var field = value.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.False => "on",
            JsonValueKind.Number => "number",
            JsonValueKind.String => "option",
            _ => null,
        };
        if (field is null)
        {
            return args;
        }
        using var stream = new System.IO.MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            foreach (var prop in obj.EnumerateObject().Where(p => p.Name != "value"))
            {
                prop.WriteTo(w);
            }
            w.WritePropertyName(field);
            value.WriteTo(w);
            w.WriteEndObject();
        }
        using var doc = JsonDocument.Parse(stream.ToArray());
        return doc.RootElement.Clone();
    }

    /// <summary>Re-runs a stored action with its stored args through the MCP registry (consent and audit
    /// apply). Holds the one-job lock, so an ask in flight refuses it and it refuses an ask: two writers
    /// on the same device would race. Not recorded in the stream.</summary>
    public async Task<WingmanRunOutcome> RunActionAsync(string exchangeId, int index, CancellationToken ct)
    {
        if (!_store.Load().AiIntegration.Enabled)
        {
            return new(WingmanRunKind.Disabled);
        }
        var action = _stream.Find(exchangeId) is { } exchange && index >= 0 && index < exchange.Actions.Count
            ? exchange.Actions[index]
            : null;
        if (action is null)
        {
            return new(WingmanRunKind.NotFound);
        }
        // A call that failed or was declined is not replayed: its args were never accepted.
        if (!action.Ok || !RerunnableTools.Contains(action.Tool))
        {
            return new(WingmanRunKind.NotAllowed);
        }
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return new(WingmanRunKind.Busy);
        }
        try
        {
            if (!_tools.TryGetTool(action.Tool, out var tool))
            {
                return new(WingmanRunKind.Done, false, $"Unknown tool '{action.Tool}'.");
            }
            try
            {
                var result = await _tools.CallAsync(tool, TranslateLegacyArgs(action.Tool, action.Args), ct, wingman: true).ConfigureAwait(false);
                return new(WingmanRunKind.Done, !result.IsError, OllamaWingmanProvider.Summarize(result.Text));
            }
            catch (McpToolExecutionException ex)
            {
                return new(WingmanRunKind.Done, false, OllamaWingmanProvider.Summarize(ex.Message));
            }
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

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
                SupportsAuthoring = p.SupportsAuthoring,
                Models = p.Models.ToList(),
                Allowance = p.Allowance,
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

    /// <summary>The PC snapshot for this ask, or null when it cannot be read: a snapshot is an optimization,
    /// never a reason to fail an ask. A cancel during the read is left for the provider to honor.</summary>
    private async Task<string?> BuildSnapshotAsync(CancellationToken ct)
    {
        try
        {
            return await WingmanSnapshot.BuildAsync(_tools, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<WingmanAskOutcome> AskAsync(string? text, CancellationToken ct, string? askId = null, string? sessionId = null)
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
        if (sessionId is not null && (_sessions is null || !WingmanSessionStore.IsValidKey(sessionId)))
        {
            return new(WingmanAskKind.Invalid, null, "No such Wingman session.");
        }
        var (provider, model, effort) = Resolve();
        var unavailable = await provider.UnavailableReasonAsync(model, ct).ConfigureAwait(false);
        if (unavailable is not null)
        {
            var resetsAt = unavailable == WingmanReasons.AllowanceExhausted ? provider.Allowance?.ResetsAt : null;
            return new(WingmanAskKind.Unavailable, null, WingmanReasons.Message(unavailable), unavailable, ResetsAt: resetsAt);
        }
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return new(WingmanAskKind.Busy, null, "Wingman is busy with another job.");
        }

        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var id = ResolveAskId(askId);
        lock (_jobGate)
        {
            _jobCts = jobCts;
            _jobId = id;
        }
        try
        {
            // Resolve the session under the busy lock so a racing draft ask cannot run against a store closed by AttachDraft,
            // and an owner deleted during UnavailableReasonAsync is rejected before calling the provider.
            var target = _stream;
            if (sessionId is not null)
            {
                sessionId = _sessions!.ResolveKey(sessionId);
                var session = SessionStream(sessionId);
                if (session is null || (!WingmanSessionStore.IsDraft(sessionId) && !SessionOwnerExists(sessionId)))
                {
                    return new(WingmanAskKind.Invalid, null, "No such Wingman session.");
                }
                target = session;
            }
            Volatile.Write(ref _pending, new WingmanPending { Id = id, Question = text.Trim(), StartedAt = DateTimeOffset.UtcNow, SessionId = sessionId });
            var history = WingmanPrompt.BuildContext(target.Recent(WingmanPrompt.MaxContextExchanges * 2), limitAge: sessionId is null);
            var snapshot = await BuildSnapshotAsync(jobCts.Token).ConfigureAwait(false);
            snapshot = WithSessionTarget(snapshot, sessionId);
            _gate.TargetKey = sessionId;
            var authoringToken = provider.SupportsAuthoring ? _gate.Open() : null;
            var job = new WingmanJob(
                text.Trim(), WingmanPrompt.For(provider.SupportsAuthoring), history, model, effort, _tools, snapshot,
                WingmanToolScope.Select(_tools), authoringToken, WingmanSessionStore.KindOf(sessionId));
            var started = Stopwatch.StartNew();
            WingmanJobResult result;
            try
            {
                result = await provider.RunAsync(job, jobCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (jobCts.IsCancellationRequested)
            {
                result = new WingmanJobResult { Stopped = true };
            }
            catch (Exception ex)
            {
                result = new WingmanJobResult { Error = $"Wingman failed: {ex.Message}" };
            }
            started.Stop();
            if (result.UnavailableReason is { } refused && result.Actions.Count == 0 && !result.Stopped)
            {
                return new(WingmanAskKind.Unavailable, null, WingmanReasons.Message(refused), refused, ResetsAt: result.ResetsAt);
            }
            if (!string.IsNullOrEmpty(result.Model))
            {
                model = result.Model;
            }
            var stopped = result.Stopped;
            if (stopped)
            {
                result.Error = null;
                result.Answer = "";
            }
            // The stream is persisted and shown to the user: keep widget source out of it.
            foreach (var action in result.Actions)
            {
                if (_tools.TryGetTool(action.Tool, out var called) && called is IWingmanAuthoringTool authoring)
                {
                    using var summary = JsonDocument.Parse(authoring.AuditArgsJson(action.Args));
                    action.Args = summary.RootElement.Clone();
                }
            }
            var (answer, options) = WingmanPrompt.ExtractOptions(result.Answer);

            if (result.Usage is { } usage)
            {
                usage.CostUsd = WingmanPricing.CostUsd(model, usage) ?? 0;
                usage.Requests = null;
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
                Stopped = stopped,
                Truncated = result.Truncated && !stopped,
                DurationMs = started.ElapsedMilliseconds,
            };
            var finalSession = sessionId;
            if (sessionId is null)
            {
                target.Append(exchange);
            }
            else if (WingmanSessionStore.IsDraft(sessionId))
            {
                target.Append(exchange);
                finalSession = _sessions!.AttachDraft(sessionId, exchange, SessionOwnerExists) ?? sessionId;
            }
            else if (SessionOwnerExists(sessionId))
            {
                // A widget or effect deleted while the ask ran keeps no session behind.
                target.Append(exchange);
            }
            else
            {
                // The owner was deleted mid-turn: nothing was persisted, so report no surviving session.
                finalSession = null;
            }
            return new(WingmanAskKind.Done, exchange, null, SessionId: finalSession);
        }
        finally
        {
            _gate.Close();
            lock (_jobGate)
            {
                _jobCts = null;
                _jobId = null;
            }
            Volatile.Write(ref _pending, null);
            Volatile.Write(ref _busy, 0);
        }
    }
}
