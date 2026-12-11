using System.Diagnostics;

namespace Nexus.Service.Platform;

/// <summary>Hands a URL, path or app to the desktop; every real launch goes through <see cref="ShellLauncher.Default"/>, which a test host disables.</summary>
public interface IShellLauncher
{
    Process? Start(ProcessStartInfo psi);
}

public sealed class ShellLauncher : IShellLauncher
{
    public static readonly ShellLauncher Default = new();

    private static Action<ProcessStartInfo>? s_onBlockedLaunch;

    private ShellLauncher() { }

    /// <summary>Test hosts only: each later launch is reported to <paramref name="onAttempt"/> (callers swallow exceptions) and then throws.</summary>
    public static void BlockRealLaunches(Action<ProcessStartInfo> onAttempt) =>
        Volatile.Write(ref s_onBlockedLaunch, onAttempt);

    public static bool IsDesktopOpener(string fileName) =>
        fileName is "open" or "/usr/bin/open" or "xdg-open" or "/usr/bin/xdg-open";

    public static void ThrowIfBlocked(ProcessStartInfo psi)
    {
        var onAttempt = Volatile.Read(ref s_onBlockedLaunch);
        if (onAttempt is null)
        {
            return;
        }
        onAttempt(psi);
        throw new InvalidOperationException(
            $"Real shell launch blocked in the test host: {psi.FileName} {string.Join(' ', psi.ArgumentList)} {psi.Arguments}".TrimEnd());
    }

    public Process? Start(ProcessStartInfo psi)
    {
        ThrowIfBlocked(psi);
        return Process.Start(psi);
    }
}
