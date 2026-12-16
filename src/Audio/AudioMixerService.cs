using System;
using System.Collections.Generic;
using System.Threading;
using Nexus.Service.Activity;
using Nexus.Service.Models.Activity;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;

namespace Nexus.Service.Audio;

/// <summary>Live per-app strips from <see cref="IAudioSessionProvider"/>, plus
/// levels remembered across an app restart and named preset sets.</summary>
public sealed class AudioMixerService : IDisposable
{
    internal static readonly TimeSpan FollowDebounce = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan EchoSuppressionWindow = TimeSpan.FromMilliseconds(1500);
    internal static readonly TimeSpan GraceWindow = TimeSpan.FromSeconds(2);
    internal const double FollowDeltaThreshold = 0.01;
    // Wide enough to absorb float32 rounding on a single-percent step.
    private const double DeltaEpsilon = 1e-6;

    private readonly IAudioSessionProvider _sessions;
    private readonly IVolumeProvider _volume;
    private readonly IAudioDeviceProvider _devices;
    private readonly IConfigStore _store;
    private readonly MultiplexHub _hub;
    private readonly Action<string> _log;
    private readonly TimeProvider _clock;
    private readonly object _lock = new();
    /// <summary>Strip ids seen in the last snapshot. A sticky level is applied on
    /// the absent-to-present edge only, so re-applying never fights a user (or
    /// the app itself) who moves the level afterwards.</summary>
    private readonly HashSet<string> _present = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _lastObservedDefaultVolume = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingEcho> _pendingEcho = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _restoreGraceUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingFollow> _pendingFollows = new(StringComparer.OrdinalIgnoreCase);
    private string _lastDefaultEndpointId = "";
    private DateTimeOffset _endpointGraceUntil = DateTimeOffset.MinValue;
    private long _nextGeneration;
    private bool _disposed;
    private long _configRevision;

    private sealed class PendingEcho
    {
        public double Target;
        public double? PreWriteVolume;
        public DateTimeOffset ExpiresAt;
        public bool Dragging;
        public long Generation;
        public double? SuppressedVolume;
        public ITimer? Timer;
    }

    private sealed class PendingFollow
    {
        public double Volume;
        public long Generation;
        public ITimer Timer = null!;
    }

    public AudioMixerService(
        IAudioSessionProvider sessions,
        IVolumeProvider volume,
        IAudioDeviceProvider devices,
        IConfigStore store,
        MultiplexHub hub)
        : this(sessions, volume, devices, store, hub, ServiceLog.Info, TimeProvider.System)
    {
    }

    internal AudioMixerService(
        IAudioSessionProvider sessions,
        IVolumeProvider volume,
        IAudioDeviceProvider devices,
        IConfigStore store,
        MultiplexHub hub,
        Action<string> log,
        TimeProvider? clock = null)
    {
        _sessions = sessions;
        _volume = volume;
        _devices = devices;
        _store = store;
        _hub = hub;
        _log = log;
        _clock = clock ?? TimeProvider.System;
        _sessions.SessionsChanged += OnSessionsChanged;
    }

    public void Dispose()
    {
        _sessions.SessionsChanged -= OnSessionsChanged;
        List<ITimer>? timers = null;
        List<(string Id, double Volume)>? flushedLogs = null;
        lock (_lock)
        {
            _disposed = true;
            FlushAllPendingFollowsLocked(ref timers, ref flushedLogs);
            CancelAllPendingEchoesLocked(ref timers);
        }
        DisposeTimers(timers);
        LogFlushedFollows(flushedLogs);
    }

    public AudioMixerState GetState()
    {
        var settings = _store.Load().AudioMixer;
        return new AudioMixerState
        {
            Supported = _sessions.Supported,
            Sessions = DefaultOutputSessions(_sessions.GetSessions()),
            StickyLevels = settings.StickyLevels,
            Presets = new List<AudioMixerPresetDto>(settings.Presets),
        };
    }

    public void SetVolume(string id, double volume, bool commit, string source, bool log = true)
    {
        if (id.Length == 0) return;
        var clamped = Math.Clamp(volume, 0, 1);
        List<ITimer>? timersToDispose = null;
        lock (_lock)
        {
            RecordOwnWriteLocked(id, clamped, dragging: !commit, _clock.GetUtcNow(), ref timersToDispose);
        }
        DisposeTimers(timersToDispose);
        _sessions.SetVolume(id, clamped);
        if (commit)
        {
            RememberLevel(id, level => level.Volume = clamped);
            if (log) LogLevelSaved(id, clamped, source);
        }
    }

