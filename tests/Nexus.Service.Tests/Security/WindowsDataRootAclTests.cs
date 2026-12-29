using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Nexus.Service.Helper;
using Nexus.Service.Lifecycle;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Security;
using Xunit;

namespace Nexus.Service.Tests.Security;

public class WindowsDataRootAclTests : IDisposable
{
    private readonly string _tempDir;

    public WindowsDataRootAclTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-acl-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void DashboardReopenFlag_Write_and_TryConsume_round_trips_once()
    {
        var flagPath = Path.Combine(_tempDir, "reopen-dashboard.flag");

        Assert.False(DashboardReopenFlag.TryConsume(out var missingRoute, flagPath));
        Assert.Null(missingRoute);

        DashboardReopenFlag.Write("/system/settings", flagPath);
        Assert.True(File.Exists(flagPath));

        Assert.True(DashboardReopenFlag.TryConsume(out var route, flagPath));
        Assert.Equal("/system/settings", route);
        Assert.False(File.Exists(flagPath));

        // Second consume is a no-op.
        Assert.False(DashboardReopenFlag.TryConsume(out _, flagPath));
    }

    [Fact]
    public void LocalHttpsCertificate_LoadOrCreate_preserves_spki_and_windows_flags_are_non_exportable()
    {
        var pfxPath = Path.Combine(_tempDir, "nexus-local-https.pfx");

        using var created = LocalHttpsCertificate.LoadOrCreate(pfxPath);
        var spki1 = LocalHttpsCertificate.ComputeSpkiBase64Url(created);
        Assert.False(string.IsNullOrWhiteSpace(spki1));
        Assert.True(created.HasPrivateKey);

        using var reloaded = LocalHttpsCertificate.LoadOrCreate(pfxPath);
        var spki2 = LocalHttpsCertificate.ComputeSpkiBase64Url(reloaded);
        Assert.Equal(spki1, spki2);
        Assert.True(reloaded.HasPrivateKey);

        if (IsElevatedWindows())
        {
            var flags = LocalHttpsCertificate.GetStorageFlags();
            Assert.Equal(0, (int)(flags & X509KeyStorageFlags.Exportable));
            Assert.True(WindowsDirectorySecurity.IsProtectedPrivate(pfxPath));
        }
    }

    [Fact]
    public void HelperPollerDiagnostics_reads_fallback_file_when_primary_absent()
    {
        var missingPrimary = Path.Combine(_tempDir, "nonexistent", "helper-disable.txt");
        var fallback = Path.Combine(_tempDir, "fallback-helper-disable.txt");
        File.WriteAllText(fallback, "audio");

        try
        {
            HelperPollerDiagnostics.Configure(null, missingPrimary, fallback);
            Assert.True(HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.Audio));
            Assert.False(HelperPollerDiagnostics.IsDisabled(HelperPollerDiagnostics.WindowSet));
        }
        finally
        {
            HelperPollerDiagnostics.Configure(null, null, null);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatformGuard("windows")]
    private static bool IsElevatedWindows() =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
        && (WindowsDirectorySecurity.IsLocalSystem() || ProcessElevation.GetCurrent().IsElevated);

    [Fact]
    public void Windows_CreateRestricted_locks_file_to_system_and_admins_only()
    {
        if (!IsElevatedWindows())
            return;

        var secretFile = Path.Combine(_tempDir, "secret.json");
        NexusDataPaths.CreateRestricted(secretFile);
        File.WriteAllText(secretFile, "{\"token\":\"top-secret\"}");

        Assert.True(WindowsDirectorySecurity.IsProtectedPrivate(secretFile));
        AssertNoUsersAccess(new FileInfo(secretFile).GetAccessControl());
    }

