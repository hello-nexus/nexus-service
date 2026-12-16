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
