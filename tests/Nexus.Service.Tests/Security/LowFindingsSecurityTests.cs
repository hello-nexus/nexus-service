using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Nexus.Service.Platform;
using Nexus.Service.Tests.Integration;
using Nexus.Service.Widgets;
using Xunit;

namespace Nexus.Service.Tests.Security;

/// <summary>
/// Regression tests for security audit low findings L1, L5, and L6.
/// (L4 is covered in <c>McpServerHostLifecycleTests</c> and <c>AiRoutesIntegrationTests</c>;
/// L8 is covered in <c>SupportBundleRedactionTests</c>.)
/// </summary>
public sealed class LowFindingsSecurityTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public LowFindingsSecurityTests(NexusAppFactory factory) => _factory = factory;

    // -------------------------------------------------------------------------
    // L1: AppInstallPaths resets owner and verifies SYSTEM/Administrators owner
    // -------------------------------------------------------------------------

    [Fact]
    public void L1_TrySecureDir_succeeds_only_when_protect_runs_and_owner_is_admins()
    {
        var protectCalled = false;
        var ok = AppInstallPaths.TrySecureDir(
            "/fake/apps",
            isReparsePoint: _ => false,
            protect: _ => protectCalled = true,
            isOwnedByAdmins: _ => true);

        Assert.True(protectCalled);
        Assert.True(ok);
    }

    [Fact]
    public void L1_TrySecureDir_fails_when_owner_check_fails_after_protect()
    {
        var protectCalled = false;
        var ok = AppInstallPaths.TrySecureDir(
            "/fake/apps",
            isReparsePoint: _ => false,
            protect: _ => protectCalled = true,
            isOwnedByAdmins: _ => false);

        Assert.True(protectCalled);
        Assert.False(ok);
    }

    [Fact]
    public void L1_TrySecureDir_refuses_reparse_point_before_calling_protect()
    {
        var protectCalled = false;
        var ok = AppInstallPaths.TrySecureDir(
            "/fake/apps",
            isReparsePoint: _ => true,
            protect: _ => protectCalled = true,
            isOwnedByAdmins: _ => true);

        Assert.False(protectCalled);
        Assert.False(ok);
    }

    [Fact]
    public void L1_TrySecureDir_fails_if_dir_becomes_reparse_point_after_protect()
    {
        var checks = 0;
        var ok = AppInstallPaths.TrySecureDir(
            "/fake/apps",
            isReparsePoint: _ => ++checks > 1,
            protect: _ => { },
            isOwnedByAdmins: _ => true);

        Assert.False(ok);
    }

    [Fact]
    public void L1_TrySecureDir_returns_false_without_throwing_when_protect_throws()
    {
        var ok = AppInstallPaths.TrySecureDir(
            "/fake/apps",
            isReparsePoint: _ => false,
            protect: _ => throw new UnauthorizedAccessException("denied"),
            isOwnedByAdmins: _ => true);

        Assert.False(ok);
    }

    [Fact]
    public void L1_IsUserRootTrusted_requires_non_reparse_point_and_admin_owner()
    {
        Assert.True(AppInstallPaths.IsUserRootTrusted("/fake/apps", _ => false, _ => true));
        Assert.False(AppInstallPaths.IsUserRootTrusted("/fake/apps", _ => true, _ => true));
        Assert.False(AppInstallPaths.IsUserRootTrusted("/fake/apps", _ => false, _ => false));
    }

    [Fact]
    public void L1_Windows_Protect_resetOwner_and_IsOwnedByAdmins_succeeds_on_temp_dir()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "nexus-l1-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            WindowsDirectorySecurity.Protect(tempDir, resetOwner: true);
            Assert.True(Directory.Exists(tempDir));
            Assert.False(WindowsDirectorySecurity.IsReparsePoint(tempDir));
            // On elevated Windows CI/T1 runs, the owner is Administrators or SYSTEM.
            // If running unelevated, Protect still applies the DACL without throwing.
            if (WindowsDirectorySecurity.IsLocalSystem())
            {
                Assert.True(WindowsDirectorySecurity.IsOwnedByAdmins(tempDir));
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch { /* best-effort cleanup */ }
        }
    }

    // -------------------------------------------------------------------------
    // L5: Bootstrapper verifies Authenticode signer before ShellExec
    // -------------------------------------------------------------------------

    [Fact]
    public void L5_Bootstrap_installer_verifies_authenticode_signer_before_ShellExec()
    {
        var repoRoot = FindRepoRoot();
        var scriptPath = Path.Combine(repoRoot, "installer", "bootstrap", "Nexus-Bootstrap.iss");
        Assert.True(File.Exists(scriptPath), $"Expected bootstrap script at {scriptPath}");

        var text = File.ReadAllText(scriptPath);
        Assert.Contains("WinVerifyTrust@wintrust.dll", text, StringComparison.Ordinal);
        Assert.Contains("ExpectedSignerOrg = 'O=American Future Technology Corp'", text, StringComparison.Ordinal);
        Assert.Contains("ExpectedIssuerOrg = 'O=Microsoft Corporation'", text, StringComparison.Ordinal);

        var verifyIdx = text.IndexOf("if not PayloadSignatureTrusted(PayloadPath) then", StringComparison.Ordinal);
        var execIdx = text.IndexOf("if not ShellExec('', PayloadPath,", StringComparison.Ordinal);
        Assert.True(verifyIdx > 0, "PayloadSignatureTrusted check missing in CurStepChanged");
        Assert.True(execIdx > verifyIdx, "PayloadSignatureTrusted must run before ShellExec");
    }

    // -------------------------------------------------------------------------
    // L6: /ping omits version and machineName for non-loopback callers
    // -------------------------------------------------------------------------

    [Fact]
    public async Task L6_Ping_returns_version_and_machineName_for_loopback_callers()
    {
        var client = _factory.CreateClient();
        var res = await client.GetAsync("/ping");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("nexus-service", root.GetProperty("service").GetString());
        Assert.True(root.GetProperty("initialized").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("platform").GetString()));
        Assert.True(root.TryGetProperty("version", out var version) && !string.IsNullOrWhiteSpace(version.GetString()));
        Assert.True(root.TryGetProperty("machineName", out var machine) && !string.IsNullOrWhiteSpace(machine.GetString()));
    }

    [Fact]
    public async Task L6_Ping_omits_version_and_machineName_for_non_loopback_callers()
    {
        var ctx = await _factory.Server.SendAsync(c =>
        {
            c.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.50");
            c.Request.Method = "GET";
            c.Request.Path = "/ping";
            c.Request.Host = new Microsoft.AspNetCore.Http.HostString("192.168.1.50", 9400);
        });

        Assert.Equal(200, ctx.Response.StatusCode);
        using var reader = new StreamReader(ctx.Response.Body);
        var body = await reader.ReadToEndAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        Assert.Equal("nexus-service", root.GetProperty("service").GetString());
        Assert.True(root.GetProperty("initialized").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("platform").GetString()));
        Assert.False(root.TryGetProperty("version", out _), $"Non-loopback /ping must omit version, got: {body}");
        Assert.False(root.TryGetProperty("machineName", out _), $"Non-loopback /ping must omit machineName, got: {body}");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "installer")) &&
                Directory.Exists(Path.Combine(dir.FullName, "src")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate nexus-service repo root from test base directory.");
    }
}
