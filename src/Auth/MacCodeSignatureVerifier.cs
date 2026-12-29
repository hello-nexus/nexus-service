using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Nexus.Service.Auth;

/// <summary>
/// Verified macOS code-signing identity of a running process or on-disk Mach-O binary.
/// </summary>
internal sealed record MacCodeSignatureIdentity(
    bool IsValid,
    string? Identifier,
    string? TeamIdentifier,
    bool IsAdHoc,
    bool IsAppleSigned,
    string? CdHashHex);

/// <summary>
/// Verifies the macOS overlay helper sidecar by its live Security.framework code
/// signature rather than by executable filename alone.
/// </summary>
internal static class MacCodeSignatureVerifier
{
    internal const string ServiceBundleIdentifier = "com.hellonexus.panel.service";
    internal const string OverlayHelperBundleIdentifier = "com.hellonexus.panel.service.overlay-helper";
    internal const string OverlayHelperExecutableName = "nexus-overlay-helper";

    internal static Func<string?>? ExpectedOverlayHelperPathOverride { get; set; }

    internal static string? ResolveExpectedOverlayHelperPath()
    {
        if (ExpectedOverlayHelperPathOverride is not null)
            return ExpectedOverlayHelperPathOverride();
        var dir = AppContext.BaseDirectory;
        return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, OverlayHelperExecutableName);
    }

    internal static bool IsVerifiedOverlayHelper(LoopbackPeerInfo peer)
    {
#if MACOS
        if (!OperatingSystem.IsMacOS() || peer.Pid <= 0 || string.IsNullOrWhiteSpace(peer.ExecutablePath))
            return false;

        var expectedPath = ResolveExpectedOverlayHelperPath();
        if (string.IsNullOrWhiteSpace(expectedPath) || !File.Exists(expectedPath))
            return false;

        var peerSig = InspectProcess(peer.Pid);
        var selfSig = InspectSelf();
        var bundledSig = InspectStaticPath(expectedPath);
        return IsAuthorizedOverlayHelper(
            peerSig,
            selfSig,
            bundledSig,
            ResolveCanonicalPath(peer.ExecutablePath),
            ResolveCanonicalPath(expectedPath));
#else
        return false;
#endif
    }

    /// <summary>
    /// Policy gate for macOS overlay-helper callers. Always requires a valid code
    /// signature carrying <see cref="OverlayHelperBundleIdentifier"/> and the expected
    /// bundle path + CDHash. When this service process (or the bundled helper) carries
    /// a non-ad-hoc Apple Team ID, the live caller must also be Apple-signed under the
    /// exact same Team ID so an ad-hoc or third-party binary can never impersonate it.
    /// </summary>
    internal static bool IsAuthorizedOverlayHelper(
        MacCodeSignatureIdentity? peerSig,
        MacCodeSignatureIdentity? selfSig,
        MacCodeSignatureIdentity? bundledHelperSig,
        string? peerCanonicalPath,
        string? expectedCanonicalPath)
    {
        if (peerSig is null || !peerSig.IsValid)
            return false;

        if (!string.Equals(peerSig.Identifier, OverlayHelperBundleIdentifier, StringComparison.Ordinal))
            return false;

        if (string.IsNullOrWhiteSpace(peerCanonicalPath) || string.IsNullOrWhiteSpace(expectedCanonicalPath))
            return false;

        if (!string.Equals(peerCanonicalPath, expectedCanonicalPath, StringComparison.Ordinal))
            return false;

        if (bundledHelperSig is null || !bundledHelperSig.IsValid)
            return false;

        if (!string.Equals(bundledHelperSig.Identifier, OverlayHelperBundleIdentifier, StringComparison.Ordinal))
            return false;

        if (string.IsNullOrEmpty(peerSig.CdHashHex)
            || !string.Equals(peerSig.CdHashHex, bundledHelperSig.CdHashHex, StringComparison.Ordinal))
        {
            return false;
        }

        // Determine whether an Apple Team ID must be enforced. Only treat selfSig's
        // Team ID as Nexus's team when selfSig is actually our Nexus binary (not e.g.
        // Microsoft's dotnet test host running tests).
        string? requiredTeam = null;
        if (selfSig is { IsValid: true, IsAdHoc: false, IsAppleSigned: true }
            && string.Equals(selfSig.Identifier, ServiceBundleIdentifier, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(selfSig.TeamIdentifier))
        {
            requiredTeam = selfSig.TeamIdentifier;
        }
        else if (bundledHelperSig is { IsAdHoc: false, IsAppleSigned: true }
            && !string.IsNullOrEmpty(bundledHelperSig.TeamIdentifier))
        {
            requiredTeam = bundledHelperSig.TeamIdentifier;
        }

        if (requiredTeam is not null)
        {
            if (peerSig.IsAdHoc || !peerSig.IsAppleSigned)
                return false;
            if (!string.Equals(peerSig.TeamIdentifier, requiredTeam, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

#if MACOS
    private const string SecurityFramework = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationFramework = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint KSecCSDefaultFlags = 0;
    private const uint KSecCSSigningInformation = 1u << 1;
    private const uint KSecCodeSignatureAdhoc = 0x0002u;
    private const uint KCFStringEncodingUtf8 = 0x08000100u;
    private const int KCFNumberSInt32Type = 3;
    private const int KCFNumberSInt64Type = 4;

    private static readonly Lazy<MacSecuritySymbols?> Symbols = new(LoadSymbols);

    private sealed class MacSecuritySymbols
    {
        public IntPtr DictKeyCallBacks;
        public IntPtr DictValueCallBacks;
        public IntPtr GuestAttributePid;
        public IntPtr CodeInfoIdentifier;
        public IntPtr CodeInfoTeamIdentifier;
        public IntPtr CodeInfoFlags;
        public IntPtr CodeInfoUnique;
        public IntPtr AppleGenericRequirement;
    }

    private static MacSecuritySymbols? LoadSymbols()
    {
        try
        {
            var cf = NativeLibrary.Load(CoreFoundationFramework);
            var sec = NativeLibrary.Load(SecurityFramework);
            IntPtr ReadCfStringExport(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(sec, name));

            var reqText = CreateCfString("anchor apple generic");
            IntPtr appleReq = IntPtr.Zero;
            try
            {
                if (reqText != IntPtr.Zero)
                    SecRequirementCreateWithString(reqText, KSecCSDefaultFlags, out appleReq);
            }
            finally
            {
                if (reqText != IntPtr.Zero) CFRelease(reqText);
            }

            return new MacSecuritySymbols
            {
                DictKeyCallBacks = NativeLibrary.GetExport(cf, "kCFTypeDictionaryKeyCallBacks"),
                DictValueCallBacks = NativeLibrary.GetExport(cf, "kCFTypeDictionaryValueCallBacks"),
                GuestAttributePid = ReadCfStringExport("kSecGuestAttributePid"),
                CodeInfoIdentifier = ReadCfStringExport("kSecCodeInfoIdentifier"),
                CodeInfoTeamIdentifier = ReadCfStringExport("kSecCodeInfoTeamIdentifier"),
                CodeInfoFlags = ReadCfStringExport("kSecCodeInfoFlags"),
                CodeInfoUnique = ReadCfStringExport("kSecCodeInfoUnique"),
                AppleGenericRequirement = appleReq,
            };
        }
        catch
        {
            return null;
        }
    }

    internal static string ResolveCanonicalPath(string path)
    {
        var ptr = realpath(path, IntPtr.Zero);
        if (ptr != IntPtr.Zero)
        {
            try
            {
                var resolved = Marshal.PtrToStringUTF8(ptr);
                if (!string.IsNullOrEmpty(resolved))
                    return resolved;
            }
            finally
            {
                free(ptr);
            }
        }
        return Path.GetFullPath(path);
    }

    internal static MacCodeSignatureIdentity? InspectSelf()
    {
        if (Symbols.Value is not { } syms)
            return null;

        if (SecCodeCopySelf(KSecCSDefaultFlags, out var selfCode) != 0 || selfCode == IntPtr.Zero)
            return null;
        try
        {
            return InspectDynamicCode(selfCode, syms);
        }
        finally
        {
            CFRelease(selfCode);
        }
    }

    internal static unsafe MacCodeSignatureIdentity? InspectProcess(int pid)
    {
        if (pid <= 0 || Symbols.Value is not { } syms)
            return null;

        var pidNum = CFNumberCreate(IntPtr.Zero, KCFNumberSInt32Type, ref pid);
        if (pidNum == IntPtr.Zero)
            return null;
        try
        {
            IntPtr key = syms.GuestAttributePid;
            IntPtr val = pidNum;
            var attrs = CFDictionaryCreate(
                IntPtr.Zero,
                &key,
                &val,
                1,
                syms.DictKeyCallBacks,
                syms.DictValueCallBacks);
            if (attrs == IntPtr.Zero)
                return null;
            try
            {
                if (SecCodeCopyGuestWithAttributes(IntPtr.Zero, attrs, KSecCSDefaultFlags, out var guest) != 0 || guest == IntPtr.Zero)
                    return null;
                try
                {
                    return InspectDynamicCode(guest, syms);
                }
                finally
                {
                    CFRelease(guest);
                }
            }
            finally
            {
                CFRelease(attrs);
            }
        }
        finally
        {
            CFRelease(pidNum);
        }
    }

    internal static MacCodeSignatureIdentity? InspectStaticPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Symbols.Value is not { } syms)
            return null;

        var utf8 = Encoding.UTF8.GetBytes(path);
        var url = CFURLCreateFromFileSystemRepresentation(IntPtr.Zero, utf8, utf8.Length, 0);
        if (url == IntPtr.Zero)
            return null;
        try
        {
            if (SecStaticCodeCreateWithPath(url, KSecCSDefaultFlags, out var staticCode) != 0 || staticCode == IntPtr.Zero)
                return null;
            try
            {
                var isValid = SecStaticCodeCheckValidity(staticCode, KSecCSDefaultFlags, IntPtr.Zero) == 0;
                var isAppleSigned = isValid
                    && syms.AppleGenericRequirement != IntPtr.Zero
                    && SecStaticCodeCheckValidity(staticCode, KSecCSDefaultFlags, syms.AppleGenericRequirement) == 0;
                return ReadSigningInfo(staticCode, isValid, isAppleSigned, syms);
            }
            finally
            {
                CFRelease(staticCode);
            }
        }
        finally
        {
            CFRelease(url);
        }
    }

    private static MacCodeSignatureIdentity? InspectDynamicCode(IntPtr code, MacSecuritySymbols syms)
    {
        var isValid = SecCodeCheckValidity(code, KSecCSDefaultFlags, IntPtr.Zero) == 0;
        var isAppleSigned = isValid
            && syms.AppleGenericRequirement != IntPtr.Zero
            && SecCodeCheckValidity(code, KSecCSDefaultFlags, syms.AppleGenericRequirement) == 0;

        if (SecCodeCopyStaticCode(code, KSecCSDefaultFlags, out var staticCode) != 0 || staticCode == IntPtr.Zero)
            return null;
        try
        {
            return ReadSigningInfo(staticCode, isValid, isAppleSigned, syms);
        }
        finally
        {
            CFRelease(staticCode);
        }
    }

    private static MacCodeSignatureIdentity? ReadSigningInfo(
        IntPtr staticCode,
        bool isValid,
        bool isAppleSigned,
        MacSecuritySymbols syms)
    {
        if (SecCodeCopySigningInformation(staticCode, KSecCSSigningInformation, out var info) != 0 || info == IntPtr.Zero)
            return null;
        try
        {
            var identifier = ReadDictString(info, syms.CodeInfoIdentifier);
            var teamId = ReadDictString(info, syms.CodeInfoTeamIdentifier);
            var flags = ReadDictUInt32(info, syms.CodeInfoFlags);
            var cdHash = ReadDictDataHex(info, syms.CodeInfoUnique);
            var isAdHoc = (flags & KSecCodeSignatureAdhoc) != 0;
            return new MacCodeSignatureIdentity(
                IsValid: isValid,
                Identifier: identifier,
                TeamIdentifier: teamId,
                IsAdHoc: isAdHoc,
                IsAppleSigned: isAppleSigned,
                CdHashHex: cdHash);
        }
        finally
        {
            CFRelease(info);
        }
    }

    private static IntPtr CreateCfString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value + '\0');
        return CFStringCreateWithCString(IntPtr.Zero, bytes, KCFStringEncodingUtf8);
    }

    private static string? ReadDictString(IntPtr dict, IntPtr key)
    {
        var cf = CFDictionaryGetValue(dict, key);
        if (cf == IntPtr.Zero || CFGetTypeID(cf) != CFStringGetTypeID())
            return null;
        var len = CFStringGetLength(cf);
        var maxSize = CFStringGetMaximumSizeForEncoding(len, KCFStringEncodingUtf8) + 1;
        if (maxSize <= 0 || maxSize > 65536)
            return null;
        var buf = new byte[maxSize];
        if (CFStringGetCString(cf, buf, buf.Length, KCFStringEncodingUtf8) == 0)
            return null;
        var nul = Array.IndexOf(buf, (byte)0);
        return Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : buf.Length);
    }

    private static uint ReadDictUInt32(IntPtr dict, IntPtr key)
    {
        var cf = CFDictionaryGetValue(dict, key);
        if (cf == IntPtr.Zero || CFGetTypeID(cf) != CFNumberGetTypeID())
            return 0;
        if (CFNumberGetValue(cf, KCFNumberSInt64Type, out long raw) == 0)
            return 0;
        return unchecked((uint)raw);
    }

    private static string? ReadDictDataHex(IntPtr dict, IntPtr key)
    {
        var cf = CFDictionaryGetValue(dict, key);
        if (cf == IntPtr.Zero || CFGetTypeID(cf) != CFDataGetTypeID())
            return null;
        var len = (int)CFDataGetLength(cf);
        if (len <= 0 || len > 128)
            return null;
        var ptr = CFDataGetBytePtr(cf);
        if (ptr == IntPtr.Zero)
            return null;
        var bytes = new byte[len];
        Marshal.Copy(ptr, bytes, 0, len);
        return Convert.ToHexStringLower(bytes);
    }

    [DllImport(SecurityFramework)]
    private static extern int SecCodeCopySelf(uint flags, out IntPtr selfCode);

    [DllImport(SecurityFramework)]
    private static extern int SecCodeCopyGuestWithAttributes(IntPtr host, IntPtr attributes, uint flags, out IntPtr guest);

    [DllImport(SecurityFramework)]
    private static extern int SecCodeCheckValidity(IntPtr code, uint flags, IntPtr requirement);

    [DllImport(SecurityFramework)]
    private static extern int SecCodeCopyStaticCode(IntPtr code, uint flags, out IntPtr staticCode);

    [DllImport(SecurityFramework)]
    private static extern int SecCodeCopySigningInformation(IntPtr staticCode, uint flags, out IntPtr information);

    [DllImport(SecurityFramework)]
    private static extern int SecStaticCodeCreateWithPath(IntPtr path, uint flags, out IntPtr staticCode);

    [DllImport(SecurityFramework)]
    private static extern int SecStaticCodeCheckValidity(IntPtr staticCode, uint flags, IntPtr requirement);

    [DllImport(SecurityFramework)]
    private static extern int SecRequirementCreateWithString(IntPtr text, uint flags, out IntPtr requirement);

    [DllImport(CoreFoundationFramework)]
    private static extern void CFRelease(IntPtr cf);

    [DllImport(CoreFoundationFramework)]
    private static extern nuint CFGetTypeID(IntPtr cf);

    [DllImport(CoreFoundationFramework)]
    private static extern nuint CFStringGetTypeID();

    [DllImport(CoreFoundationFramework)]
    private static extern nuint CFNumberGetTypeID();

    [DllImport(CoreFoundationFramework)]
    private static extern nuint CFDataGetTypeID();

    [DllImport(CoreFoundationFramework)]
    private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, byte[] cStr, uint encoding);

    [DllImport(CoreFoundationFramework)]
    private static extern nint CFStringGetLength(IntPtr theString);

    [DllImport(CoreFoundationFramework)]
    private static extern nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);

    [DllImport(CoreFoundationFramework)]
    private static extern byte CFStringGetCString(IntPtr theString, byte[] buffer, nint bufferSize, uint encoding);

    [DllImport(CoreFoundationFramework)]
    private static extern IntPtr CFNumberCreate(IntPtr allocator, nint theType, ref int valuePtr);

    [DllImport(CoreFoundationFramework)]
    private static extern byte CFNumberGetValue(IntPtr number, nint theType, out long valuePtr);

    [DllImport(CoreFoundationFramework)]
    private static extern unsafe IntPtr CFDictionaryCreate(
        IntPtr allocator, IntPtr* keys, IntPtr* values, nint numValues, IntPtr keyCallBacks, IntPtr valueCallBacks);

    [DllImport(CoreFoundationFramework)]
    private static extern IntPtr CFDictionaryGetValue(IntPtr theDict, IntPtr key);

    [DllImport(CoreFoundationFramework)]
    private static extern nint CFDataGetLength(IntPtr theData);

    [DllImport(CoreFoundationFramework)]
    private static extern IntPtr CFDataGetBytePtr(IntPtr theData);

    [DllImport(CoreFoundationFramework)]
    private static extern IntPtr CFURLCreateFromFileSystemRepresentation(IntPtr allocator, byte[] buffer, nint bufLen, byte isDirectory);

    [DllImport("libc", CharSet = CharSet.Ansi)]
    private static extern IntPtr realpath(string path, IntPtr resolvedPath);

    [DllImport("libc")]
    private static extern void free(IntPtr ptr);
#endif
}
