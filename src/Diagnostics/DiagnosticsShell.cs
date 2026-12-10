using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Diagnostics;

/// <summary>Result of a bounded shell-out. ExitCode is -1 on spawn failure or a
/// timeout kill (Stdout/Stderr then hold what was read before it), and the killed
/// child's own code when it wrote past the cap; Stdout/Stderr are each bounded.</summary>
public readonly record struct ShellResult(int ExitCode, string Stdout, string Stderr);

/// <summary>
/// Shared shell-out helper for the diagnostics module's journalctl/systemctl/
/// bcdedit/wevtutil calls. Drains stdout and stderr concurrently so a child
/// writing to the unread stream can never deadlock the caller against a full
/// pipe buffer, holds at most MaxOutputChars of each in memory (a child that
/// writes past it is killed and its output returned truncated), and awaits exit
/// under a timeout (killing on expiry). Every diagnostics ShellOut should go
/// through this rather than hand-rolling Process.Start + synchronous reads.
/// </summary>
public static class DiagnosticsShell
{
    internal const int MaxOutputChars = 1_000_000;

    // A grandchild outside the killed tree can hold a pipe open.
    private static readonly TimeSpan PipeDrainAfterKill = TimeSpan.FromSeconds(2);

    public static ShellResult Run(string fileName, int timeoutMs, params string[] args) =>
        RunAsync(fileName, timeoutMs, args).GetAwaiter().GetResult();

    public static async Task<ShellResult> RunAsync(string fileName, int timeoutMs, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return new ShellResult(-1, "", "");
            }

            // Never fault, so the timeout return below leaves no unobserved task behind.
            var stdoutTask = ReadBoundedAsync(proc, proc.StandardOutput);
            var stderrTask = ReadBoundedAsync(proc, proc.StandardError);

            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* best-effort */ }
                // The partial output still lets a poller such as EventLogMonitor advance past it.
                try
                {
                    await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(PipeDrainAfterKill).ConfigureAwait(false);
                    return new ShellResult(-1, stdoutTask.Result, stderrTask.Result);
                }
                catch (TimeoutException)
                {
                    return new ShellResult(-1, "", "");
                }
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return new ShellResult(proc.ExitCode, stdout, stderr);
        }
        catch
        {
            return new ShellResult(-1, "", "");
        }
    }

    private static async Task<string> ReadBoundedAsync(Process proc, StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                var take = Math.Min(read, MaxOutputChars - text.Length);
                text.Append(buffer, 0, take);
                if (take < read)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { /* exited or disposed */ }
                    break;
                }
            }
        }
        catch
        {
            // The pipe broke under a kill; keep what was read.
        }
        return text.ToString();
    }
}
