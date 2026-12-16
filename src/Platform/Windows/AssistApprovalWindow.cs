#if WINDOWS
using System;
using System.Collections.Generic;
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
/// origin, uses <c>LibraryImport</c> for Native AOT safety, shows without stealing focus,
/// keeps Approve disabled during a 900 ms anti-clickjacking grace period, maps Enter,
/// Escape, Close, and Timeout to Decline, and computes height dynamically so localized
/// text and RepId never clip.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class AssistApprovalWindow
{
    private const string ClassName = "NexusAssistApprovalDialog";
    private const int LogicalWidth = 480;
    private const int MinLogicalHeight = 280;
    private const uint ApproveGraceMs = 900;
    private const int ErrorClassAlreadyExists = 1410;

    private const int IdApprove = 1001;
    private const int IdDecline = 1002;
    private const ulong CountdownTimerId = 1;
    private const ulong ApproveGraceTimerId = 2;

    private const int ExStyleTopmost = 0x00000008;
    private const int StyleDialog = unchecked((int)(0x80000000 | 0x00C00000 | 0x00080000)); // WS_POPUP | WS_CAPTION | WS_SYSMENU
    private const int StyleChildVisible = 0x50000000; // WS_CHILD | WS_VISIBLE
    private const int StyleTabStop = 0x00010000;
    private const int BsPushButton = 0x00000000;
    private const int BsDefPushButton = 0x00000001;
    private const int SwShowNoActivate = 4;
    private const int CursorArrow = 32512;
    private const int LogPixelsX = 88;
    private const int DefaultCharset = 1;
    private const uint ClearTypeQuality = 5;
    private const int TransparentBk = 1;
    private const uint DtLeft = 0x0000;
    private const uint DtWordBreak = 0x0010;
    private const uint DtSingleLine = 0x0020;
    private const uint DtCalcRect = 0x0400;
    private const uint DtNoPrefix = 0x0800;
    private const uint DtEndEllipsis = 0x8000;
    private const uint DtWrapFlags = DtLeft | DtWordBreak | DtNoPrefix;
    private const uint DtSingleEllipsisFlags = DtLeft | DtSingleLine | DtNoPrefix | DtEndEllipsis;

    private const uint WmDestroy = 0x0002;
    private const uint WmActivate = 0x0006;
    private const uint WmPaint = 0x000F;
    private const uint WmClose = 0x0010;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmShowWindow = 0x0018;
    private const uint WmSetFont = 0x0030;
    private const uint WmKeyDown = 0x0100;
    private const uint WmCommand = 0x0111;
    private const uint WmTimer = 0x0113;
    private const int VkEscape = 0x1B;
    private const int VkReturn = 0x0D;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const uint FlashwAll = 0x00000003;
    private const uint FlashwTimerNoFg = 0x0000000C;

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

    private sealed class DialogInstance
    {
        public AssistShowPromptPayload Payload { get; }
        public Action<string, string, bool> OnDecision { get; }
        public IntPtr Hwnd;
        public bool Cancelled;
        public bool DecisionEmitted;
        public int RemainingSeconds;
        public bool ApproveEnabled;
        public long ApproveEnabledAtTickMs;
        public int Dpi = 96;
        public Palette Pal;
        public IntPtr TitleFont;
        public IntPtr BodyFont;
        public IntPtr MutedFont;
        public IntPtr DeclineBtn;
        public IntPtr ApproveBtn;
        public string Headline = "";
        public string RepLine = "";
        public int HeadlineHeight;
        public int RepHeight;
        public int ProofHeight;
        public int ScopeHeight;

        public DialogInstance(AssistShowPromptPayload payload, Action<string, string, bool> onDecision)
        {
            Payload = payload;
            OnDecision = onDecision;
            RemainingSeconds = Math.Max(1, payload.TimeoutSeconds);
        }

        public int Scale(int v) => v * Dpi / 96;
    }

    private static readonly object s_gate = new();
    private static readonly Dictionary<IntPtr, DialogInstance> s_instances = new();
    private static DialogInstance? s_current;
    private static bool s_classRegistered;

    /// <summary>
    /// Shows a native approval dialog on a dedicated STA thread and invokes
    /// <paramref name="onDecision"/> with (kind, approvalId, allowed) when the user
    /// clicks Approve/Decline, closes the dialog, or the timeout elapses.
    /// </summary>
    public static void Show(AssistShowPromptPayload payload, Action<string, string, bool> onDecision)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(onDecision);

        var instance = new DialogInstance(payload, onDecision);
        IntPtr previousHwnd = IntPtr.Zero;
        lock (s_gate)
        {
            if (s_current is not null)
            {
                s_current.Cancelled = true;
                previousHwnd = s_current.Hwnd;
            }
            // Record the new active instance before starting its STA thread so an early
            // Cancel(approvalId) always marks it cancelled before CreateWindowExW runs.
            s_current = instance;
        }

        if (previousHwnd != IntPtr.Zero)
        {
            PostMessageW(previousHwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        }

        var thread = new Thread(() => RunDialog(instance))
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
        IntPtr hwnd = IntPtr.Zero;
        lock (s_gate)
        {
            if (s_current is null)
                return;
            if (!string.IsNullOrEmpty(approvalId)
                && !string.Equals(s_current.Payload.ApprovalId, approvalId, StringComparison.Ordinal))
            {
                return;
            }
            s_current.Cancelled = true;
            hwnd = s_current.Hwnd;
        }
        if (hwnd != IntPtr.Zero)
        {
            PostMessageW(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        }
    }

    /// <summary>Dismisses any active prompt (e.g. on pipe disconnect).</summary>
    public static void CancelCurrent() => Cancel(null);

    private static unsafe void RunDialog(DialogInstance instance)
    {
        var payload = instance.Payload;
        IntPtr hwnd = IntPtr.Zero;
        try
        {
            lock (s_gate)
            {
                if (instance.Cancelled)
                    return;
            }

            var screenDc = GetDC(IntPtr.Zero);
            instance.Dpi = screenDc != IntPtr.Zero ? Math.Max(96, GetDeviceCaps(screenDc, LogPixelsX)) : 96;
            instance.Pal = IsLightTheme() ? Light : Dark;

            var inst = GetModuleHandleW(null);
            EnsureClassRegistered(inst);

            instance.TitleFont = MakeFont(instance, 15, 600);
            instance.BodyFont = MakeFont(instance, 12, 400);
            instance.MutedFont = MakeFont(instance, 11, 400);

            instance.Headline = string.Equals(payload.Kind, AssistPipeMessages.KindExtension, StringComparison.Ordinal)
                ? ServiceText.Get("assist.extensionHeadline", payload.BrandName, payload.ExtensionMinutes)
                : ServiceText.Get("assist.identityHeadline", payload.RepDisplayName, payload.BrandName);
            instance.RepLine = ServiceText.Get("assist.repIdentityLine", payload.RepDisplayName, payload.RepId);

            var pad = instance.Scale(20);
            var clientW = instance.Scale(LogicalWidth);
            var textW = Math.Max(instance.Scale(200), clientW - pad * 2);

            if (screenDc != IntPtr.Zero)
            {
                instance.HeadlineHeight = MeasureWrappedHeight(screenDc, instance.Headline, instance.TitleFont, textW, instance.Scale(22));
                instance.RepHeight = MeasureWrappedHeight(screenDc, instance.RepLine, instance.BodyFont, textW, instance.Scale(20));
                instance.ProofHeight = string.IsNullOrEmpty(payload.PcProofWording)
                    ? 0
                    : MeasureWrappedHeight(screenDc, payload.PcProofWording, instance.MutedFont, textW, instance.Scale(18));
                instance.ScopeHeight = string.IsNullOrEmpty(payload.ScopeSummary)
                    ? 0
                    : MeasureWrappedHeight(screenDc, payload.ScopeSummary, instance.BodyFont, textW, instance.Scale(20));
                ReleaseDC(IntPtr.Zero, screenDc);
            }
            else
            {
                instance.HeadlineHeight = instance.Scale(48);
                instance.RepHeight = instance.Scale(36);
                instance.ProofHeight = instance.Scale(24);
                instance.ScopeHeight = instance.Scale(96);
            }

            var contentH = instance.Scale(16)
                + instance.HeadlineHeight + instance.Scale(10)
                + instance.RepHeight + instance.Scale(6)
                + (instance.ProofHeight > 0 ? instance.ProofHeight + instance.Scale(10) : 0)
                + (instance.ScopeHeight > 0 ? instance.ScopeHeight + instance.Scale(14) : 0)
                + instance.Scale(34) + instance.Scale(12) // buttons
                + instance.Scale(24) + instance.Scale(16); // countdown + bottom margin

            var clientH = Math.Max(instance.Scale(MinLogicalHeight), contentH);
            var winRect = new RECT { L = 0, T = 0, R = clientW, B = clientH };
            AdjustWindowRectEx(ref winRect, StyleDialog, false, ExStyleTopmost);
            var winW = winRect.R - winRect.L;
            var winH = winRect.B - winRect.T;

            var x = Math.Max(0, (GetSystemMetrics(SmCxScreen) - winW) / 2);
            var y = Math.Max(0, (GetSystemMetrics(SmCyScreen) - winH) / 2);

            var title = string.Equals(payload.Kind, AssistPipeMessages.KindExtension, StringComparison.Ordinal)
                ? ServiceText.Get("assist.extensionTitle")
                : ServiceText.Get("assist.identityTitle");

            hwnd = CreateWindowExW(
                ExStyleTopmost,
                ClassName,
                title,
                StyleDialog,
                x, y, winW, winH,
                IntPtr.Zero,
                IntPtr.Zero,
                inst,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                EmitDecisionOnce(instance, allowed: false);
                return;
            }

            bool cancelledBeforeShow;
            lock (s_gate)
            {
                instance.Hwnd = hwnd;
                s_instances[hwnd] = instance;
                cancelledBeforeShow = instance.Cancelled;
            }

            if (cancelledBeforeShow)
            {
                DestroyWindow(hwnd);
                return;
            }

            GetClientRect(hwnd, out var rc);
            var btnW = instance.Scale(120);
            var btnH = instance.Scale(34);
            var btnY = rc.B - instance.Scale(74);

            // Decline is the default button (BS_DEFPUSHBUTTON). Approve starts disabled for
            // ApproveGraceMs to prevent accidental click-through when the window appears.
            instance.DeclineBtn = CreateWindowExW(
                0,
                "BUTTON",
                ServiceText.Get("assist.decline"),
                StyleChildVisible | StyleTabStop | BsDefPushButton,
                rc.R - pad - btnW * 2 - instance.Scale(12),
                btnY,
                btnW,
                btnH,
                hwnd,
                new IntPtr(IdDecline),
                inst,
                IntPtr.Zero);

            instance.ApproveBtn = CreateWindowExW(
                0,
                "BUTTON",
                ServiceText.Get("assist.approve"),
                StyleChildVisible | StyleTabStop | BsPushButton,
                rc.R - pad - btnW,
                btnY,
                btnW,
                btnH,
                hwnd,
                new IntPtr(IdApprove),
                inst,
                IntPtr.Zero);

            if (instance.DeclineBtn != IntPtr.Zero) SendMessageW(instance.DeclineBtn, WmSetFont, instance.BodyFont, new IntPtr(1));
            if (instance.ApproveBtn != IntPtr.Zero)
            {
                SendMessageW(instance.ApproveBtn, WmSetFont, instance.BodyFont, new IntPtr(1));
                EnableWindow(instance.ApproveBtn, false);
            }

            SetTimer(hwnd, new UIntPtr(CountdownTimerId), 1000, IntPtr.Zero);
            ArmApproveGrace(instance, hwnd);

            // Show without stealing focus from the user's current typing, and flash gently.
            ShowWindow(hwnd, SwShowNoActivate);
            var flash = new FLASHWINFO
            {
                cbSize = (uint)sizeof(FLASHWINFO),
                hwnd = hwnd,
                dwFlags = FlashwAll | FlashwTimerNoFg,
                uCount = 3,
                dwTimeout = 0,
            };
            FlashWindowEx(ref flash);

            int gm;
            while ((gm = GetMessageW(out var msg, IntPtr.Zero, 0, 0)) > 0)
            {
                if (msg.message == WmKeyDown)
                {
                    var vk = msg.wParam.ToInt32();
                    if (vk == VkEscape || vk == VkReturn)
                    {
                        // Escape and Enter both map to Decline so stray typing never approves.
                        EmitDecisionOnce(instance, allowed: false);
                        DestroyWindow(hwnd);
                        continue;
                    }
                }
                if (IsDialogMessageW(hwnd, ref msg))
                {
                    continue;
                }
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
            if (gm < 0)
            {
                EmitDecisionOnce(instance, allowed: false);
            }
        }
        catch
        {
            EmitDecisionOnce(instance, allowed: false);
        }
        finally
        {
            lock (s_gate)
            {
                if (hwnd != IntPtr.Zero)
                {
                    s_instances.Remove(hwnd);
                }
                if (ReferenceEquals(s_current, instance))
                {
                    s_current = null;
                }
            }
            if (instance.TitleFont != IntPtr.Zero) { DeleteObject(instance.TitleFont); instance.TitleFont = IntPtr.Zero; }
            if (instance.BodyFont != IntPtr.Zero) { DeleteObject(instance.BodyFont); instance.BodyFont = IntPtr.Zero; }
            if (instance.MutedFont != IntPtr.Zero) { DeleteObject(instance.MutedFont); instance.MutedFont = IntPtr.Zero; }
        }
    }

    private static void ArmApproveGrace(DialogInstance instance, IntPtr hwnd)
    {
        instance.ApproveEnabled = false;
        instance.ApproveEnabledAtTickMs = Environment.TickCount64 + ApproveGraceMs;
        if (instance.ApproveBtn != IntPtr.Zero)
        {
            EnableWindow(instance.ApproveBtn, false);
        }
        SetTimer(hwnd, new UIntPtr(ApproveGraceTimerId), ApproveGraceMs, IntPtr.Zero);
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

    private static DialogInstance? LookupInstance(IntPtr hwnd)
    {
        lock (s_gate)
        {
            return s_instances.TryGetValue(hwnd, out var inst) ? inst : null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        var instance = LookupInstance(hwnd);
        switch (msg)
        {
            case WmEraseBkgnd:
                return new IntPtr(1);
            case WmPaint:
                if (instance is not null) Paint(hwnd, instance);
                return IntPtr.Zero;
            case WmShowWindow:
                // Re-arm short Approve grace period whenever window becomes visible again.
                if (instance is not null && wParam != IntPtr.Zero)
                {
                    ArmApproveGrace(instance, hwnd);
                }
                return DefWindowProcW(hwnd, msg, wParam, lParam);
            case WmActivate:
                if (instance is not null && (wParam.ToInt64() & 0xFFFF) != 0 && instance.DeclineBtn != IntPtr.Zero)
                {
                    SetFocus(instance.DeclineBtn);
                }
                return IntPtr.Zero;
            case WmTimer:
                if (instance is not null)
                {
                    var timerId = (ulong)wParam.ToInt64();
                    if (timerId == ApproveGraceTimerId)
                    {
                        if (Environment.TickCount64 < instance.ApproveEnabledAtTickMs)
                        {
                            return IntPtr.Zero;
                        }
                        KillTimer(hwnd, new UIntPtr(ApproveGraceTimerId));
                        instance.ApproveEnabled = true;
                        if (instance.ApproveBtn != IntPtr.Zero)
                        {
                            EnableWindow(instance.ApproveBtn, true);
                        }
                    }
                    else if (timerId == CountdownTimerId)
                    {
                        instance.RemainingSeconds--;
                        if (instance.RemainingSeconds <= 0)
                        {
                            EmitDecisionOnce(instance, allowed: false);
                            DestroyWindow(hwnd);
                        }
                        else
                        {
                            InvalidateRect(hwnd, IntPtr.Zero, false);
                        }
                    }
                }
                return IntPtr.Zero;
            case WmCommand:
                if (instance is not null)
                {
                    var notifyCode = (int)((wParam.ToInt64() >> 16) & 0xFFFF);
                    if (notifyCode != 0) // BN_CLICKED == 0
                        break;
                    var id = (int)(wParam.ToInt64() & 0xFFFF);
                    if (id == IdApprove)
                    {
                        // Same-user input spoofing after the grace period is outside the helper's threat model (no secure desktop in Phase 1).
                        if (!instance.ApproveEnabled
                            || Environment.TickCount64 < instance.ApproveEnabledAtTickMs
                            || instance.ApproveBtn == IntPtr.Zero
                            || lParam != instance.ApproveBtn
                            || !IsWindowEnabled(instance.ApproveBtn))
                        {
                            return IntPtr.Zero;
                        }
                        EmitDecisionOnce(instance, allowed: true);
                        DestroyWindow(hwnd);
                        return IntPtr.Zero;
                    }
                    if (id == IdDecline)
                    {
                        EmitDecisionOnce(instance, allowed: false);
                        DestroyWindow(hwnd);
                        return IntPtr.Zero;
                    }
                }
                break;
            case WmClose:
                if (instance is not null) EmitDecisionOnce(instance, allowed: false);
                DestroyWindow(hwnd);
                return IntPtr.Zero;
            case WmDestroy:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void EmitDecisionOnce(DialogInstance instance, bool allowed)
    {
        bool shouldEmit;
        lock (s_gate)
        {
            if (instance.DecisionEmitted) return;
            instance.DecisionEmitted = true;
            shouldEmit = !instance.Cancelled;
        }
        if (!shouldEmit) return;

        try { instance.OnDecision(instance.Payload.Kind, instance.Payload.ApprovalId, allowed); }
        catch { /* best-effort */ }
    }

    private static void Paint(IntPtr hwnd, DialogInstance instance)
    {
        var hdc = BeginPaint(hwnd, out var ps);
        try
        {
            GetClientRect(hwnd, out var rc);
            var bg = CreateSolidBrush(instance.Pal.Bg);
            FillRect(hdc, ref rc, bg);
            DeleteObject(bg);

            var payload = instance.Payload;
            var pad = instance.Scale(20);
            var right = rc.R - pad;
            var y = instance.Scale(16);

            DrawWrapped(hdc, instance.Headline, instance.TitleFont, instance.Pal.Title, pad, y, right, instance.HeadlineHeight);
            y += instance.HeadlineHeight + instance.Scale(10);

            DrawWrapped(hdc, instance.RepLine, instance.BodyFont, instance.Pal.Body, pad, y, right, instance.RepHeight);
            y += instance.RepHeight + instance.Scale(6);

            if (instance.ProofHeight > 0 && !string.IsNullOrEmpty(payload.PcProofWording))
            {
                DrawWrapped(hdc, payload.PcProofWording, instance.MutedFont, instance.Pal.Muted, pad, y, right, instance.ProofHeight);
                y += instance.ProofHeight + instance.Scale(10);
            }

            if (instance.ScopeHeight > 0 && !string.IsNullOrEmpty(payload.ScopeSummary))
            {
                DrawWrapped(hdc, payload.ScopeSummary, instance.BodyFont, instance.Pal.Body, pad, y, right, instance.ScopeHeight);
            }

            var countdown = ServiceText.Get("assist.promptTimeout", Math.Max(0, instance.RemainingSeconds));
            DrawSingleEllipsis(hdc, countdown, instance.MutedFont, instance.Pal.Muted, pad, rc.B - instance.Scale(32), right, instance.Scale(20));
        }
        finally
        {
            EndPaint(hwnd, ref ps);
        }
    }

    private static int MeasureWrappedHeight(IntPtr dc, string text, IntPtr font, int width, int minHeight)
    {
        var old = SelectObject(dc, font);
        var r = new RECT { L = 0, T = 0, R = width, B = 0 };
        var h = DrawTextW(dc, text, -1, ref r, DtWrapFlags | DtCalcRect);
        SelectObject(dc, old);
        return Math.Max(minHeight, Math.Max(h, r.B - r.T));
    }

    private static void DrawSingleEllipsis(IntPtr dc, string text, IntPtr font, uint color, int left, int top, int right, int height)
    {
        var old = SelectObject(dc, font);
        SetBkMode(dc, TransparentBk);
        SetTextColor(dc, color);
        var r = new RECT { L = left, T = top, R = right, B = top + height };
        DrawTextW(dc, text, -1, ref r, DtSingleEllipsisFlags);
        SelectObject(dc, old);
    }

    private static void DrawWrapped(IntPtr dc, string text, IntPtr font, uint color, int left, int top, int right, int height)
    {
        var old = SelectObject(dc, font);
        SetBkMode(dc, TransparentBk);
        SetTextColor(dc, color);
        var r = new RECT { L = left, T = top, R = right, B = top + height };
        DrawTextW(dc, text, -1, ref r, DtWrapFlags);
        SelectObject(dc, old);
    }

    private static IntPtr MakeFont(DialogInstance instance, int px, int weight)
        => CreateFontW(-instance.Scale(px), 0, 0, 0, weight, 0, 0, 0, DefaultCharset, 0, 0, ClearTypeQuality, 0, "Segoe UI");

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

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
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
    private static partial bool IsDialogMessageW(IntPtr hDlg, ref MSG lpMsg);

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
    private static partial bool EnableWindow(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool bEnable);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowEnabled(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref FLASHWINFO pwfi);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustWindowRectEx(ref RECT lpRect, int dwStyle, [MarshalAs(UnmanagedType.Bool)] bool bMenu, int dwExStyle);

    [LibraryImport("user32.dll")]
    private static partial IntPtr SetFocus(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);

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