    internal void LogLevelSaved(string id, double volume, string source)
    {
        if (IsSystemSounds(id)) return;
        var clamped = Math.Clamp(volume, 0, 1);
        _log($"[audio-mixer] level saved {SanitizeLogToken(id)} volume {clamped:0.00} source={source}");
    }

    public void SetMuted(string id, bool muted, string source)
    {
        if (id.Length == 0) return;
        _sessions.SetMuted(id, muted);
        if (IsSystemSounds(id)) return;
        RememberLevel(id, level => level.Muted = muted);
        _log($"[audio-mixer] mute saved {SanitizeLogToken(id)} muted={(muted ? "true" : "false")} source={source}");
    }

    private static bool IsSystemSounds(string id) =>
        string.Equals(id, AudioMixerIds.SystemSounds, StringComparison.OrdinalIgnoreCase);

    private static string SanitizeLogToken(string value)
    {
        foreach (var c in value)
        {
            if (char.IsControl(c))
                return new string(Array.FindAll(value.ToCharArray(), ch => !char.IsControl(ch)));
        }
        return value;
    }

    public void SetSticky(bool enabled)
    {
        List<ITimer>? timers = null;
        lock (_lock)
        {
            _store.Update(s => s.AudioMixer.StickyLevels = enabled);
            if (!enabled) timers = CancelAllPendingFollowsLocked();
        }
        DisposeTimers(timers);
        BumpConfig();
    }

    /// <summary>Drops every remembered level.</summary>
    public void ClearLevels()
    {
        List<ITimer>? timers;
        lock (_lock)
        {
            _store.Update(s => s.AudioMixer.Levels.Clear());
            timers = CancelAllPendingFollowsLocked();
        }
        DisposeTimers(timers);
        BumpConfig();
    }

    /// <summary>Saved preset, or why it was refused. Overwriting an existing
    /// preset is always allowed; only a new one can hit the cap.</summary>
    public sealed record SavePresetResult(AudioMixerPresetDto? Preset, string Error);

    /// <summary>Refusal reasons, so a caller can tell them apart without parsing prose.</summary>
    public const string ErrorNoName = "preset needs a name";
    public const string ErrorLimitReached = "preset limit reached";
    public const string ErrorDuplicateName = "a preset already has that name";
    public const string ErrorNoSuchPreset = "no such preset";

    public SavePresetResult SavePreset(SaveAudioMixerPresetBody body)
    {
        var name = ClampName(body.Name);
        if (name.Length == 0) return new SavePresetResult(null, ErrorNoName);

        var apps = body.Apps ?? CaptureRunningApps();
        var preset = new AudioMixerPresetDto
        {
            Id = body.Id.Length > 0 ? body.Id : Guid.NewGuid().ToString("N")[..8],
            Name = name,
            MasterVolume = body.IncludeMaster is false ? null : CaptureMaster(),
            Apps = apps,
        };
        if (body.IncludeDevices is not false) CaptureDevices(preset);

        // Checked inside Update (which holds the store lock) rather than against
        // a prior Load(), so two panels saving the same name cannot both pass.
        var error = "";
        _store.Update(s =>
        {
            var index = s.AudioMixer.Presets.FindIndex(p => p.Id == preset.Id);
            if (index < 0 && s.AudioMixer.Presets.Count >= MaxPresets)
            {
                error = ErrorLimitReached;
                return;
            }
            if (HasName(s.AudioMixer.Presets, name, preset.Id))
            {
                error = ErrorDuplicateName;
                return;
            }
            if (index >= 0) s.AudioMixer.Presets[index] = preset;
            else s.AudioMixer.Presets.Add(preset);
        });
        if (error.Length > 0) return new SavePresetResult(null, error);
        BumpConfig();
        return new SavePresetResult(preset, "");
    }

