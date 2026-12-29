using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Nexus.Service.Platform;
using Nexus.Service.Security;
using Xunit;

namespace Nexus.Service.Tests.Security;

public class WebRootResolverTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _exeDir;
    private readonly string _dataRoot;

    public WebRootResolverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-webroot-test-" + Guid.NewGuid().ToString("N"));
        _exeDir = Path.Combine(_tempDir, "install");
        _dataRoot = Path.Combine(_tempDir, "data");
        Directory.CreateDirectory(Path.Combine(_exeDir, "wwwroot"));
        Directory.CreateDirectory(_dataRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private string CreateWwwrootDev()
    {
        var dev = Path.Combine(_dataRoot, "wwwroot-dev");
        Directory.CreateDirectory(dev);
        File.WriteAllText(Path.Combine(dev, "index.html"), "<html>dev</html>");
        return dev;
    }

    [Fact]
    public void Resolve_returns_default_wwwroot_when_no_override_exists()
    {
        var result = WebRootResolver.Resolve(_exeDir, _dataRoot, isProtectedOverrideDir: _ => true);

        Assert.Equal(Path.Combine(_exeDir, "wwwroot"), result);
    }

#if !DEV_TOOLS
    [Fact]
    public void Release_build_never_honors_wwwroot_dev_override_even_when_protected()
    {
        CreateWwwrootDev();

        var result = WebRootResolver.Resolve(_exeDir, _dataRoot, isProtectedOverrideDir: _ => true);

        Assert.Equal(Path.Combine(_exeDir, "wwwroot"), result);
    }
#endif

#if DEV_TOOLS
    [Fact]
    public void Dev_build_rejects_unprotected_wwwroot_dev_override()
    {
        CreateWwwrootDev();
        var logs = new List<string>();

        var result = WebRootResolver.Resolve(
            _exeDir,
            _dataRoot,
            isProtectedOverrideDir: _ => false,
            log: logs.Add);

        Assert.Equal(Path.Combine(_exeDir, "wwwroot"), result);
        Assert.Contains(logs, l => l.Contains("ignoring wwwroot-dev override", StringComparison.Ordinal));
    }

    [Fact]
    public void Dev_build_honors_protected_wwwroot_dev_override()
    {
        var dev = CreateWwwrootDev();
        var logs = new List<string>();

        var result = WebRootResolver.Resolve(
            _exeDir,
            _dataRoot,
            isProtectedOverrideDir: _ => true,
            log: logs.Add);

        Assert.Equal(dev, result);
        Assert.Contains(logs, l => l.Contains("wwwroot dev override active", StringComparison.Ordinal));
    }

    [Fact]
    public void Dev_build_on_windows_requires_real_protected_private_acl()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var dev = CreateWwwrootDev();

        // Grant BUILTIN\Users read+write (simulating inherited %ProgramData% ACL).
        var dirInfo = new DirectoryInfo(dev);
        var sec = dirInfo.GetAccessControl();
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute | FileSystemRights.Write,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        dirInfo.SetAccessControl(sec);

        // Unprotected directory must be rejected.
        var rejected = WebRootResolver.Resolve(_exeDir, _dataRoot);
        Assert.Equal(Path.Combine(_exeDir, "wwwroot"), rejected);

        // Once the data root and wwwroot-dev are repaired to SYSTEM+Admin-only, dev build honors it.
        Assert.True(WindowsDirectorySecurity.RepairPrivateDataRoot(_dataRoot));
        var accepted = WebRootResolver.Resolve(_exeDir, _dataRoot);
        Assert.Equal(dev, accepted);
    }
#endif
}
