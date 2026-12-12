using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nexus.Service.Scan;

/// <summary>What an uninstall may launch: only the program's own interactive uninstaller, checked against its publisher.</summary>
public static partial class ScanUninstallRules
{
    private static readonly HashSet<string> Refused = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "mshta.exe", "rundll32.exe", "regsvr32.exe", "msiexec.exe",
    };

    [GeneratedRegex(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}", RegexOptions.CultureInvariant)]
    private static partial Regex ProductCode();

    public static bool IsMsiexec(string exe) => string.Equals(ScanPaths.FileName(exe), "msiexec.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>The UninstallString as a launch plan; the quiet string is never used. Null when it is not a plain interactive uninstaller.</summary>
    public static ScanUninstallPlan? Compose(string? uninstallString, string windowsDir, IReadOnlyList<string> protectedRoots)
    {
        if (string.IsNullOrWhiteSpace(uninstallString))
        {
            return null;
        }
        var (target, args) = ScanPaths.SplitCommand(Environment.ExpandEnvironmentVariables(uninstallString));
        var name = ScanPaths.FileName(target);
        if (string.Equals(name, "msiexec.exe", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "msiexec", StringComparison.OrdinalIgnoreCase))
        {
            var code = ProductCode().Match(args);
            return code.Success && Regex.IsMatch(args, @"/[IiXx]", RegexOptions.CultureInvariant)
                ? new ScanUninstallPlan(windowsDir.TrimEnd('\\') + @"\System32\msiexec.exe", "/X" + code.Value, true)
                : null;
        }
        if (!ScanPaths.IsRooted(target) || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || ScanPaths.IsUnder(target, windowsDir) || Refused.Contains(name))
        {
            return null;
        }
        if (args.IndexOfAny(new[] { '&', '|', '<', '>', '^' }) >= 0)
        {
            return null;
        }
        return new ScanUninstallPlan(target, args, protectedRoots.Any(r => ScanPaths.IsUnder(target, r)));
    }

    /// <summary>The vendor's QuietUninstallString as a plan, held to the same exe rules; msiexec keeps only its product code and runs without a UI.</summary>
    public static ScanUninstallPlan? ComposeQuiet(string? quietUninstallString, string windowsDir, IReadOnlyList<string> protectedRoots)
    {
        var plan = Compose(quietUninstallString, windowsDir, protectedRoots);
        if (plan is null)
        {
            return null;
        }
        return IsMsiexec(plan.Exe)
            ? plan with { Arguments = plan.Arguments + " /qn /norestart", Quiet = true }
            : plan with { Quiet = true };
    }

    public static bool SignerMatchesPublisher(string? signer, string? publisher)
    {
        var a = ScanKey.NormalizePublisher(signer).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var b = ScanKey.NormalizePublisher(publisher).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return a.Any(x => x.Length >= 4 && b.Contains(x, StringComparer.Ordinal));
    }

    /// <summary>Whether the plan may run and with a full token: a valid signature tied to the publisher earns it, an unsigned installer earns it only inside a protected folder.</summary>
    public static (bool Allowed, bool Elevated, string? Reason) Decide(
        ScanUninstallPlan plan, ScanSignerInfo signer, bool chainValid, string publisher)
    {
        if (IsMsiexec(plan.Exe))
        {
            return (true, true, null);
        }
        if (plan.Quiet && (signer.State != ScanSignStates.Signed || !chainValid || !SignerMatchesPublisher(signer.Signer, publisher)))
        {
            return (false, false, "a silent uninstaller must be signed by the publisher");
        }
        if (ScanKey.NormalizePublisher(signer.Signer).Contains("microsoft", StringComparison.Ordinal)
            || ScanKey.NormalizePublisher(publisher).Contains("microsoft", StringComparison.Ordinal))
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
                if (!string.IsNullOrWhiteSpace(publisher) && !SignerMatchesPublisher(signer.Signer, publisher))
                {
                    return (false, false, "uninstaller signer does not match the publisher");
                }
                return (true, true, null);
            case ScanSignStates.Unsigned:
                return (true, plan.ProtectedLocation, null);
            default:
                return (false, false, "uninstaller not found");
        }
    }
}
