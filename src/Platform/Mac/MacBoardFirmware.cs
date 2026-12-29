using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Nexus.Service.Platform.Mac;

/// <summary>The Mac's model identifier and system firmware version, each read as one named value: the device tree node they sit in also holds unique ids.</summary>
internal static partial class MacBoardFirmware
{
    private const string IOKitFramework = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint KCfStringEncodingUtf8 = 0x08000100;

    public static string? ModelIdentifier()
    {
        try
        {
            var buffer = new byte[256];
            var size = (nuint)buffer.Length;
            return sysctlbyname("hw.model", buffer, ref size, IntPtr.Zero, 0) == 0 ? Text(buffer.AsSpan(0, (int)size)) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string? SystemFirmwareVersion()
    {
        uint entry = 0;
        IntPtr key = IntPtr.Zero, value = IntPtr.Zero;
        try
        {
            entry = IORegistryEntryFromPath(0, "IODeviceTree:/chosen");
            key = CFStringCreateWithCString(IntPtr.Zero, "system-firmware-version", KCfStringEncodingUtf8);
            if (entry == 0 || key == IntPtr.Zero)
            {
                return null;
            }
            value = IORegistryEntryCreateCFProperty(entry, key, IntPtr.Zero, 0);
            // A wrong CF type crashes in native code, where a managed catch cannot reach it.
            if (value == IntPtr.Zero || CFGetTypeID(value) != CFDataGetTypeID())
            {
                return null;
            }
            var bytes = new byte[(int)CFDataGetLength(value)];
            Marshal.Copy(CFDataGetBytePtr(value), bytes, 0, bytes.Length);
            return Text(bytes);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (value != IntPtr.Zero)
            {
                CFRelease(value);
            }
            if (key != IntPtr.Zero)
            {
                CFRelease(key);
            }
            if (entry != 0)
            {
                _ = IOObjectRelease(entry);
            }
        }
    }

    private static string Text(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }

    [LibraryImport("libSystem.dylib", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sysctlbyname(string name, byte[] oldp, ref nuint oldlenp, IntPtr newp, nuint newlen);

    [LibraryImport(IOKitFramework, StringMarshalling = StringMarshalling.Utf8)]
    private static partial uint IORegistryEntryFromPath(uint mainPort, string path);

    [LibraryImport(IOKitFramework)]
    private static partial IntPtr IORegistryEntryCreateCFProperty(uint entry, IntPtr key, IntPtr allocator, uint options);

    [LibraryImport(IOKitFramework)]
    private static partial int IOObjectRelease(uint obj);

    [LibraryImport(CoreFoundation, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr CFStringCreateWithCString(IntPtr allocator, string str, uint encoding);

    [LibraryImport(CoreFoundation)]
    private static partial nuint CFGetTypeID(IntPtr obj);

    [LibraryImport(CoreFoundation)]
    private static partial nuint CFDataGetTypeID();

    [LibraryImport(CoreFoundation)]
    private static partial nint CFDataGetLength(IntPtr data);

    [LibraryImport(CoreFoundation)]
    private static partial IntPtr CFDataGetBytePtr(IntPtr data);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(IntPtr obj);
}
