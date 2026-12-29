using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>
/// macOS clipboard through NSPasteboard via the Objective-C runtime. The service
/// is a user LaunchAgent, so the general pasteboard is the user's. NSPasteboard
/// has no change notification, so <c>changeCount</c> (an integer read) is polled.
/// </summary>
internal sealed unsafe class MacClipboardSurface : IClipboardSurface
{
    internal const int PollMs = 500;
    private const string TypeText = "public.utf8-plain-text";
    private const string TypeFileUrl = "public.file-url";
    private const string TypePng = "public.png";
    private const string TypeTiff = "public.tiff";
    private const string TypeConcealed = "org.nspasteboard.ConcealedType";
    private const string TypeTransient = "org.nspasteboard.TransientType";
    private const nint BitmapFileTypePng = 4;

    private Timer? _timer;
    private long _lastCount = -1;

    // NSPasteboard lives in AppKit, which a headless service process may not have loaded yet.
    private static readonly bool AppKitLoaded = OperatingSystem.IsMacOS()
        && NativeLibrary.TryLoad("/System/Library/Frameworks/AppKit.framework/AppKit", out _);

    public bool IsSupported => AppKitLoaded;

    public void Start(Action changed)
    {
        if (!IsSupported || _timer is not null)
        {
            return;
        }
        _lastCount = ChangeToken();
        _timer = new Timer(_ =>
        {
            try
            {
                var now = ChangeToken();
                if (now >= 0 && now != _lastCount)
                {
                    _lastCount = now;
                    changed();
                }
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[clipboard-history] mac poll failed: {ex.GetType().Name}");
            }
        }, null, PollMs, PollMs);
    }

    public long ChangeToken()
    {
        if (!IsSupported)
        {
            return -1;
        }
        var pool = objc_autoreleasePoolPush();
        try
        {
            var pb = Pasteboard();
            return pb == IntPtr.Zero ? -1 : MsgNint(pb, Sel("changeCount"));
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    public ClipboardContent? Read()
    {
        if (!IsSupported)
        {
            return null;
        }
        var pool = objc_autoreleasePoolPush();
        try
        {
            var pb = Pasteboard();
            if (pb == IntPtr.Zero)
            {
                return null;
            }
            var types = TypeNames(Msg(pb, Sel("types")));
            if (types.Contains(TypeConcealed) || types.Contains(TypeTransient))
            {
                return null;
            }
            if (types.Contains(TypeFileUrl))
            {
                var files = ReadFileUrls(pb);
                // Finder also offers the bare file name as text; with every reference dead that must not become an item.
                return files.Count > 0 ? new FilesContent(files, false) : null;
            }
            if (types.Contains(TypeText))
            {
                var text = Utf8(Msg(pb, Sel("stringForType:"), NsString(TypeText)));
                if (!string.IsNullOrEmpty(text))
                {
                    return TextContent.From(text);
                }
            }
            if (types.Contains(TypePng))
            {
                var png = DataBytes(Msg(pb, Sel("dataForType:"), NsString(TypePng)));
                return png is null ? null : ClipboardImageCodec.FromEncoded(png);
            }
            if (types.Contains(TypeTiff))
            {
                var tiff = Msg(pb, Sel("dataForType:"), NsString(TypeTiff));
                var png = DataBytes(TiffToPng(tiff));
                return png is null ? null : ClipboardImageCodec.FromEncoded(png);
            }
            return null;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] mac read failed: {ex.GetType().Name}");
            return null;
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    public long Write(ClipboardContent content)
    {
        if (!IsSupported)
        {
            return -1;
        }
        var pool = objc_autoreleasePoolPush();
        try
        {
            var pb = Pasteboard();
            if (pb == IntPtr.Zero)
            {
                return -1;
            }
            // Prepare everything before clearing, so a failure leaves the user's clipboard intact.
            var ok = false;
            switch (content)
            {
                case TextContent t:
                    {
                        var str = NsStringUtf16(t.Text);
                        Msg(pb, Sel("clearContents"));
                        ok = MsgBool(pb, Sel("setString:forType:"), str, NsString(TypeText));
                        break;
                    }
                case FilesContent f:
                    {
                        var urls = new IntPtr[f.Paths.Count];
                        for (var i = 0; i < urls.Length; i++)
                        {
                            urls[i] = Msg(Class("NSURL"), Sel("fileURLWithPath:"), NsString(f.Paths[i]));
                        }
                        fixed (IntPtr* p = urls)
                        {
                            var array = MsgPtrCount(Class("NSArray"), Sel("arrayWithObjects:count:"), (IntPtr)p, (nuint)urls.Length);
                            Msg(pb, Sel("clearContents"));
                            ok = MsgBool(pb, Sel("writeObjects:"), array);
                        }
                        break;
                    }
                case ImageContent { Png: { } png }:
                    {
                        var pngData = NsData(png);
                        var rep = Msg(Class("NSBitmapImageRep"), Sel("imageRepWithData:"), pngData);
                        var tiff = rep == IntPtr.Zero ? IntPtr.Zero : Msg(rep, Sel("TIFFRepresentation"));
                        Msg(pb, Sel("clearContents"));
                        ok = MsgBool(pb, Sel("setData:forType:"), pngData, NsString(TypePng));
                        if (ok && tiff != IntPtr.Zero)
                        {
                            MsgBool(pb, Sel("setData:forType:"), tiff, NsString(TypeTiff));
                        }
                        break;
                    }
            }
            return ok ? MsgNint(pb, Sel("changeCount")) : -1;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] mac write failed: {ex.GetType().Name}");
            return -1;
        }
        finally { objc_autoreleasePoolPop(pool); }
    }

    private static List<string> ReadFileUrls(IntPtr pb)
    {
        var paths = new List<string>();
        var items = Msg(pb, Sel("pasteboardItems"));
        if (items == IntPtr.Zero)
        {
            return paths;
        }
        var count = (int)Math.Min(MsgNuint(items, Sel("count")), (nuint)LocalClipboardHistory.MaxStoredPaths);
        for (var i = 0; i < count; i++)
        {
            var item = MsgIndex(items, Sel("objectAtIndex:"), (nuint)i);
            var url = Utf8(Msg(item, Sel("stringForType:"), NsString(TypeFileUrl)));
            if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsFile)
            {
                continue;
            }
            var path = IsFileReferenceUrl(uri) ? ResolveReferenceUrl(url) : uri.LocalPath;
            if (!string.IsNullOrEmpty(path))
            {
                paths.Add(path);
            }
        }
        return paths;
    }

    /// <summary>Finder puts <c>file:///.file/id=...</c> on the pasteboard: an identifier, not a path.</summary>
    internal static bool IsFileReferenceUrl(Uri uri)
        => uri.IsFile && uri.AbsolutePath.StartsWith("/.file/id=", StringComparison.Ordinal);

    // NSURL's filePathURL turns a file reference URL into the path URL it currently points at; null when the file is gone.
    internal static string? ResolveReferenceUrl(string url)
    {
        var nsUrl = Msg(Class("NSURL"), Sel("URLWithString:"), NsString(url));
        var resolved = nsUrl == IntPtr.Zero ? IntPtr.Zero : Msg(nsUrl, Sel("filePathURL"));
        return resolved == IntPtr.Zero ? null : Utf8(Msg(resolved, Sel("path")));
    }

    private static IntPtr TiffToPng(IntPtr tiffData)
    {
        if (tiffData == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }
        var rep = Msg(Class("NSBitmapImageRep"), Sel("imageRepWithData:"), tiffData);
        return rep == IntPtr.Zero ? IntPtr.Zero : MsgTypeProps(rep, Sel("representationUsingType:properties:"), BitmapFileTypePng, IntPtr.Zero);
    }

    private static HashSet<string> TypeNames(IntPtr array)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (array == IntPtr.Zero)
        {
            return set;
        }
        var count = (int)MsgNuint(array, Sel("count"));
        for (var i = 0; i < count; i++)
        {
            var s = Utf8(MsgIndex(array, Sel("objectAtIndex:"), (nuint)i));
            if (s is not null)
            {
                set.Add(s);
            }
        }
        return set;
    }

