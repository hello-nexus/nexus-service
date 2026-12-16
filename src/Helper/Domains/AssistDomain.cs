using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Serialization;

namespace Nexus.Service.Helper.Domains;

/// <summary>
/// Wire message type constants for Nexus Assist native approvals and indicator
/// over the hardened Windows helper named pipe.
/// </summary>
public static class AssistPipeMessages
{
    public const string ShowPromptType = "assist.showPrompt";
    public const string CancelPromptType = "assist.cancelPrompt";
    public const string IndicatorStateType = "assist.indicatorState";
    public const string PromptDecisionType = "assist.promptDecision";
    public const string EndSessionType = "assist.endSession";

    public const string KindIdentity = "identity";
    public const string KindExtension = "extension";
}

/// <summary>Service-to-helper: show a native Win32 approval prompt (identity or extension).</summary>
public sealed class AssistShowPromptPayload
{
    public string Kind { get; set; } = "";
    public string ApprovalId { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string BrandName { get; set; } = "";
    public string RepDisplayName { get; set; } = "";
    public string RepId { get; set; } = "";
    public string PcProofWording { get; set; } = "";
    public string ScopeSummary { get; set; } = "";
    public int ExtensionMinutes { get; set; }
    public int TimeoutSeconds { get; set; }
}

/// <summary>Service-to-helper: cancel and dismiss a pending native approval prompt.</summary>
public sealed class AssistCancelPromptPayload
{
    public string ApprovalId { get; set; } = "";
    public string Reason { get; set; } = "";
}

/// <summary>Service-to-helper: update or hide the always-visible session indicator and tray active state.</summary>
public sealed class AssistIndicatorStatePayload
{
    public bool Active { get; set; }
    public string State { get; set; } = "off";
    public string SessionId { get; set; } = "";
    public string BrandName { get; set; } = "";
    public string RepDisplayName { get; set; } = "";
    public string Mode { get; set; } = "view_only";
    public long ElapsedSeconds { get; set; }
    public long RemainingSessionSeconds { get; set; }
    public string ActiveExportKind { get; set; } = "";
}

/// <summary>Helper-to-service: customer decision for a pending native approval prompt.</summary>
public sealed class AssistPromptDecisionPayload
{
    public string Kind { get; set; } = "";
    public string ApprovalId { get; set; } = "";
    public bool Allowed { get; set; }
}

/// <summary>Helper-to-service: customer clicked End session on the indicator bar or tray menu.</summary>
public sealed class AssistEndSessionPayload
{
    public string SessionId { get; set; } = "";
    public string Source { get; set; } = "";
}

/// <summary>
/// OS-verified identity of a connected helper pipe peer.
/// </summary>
public sealed record AssistHelperPeer(
    int SessionId,
    string UserSid,
    bool IsVerifiedOwnBinary);

/// <summary>
/// Transport abstraction between Assist native approval/indicator services and the
/// hardened helper pipe registry. Implemented by <c>WindowsHelperPipeBridge</c> on Windows
/// and by in-memory fakes in cross-platform tests.
/// </summary>
public interface IAssistHelperPipeBridge
{
    bool HasVerifiedHelper(string ownerUserSid, int ownerSessionId);
    bool TrySendShowPrompt(string ownerUserSid, int ownerSessionId, AssistShowPromptPayload payload, Action<Exception>? onSendFault = null);
    bool TrySendCancelPrompt(string ownerUserSid, int ownerSessionId, AssistCancelPromptPayload payload);
    bool TrySendIndicatorState(string ownerUserSid, int ownerSessionId, AssistIndicatorStatePayload payload);
    void BroadcastIndicatorOff();

