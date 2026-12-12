using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanUninstallRulesTests
{
    private const string Windows = @"C:\Windows";
    private const string Profile = @"C:\Users\alice";
    private const string Code = "{12345678-1234-1234-1234-123456789ABC}";
    private static readonly string[] Roots = { @"C:\Program Files", @"C:\Program Files (x86)", Windows };

    private static ScanProgram Program(string? uninstall, string? quiet = null, bool machine = true, bool msi = false, string key = "App") =>
        new("App", "Vendor", null, uninstall, null, false) { QuietUninstallString = quiet, FromMachine = machine, WindowsInstaller = msi, RegistryKeyName = key };

    private static ScanUninstallPlan? Compose(string? uninstall, bool machine = true, string? quiet = null, bool quietPlan = false) =>
        ScanUninstallRules.Compose(Program(uninstall, quiet, machine), quietPlan, Windows, Roots, Profile);

    [Fact]
    public void Compose_takes_a_plain_uninstaller_and_marks_admin_only_locations()
    {
        var plan = Compose(@"""C:\Program Files\App\unins000.exe"" /x");

        Assert.Equal(@"C:\Program Files\App\unins000.exe", plan!.Exe);
        Assert.Equal("/x", plan.Arguments);
        Assert.True(plan.AdminOnlyTarget);
        Assert.True(plan.FromMachine);
        Assert.False(Compose(@"C:\Users\alice\AppData\Local\App\u.exe")!.AdminOnlyTarget);
        Assert.False(Compose(@"C:\ProgramData\App\u.exe")!.AdminOnlyTarget);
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
    [InlineData(@"%UNKNOWNVAR%\u.exe")]
    public void Compose_refuses_anything_that_is_not_the_programs_own_uninstaller(string? command) =>
        Assert.Null(Compose(command));

    [Fact]
    public void Per_user_variables_come_from_the_signed_in_user_never_the_service_account()
    {
        var plan = Compose(@"""%LOCALAPPDATA%\Programs\App\unins000.exe""", machine: false);

        Assert.Equal(@"C:\Users\alice\AppData\Local\Programs\App\unins000.exe", plan!.Exe);
        Assert.False(plan.AdminOnlyTarget);
        Assert.False(plan.FromMachine);
    }

    [Fact]
    public void Msiexec_is_composed_only_for_a_machine_hive_product_registered_under_that_code()
    {
        var command = "MsiExec.exe /I" + Code;

        var plan = ScanUninstallRules.Compose(Program(command, msi: true, key: Code), false, Windows, Roots, Profile);

        Assert.Equal("/X" + Code, plan!.Arguments);
        Assert.True(ScanUninstallRules.IsMsiexec(plan.Exe));
        Assert.Null(ScanUninstallRules.Compose(Program(command, machine: false, msi: true, key: Code), false, Windows, Roots, Profile));
        Assert.Null(ScanUninstallRules.Compose(Program(command, msi: false, key: Code), false, Windows, Roots, Profile));
        Assert.Null(ScanUninstallRules.Compose(Program(command, msi: true, key: "{99999999-1234-1234-1234-123456789ABC}"), false, Windows, Roots, Profile));
        Assert.Null(ScanUninstallRules.Compose(Program("MsiExec.exe /X no-guid", msi: true, key: Code), false, Windows, Roots, Profile));
    }

    [Fact]
    public void A_silent_msi_switch_needs_a_quiet_string_the_machine_entry_declared()
    {
        var interactive = ScanUninstallRules.Compose(Program("MsiExec.exe /X" + Code, msi: true, key: Code), false, Windows, Roots, Profile);
        Assert.DoesNotContain("/qn", interactive!.Arguments);

        var quiet = ScanUninstallRules.Compose(Program("MsiExec.exe /X" + Code, "MsiExec.exe /X" + Code + " /quiet", msi: true, key: Code), true, Windows, Roots, Profile);
        Assert.Equal("/X" + Code + " /qn /norestart", quiet!.Arguments);

        Assert.Null(ScanUninstallRules.Compose(Program("MsiExec.exe /X" + Code, null, msi: true, key: Code), true, Windows, Roots, Profile));
        Assert.Null(ScanUninstallRules.Compose(Program("MsiExec.exe /X" + Code, "MsiExec.exe /X" + Code + " /quiet", machine: false, msi: true, key: Code), true, Windows, Roots, Profile));
    }

    [Fact]
    public void Quiet_command_is_composed_from_the_quiet_string_only()
    {
        var plan = Compose(@"""C:\Program Files\A\u.exe""", quiet: @"""C:\Program Files\A\u.exe"" /VERYSILENT", quietPlan: true);

        Assert.True(plan!.Quiet);
        Assert.Equal("/VERYSILENT", plan.Arguments);
        Assert.Null(Compose(@"""C:\Program Files\A\u.exe""", quietPlan: true));
        Assert.Null(Compose(@"""C:\Program Files\A\u.exe""", quiet: @"cmd.exe /c del /s /q C:\x", quietPlan: true));
    }

    [Theory]
    [InlineData("Valve Corporation", "Valve Corporation", true)]
    [InlineData("NZXT, Inc.", "NZXT", true)]
    [InlineData("Some Other Corp", "NZXT", false)]
    [InlineData("Inc", "Inc", false)]
    public void Signer_must_relate_to_the_publisher(string signer, string publisher, bool expected) =>
        Assert.Equal(expected, ScanUninstallRules.SignerMatchesPublisher(signer, publisher));

    private static readonly ScanSignerInfo Nzxt = new(ScanSignStates.Signed, "NZXT, Inc.");

    [Fact]
    public void Elevation_needs_machine_hive_admin_only_folder_valid_signature_and_the_machine_publisher()
    {
        var plan = new ScanUninstallPlan(@"C:\Program Files\A\u.exe", "", AdminOnlyTarget: true, FromMachine: true);

        Assert.Equal((true, true, null), ScanUninstallRules.Decide(plan, Nzxt, true, "NZXT, Inc.", pathAdminOnly: true));
        Assert.False(ScanUninstallRules.Decide(plan, Nzxt, true, "NZXT, Inc.", pathAdminOnly: false).Elevated);
        Assert.False(ScanUninstallRules.Decide(plan with { AdminOnlyTarget = false }, Nzxt, true, "NZXT, Inc.", true).Elevated);
        Assert.False(ScanUninstallRules.Decide(plan with { FromMachine = false }, Nzxt, true, "NZXT, Inc.", true).Elevated);
    }

    [Fact]
    public void A_user_hive_entry_never_runs_elevated_even_when_everything_else_checks_out()
    {
        var plan = new ScanUninstallPlan(@"C:\Program Files\A\u.exe", "", AdminOnlyTarget: true, FromMachine: false);

        var (allowed, elevated, _) = ScanUninstallRules.Decide(plan, Nzxt, true, "NZXT, Inc.", true);

        Assert.True(allowed);
        Assert.False(elevated);
    }

    [Fact]
    public void An_unsigned_uninstaller_runs_as_the_user_and_never_silently()
    {
        var unsigned = new ScanSignerInfo(ScanSignStates.Unsigned, null);
        var plan = new ScanUninstallPlan(@"C:\Program Files\A\u.exe", "", true, FromMachine: true);

        Assert.Equal((true, false, null), ScanUninstallRules.Decide(plan, unsigned, false, "A", true));
        Assert.False(ScanUninstallRules.Decide(plan with { Quiet = true }, unsigned, false, "A", true).Allowed);
    }

    [Fact]
    public void A_bad_chain_a_foreign_signer_microsoft_and_a_missing_file_are_refused()
    {
        var plan = new ScanUninstallPlan(@"C:\Program Files\A\u.exe", "", true, FromMachine: true);

        Assert.False(ScanUninstallRules.Decide(plan, Nzxt, false, "NZXT, Inc.", true).Allowed);
        Assert.False(ScanUninstallRules.Decide(plan, Nzxt, true, "Other Vendor", true).Allowed);
        Assert.Equal("system component", ScanUninstallRules.Decide(plan, new ScanSignerInfo(ScanSignStates.Signed, "Microsoft Corporation"), true, "Microsoft Corporation", true).Reason);
        Assert.False(ScanUninstallRules.Decide(plan, ScanSignerInfo.Unknown, false, "A", true).Allowed);
    }

    [Fact]
    public void Silent_uninstaller_must_be_signed_by_the_publisher_with_a_valid_chain()
    {
        var plan = new ScanUninstallPlan(@"C:\Program Files\A\u.exe", "/S", true, Quiet: true, FromMachine: true);

        Assert.True(ScanUninstallRules.Decide(plan, Nzxt, true, "NZXT, Inc.", true).Allowed);
        Assert.False(ScanUninstallRules.Decide(plan, Nzxt, false, "NZXT, Inc.", true).Allowed);
        Assert.False(ScanUninstallRules.Decide(plan, Nzxt, true, "Other Vendor", true).Allowed);
        Assert.False(ScanUninstallRules.Decide(plan, Nzxt, true, "", true).Allowed);
    }

    [Fact]
    public void Msiexec_elevation_follows_the_machine_hive_flag()
    {
        var msi = new ScanUninstallPlan(@"C:\Windows\System32\msiexec.exe", "/X" + Code, true, FromMachine: true);

        Assert.Equal((true, true, null), ScanUninstallRules.Decide(msi, ScanSignerInfo.Unknown, false, "Anyone", false));
    }
}
