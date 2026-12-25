using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// Keeps a touch on the Y70 kiosk from taking keyboard focus off the app in use,
/// as WS_EX_NOACTIVATE does on Windows. Chromium asks the window manager to
/// activate its window on every touch. A window with the input hint off and
/// WM_TAKE_FOCUS listed (ICCCM "globally active") leaves the focus undisturbed;
/// the hint alone still takes it off the other window (observed on Muffin 6.4).
///
/// The Windows kiosk lifts WS_EX_NOACTIVATE while a text field is open; this is
/// permanent for the window, so text fields nexus-web shows on the Y70 (such as
/// Home Assistant setup) have to be filled in from the dashboard. The window is
/// found by WM_CLASS, so a Flatpak browser, which reports its own app id instead,
/// is not covered.
///
/// Runs as a one-shot of this binary in the user's session: the daemon keeps the
/// session's X credentials out of its own environment, and a lost X connection
/// makes Xlib exit the process.
/// </summary>
internal static class LinuxX11KioskFocus
{
    internal const string Flag = "--x11-panel-no-focus";

    private const int WindowWaitMs = 20_000;
    private const int WindowPollMs = 100;
    private const int InputHint = 1;
    private const int MaxClientListLongs = 4096;

    // Kept referenced for as long as Xlib may call it.
    private static readonly XErrorHandler OnXError = (_, _) =>
    {
        _xError = true;
        return 0;
    };
    private static bool _xError;

    /// <summary>What <see cref="Flag"/> runs; tests replace it, since the real one waits for a window.</summary>
    internal static Func<int> OneShot { get; set; } = Run;

    /// <summary>
    /// Starts the one-shot, which waits up to 20 s for the kiosk window. If none appears,
    /// touches take focus until the kiosk is reopened.
    /// </summary>
    internal static void Start()
    {
        try
        {
            if (Environment.ProcessPath is not { Length: > 0 } self)
                return;
            var (file, args) = LinuxSession.WrapSpawnAsSessionUser(self, new List<string> { Flag });
            var psi = new ProcessStartInfo { FileName = file, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            LinuxSession.ApplySessionDisplayEnv(psi);
            using var proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[panel-kiosk] focus guard failed to start: {ex.Message}");
        }
    }

    internal static int Run()
    {
        try
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero)
            {
                Console.Error.WriteLine("[panel-kiosk] focus guard: cannot open the X display");
                return 1;
            }
            // Any window can close while it is being read; the default handler exits the process for that.
            XSetErrorHandler(OnXError);
            var deadline = Environment.TickCount64 + WindowWaitMs;
            while (Environment.TickCount64 < deadline)
            {
                if (FindKiosk(display) is { } window && RefuseFocus(display, window))
                {
                    XCloseDisplay(display);
                    Console.Error.WriteLine("[panel-kiosk] Y70 kiosk no longer takes keyboard focus");
                    return 0;
                }
                Thread.Sleep(WindowPollMs);
            }
            XCloseDisplay(display);
            Console.Error.WriteLine($"[panel-kiosk] focus guard: found no window of class {LinuxKWinPanelPlacement.PanelClass} to set up; touches take keyboard focus");
            return 1;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Console.Error.WriteLine($"[panel-kiosk] focus guard unavailable: {ex.Message}");
            return 1;
        }
    }

    private static nint? FindKiosk(IntPtr display)
    {
        var clientList = XInternAtom(display, "_NET_CLIENT_LIST", false);
        if (XGetWindowProperty(display, XDefaultRootWindow(display), clientList, 0, MaxClientListLongs, false, 0,
                out _, out var format, out var count, out _, out var data) != 0 || data == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            // Format 32 properties arrive as native longs.
            for (var i = 0; format == 32 && i < (int)count; i++)
            {
                var window = Marshal.ReadIntPtr(data, i * IntPtr.Size);
                if (IsKiosk(display, window))
                    return window;
            }
            return null;
        }
        finally
        {
            XFree(data);
        }
    }

    private static bool IsKiosk(IntPtr display, nint window)
    {
        if (XGetClassHint(display, window, out var hint) == 0)
            return false;
        var match = string.Equals(Marshal.PtrToStringUTF8(hint.Class), LinuxKWinPanelPlacement.PanelClass, StringComparison.Ordinal);
        if (hint.Name != IntPtr.Zero) XFree(hint.Name);
        if (hint.Class != IntPtr.Zero) XFree(hint.Class);
        return match;
    }

    /// <summary>False when the window went away before the change took.</summary>
    private static bool RefuseFocus(IntPtr display, nint window)
    {
        XSync(display, false);
        _xError = false;
        // Protocols first: with the hint alone a touch would leave nothing focused.
        var takeFocus = XInternAtom(display, "WM_TAKE_FOCUS", false);
        var protocols = new List<nint>();
        if (XGetWMProtocols(display, window, out var list, out var count) != 0 && list != IntPtr.Zero)
        {
            for (var i = 0; i < count; i++)
                protocols.Add(Marshal.ReadIntPtr(list, i * IntPtr.Size));
            XFree(list);
        }
        if (!protocols.Contains(takeFocus))
        {
            protocols.Add(takeFocus);
            XSetWMProtocols(display, window, protocols.ToArray(), protocols.Count);
        }

        var hints = default(WmHints);
        var existing = XGetWMHints(display, window);
        if (existing != IntPtr.Zero)
        {
            hints = Marshal.PtrToStructure<WmHints>(existing);
            XFree(existing);
        }
        hints.Flags |= InputHint;
        hints.Input = 0;
        XSetWMHints(display, window, ref hints);
        XSync(display, false);
        return !_xError;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XErrorHandler(IntPtr display, IntPtr error);

    [StructLayout(LayoutKind.Sequential)]
    private struct ClassHint
    {
        public IntPtr Name;
        public IntPtr Class;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WmHints
    {
        public nint Flags;
        public int Input;
        public int InitialState;
        public nint IconPixmap;
        public nint IconWindow;
        public int IconX;
        public int IconY;
        public nint IconMask;
        public nint WindowGroup;
    }

    [DllImport("libX11.so.6")]
    private static extern IntPtr XOpenDisplay(IntPtr name);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XSetErrorHandler(XErrorHandler handler);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern int XFree(IntPtr data);

    [DllImport("libX11.so.6")]
    private static extern int XSync(IntPtr display, bool discard);

    [DllImport("libX11.so.6")]
    private static extern nint XDefaultRootWindow(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern nint XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, bool onlyIfExists);

    [DllImport("libX11.so.6")]
    private static extern int XGetWindowProperty(
        IntPtr display, nint window, nint property, nint offset, nint length, bool delete, nint requestedType,
        out nint actualType, out int actualFormat, out nint itemCount, out nint bytesAfter, out IntPtr data);

    [DllImport("libX11.so.6")]
    private static extern int XGetClassHint(IntPtr display, nint window, out ClassHint hint);

    [DllImport("libX11.so.6")]
    private static extern int XGetWMProtocols(IntPtr display, nint window, out IntPtr protocols, out int count);

    [DllImport("libX11.so.6")]
    private static extern int XSetWMProtocols(IntPtr display, nint window, nint[] protocols, int count);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XGetWMHints(IntPtr display, nint window);

    [DllImport("libX11.so.6")]
    private static extern int XSetWMHints(IntPtr display, nint window, ref WmHints hints);
}
