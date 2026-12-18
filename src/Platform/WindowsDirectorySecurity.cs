using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Nexus.Service.Platform;

/// <summary>
/// Locks a %ProgramData% directory so a non-admin local user can't plant a file
/// the LocalSystem daemon later trusts or executes. %ProgramData% grants Users
/// create-file/create-subdir by inheritance, so any dir the service reads an
/// install directive or executable from must replace that inherited ACL.
/// </summary>
public static class WindowsDirectorySecurity
{
    /// <summary>
    /// Subdirectories under %ProgramData%\Nexus whose ACLs are explicitly repaired
    /// on service start and during install, in addition to the root and its top-level files.
    /// </summary>
    internal static readonly string[] RepairedSubdirectories =
    {
        "tasks",
        "db",
        "profiles",
        "calendar",
        "app-data",
        "PawnIO",
        "logs",
        "cache",
        "updates",
        "wwwroot-dev",
        "assist",
    };

    /// <summary>
    /// Subdirectories whose direct child files are also explicitly repaired so
    /// pre-existing files with explicit Users ACEs (e.g. PawnIO\upgrade-pending.json,
    /// tasks\*.xml, profiles\*.json, calendar\sources.json) cannot retain non-admin
    /// access across upgrades.
    /// </summary>
    private static readonly string[] RepairedSubdirectoryFiles =
    {
        "tasks",
        "PawnIO",
        "profiles",
        "calendar",
    };

    /// <summary>
    /// Subdirectories whose nested files and subdirectories are recursively repaired
    /// (skipping reparse points): app-data holds per-app/profile secret JSON files,
    /// and wwwroot-dev (when present) must not retain any user-writable index or asset.
    /// </summary>
    private static readonly string[] RepairedRecursiveSubdirectories =
    {
        "app-data",
        "wwwroot-dev",
        "assist",
    };

