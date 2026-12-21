using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>
/// Windows clipboard through the Win32 API. Must run in the user's session (the
/// helper): the Session-0 service sees an unrelated clipboard. Change detection
/// is <c>AddClipboardFormatListener</c> on a message-only window, no polling.
/// Reads only the formats the history keeps, by availability check first, so a
/// delayed-rendering source (a spreadsheet) is never asked to render the rest.
/// </summary>
internal sealed partial class WindowsClipboardSurface : IClipboardSurface
{
    private const uint CfDib = 8;
    private const uint CfUnicodeText = 13;
    private const uint CfHdrop = 15;
    private const uint CfDibV5 = 17;
    private const uint GmemMoveable = 0x2;
    private const uint WmClipboardUpdate = 0x031D;
    private const uint WmQuit = 0x0012;
    private const int OpenAttempts = 12;
    private const int OpenRetryMs = 25;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly object _lock = new();
    private Thread? _thread;
    private IntPtr _hwnd;
    private uint _threadId;
    private volatile bool _stopping;
    private volatile bool _setupFailed;
    // The pump only signals; Read and the handler run on their own thread. A handler that blocks the
    // pump would also block the WM_DESTROYCLIPBOARD our own EmptyClipboard sends it, deadlocking a re-copy.
    private readonly AutoResetEvent _notify = new(false);

    private uint _fmtPng;
    private uint _fmtDropEffect;
    private uint _fmtExclude;
    private uint _fmtCanInclude;

    public bool IsSupported => OperatingSystem.IsWindows() && !_setupFailed;

    public void Start(Action changed)
    {
        if (!IsSupported)
        {
            return;
        }
        lock (_lock)
        {
            if (_thread is not null)
            {
                return;
            }
            _fmtPng = RegisterClipboardFormat("PNG");
            _fmtDropEffect = RegisterClipboardFormat("Preferred DropEffect");
            _fmtExclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
            _fmtCanInclude = RegisterClipboardFormat("CanIncludeInClipboardHistory");
            // Not disposed: the pump may still signal it after a timed-out wait, and it holds no handle until waited on.
            var ready = new ManualResetEventSlim();
            new Thread(() => Dispatch(changed)) { IsBackground = true, Name = "clipboard-history-dispatch" }.Start();
            _thread = new Thread(() => Pump(ready)) { IsBackground = true, Name = "clipboard-history-listener" };
            _thread.Start();
            if (!ready.Wait(TimeSpan.FromSeconds(5)))
            {
                _setupFailed = true;
                Signal();
                ServiceLog.Warn("[clipboard-history] listener did not start in time");
            }
        }
    }

    private void Dispatch(Action changed)
    {
        try
        {
            while (!_stopping && !_setupFailed)
            {
                _notify.WaitOne();
                if (_stopping || _setupFailed)
                {
                    return;
                }
                try { changed(); }
                catch (Exception ex) { ServiceLog.Warn($"[clipboard-history] change handler failed: {ex.GetType().Name}"); }
            }
        }
        finally
        {
            // This thread is the only waiter, so it releases the event; late signals are absorbed by Signal.
            _notify.Dispose();
        }
    }

    private void Signal()
    {
        try { _notify.Set(); }
        catch (ObjectDisposedException) { }
    }