    [Fact]
    public void Windows_RepairPrivateDataRoot_upgrades_3112_layout_idempotently_and_preserves_data()
    {
        if (!IsElevatedWindows())
            return;

        var root = Path.Combine(_tempDir, "Nexus3112");
        Directory.CreateDirectory(root);

        // Simulate 3.1.12 %ProgramData%\Nexus with inherited BUILTIN\Users read + write.
        GrantUsersReadWrite(root);

        var settingsPath = Path.Combine(root, "settings.json");
        var settingsBakPath = Path.Combine(root, "settings.json.bak");
        var pfxPath = Path.Combine(root, "nexus-local-https.pfx");
        var releaseMarker = Path.Combine(root, "release-on-stop");
        var reopenFlag = Path.Combine(root, "reopen-dashboard.flag");
        var tasksDir = Path.Combine(root, "tasks");
        var taskXml = Path.Combine(tasksDir, "nexus-task-test.xml");
        var pawnIoDir = Path.Combine(root, "PawnIO");
        var pawnIoPending = Path.Combine(pawnIoDir, "upgrade-pending.json");
        var profilesDir = Path.Combine(root, "profiles");
        var profileJson = Path.Combine(profilesDir, "default.json");
        var calendarDir = Path.Combine(root, "calendar");
        var calendarJson = Path.Combine(calendarDir, "sources.json");
        var appDataAppDir = Path.Combine(root, "app-data", "com.example.app");
        var appDataJson = Path.Combine(appDataAppDir, "default.json");
        var dbDir = Path.Combine(root, "db");
        var logsDir = Path.Combine(root, "logs");

        const string settingsContent = "{\"desktopToken\":\"tok-3112\",\"pairedPhones\":[\"phone-1\"],\"devices\":[\"y70\"]}";
        File.WriteAllText(settingsPath, settingsContent);
        File.WriteAllText(settingsBakPath, settingsContent);
        using var origCert = LocalHttpsCertificate.LoadOrCreate(pfxPath);
        var origSpki = LocalHttpsCertificate.ComputeSpkiBase64Url(origCert);
        // Simulate pre-H1 PFX that still had Users read access.
        GrantUsersReadOnFile(pfxPath);
        File.WriteAllText(releaseMarker, "1");
        File.WriteAllText(reopenFlag, "/system/settings");
        GrantUsersReadOnFile(reopenFlag);
        Directory.CreateDirectory(tasksDir);
        File.WriteAllText(taskXml, "<Task/>");
        Directory.CreateDirectory(pawnIoDir);
        File.WriteAllText(pawnIoPending, "{\"pending\":true}");
        Directory.CreateDirectory(profilesDir);
        File.WriteAllText(profileJson, "{\"name\":\"Default\"}");
        Directory.CreateDirectory(calendarDir);
        File.WriteAllText(calendarJson, "{\"sources\":[]}");
        GrantUsersReadOnFile(calendarJson);
        Directory.CreateDirectory(appDataAppDir);
        File.WriteAllText(appDataJson, "{\"secret\":\"val\"}");
        GrantUsersReadOnFile(appDataJson);
        Directory.CreateDirectory(dbDir);
        Directory.CreateDirectory(logsDir);
        File.WriteAllText(Path.Combine(logsDir, "nexus-service.log"), "boot\n");

        // Pre-condition: before repair, root and secrets are NOT privately protected.
        Assert.False(WindowsDirectorySecurity.IsProtectedPrivate(root));
        Assert.False(WindowsDirectorySecurity.IsProtectedPrivate(pfxPath));
        Assert.False(WindowsDirectorySecurity.IsProtectedPrivate(reopenFlag));
        Assert.False(WindowsDirectorySecurity.IsProtectedPrivate(calendarJson));
        Assert.False(WindowsDirectorySecurity.IsProtectedPrivate(appDataJson));

        var logs = new List<string>();
        // Run repair twice to verify idempotency.
        Assert.True(WindowsDirectorySecurity.RepairPrivateDataRoot(root, logs.Add));
        Assert.True(WindowsDirectorySecurity.RepairPrivateDataRoot(root, logs.Add));
        Assert.Empty(logs);

        // Post-condition: root, all secret files, M2 tasks/, and L7 markers are strictly protected.
        foreach (var protectedPath in new[]
        {
            root, settingsPath, settingsBakPath, pfxPath, releaseMarker, reopenFlag,
            tasksDir, taskXml, pawnIoDir, pawnIoPending, profilesDir, profileJson,
            calendarDir, calendarJson, appDataAppDir, appDataJson, dbDir, logsDir,
        })
        {
            Assert.True(
                WindowsDirectorySecurity.IsProtectedPrivate(protectedPath),
                $"Expected protected private ACL on {protectedPath}");
        }

        // Data integrity: settings, pairing/cert SPKI, and profiles are completely intact.
        Assert.Equal(settingsContent, File.ReadAllText(settingsPath));
        Assert.Equal(settingsContent, File.ReadAllText(settingsBakPath));
        using var afterCert = LocalHttpsCertificate.LoadOrCreate(pfxPath);
        Assert.Equal(origSpki, LocalHttpsCertificate.ComputeSpkiBase64Url(afterCert));
        Assert.Equal("{\"name\":\"Default\"}", File.ReadAllText(profileJson));
    }