    /// <summary>
    /// True when the current process is the LocalSystem account - the daemon
    /// whose %ProgramData% dirs need locking. Windows-only; call under an
    /// OperatingSystem.IsWindows() guard.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool IsLocalSystem()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.IsSystem;
    }

    /// <summary>
    /// True when <paramref name="path"/> exists and carries the ReparsePoint attribute
    /// (junction, symlink, mount point). Returns false when absent or unreadable.
    /// </summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Creates <paramref name="dir"/> if absent and applies a protected ACL:
    /// SYSTEM + Administrators FullControl, Users ReadAndExecute, inheritance
    /// from the parent dropped. When <paramref name="resetOwner"/> is true, also
    /// resets the owner to Administrators - a dir a non-admin pre-created is
    /// owned by that user, who then retains WRITE_DAC and could rewrite the ACL
    /// back. Owner reset needs SeRestorePrivilege and is best-effort; the DACL is
    /// always applied. <paramref name="usersModifyChildren"/> additionally grants
    /// Users Modify on the CHILDREN only (inherit-only ACE), for a drop folder
    /// whose files the user must be able to delete while the dir itself stays
    /// undeletable and unrenamable by them. Windows-only; call under an
    /// OperatingSystem.IsWindows() guard.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void Protect(string dir, bool resetOwner = false, bool usersModifyChildren = false)
    {
        var info = Directory.CreateDirectory(dir);
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        void Allow(WellKnownSidType sid, FileSystemRights rights) =>
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null), rights, inherit, PropagationFlags.None, AccessControlType.Allow));
        Allow(WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl);
        Allow(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl);
        Allow(WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute);
        if (usersModifyChildren)
        {
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify,
                inherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
        }
        info.SetAccessControl(sec);

        if (resetOwner)
        {
            TryResetDirectoryOwner(info);
        }
    }

    /// <summary>
    /// Creates <paramref name="dir"/> if absent and applies a protected private ACL:
    /// SYSTEM + Administrators FullControl only, inheritance dropped, no Users access.
    /// Refuses reparse points so a pre-planted junction cannot redirect the ACL write.
    /// Windows-only; call under an OperatingSystem.IsWindows() guard.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void ProtectPrivateDirectory(string dir, bool resetOwner = true)
    {
        if (IsReparsePoint(dir))
            throw new IOException($"Refusing to protect reparse point directory: {dir}");

        var info = Directory.CreateDirectory(dir);
        if (IsReparsePoint(dir))
            throw new IOException($"Refusing to protect reparse point directory: {dir}");

        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        void Allow(WellKnownSidType sid, FileSystemRights rights) =>
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null), rights, inherit, PropagationFlags.None, AccessControlType.Allow));
        Allow(WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl);
        Allow(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl);
        info.SetAccessControl(sec);

        if (resetOwner)
        {
            TryResetDirectoryOwner(info);
        }
    }

    /// <summary>
    /// Creates <paramref name="path"/> if absent (before secrets are written) and
    /// applies a protected private ACL: SYSTEM + Administrators FullControl only,
    /// inheritance dropped, no Users access. Refuses reparse points.
    /// Windows-only; call under an OperatingSystem.IsWindows() guard.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void ProtectPrivateFile(string path, bool resetOwner = false)
    {
        if (IsReparsePoint(path))
            throw new IOException($"Refusing to protect reparse point file: {path}");

        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        if (!File.Exists(path))
        {
            using var _ = File.Create(path);
        }

        if (IsReparsePoint(path))
            throw new IOException($"Refusing to protect reparse point file: {path}");

        var info = new FileInfo(path);
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        void Allow(WellKnownSidType sid, FileSystemRights rights) =>
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null), rights, AccessControlType.Allow));
        Allow(WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl);
        Allow(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl);
        info.SetAccessControl(sec);

        if (resetOwner)
        {
            TryResetFileOwner(info);
        }
    }

    /// <summary>
    /// Idempotent, non-fatal ACL repair for the Windows data root (%ProgramData%\Nexus).
    /// Locks the root, every top-level file (settings.json, settings.json.bak,
    /// nexus-local-https.pfx, markers, etc.) and sensitive subdirectories so non-admin
    /// local users have no read or write access. Refuses reparse points. Any per-entry
    /// ACL error is logged and skipped so service start or upgrade is never aborted.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool RepairPrivateDataRoot(string rootDir, Action<string>? log = null)
    {
        var allOk = true;
        try
        {
            if (IsReparsePoint(rootDir))
            {
                log?.Invoke($"[acl-repair] refusing to repair reparse point root: {rootDir}");
                return false;
            }

            ProtectPrivateDirectory(rootDir, resetOwner: true);
            if (!IsOwnedByAdmins(rootDir))
            {
                log?.Invoke($"[acl-repair] root {rootDir} is not owned by SYSTEM or Administrators after owner reset");
                allOk = false;
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[acl-repair] failed to protect root {rootDir}: {ex.Message}");
            allOk = false;
        }

        if (!Directory.Exists(rootDir) || IsReparsePoint(rootDir))
            return allOk;

        // Explicitly protect every top-level file (settings.json, settings.json.bak,
        // nexus-local-https.pfx, markers, etc.) so pre-existing explicit Users ACEs
        // or preserved File.Replace DACLs are stripped.
        try
        {
            foreach (var file in Directory.EnumerateFiles(rootDir))
            {
                try
                {
                    if (IsReparsePoint(file))
                    {
                        log?.Invoke($"[acl-repair] skipping reparse point file: {file}");
                        continue;
                    }
                    ProtectPrivateFile(file, resetOwner: true);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[acl-repair] failed to protect file {file}: {ex.Message}");
                    allOk = false;
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[acl-repair] failed to enumerate files in {rootDir}: {ex.Message}");
            allOk = false;
        }

        // Explicitly protect sensitive subdirectories that exist on disk.
        foreach (var sub in RepairedSubdirectories)
        {
            var subPath = Path.Combine(rootDir, sub);
            if (!Directory.Exists(subPath))
                continue;
            try
            {
                if (IsReparsePoint(subPath))
                {
                    log?.Invoke($"[acl-repair] skipping reparse point subdir: {subPath}");
                    continue;
                }
                ProtectPrivateDirectory(subPath, resetOwner: true);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[acl-repair] failed to protect subdir {subPath}: {ex.Message}");
                allOk = false;
            }
        }

        // Also strip any explicit Users ACEs on direct files inside tasks/, PawnIO/, profiles/.
        foreach (var sub in RepairedSubdirectoryFiles)
        {
            var subPath = Path.Combine(rootDir, sub);
            if (!Directory.Exists(subPath) || IsReparsePoint(subPath))
                continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(subPath))
                {
                    try
                    {
                        if (IsReparsePoint(file))
                        {
                            log?.Invoke($"[acl-repair] skipping reparse point file: {file}");
                            continue;
                        }
                        ProtectPrivateFile(file, resetOwner: true);
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"[acl-repair] failed to protect file {file}: {ex.Message}");
                        allOk = false;
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[acl-repair] failed to enumerate files in {subPath}: {ex.Message}");
                allOk = false;
            }
        }

        // Recursively repair nested secret/dev trees (app-data/, wwwroot-dev/),
        // never following reparse points.
        foreach (var sub in RepairedRecursiveSubdirectories)
        {
            var subPath = Path.Combine(rootDir, sub);
            if (!Directory.Exists(subPath) || IsReparsePoint(subPath))
                continue;
            if (!RepairRecursiveEntries(subPath, log))
                allOk = false;
        }

        // If DashboardEdge exists, lock the container itself to SYSTEM + Administrators
        // while leaving per-user <userSid> subfolders' non-inherited ACLs intact.
        var edgeContainer = Path.Combine(rootDir, "DashboardEdge");
        if (Directory.Exists(edgeContainer))
        {
            try
            {
                if (IsReparsePoint(edgeContainer))
                    log?.Invoke($"[acl-repair] skipping reparse point subdir: {edgeContainer}");
                else
                    ProtectPrivateDirectory(edgeContainer, resetOwner: true);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[acl-repair] failed to protect subdir {edgeContainer}: {ex.Message}");
                allOk = false;
            }
        }

        return allOk;
    }

    [SupportedOSPlatform("windows")]
    private static bool RepairRecursiveEntries(string dir, Action<string>? log)
    {
        var allOk = true;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                try
                {
                    if (IsReparsePoint(file))
                    {
                        log?.Invoke($"[acl-repair] skipping reparse point file: {file}");
                        continue;
                    }
                    ProtectPrivateFile(file, resetOwner: true);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[acl-repair] failed to protect file {file}: {ex.Message}");
                    allOk = false;
                }
            }

            foreach (var childDir in Directory.EnumerateDirectories(dir))
            {
                try
                {
                    if (IsReparsePoint(childDir))
                    {
                        log?.Invoke($"[acl-repair] skipping reparse point subdir: {childDir}");
                        continue;
                    }
                    ProtectPrivateDirectory(childDir, resetOwner: true);
                    if (!RepairRecursiveEntries(childDir, log))
                        allOk = false;
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[acl-repair] failed to protect subdir {childDir}: {ex.Message}");
                    allOk = false;
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[acl-repair] failed to enumerate {dir}: {ex.Message}");
            allOk = false;
        }

        return allOk;
    }

    /// <summary>
    /// True when <paramref name="path"/> (file or directory) is NOT a reparse point,
    /// is owned by SYSTEM or Administrators, has inheritance protection enabled, and
    /// grants Allow access ONLY to SYSTEM and/or Administrators (no Users, Everyone,
    /// AuthenticatedUsers, or other non-admin principals). False on any read error.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool IsProtectedPrivate(string path)
    {
        try
        {
            if (IsReparsePoint(path))
                return false;

            FileSystemSecurity sec;
            if (Directory.Exists(path))
                sec = new DirectorySecurity(path, AccessControlSections.Owner | AccessControlSections.Access);
            else if (File.Exists(path))
                sec = new FileSecurity(path, AccessControlSections.Owner | AccessControlSections.Access);
            else
                return false;

            var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (!IsAdminOrSystemSid(owner))
                return false;

            if (!sec.AreAccessRulesProtected)
                return false;

            var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            var hasAllow = false;
            foreach (AuthorizationRule rule in rules)
            {
                if (rule is not FileSystemAccessRule fsRule)
                    continue;
                if (fsRule.AccessControlType != AccessControlType.Allow)
                    continue;
                if (fsRule.IdentityReference is not SecurityIdentifier sid || !IsAdminOrSystemSid(sid))
                    return false;
                hasAllow = true;
            }

            return hasAllow;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Per-user Edge --app fallback profile directory inside %ProgramData%\Nexus\DashboardEdge\&lt;userSid&gt;.
    /// Stays under the Nexus data root with its own non-inherited ACL granting only
    /// SYSTEM, Administrators, and that specific interactive user.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string DashboardEdgeDir(string dataRoot, SecurityIdentifier userSid) =>
        Path.Combine(dataRoot, "DashboardEdge", userSid.Value);

    /// <summary>
    /// Creates <paramref name="dir"/> (and its parent container locked to SYSTEM + Administrators)
    /// with a protected non-inherited ACL granting SYSTEM FullControl, Administrators FullControl,
    /// and <paramref name="userSid"/> Modify. Refuses reparse points and broad well-known groups
    /// (Users, Everyone, Authenticated Users, Anonymous). Parent files remain inaccessible.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void ProtectUserScopedDirectory(string dir, SecurityIdentifier userSid, bool resetOwner = true)
    {
        if (IsDisallowedUserScopedSid(userSid))
            throw new ArgumentException($"Refusing to grant user-scoped access to broad principal: {userSid.Value}", nameof(userSid));

        var parent = Path.GetDirectoryName(dir);
        if (!string.IsNullOrEmpty(parent))
        {
            if (IsReparsePoint(parent))
                throw new IOException($"Refusing to create user-scoped directory under reparse point: {parent}");
            ProtectPrivateDirectory(parent, resetOwner: resetOwner);
        }

        if (IsReparsePoint(dir))
            throw new IOException($"Refusing to protect reparse point directory: {dir}");

        var info = Directory.CreateDirectory(dir);
        if (IsReparsePoint(dir))
            throw new IOException($"Refusing to protect reparse point directory: {dir}");

        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        void Allow(SecurityIdentifier sid, FileSystemRights rights) =>
            sec.AddAccessRule(new FileSystemAccessRule(
                sid, rights, inherit, PropagationFlags.None, AccessControlType.Allow));

        Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        Allow(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl);
        Allow(userSid, FileSystemRights.Modify);
        info.SetAccessControl(sec);

        if (resetOwner)
        {
            TryResetDirectoryOwner(info);
        }
    }

    /// <summary>
    /// Idempotently provisions %ProgramData%\Nexus\DashboardEdge\&lt;userSid&gt; for an interactive
    /// session user. Non-fatal: logs any error and returns false.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool EnsureUserDashboardEdgeDir(string dataRoot, string? userSidString, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(userSidString))
            return false;
        try
        {
            if (IsReparsePoint(dataRoot))
            {
                log?.Invoke($"[acl-user-dir] refusing reparse point root: {dataRoot}");
                return false;
            }
            var sid = new SecurityIdentifier(userSidString.Trim());
            if (IsDisallowedUserScopedSid(sid))
            {
                log?.Invoke($"[acl-user-dir] refusing broad SID: {sid.Value}");
                return false;
            }
            var dir = DashboardEdgeDir(dataRoot, sid);
            ProtectUserScopedDirectory(dir, sid, resetOwner: true);
            if (!IsOwnedByAdmins(dir))
            {
                log?.Invoke($"[acl-user-dir] directory {dir} is not owned by SYSTEM or Administrators after owner reset");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[acl-user-dir] failed to provision DashboardEdge for {userSidString}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// True when <paramref name="dir"/> is NOT a reparse point, is owned by SYSTEM or Administrators,
    /// has inheritance protection enabled, grants Allow ONLY to SYSTEM, Administrators, and
    /// <paramref name="expectedUserSid"/>, and grants <paramref name="expectedUserSid"/> Modify.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool IsProtectedUserScoped(string dir, SecurityIdentifier expectedUserSid)
    {
        try
        {
            if (IsReparsePoint(dir) || !Directory.Exists(dir) || IsDisallowedUserScopedSid(expectedUserSid))
                return false;

            var sec = new DirectorySecurity(dir, AccessControlSections.Owner | AccessControlSections.Access);
            var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (!IsAdminOrSystemSid(owner))
                return false;

            if (!sec.AreAccessRulesProtected)
                return false;

            var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            var hasUserModify = false;
            var hasAdminOrSystem = false;
            foreach (AuthorizationRule rule in rules)
            {
                if (rule is not FileSystemAccessRule fsRule || fsRule.AccessControlType != AccessControlType.Allow)
                    continue;
                if (fsRule.IdentityReference is not SecurityIdentifier sid)
                    return false;
                if (sid.Equals(expectedUserSid))
                {
                    if ((fsRule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify)
                        hasUserModify = true;
                    continue;
                }
                if (!IsAdminOrSystemSid(sid))
                    return false;
                hasAdminOrSystem = true;
            }

            return hasUserModify && hasAdminOrSystem;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsDisallowedUserScopedSid(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.WorldSid)
        || sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid)
        || sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid)
        || sid.IsWellKnown(WellKnownSidType.AnonymousSid)
        || sid.IsWellKnown(WellKnownSidType.InteractiveSid);

    /// <summary>
    /// True when <paramref name="dir"/> is owned by SYSTEM or Administrators.
    /// <see cref="Protect"/>'s owner reset is best-effort - it needs
    /// SeRestorePrivilege enabled, not merely held - and swallows its failure, so a
    /// caller that must not trust a dir a non-admin still owns has to read the owner
    /// back: an owner keeps WRITE_DAC whatever DACL was just written, and can grant
    /// itself write again. False on any read failure. Windows-only; call under an
    /// OperatingSystem.IsWindows() guard.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool IsOwnedByAdmins(string dir)
    {
        try
        {
            var owner = new DirectorySecurity(dir, AccessControlSections.Owner)
                .GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return IsAdminOrSystemSid(owner);
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsAdminOrSystemSid(SecurityIdentifier? sid) =>
        sid is not null
        && (sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
            || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

    [SupportedOSPlatform("windows")]
    private static void TryResetDirectoryOwner(DirectoryInfo info)
    {
        try
        {
            var owner = new DirectorySecurity();
            owner.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            info.SetAccessControl(owner);
        }
        catch { }
    }

    [SupportedOSPlatform("windows")]
    private static void TryResetFileOwner(FileInfo info)
    {
        try
        {
            var owner = new FileSecurity();
            owner.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            info.SetAccessControl(owner);
        }
        catch { }
    }
}
