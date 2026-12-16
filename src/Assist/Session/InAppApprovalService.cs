using System;
using System.Threading;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Session;

/// <summary>A customer approval prompt waiting for Allow or Deny in the Nexus dashboard.</summary>
public sealed record PendingAssistApproval(
    string Kind,
    string ApprovalId,
    string SessionId,
    string BrandName,
    string RepDisplayName,
    string RepId,
    int ExtensionMinutes);

/// <summary>
/// Holds the pending approval for the dashboard's in-app prompt on every platform. The
/// coordinator owns approval_id validity, single use and the default-deny timeout; this
/// only exposes what to show and forgets it once decided or cancelled.
/// </summary>
public sealed class InAppApprovalService : INativeApprovalService
{
    public const string KindIdentity = "identity";
    public const string KindExtension = "extension";

    private readonly object _gate = new();
    private PendingAssistApproval? _identity;
    private PendingAssistApproval? _extension;

    public PendingAssistApproval? Current
    {
        get { lock (_gate) return _identity ?? _extension; }
    }

    public void ShowIdentityPrompt(NativeIdentityPromptRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pending = new PendingAssistApproval(
            KindIdentity,
            request.ApprovalId,
            request.SessionId,
            StrictJsonReader.SanitizeDisplayText(request.BrandName ?? string.Empty, 64),
            StrictJsonReader.SanitizeDisplayText(request.RepDisplayName ?? string.Empty, 64),
            StrictJsonReader.SanitizeDisplayText(request.RepId ?? string.Empty, 128),
            0);
        lock (_gate) _identity = pending;
    }

    public bool ShowExtensionPrompt(NativeExtensionPromptRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pending = new PendingAssistApproval(
            KindExtension,
            request.ApprovalId,
            request.SessionId,
            StrictJsonReader.SanitizeDisplayText(request.BrandName ?? string.Empty, 64),
            StrictJsonReader.SanitizeDisplayText(request.RepDisplayName ?? string.Empty, 64),
            StrictJsonReader.SanitizeDisplayText(request.RepId ?? string.Empty, 128),
            request.ExtensionMinutes);
        lock (_gate) _extension = pending;
        return true;
    }

    public void CancelPrompt(string approvalId, string reason) => Clear(approvalId);

    public void Clear(string approvalId)
    {
        lock (_gate)
        {
            if (_identity is not null && string.Equals(_identity.ApprovalId, approvalId, StringComparison.Ordinal))
                _identity = null;
            if (_extension is not null && string.Equals(_extension.ApprovalId, approvalId, StringComparison.Ordinal))
                _extension = null;
        }
    }
}

/// <summary>The page both dashboards show; whichever side navigates last wins, and the other follows.</summary>
public sealed class AssistViewingState
{
    private readonly object _lock = new();
    private string? _path;
    private string _origin = "";
    private long _seq;
    private string? _ui;
    private long _uiSeq;

    public string? Path { get { lock (_lock) return _path; } }

    public (string? Path, long Seq, string Origin) Current { get { lock (_lock) return (_path, _seq, _origin); } }

    public (string? Ui, long Seq) Ui { get { lock (_lock) return (_ui, _uiSeq); } }

    public void Set(string? path, string origin)
    {
        lock (_lock)
        {
            if (string.Equals(_path, path, StringComparison.Ordinal))
                return;
            _path = path;
            _origin = origin;
            _seq++;
        }
    }

    public void SetUi(string ui)
    {
        lock (_lock)
        {
            if (string.Equals(_ui, ui, StringComparison.Ordinal))
                return;
            _ui = ui;
            _uiSeq++;
        }
    }

    private AssistPing? _ping;
    private long _pingSeq;

    /// <summary>The rep's latest ping, or null once it is older than <paramref name="maxAge"/>.</summary>
    public AssistPing? RecentPing(TimeSpan maxAge)
    {
        var ping = Volatile.Read(ref _ping);
        return ping is not null && DateTime.UtcNow - ping.AtUtc <= maxAge ? ping : null;
    }

    public void Ping(string target, double x, double y) =>
        Volatile.Write(ref _ping, new AssistPing(Interlocked.Increment(ref _pingSeq), target, x, y, DateTime.UtcNow));
}

public sealed record AssistPing(long Seq, string Target, double X, double Y, DateTime AtUtc);
