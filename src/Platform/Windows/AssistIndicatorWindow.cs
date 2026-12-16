#if WINDOWS
using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Nexus.Service.Helper.Domains;
using Nexus.Service.Localization;

namespace Nexus.Service.Platform.Windows;

/// <summary>
/// Always-visible topmost native Win32 indicator bar shown in the interactive user's
/// session while a Nexus Assist session is active (PLAN Section 4.8).
/// Stays visible when the dashboard is minimized or closed, cannot be hidden by the brand
/// app, displays the brand name, rep name, viewing/reconnecting/export status, elapsed and
/// remaining time, and provides an End session button that routes through the same
/// coordinator path as the customer End route.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class AssistIndicatorWindow
{
    private const string ClassName = "NexusAssistIndicatorBar";
    private const int LogicalWidth = 480;
    private const int LogicalHeight = 48;
    private const int TopMargin = 10;
    private const int ErrorClassAlreadyExists = 1410;

    private const int IdEndSession = 2001;
    private const ulong TickTimerId = 1;

    private const int ExStyleTopmostTool = 0x00000008 | 0x00000080 | 0x08000000; // WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
    private const int StylePopup = unchecked((int)0x80000000);
    private const int StyleChildVisible = 0x50000000;
    private const int SwShowNoActivate = 4;
    private const int CursorArrow = 32512;
    private const int LogPixelsX = 88;
    private const int DefaultCharset = 1;
    private const uint ClearTypeQuality = 5;
    private const int TransparentBk = 1;
    private const uint DtLeftVCenterSingleEllipsis = 0x0000 | 0x0004 | 0x0020 | 0x0800 | 0x8000;

    private const uint WmDestroy = 0x0002;
    private const uint WmPaint = 0x000F;
    private const uint WmClose = 0x0010;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmSetFont = 0x0030;
    private const uint WmCommand = 0x0111;
    private const uint WmTimer = 0x0113;
    private const uint WmUser = 0x0400;
    private const uint WmUpdateState = WmUser + 201;
    private const uint WmHideAndDestroy = WmUser + 202;

    private const int SmCxScreen = 0;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSizeNoMoveNoActivate = 0x0001 | 0x0002 | 0x0010;

    private static uint Rgb(int r, int g, int b) => (uint)(r | (g << 8) | (b << 16));
    private static readonly uint BgColor = Rgb(0x1B, 0x24, 0x32);
    private static readonly uint BorderColor = Rgb(0x3B, 0x82, 0xF6);
    private static readonly uint DotColor = Rgb(0x3B, 0x82, 0xF6);
    private static readonly uint FrozenDotColor = Rgb(0xF5, 0x9E, 0x0B);
    private static readonly uint TitleColor = Rgb(0xF5, 0xF7, 0xFA);
    private static readonly uint TimeColor = Rgb(0xA3, 0xB8, 0xCC);

    private static readonly object s_gate = new();
    private static Thread? s_thread;
    private static IntPtr s_hwnd;
    private static bool s_classRegistered;
    private static AssistIndicatorStatePayload? s_state;
    private static long s_stateReceivedTickMs;
    private static Action<string>? s_onEndSession;

    // Window-thread-only GDI resources
    private static int s_dpi = 96;
    private static IntPtr s_titleFont;
    private static IntPtr s_timeFont;
    private static IntPtr s_endBtn;

    /// <summary>Updates the indicator bar state, showing it when active and hiding it when inactive.</summary>
    public static void Update(AssistIndicatorStatePayload payload, Action<string> onEndSession)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(onEndSession);

        if (!payload.Active)
        {
            Hide();
            return;
        }

        IntPtr existingHwnd;
        lock (s_gate)
        {
            s_state = payload;
            s_stateReceivedTickMs = Environment.TickCount64;
            s_onEndSession = onEndSession;
            existingHwnd = s_hwnd;
            if (s_thread is null)
            {
                s_thread = new Thread(RunWindow)
                {
                    IsBackground = true,
                    Name = "NexusAssistIndicator",
                };
                s_thread.SetApartmentState(ApartmentState.STA);
                s_thread.Start();
                return;
            }
        }

        if (existingHwnd != IntPtr.Zero)
        {
            PostMessageW(existingHwnd, WmUpdateState, IntPtr.Zero, IntPtr.Zero);
        }
    }

    /// <summary>Hides and destroys the indicator bar (called only when the session ends or pipe drops).</summary>
    public static void Hide()
    {
        IntPtr hwnd;
        lock (s_gate)
        {
            s_state = null;
            hwnd = s_hwnd;
        }
        if (hwnd != IntPtr.Zero)
        {
            PostMessageW(hwnd, WmHideAndDestroy, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private static unsafe void RunWindow()
    {
        try
        {
            var hdc = GetDC(IntPtr.Zero);
            s_dpi = hdc != IntPtr.Zero ? Math.Max(96, GetDeviceCaps(hdc, LogPixelsX)) : 96;
            if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);

            var inst = GetModuleHandleW(null);
            EnsureClassRegistered(inst);

            s_titleFont = MakeFont(12, 600);
            s_timeFont = MakeFont(11, 400);

            var w = Scale(LogicalWidth);
            var h = Scale(LogicalHeight);
            var x = Math.Max(0, (GetSystemMetrics(SmCxScreen) - w) / 2);
            var y = Scale(TopMargin);

            var hwnd = CreateWindowExW(
                ExStyleTopmostTool,
                ClassName,
                ServiceText.Get("assist.indicatorTitle"),
                StylePopup,
                x, y, w, h,
                IntPtr.Zero,
                IntPtr.Zero,
                inst,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
                return;

            lock (s_gate)
            {
                if (s_state is null)
                {
                    DestroyWindow(hwnd);
                    return;
                }
                s_hwnd = hwnd;
            }

            var btnW = Scale(100);
            var btnH = Scale(28);
            s_endBtn = CreateWindowExW(
                0,
                "BUTTON",
                ServiceText.Get("assist.endSession"),
                StyleChildVisible,
                w - btnW - Scale(10),
                (h - btnH) / 2,
                btnW,
                btnH,
                hwnd,
                new IntPtr(IdEndSession),
                inst,
                IntPtr.Zero);

            if (s_endBtn != IntPtr.Zero) SendMessageW(s_endBtn, WmSetFont, s_timeFont, new IntPtr(1));

            SetTimer(hwnd, new UIntPtr(TickTimerId), 1000, IntPtr.Zero);
            ShowWindow(hwnd, SwShowNoActivate);
            SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoSizeNoMoveNoActivate);

            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch { /* non-fatal UI error */ }
        finally
        {
            if (s_titleFont != IntPtr.Zero) { DeleteObject(s_titleFont); s_titleFont = IntPtr.Zero; }
            if (s_timeFont != IntPtr.Zero) { DeleteObject(s_timeFont); s_timeFont = IntPtr.Zero; }
            s_endBtn = IntPtr.Zero;

            // Close the teardown race: if Update() set a new active state after DestroyWindow
            // began but before finally ran, start a fresh window thread immediately under s_gate.
            Thread? restartThread = null;
            lock (s_gate)
            {
                s_hwnd = IntPtr.Zero;
                s_thread = null;
                if (s_state is not null && s_state.Active)
                {
                    restartThread = new Thread(RunWindow)
                    {
                        IsBackground = true,
                        Name = "NexusAssistIndicator",
                    };
                    restartThread.SetApartmentState(ApartmentState.STA);
                    s_thread = restartThread;
                }
            }
            restartThread?.Start();
        }
    }

    private static unsafe void EnsureClassRegistered(IntPtr inst)
    {
        lock (s_gate)
        {
            if (s_classRegistered) return;
            fixed (char* clsPtr = ClassName)
            {
                var cls = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WndProc,
                    hInstance = inst,
                    hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(CursorArrow)),
                    lpszClassName = (IntPtr)clsPtr,
                };
                if (RegisterClassExW(ref cls) != 0 || Marshal.GetLastPInvokeError() == ErrorClassAlreadyExists)
                {
                    s_classRegistered = true;
                }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmEraseBkgnd:
                return new IntPtr(1);
            case WmPaint:
                Paint(hwnd);
                return IntPtr.Zero;
            case WmUpdateState:
                InvalidateRect(hwnd, IntPtr.Zero, false);
                SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoSizeNoMoveNoActivate);
                return IntPtr.Zero;
            case WmTimer:
                if ((ulong)wParam.ToInt64() == TickTimerId)
                {
                    InvalidateRect(hwnd, IntPtr.Zero, false);
                    SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoSizeNoMoveNoActivate);
                }
                return IntPtr.Zero;
            case WmCommand:
                var notifyCode = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
                if (notifyCode != 0) // BN_CLICKED == 0
                    break;
                var id = (int)(wParam.ToInt64() & 0xFFFF);
                if (id == IdEndSession)
                {
                    Action<string>? cb;
                    string sessionId;
                    lock (s_gate)
                    {
                        cb = s_onEndSession;
                        sessionId = s_state?.SessionId ?? "";
                    }
                    try { cb?.Invoke(sessionId); }
                    catch { /* best-effort */ }
                    return IntPtr.Zero;
                }
                break;
            case WmClose:
                // Cannot be dismissed while a support session is active.
                return IntPtr.Zero;
            case WmHideAndDestroy:
                // Guard against Update() arriving right after Hide() while this message was queued.
                bool stillActive;
                lock (s_gate)
                {
                    stillActive = s_state is not null && s_state.Active;
                }
                if (stillActive)
                {
                    InvalidateRect(hwnd, IntPtr.Zero, false);
                    SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoSizeNoMoveNoActivate);
                }
                else
                {
                    DestroyWindow(hwnd);
                }
                return IntPtr.Zero;
            case WmDestroy:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void Paint(IntPtr hwnd)
    {
        var hdc = BeginPaint(hwnd, out var ps);
        try
        {
            GetClientRect(hwnd, out var rc);
            var bg = CreateSolidBrush(BgColor);
            FillRect(hdc, ref rc, bg);
            DeleteObject(bg);

            var border = CreateSolidBrush(BorderColor);
            FrameRect(hdc, ref rc, border);
            DeleteObject(border);

            AssistIndicatorStatePayload? state;
            long receivedTick;
            lock (s_gate)
            {
                state = s_state;
                receivedTick = s_stateReceivedTickMs;
            }
            if (state is null) return;

            var deltaSec = Math.Max(0, (Environment.TickCount64 - receivedTick) / 1000);
            var elapsed = Math.Max(0, state.ElapsedSeconds + deltaSec);
            var remaining = Math.Max(0, state.RemainingSessionSeconds - deltaSec);
            var isFrozen = string.Equals(state.State, "frozen_for_resumption", StringComparison.Ordinal);

            // Status accent dot
            var dotSize = Scale(8);
            var dotRect = new RECT
            {
                L = Scale(12),
                T = (rc.B - dotSize) / 2,
                R = Scale(12) + dotSize,
                B = (rc.B + dotSize) / 2,
            };
            var dotBrush = CreateSolidBrush(isFrozen ? FrozenDotColor : DotColor);
            FillRect(hdc, ref dotRect, dotBrush);
            DeleteObject(dotBrush);

            var textLeft = Scale(28);
            var textRight = rc.R - Scale(118);

            var statusLine = FormatStatusLine(state, isFrozen);
            DrawSingle(hdc, statusLine, s_titleFont, TitleColor, textLeft, Scale(6), textRight, Scale(18));

            var timeLine = ServiceText.Get("assist.indicatorTime", FormatMmSs(elapsed), FormatMmSs(remaining));
            DrawSingle(hdc, timeLine, s_timeFont, TimeColor, textLeft, Scale(24), textRight, Scale(18));
        }
        finally
        {
            EndPaint(hwnd, ref ps);
        }
    }

    private static string FormatStatusLine(AssistIndicatorStatePayload state, bool isFrozen)
    {
        var brandWithRep = string.IsNullOrWhiteSpace(state.RepDisplayName)
            ? state.BrandName
            : $"{state.BrandName} ({state.RepDisplayName})";

        if (isFrozen)
        {
            return ServiceText.Get("assist.indicatorReconnecting", brandWithRep);
        }
        if (!string.IsNullOrWhiteSpace(state.ActiveExportKind))
        {
            return ServiceText.Get("assist.indicatorExport", brandWithRep);
        }
        return ServiceText.Get("assist.indicatorViewing", brandWithRep);
    }

    internal static string FormatMmSs(long totalSeconds)
    {
        var clamped = Math.Max(0, totalSeconds);
        var mins = clamped / 60;
        var secs = clamped % 60;
        return string.Create(CultureInfo.InvariantCulture, $"{mins:D2}:{secs:D2}");
    }

    private static void DrawSingle(IntPtr dc, string text, IntPtr font, uint color, int left, int top, int right, int height)
    {
        var old = SelectObject(dc, font);
        SetBkMode(dc, TransparentBk);
        SetTextColor(dc, color);
        var r = new RECT { L = left, T = top, R = right, B = top + height };
        DrawTextW(dc, text, -1, ref r, DtLeftVCenterSingleEllipsis);
        SelectObject(dc, old);
    }

    private static IntPtr MakeFont(int px, int weight)
        => CreateFontW(-Scale(px), 0, 0, 0, weight, 0, 0, 0, DefaultCharset, 0, 0, ClearTypeQuality, 0, "Segoe UI");

    private static int Scale(int v) => v * s_dpi / 96;

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public int ptX, ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int L, T, R, B; }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore, fIncUpdate;
        public fixed byte rgbReserved[32];
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetModuleHandleW(string? lpModuleName);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr CreateWindowExW(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [LibraryImport("user32.dll")]
    private static partial IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(ref MSG lpMsg);

    [LibraryImport("user32.dll")]
    private static partial IntPtr DispatchMessageW(ref MSG lpMsg);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int nExitCode);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    private static partial UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, [MarshalAs(UnmanagedType.Bool)] bool bErase);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [LibraryImport("user32.dll")]
    private static partial IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);

    [LibraryImport("user32.dll")]
    private static partial int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

    [LibraryImport("user32.dll")]
    private static partial int FrameRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DrawTextW(IntPtr hdc, string lpchText, int cchText, ref RECT lprc, uint format);

    [LibraryImport("user32.dll")]
    private static partial IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetDC(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [LibraryImport("gdi32.dll")]
    private static partial int GetDeviceCaps(IntPtr hdc, int index);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(IntPtr ho);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateSolidBrush(uint color);

    [LibraryImport("gdi32.dll")]
    private static partial int SetBkMode(IntPtr hdc, int mode);

    [LibraryImport("gdi32.dll")]
    private static partial uint SetTextColor(IntPtr hdc, uint color);

    [LibraryImport("gdi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateFontW(
        int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
        uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet,
        uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);
}
#endif
