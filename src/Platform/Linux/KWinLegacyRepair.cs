using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// Undoes what the old root daemon left in a session user's home: a root-owned kwin/ and kwin/scripts/ (created by
/// a root mkdir) and a root-owned nexus-focus package. Every step is an openat/unlinkat/fchown relative to a held
/// directory fd with O_NOFOLLOW, so a symlink planted anywhere in the tree is never followed. Any symlink,
/// unexpected entry type or error aborts the whole repair. The package layout is fixed, so entries are removed by
/// name rather than by listing: an extra file makes the final rmdir fail and the package stays.
/// </summary>
internal static partial class KWinLegacyRepair
{
    internal enum EntryKind { Missing, Regular, Directory, Other }

    internal enum Step { Skip, Unlink, Abort }

    internal static readonly string[] HomeComponents = [".local", "share", "kwin", "scripts"];

    /// <summary>Components of <see cref="HomeComponents"/> (by index) handed back to the user when root owns them.</summary>
    internal static bool IsUserDirComponent(int index) => index >= 2;

    internal static readonly string[] CodeFiles = ["main.js", "main.js.tmp", "main.js.bak"];

    internal static readonly string[] PackageFiles = ["metadata.json", "metadata.json.tmp", "metadata.json.bak"];

    internal static bool NeedsChown(uint ownerUid) => ownerUid == 0;

    internal static EntryKind Classify(ushort mode) => (mode & 0xF000) switch
    {
        0x8000 => EntryKind.Regular,
        0x4000 => EntryKind.Directory,
        _ => EntryKind.Other,
    };

    /// <summary>Only a regular file is deleted; a missing one is fine; a link, device or directory aborts.</summary>
    internal static Step StepForFile(EntryKind kind) => kind switch
    {
        EntryKind.Missing => Step.Skip,
        EntryKind.Regular => Step.Unlink,
        _ => Step.Abort,
    };

    /// <summary>Repairs ownership and removes the root-owned packages; false when it aborted.</summary>
    internal static bool Run(string home, uint uid, uint gid, string[] pluginIds)
    {
        if (!OperatingSystem.IsLinux())
            return false;
        var opened = new List<int>();
        try
        {
            var dir = OpenDir(AtFdCwd, home, follow: true);
            if (dir < 0)
                return Abort($"open {home}");
            opened.Add(dir);
            var scripts = -1;
            for (var i = 0; i < HomeComponents.Length; i++)
            {
                var next = OpenDir(scripts < 0 ? dir : scripts, HomeComponents[i], follow: false);
                if (next < 0)
                    return Marshal.GetLastPInvokeError() == Enoent || Abort($"open {HomeComponents[i]}");
                opened.Add(next);
                if (IsUserDirComponent(i))
                {
                    var info = Stat(next, "", AtEmptyPath);
                    if (info is null)
                        return Abort($"stat {HomeComponents[i]}");
                    if (NeedsChown(info.Value.Uid) && fchown(next, uid, gid) != 0)
                        return Abort($"chown {HomeComponents[i]}");
                }
                scripts = next;
            }
            foreach (var id in pluginIds)
            {
                if (!RemovePackage(scripts, id, opened))
                    return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            return Abort(ex.Message);
        }
        finally
        {
            foreach (var fd in opened)
                _ = close(fd);
        }
    }

    private static bool RemovePackage(int scripts, string id, List<int> opened)
    {
        var pkg = OpenDir(scripts, id, follow: false);
        if (pkg < 0)
            return Marshal.GetLastPInvokeError() == Enoent || Abort($"open {id}");
        opened.Add(pkg);
        var info = Stat(pkg, "", AtEmptyPath);
        if (info is null)
            return Abort($"stat {id}");
        // A user-owned copy is the user-side delete's job.
        if (!NeedsChown(info.Value.Uid))
            return true;
        var contents = OpenDir(pkg, "contents", follow: false);
        if (contents >= 0)
        {
            opened.Add(contents);
            var code = OpenDir(contents, "code", follow: false);
            if (code >= 0)
            {
                opened.Add(code);
                if (!UnlinkAll(code, CodeFiles) || !RemoveDir(contents, "code"))
                    return false;
            }
            else if (Marshal.GetLastPInvokeError() != Enoent)
            {
                return Abort($"open {id}/contents/code");
            }
            if (!RemoveDir(pkg, "contents"))
                return false;
        }
        else if (Marshal.GetLastPInvokeError() != Enoent)
        {
            return Abort($"open {id}/contents");
        }
        return UnlinkAll(pkg, PackageFiles) && RemoveDir(scripts, id);
    }

    private static bool UnlinkAll(int dir, string[] names)
    {
        foreach (var name in names)
        {
            var info = Stat(dir, name, AtSymlinkNofollow);
            var kind = info is null
                ? (Marshal.GetLastPInvokeError() == Enoent ? EntryKind.Missing : EntryKind.Other)
                : Classify(info.Value.Mode);
            switch (StepForFile(kind))
            {
                case Step.Skip:
                    break;
                case Step.Unlink:
                    if (unlinkat(dir, name, 0) != 0)
                        return Abort($"unlink {name}");
                    break;
                default:
                    return Abort($"unexpected entry {name}");
            }
        }
        return true;
    }

    private static bool RemoveDir(int parent, string name)
        => unlinkat(parent, name, AtRemoveDir) == 0 || Abort($"rmdir {name}");

    private static readonly HashSet<string> Logged = new(StringComparer.Ordinal);

    private static bool Abort(string why)
    {
        lock (Logged)
        {
            if (Logged.Add(why))
                Console.Error.WriteLine($"[kwin-script] legacy home repair aborted: {why}");
        }
        return false;
    }

    private static int OpenDir(int dirfd, string name, bool follow)
    {
        var (directory, nofollow) = Flags();
        return openat(dirfd, name, ORdOnly | directory | (follow ? 0 : nofollow) | OCloExec);
    }

    // O_DIRECTORY and O_NOFOLLOW differ between x86 and arm Linux; O_CLOEXEC does not.
    private static (int Directory, int NoFollow) Flags()
        => RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64
            ? (0x4000, 0x8000)
            : (0x10000, 0x20000);

    private static (ushort Mode, uint Uid)? Stat(int dirfd, string name, int flags)
    {
        var buf = new byte[StatxSize];
        if (statx(dirfd, name, flags, StatxTypeUid, buf) != 0)
            return null;
        return (BitConverter.ToUInt16(buf, 28), BitConverter.ToUInt32(buf, 20));
    }

    private const int ORdOnly = 0;
    private const int OCloExec = 0x80000;
    private const int AtFdCwd = -100;
    private const int AtSymlinkNofollow = 0x100;
    private const int AtRemoveDir = 0x200;
    private const int AtEmptyPath = 0x1000;
    private const int Enoent = 2;
    private const uint StatxTypeUid = 1 | 8;
    private const int StatxSize = 256;

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int openat(int dirfd, string path, int flags);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(int dirfd, string path, int flags, uint mask, byte[] buffer);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int unlinkat(int dirfd, string path, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fchown(int fd, uint owner, uint group);

    [LibraryImport("libc")]
    private static partial int close(int fd);
}
