using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using Nexus.Service.Models.Activity;
using Nexus.Service.Platform;

namespace Nexus.Service.Activity;

/// <summary>One PulseAudio/PipeWire playback stream ("sink input").</summary>
internal sealed record LinuxSinkInput(
    uint Index, string Id, string Name, double Volume, bool Muted, bool Corked, string Sink, bool OnDefault);

/// <summary>
/// Linux per-app levels over <c>pactl</c> (PulseAudio, or PipeWire through
/// pipewire-pulse). <c>pactl subscribe</c> reports changes, so nothing is polled
/// while the audio graph is idle. Needs pactl 16+ for JSON output. pactl exposes
/// no level metering, so <see cref="AudioSessionDto.Peak"/> stays 0.
/// </summary>
public sealed class LinuxAudioSessionProvider : IAudioSessionProvider, IDisposable
{
    private const double NormalVolume = 65536;
    private const int DebounceMs = 80;
    private const int RetryMs = 5000;

    private readonly object _lock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Dictionary<string, (double Volume, bool DefaultOnly)> _pendingVolume = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _pendingMute = new(StringComparer.Ordinal);
    private List<LinuxSinkInput> _inputs = new();
    private AudioSessionSnapshot _snapshot = AudioSessionSnapshot.Empty;
    private Process? _subscriber;
    private bool _dirty = true;
    private volatile bool _supported;
    private volatile bool _disposed;

    public LinuxAudioSessionProvider()
    {
        new Thread(WatchLoop) { IsBackground = true, Name = "audio-mixer-watch" }.Start();
        new Thread(WorkLoop) { IsBackground = true, Name = "audio-mixer-work" }.Start();
    }

    public bool Supported => _supported;

    public event Action? SessionsChanged;

    public IReadOnlyList<AudioSessionDto> GetSessions() => GetSnapshot().Sessions;

    public AudioSessionSnapshot GetSnapshot()
    {
        lock (_lock) { return _snapshot; }
    }

    // Writes are queued and coalesced: a slider drag outruns one pactl spawn per step.
    public void SetVolume(string id, double volume, bool defaultOnly = false)
    {
        if (string.IsNullOrEmpty(id) || !double.IsFinite(volume)) return;
        lock (_lock) { _pendingVolume[id] = (Math.Clamp(volume, 0, 1), defaultOnly); }
        _wake.Set();
    }

    public void SetMuted(string id, bool muted)
    {
        if (string.IsNullOrEmpty(id)) return;
        lock (_lock) { _pendingMute[id] = muted; }
        _wake.Set();
    }

    // Change events already arrive as they happen; there is no rate to raise.
    public void StartStreaming() => MarkDirty();

    public void StopStreaming() { }

    private void MarkDirty()
    {
        lock (_lock) { _dirty = true; }
        _wake.Set();
    }

    private void WatchLoop()
    {
        while (!_disposed)
        {
            try
            {
                using var proc = Process.Start(SubscribeCommand());
                if (proc is not null)
                {
                    lock (_lock) { _subscriber = proc; }
                    if (_disposed) Kill(proc);
                    proc.ErrorDataReceived += static (_, _) => { };
                    proc.BeginErrorReadLine();
                    // Whatever changed before the subscription was up.
                    MarkDirty();
                    while (proc.StandardOutput.ReadLine() is { } line)
                    {
                        if (IsRelevantEvent(line)) MarkDirty();
                    }
                    Kill(proc);
                    proc.WaitForExit(1000);
                }
            }
            catch (Exception ex)
            {
                if (!_disposed) Console.Error.WriteLine($"[audio-linux] subscribe failed: {ex.Message}");
            }
            finally
            {
                lock (_lock) { _subscriber = null; }
            }
            if (_disposed) return;
            // No session adopted yet, or the audio server restarted.
            MarkDirty();
            Thread.Sleep(RetryMs);
        }
    }

    private void WorkLoop()
    {
        while (!_disposed)
        {
            _wake.WaitOne();
            if (_disposed) return;
            try
            {
                Flush();
                bool dirty;
                lock (_lock) { dirty = _dirty; }
                if (!dirty) continue;
                // One change raises a burst of events.
                Thread.Sleep(DebounceMs);
                lock (_lock) { _dirty = false; }
                Refresh();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[audio-linux] mixer update failed: {ex.Message}");
            }
        }
    }

