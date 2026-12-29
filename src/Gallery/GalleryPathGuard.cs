using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Nexus.Service.Gallery;

/// <summary>
/// Path canonicalization, symlink/reparse-point confinement, handle-level
/// TOCTOU verification, and magic-byte content validation for gallery files
/// (audit H4).
/// </summary>
public static class GalleryPathGuard
{
    private static readonly StringComparison PathComparison =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>
    /// Rejects device namespaces and NUL bytes before touching the filesystem.
    /// </summary>
    public static bool IsSafeRawPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.IndexOf('\0') >= 0) return false;
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.StartsWith(@"\??\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return false;
        }
        return Path.IsPathFullyQualified(path);
    }

    /// <summary>
    /// Rejects a target whose leaf itself is a symlink or reparse point (so a user
    /// cannot register a symlink pointing to a privileged file or folder), then
    /// canonicalizes the path via the OS (<c>realpath</c> / <c>GetFinalPathNameByHandle</c>).
    /// </summary>
    public static bool TryCanonicalizeSourceRoot(string rawPath, bool isDirectory, out string canonical, out string error)
    {
        canonical = "";
        error = "invalid path";

        if (!IsSafeRawPath(rawPath))
        {
            error = "path must be a standard absolute path";
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
        }
        catch
        {
            return false;
        }

        // Refuse if the source target itself is a symlink or reparse point.
        if (IsReparsePoint(normalized))
        {
            error = "symlinks and reparse points cannot be added as gallery sources";
            return false;
        }

        if (!TryCanonicalizeExistingPath(normalized, isDirectory, out canonical))
        {
            error = isDirectory ? "folder not found" : "file not found";
            return false;
        }

        canonical = Path.TrimEndingDirectorySeparator(canonical);
        error = "";
        return true;
    }

    /// <summary>
    /// True if <paramref name="path"/> itself is a symlink or NTFS reparse point.
    /// </summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True when <paramref name="candidateCanonical"/> is strictly inside
    /// <paramref name="rootCanonical"/> (or equal to it for a single-file source).
    /// </summary>
    public static bool IsWithinRoot(string candidateCanonical, string rootCanonical, bool isFileSource)
    {
        if (string.IsNullOrEmpty(candidateCanonical) || string.IsNullOrEmpty(rootCanonical))
            return false;

        var cand = Path.TrimEndingDirectorySeparator(candidateCanonical);
        var root = Path.TrimEndingDirectorySeparator(rootCanonical);

        if (isFileSource)
        {
            return string.Equals(cand, root, PathComparison);
        }

        if (string.Equals(cand, root, PathComparison))
            return true;

        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return cand.StartsWith(prefix, PathComparison);
    }

    /// <summary>
    /// Checks whether a file or directory inside a gallery source root is a symlink/reparse
    /// point that escapes <paramref name="canonicalRoot"/> (or cannot be resolved).
    /// Also checks every intermediate directory between <paramref name="canonicalRoot"/> and
    /// <paramref name="candidatePath"/>.
    /// </summary>
    public static bool EscapesRoot(string candidatePath, string canonicalRoot, bool isFileSource)
    {
        if (string.IsNullOrEmpty(candidatePath) || string.IsNullOrEmpty(canonicalRoot))
            return true;

        // First verify the candidate's canonical final path stays within canonicalRoot.
        var isDir = Directory.Exists(candidatePath);
        if (!TryCanonicalizeExistingPath(candidatePath, isDir, out var finalPath))
            return true;

        if (!IsWithinRoot(finalPath, canonicalRoot, isFileSource))
            return true;

        // Walk each component below canonicalRoot; if any component is a reparse point,
        // confirm its resolved target also stays strictly inside canonicalRoot.
        if (!isFileSource)
        {
            var rootPrefix = Path.TrimEndingDirectorySeparator(canonicalRoot);
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            if (full.StartsWith(rootPrefix, PathComparison))
            {
                var rel = full.Length > rootPrefix.Length
                    ? full[rootPrefix.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    : "";
                var current = rootPrefix;
                foreach (var segment in rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, segment);
                    if (IsReparsePoint(current))
                    {
                        var segIsDir = Directory.Exists(current);
                        if (!TryCanonicalizeExistingPath(current, segIsDir, out var target)
                            || !IsWithinRoot(target, canonicalRoot, isFileSource: false))
                        {
                            return true;
                        }
                    }
                }
            }
        }
        else if (IsReparsePoint(candidatePath))
        {
            // Single-file sources must never be symlinks/reparse points.
            return true;
        }

        return false;
    }

    /// <summary>
    /// Opens a gallery media file under the owning user's OS security context, verifies
    /// the opened handle's canonical path stays within <paramref name="canonicalRoot"/>
    /// (defeating TOCTOU symlink swaps), and validates media magic bytes before returning
    /// the readable stream positioned at byte 0.
    /// </summary>
    public static FileStream? TryOpenValidatedMedia(
        string filePath,
        string canonicalRoot,
        bool isFileSource,
        string? ownerUserId,
        int? sessionId = null)
    {
        try
        {
            return GalleryUserAccess.RunAsUser(ownerUserId, sessionId, () =>
            {
                if (EscapesRoot(filePath, canonicalRoot, isFileSource))
                    return null;

                FileStream? stream = null;
                try
                {
                    stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

                    // Verify the ALREADY-OPENED file handle's final path stays within canonicalRoot.
                    if (!TryGetHandleFinalPath(stream.SafeFileHandle, out var handlePath)
                        || !IsWithinRoot(handlePath, canonicalRoot, isFileSource))
                    {
                        stream.Dispose();
                        return null;
                    }

                    // Probe magic bytes from the same opened handle (also forces cloud placeholder hydration).
                    var header = new byte[16];
                    var totalRead = 0;
                    while (totalRead < header.Length)
                    {
                        var n = stream.Read(header, totalRead, header.Length - totalRead);
                        if (n <= 0) break;
                        totalRead += n;
                    }

                    if (!HasValidMediaMagic(header.AsSpan(0, totalRead), filePath))
                    {
                        stream.Dispose();
                        return null;
                    }

                    stream.Position = 0;
                    return stream;
                }
                catch
                {
                    stream?.Dispose();
                    return null;
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Validates that <paramref name="header"/> starts with the magic bytes of a supported
    /// image or video container format matching the file's extension class.
    /// </summary>
    public static bool HasValidMediaMagic(ReadOnlySpan<byte> header, string filePath)
    {
        if (header.Length < 2) return false;
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,
            ".png" => header.Length >= 8
                && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
                && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A,
            ".gif" => header.Length >= 6
                && header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F'
                && header[3] == (byte)'8' && (header[4] == (byte)'7' || header[4] == (byte)'9') && header[5] == (byte)'a',
            ".webp" => header.Length >= 12
                && header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
                && header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P',
            ".bmp" => header[0] == (byte)'B' && header[1] == (byte)'M',
            ".avif" => IsIsoBmffBox(header, "ftyp"),
            ".mp4" or ".m4v" => IsIsoBmffBox(header, "ftyp"),
            ".mov" => IsIsoBmffBox(header, "ftyp") || IsIsoBmffBox(header, "moov")
                || IsIsoBmffBox(header, "mdat") || IsIsoBmffBox(header, "wide") || IsIsoBmffBox(header, "free"),
            ".webm" => header.Length >= 4
                && header[0] == 0x1A && header[1] == 0x45 && header[2] == 0xDF && header[3] == 0xA3,
            _ => false,
        };
    }

    private static bool IsIsoBmffBox(ReadOnlySpan<byte> header, string fourCc)
    {
        return header.Length >= 8
            && header[4] == (byte)fourCc[0]
            && header[5] == (byte)fourCc[1]
            && header[6] == (byte)fourCc[2]
            && header[7] == (byte)fourCc[3];
    }

    public static bool TryCanonicalizeExistingPath(string path, bool isDirectory, out string canonical)
    {
        canonical = "";
        try
        {
#if WINDOWS
            if (OperatingSystem.IsWindows())
            {
                const uint FileFlagBackupSemantics = 0x02000000;
                const uint FileShareAll = 0x00000007;
                const uint OpenExisting = 3;
                var h = CreateFileW(
                    path,
                    0, // metadata-only query
                    FileShareAll,
                    IntPtr.Zero,
                    OpenExisting,
                    isDirectory ? FileFlagBackupSemantics : 0,
                    IntPtr.Zero);
                if (h == IntPtr.Zero || h == new IntPtr(-1))
                    return false;
                try
                {
                    return TryGetWindowsFinalPath(h, out canonical);
                }
                finally
                {
                    CloseHandle(h);
                }
            }
#else
            var ptr = realpath(path, IntPtr.Zero);
            if (ptr == IntPtr.Zero)
                return false;
            try
            {
                canonical = Marshal.PtrToStringUTF8(ptr) ?? "";
                return canonical.Length > 0;
            }
            finally
            {
                free(ptr);
            }
#endif
        }
        catch
        {
            return false;
        }
#if WINDOWS
        return false;
#endif
    }

    public static bool TryGetHandleFinalPath(SafeFileHandle handle, out string canonical)
    {
        canonical = "";
        if (handle.IsInvalid || handle.IsClosed) return false;
        try
        {
#if WINDOWS
            if (OperatingSystem.IsWindows())
            {
                return TryGetWindowsFinalPath(handle.DangerousGetHandle(), out canonical);
            }
#elif MACOS
            if (OperatingSystem.IsMacOS())
            {
                // Fixed-arity libproc call (safe on Apple Silicon arm64, unlike variadic fcntl).
                const int ProcPidFdVnodePathInfo = 2;
                const int SizeOfVnodeFdInfoWithPath = 1200;
                const int OffsetVipPath = 176;
                const int MaxPathLen = 1024;
                var buf = new byte[SizeOfVnodeFdInfoWithPath];
                var fd = (int)handle.DangerousGetHandle();
                var n = proc_pidfdinfo(Environment.ProcessId, fd, ProcPidFdVnodePathInfo, buf, SizeOfVnodeFdInfoWithPath);
                if (n < OffsetVipPath + 1)
                    return false;
                var nul = Array.IndexOf(buf, (byte)0, OffsetVipPath, Math.Min(MaxPathLen, buf.Length - OffsetVipPath));
                var len = nul >= 0 ? nul - OffsetVipPath : Math.Min(MaxPathLen, buf.Length - OffsetVipPath);
                canonical = Encoding.UTF8.GetString(buf, OffsetVipPath, len);
                return canonical.Length > 0;
            }
#elif LINUX
            if (OperatingSystem.IsLinux())
            {
                var fd = (int)handle.DangerousGetHandle();
                var target = File.ResolveLinkTarget($"/proc/self/fd/{fd}", returnFinalTarget: false)?.FullName;
                if (string.IsNullOrEmpty(target))
                    return false;
                canonical = target;
                return true;
            }
#endif
        }
        catch
        {
            return false;
        }
        return false;
    }

#if WINDOWS
    private static bool TryGetWindowsFinalPath(IntPtr hFile, out string canonical)
    {
        canonical = "";
        const uint FileNameNormalized = 0x0;
        var len = GetFinalPathNameByHandleW(hFile, null, 0, FileNameNormalized);
        if (len == 0) return false;
        var chars = new char[len + 1];
        var actual = GetFinalPathNameByHandleW(hFile, chars, (uint)chars.Length, FileNameNormalized);
        if (actual == 0 || actual >= chars.Length) return false;
        var raw = new string(chars, 0, (int)actual);
        if (raw.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            raw = @"\\" + raw[8..];
        else if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
            raw = raw[4..];
        canonical = Path.TrimEndingDirectorySeparator(raw);
        return canonical.Length > 0;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(
        IntPtr hFile, [Out] char[]? lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
#else
    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolvedPath);

    [DllImport("libc")]
    private static extern void free(IntPtr ptr);
#endif

#if MACOS
    [DllImport("libproc.dylib", SetLastError = true)]
    private static extern int proc_pidfdinfo(int pid, int fd, int flavor, [Out] byte[] buffer, int buffersize);
#endif
}
