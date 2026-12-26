using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// Holds panel kiosks back after an X11 login until the desktop is ready: a window
/// manager runs and the monitor layout has stopped changing. logind reports the
/// session before the desktop applies the user's own layout, and a kiosk is positioned
/// only once, when its browser starts, so one opened in between can end up where no
/// monitor is.
///
/// Opens once per service run and stays open. Always open on Wayland, where the
/// compositor places the window.
/// </summary>
internal sealed class LinuxX11DesktopGate : IDisposable
{
    internal enum WindowManager
    {
        Missing,
        Running,
        /// <summary>xprop is not installed, so nothing can tell.</summary>
        Unknown,
    }

    /// <summary>One look at the desktop. <paramref name="Layout"/> is null when this query failed; <paramref name="Manager"/> was then not checked.</summary>
    internal readonly record struct Sample(bool HasXrandr, string? Layout, WindowManager Manager);

    internal const int PollMs = 500;
    /// <summary>How long the layout must stay the same once a window manager runs.</summary>
    internal const int QuietMs = 2_000;
    /// <summary>The same without xprop. The login screen's layout is stable too, so this has to outlast a desktop that is slow to start.</summary>
    internal const int QuietWithoutManagerMs = 10_000;
    /// <summary>Counted from the start of the session, or of the service when that is unknown: a kiosk in the wrong place beats none, and a session older than this is not starting up.</summary>
    internal const int LimitMs = 60_000;
    private const int ToolTimeoutMs = 5_000;

    private readonly Action _opened;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lock = new();
    private volatile bool _open;
    private Task? _wait;
    /// <summary>Why the last xrandr query failed.</summary>
    private string? _xrandrError;