    private void Pump(ManualResetEventSlim ready)
    {
        // STATIC needs no window procedure of ours: WM_CLIPBOARDUPDATE is a posted message the loop sees before dispatch.
        var hwnd = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, HwndMessage, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd == IntPtr.Zero || !AddClipboardFormatListener(hwnd))
        {
            ServiceLog.Warn($"[clipboard-history] listener setup failed: {Marshal.GetLastPInvokeError()}");
            _setupFailed = true;
            Signal();
            if (hwnd != IntPtr.Zero)
            {
                DestroyWindow(hwnd);
            }
            ready.Set();
            return;
        }
        _hwnd = hwnd;
        _threadId = GetCurrentThreadId();
        ready.Set();
        try
        {
            while (!_stopping && GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.Message == WmClipboardUpdate)
                {
                    Signal();
                }
            }
        }
        finally
        {
            RemoveClipboardFormatListener(hwnd);
            DestroyWindow(hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    public long ChangeToken() => IsSupported ? GetClipboardSequenceNumber() : -1;

    public ClipboardContent? Read()
    {
        if (!IsSupported || _hwnd == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            return ReadCore();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] read failed: {ex.GetType().Name}");
            return null;
        }
    }

    private ClipboardContent? ReadCore()
    {
        byte[]? raw = null;
        string? text = null;
        List<string>? files = null;
        var wasCut = false;
        byte[]? png = null;
        byte[]? dib = null;

        if (!OpenWithRetry(_hwnd))
        {
            ServiceLog.Warn($"[clipboard-history] OpenClipboard failed: {Marshal.GetLastPInvokeError()}");
            return null;
        }
        try
        {
            if (IsClipboardFormatAvailable(_fmtExclude) || IsExcludedFromHistory())
            {
                return null;
            }
            if (IsClipboardFormatAvailable(CfHdrop))
            {
                raw = CopyBlock(GetClipboardData(CfHdrop));
                if (raw is not null && IsClipboardFormatAvailable(_fmtDropEffect))
                {
                    var effect = CopyBlock(GetClipboardData(_fmtDropEffect));
                    wasCut = effect is { Length: >= 4 } && (BitConverter.ToInt32(effect, 0) & 2) != 0;
                }
            }
            else if (IsClipboardFormatAvailable(CfUnicodeText))
            {
                // Windows synthesizes this from an ANSI-only source, so the narrow text format is never read.
                var block = CopyBlock(GetClipboardData(CfUnicodeText));
                text = block is null ? null : DecodeWide(block);
            }
            else if (_fmtPng != 0 && IsClipboardFormatAvailable(_fmtPng))
            {
                png = CopyBlock(GetClipboardData(_fmtPng));
            }
            else if (IsClipboardFormatAvailable(CfDibV5))
            {
                dib = CopyBlock(GetClipboardData(CfDibV5));
            }
            else if (IsClipboardFormatAvailable(CfDib))
            {
                dib = CopyBlock(GetClipboardData(CfDib));
            }
        }
        finally { CloseClipboard(); }

        // Everything below works on copies, so the clipboard is held only for the reads above.
        if (raw is not null)
        {
            files = WindowsClipboardFormats.ParseDropFiles(raw, LocalClipboardHistory.MaxStoredPaths, AnsiEncoding.Value);
            return files.Count == 0 ? null : new FilesContent(files, wasCut);
        }
        if (!string.IsNullOrEmpty(text))
        {
            return TextContent.From(text);
        }
        if (png is not null)
        {
            return ClipboardImageCodec.FromEncoded(WindowsClipboardFormats.TrimPng(png));
        }
        if (dib is not null && WindowsClipboardFormats.TryDibToBgra(dib, out var bgra, out var w, out var h, out var useAlpha))
        {
            return ClipboardImageCodec.FromBgra(bgra, w, h, useAlpha);
        }
        return null;
    }

    // CanIncludeInClipboardHistory is a DWORD; 0 means the source opted out.
    private bool IsExcludedFromHistory()
    {
        if (_fmtCanInclude == 0 || !IsClipboardFormatAvailable(_fmtCanInclude))
        {
            return false;
        }
        var block = CopyBlock(GetClipboardData(_fmtCanInclude));
        return block is { Length: >= 4 } && BitConverter.ToInt32(block, 0) == 0;
    }

    public long Write(ClipboardContent content)
    {
        if (!IsSupported || _hwnd == IntPtr.Zero)
        {
            return -1;
        }
        byte[]? dibV5 = null;
        byte[]? png = null;
        if (content is ImageContent { Png: { } p })
        {
            png = p;
            var bgra = ClipboardImageCodec.DecodeToBgra(p, out var w, out var h);
            if (bgra is not null)
            {
                dibV5 = WindowsClipboardFormats.BuildDibV5(bgra, w, h);
            }
            if (dibV5 is null)
            {
                return -1;
            }
        }

        if (!OpenWithRetry(_hwnd))
        {
            return -1;
        }
        var ok = false;
        try
        {
            if (!EmptyClipboard())
            {
                return -1;
            }
            ok = content switch
            {
                TextContent t => SetBytes(CfUnicodeText, Encoding.Unicode.GetBytes(t.Text + "\0")),
                FilesContent f => SetBytes(CfHdrop, WindowsClipboardFormats.BuildDropFiles(f.Paths))
                    // DROPEFFECT_COPY, so a paste copies even when the original was a cut.
                    && SetBytes(_fmtDropEffect, BitConverter.GetBytes(1)),
                ImageContent => SetBytes(CfDibV5, dibV5!) && (_fmtPng == 0 || SetBytes(_fmtPng, png!)),
                _ => false,
            };
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] write failed: {ex.GetType().Name}");
            ok = false;
        }
        finally { CloseClipboard(); }
        return ok ? GetClipboardSequenceNumber() : -1;
    }

    private static bool SetBytes(uint format, byte[] bytes)
    {
        var handle = GlobalAlloc(GmemMoveable, (UIntPtr)bytes.Length);
        if (handle == IntPtr.Zero)
        {
            return false;
        }
        var locked = GlobalLock(handle);
        if (locked == IntPtr.Zero)
        {
            GlobalFree(handle);
            return false;
        }
        Marshal.Copy(bytes, 0, locked, bytes.Length);
        GlobalUnlock(handle);
        // On success the clipboard owns the memory; only a failed set leaves it ours to free.
        if (SetClipboardData(format, handle) == IntPtr.Zero)
        {
            GlobalFree(handle);
            return false;
        }
        return true;
    }

    private static byte[]? CopyBlock(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return null;
        }
        var size = (long)(ulong)GlobalSize(handle);
        if (size <= 0 || size > int.MaxValue)
        {
            return null;
        }
        var locked = GlobalLock(handle);
        if (locked == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var bytes = new byte[size];
            Marshal.Copy(locked, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { GlobalUnlock(handle); }
    }

    // A narrow CF_HDROP list is in the system ANSI code page, which is not the UTF-8 that Encoding.Default means on .NET.
    private static readonly Lazy<Encoding> AnsiEncoding = new(() =>
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding((int)GetACP());
        }
        catch
        {
            return Encoding.Latin1;
        }
    });

    private static string DecodeWide(byte[] block)
    {
        var s = Encoding.Unicode.GetString(block);
        var nul = s.IndexOf('\0');
        return nul >= 0 ? s[..nul] : s;
    }

    private static bool OpenWithRetry(IntPtr owner)
    {
        // Another process can hold the clipboard open briefly.
        for (var i = 0; i < OpenAttempts; i++)
        {
            if (OpenClipboard(owner))
            {
                return true;
            }
            Thread.Sleep(OpenRetryMs);
        }
        return false;
    }

    public void Dispose()
    {
        _stopping = true;
        Signal();
        if (_threadId != 0)
        {
            PostThreadMessage(_threadId, WmQuit, UIntPtr.Zero, IntPtr.Zero);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr window);

    [LibraryImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)]
    private static partial int GetMessage(out Msg msg, IntPtr window, uint min, uint max);

    [LibraryImport("user32.dll", EntryPoint = "PostThreadMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessage(uint threadId, uint message, UIntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AddClipboardFormatListener(IntPtr window);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveClipboardFormatListener(IntPtr window);

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormat(string name);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(IntPtr owner);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr GetClipboardData(uint format);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr SetClipboardData(uint format, IntPtr memory);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll")]
    private static partial uint GetACP();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalLock(IntPtr memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(IntPtr memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial UIntPtr GlobalSize(IntPtr memory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalFree(IntPtr memory);
}
