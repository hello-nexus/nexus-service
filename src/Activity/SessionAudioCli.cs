using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using Nexus.Service.Platform.Linux;

namespace Nexus.Service.Activity;

/// <summary>
/// Spawns clients of the user's sound server (pactl, wpctl, the ffmpeg pulse
/// capture) inside the user's session: as the session user when the service is
/// the root daemon, never as root, and not at all before a session is adopted.
/// Output is forced to the C locale so the parsers see English field names.
/// </summary>
internal static class SessionAudioCli
{
    internal enum Status { Ok, Failed, NotInstalled, NoSession }

    internal readonly record struct Result(Status Status, string Stdout, string Error)
    {
        public bool Ok => Status == Status.Ok;
    }

    /// <summary>Run a short-lived client and wait for it.</summary>
    public static Result Run(string tool, int timeoutMs, params string[] args)
    {
        var psi = Psi(tool, args);
        if (psi is null)
        {
            return new(Status.NoSession, "", "no user session adopted yet");
        }
        Process? proc;
        try
        {
            proc = Start(psi);
        }
        catch (Win32Exception ex)
        {
            return new(Status.NotInstalled, "", ex.Message);
        }
        catch (Exception ex)
        {
            return new(Status.Failed, "", ex.Message);
        }
        if (proc is null)
        {
            return new(Status.Failed, "", "process did not start");
        }
        using (proc)
        {
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new(Status.Failed, "", $"{tool} timed out after {timeoutMs} ms");
            }
            string output, error;
            try
            {
                output = stdout.GetAwaiter().GetResult();
                error = stderr.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                return new(Status.Failed, "", ex.Message);
            }
            if (proc.ExitCode == 0)
            {
                return new(Status.Ok, output, "");
            }
            var line = FirstLine(error);
            return new(IsExecFailure(proc.ExitCode) ? Status.NotInstalled : Status.Failed, output,
                line.Length > 0 ? line : $"{tool} exited with {proc.ExitCode}");
        }
    }

    /// <summary>Start info for a long-running client, or null before a root daemon adopts a session.</summary>
    public static ProcessStartInfo? Psi(string tool, IReadOnlyList<string> args)
    {
        if (LinuxSession.TryWrapSessionAudioClient(tool, [.. args]) is not { } wrapped)
        {
            return null;
        }
        var psi = new ProcessStartInfo
        {
            FileName = wrapped.File,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in wrapped.Args)
        {
            psi.ArgumentList.Add(a);
        }
        // setpriv keeps the environment, so this reaches the tool itself.
        psi.Environment["LC_ALL"] = "C";
        // libpulse names the client's user from USER/LOGNAME, which still say root under setpriv.
        if (wrapped.File != tool && LinuxSession.SessionUserName is { } user)
        {
            psi.Environment["USER"] = user;
            psi.Environment["LOGNAME"] = user;
        }
        return psi;
    }

    /// <summary>
    /// Process.Start serialized against <see cref="LinuxSession.ConnectAsSessionUser"/>'s
    /// temporary euid drop, so the fork never inherits a half-dropped uid and
    /// setpriv keeps the root it needs to switch users.
    /// </summary>
    public static Process? Start(ProcessStartInfo psi)
    {
        Process? proc = null;
        LinuxSession.ConnectSerialized(() => proc = Process.Start(psi));
        return proc;
    }

    // setpriv's exit status for a program it could not exec.
    internal static bool IsExecFailure(int exitCode) => exitCode is 126 or 127;

    internal static string FirstLine(string text)
    {
        var t = text.Trim();
        var nl = t.IndexOf('\n');
        return (nl < 0 ? t : t[..nl]).Trim();
    }
}
