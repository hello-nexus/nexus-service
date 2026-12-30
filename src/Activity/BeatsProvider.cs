using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Platform.Linux;

namespace Nexus.Service.Activity;

/// <summary>
/// Linux audio beat detector: <c>ffmpeg -f pulse</c> records the source picked
/// in Lighting settings (by default the monitor of the current default sink,
/// so what is playing) through PulseAudio or pipewire-pulse, inside the user's
/// session, and feeds float32 stereo PCM to the shared <see cref="AudioAnalyser"/>.
/// <c>pactl subscribe</c> re-resolves the source when the default output or the
/// device set changes. Windows uses <see cref="WasapiLoopbackBeatsProvider"/>,
/// macOS <see cref="MacAudioBeatsProvider"/>.
/// </summary>
public sealed class BeatsProvider : IBeatsProvider
{
    private const int SampleRate = AudioAnalyser.SampleRate;
    private const int Channels = 2;
    private const int WindowSize = AudioAnalyser.WindowSize;
    private const int BytesPerSample = 4;
    private const int WindowBytes = WindowSize * Channels * BytesPerSample;
    // The pulse default fragment is far larger and lags the lights.
    private const int FragmentBytes = SampleRate / 50 * Channels * BytesPerSample;
    private const int PactlTimeoutMs = 3000;
    private const int TickMs = 50;
    private const int PickCheckMs = 1000;
    private const int KillWaitMs = 1000;
    // A run must last this long before the retry backoff resets, so a source that dies after a moment backs off.
    private const int HealthyRunMs = 10_000;
    // A monitor of a suspended sink delivers nothing; after this the analyser gets silence so the lights settle.
    private const int SilenceAfterMs = 250;
    private static readonly int[] BackoffMs = [1000, 2000, 5000, 10_000, 30_000];

    private readonly IConfigStore _store;
    private readonly AudioAnalyser _analyser = new();
    private readonly object _analyseLock = new();
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private TaskCompletionSource _wake = NewWake();
    private volatile bool _graphChanged;

    public BeatsProvider(IConfigStore store) => _store = store;

    public event Action? OnBeat;

    public void Start()
    {
        lock (_lock)
        {
            if (_cts is not null)
            {
                return;
            }
            var cts = _cts = new CancellationTokenSource();
            LinuxSession.SessionAdopted += Wake;
            _ = Task.Run(async () =>
            {
                try { await SuperviseAsync(cts.Token); }
                finally { cts.Dispose(); }
            });
        }
    }

