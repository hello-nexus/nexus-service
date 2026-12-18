using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Nexus.Service.Persistence;

/// <summary>
/// Crash-safe text/JSON writer. Writes the payload to "&lt;path&gt;.tmp",
/// flushes it to disk, then renames it onto the target. If the target already
/// exists, uses File.Replace (preserves ACLs on Windows), optionally keeping the
/// previous version at "&lt;path&gt;.bak". If not, falls back to File.Move.
///
/// On Windows File.Replace is several steps, and a stop between them can leave the target
/// missing with the complete new version still at "&lt;path&gt;.tmp". A caller that must never see
/// that passes <c>renameOver</c>. Where the file system has no POSIX rename (before Windows 10 1709, FAT,
/// some network shares) that is MoveFileEx, and File.Replace only when a delete-shared handle refuses it.
///
/// On Unix, when <c>flushToDisk</c> is true, also <c>fsync</c>s the parent directory
/// after the rename so the directory entry itself survives power loss.
/// </summary>
public static partial class AtomicJsonFile
{
    /// <summary>The scratch file <see cref="Write"/> stages into. Exposed so a
    /// caller that must set permissions on the bytes BEFORE they are written
    /// restricts the file this actually writes, not a guess at its name.</summary>
    public static string TempPathFor(string path) => path + ".tmp";

    public static string BackupPathFor(string path) => path + ".bak";

    /// <param name="keepBackup">Keeps the replaced version at <see cref="BackupPathFor"/>.</param>
    /// <param name="flushToDisk">False only for rebuildable caches.</param>
    /// <param name="renameOver">Replaces an existing target with one rename instead of File.Replace, also while another process holds it open with delete sharing. The result carries the temp file's ACL (the target's in the File.Replace fallback), and no backup is kept.</param>
    /// <param name="restrictToOwner">On Unix, creates the temp file with 0600 mode (no TOCTOU window) and fails closed if mode cannot be applied.</param>
    public static void Write(
        string path,
        string contents,
        bool keepBackup = false,
        bool flushToDisk = true,
        bool restrictToOwner = false,
        bool renameOver = false)
    {
        Write(
            path,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(contents),
            keepBackup,
            flushToDisk,
            restrictToOwner,
            renameOver);
    }