    private void Flush()
    {
        List<KeyValuePair<string, (double Volume, bool DefaultOnly)>> volumes;
        List<KeyValuePair<string, bool>> mutes;
        List<LinuxSinkInput> inputs;
        lock (_lock)
        {
            if (_pendingVolume.Count == 0 && _pendingMute.Count == 0) return;
            volumes = new(_pendingVolume);
            mutes = new(_pendingMute);
            _pendingVolume.Clear();
            _pendingMute.Clear();
            inputs = _inputs;
        }
        foreach (var (id, write) in volumes)
        {
            var level = ((int)Math.Round(write.Volume * NormalVolume)).ToString(CultureInfo.InvariantCulture);
            foreach (var input in inputs)
            {
                if (input.Id != id || (write.DefaultOnly && !input.OnDefault)) continue;
                Run("set-sink-input-volume", input.Index.ToString(CultureInfo.InvariantCulture), level);
            }
        }
        foreach (var (id, muted) in mutes)
        {
            foreach (var input in inputs)
            {
                if (input.Id != id) continue;
                Run("set-sink-input-mute", input.Index.ToString(CultureInfo.InvariantCulture), muted ? "1" : "0");
            }
        }
        lock (_lock) { _dirty = true; }
    }

    private void Refresh()
    {
        var info = Run("--format=json", "info");
        var ok = info.Length > 0;
        var defaultSink = ParseDefaultSink(info);
        var inputs = ok
            ? ParseInputs(Run("--format=json", "list", "sink-inputs"), ParseSinkNames(Run("list", "short", "sinks")), defaultSink)
            : new List<LinuxSinkInput>();
        var next = new AudioSessionSnapshot(Group(inputs), defaultSink);
        bool changed;
        lock (_lock)
        {
            changed = _supported != ok || _snapshot.DefaultEndpointId != defaultSink || !Same(_snapshot.Sessions, next.Sessions);
            _inputs = inputs;
            _snapshot = next;
            _supported = ok;
        }
        if (changed) SessionsChanged?.Invoke();
    }

    // "Event 'change' on sink-input #12". The server event covers a new default output.
    internal static bool IsRelevantEvent(string line)
        => line.Contains(" on sink-input #", StringComparison.Ordinal)
        || line.Contains(" on server", StringComparison.Ordinal);