    // Returns without waiting: a stalled pactl must not hold the caller's lock.
    // The cancelled supervisor kills its children on its own and never feeds
    // the analyser again (Analyse checks the token under the same lock).
    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            if (cts is null)
            {
                return;
            }
            LinuxSession.SessionAdopted -= Wake;
        }
        try { cts.Cancel(); } catch { }
        lock (_analyseLock)
        {
            _analyser.Reset();
        }
    }

    public void Dispose() => Stop();

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Wake() => Interlocked.Exchange(ref _wake, NewWake()).TrySetResult();

    private (bool Input, string Id) Pick()
    {
        var l = _store.Load().Lighting;
        return (l.AudioOutputDeviceDirection == "input", l.AudioOutputDeviceId ?? "");
    }

    private async Task SuperviseAsync(CancellationToken ct)
    {
        string? lastProblem = null;
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            var wake = Volatile.Read(ref _wake).Task;
            string? problem;
            try
            {
                problem = await CaptureOnceAsync(ct, () =>
                {
                    if (lastProblem is not null)
                    {
                        Console.Error.WriteLine("[beats] capture running again");
                    }
                    lastProblem = null;
                    attempt = 0;
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                problem = $"capture failed: {ex.Message}";
            }
            if (ct.IsCancellationRequested)
            {
                break;
            }
            // No capture until the retry lands: settle the lights instead of holding the last level.
            lock (_analyseLock)
            {
                if (!ct.IsCancellationRequested)
                {
                    _analyser.Reset();
                }
            }
            var delay = BackoffMs[Math.Min(attempt, BackoffMs.Length - 1)];
            attempt++;
            // Logged once per distinct problem; retries stay quiet.
            if (problem != lastProblem)
            {
                Console.Error.WriteLine($"[beats] {problem}; retrying");
                lastProblem = problem;
            }
            try
            {
                await Task.WhenAny(wake, Task.Delay(delay, ct));
            }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One capture session; returns why it ended. Retargets in place while it runs.</summary>
    private async Task<string> CaptureOnceAsync(CancellationToken ct, Action onRunning)
    {
        if (LinuxSession.IsRootDaemon && LinuxSession.SessionUid is null)
        {
            return "waiting for a user login: capture runs in the user's sound session, never as root";
        }
        var ffmpeg = FfmpegResolver.Path;
        if (ffmpeg is null)
        {
            return "ffmpeg not found or not runnable (the bundled build needs the PulseAudio client library, libpulse)";
        }

        var pick = Pick();
        // Watch before resolving: a default or device change landing between the two
        // (PipeWire adding its sinks just after a restart) would otherwise go unseen.
        _graphChanged = false;
        Process? watch = StartWatch();
        Process? proc = null;
        try
        {
            var (target, listed, problem) = ResolveTarget(pick);
            if (problem is not null)
            {
                return problem;
            }
            if (!listed && watch is not null)
            {
                Kill(watch);
                watch.Dispose();
                watch = null;
            }
            ct.ThrowIfCancellationRequested();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                proc = StartFfmpeg(ffmpeg, target);
                if (proc is null)
                {
                    return "no user session adopted yet";
                }
                Console.Error.WriteLine($"[beats] capturing {(target.Input ? "input" : "output")} '{target.Label}' ({target.Source}) as uid {LinuxSession.SessionUid?.ToString() ?? "self"}"
                    + (target.FallbackReason is null ? "" : $": {target.FallbackReason}")
                    + (listed ? "" : ": pactl unavailable, the server picks the default and changes are not followed"));

                var stderrTail = new string[1];
                _ = DrainStderrAsync(proc, stderrTail);
                long lastWindow = Environment.TickCount64;
                long firstWindow = 0;
                var healthy = false;
                var reader = ReadWindowsAsync(proc, ct, () =>
                {
                    var t = Environment.TickCount64;
                    Volatile.Write(ref lastWindow, t);
                    if (firstWindow == 0)
                    {
                        firstWindow = t;
                    }
                    else if (!healthy && t - firstWindow >= HealthyRunMs)
                    {
                        healthy = true;
                        onRunning();
                    }
                });

                var silence = new float[WindowSize];
                var lastPickCheck = Environment.TickCount64;
                var retarget = false;
                while (!reader.IsCompleted)
                {
                    await Task.WhenAny(reader, Task.Delay(TickMs, ct));
                    ct.ThrowIfCancellationRequested();
                    var now = Environment.TickCount64;
                    if (now - Volatile.Read(ref lastWindow) > SilenceAfterMs)
                    {
                        Analyse(silence, silence, silence, ct);
                        Volatile.Write(ref lastWindow, now - SilenceAfterMs + TickMs);
                    }
                    var pickMoved = false;
                    if (now - lastPickCheck >= PickCheckMs)
                    {
                        lastPickCheck = now;
                        pickMoved = Pick() != pick;
                        // A watcher that ended (or never started) is replaced; the graph may have moved meanwhile.
                        if (listed && (watch is null || HasExited(watch)))
                        {
                            if (watch is not null)
                            {
                                Kill(watch);
                                watch.Dispose();
                            }
                            watch = StartWatch();
                            _graphChanged = true;
                        }
                    }
                    if (!pickMoved && !_graphChanged)
                    {
                        continue;
                    }
                    _graphChanged = false;
                    pick = Pick();
                    var (next, nextListed, nextProblem) = ResolveTarget(pick);
                    if (nextProblem is not null)
                    {
                        // The server went away; ffmpeg exits with it, so let the reader end the session.
                        continue;
                    }
                    if (next.Source != target.Source || nextListed != listed)
                    {
                        target = next;
                        listed = nextListed;
                        retarget = true;
                        break;
                    }
                }
                Kill(proc);
                if (!retarget)
                {
                    var code = SafeExitCode(proc);
                    var tail = Volatile.Read(ref stderrTail[0]);
                    proc.Dispose();
                    proc = null;
                    return $"ffmpeg capture of {target.Source} ended (exit {code}{(tail is null ? "" : $": {tail}")})";
                }
                proc.Dispose();
                proc = null;
            }
        }
        finally
        {
            if (proc is not null)
            {
                Kill(proc);
                proc.Dispose();
            }
            if (watch is not null)
            {
                Kill(watch);
                watch.Dispose();
            }
        }
    }

    /// <summary>Asks the user's sound server for the graph. Without pactl, falls back to the server-side default aliases.</summary>
    private static (PulseCaptureTarget Target, bool Listed, string? Problem) ResolveTarget((bool Input, string Id) pick)
    {
        var info = SessionAudioCli.Run("pactl", PactlTimeoutMs, "info");
        if (info.Status == SessionAudioCli.Status.NotInstalled)
        {
            return (PulseAudioGraph.Unlisted(pick.Input), false, null);
        }
        if (!info.Ok)
        {
            return (default, false, $"no PulseAudio/PipeWire sound server reachable for uid {LinuxSession.SessionUid?.ToString() ?? "self"} ({info.Error})");
        }
        var sinks = SessionAudioCli.Run("pactl", PactlTimeoutMs, "list", "sinks");
        var sources = SessionAudioCli.Run("pactl", PactlTimeoutMs, "list", "sources");
        if (!sinks.Ok || !sources.Ok)
        {
            return (default, false, $"pactl could not list devices ({(sinks.Ok ? sources.Error : sinks.Error)})");
        }
        var (defaultSink, defaultSource) = PulseAudioGraph.ParseInfo(info.Stdout);
        var target = PulseAudioGraph.Resolve(pick.Input, pick.Id, defaultSink, defaultSource,
            PulseAudioGraph.ParseList(sinks.Stdout), PulseAudioGraph.ParseList(sources.Stdout));
        return (target, true, null);
    }

    internal static List<string> FfmpegArgs(string source) =>
    [
        "-nostdin", "-hide_banner", "-loglevel", "error",
        "-f", "pulse",
        "-name", "Nexus", "-stream_name", "Music Reactive lighting",
        "-sample_rate", SampleRate.ToString(), "-channels", Channels.ToString(),
        "-fragment_size", FragmentBytes.ToString(),
        "-i", source,
        "-f", "f32le", "-acodec", "pcm_f32le", "-ar", SampleRate.ToString(), "-ac", Channels.ToString(),
        "-",
    ];

    private static Process? StartFfmpeg(string ffmpeg, PulseCaptureTarget target)
    {
        var psi = SessionAudioCli.Psi(ffmpeg, FfmpegArgs(target.Source));
        if (psi is null)
        {
            return null;
        }
        var proc = SessionAudioCli.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
        FfmpegTracker.Track(proc.Id);
        return proc;
    }

    /// <summary><c>pactl subscribe</c> flags graph changes; its exit (server gone) is caught by ffmpeg ending too.</summary>
    private Process? StartWatch()
    {
        var psi = SessionAudioCli.Psi("pactl", ["subscribe"]);
        if (psi is null)
        {
            return null;
        }
        Process? proc;
        try { proc = SessionAudioCli.Start(psi); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[beats] pactl subscribe failed to start: {ex.Message}; default-output changes are not followed");
            return null;
        }
        if (proc is null)
        {
            return null;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                while (await proc.StandardOutput.ReadLineAsync() is { } line)
                {
                    if (PulseAudioGraph.IsGraphEvent(line))
                    {
                        _graphChanged = true;
                    }
                }
            }
            catch { /* killed */ }
        });
        _ = proc.StandardError.ReadToEndAsync();
        return proc;
    }

    private static async Task DrainStderrAsync(Process proc, string[] tail)
    {
        try
        {
            while (await proc.StandardError.ReadLineAsync() is { } line)
            {
                if (line.Length > 0)
                {
                    Volatile.Write(ref tail[0], line);
                    Console.Error.WriteLine($"[beats] ffmpeg: {line}");
                }
            }
        }
        catch { /* killed */ }
    }

    private async Task ReadWindowsAsync(Process proc, CancellationToken ct, Action onWindow)
    {
        var buffer = new byte[WindowBytes];
        var interleaved = new float[WindowSize * Channels];
        var samples = new float[WindowSize];
        var left = new float[WindowSize];
        var right = new float[WindowSize];
        try
        {
            var stream = proc.StandardOutput.BaseStream;
            while (!ct.IsCancellationRequested)
            {
                var read = 0;
                while (read < WindowBytes)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(read, WindowBytes - read), ct);
                    if (n <= 0)
                    {
                        return;
                    }
                    read += n;
                }
                Buffer.BlockCopy(buffer, 0, interleaved, 0, WindowBytes);
                AudioAnalyser.Deinterleave(interleaved, samples, left, right, 0.70710677f);
                onWindow();
                Analyse(samples, left, right, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private void Analyse(float[] samples, float[] left, float[] right, CancellationToken ct)
    {
        lock (_analyseLock)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }
            _analyser.Analyse(samples, null, left, right);
        }
        try { OnBeat?.Invoke(); }
        catch { /* subscriber errors */ }
    }

    private static bool HasExited(Process proc)
    {
        try { return proc.HasExited; }
        catch { return true; }
    }

    private static string SafeExitCode(Process proc)
    {
        try { return proc.HasExited ? proc.ExitCode.ToString() : "killed"; }
        catch { return "?"; }
    }

    private static void Kill(Process proc)
    {
        try
        {
            FfmpegTracker.Untrack(proc.Id);
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(KillWaitMs);
            }
        }
        catch { }
    }
}