    internal Func<bool> IsX11 { get; init; } = SessionIsX11;
    internal Func<long?> SessionStartMs { get; init; } = () => LinuxSession.SessionStartMs;
    /// <summary>On logind's monotonic clock, as <see cref="SessionStartMs"/> is.</summary>
    internal Func<long> NowMs { get; init; } = () => (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;
    internal long CreatedMs { get; init; } = (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;
    internal Func<int, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    internal Func<Sample> Look { get; init; }

    /// <param name="opened">Runs once, on a pool thread, if a caller was turned away and the gate then opened.</param>
    public LinuxX11DesktopGate(Action opened)
    {
        _opened = opened;
        Look = LookAtDesktop;
    }

    /// <summary>The running wait, for tests.</summary>
    internal Task? Waiting { get { lock (_lock) return _wait; } }

    /// <summary>True when a kiosk may open now. Otherwise starts the wait and returns at once.</summary>
    public bool IsOpen()
    {
        if (_open || !IsX11())
            return true;
        lock (_lock)
        {
            if (_open)
                return true;
            if (_wait is not null || _stop.IsCancellationRequested)
                return false;
            var now = NowMs();
            // A --user install inherits its session and does not know its age; it starts with it at a login.
            var deadline = (SessionStartMs() ?? CreatedMs) + LimitMs;
            if (now >= deadline)
            {
                _open = true;
                return true;
            }
            Console.Error.WriteLine("[panel-kiosk] waiting for the X11 desktop to finish starting before opening kiosks");
            _wait = Task.Run(() => WaitAsync(now, deadline));
            return false;
        }
    }

    private async Task WaitAsync(long started, long deadline)
    {
        try
        {
            var reason = await UntilReadyAsync(deadline).ConfigureAwait(false);
            Console.Error.WriteLine($"[panel-kiosk] {reason} after {(NowMs() - started) / 1000.0:0.0} s; opening kiosks");
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[panel-kiosk] waiting for the X11 desktop failed, opening kiosks: {ex}");
        }
        _open = true;
        try { _opened(); }
        catch (Exception ex) { Console.Error.WriteLine($"[panel-kiosk] opening kiosks failed: {ex}"); }
    }

    private async Task<string> UntilReadyAsync(long deadline)
    {
        Sample? last = null;
        long quietSince = 0;
        while (true)
        {
            _stop.Token.ThrowIfCancellationRequested();
            // Quiet runs from the end of one look to the start of another: X stalls while it
            // changes modes, and a look stuck there still reports the layout from before.
            var asked = NowMs();
            var sample = Look();
            if (!sample.HasXrandr)
                return "no xrandr to follow the monitor layout with";
            // Also restarts when the window manager appears: the user's layout is applied around then or later.
            if (sample != last)
            {
                last = sample;
                quietSince = NowMs();
            }
            var quiet = sample.Manager == WindowManager.Unknown ? QuietWithoutManagerMs : QuietMs;
            if (sample is { Layout: not null, Manager: not WindowManager.Missing } && asked - quietSince >= quiet)
            {
                return sample.Manager == WindowManager.Unknown
                    ? "X11 desktop ready (no xprop to look for a window manager with, so it took longer)"
                    : "X11 desktop ready";
            }
            if (NowMs() >= deadline)
                return $"X11 desktop still not ready ({Unmet(sample)})";
            await Delay(PollMs, _stop.Token).ConfigureAwait(false);
        }
    }

    private string Unmet(Sample sample) => sample switch
    {
        { Layout: null } => $"xrandr failed: {_xrandrError}",
        { Manager: WindowManager.Missing } => "no window manager seen",
        _ => "the monitor layout has not settled",
    };

    private static bool SessionIsX11()
        => IsX11Session(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"), LinuxSession.SessionDisplay, Environment.GetEnvironmentVariable("DISPLAY"));

    // XWayland sets DISPLAY too, so a Wayland display rules X11 out.
    internal static bool IsX11Session(string? waylandDisplay, string? sessionDisplay, string? display)
        => string.IsNullOrEmpty(waylandDisplay) && (sessionDisplay is not null || !string.IsNullOrEmpty(display));

    private Sample LookAtDesktop()
    {
        // --current: a plain query probes every connector, which is slow while the desktop is busy.
        var (found, layout, error) = Run("xrandr", "--current");
        _xrandrError = error;
        // Without a layout this look cannot count, and on a hung X server xprop would only add its own timeout.
        return new Sample(found, layout, layout is null ? WindowManager.Missing : FindWindowManager(args =>
        {
            var (hasXprop, output, _) = Run("xprop", args);
            return (hasXprop, output);
        }));
    }

    /// <summary>
    /// EWMH: the root window names a window of the window manager, and that window names
    /// itself. Without the second half, what a login screen on the same X server left
    /// behind would pass for a running one.
    /// </summary>
    internal static WindowManager FindWindowManager(Func<string[], (bool Found, string? Output)> xprop)
    {
        const string property = "_NET_SUPPORTING_WM_CHECK";
        var (found, root) = xprop(["-root", property]);
        if (!found)
            return WindowManager.Unknown;
        if (WindowId(root) is not { } window)
            return WindowManager.Missing;
        return WindowId(xprop(["-id", window, property]).Output) == window ? WindowManager.Running : WindowManager.Missing;
    }

    // "_NET_SUPPORTING_WM_CHECK(WINDOW): window id # 0x3200006"
    private static string? WindowId(string? output)
    {
        var hash = output?.LastIndexOf('#') ?? -1;
        if (hash < 0)
            return null;
        var id = output![(hash + 1)..].Trim();
        return id.StartsWith("0x", StringComparison.Ordinal) && id != "0x0" ? id : null;
    }

    /// <summary>Runs an X11 tool as the session user. Output is null when it failed, and Error then says why; Found is false when it is not installed.</summary>
    internal static (bool Found, string? Output, string? Error) Run(string tool, params string[] toolArgs)
    {
        // What setpriv exits with when it cannot find the wrapped tool.
        const int commandNotFound = 127;
        try
        {
            var (file, args) = LinuxSession.WrapSpawnAsSessionUser(tool, new List<string>(toolArgs));
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            LinuxSession.ApplySessionDisplayEnv(psi);
            using var proc = Process.Start(psi);
            if (proc is null)
                return (true, null, "it did not start");
            // Both read concurrently, so neither a full pipe nor a hung child blocks the bounded wait.
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(ToolTimeoutMs) || !stdout.Wait(ToolTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (true, null, "it did not finish in time");
            }
            if (proc.ExitCode == 0)
                return (true, stdout.Result, null);
            var said = stderr.Wait(ToolTimeoutMs) ? stderr.Result.Trim().Split('\n')[0] : "";
            return (proc.ExitCode != commandNotFound, null, $"exit code {proc.ExitCode} {said}".TrimEnd());
        }
        catch (Win32Exception ex)
        {
            // No setpriv in between, as in a --user install. Any other error than "no such file" can pass.
            const int noSuchFile = 2;
            return (ex.NativeErrorCode != noSuchFile, null, ex.Message);
        }
    }

    public void Dispose() => _stop.Cancel();
}