    /// <summary>A preset is picked by name on the tile, so two that read the
    /// same are indistinguishable there. Stored names are already trimmed and
    /// clamped, so a plain case-insensitive compare is the whole test.</summary>
    private static bool HasName(List<AudioMixerPresetDto> presets, string name, string exceptId)
    {
        foreach (var p in presets)
        {
            if (p.Id == exceptId) continue;
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Longest preset name kept. Chips sit in a row on a 4x4 tile, so a
    /// long name would either wrap or push its neighbours off.</summary>
    public const int MaxPresetNameLength = 10;

    /// <summary>Most presets kept. The tile pages them by measured width, so a
    /// larger set is more paging than anyone will click through.</summary>
    public const int MaxPresets = 10;

    /// <summary>Renames in place; the captured levels and devices are untouched.
    /// Returns "" on success, else the refusal reason.</summary>
    public string RenamePreset(string id, string name)
    {
        var trimmed = ClampName(name);
        if (id.Length == 0 || trimmed.Length == 0) return ErrorNoName;
        var error = ErrorNoSuchPreset;
        _store.Update(s =>
        {
            if (HasName(s.AudioMixer.Presets, trimmed, id))
            {
                error = ErrorDuplicateName;
                return;
            }
            foreach (var p in s.AudioMixer.Presets)
            {
                if (p.Id != id) continue;
                p.Name = trimmed;
                error = "";
                break;
            }
        });
        if (error.Length == 0) BumpConfig();
        return error;
    }

    /// <summary>TrimEnd after the cut as well: a name clipped mid-word would
    /// otherwise keep a trailing space, which renders as a different name than
    /// it compares as.</summary>
    private static string ClampName(string name)
    {
        var stripped = new string(Array.FindAll(name.ToCharArray(), c => !char.IsControl(c)));
        var trimmed = stripped.Trim();
        return trimmed.Length <= MaxPresetNameLength ? trimmed : trimmed[..MaxPresetNameLength].TrimEnd();
    }

    public bool DeletePreset(string id)
    {
        var removed = false;
        _store.Update(s => removed = s.AudioMixer.Presets.RemoveAll(p => p.Id == id) > 0);
        if (removed) BumpConfig();
        return removed;
    }

    /// <summary>Writes the live strips and the remembered levels, so an app that
    /// is closed when the preset is picked still opens at the preset's level.</summary>
    public bool ApplyPreset(string id)
    {
        AudioMixerPresetDto? preset = null;
        foreach (var p in _store.Load().AudioMixer.Presets)
        {
            if (p.Id == id) { preset = p; break; }
        }
        if (preset is null) return false;

        if (preset.OutputDeviceId.Length > 0) _devices.SetDefaultOutput(preset.OutputDeviceId);
        if (preset.InputDeviceId.Length > 0) _devices.SetDefaultInput(preset.InputDeviceId);

        if (preset.MasterVolume is double master)
        {
            _volume.SetVolume(Math.Clamp(master, 0, 1));
            PanelTopics.BroadcastVolume(_hub);
        }

        List<ITimer>? timersToDispose = null;
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            foreach (var app in preset.Apps)
            {
                if (app.Id.Length == 0) continue;
                var clamped = Math.Clamp(app.Volume, 0, 1);
                RecordOwnWriteLocked(app.Id, clamped, dragging: false, now, ref timersToDispose);
            }
        }
        DisposeTimers(timersToDispose);

        foreach (var app in preset.Apps)
        {
            if (app.Id.Length == 0) continue;
            var clamped = Math.Clamp(app.Volume, 0, 1);
            _sessions.SetVolume(app.Id, clamped);
            _sessions.SetMuted(app.Id, app.Muted);
        }

        // Mute above is a one-shot explicit action; restore never reads Levels.Muted.
        var saved = new List<(string Id, double Volume)>(preset.Apps.Count);
        lock (_lock)
        {
            _store.Update(s =>
            {
                foreach (var app in preset.Apps)
                {
                    if (app.Id.Length == 0 || IsSystemSounds(app.Id)) continue;
                    var volume = Math.Clamp(app.Volume, 0, 1);
                    if (s.AudioMixer.Levels.TryGetValue(app.Id, out var existing))
                    {
                        existing.Name = app.Name;
                        existing.Volume = volume;
                    }
                    else
                    {
                        s.AudioMixer.Levels[app.Id] = new AudioMixerLevelDto { Name = app.Name, Volume = volume };
                    }
                    saved.Add((app.Id, volume));
                }
            });
        }
        foreach (var (appId, volume) in saved)
        {
            _log($"[audio-mixer] preset applied {SanitizeLogToken(preset.Name)} ({SanitizeLogToken(preset.Id)}): {SanitizeLogToken(appId)} volume {volume:0.00} source=preset");
        }
        // Bump rather than a plain broadcast: applying can move the endpoints,
        // and the revision is what tells every open mixer to re-read them
        // instead of waiting out its device poll.
        BumpConfig();
        return true;
    }

    /// <summary>Most ids kept in a saved order per direction.</summary>
    public const int MaxOrdered = 64;

    /// <summary>Replaces the saved device order for one direction. Blank and repeated ids
    /// are dropped; ids of devices that are not plugged in are kept on purpose.
    /// Returns "" on success, else the refusal reason.</summary>
    public string SetOrder(string direction, IEnumerable<string>? ids)
    {
        var isOutput = string.Equals(direction, "output", StringComparison.OrdinalIgnoreCase);
        if (!isOutput && !string.Equals(direction, "input", StringComparison.OrdinalIgnoreCase)) return ErrorUnknownDirection;

        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids ?? Array.Empty<string>())
        {
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id)) unique.Add(id);
        }
        var clean = unique;
        if (unique.Count > MaxOrdered)
        {
            // Detected ids always survive the cap, so a drag is never lost to a
            // pile of stale ids; the stale ones are cut from the tail.
            var list = _devices.ListDevices();
            var detected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in isOutput ? list.Outputs : list.Inputs) detected.Add(d.Id);
            // A provider that failed to enumerate returns nothing in either
            // direction; trimming then would cut by position and could drop what
            // the user just dragged. One empty direction alone is a real PC.
            if (list.Outputs.Count == 0 && list.Inputs.Count == 0) return ErrorDevicesUnavailable;
            var budget = Math.Max(0, MaxOrdered - unique.FindAll(detected.Contains).Count);
            clean = unique.FindAll(id => detected.Contains(id) || budget-- > 0);
        }
        _store.Update(s =>
        {
            if (isOutput) s.AudioMixer.OutputOrder = clean;
            else s.AudioMixer.InputOrder = clean;
        });
        BumpConfig();
        return "";
    }

    public const string ErrorUnknownDirection = "unknown direction";
    public const string ErrorDevicesUnavailable = "audio devices could not be read";

    /// <summary>The device list with detected devices from the saved order
    /// first, in that order, then the rest in the provider's order. The saved
    /// order rides along whole so an unplugged device keeps its slot on the next write.</summary>
    public AudioDeviceList ListDevices()
    {
        var list = _devices.ListDevices();
        var settings = _store.Load().AudioMixer;
        var outputOrder = settings.OutputOrder;
        var inputOrder = settings.InputOrder;
        list.Outputs = SavedOrderFirst(list.Outputs, outputOrder);
        list.Inputs = SavedOrderFirst(list.Inputs, inputOrder);
        list.OutputOrder = new List<string>(outputOrder);
        list.InputOrder = new List<string>(inputOrder);
        return list;
    }

    internal static List<AudioDevice> SavedOrderFirst(List<AudioDevice> devices, List<string> saved)
    {
        if (saved.Count == 0) return devices;
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < saved.Count; i++) rank.TryAdd(saved[i], i);
        var head = new List<AudioDevice>();
        var tail = new List<AudioDevice>();
        foreach (var d in devices) (rank.ContainsKey(d.Id) ? head : tail).Add(d);
        head.Sort((a, b) => rank[a.Id].CompareTo(rank[b.Id]));
        head.AddRange(tail);
        return head;
    }

    /// <summary>
    /// Makes <paramref name="deviceId"/> the default output or input and tells open mixers. The
    /// routes and the app actions both come here, so the provider call and the notification
    /// cannot drift apart.
    /// </summary>
    public bool SetDefaultDevice(bool output, string deviceId)
    {
        var set = output ? _devices.SetDefaultOutput(deviceId) : _devices.SetDefaultInput(deviceId);
        if (set)
        {
            NotifyEndpointsChanged();
        }
        return set;
    }

    /// <summary>The default output or input moved, so open mixers must re-read
    /// the device list rather than wait out their poll.</summary>
    public void NotifyEndpointsChanged() => BumpConfig();

    /// <summary>Gated on the audio/mixer topic having subscribers (AppBootstrap).</summary>
    public void StartStreaming() => _sessions.StartStreaming();

    public void StopStreaming() => _sessions.StopStreaming();

    private List<AudioMixerPresetEntryDto> CaptureRunningApps()
    {
        // Only apps the user has set a level for: a strip they never touched
        // would otherwise get its live Windows state frozen into the preset.
        HashSet<string> saved;
        lock (_lock) { saved = new HashSet<string>(_store.Load().AudioMixer.Levels.Keys, StringComparer.OrdinalIgnoreCase); }
        var apps = new List<AudioMixerPresetEntryDto>();
        foreach (var s in DefaultOutputSessions(_sessions.GetSessions()))
        {
            if (!saved.Contains(s.Id)) continue;
            apps.Add(new AudioMixerPresetEntryDto
            {
                Id = s.Id,
                Name = s.Name,
                Volume = s.Volume,
                Muted = s.Muted,
            });
        }
        return apps;
    }

    private void CaptureDevices(AudioMixerPresetDto preset)
    {
        AudioDeviceList list;
        try { list = _devices.ListDevices(); }
        catch { return; }
        foreach (var d in list.Outputs)
        {
            if (!d.IsDefault) continue;
            preset.OutputDeviceId = d.Id;
            preset.OutputDeviceName = d.Name;
            break;
        }
        foreach (var d in list.Inputs)
        {
            if (!d.IsDefault) continue;
            preset.InputDeviceId = d.Id;
            preset.InputDeviceName = d.Name;
            break;
        }
    }

    private double? CaptureMaster()
    {
        var state = _volume.GetState();
        return state.Supported ? Math.Clamp(state.Volume, 0, 1) : null;
    }

    private void RememberLevel(string id, Action<AudioMixerLevelDto> mutate)
    {
        if (IsSystemSounds(id)) return;
        var name = "";
        foreach (var s in _sessions.GetSessions())
        {
            if (!string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)) continue;
            name = s.Name;
            break;
        }

        lock (_lock)
        {
            _store.Update(s =>
            {
                if (!s.AudioMixer.Levels.TryGetValue(id, out var level))
                {
                    level = new AudioMixerLevelDto { Volume = 1 };
                    s.AudioMixer.Levels[id] = level;
                }
                if (name.Length > 0) level.Name = name;
                mutate(level);
            });
        }
    }

    private void OnSessionsChanged()
    {
        ProcessSessionsSnapshot();
        Broadcast();
        BroadcastSessionChange();
    }

    private (string Id, string Name, double Volume, bool Muted, bool Active)[] _lastStrips = Array.Empty<(string, string, double, bool, bool)>();

    /// <summary>
    /// Pings the meter-free topic only when a strip appeared, vanished, or changed level, mute or activity.
    /// A snapshot that moves only meters is compared in place and allocates nothing, so the cost at
    /// meter rate (another surface streaming) is one pass over the strips.
    /// </summary>
    private void BroadcastSessionChange()
    {
        if (!_hub.TopicHasSubscribers(PanelTopics.AudioSessions)) return;
        var all = _sessions.GetSessions();
        lock (_lock)
        {
            var last = _lastStrips;
            var index = 0;
            var changed = false;
            foreach (var s in all)
            {
                if (!s.OnDefault) continue;
                if (index >= last.Length || last[index].Id != s.Id || last[index].Name != s.Name
                    || last[index].Volume != Math.Round(s.Volume, 2) || last[index].Muted != s.Muted || last[index].Active != s.Active)
                {
                    changed = true;
                    break;
                }
                index++;
            }
            if (!changed && index == last.Length) return;
            var next = new List<(string, string, double, bool, bool)>();
            foreach (var s in all)
            {
                if (s.OnDefault) next.Add((s.Id, s.Name, Math.Round(s.Volume, 2), s.Muted, s.Active));
            }
            _lastStrips = next.ToArray();
        }
        PanelTopics.BroadcastAudioSessions(_hub);
    }

    private void ProcessSessionsSnapshot()
    {
        var snapshot = _sessions.GetSnapshot();
        var sessions = DefaultOutputSessions(snapshot.Sessions);
        var now = _clock.GetUtcNow();

        // Every read of and write to AudioMixer.Levels goes through _lock: this
        // runs on the helper-push thread at up to 10Hz while route threads
        // mutate the same dictionary, and a TryGetValue racing a resize
        // corrupts it. _lock is always taken OUTSIDE the store's own lock.
        List<(string Id, double Volume)>? pendingRestores = null;
        List<(string Id, double Volume)>? flushedLogs = null;
        List<ITimer>? timersToDispose = null;
        lock (_lock)
        {
            var endpointId = snapshot.DefaultEndpointId;
            var endpointSwitched = endpointId.Length > 0
                && _lastDefaultEndpointId.Length > 0
                && !string.Equals(_lastDefaultEndpointId, endpointId, StringComparison.Ordinal);
            _lastDefaultEndpointId = endpointId;

            if (endpointSwitched)
            {
                _endpointGraceUntil = now + GraceWindow;
                // Cancel rather than flush: a sample read across the switch belongs to the old endpoint.
                timersToDispose = CancelAllPendingFollowsLocked();
                CancelAllPendingEchoesLocked(ref timersToDispose);
            }

            var settings = _store.Load().AudioMixer;
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in sessions) live.Add(s.Id);

            foreach (var id in _present)
            {
                if (live.Contains(id)) continue;
                _lastObservedDefaultVolume.Remove(id);
                _restoreGraceUntil.Remove(id);
                CancelPendingEchoLocked(id, ref timersToDispose);
                if (!endpointSwitched)
                {
                    FlushPendingFollowLocked(id, ref timersToDispose, ref flushedLogs);
                }
            }
            _present.RemoveWhere(id => !live.Contains(id));

            foreach (var s in sessions)
            {
                // Add() is the edge test: false means we already saw this strip.
                if (_present.Add(s.Id))
                {
                    if (s.DefaultVolume is double initialVol)
                    {
                        _lastObservedDefaultVolume[s.Id] = Math.Clamp(initialVol, 0, 1);
                    }
                    if (!settings.StickyLevels) continue;
                    if (IsSystemSounds(s.Id)) continue;
                    if (!settings.Levels.TryGetValue(s.Id, out var level)) continue;

                    var target = Math.Clamp(level.Volume, 0, 1);
                    (pendingRestores ??= new List<(string, double)>()).Add((s.Id, target));
                    CancelPendingEchoLocked(s.Id, ref timersToDispose);
                    _pendingEcho[s.Id] = new PendingEcho
                    {
                        Target = target,
                        PreWriteVolume = s.DefaultVolume is double restoreInitial ? Math.Clamp(restoreInitial, 0, 1) : null,
                        ExpiresAt = now + EchoSuppressionWindow,
                        Dragging = false,
                        Generation = ++_nextGeneration,
                    };
                    _restoreGraceUntil[s.Id] = now + GraceWindow;
                    if (s.DefaultVolume.HasValue)
                    {
                        _lastObservedDefaultVolume[s.Id] = target;
                    }
                    continue;
                }

                // Missing per-device fields (older helper or no default endpoint) mean no follow.
                if (endpointId.Length == 0 || s.DefaultVolume is not double rawDefaultVol)
                {
                    _lastObservedDefaultVolume.Remove(s.Id);
                    continue;
                }
                var defaultVol = Math.Clamp(rawDefaultVol, 0, 1);

                if (endpointSwitched || now < _endpointGraceUntil)
                {
                    _lastObservedDefaultVolume[s.Id] = defaultVol;
                    continue;
                }

                if (_pendingEcho.TryGetValue(s.Id, out var echo))
                {
                    if (now < echo.ExpiresAt)
                    {
                        if (Math.Abs(defaultVol - echo.Target) <= FollowDeltaThreshold + DeltaEpsilon)
                        {
                            if (!echo.Dragging)
                            {
                                _pendingEcho.Remove(s.Id);
                                if (echo.Timer is not null) (timersToDispose ??= new List<ITimer>()).Add(echo.Timer);
                            }
                            _lastObservedDefaultVolume[s.Id] = defaultVol;
                        }
                        else if (!echo.Dragging)
                        {
                            // A real Windows change inside the echo window may not trigger another
                            // snapshot once the window ends; re-evaluate it when the window expires.
                            echo.SuppressedVolume = defaultVol;
                            if (echo.Timer is null && !_disposed)
                            {
                                var id = s.Id;
                                var gen = echo.Generation;
                                echo.Timer = _clock.CreateTimer(_ => OnEchoWindowExpired(id, gen), null, echo.ExpiresAt - now, Timeout.InfiniteTimeSpan);
                            }
                        }
                        continue;
                    }
                    _pendingEcho.Remove(s.Id);
                    if (echo.Timer is not null) (timersToDispose ??= new List<ITimer>()).Add(echo.Timer);
                }

                if (_restoreGraceUntil.TryGetValue(s.Id, out var graceUntil))
                {
                    if (now < graceUntil)
                    {
                        _lastObservedDefaultVolume[s.Id] = defaultVol;
                        continue;
                    }
                    _restoreGraceUntil.Remove(s.Id);
                }

                if (!_lastObservedDefaultVolume.TryGetValue(s.Id, out var lastVol))
                {
                    _lastObservedDefaultVolume[s.Id] = defaultVol;
                    continue;
                }

                if (Math.Abs(defaultVol - lastVol) + DeltaEpsilon < FollowDeltaThreshold)
                {
                    continue;
                }
                _lastObservedDefaultVolume[s.Id] = defaultVol;

                if (!settings.StickyLevels) continue;
                if (IsSystemSounds(s.Id)) continue;
                if (!settings.Levels.ContainsKey(s.Id)) continue;

                if (ScheduleFollowLocked(s.Id, defaultVol) is { } oldTimer)
                {
                    (timersToDispose ??= new List<ITimer>()).Add(oldTimer);
                }
            }
        }

        DisposeTimers(timersToDispose);
        LogFlushedFollows(flushedLogs);
        if (pendingRestores is null) return;

        foreach (var (id, volume) in pendingRestores)
        {
            ServiceLog.Info($"[audio-mixer] sticky restore {id} volume {volume:0.00}");
            // Volume only: a saved mute is never re-applied, since a session
            // reappearing (service start, helper reconnect) is not a user action.
            _sessions.SetVolume(id, volume, defaultOnly: true);
        }
    }

    private void RecordOwnWriteLocked(string id, double volume, bool dragging, DateTimeOffset now, ref List<ITimer>? timersToDispose)
    {
        if (CancelPendingFollowLocked(id) is { } followTimer)
        {
            (timersToDispose ??= new List<ITimer>()).Add(followTimer);
        }
        double? previousPreWrite = _pendingEcho.TryGetValue(id, out var existingEcho) ? existingEcho.PreWriteVolume : null;
        CancelPendingEchoLocked(id, ref timersToDispose);
        if (!_present.Contains(id)) return;

        double? preWrite = previousPreWrite ?? (_lastObservedDefaultVolume.TryGetValue(id, out var observed) ? observed : null);
        _pendingEcho[id] = new PendingEcho
        {
            Target = volume,
            PreWriteVolume = preWrite,
            ExpiresAt = now + EchoSuppressionWindow,
            Dragging = dragging,
            Generation = ++_nextGeneration,
        };
        if (_lastObservedDefaultVolume.ContainsKey(id))
        {
            _lastObservedDefaultVolume[id] = volume;
        }
    }

    private void OnEchoWindowExpired(string id, long generation)
    {
        List<ITimer>? timersToDispose = null;
        lock (_lock)
        {
            if (_disposed || !_pendingEcho.TryGetValue(id, out var echo) || echo.Generation != generation)
            {
                return;
            }
            _pendingEcho.Remove(id);
            if (echo.Timer is not null) (timersToDispose ??= new List<ITimer>()).Add(echo.Timer);
            EvaluateSuppressedEchoLocked(id, echo, _clock.GetUtcNow(), ref timersToDispose);
        }
        DisposeTimers(timersToDispose);
    }

    private void EvaluateSuppressedEchoLocked(string id, PendingEcho echo, DateTimeOffset now, ref List<ITimer>? timersToDispose)
    {
        if (echo.Dragging || echo.SuppressedVolume is not double suppressedVol || !_present.Contains(id))
        {
            return;
        }
        if (now < _endpointGraceUntil)
        {
            _lastObservedDefaultVolume[id] = suppressedVol;
            return;
        }
        if (_restoreGraceUntil.TryGetValue(id, out var graceUntil))
        {
            if (now < graceUntil)
            {
                _lastObservedDefaultVolume[id] = suppressedVol;
                return;
            }
            _restoreGraceUntil.Remove(id);
        }
        if (!_lastObservedDefaultVolume.TryGetValue(id, out var lastVol))
        {
            _lastObservedDefaultVolume[id] = suppressedVol;
            return;
        }
        if (Math.Abs(suppressedVol - echo.Target) + DeltaEpsilon < FollowDeltaThreshold)
        {
            _lastObservedDefaultVolume[id] = suppressedVol;
            return;
        }
        if (echo.PreWriteVolume is double preWrite && Math.Abs(suppressedVol - preWrite) + DeltaEpsilon < FollowDeltaThreshold)
        {
            // Equal to the pre-write level means a stale sample; rebaseline without following.
            _lastObservedDefaultVolume[id] = suppressedVol;
            return;
        }
        if (Math.Abs(suppressedVol - lastVol) + DeltaEpsilon < FollowDeltaThreshold)
        {
            return;
        }
        _lastObservedDefaultVolume[id] = suppressedVol;

        var settings = _store.Load().AudioMixer;
        if (!settings.StickyLevels || IsSystemSounds(id) || !settings.Levels.ContainsKey(id))
        {
            return;
        }
        if (ScheduleFollowLocked(id, suppressedVol) is { } oldTimer)
        {
            (timersToDispose ??= new List<ITimer>()).Add(oldTimer);
        }
    }

    private ITimer? ScheduleFollowLocked(string id, double volume)
    {
        if (_disposed) return null;
        var generation = ++_nextGeneration;
        var oldTimer = _pendingFollows.TryGetValue(id, out var existing) ? existing.Timer : null;
        var pending = new PendingFollow { Volume = volume, Generation = generation };
        _pendingFollows[id] = pending;
        pending.Timer = _clock.CreateTimer(_ => FlushFollow(id, generation), null, FollowDebounce, Timeout.InfiniteTimeSpan);
        return oldTimer;
    }

    private ITimer? CancelPendingFollowLocked(string id)
    {
        if (!_pendingFollows.Remove(id, out var pending)) return null;
        return pending.Timer;
    }

    private List<ITimer>? CancelAllPendingFollowsLocked()
    {
        if (_pendingFollows.Count == 0) return null;
        var timers = new List<ITimer>(_pendingFollows.Count);
        foreach (var pending in _pendingFollows.Values) timers.Add(pending.Timer);
        _pendingFollows.Clear();
        return timers;
    }

    private void CancelPendingEchoLocked(string id, ref List<ITimer>? timersToDispose)
    {
        if (!_pendingEcho.Remove(id, out var echo) || echo.Timer is null) return;
        (timersToDispose ??= new List<ITimer>()).Add(echo.Timer);
    }

    private void CancelAllPendingEchoesLocked(ref List<ITimer>? timersToDispose)
    {
        if (_pendingEcho.Count == 0) return;
        foreach (var echo in _pendingEcho.Values)
        {
            if (echo.Timer is not null) (timersToDispose ??= new List<ITimer>()).Add(echo.Timer);
        }
        _pendingEcho.Clear();
    }

    private void FlushPendingFollowLocked(string id, ref List<ITimer>? timersToDispose, ref List<(string Id, double Volume)>? flushedLogs)
    {
        if (!_pendingFollows.Remove(id, out var pending)) return;
        (timersToDispose ??= new List<ITimer>()).Add(pending.Timer);
        if (PersistFollowLocked(id, pending.Volume))
        {
            (flushedLogs ??= new List<(string, double)>()).Add((id, pending.Volume));
        }
    }

    private void FlushAllPendingFollowsLocked(ref List<ITimer>? timersToDispose, ref List<(string Id, double Volume)>? flushedLogs)
    {
        if (_pendingFollows.Count == 0) return;
        foreach (var (id, pending) in _pendingFollows)
        {
            (timersToDispose ??= new List<ITimer>()).Add(pending.Timer);
            if (PersistFollowLocked(id, pending.Volume))
            {
                (flushedLogs ??= new List<(string, double)>()).Add((id, pending.Volume));
            }
        }
        _pendingFollows.Clear();
    }

    private bool PersistFollowLocked(string id, double volume)
    {
        var settings = _store.Load().AudioMixer;
        if (!settings.StickyLevels || IsSystemSounds(id) || !settings.Levels.ContainsKey(id))
        {
            return false;
        }
        var saved = false;
        _store.Update(s =>
        {
            if (!s.AudioMixer.StickyLevels) return;
            if (!s.AudioMixer.Levels.TryGetValue(id, out var level)) return;
            if (Math.Abs(level.Volume - volume) + DeltaEpsilon < FollowDeltaThreshold) return;
            level.Volume = volume;
            saved = true;
        });
        return saved;
    }

    private static void DisposeTimers(List<ITimer>? timers)
    {
        if (timers is null) return;
        foreach (var timer in timers) timer.Dispose();
    }

    private void LogFlushedFollows(List<(string Id, double Volume)>? flushedLogs)
    {
        if (flushedLogs is null) return;
        foreach (var (id, volume) in flushedLogs)
        {
            LogLevelSaved(id, volume, "windows");
        }
    }

    private void FlushFollow(string id, long generation)
    {
        double volume;
        ITimer timer;
        bool saved;
        lock (_lock)
        {
            if (_disposed || !_pendingFollows.TryGetValue(id, out var pending) || pending.Generation != generation)
            {
                return;
            }
            _pendingFollows.Remove(id);
            volume = pending.Volume;
            timer = pending.Timer;
            saved = PersistFollowLocked(id, volume);
        }
        timer.Dispose();
        if (saved)
        {
            LogLevelSaved(id, volume, "windows");
        }
    }

    private void BumpConfig()
    {
        Interlocked.Increment(ref _configRevision);
        Broadcast();
    }

    private void Broadcast()
    {
        if (!_hub.TopicHasSubscribers(PanelTopics.AudioMixer)) return;
        var frame = new AudioMixerFrame
        {
            Supported = _sessions.Supported,
            Sessions = DefaultOutputSessions(_sessions.GetSessions()),
            ConfigRevision = Interlocked.Read(ref _configRevision),
        };
        var env = WsEnvelope.Build(PanelTopics.AudioMixer, frame, AppJsonContext.Default.AudioMixerFrame);
        _ = _hub.BroadcastTopicAsync(PanelTopics.AudioMixer, env);
    }

    /// <summary>The mixer widget only lists apps rendering to the default
    /// output; the volume-target resolver reads every strip unfiltered.</summary>
    private static List<AudioSessionDto> DefaultOutputSessions(IReadOnlyList<AudioSessionDto> sessions)
    {
        var result = new List<AudioSessionDto>();
        foreach (var s in sessions)
        {
            if (s.OnDefault) result.Add(s);
        }
        return result;
    }
}
