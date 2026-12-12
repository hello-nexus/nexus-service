using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanUninstallRulesTests
{
    private static readonly string[] Roots = { @"C:\Program Files", @"C:\Program Files (x86)", @"C:\ProgramData" };

    [Fact]
    public void Compose_takes_a_plain_interactive_uninstaller_and_marks_protected_locations()
    {
        var plan = ScanUninstallRules.Compose(@"""C:\Program Files\App\unins000.exe"" /x", @"C:\Windows", Roots);

        Assert.NotNull(plan);
        Assert.Equal(@"C:\Program Files\App\unins000.exe", plan!.Exe);
        Assert.Equal("/x", plan.Arguments);
        Assert.True(plan.ProtectedLocation);
        Assert.False(ScanUninstallRules.Compose(@"C:\Users\a\AppData\Local\App\u.exe", @"C:\Windows", Roots)!.ProtectedLocation);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"C:\Windows\System32\cmd.exe /c del x")]
    [InlineData(@"powershell.exe -c x")]
    [InlineData(@"rundll32.exe shell32.dll,Foo")]
    [InlineData(@"C:\Windows\Installer\x.exe")]
    [InlineData(@"relative\u.exe")]
    [InlineData(@"""C:\Program Files\A\u.exe"" /x & calc")]
    [InlineData(@"C:\Program Files\A\u.bat")]
    [InlineData(@"MsiExec.exe /X no-guid-here")]
    public void Compose_refuses_anything_that_is_not_the_programs_own_uninstaller(string? command) =>
        Assert.Null(ScanUninstallRules.Compose(command, @"C:\Windows", Roots));

    [Theory]
    [InlineData("MsiExec.exe /I{12345678-1234-1234-1234-123456789ABC}")]
    [InlineData("msiexec /X{12345678-1234-1234-1234-123456789ABC} /qn")]
    public void Compose_rewrites_msi_to_an_interactive_remove_of_that_product(string command)
    {
        var plan = ScanUninstallRules.Compose(command, @"C:\Windows", Roots);

        Assert.Equal("/X{12345678-1234-1234-1234-123456789ABC}", plan!.Arguments);
        Assert.True(ScanUninstallRules.IsMsiexec(plan.Exe));
    }

    [Theory]
    [InlineData("Valve Corporation", "Valve Corporation", true)]
    [InlineData("NZXT, Inc.", "NZXT", true)]
    [InlineData("Some Other Corp", "NZXT", false)]
    [InlineData("Inc", "Inc", false)]
    public void Signer_must_relate_to_the_publisher(string signer, string publisher, bool expected) =>
        Assert.Equal(expected, ScanUninstallRules.SignerMatchesPublisher(signer, publisher));

    [Fact]
    public void Decide_gives_elevation_to_a_valid_matching_signature_only()
    {
        var plan = new ScanUninstallPlan(@"C:\Users\a\u.exe", "", false);
        var signed = new ScanSignerInfo(ScanSignStates.Signed, "NZXT, Inc.");

        Assert.Equal((true, true, null), ScanUninstallRules.Decide(plan, signed, true, "NZXT, Inc."));
        Assert.False(ScanUninstallRules.Decide(plan, signed, false, "NZXT, Inc.").Allowed);
        Assert.False(ScanUninstallRules.Decide(plan, signed, true, "Other Vendor").Allowed);
    }

    [Fact]
    public void Decide_runs_an_unsigned_uninstaller_elevated_only_in_a_protected_folder()
    {
        var unsigned = new ScanSignerInfo(ScanSignStates.Unsigned, null);

        Assert.Equal((true, true, null), ScanUninstallRules.Decide(new ScanUninstallPlan(@"C:\Program Files\A\u.exe", "", true), unsigned, false, "A"));
        Assert.Equal((true, false, null), ScanUninstallRules.Decide(new ScanUninstallPlan(@"C:\Users\a\u.exe", "", false), unsigned, false, "A"));
    }

    [Fact]
    public void Decide_refuses_microsoft_and_missing_uninstallers()
    {
        var plan = new ScanUninstallPlan(@"C:\Program Files\A\u.exe", "", true);

        Assert.Equal("system component", ScanUninstallRules.Decide(plan, new ScanSignerInfo(ScanSignStates.Signed, "Microsoft Corporation"), true, "Microsoft Corporation").Reason);
        Assert.False(ScanUninstallRules.Decide(plan, ScanSignerInfo.Unknown, false, "A").Allowed);
    }

    [Fact]
    public void Quiet_command_is_held_to_the_same_exe_rules_and_marked_quiet()
    {
        var plan = ScanUninstallRules.ComposeQuiet(@"""C:\Program Files\A\unins000.exe"" /VERYSILENT /SUPPRESSMSGBOXES", @"C:\Windows", Roots);

        Assert.True(plan!.Quiet);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES", plan.Arguments);
        Assert.Null(ScanUninstallRules.ComposeQuiet(@"cmd.exe /c del /s /q C:\x", @"C:\Windows", Roots));
        Assert.Null(ScanUninstallRules.ComposeQuiet(@"""C:\Program Files\A\u.exe"" /S & calc", @"C:\Windows", Roots));
        Assert.Null(ScanUninstallRules.ComposeQuiet(null, @"C:\Windows", Roots));
        var msi = ScanUninstallRules.ComposeQuiet("MsiExec.exe /X{12345678-1234-1234-1234-123456789ABC} /qn", @"C:\Windows", Roots);
        Assert.Equal("/X{12345678-1234-1234-1234-123456789ABC} /qn /norestart", msi!.Arguments);
    }

    [Fact]
    public void Silent_uninstaller_must_be_signed_by_the_publisher_with_a_valid_chain()
    {
        var plan = new ScanUninstallPlan(@"C:\Program Files\A\u.exe", "/S", true, Quiet: true);
        var good = new ScanSignerInfo(ScanSignStates.Signed, "NZXT, Inc.");

        Assert.True(ScanUninstallRules.Decide(plan, good, true, "NZXT, Inc.").Allowed);
        Assert.False(ScanUninstallRules.Decide(plan, good, false, "NZXT, Inc.").Allowed);
        Assert.False(ScanUninstallRules.Decide(plan, good, true, "Other Vendor").Allowed);
        Assert.False(ScanUninstallRules.Decide(plan, new ScanSignerInfo(ScanSignStates.Unsigned, null), false, "NZXT, Inc.").Allowed);
        var msi = new ScanUninstallPlan(@"C:\Windows\System32\msiexec.exe", "/X{12345678-1234-1234-1234-123456789ABC} /qn", true, Quiet: true);
        Assert.True(ScanUninstallRules.Decide(msi, ScanSignerInfo.Unknown, false, "Anyone").Allowed);
    }
}
