#if WINDOWS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Nexus.Service.Activity;
using Nexus.Service.Helper.Domains;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Helper;

/// <summary>
/// Helper-side visible-window poller. Session 0 (the LocalSystem service)
/// cannot enumerate the interactive desktop's windows, so this runs here and
/// pushes the set of process ids owning a visible top-level window on a
/// jittered timer, matching ScreenTimePoller's cadence. Consumed by
/// WindowsWindowSetProvider for the processes frame's isApp classification.
/// Sends only on change, plus once on reconnect: a service restart wipes
/// WindowsWindowSetProvider's in-memory snapshot, but this poller's own
/// _lastSent survives the pipe reconnect that follows, so an unchanged
/// window set would otherwise never get resent to repopulate it.
///
/// Set NEXUS_WINDOW_DIAG=1 to emit a [window-diag] ServiceLog line per
/// enumerated window (process identity, the IsCountableWindow inputs, and
/// the classification result) - off by default, see WindowDiagnostics.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowSetPoller : IDisposable
{
    /// <summary>
    /// 5 s, matching MonitoringEventCollector's own poll - it is the only
    /// always-on consumer, so anything faster was oversampling. The other
    /// consumer (the processes frame's App/Background split) is demand-gated
    /// UI, where a newly launched app settling into its group a few seconds
    /// later is not perceptible.
    /// </summary>
    private const int PeriodMs = 5000;

    private readonly HelperOutbound _outbound;
    private readonly JitteredPeriodicTimer _timer;
    private readonly bool _diagEnabled;
    private HashSet<int> _lastSent = new();
    private bool _wasConnected;

    /// <summary>
    /// Set from the service over windowSet.wanted. Defaults true so a helper
    /// talking to a service that never sends it keeps the old behaviour rather
    /// than silently losing the App/Background split.
    /// </summary>
    private volatile bool _wanted = true;

    // Pinned callback - EnumWindows requires a delegate that isn't GC'd
    // mid-enumeration (same guard as TrayIcon._pinnedEnumProc). The timer
    // only re-arms after Poll returns, so one instance field is safe: no two
    // enumerations for this poller are ever in flight together.
    private EnumWindowsProc? _pinnedEnumProc;

    /// <summary>Windows walked by the last EnumWindows pass - the size of the
    /// per-window Win32 work the slow-pass line is reporting on.</summary>
    private int _enumerated;
    private readonly object _hookGate = new();
    private bool _hooksOn;
    private bool _pollerActive;

    private readonly WindowCloakCache _cloakCache;
    private readonly WindowCloakWatcher _cloakWatcher;

    private readonly WindowSetPassStats _stats = new();
    private readonly Stopwatch _everyPassWindow = Stopwatch.StartNew();
    private int _switchChanges = HelperPollerDiagnostics.ChangeCount;
    private bool _slowSinceRate;
    private readonly Stopwatch _sinceHookRate = Stopwatch.StartNew();
    private HashSet<int> _lastSnapshot = new();
    private (long Destroy, long Cloaked, long Uncloaked) _hooksAtLastPass;
    private (long Destroy, long Cloaked, long Uncloaked) _hooksAtLastRate;
    private bool _skipDwm;
    private bool _skipFallback;
    private bool _eager;

    public WindowSetPoller(HelperOutbound outbound)
    {
        _outbound = outbound;
        _diagEnabled = WindowDiagnostics.IsEnabled(Environment.GetEnvironmentVariable(WindowDiagnostics.EnvVarName));
        _cloakCache = new WindowCloakCache(ReadCloak);
        _cloakWatcher = new WindowCloakWatcher(_cloakCache);
        SyncHooks(active: _wanted && !HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.WindowSet));
        _timer = new JitteredPeriodicTimer(periodMs: PeriodMs, jitterMs: 500, Poll);
    }

    /// <summary>
    /// Service-driven demand. Clearing _lastSent on the way back up matters:
    /// the service's snapshot went stale while we were off, and the change-only
    /// send would otherwise never resend an unchanged window set.
    /// </summary>
    public void SetWanted(bool wanted)
    {
        if (wanted && !_wanted) _lastSent = new HashSet<int>();
        _wanted = wanted;
        SyncHooks(active: wanted && !HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.WindowSet));
    }

    // The cloak hooks and the cache live only while this poller is doing work,
    // so Monitoring off and the windowset kill switch remove all of its cost.
    // Every (re)start drops the cache: its pass-counted trust cannot span a pause.
    private void SyncHooks(bool active)
    {
        var hooksSwitchedOff = HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.WindowSetHooks);
        var serve = active && hooksSwitchedOff;
        var hooksWanted = active && !hooksSwitchedOff;
        lock (_hookGate)
        {
            var resumed = active && !_pollerActive;
            _pollerActive = active;
            if (resumed || serve != _cloakCache.ServeWithoutEvents) _cloakCache.Clear();
            _cloakCache.ServeWithoutEvents = serve;
            if (hooksWanted == _hooksOn) return;
            _hooksOn = hooksWanted;
            _cloakCache.Clear();
            if (hooksWanted) _cloakWatcher.Start();
            else _cloakWatcher.Stop();
        }
    }

    private volatile bool _resendRequested;

    /// <summary>The next pass sends the set even when unchanged, for a service that dropped it while another helper was routed.</summary>
    public void Resync() => _resendRequested = true;

    private void Poll()
    {
        var active = _wanted && !HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.WindowSet);
        SyncHooks(active);
        if (!active) return;
        try
        {
            var connected = _outbound.IsConnected;
            var justReconnected = connected && !_wasConnected;
            _wasConnected = connected;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var current = SnapshotWindowedPids();
            sw.Stop();
            LogPass(sw);
            var resend = _resendRequested;
            _resendRequested = false;
            if (!justReconnected && !resend && current.SetEquals(_lastSent)) return;

            _lastSent = current;
            _ = _outbound.SendAsync(
                "windowSet.snapshot",
                new WindowSetSnapshotPayload { Pids = current.ToList() },
                AppJsonContext.Default.WindowSetSnapshotPayload);
        }
        catch { }
    }

    private void LogPass(Stopwatch sw)
    {
        var hooks = _cloakWatcher.Counters.Totals;
        var passDestroy = hooks.Destroy - _hooksAtLastPass.Destroy;
        var passCloaked = hooks.Cloaked - _hooksAtLastPass.Cloaked;
        var passUncloaked = hooks.Uncloaked - _hooksAtLastPass.Uncloaked;
        _hooksAtLastPass = hooks;

        var changes = HelperPollerDiagnostics.ChangeCount;
        if (changes != _switchChanges)
        {
            _switchChanges = changes;
            _everyPassWindow.Restart();
        }

        var everyPass = WindowSetPassStats.LogsEveryPass(_everyPassWindow.Elapsed);
        var slow = sw.ElapsedMilliseconds >= HelperPollerDiagnostics.SlowPassMs;
        _slowSinceRate |= slow;
        if (everyPass || slow)
        {
            var maxClass = _stats.MaxTicks > 0 ? ClassNameOf(new IntPtr(_stats.MaxHwnd)) : null;
            var detail = $"cached={_cloakCache.Count} "
                + _stats.Format(Stopwatch.Frequency, _cloakCache.Trickles, passDestroy, passCloaked, passUncloaked, maxClass);
            var targets = _stats.FormatFallbackTargets(Stopwatch.Frequency, ProcessNameOf);
            if (targets.Length > 0) detail += " " + targets;
            if (everyPass)
            {
                Nexus.Service.Platform.HelperLog.Write(
                    HelperPollerDiagnostics.FormatSlowPass(HelperPollerDiagnostics.WindowSet, sw.Elapsed.TotalMilliseconds, _enumerated, detail));
            }
            else if (HelperPollerDiagnostics.TryFormatSlowPass(
                HelperPollerDiagnostics.WindowSet, sw.Elapsed.TotalMilliseconds, _enumerated, out var line, detail))
            {
                Nexus.Service.Platform.HelperLog.Write(line);
            }
        }

        if (_hooksOn && _sinceHookRate.Elapsed >= TimeSpan.FromSeconds(60))
        {
            if (everyPass || _slowSinceRate)
            {
                Nexus.Service.Platform.HelperLog.Write(WindowSetPassStats.FormatHookRate(
                    _sinceHookRate.Elapsed.TotalSeconds,
                    hooks.Destroy - _hooksAtLastRate.Destroy,
                    hooks.Cloaked - _hooksAtLastRate.Cloaked,
                    hooks.Uncloaked - _hooksAtLastRate.Uncloaked));
            }
            _hooksAtLastRate = hooks;
            _slowSinceRate = false;
            _sinceHookRate.Restart();
        }
    }

    private static string ProcessNameOf(int pid)
    {
        if (pid <= 0) return "?";
        var path = ScreenTimePoller.TryGetExePath((uint)pid);
        var name = path is null ? "" : ScreenTimeProcessName.ProcessNameFromPath(path);
        if (name.Length > 0) return name;
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch
        {
            return "?";
        }
    }

    private static string? ClassNameOf(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        return GetClassNameW(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : null;
    }

    // The cloak cache's injected DWM read, timed for the pass line. The
    // windowset-dwm switch skips the RPC and reports not cloaked.
    private bool ReadCloak(long hwnd)
    {
        if (_skipDwm) return false;
        var t0 = Stopwatch.GetTimestamp();
        var cloaked = IsCloaked(new IntPtr(hwnd));
        var dt = Stopwatch.GetTimestamp() - t0;
        _stats.DwmTicks += dt;
        _stats.DwmCount++;
        _stats.Note("dwm", hwnd, dt);
        return cloaked;
    }

    private HashSet<int> SnapshotWindowedPids()
    {
        _stats.Reset();
        _skipDwm = HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.WindowSetDwm);
        _skipFallback = HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.WindowSetFallback);
        _eager = HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.WindowSetEager);
        _cloakCache.TrickleEnabled = !HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.WindowSetTrickle);
        _cloakCache.StoreReads = !_skipDwm;
        var skipEnum = HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.WindowSetEnum);
        _cloakCache.NoteSkippedPasses(skipEnum);
        if (skipEnum)
        {
            _enumerated = 0;
            return _lastSnapshot;
        }

        var pids = new HashSet<int>();
        var enumerated = 0;
        _cloakCache.BeginPass();

        // Computed once per poll, not per window: the bounding box of every
        // monitor, for the off-screen-window exclusion.
        var virtualLeft = GetSystemMetrics(SmXvirtualscreen);
        var virtualTop = GetSystemMetrics(SmYvirtualscreen);
        var virtualRight = virtualLeft + GetSystemMetrics(SmCxvirtualscreen);
        var virtualBottom = virtualTop + GetSystemMetrics(SmCyvirtualscreen);

        // Also once per poll: whatever the user has focused right now is a
        // real app window by definition, so it overrides the cloak/title
        // heuristics below (see WindowClassification.IsCountableWindow) -
        // unless it is the desktop or taskbar itself, which also take OS
        // foreground focus (clicking the desktop, Win+D, an empty taskbar
        // click) without being an app the user is running.
        var foregroundHwnd = GetForegroundWindow();
        if (IsShellChromeWindow(foregroundHwnd))
        {
            foregroundHwnd = IntPtr.Zero;
        }

        _pinnedEnumProc = (hwnd, _) =>
        {
            enumerated++;
            // Cheapest-rejecting reads first: an invisible non-foreground window
            // is rejected on IsWindowVisible alone (WindowClassification.PreClassify
            // is outcome-identical to IsCountableWindow). windowset-eager restores
            // the original read-everything order for an A/B.
            var isForegroundWindow = hwnd == foregroundHwnd;
            var eager = _eager || _diagEnabled;
            // The eager path times its four reads as one block (one Stopwatch pair)
            // so the A/B is not biased by per-call timing overhead. Per-call buckets
            // are lazy-path only, so an eager pass logs vis/owner/style/rect as 0x.
            var reads = new Reads(_stats, hwnd, virtualLeft, virtualTop, virtualRight, virtualBottom, !eager);
            if (eager)
            {
                var t0 = Stopwatch.GetTimestamp();
                reads.Owner();
                reads.IsToolWindow();
                reads.IsVisible();
                reads.HasOnScreenBounds();
                var dt = Stopwatch.GetTimestamp() - t0;
                _stats.CheapTicks += dt;
                _stats.Note("cheap", hwnd.ToInt64(), dt);
            }
            else
            {
                var pre = WindowClassification.PreClassify(ref reads, isForegroundWindow);
                if (pre != WindowClassification.PreResult.NeedsCloakAndTitle)
                {
                    if (pre == WindowClassification.PreResult.Accepted)
                    {
                        AddPid(hwnd, pids);
                    }
                    return true;
                }
            }
            var owner = reads.Owner();
            var isToolWindow = reads.IsToolWindow();
            var isVisible = reads.IsVisible();
            var hasOnScreenBounds = reads.HasOnScreenBounds();
            var rect = reads.RectValue;

            // DwmGetWindowAttribute is an RPC into dwm.exe, so cloak state comes from
            // WindowCloakCache. The title is read from the kernel-stored caption
            // (InternalGetWindowText, no message sent); only a window whose stored
            // caption is empty repeats the original GetWindowTextLength call, so
            // an empty-caption or UIPI-blocked window classifies exactly as before.
            // Both run only when IsCountableWindow would reach the terms they feed.
            var isCloaked = false;
            var coversMonitor = false;
            var titleLength = 0;
            var hasTitle = false;
            var titleReadError = 0;
            var titleBlockedByUipi = false;
            if (_diagEnabled
                || (owner == IntPtr.Zero && hasOnScreenBounds && !isForegroundWindow
                    && isVisible && !isToolWindow))
            {
                isCloaked = _cloakCache.IsCloaked(hwnd.ToInt64(), rect.Left, rect.Top, rect.Right, rect.Bottom);
                // Only load-bearing through IsCountableWindow's (!isCloaked ||
                // coversMonitor) check - skip the extra monitor lookup when
                // isCloaked is false and the value cannot change the outcome.
                coversMonitor = isCloaked &&
                    TryGetMonitorBounds(hwnd, out var monitorRect) &&
                    WindowClassification.CoversMonitor(
                        rect.Left, rect.Top, rect.Right, rect.Bottom,
                        monitorRect.Left, monitorRect.Top, monitorRect.Right, monitorRect.Bottom);
                var tTitle = Stopwatch.GetTimestamp();
                titleLength = InternalGetWindowText(hwnd, _titleBuffer, _titleBuffer.Length);
                var titleTicks = Stopwatch.GetTimestamp() - tTitle;
                _stats.TitleTicks += titleTicks;
                _stats.Note("title", hwnd.ToInt64(), titleTicks);
                if (titleLength == 0 && !_skipFallback)
                {
                    var tFallback = Stopwatch.GetTimestamp();
                    titleLength = GetWindowTextLength(hwnd);
                    // Must read immediately, before any other P/Invoke clobbers it.
                    titleReadError = titleLength == 0 ? Marshal.GetLastWin32Error() : 0;
                    titleBlockedByUipi = titleReadError == ErrorAccessDenied;
                    var fallbackTicks = Stopwatch.GetTimestamp() - tFallback;
                    _stats.FallbackTicks += fallbackTicks;
                    _stats.FallbackCount++;
                    _stats.Note("fallback", hwnd.ToInt64(), fallbackTicks);
                    if (_stats.WouldKeepFallback(fallbackTicks))
                    {
                        GetWindowThreadProcessId(hwnd, out var fbPid);
                        _stats.AddFallback(hwnd.ToInt64(), fallbackTicks, (int)fbPid, ClassNameOf(hwnd) ?? "?");
                    }
                }
                hasTitle = titleLength > 0;
            }

            var isCountable = WindowClassification.IsCountableWindow(
                isVisible, owner, isToolWindow, isCloaked, hasTitle, hasOnScreenBounds,
                coversMonitor, titleBlockedByUipi, isForegroundWindow);

            if (isCountable || _diagEnabled)
            {
                var tPid = Stopwatch.GetTimestamp();
                GetWindowThreadProcessId(hwnd, out var pid);
                _stats.AddCall(WindowSetPassStats.Call.Pid, hwnd.ToInt64(), Stopwatch.GetTimestamp() - tPid);
                if (isCountable && pid != 0)
                {
                    pids.Add((int)pid);
                }
                if (_diagEnabled)
                {
                    LogDiagnostic(
                        (int)pid, isVisible, owner, isToolWindow, isCloaked,
                        hasTitle, titleLength, titleReadError, hasOnScreenBounds,
                        coversMonitor, isForegroundWindow, isCountable);
                }
            }
            return true;
        };
        var tEnum = Stopwatch.GetTimestamp();
        EnumWindows(_pinnedEnumProc, IntPtr.Zero);
        _stats.EnumTicks = Stopwatch.GetTimestamp() - tEnum;
        _cloakCache.EndPass();
        _enumerated = enumerated;
        _lastSnapshot = pids;
        return pids;
    }

    private void AddPid(IntPtr hwnd, HashSet<int> pids)
    {
        var t = Stopwatch.GetTimestamp();
        GetWindowThreadProcessId(hwnd, out var pid);
        _stats.AddCall(WindowSetPassStats.Call.Pid, hwnd.ToInt64(), Stopwatch.GetTimestamp() - t);
        if (pid != 0) pids.Add((int)pid);
    }

    // One window's cheap attribute reads, cached so the eager order and the lazy
    // order share one implementation. Each read is timed into its own sub-bucket
    // only when timed (the lazy path).
    private struct Reads : WindowClassification.IWindowReads
    {
        private readonly WindowSetPassStats _stats;
        private readonly bool _timed;
        private readonly IntPtr _hwnd;
        private readonly int _vl, _vt, _vr, _vb;
        private IntPtr _owner;
        private bool _hasOwner, _hasStyle, _hasVis, _hasBounds;
        private bool _tool, _visible, _onScreen;
        private Rect _rect;

        public Reads(WindowSetPassStats stats, IntPtr hwnd, int vl, int vt, int vr, int vb, bool timed)
        {
            _timed = timed;
            _stats = stats; _hwnd = hwnd; _vl = vl; _vt = vt; _vr = vr; _vb = vb;
            _owner = IntPtr.Zero; _hasOwner = _hasStyle = _hasVis = _hasBounds = false;
            _tool = _visible = _onScreen = false;
            _rect = default;
        }

        public Rect RectValue => _rect;

        public IntPtr Owner()
        {
            if (_hasOwner) return _owner;
            var t = _timed ? Stopwatch.GetTimestamp() : 0;
            _owner = GetWindow(_hwnd, GwOwner);
            if (_timed)
            {
                _stats.AddCall(WindowSetPassStats.Call.Owner, _hwnd.ToInt64(), Stopwatch.GetTimestamp() - t);
            }
            _hasOwner = true;
            return _owner;
        }

        public bool IsToolWindow()
        {
            if (_hasStyle) return _tool;
            var t = _timed ? Stopwatch.GetTimestamp() : 0;
            _tool = (GetWindowLong(_hwnd, GwlExstyle) & WsExToolwindow) != 0;
            if (_timed)
            {
                _stats.AddCall(WindowSetPassStats.Call.Style, _hwnd.ToInt64(), Stopwatch.GetTimestamp() - t);
            }
            _hasStyle = true;
            return _tool;
        }

        public bool IsVisible()
        {
            if (_hasVis) return _visible;
            var t = _timed ? Stopwatch.GetTimestamp() : 0;
            _visible = IsWindowVisible(_hwnd);
            if (_timed)
            {
                _stats.AddCall(WindowSetPassStats.Call.Vis, _hwnd.ToInt64(), Stopwatch.GetTimestamp() - t);
            }
            _hasVis = true;
            return _visible;
        }

        public bool HasOnScreenBounds()
        {
            if (_hasBounds) return _onScreen;
            var t = _timed ? Stopwatch.GetTimestamp() : 0;
            _onScreen = GetWindowRect(_hwnd, out _rect) &&
                WindowClassification.HasOnScreenBounds(
                    _rect.Left, _rect.Top, _rect.Right, _rect.Bottom, _vl, _vt, _vr, _vb);
            if (_timed)
            {
                _stats.AddCall(WindowSetPassStats.Call.Rect, _hwnd.ToInt64(), Stopwatch.GetTimestamp() - t);
            }
            _hasBounds = true;
            return _onScreen;
        }
    }

    // DWMWA_CLOAKED reports non-zero for a window Explorer keeps alive but
    // never shows (background UWP frames, DWM-hidden helper windows) -
    // IsWindowVisible alone still reports these as visible.
    private static bool IsCloaked(IntPtr hwnd)
    {
        var hr = DwmGetWindowAttribute(hwnd, DwmwaCloaked, out var cloaked, sizeof(int));
        return hr == 0 && cloaked != 0;
    }

    // Delegates the class-name match to WindowClassification.IsShellChromeClassName
    // (platform-neutral, unit tested) - this method only extracts the class
    // name via Win32.
    private static bool IsShellChromeWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }
        var sb = new StringBuilder(64);
        if (GetClassNameW(hwnd, sb, sb.Capacity) <= 0)
        {
            return false;
        }
        return WindowClassification.IsShellChromeClassName(sb.ToString());
    }

    // A cloaked window that fully covers its own monitor is an exclusive-
    // fullscreen app (DWM cloaks those too), not a hidden background window.
    private static bool TryGetMonitorBounds(IntPtr hwnd, out Rect monitorRect)
    {
        var hMonitor = MonitorFromWindow(hwnd, MonitorDefaulttonearest);
        if (hMonitor == IntPtr.Zero)
        {
            monitorRect = default;
            return false;
        }
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(hMonitor, ref info))
        {
            monitorRect = default;
            return false;
        }
        monitorRect = info.Monitor;
        return true;
    }

    private static void LogDiagnostic(
        int pid,
        bool isVisible,
        IntPtr owner,
        bool isToolWindow,
        bool isCloaked,
        bool hasTitle,
        int titleLength,
        int titleReadError,
        bool hasOnScreenBounds,
        bool coversMonitor,
        bool isForegroundWindow,
        bool isCountable)
    {
        var processName = "?";
        try
        {
            using var process = Process.GetProcessById(pid);
            processName = process.ProcessName;
        }
        catch
        {
            // Process exited, or its name is inaccessible, between
            // GetWindowThreadProcessId and this lookup - keep the placeholder.
        }
        // ServiceLog is a no-op in this process: the helper short-circuits in
        // CommandLineEntry.TryEarlyExit, long before Program.cs initializes it.
        Nexus.Service.Platform.HelperLog.Write(WindowDiagnostics.FormatLine(
            pid, processName, isVisible, owner != IntPtr.Zero, isToolWindow, isCloaked,
            hasTitle, titleLength, titleReadError, hasOnScreenBounds, coversMonitor, isForegroundWindow, isCountable));
    }

    public void Dispose()
    {
        _timer.Dispose();
        SyncHooks(active: false);
    }

    private const uint GwOwner = 4;
    private const int GwlExstyle = -20;
    private const int WsExToolwindow = 0x00000080;
    private const int DwmwaCloaked = 14;
    private const int ErrorAccessDenied = 5;
    private const int SmXvirtualscreen = 76;
    private const int SmYvirtualscreen = 77;
    private const int SmCxvirtualscreen = 78;
    private const int SmCyvirtualscreen = 79;
    private const uint MonitorDefaulttonearest = 2;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor;
        public Rect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    // Only the poll thread calls this, one pass at a time, so one buffer is safe.
    private readonly char[] _titleBuffer = new char[256];

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int InternalGetWindowText(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);

    // SetLastError so the error read right after a 0 result is this call's outcome.
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);
}
#endif