    public static void Write(
        string path,
        byte[] contents,
        bool keepBackup = false,
        bool flushToDisk = true,
        bool restrictToOwner = false,
        bool renameOver = false)
    {
        var tmp = TempPathFor(path);
        // FileMode.Create truncates an existing tmp in place, keeping any ACL set on it beforehand.
        Retry(() =>
        {
            FileStream fs;
            if (!OperatingSystem.IsWindows() && restrictToOwner)
            {
                const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var options = new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = ownerOnly,
                };
                fs = new FileStream(tmp, options);
                // Tighten mode in case tmp already existed from a prior interrupted write.
                File.SetUnixFileMode(tmp, ownerOnly);
            }
            else
            {
                if (OperatingSystem.IsWindows() && File.Exists(tmp) && (File.GetAttributes(tmp) & KeptAttributes) != 0)
                {
                    // CreateFile with CREATE_ALWAYS refuses a hidden or system file; a temp left over from RenameOver can be one.
                    File.SetAttributes(tmp, FileAttributes.Normal);
                }
                fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None);
            }

            using (fs)
            {
                fs.Write(contents, 0, contents.Length);
                if (flushToDisk)
                {
                    fs.Flush(flushToDisk: true);
                }
            }
        });
        Retry(() =>
        {
            if (renameOver)
                RenameOver(tmp, path);
            else if (File.Exists(path))
                File.Replace(tmp, path, keepBackup ? BackupPathFor(path) : null);
            else
                File.Move(tmp, path);
        }, retryAccessDenied: renameOver);

        if (flushToDisk)
        {
            FsyncParent(path);
        }
    }

    /// <summary>Finishes a <see cref="Write"/> with <c>renameOver</c> stopped after its temp file was complete: flushes it and renames it onto <paramref name="path"/>, never rewriting it.</summary>
    internal static void RenameWrittenOver(string tmp, string path)
    {
        Retry(() =>
        {
            using var fs = new FileStream(tmp, FileMode.Open, FileAccess.Write, FileShare.Read);
            fs.Flush(flushToDisk: true);
        });
        Retry(() => RenameOver(tmp, path), retryAccessDenied: true);
        FsyncParent(path);
    }

    /// <summary>Renames a hard link onto <paramref name="path"/>. Leaves out the metadata copy and File.Replace of <see cref="RenameOver"/>, which would change the file the link shares.</summary>
    internal static void RenameLinkOver(string link, string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(link, path, overwrite: true);
            return;
        }
        Retry(() => RenameOverOnWindows(link, path, TryPosixRename, static (t, p) => File.Move(t, p, overwrite: true),
            static (_, p) => throw new UnauthorizedAccessException($"{Path.GetFileName(p)} is held open")), retryAccessDenied: true);
    }

    private static void FsyncParent(string path)
    {
        var parentDir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!OperatingSystem.IsWindows() && !string.IsNullOrEmpty(parentDir))
        {
            FsyncDirectoryUnix(parentDir);
        }
    }

    private static void RenameOver(string tmp, string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(tmp, path, overwrite: true);
            return;
        }
        if (File.Exists(path))
        {
            // A rename carries the temp file's metadata, where ReplaceFile keeps these of the file it replaces.
            var old = new FileInfo(path);
            File.SetCreationTimeUtc(tmp, old.CreationTimeUtc);
            if ((old.Attributes & KeptAttributes) != 0)
            {
                File.SetAttributes(tmp, File.GetAttributes(tmp) | (old.Attributes & KeptAttributes));
            }
        }
        RenameOverOnWindows(tmp, path, TryPosixRename, static (t, p) => File.Move(t, p, overwrite: true), static (t, p) => File.Replace(t, p, null));
    }

    /// <summary>
    /// POSIX rename first; where the file system lacks it, MoveFileEx. File.Replace can leave no target if stopped midway, so
    /// it runs only where MoveFileEx is refused by a handle open with delete sharing, which it gets past. The steps are
    /// parameters so the order is testable on any OS.
    /// </summary>
    internal static void RenameOverOnWindows(
        string tmp,
        string path,
        Func<string, string, bool> posixRename,
        Action<string, string> moveFileEx,
        Action<string, string> replaceFile)
    {
        if (posixRename(tmp, path))
        {
            return;
        }
        try
        {
            moveFileEx(tmp, path);
        }
        catch (UnauthorizedAccessException) when (File.Exists(path) && File.Exists(tmp))
        {
            replaceFile(tmp, path);
        }
    }

    private const FileAttributes KeptAttributes = FileAttributes.Hidden | FileAttributes.System;

    private const uint DeleteAccess = 0x00010000;
    private const uint SynchronizeAccess = 0x00100000;
    private const uint ShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const int FileRenameInfoEx = 22;
    private const uint RenameReplaceIfExists = 0x1;
    private const uint RenamePosixSemantics = 0x2;

    /// <summary>
    /// One rename that replaces <paramref name="path"/> even while another process has it open with delete sharing, as
    /// scanners and indexers do; MoveFileEx refuses that, and ReplaceFile gets past it in several steps. False when the
    /// file system does not offer it.
    /// </summary>
    private static bool TryPosixRename(string tmp, string path)
    {
        using var handle = CreateFileW(tmp, DeleteAccess | SynchronizeAccess, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw WindowsError(Marshal.GetLastPInvokeError(), tmp);
        }
        var target = Path.GetFullPath(path);
        // FILE_RENAME_INFO: DWORD Flags; HANDLE RootDirectory (pointer-aligned); DWORD FileNameLength (bytes);
        // WCHAR FileName[] (NUL-terminated). RootDirectory stays NULL, so FileName is an absolute path.
        var lengthOffset = 2 * IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(uint);
        var info = new byte[nameOffset + (target.Length + 1) * sizeof(char)];
        BinaryPrimitives.WriteUInt32LittleEndian(info, RenameReplaceIfExists | RenamePosixSemantics);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(lengthOffset), (uint)(target.Length * sizeof(char)));
        MemoryMarshal.AsBytes(target.AsSpan()).CopyTo(info.AsSpan(nameOffset));
        if (SetFileInformationByHandle(handle, FileRenameInfoEx, info, (uint)info.Length))
        {
            return true;
        }
        var error = Marshal.GetLastPInvokeError();
        // ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED, ERROR_INVALID_PARAMETER: no FileRenameInfoEx on this OS or file system.
        if (error is 1 or 50 or 87)
        {
            return false;
        }
        throw WindowsError(error, path);
    }

    private static Exception WindowsError(int error, string path)
    {
        var message = $"{Marshal.GetPInvokeErrorMessage(error)} ({Path.GetFileName(path)})";
        return error switch
        {
            2 => new FileNotFoundException(message, path),
            3 => new DirectoryNotFoundException(message),
            5 => new UnauthorizedAccessException(message),
            _ => new IOException(message, unchecked((int)0x80070000 | error)),
        };
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int fileInformationClass, byte[] fileInformation, uint bufferSize);

    internal static void FsyncDirectoryUnix(string dirPath)
    {
        const int O_RDONLY = 0;
        var fd = UnixOpen(dirPath, O_RDONLY);
        if (fd < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            throw new IOException($"Failed to open parent directory '{dirPath}' for fsync (errno={err}).");
        }

        try
        {
            if (UnixFsync(fd) != 0)
            {
                var err = Marshal.GetLastPInvokeError();
                throw new IOException($"Failed to fsync parent directory '{dirPath}' (errno={err}).");
            }
        }
        finally
        {
            _ = UnixClose(fd);
        }
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnixOpen(string pathname, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int UnixFsync(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int UnixClose(int fd);

    // A virus scanner or indexer can hold a just-written file for a moment on Windows; that is a
    // sharing violation, not a failed write, so it gets a short bounded retry. A rename over a file
    // someone has open reports access denied instead.
    private static void Retry(Action step, bool retryAccessDenied = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                step();
                return;
            }
            catch (Exception ex) when (attempt < 6
                && (ex is IOException and not (DirectoryNotFoundException or FileNotFoundException)
                    || (retryAccessDenied && ex is UnauthorizedAccessException)))
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }
}
