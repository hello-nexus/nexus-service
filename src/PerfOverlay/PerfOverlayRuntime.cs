using System;

namespace Nexus.Service.PerfOverlay;

/// <summary>
/// In-memory state of the performance overlay: the live-preview lease the open Settings section renews,
/// and the shortcut registration result the overlay host last reported.
/// </summary>
public sealed class PerfOverlayRuntime
{
    /// <summary>A Settings tab that closes without releasing stops previewing after this long.</summary>
    public static readonly TimeSpan PreviewLease = TimeSpan.FromSeconds(15);

    public const string HotkeyOk = "ok";
    public const string HotkeyInUse = "in-use";
    public const string HotkeyFailed = "failed";

    private readonly Func<long> _monoMs;
    private readonly object _gate = new();
    private long _previewUntilMs;
    private string _hotkeyStatus = "";

    public PerfOverlayRuntime() : this(() => Environment.TickCount64) { }

    internal PerfOverlayRuntime(Func<long> monoMs) => _monoMs = monoMs;

    /// <summary>Raised outside the lock when preview starts or is released.</summary>
    public event Action? PreviewChanged;

    public bool PreviewActive
    {
        get { lock (_gate) { return _monoMs() < _previewUntilMs; } }
    }

    /// <summary>Starts or renews the preview lease (<paramref name="active"/>) or ends it.</summary>
    public void SetPreview(bool active)
    {
        bool changed;
        lock (_gate)
        {
            var now = _monoMs();
            var was = now < _previewUntilMs;
            _previewUntilMs = active ? now + (long)PreviewLease.TotalMilliseconds : 0;
            changed = was != active;
        }
        if (changed) PreviewChanged?.Invoke();
    }

    /// <summary>"" until the host reports, then <see cref="HotkeyOk"/>, <see cref="HotkeyInUse"/> or <see cref="HotkeyFailed"/>.</summary>
    public string HotkeyStatus
    {
        get { lock (_gate) { return _hotkeyStatus; } }
    }

    /// <summary>Records a host report; an unknown value reads as failed.</summary>
    public void ReportHotkey(string? status)
    {
        var normalized = status switch
        {
            HotkeyOk => HotkeyOk,
            HotkeyInUse => HotkeyInUse,
            "" or null => "",
            _ => HotkeyFailed,
        };
        lock (_gate) { _hotkeyStatus = normalized; }
    }
}
