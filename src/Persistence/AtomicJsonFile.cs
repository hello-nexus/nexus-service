using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Nexus.Service.Persistence;

/// <summary>
/// Crash-safe text/JSON writer. Writes the payload to "&lt;path&gt;.tmp",
/// flushes it to disk, then renames it onto the target. If the target already
/// exists, uses File.Replace (preserves ACLs on Windows), optionally keeping the
/// previous version at "&lt;path&gt;.bak". If not, falls back to File.Move.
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
    /// <param name="restrictToOwner">On Unix, creates the temp file with 0600 mode (no TOCTOU window) and fails closed if mode cannot be applied.</param>
    public static void Write(
        string path,
        string contents,
        bool keepBackup = false,
        bool flushToDisk = true,
        bool restrictToOwner = false)
    {
        Write(
            path,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(contents),
            keepBackup,
            flushToDisk,
            restrictToOwner);
    }

    public static void Write(
        string path,
        byte[] contents,
        bool keepBackup = false,
        bool flushToDisk = true,
        bool restrictToOwner = false)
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
            if (File.Exists(path))
                File.Replace(tmp, path, keepBackup ? BackupPathFor(path) : null);
            else
                File.Move(tmp, path);
        });

        if (flushToDisk && !OperatingSystem.IsWindows())
        {
            var parentDir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(parentDir))
            {
                FsyncDirectoryUnix(parentDir);
            }
        }
    }

    private static void FsyncDirectoryUnix(string dirPath)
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
    // sharing violation, not a failed write, so it gets a short bounded retry.
    private static void Retry(Action step)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                step();
                return;
            }
            catch (IOException ex) when (attempt < 6 && ex is not (DirectoryNotFoundException or FileNotFoundException))
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }
}
