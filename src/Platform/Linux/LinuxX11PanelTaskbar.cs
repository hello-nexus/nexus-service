using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// Keeps a panel kiosk out of the taskbar and pager on X11, as WS_EX_TOOLWINDOW does on
/// Windows. A mapped window's state belongs to the window manager, so it is asked for with the
/// EWMH client message and read back. On KDE the KWin script does the same for
/// the Y70, also under Wayland; under X11 both run.
///
/// The window is found by process ancestry, with the client pid the X server reports: a
/// Flatpak browser's _NET_WM_PID is a pid of its own sandbox, and only the Y70 kiosk is given
/// a window class of its own. Only the kiosk's first window is changed, so a window the
/// panel opens later keeps its taskbar entry.
///
/// Runs as a one-shot of this binary in the user's session: the daemon keeps the session's X
/// credentials out of its own environment, and a lost X connection makes Xlib exit the process.
/// </summary>
internal static class LinuxX11PanelTaskbar
{
    internal const string Flag = "--x11-panel-skip-taskbar";

    // Covers a login where the browser is slow to start or the window manager comes up after it.
    private const int WaitMs = 60_000;
    private const int PollMs = 100;
    private const int MaxPropertyLongs = 4096;

    /// <summary>Starts the one-shot for a kiosk that was just spawned; null when the session is not X11 or it could not start. Dispose to stop.</summary>
    internal static IDisposable? Start(int kioskPid)
    {
        if (!IsX11(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"), LinuxSession.SessionDisplay, Environment.GetEnvironmentVariable("DISPLAY")))
            return null;
        try
        {
            var (file, args) = LinuxSession.WrapSpawnAsSessionUser(
                Environment.ProcessPath ?? throw new InvalidOperationException("the path of this program is unknown"),
                Arguments(kioskPid));
            var psi = new ProcessStartInfo { FileName = file };
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            LinuxSession.ApplySessionDisplayEnv(psi);
            return Launch(psi, Console.Error.WriteLine);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[panel-kiosk] pid {kioskPid} stays in the taskbar: {ex.Message}");
            return null;
        }
    }

    internal static List<string> Arguments(int kioskPid) => [Flag, kioskPid.ToString(CultureInfo.InvariantCulture)];

    // XWayland sets DISPLAY too, so a Wayland display rules X11 out. A --user install inherits DISPLAY instead of adopting a session.
    internal static bool IsX11(string? waylandDisplay, string? sessionDisplay, string? display)
        => string.IsNullOrEmpty(waylandDisplay) && !(string.IsNullOrEmpty(sessionDisplay) && string.IsNullOrEmpty(display));

    /// <summary>Runs the one-shot with its stderr relayed to <paramref name="log"/>, so it reaches the service log and not only the journal.</summary>
    internal static IDisposable? Launch(ProcessStartInfo psi, Action<string> log)
    {
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        var proc = Process.Start(psi);
        if (proc is null)
            return null;
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                log(e.Data);
        };
        // Nothing on stdout is needed; it is drained so that a full pipe cannot block the child.
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        return new Handle(proc);
    }

    private sealed class Handle(Process proc) : IDisposable
    {
        public void Dispose()
        {
            try { if (!proc.HasExited) proc.Kill(); }
            catch { }
            finally { proc.Dispose(); }
        }
    }

    /// <summary>The one-shot itself: <c>Flag &lt;kiosk pid&gt;</c>.</summary>
    internal static int Run(string[] args)
    {
        if (args.Length != 2 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var kioskPid))
            return 1;
        string failure;
        try
        {
            failure = SkipTaskbar(kioskPid) ?? "";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // The runtime's own message is many lines long.
            failure = "libX11.so.6 or libXRes.so.1 is missing or too old";
        }
        Console.Error.WriteLine(failure.Length == 0
            ? $"[panel-kiosk] pid {kioskPid} is out of the taskbar and pager"
            : $"[panel-kiosk] pid {kioskPid} stays in the taskbar: {failure}");
        return failure.Length == 0 ? 0 : 1;
    }

