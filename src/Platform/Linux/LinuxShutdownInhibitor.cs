using System;
using System.Diagnostics;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// A logind shutdown "delay" inhibitor, so the lights-off after PrepareForShutdown(true) lands
/// before systemd stops the service (logind waits up to InhibitDelayMaxSec). The in-process
/// D-Bus client cannot receive the inhibitor's fd (no SCM_RIGHTS), so systemd-inhibit holds it
/// around a <c>cat</c> on our stdin pipe: closing the pipe, or this process dying, releases it.
/// </summary>
internal sealed class LinuxShutdownInhibitor : IDisposable
{
    private readonly object _gate = new();
    private Process? _proc;

    /// <summary>Requests the inhibitor unless one is held. True once systemd-inhibit starts; a refusal surfaces later as its exit.</summary>
    public bool Acquire()
    {
        lock (_gate)
        {
            if (_proc is { HasExited: false })
            {
                return true;
            }
            _proc?.Dispose();
            _proc = null;
            try
            {
                var psi = new ProcessStartInfo("systemd-inhibit")
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                };
                foreach (var arg in new[] { "--what=shutdown", "--mode=delay", "--who=Nexus", "--why=Turning off lighting", "cat" })
                {
                    psi.ArgumentList.Add(arg);
                }
                var proc = Process.Start(psi);
                if (proc is null)
                {
                    return false;
                }
                proc.EnableRaisingEvents = true;
                proc.Exited += (_, _) =>
                {
                    // Reached on a release too; only an exit while still held means the lock was refused or lost.
                    lock (_gate)
                    {
                        if (ReferenceEquals(_proc, proc))
                        {
                            ServiceLog.Warn($"[power-events] shutdown delay inhibitor ended (exit {SafeExitCode(proc)})");
                        }
                    }
                };
                _proc = proc;
                return true;
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[power-events] shutdown delay inhibitor unavailable: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>Lets logind proceed. Safe to call when nothing is held.</summary>
    public void Release()
    {
        Process? proc;
        lock (_gate)
        {
            proc = _proc;
            _proc = null;
        }
        if (proc is null)
        {
            return;
        }
        try
        {
            proc.StandardInput.Close();
            if (!proc.WaitForExit(1000))
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch { }
        finally
        {
            proc.Dispose();
        }
    }

    public void Dispose() => Release();

    private static string SafeExitCode(Process proc)
    {
        try { return proc.ExitCode.ToString(); }
        catch { return "?"; }
    }
}