    [Fact]
    public void Windows_RepairPrivateDataRoot_refuses_reparse_point_root()
    {
        if (!IsElevatedWindows())
            return;

        var target = Path.Combine(_tempDir, "real-target");
        var link = Path.Combine(_tempDir, "link-root");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(link, target);

        var logs = new List<string>();
        var ok = WindowsDirectorySecurity.RepairPrivateDataRoot(link, logs.Add);

        Assert.False(ok);
        Assert.Contains(logs, l => l.Contains("reparse point", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Windows_EnsureUserDashboardEdgeDir_keeps_folder_in_data_root_with_scoped_non_inherited_acl()
    {
        if (!IsElevatedWindows())
            return;

        var root = Path.Combine(_tempDir, "NexusEdge");
        Directory.CreateDirectory(root);
        var settingsPath = Path.Combine(root, "settings.json");
        File.WriteAllText(settingsPath, "{\"desktopToken\":\"secret\"}");
        Assert.True(WindowsDirectorySecurity.RepairPrivateDataRoot(root));

        using var id = WindowsIdentity.GetCurrent();
        var userSid = id.User!;
        var logs = new List<string>();

        Assert.True(WindowsDirectorySecurity.EnsureUserDashboardEdgeDir(root, userSid.Value, logs.Add));
        Assert.Empty(logs);

        var container = Path.Combine(root, "DashboardEdge");
        var userDir = WindowsDirectorySecurity.DashboardEdgeDir(root, userSid);

        // Container and parent files remain strictly SYSTEM + Administrators only.
        Assert.True(WindowsDirectorySecurity.IsProtectedPrivate(root));
        Assert.True(WindowsDirectorySecurity.IsProtectedPrivate(settingsPath));
        Assert.True(WindowsDirectorySecurity.IsProtectedPrivate(container));

        // Per-user subfolder has non-inherited ACL: SYSTEM + Admins + this user only (no Users/Everyone).
        Assert.True(WindowsDirectorySecurity.IsProtectedUserScoped(userDir, userSid));
        Assert.False(WindowsDirectorySecurity.IsProtectedUserScoped(userDir, new SecurityIdentifier("S-1-5-21-1-2-3-9999")));
        AssertNoUsersAccess(new DirectoryInfo(userDir).GetAccessControl());

        // Dirtying the container with Users access and re-running RepairPrivateDataRoot
        // re-locks the container while preserving the per-user DashboardEdge ACL.
        GrantUsersReadWrite(container);
        Assert.False(WindowsDirectorySecurity.IsProtectedPrivate(container));
        Assert.True(WindowsDirectorySecurity.RepairPrivateDataRoot(root, logs.Add));
        Assert.True(WindowsDirectorySecurity.IsProtectedPrivate(root));
        Assert.True(WindowsDirectorySecurity.IsProtectedPrivate(container));
        Assert.True(WindowsDirectorySecurity.IsProtectedUserScoped(userDir, userSid));

        // Broad principals and invalid SIDs are rejected.
        foreach (var rejectedSid in new[] { "S-1-1-0", "S-1-5-32-545", "S-1-5-11", "S-1-5-7", "S-1-5-4", "not-a-sid" })
        {
            Assert.False(WindowsDirectorySecurity.EnsureUserDashboardEdgeDir(root, rejectedSid, logs.Add));
        }

        // Reparse point container is rejected.
        var linkRoot = Path.Combine(_tempDir, "NexusEdgeLink");
        Directory.CreateDirectory(linkRoot);
        var linkTarget = Path.Combine(_tempDir, "EdgeLinkTarget");
        Directory.CreateDirectory(linkTarget);
        Directory.CreateSymbolicLink(Path.Combine(linkRoot, "DashboardEdge"), linkTarget);
        Assert.False(WindowsDirectorySecurity.EnsureUserDashboardEdgeDir(linkRoot, userSid.Value, logs.Add));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void GrantUsersReadWrite(string dir)
    {
        var info = new DirectoryInfo(dir);
        var sec = info.GetAccessControl();
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute | FileSystemRights.Write,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        info.SetAccessControl(sec);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void GrantUsersReadOnFile(string file)
    {
        var info = new FileInfo(file);
        var sec = info.GetAccessControl();
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.Modify,
            AccessControlType.Allow));
        info.SetAccessControl(sec);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AssertNoUsersAccess(FileSystemSecurity sec)
    {
        Assert.True(sec.AreAccessRulesProtected);
        var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        foreach (AuthorizationRule rule in rules)
        {
            if (rule is not FileSystemAccessRule fsRule || fsRule.AccessControlType != AccessControlType.Allow)
                continue;
            var sid = (SecurityIdentifier)fsRule.IdentityReference;
            Assert.False(sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid), "BUILTIN\\Users must not have Allow ACE");
            Assert.False(sid.IsWellKnown(WellKnownSidType.WorldSid), "Everyone must not have Allow ACE");
            Assert.False(sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid), "Authenticated Users must not have Allow ACE");
        }
    }
}