    /// <summary>Null once the window manager has taken the kiosk window out of the taskbar and pager, else why it did not.</summary>
    private static string? SkipTaskbar(int kioskPid)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero)
            return "cannot open the X display";
        // Any window can close while it is being read; the default handler exits the process for that.
        XSetErrorHandler(IgnoreXError);
        if (XResQueryExtension(display, out _, out _) == 0)
            return "the X server has no X-Resource extension to identify windows with";

        var root = XDefaultRootWindow(display);
        var clientList = XInternAtom(display, "_NET_CLIENT_LIST", 0);
        var state = XInternAtom(display, "_NET_WM_STATE", 0);
        var skipTaskbar = XInternAtom(display, "_NET_WM_STATE_SKIP_TASKBAR", 0);
        var skipPager = XInternAtom(display, "_NET_WM_STATE_SKIP_PAGER", 0);
        var found = false;
        var deadline = Environment.TickCount64 + WaitMs;
        while (Environment.TickCount64 < deadline)
        {
            if (FindKiosk(ReadLongs(display, root, clientList), w => ClientPid(display, w), kioskPid, KioskPidOwnership.ReadParentPid) is { } window)
            {
                found = true;
                var states = ReadLongs(display, window, state);
                if (HasBoth(states, skipTaskbar, skipPager))
                {
                    XCloseDisplay(display);
                    return null;
                }
                // Repeated until it shows: a window manager that is starting or being replaced loses the message.
                var message = AddStates(window, state, skipTaskbar, skipPager);
                XSendEvent(display, root, 0, SubstructureNotifyMask | SubstructureRedirectMask, ref message);
                XFlush(display);
            }
            Thread.Sleep(PollMs);
        }
        XCloseDisplay(display);
        return found ? "the window manager did not apply the change" : "no window of its process was found in the window manager's list";
    }

    /// <summary>The kiosk's first window: <paramref name="windows"/> is _NET_CLIENT_LIST, oldest first.</summary>
    internal static nint? FindKiosk(IReadOnlyList<nint> windows, Func<nint, int> pidOf, int kioskPid, Func<int, int?> parentOf)
    {
        foreach (var window in windows)
        {
            if (KioskPidOwnership.Decide(pidOf(window), kioskPid, parentOf) == KioskPidOwnership.Verdict.Ours)
                return window;
        }
        return null;
    }

    internal static bool HasBoth(nint[] states, nint first, nint second)
        => Array.IndexOf(states, first) >= 0 && Array.IndexOf(states, second) >= 0;

    internal static ClientMessage AddStates(nint window, nint stateAtom, nint first, nint second) => new()
    {
        Type = ClientMessageType,
        Window = window,
        MessageType = stateAtom,
        Format = 32,
        Action = NetWmStateAdd,
        First = first,
        Second = second,
        Source = SourceApplication,
    };

    /// <summary>A format 32 property, which Xlib hands over as native longs; empty when it is absent or the window is gone.</summary>
    private static nint[] ReadLongs(IntPtr display, nint window, nint property)
    {
        if (XGetWindowProperty(display, window, property, 0, MaxPropertyLongs, 0, 0,
                out _, out var format, out var count, out _, out var data) != 0 || data == IntPtr.Zero)
        {
            return [];
        }
        var values = new nint[format == 32 ? (int)count : 0];
        Marshal.Copy(data, values, 0, values.Length);
        XFree(data);
        return values;
    }

    /// <summary>The host pid of the process that owns a window, or 0 or less when the server does not know it.</summary>
    private static int ClientPid(IntPtr display, nint window)
    {
        var spec = new ClientIdSpec { Client = window, Mask = ClientIdPidMask };
        if (XResQueryClientIds(display, 1, ref spec, out var count, out var ids) != 0 || ids == IntPtr.Zero)
            return 0;
        var pid = count > 0 ? XResGetClientPid(ids) : 0;
        XResClientIdsDestroy(count, ids);
        return pid;
    }

    private const int ClientMessageType = 33;
    private const int NetWmStateAdd = 1;
    private const int SourceApplication = 1;
    private const nint SubstructureNotifyMask = 1 << 19;
    private const nint SubstructureRedirectMask = 1 << 20;
    private const uint ClientIdPidMask = 1 << 1;

    // Kept referenced for as long as Xlib may call it.
    private static readonly XErrorHandler IgnoreXError = static (_, _) => 0;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XErrorHandler(IntPtr display, IntPtr error);

    /// <summary>XClientMessageEvent, padded to the 64-bit XEvent union that XSendEvent reads.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    internal struct ClientMessage
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public IntPtr Display;
        public nint Window;
        public nint MessageType;
        public int Format;
        public nint Action;
        public nint First;
        public nint Second;
        public nint Source;
        public nint Unused;
    }

    /// <summary>XResClientIdSpec.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ClientIdSpec
    {
        public nint Client;
        public uint Mask;
    }

    [DllImport("libX11.so.6")]
    private static extern IntPtr XOpenDisplay(IntPtr name);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XSetErrorHandler(XErrorHandler handler);

    [DllImport("libX11.so.6")]
    private static extern nint XDefaultRootWindow(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern nint XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int onlyIfExists);

    [DllImport("libX11.so.6")]
    private static extern int XGetWindowProperty(
        IntPtr display, nint window, nint property, nint offset, nint length, int delete, nint requestedType,
        out nint actualType, out int actualFormat, out nint itemCount, out nint bytesAfter, out IntPtr data);

    [DllImport("libX11.so.6")]
    private static extern int XSendEvent(IntPtr display, nint window, int propagate, nint eventMask, ref ClientMessage message);

    [DllImport("libX11.so.6")]
    private static extern int XFlush(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern int XFree(IntPtr data);

    [DllImport("libXRes.so.1")]
    private static extern int XResQueryExtension(IntPtr display, out int eventBase, out int errorBase);

    [DllImport("libXRes.so.1")]
    private static extern int XResQueryClientIds(IntPtr display, nint specCount, ref ClientIdSpec specs, out nint idCount, out IntPtr ids);

    [DllImport("libXRes.so.1")]
    private static extern int XResGetClientPid(IntPtr id);

    [DllImport("libXRes.so.1")]
    private static extern void XResClientIdsDestroy(nint idCount, IntPtr ids);
}