    internal static string ParseDefaultSink(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Text(doc.RootElement, "default_sink_name");
        }
        catch (JsonException) { return ""; }
    }

    internal static Dictionary<uint, string> ParseSinkNames(string shortList)
    {
        var names = new Dictionary<uint, string>();
        foreach (var line in shortList.Split('\n'))
        {
            var cols = line.Split('\t');
            if (cols.Length >= 2 && uint.TryParse(cols[0], NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                names[index] = cols[1];
        }
        return names;
    }

    internal static List<LinuxSinkInput> ParseInputs(string json, IReadOnlyDictionary<uint, string> sinks, string defaultSink)
    {
        var result = new List<LinuxSinkInput>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("index", out var indexValue) || !indexValue.TryGetUInt32(out var index)) continue;
            var props = item.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            var (id, name) = Identify(props);
            // Loopbacks and other module streams belong to no app.
            if (id.Length == 0) continue;
            var sink = "";
            if (item.TryGetProperty("sink", out var sinkValue) && sinkValue.TryGetUInt32(out var sinkIndex))
                sink = sinks.TryGetValue(sinkIndex, out var sinkName) ? sinkName : "";
            result.Add(new LinuxSinkInput(index, id, name, Volume(item), Flag(item, "mute"), Flag(item, "corked"),
                // A stream still being routed has no sink yet; it is about to land on the default.
                sink, sink.Length == 0 || sink == defaultSink));
        }
        return result;
    }

    internal static (string Id, string Name) Identify(JsonElement props)
    {
        if (props.ValueKind != JsonValueKind.Object) return ("", "");
        var app = Text(props, "application.name");
        var binary = Text(props, "application.process.binary");
        // Speech Dispatcher keeps a silent placeholder stream open for the whole login.
        if (binary == "sd_dummy") return ("", "");
        if (Text(props, "media.role") == "event") return (AudioMixerIds.SystemSounds, "System sounds");
        var key = binary.Length == 0 || (IsHost(binary) && app.Length > 0) ? app : binary;
        // ".bin": wrapper-launched apps (vesktop.bin).
        if (key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || key.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) key = key[..^4];
        if (key.Length == 0) return ("", "");
        var name = app.Length == 0 || IsGenericName(app) ? char.ToUpperInvariant(key[0]) + key[1..] : app;
        return (key.ToLowerInvariant(), name);
    }

    // What Chromium/Electron apps report for any of their streams, whatever the app is.
    private static bool IsGenericName(string app)
        => app is "Chromium" or "Chromium input" or "WEBRTC VoiceEngine" or "Electron" or "Playback" or "ALSA Playback";

    // Runtimes shared by unrelated apps: keyed on the binary, every Wine game would be one strip.
    private static bool IsHost(string binary)
        => binary.StartsWith("wine", StringComparison.OrdinalIgnoreCase)
        || binary.StartsWith("python", StringComparison.OrdinalIgnoreCase)
        || binary is "electron" or "java" or "node";

    internal static List<AudioSessionDto> Group(IReadOnlyList<LinuxSinkInput> inputs)
    {
        var byId = new SortedDictionary<string, List<LinuxSinkInput>>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            if (!byId.TryGetValue(input.Id, out var list)) byId[input.Id] = list = new();
            list.Add(input);
        }
        var result = new List<AudioSessionDto>();
        foreach (var (id, streams) in byId)
        {
            var strip = new AudioSessionDto { Id = id, Name = streams[0].Name, Muted = true, OnDefault = false };
            foreach (var s in streams)
            {
                strip.Volume = Math.Max(strip.Volume, s.Volume);
                strip.Muted &= s.Muted;
                strip.Active |= !s.Corked;
                if (s.OnDefault)
                {
                    strip.OnDefault = true;
                    strip.DefaultVolume = Math.Max(strip.DefaultVolume ?? 0, s.Volume);
                }
                if (s.Sink.Length > 0 && !strip.DeviceIds.Contains(s.Sink)) strip.DeviceIds.Add(s.Sink);
            }
            strip.DeviceIds.Sort(StringComparer.Ordinal);
            result.Add(strip);
        }
        return result;
    }

    private static bool Same(IReadOnlyList<AudioSessionDto> a, IReadOnlyList<AudioSessionDto> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var (x, y) = (a[i], b[i]);
            if (x.Id != y.Id || x.Name != y.Name || x.Volume != y.Volume || x.Muted != y.Muted
                || x.Active != y.Active || x.OnDefault != y.OnDefault || x.DefaultVolume != y.DefaultVolume || x.DeviceIds.Count != y.DeviceIds.Count)
            {
                return false;
            }
            for (var d = 0; d < x.DeviceIds.Count; d++)
            {
                if (x.DeviceIds[d] != y.DeviceIds[d]) return false;
            }
        }
        return true;
    }

    private static double Volume(JsonElement item)
    {
        double max = 0;
        if (item.TryGetProperty("volume", out var channels) && channels.ValueKind == JsonValueKind.Object)
        {
            foreach (var channel in channels.EnumerateObject())
            {
                if (channel.Value.ValueKind == JsonValueKind.Object
                    && channel.Value.TryGetProperty("value", out var raw) && raw.TryGetDouble(out var value))
                {
                    max = Math.Max(max, value);
                }
            }
        }
        return Math.Round(Math.Clamp(max / NormalVolume, 0, 1), 4);
    }

    private static bool Flag(JsonElement item, string key)
        => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    private static string Text(JsonElement item, string key)
        => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? "" : "";

    // C.UTF-8: event lines and numbers are localized, app names are not ASCII.
    private static string Run(params string[] args)
    {
        var argv = new string[args.Length + 2];
        argv[0] = "LC_ALL=C.UTF-8";
        argv[1] = "pactl";
        Array.Copy(args, 0, argv, 2, args.Length);
        return ShellExecutor.Run("env", 3000, argv);
    }

    // pdeathsig: the subscription never ends on its own, so without it a crash leaves pactl running.
    private static ProcessStartInfo SubscribeCommand()
    {
        var psi = new ProcessStartInfo("setpriv") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "--pdeathsig", "TERM", "pactl", "subscribe" }) psi.ArgumentList.Add(arg);
        psi.Environment["LC_ALL"] = "C.UTF-8";
        return psi;
    }

    private static void Kill(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_lock)
        {
            if (_subscriber is { } proc) Kill(proc);
        }
        _wake.Set();
    }
}
