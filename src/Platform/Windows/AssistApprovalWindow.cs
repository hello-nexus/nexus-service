#if WINDOWS
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Nexus.Service.Helper.Domains;
using Nexus.Service.Localization;

namespace Nexus.Service.Platform.Windows;

/// <summary>
/// Pure Win32 native approval prompt for Nexus Assist (identity approval and single
/// 30-minute extension). Runs in the interactive user's helper process outside any web
/// origin, uses <c>LibraryImport</c> for Native AOT safety, and defaults to Decline
/// (default button, initial keyboard focus, Escape, Enter, close button, and timeout).
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class AssistApprovalWindow
{
    private const string ClassName = "NexusAssistApprovalDialog";
    private const int LogicalWidth = 460;
    private const int LogicalHeight = 330;

    private const int IdApprove = 1001;
    private const int IdDecline = 1002;
    private const ulong CountdownTimerId = 1;

    private const int ExStyleTopmost = 0x00000008;
    private const int StyleDialog = unchecked((int)(0x80000000 | 0x00C00000 | 0x00080000)); // WS_POPUP | WS_CAPTION | WS_SYSMENU
    private const int StyleChildVisible = 0x50000000; // WS_CHILD | WS_VISIBLE
    private const int StyleTabStop = 0x00010000;
    private const int BsPushButton = 0x00000000;
    private const int BsDefPushButton = 0x00000001;
    private const int SwShow = 5;
    private const int CursorArrow = 32512;
    private const int LogPixelsX = 88;
    private const int DefaultCharset = 1;
    private const uint ClearTypeQuality = 5;
    private const int TransparentBk = 1;
    private const uint DtLeftWordBreakNoPrefix = 0x0000 | 0x0010 | 0x0800;
    private const uint DtLeftSingleLineNoPrefix = 0x0000 | 0x0020 | 0x0800;

    private const uint WmDestroy = 0x0002;
    private const uint WmPaint = 0x000F;
    private const uint WmClose = 0x0010;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmSetFont = 0x0030;
    private const uint WmKeyDown = 0x0100;
    private const uint WmCommand = 0x0111;
    private const uint WmTimer = 0x0113;
    private const int VkEscape = 0x1B;
    private const int VkReturn = 0x0D;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    private readonly record struct Palette(uint Bg, uint Title, uint Body, uint Muted, uint Border, uint Accent);

    private static readonly Palette Dark = new(
        Rgb(0x20, 0x20, 0x24),
        Rgb(0xF0, 0xF0, 0xF2),
        Rgb(0xD4, 0xD4, 0xD8),
        Rgb(0x9A, 0x9A, 0x9E),
        Rgb(0x3A, 0x3A, 0x40),
        Rgb(0x4C, 0x9A, 0xFF));

    private static readonly Palette Light = new(
        Rgb(0xF5, 0xF5, 0xF7),
        Rgb(0x1C, 0x1C, 0x20),
        Rgb(0x36, 0x36, 0x3C),
        Rgb(0x6E, 0x6E, 0x74),
        Rgb(0xD0, 0xD0, 0xD6),
        Rgb(0x00, 0x66, 0xCC));

    private static uint Rgb(int r, int g, int b) => (uint)(r | (g << 8) | (b << 16));

    private static readonly object s_gate = new();
    private static IntPtr s_activeHwnd;
    private static string? s_activeApprovalId;
    private static bool s_cancelledExternally;
    private static bool s_classRegistered;

    // Active dialog UI state (owned by the dialog's STA thread while open).
    private static AssistShowPromptPayload? s_payload;
    private static Action<string, string, bool>? s_onDecision;
    private static bool s_decisionEmitted;
    private static int s_remainingSeconds;
    private static int s_dpi = 96;
    private static Palette s_pal;
    private static IntPtr s_titleFont;
    private static IntPtr s_bodyFont;
    private static IntPtr s_mutedFont;
    private static IntPtr s_declineBtn;
    private static IntPtr s_approveBtn;

    /// <summary>
    /// Shows a native approval dialog on a dedicated STA thread and invokes
    /// <paramref name="onDecision"/> with (kind, approvalId, allowed) when the user
    /// clicks Approve/Decline, closes the dialog, or the timeout elapses.
    /// </summary>
    public static void Show(AssistShowPromptPayload payload, Action<string, string, bool> onDecision)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(onDecision);

        // Cancel any prior prompt before opening a new one.
        CancelCurrent();

        var thread = new Thread(() => RunDialog(payload, onDecision))
        {
            IsBackground = true,
            Name = "NexusAssistApproval",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>Dismisses the active prompt if its approvalId matches (without emitting a decision).</summary>
    public static void Cancel(string? approvalId)
    {
        IntPtr hwnd;
        lock (s_gate)
        {
            if (s_activeHwnd == IntPtr.Zero)
                return;
            if (!string.IsNullOrEmpty(approvalId)
                && !string.Equals(s_activeApprovalId, approvalId, StringComparison.Ordinal))
            {
                return;
            }
            s_cancelledExternally = true;
            hwnd = s_activeHwnd;
        }
        PostMessageW(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Dismisses any active prompt (e.g. on pipe disconnect).</summary>
    public static void CancelCurrent() => Cancel(null);

    private static unsafe void RunDialog(AssistShowPromptPayload payload, Action<string, string, bool> onDecision)
    {
        try
        {
            var hdc = GetDC(IntPtr.Zero);
            s_dpi = hdc != IntPtr.Zero ? Math.Max(96, GetDeviceCaps(hdc, LogPixelsX)) : 96;
            if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);

            s_pal = IsLightTheme() ? Light : Dark;
            s_payload = payload;
            s_onDecision = onDecision;
            s_decisionEmitted = false;
            s_remainingSeconds = Math.Max(1, payload.TimeoutSeconds);

            var inst = GetModuleHandleW(null);
            EnsureClassRegistered(inst);

            s_titleFont = MakeFont(15, 600);
            s_bodyFont = MakeFont(12, 400);
            s_mutedFont = MakeFont(11, 400);

            var w = Scale(LogicalWidth);
            var h = Scale(LogicalHeight);
            var x = Math.Max(0, (GetSystemMetrics(SmCxScreen) - w) / 2);
            var y = Math.Max(0, (GetSystemMetrics(SmCyScreen) - h) / 2);

            var title = string.Equals(payload.Kind, AssistPipeMessages.KindExtension, StringComparison.Ordinal)
                ? ServiceText.Get("assist.extensionTitle")
                : ServiceText.Get("assist.identityTitle");

            var hwnd = CreateWindowExW(
                ExStyleTopmost,
                ClassName,
                title,
                StyleDialog,
                x, y, w, h,
                IntPtr.Zero,
                IntPtr.Zero,
                inst,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                EmitDecisionOnce(allowed: false);
                return;
            }

            lock (s_gate)
            {
                s_activeHwnd = hwnd;
                s_activeApprovalId = payload.ApprovalId;
                s_cancelledExternally = false;
            }

            var btnW = Scale(120);
            var btnH = Scale(34);
            var pad = Scale(20);
            var btnY = h - Scale(80);

            // Decline is the default button (BS_DEFPUSHBUTTON) and receives initial keyboard focus.
            s_declineBtn = CreateWindowExW(
                0,
                "BUTTON",
                ServiceText.Get("assist.decline"),
                StyleChildVisible | StyleTabStop | BsDefPushButton,
                w - pad - btnW * 2 - Scale(12),
                btnY,
                btnW,
                btnH,
                hwnd,
                new IntPtr(IdDecline),
                inst,
                IntPtr.Zero);

            s_approveBtn = CreateWindowExW(
                0,
                "BUTTON",
                ServiceText.Get("assist.approve"),
                StyleChildVisible | StyleTabStop | BsPushButton,
                w - pad - btnW,
                btnY,
                btnW,
                btnH,
                hwnd,
                new IntPtr(IdApprove),
                inst,
                IntPtr.Zero);

            if (s_declineBtn != IntPtr.Zero) SendMessageW(s_declineBtn, WmSetFont, s_bodyFont, new IntPtr(1));
            if (s_approveBtn != IntPtr.Zero) SendMessageW(s_approveBtn, WmSetFont, s_bodyFont, new IntPtr(1));

            SetTimer(hwnd, new UIntPtr(CountdownTimerId), 1000, IntPtr.Zero);
            ShowWindow(hwnd, SwShow);
            SetForegroundWindow(hwnd);
            if (s_declineBtn != IntPtr.Zero) SetFocus(s_declineBtn);

            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0))
            {
                if (msg.message == WmKeyDown)
                {
                    var vk = msg.wParam.ToInt32();
                    if (vk == VkEscape)
                    {
                        EmitDecisionOnce(allowed: false);
                        DestroyWindow(hwnd);
                        continue;
                    }
                    if (vk == VkReturn)
                    {
                        // Enter activates focused button; default is Decline.
                        var focused = GetFocus();
                        var allow = focused == s_approveBtn && s_approveBtn != IntPtr.Zero;
                        EmitDecisionOnce(allowed: allow);
                        DestroyWindow(hwnd);
                        continue;
                    }
                }
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch
        {
            EmitDecisionOnce(allowed: false);
        }
        finally
        {
            lock (s_gate)
            {
                s_activeHwnd = IntPtr.Zero;
                s_activeApprovalId = null;
            }
            if (s_titleFont != IntPtr.Zero) { DeleteObject(s_titleFont); s_titleFont = IntPtr.Zero; }
            if (s_bodyFont != IntPtr.Zero) { DeleteObject(s_bodyFont); s_bodyFont = IntPtr.Zero; }
            if (s_mutedFont != IntPtr.Zero) { DeleteObject(s_mutedFont); s_mutedFont = IntPtr.Zero; }
            s_declineBtn = IntPtr.Zero;
            s_approveBtn = IntPtr.Zero;
            s_payload = null;
            s_onDecision = null;
        }
    }

    private static unsafe void EnsureClassRegistered(IntPtr inst)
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
            if (RegisterClassExW(ref cls) != 0)
            {
                s_classRegistered = true;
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
            case WmTimer:
                if ((ulong)wParam.ToInt64() == CountdownTimerId)
                {
                    s_remainingSeconds--;
                    if (s_remainingSeconds <= 0)
                    {
                        EmitDecisionOnce(allowed: false);
                        DestroyWindow(hwnd);
                    }
                    else
                    {
                        InvalidateRect(hwnd, IntPtr.Zero, false);
                    }
                }
                return IntPtr.Zero;
            case WmCommand:
                var id = wParam.ToInt32() & 0xFFFF;
                if (id == IdApprove)
                {
                    EmitDecisionOnce(allowed: true);
                    DestroyWindow(hwnd);
                    return IntPtr.Zero;
                }
                if (id == IdDecline)
                {
                    EmitDecisionOnce(allowed: false);
                    DestroyWindow(hwnd);
                    return IntPtr.Zero;
                }
                break;
            case WmClose:
                EmitDecisionOnce(allowed: false);
                DestroyWindow(hwnd);
                return IntPtr.Zero;
            case WmDestroy:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void EmitDecisionOnce(bool allowed)
    {
        if (s_decisionEmitted) return;
        s_decisionEmitted = true;

        bool cancelled;
        lock (s_gate)
        {
            cancelled = s_cancelledExternally;
        }
        if (cancelled) return;

        var payload = s_payload;
        var cb = s_onDecision;
        if (payload is not null && cb is not null)
        {
            try { cb(payload.Kind, payload.ApprovalId, allowed); }
            catch { /* best-effort */ }
        }
    }

    private static void Paint(IntPtr hwnd)
    {
        var hdc = BeginPaint(hwnd, out var ps);
        try
        {
            GetClientRect(hwnd, out var rc);
            var bg = CreateSolidBrush(s_pal.Bg);
            FillRect(hdc, ref rc, bg);
            DeleteObject(bg);

            var payload = s_payload;
            if (payload is null) return;

            var pad = Scale(20);
            var right = rc.R - pad;
            var y = Scale(16);

            var headline = string.Equals(payload.Kind, AssistPipeMessages.KindExtension, StringComparison.Ordinal)
                ? ServiceText.Get("assist.extensionHeadline", payload.BrandName, payload.ExtensionMinutes)
                : ServiceText.Get("assist.identityHeadline", payload.RepDisplayName, payload.BrandName);

            y += DrawWrapped(hdc, headline, s_titleFont, s_pal.Title, pad, y, right, Scale(44)) + Scale(10);

            var repLine = ServiceText.Get("assist.repIdentityLine", payload.RepDisplayName, payload.RepId);
            y += DrawSingle(hdc, repLine, s_bodyFont, s_pal.Body, pad, y, right, Scale(22)) + Scale(4);

            if (!string.IsNullOrEmpty(payload.PcProofWording))
            {
                y += DrawSingle(hdc, payload.PcProofWording, s_mutedFont, s_pal.Muted, pad, y, right, Scale(20)) + Scale(10);
            }

            if (!string.IsNullOrEmpty(payload.ScopeSummary))
            {
                y += DrawWrapped(hdc, payload.ScopeSummary, s_bodyFont, s_pal.Body, pad, y, right, Scale(96)) + Scale(10);
            }

            var countdown = ServiceText.Get("assist.promptTimeout", Math.Max(0, s_remainingSeconds));
            DrawSingle(hdc, countdown, s_mutedFont, s_pal.Muted, pad, rc.B - Scale(34), right, Scale(20));
        }
        finally
        {
            EndPaint(hwnd, ref ps);
        }
    }

    private static int DrawSingle(IntPtr dc, string text, IntPtr font, uint color, int left, int top, int right, int height)
    {
        var old = SelectObject(dc, font);
        SetBkMode(dc, TransparentBk);
        SetTextColor(dc, color);
        var r = new RECT { L = left, T = top, R = right, B = top + height };
        var drawn = DrawTextW(dc, text, -1, ref r, DtLeftSingleLineNoPrefix);
        SelectObject(dc, old);
        return Math.Max(drawn, height);
    }

    private static int DrawWrapped(IntPtr dc, string text, IntPtr font, uint color, int left, int top, int right, int maxHeight)
    {
        var old = SelectObject(dc, font);
        SetBkMode(dc, TransparentBk);
        SetTextColor(dc, color);
        var r = new RECT { L = left, T = top, R = right, B = top + maxHeight };
        var drawn = DrawTextW(dc, text, -1, ref r, DtLeftWordBreakNoPrefix);
        SelectObject(dc, old);
        return Math.Min(Math.Max(drawn, Scale(20)), maxHeight);
    }

    private static IntPtr MakeFont(int px, int weight)
        => CreateFontW(-Scale(px), 0, 0, 0, weight, 0, 0, 0, DefaultCharset, 0, 0, ClearTypeQuality, 0, "Segoe UI");

    private static int Scale(int v) => v * s_dpi / 96;

    private static bool IsLightTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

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
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr SetFocus(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetFocus();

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