    private static byte[]? DataBytes(IntPtr nsData)
    {
        if (nsData == IntPtr.Zero)
        {
            return null;
        }
        var length = MsgNuint(nsData, Sel("length"));
        var bytes = Msg(nsData, Sel("bytes"));
        if (length == 0 || length > int.MaxValue || bytes == IntPtr.Zero)
        {
            return null;
        }
        var result = new byte[(int)length];
        Marshal.Copy(bytes, result, 0, result.Length);
        return result;
    }

    private static IntPtr NsData(byte[] bytes)
    {
        fixed (byte* p = bytes)
        {
            return MsgPtrCount(Class("NSData"), Sel("dataWithBytes:length:"), (IntPtr)p, (nuint)bytes.Length);
        }
    }

    private static IntPtr Pasteboard() => Msg(Class("NSPasteboard"), Sel("generalPasteboard"));

    private static string? Utf8(IntPtr nsString)
    {
        if (nsString == IntPtr.Zero)
        {
            return null;
        }
        var chars = Msg(nsString, Sel("UTF8String"));
        return chars == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(chars);
    }

    private static IntPtr NsString(string s)
    {
        var utf8 = System.Text.Encoding.UTF8.GetBytes(s + '\0');
        fixed (byte* p = utf8)
        {
            return Msg(Class("NSString"), Sel("stringWithUTF8String:"), (IntPtr)p);
        }
    }

    // UTF-16 keeps embedded NULs in copied text, which stringWithUTF8String: would cut at.
    private static IntPtr NsStringUtf16(string s)
    {
        fixed (char* p = s)
        {
            return MsgPtrCount(Class("NSString"), Sel("stringWithCharacters:length:"), (IntPtr)p, (nuint)s.Length);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private const string Libobjc = "/usr/lib/libobjc.dylib";

    [DllImport(Libobjc, EntryPoint = "sel_registerName")]
    private static extern IntPtr Sel([MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport(Libobjc, EntryPoint = "objc_getClass")]
    private static extern IntPtr Class([MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Msg(IntPtr receiver, IntPtr sel);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Msg(IntPtr receiver, IntPtr sel, IntPtr arg1);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool MsgBool(IntPtr receiver, IntPtr sel, IntPtr arg1);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool MsgBool(IntPtr receiver, IntPtr sel, IntPtr arg1, IntPtr arg2);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern IntPtr MsgIndex(IntPtr receiver, IntPtr sel, nuint index);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern IntPtr MsgPtrCount(IntPtr receiver, IntPtr sel, IntPtr ptr, nuint count);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern IntPtr MsgTypeProps(IntPtr receiver, IntPtr sel, nint type, IntPtr properties);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern nuint MsgNuint(IntPtr receiver, IntPtr sel);

    [DllImport(Libobjc, EntryPoint = "objc_msgSend")]
    private static extern nint MsgNint(IntPtr receiver, IntPtr sel);

    [DllImport(Libobjc, EntryPoint = "objc_autoreleasePoolPush")]
    private static extern IntPtr objc_autoreleasePoolPush();

    [DllImport(Libobjc, EntryPoint = "objc_autoreleasePoolPop")]
    private static extern void objc_autoreleasePoolPop(IntPtr pool);
}
