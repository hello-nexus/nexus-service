using System.Runtime.InteropServices;
using Nexus.Service.Platform.Clipboard.History;
using Xunit;

namespace Nexus.Service.Tests.Clipboard;

public sealed class MacClipboardSurfaceTests
{
    [Theory]
    [InlineData("file:///.file/id=6571367.346172056", true)]
    [InlineData("file:///.file/id=1.2/", true)]
    [InlineData("file:///Users/me/a%20b.jar", false)]
    [InlineData("file:///Users/me/.file/id=1.2", false)]
    public void IsFileReferenceUrl_MatchesOnlyFinderReferenceIds(string url, bool expected)
        => Assert.Equal(expected, MacClipboardSurface.IsFileReferenceUrl(new Uri(url)));

    [Fact]
    public void ResolveReferenceUrl_ResolvesALiveFile_AndReturnsNullOnceItIsGone()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }
        NativeLibrary.Load("/System/Library/Frameworks/Foundation.framework/Foundation");
        var path = Path.Combine(Path.GetTempPath(), "nexus-clip-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, "x");
        try
        {
            var reference = ReferenceUrlOf(path);
            Assert.StartsWith("file:///.file/id=", reference);

            // The temp dir may sit behind a symlink, so only the file name is compared.
            var resolved = MacClipboardSurface.ResolveReferenceUrl(reference);
            Assert.NotNull(resolved);
            Assert.EndsWith(Path.GetFileName(path), resolved);
            Assert.True(File.Exists(resolved));

            File.Delete(path);
            Assert.Null(MacClipboardSurface.ResolveReferenceUrl(reference));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string ReferenceUrlOf(string path)
    {
        var pathString = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            var nsPath = Msg(Class("NSString"), Sel("stringWithUTF8String:"), pathString);
            var url = Msg(Class("NSURL"), Sel("fileURLWithPath:"), nsPath);
            var reference = Msg(url, Sel("fileReferenceURL"));
            return Marshal.PtrToStringUTF8(Msg(Msg(reference, Sel("absoluteString")), Sel("UTF8String")))!;
        }
        finally
        {
            Marshal.FreeCoTaskMem(pathString);
        }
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
}