    event Action<AssistHelperPeer, AssistPromptDecisionPayload>? PromptDecisionReceived;
    event Action<AssistHelperPeer, AssistEndSessionPayload>? EndSessionReceived;
    event Action<AssistHelperPeer>? HelperConnected;
    event Action<AssistHelperPeer>? HelperDisconnected;
}

#if WINDOWS
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsHelperPipeBridge : IAssistHelperPipeBridge, IDisposable
{
    private readonly HelperRegistry _registry;
    private int _disposed;

    public event Action<AssistHelperPeer, AssistPromptDecisionPayload>? PromptDecisionReceived;
    public event Action<AssistHelperPeer, AssistEndSessionPayload>? EndSessionReceived;
    public event Action<AssistHelperPeer>? HelperConnected;
    public event Action<AssistHelperPeer>? HelperDisconnected;

    public WindowsHelperPipeBridge(HelperRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _registry.InboundEnvelope += OnInboundEnvelope;
        _registry.Connected += OnConnected;
        _registry.Disconnected += OnDisconnected;
    }

    public bool HasVerifiedHelper(string ownerUserSid, int ownerSessionId)
        => TryGetVerifiedConnection(ownerUserSid, ownerSessionId) is not null;

    public bool TrySendShowPrompt(string ownerUserSid, int ownerSessionId, AssistShowPromptPayload payload, Action<Exception>? onSendFault = null)
    {
        var conn = TryGetVerifiedConnection(ownerUserSid, ownerSessionId);
        if (conn is null) return false;
        try
        {
            var sendTask = conn.SendAsync(
                AssistPipeMessages.ShowPromptType,
                payload,
                AppJsonContext.Default.AssistShowPromptPayload);
            ObserveSendFault(sendTask, "showPrompt", onSendFault);
            return true;
        }
        catch (Exception ex)
        {
            Nexus.Service.Platform.ServiceLog.Warn($"[assist-pipe] showPrompt send failed: {ex.Message}");
            return false;
        }
    }

    public bool TrySendCancelPrompt(string ownerUserSid, int ownerSessionId, AssistCancelPromptPayload payload)
    {
        var conn = TryGetVerifiedConnection(ownerUserSid, ownerSessionId);
        if (conn is null) return false;
        try
        {
            var sendTask = conn.SendAsync(
                AssistPipeMessages.CancelPromptType,
                payload,
                AppJsonContext.Default.AssistCancelPromptPayload);
            ObserveSendFault(sendTask, "cancelPrompt", null);
            return true;
        }
        catch (Exception ex)
        {
            Nexus.Service.Platform.ServiceLog.Warn($"[assist-pipe] cancelPrompt send failed: {ex.Message}");
            return false;
        }
    }

    public bool TrySendIndicatorState(string ownerUserSid, int ownerSessionId, AssistIndicatorStatePayload payload)
    {
        var conn = TryGetVerifiedConnection(ownerUserSid, ownerSessionId);
        if (conn is null) return false;
        try
        {
            var sendTask = conn.SendAsync(
                AssistPipeMessages.IndicatorStateType,
                payload,
                AppJsonContext.Default.AssistIndicatorStatePayload);
            ObserveSendFault(sendTask, "indicatorState", null);
            return true;
        }
        catch (Exception ex)
        {
            Nexus.Service.Platform.ServiceLog.Warn($"[assist-pipe] indicatorState send failed: {ex.Message}");
            return false;
        }
    }

    public void BroadcastIndicatorOff()
    {
        var off = new AssistIndicatorStatePayload { Active = false, State = "off" };
        var sendTask = _registry.SendToAllAsync(conn => conn.SendAsync(
            AssistPipeMessages.IndicatorStateType,
            off,
            AppJsonContext.Default.AssistIndicatorStatePayload));
        ObserveSendFault(sendTask, "indicatorOff", null);
    }

    private static void ObserveSendFault(Task sendTask, string op, Action<Exception>? onFault)
    {
        _ = sendTask.ContinueWith(
            static (t, state) =>
            {
                if (!t.IsFaulted) return;
                var (operation, callback) = ((string, Action<Exception>?))state!;
                var ex = t.Exception?.GetBaseException() ?? new System.IO.IOException("Pipe send faulted.");
                Nexus.Service.Platform.ServiceLog.Warn($"[assist-pipe] {operation} async send faulted: {ex.Message}");
                try { callback?.Invoke(ex); }
                catch { /* best-effort fail-closed callback */ }
            },
            (op, onFault),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private HelperConnection? TryGetVerifiedConnection(string ownerUserSid, int ownerSessionId)
    {
        if (string.IsNullOrWhiteSpace(ownerUserSid) || ownerSessionId < 0)
            return null;

        var conn = _registry.GetForUser(ownerUserSid, ownerSessionId);
        if (conn is null || !conn.IsVerifiedOwnBinary)
            return null;

        return conn;
    }

    private void OnConnected(HelperConnection conn)
    {
        HelperConnected?.Invoke(ToPeer(conn));
    }

    private void OnDisconnected(HelperConnection conn)
    {
        HelperDisconnected?.Invoke(ToPeer(conn));
    }

    private void OnInboundEnvelope(HelperConnection conn, HelperEnvelope env)
    {
        if (env.Payload is null) return;

        if (env.Type == AssistPipeMessages.PromptDecisionType)
        {
            try
            {
                var p = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.AssistPromptDecisionPayload);
                if (p is not null)
                {
                    PromptDecisionReceived?.Invoke(ToPeer(conn), p);
                }
            }
            catch (Exception ex)
            {
                Nexus.Service.Platform.ServiceLog.Warn($"[assist-pipe] bad promptDecision payload: {ex.Message}");
            }
        }
        else if (env.Type == AssistPipeMessages.EndSessionType)
        {
            try
            {
                var p = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.AssistEndSessionPayload);
                if (p is not null)
                {
                    EndSessionReceived?.Invoke(ToPeer(conn), p);
                }
            }
            catch (Exception ex)
            {
                Nexus.Service.Platform.ServiceLog.Warn($"[assist-pipe] bad endSession payload: {ex.Message}");
            }
        }
    }

    private static AssistHelperPeer ToPeer(HelperConnection conn) =>
        new(conn.SessionId, conn.UserSid, conn.IsVerifiedOwnBinary);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _registry.InboundEnvelope -= OnInboundEnvelope;
        _registry.Connected -= OnConnected;
        _registry.Disconnected -= OnDisconnected;
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class AssistHelperHandler
{
    private readonly Action<AssistShowPromptPayload> _onShowPrompt;
    private readonly Action<AssistCancelPromptPayload> _onCancelPrompt;
    private readonly Action<AssistIndicatorStatePayload> _onIndicatorState;

    public AssistHelperHandler(
        Action<AssistShowPromptPayload> onShowPrompt,
        Action<AssistCancelPromptPayload> onCancelPrompt,
        Action<AssistIndicatorStatePayload> onIndicatorState)
    {
        _onShowPrompt = onShowPrompt ?? throw new ArgumentNullException(nameof(onShowPrompt));
        _onCancelPrompt = onCancelPrompt ?? throw new ArgumentNullException(nameof(onCancelPrompt));
        _onIndicatorState = onIndicatorState ?? throw new ArgumentNullException(nameof(onIndicatorState));
    }

    public void Register(HelperHandlerRegistry registry)
    {
        registry.Register(AssistPipeMessages.ShowPromptType, (env, _) =>
        {
            if (env.Payload is not null)
            {
                var p = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.AssistShowPromptPayload);
                if (p is not null) _onShowPrompt(p);
            }
            return Task.FromResult(env.Ok());
        });

        registry.Register(AssistPipeMessages.CancelPromptType, (env, _) =>
        {
            if (env.Payload is not null)
            {
                var p = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.AssistCancelPromptPayload);
                if (p is not null) _onCancelPrompt(p);
            }
            return Task.FromResult(env.Ok());
        });

        registry.Register(AssistPipeMessages.IndicatorStateType, (env, _) =>
        {
            if (env.Payload is not null)
            {
                var p = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.AssistIndicatorStatePayload);
                if (p is not null) _onIndicatorState(p);
            }
            return Task.FromResult(env.Ok());
        });
    }
}
#endif
