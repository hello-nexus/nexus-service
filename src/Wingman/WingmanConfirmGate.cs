using System;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Sockets;

namespace Nexus.Service.Wingman;

/// <summary>What the user is asked to approve: one action Wingman wants to take on their PC.</summary>
public sealed class WingmanConfirmRequest
{
    /// <summary>Set by the gate; an answer must name it.</summary>
    public string Id { get; set; } = "";
    /// <summary>What the window is asking about: "end-process" or "thermal-guard-off". Serialized as kind.</summary>
    public string Kind { get; set; } = "";
    /// <summary>The tool asking, e.g. end_process.</summary>
    public string Tool { get; set; } = "";
    /// <summary>The process name the action targets.</summary>
    public string Name { get; set; } = "";
    /// <summary>The app's own display name; the process name when none is known.</summary>
    public string DisplayName { get; set; } = "";
    public int Instances { get; set; }
    public double MemoryMb { get; set; }
    public double CpuPercent { get; set; }
    /// <summary>For kind "thermal-guard-limit": the current effective CPU limit in C. Null for other kinds.</summary>
    public double? FromC { get; set; }
    /// <summary>For kind "thermal-guard-limit": the limit that applies if approved, in C. Null for other kinds.</summary>
    public double? ToC { get; set; }
    /// <summary>For kind "wingman-action": a code from <see cref="WingmanActionCodes"/>. Null for other kinds.</summary>
    public string? Action { get; set; }
    /// <summary>For kind "wingman-action": a sanitized display label (an entity name, "start" or "stop", a new value), never an instruction.</summary>
    public string? Target { get; set; }
}

/// <summary>The closed set of actions the generic "wingman-action" prompt can ask about. The web renders each from its own strings.</summary>
public static class WingmanActionCodes
{
    public const string Kind = "wingman-action";
    public const string DeleteWidget = "widget.delete";
    public const string ObsStreaming = "obs.streaming";
    public const string ObsRecording = "obs.recording";
    public const string HomeAssistantControl = "ha.control";
    public const string HomeAssistantTurnOn = "ha.turnOn";
    public const string HomeAssistantTurnOff = "ha.turnOff";
    public const string HomeAssistantRun = "ha.run";
    public const string HomeAssistantPress = "ha.press";
    public const string HomeAssistantClose = "ha.close";
    public const string HomeAssistantStop = "ha.stop";
    public const string HomeAssistantLock = "ha.lock";
    public const string HealthAlertsOff = "health.alertsOff";
    public const string StartupOff = "startup.off";
    public const string UpdatesChange = "updates.change";
    public const string GuardEndFullSpeed = "guard.endFullSpeed";

    public const int MaxTargetChars = 80;

    /// <summary>Control and invisible format characters dropped, runs of space collapsed, capped; null when nothing is left.</summary>
    public static string? SanitizeTarget(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        var sb = new System.Text.StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            var category = System.Text.Rune.GetUnicodeCategory(rune);
            if (category is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }
                continue;
            }
            if (!(rune.Value == ' ' && sb.Length > 0 && sb[^1] == ' '))
            {
                sb.Append(rune.ToString());
            }
        }
        var cleaned = sb.ToString().Trim();
        if (cleaned.Length > MaxTargetChars)
        {
            cleaned = cleaned[..MaxTargetChars].TrimEnd();
        }
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>
    /// Asks the user one click for <paramref name="action"/> and returns null when approved, otherwise the plain
    /// declined or timed-out message for the model. Nothing is applied by the caller on a non-null return.
    /// </summary>
    public static async Task<string?> AskAsync(WingmanConfirmGate gate, string tool, string action, string? target, string what, CancellationToken ct)
    {
        var request = new WingmanConfirmRequest { Kind = Kind, Tool = tool, Action = action, Target = SanitizeTarget(target) };
        var outcome = await gate.RequestAsync(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (outcome == WingmanConfirmOutcome.Approved)
        {
            return null;
        }
        var why = outcome == WingmanConfirmOutcome.TimedOut ? "did not answer in time, so it counts as declined" : "declined";
        return $"The user {why} {what}. Nothing was changed; do not ask again unless they do.";
    }
}

public sealed class WingmanConfirmChangedFrame
{
    public long Revision { get; set; }
}

public sealed class WingmanConfirmResponse
{
    public WingmanConfirmRequest? Confirm { get; set; }
}

public sealed class WingmanConfirmAnswerRequest
{
    public string Id { get; set; } = "";
    public bool Approve { get; set; }
}

public enum WingmanConfirmOutcome { Approved, Declined, TimedOut }

/// <summary>Blocks a Wingman tool call until the user answers a prompt in the Nexus UI. One prompt at a time;
/// no answer within <see cref="DefaultTimeout"/>, or a cancelled ask, counts as declined.</summary>
public sealed class WingmanConfirmGate
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly object _lock = new();
    private readonly Action? _changed;
    private readonly TimeSpan _timeout;
    private WingmanConfirmRequest? _current;
    private TaskCompletionSource<WingmanConfirmOutcome>? _answer;

    public WingmanConfirmGate(MultiplexHub hub)
        : this(() => PanelTopics.BroadcastWingmanConfirm(hub), DefaultTimeout)
    {
    }

    internal WingmanConfirmGate(Action? changed, TimeSpan timeout)
    {
        _changed = changed;
        _timeout = timeout;
    }

    /// <summary>The prompt waiting for an answer, or null.</summary>
    public WingmanConfirmRequest? Current
    {
        get
        {
            lock (_lock)
            {
                return _current;
            }
        }
    }

    /// <summary>Shows <paramref name="request"/> and waits. A caller queued behind another prompt waits at most one
    /// timeout for its turn. Throws when <paramref name="ct"/> is cancelled.</summary>
    public async Task<WingmanConfirmOutcome> RequestAsync(WingmanConfirmRequest request, CancellationToken ct)
    {
        if (!await _one.WaitAsync(_timeout, ct).ConfigureAwait(false))
        {
            return WingmanConfirmOutcome.TimedOut;
        }
        try
        {
            request.Id = Guid.NewGuid().ToString("N");
            var answer = new TaskCompletionSource<WingmanConfirmOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _current = request;
                _answer = answer;
            }
            _changed?.Invoke();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(_timeout);
            using var registration = limit.Token.Register(() =>
                answer.TrySetResult(ct.IsCancellationRequested ? WingmanConfirmOutcome.Declined : WingmanConfirmOutcome.TimedOut));
            return await answer.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                _current = null;
                _answer = null;
            }
            _changed?.Invoke();
            _one.Release();
        }
    }

    /// <summary>Records the user's answer. False when the prompt it names is no longer the open one.</summary>
    public bool Answer(string? id, bool approve)
    {
        TaskCompletionSource<WingmanConfirmOutcome>? answer;
        lock (_lock)
        {
            answer = _current is { } current && string.Equals(current.Id, id, StringComparison.Ordinal) ? _answer : null;
        }
        return answer is not null && answer.TrySetResult(approve ? WingmanConfirmOutcome.Approved : WingmanConfirmOutcome.Declined);
    }
}
