using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nexus.Service.Scan;

/// <summary>What an uninstall may launch and when it may run with a full token.</summary>
public static partial class ScanUninstallRules
{
    private static readonly HashSet<string> Refused = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "mshta.exe", "rundll32.exe", "regsvr32.exe", "msiexec.exe",
    };

    private static readonly char[] ShellMetacharacters = { '&', '|', '<', '>', '^' };

    [GeneratedRegex(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}", RegexOptions.CultureInvariant)]
    private static partial Regex ProductCode();

    public static bool IsMsiexec(string exe) => string.Equals(ScanPaths.FileName(exe), "msiexec.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The program's registered uninstall command as a launch plan, or null when it is not a plain uninstaller.
    /// An elevated launch is only ever offered for an entry in the machine-wide hive whose exe sits in an
    /// administrator-only folder: replacing that exe needs administrator rights already, so the elevation grants
    /// nothing a swap could not (see <see cref="Decide"/>).
    /// </summary>
    public static ScanUninstallPlan? Compose(ScanProgram program, bool quiet, string windowsDir, IReadOnlyList<string> adminRoots, string? userProfile)
    {
        var raw = quiet ? program.QuietUninstallString : program.UninstallString;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var expanded = ScanPaths.ExpandForUser(raw, userProfile);
        if (expanded.Contains('%', StringComparison.Ordinal))
        {
            return null;
        }
        var (target, args) = ScanPaths.SplitCommand(expanded);
        var name = ScanPaths.FileName(target);
        if (string.Equals(name, "msiexec.exe", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "msiexec", StringComparison.OrdinalIgnoreCase))
        {
            return ComposeMsi(program, quiet, args, windowsDir);
        }
        if (!ScanPaths.IsRooted(target) || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || ScanPaths.IsUnder(target, windowsDir) || Refused.Contains(name) || args.IndexOfAny(ShellMetacharacters) >= 0)
        {
            return null;
        }
        return new ScanUninstallPlan(target, args, adminRoots.Any(r => ScanPaths.IsUnder(target, r)), quiet, program.FromMachine);
    }

    // msiexec only for a product the machine-wide hive registers under that very product code; a silent switch only when that entry declared a quiet string.
    private static ScanUninstallPlan? ComposeMsi(ScanProgram program, bool quiet, string args, string windowsDir)
    {
        var code = ProductCode().Match(args);
        if (!program.FromMachine || !program.WindowsInstaller || !code.Success || !Regex.IsMatch(args, @"/[IiXx]", RegexOptions.CultureInvariant)
            || !string.Equals(program.RegistryKeyName, code.Value, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var arguments = quiet ? "/X" + code.Value + " /qn /norestart" : "/X" + code.Value;
        return new ScanUninstallPlan(windowsDir.TrimEnd('\\') + @"\System32\msiexec.exe", arguments, true, quiet, true);
    }

    public static bool SignerMatchesPublisher(string? signer, string? publisher)
    {
        var a = ScanKey.NormalizePublisher(signer).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var b = ScanKey.NormalizePublisher(publisher).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return a.Any(x => x.Length >= 4 && b.Contains(x, StringComparer.Ordinal));
    }

    /// <summary>
    /// Whether the plan may run and with a full token. Elevation needs all of: an entry from the machine-wide hive,
    /// an exe under Program Files or Windows in a folder chain only administrators can write, and a valid signature
    /// from the publisher that hive recorded. Anything less runs as the signed-in user.
    /// </summary>
    public static (bool Allowed, bool Elevated, string? Reason) Decide(
        ScanUninstallPlan plan, ScanSignerInfo signer, bool chainValid, string machinePublisher, bool pathAdminOnly)
    {
        if (IsMsiexec(plan.Exe))
        {
            return (true, plan.FromMachine, null);
        }
        if (ScanKey.NormalizePublisher(signer.Signer).Contains("microsoft", StringComparison.Ordinal)
            || ScanKey.NormalizePublisher(machinePublisher).Contains("microsoft", StringComparison.Ordinal))
        {
            return (false, false, "system component");
        }
        switch (signer.State)
        {
            case ScanSignStates.Signed:
                if (!chainValid)
                {
                    return (false, false, "uninstaller signature is not valid");
                }
                if (!SignerMatchesPublisher(signer.Signer, machinePublisher) && (plan.Quiet || !string.IsNullOrWhiteSpace(machinePublisher)))
                {
                    return (false, false, plan.Quiet ? "a silent uninstaller must be signed by the publisher" : "uninstaller signer does not match the publisher");
                }
                return (true, plan.FromMachine && plan.AdminOnlyTarget && pathAdminOnly, null);
            case ScanSignStates.Unsigned:
                return plan.Quiet
                    ? (false, false, "a silent uninstaller must be signed by the publisher")
                    : (true, false, null);
            default:
                return (false, false, "uninstaller not found");
        }
    }
}
