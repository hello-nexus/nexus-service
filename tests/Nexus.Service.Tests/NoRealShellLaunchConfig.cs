using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Nexus.Service.Platform;
using Xunit.Sdk;

[assembly: Nexus.Service.Tests.FailOnRealShellLaunch]

namespace Nexus.Service.Tests;

/// <summary>No test may open a browser, Finder or an app on the developer's desktop; code that launches takes an <see cref="IShellLauncher"/> and tests pass <see cref="FakeShellLauncher"/>.</summary>
internal static class NoRealShellLaunchConfig
{
    /// <summary>Attempts naming this host belong to the guard's own tests, which take them; the per-test check leaves them alone.</summary>
    internal const string GuardProbeHost = "shell-launcher-guard.invalid";

    private static readonly List<string> s_attempts = new();

    internal static string? TakeAttempt(Func<string, bool>? match = null)
    {
        lock (s_attempts)
        {
            var i = s_attempts.FindIndex(a => match?.Invoke(a) ?? true);
            if (i < 0)
                return null;
            var attempt = s_attempts[i];
            s_attempts.RemoveAt(i);
            return attempt;
        }
    }

    [ModuleInitializer]
    internal static void Init() =>
        ShellLauncher.BlockRealLaunches(psi =>
        {
            var line = $"{psi.FileName} {string.Join(' ', psi.ArgumentList)} {psi.Arguments}".TrimEnd();
            lock (s_attempts)
                s_attempts.Add($"{line}\n{Environment.StackTrace}");
            Console.Error.WriteLine($"[test-host] blocked a real shell launch: {line}");
        });
}

/// <summary>Fails the running test when a real launch was attempted; the launcher's catch-all callers cannot swallow it. Under parallel runs the failure can land on a neighbor test: the message carries the culprit's stack.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class FailOnRealShellLaunchAttribute : BeforeAfterTestAttribute
{
    public override void After(MethodInfo methodUnderTest)
    {
        if (NoRealShellLaunchConfig.TakeAttempt(a => !a.Contains(NoRealShellLaunchConfig.GuardProbeHost, StringComparison.Ordinal)) is { } attempt)
        {
            throw new InvalidOperationException($"A test attempted a real shell launch (browser/Finder/app): {attempt}");
        }
    }
}

internal sealed class FakeShellLauncher : IShellLauncher
{
    public ConcurrentQueue<ProcessStartInfo> Started { get; } = new();

    public Process? Start(ProcessStartInfo psi)
    {
        Started.Enqueue(psi);
        return null;
    }
}
