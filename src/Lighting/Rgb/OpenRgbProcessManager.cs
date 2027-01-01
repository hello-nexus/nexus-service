using System;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Owns the OpenRGB-headless subprocess. Locates the binary in
/// <see cref="AppContext.BaseDirectory"/>/openrgb (where the publish output drops
/// the bundled headless build), and starts/stops it on demand.
///
/// Auto-restart with exponential backoff: 1s → 2s → 4s → 8s → 16s, capped at 30s.
/// Backoff resets after a process has been running for 60+ seconds.
///
/// AOT-safe - pure System.Diagnostics.Process, no reflection.
/// </summary>
public sealed class OpenRgbProcessManager : IDisposable
{
    public const int DefaultPort = 6742;

    /// <summary>How long a kill waits for the process to be gone.</summary>
    internal static readonly TimeSpan PostKillWait = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan StableUptime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    /// <summary>Machine-scope override raising what the daemon prints, for diagnosing
    /// drivers that report their negotiated wire parameters only at debug.</summary>
    internal const string VerbosityEnvVar = "NEXUS_OPENRGB_VERBOSITY";

    /// <summary>Environment variable carrying the per-launch SDK auth secret to the child daemon.</summary>
    internal const string AuthTokenEnvVar = "NEXUS_OPENRGB_AUTH_TOKEN";

    internal const string DefaultHost = "127.0.0.1";

    private const int VersionProbeTimeoutMs = 2000;

    private static int _daemonBuildLogged;

    internal sealed record StartStrategy(Action CleanupOrphans, Action ReclaimBeforeSpawn, Func<Process?> Spawn);

    private readonly object _lock = new();
    private readonly object _startGate = new();
    private readonly StartStrategy? _testStartStrategy;
    private long _stopGeneration;
    private bool _shutdownLatched;
    private readonly string _exePath;
    private readonly Nexus.Service.Persistence.IConfigStore? _store;
    private readonly Nexus.Service.Devices.DeviceControlGate? _gate;
    private readonly RamBusState _ramBus;
    private Process? _proc;
    // Daemons whose kill failed or did not end them in time.
    private readonly List<Process> _unconfirmedExits = new();
    private DateTime _startedUtc;
    private long _startedTicks; // _startedUtc.Ticks, readable without _lock
    private TimeSpan _backoff = InitialBackoff;
    private CancellationTokenSource? _supervisorCts;
    private bool _disposed;
    private readonly OpenRgbLoaderFailureTracker _loaderFailures;
    private int _refusalLogged;
    private string? _authToken;

    /// <summary>Per-launch secret presented by <see cref="OpenRgbController"/> on connect; rotated on every daemon spawn.</summary>
    public string? AuthToken => Volatile.Read(ref _authToken);

    internal static string GenerateAuthToken()
        => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    public OpenRgbProcessManager(string? overrideExePath = null, Nexus.Service.Persistence.IConfigStore? store = null,
        Nexus.Service.Devices.DeviceControlGate? gate = null, bool? giveUpOnLoaderFailures = null, RamBusState? ramBus = null)
        : this(overrideExePath, store, gate, giveUpOnLoaderFailures, testStartStrategy: null, ramBus)
    {
    }

    internal OpenRgbProcessManager(string? overrideExePath, Nexus.Service.Persistence.IConfigStore? store,
        Nexus.Service.Devices.DeviceControlGate? gate, bool? giveUpOnLoaderFailures, StartStrategy? testStartStrategy, RamBusState? ramBus = null)
    {
        _ramBus = ramBus ?? new RamBusState();
        // The emulated x64 daemon on an ARM64 OS fails to load the same way on every launch.
        _loaderFailures = new OpenRgbLoaderFailureTracker(giveUpOnLoaderFailures
            ?? (OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64));
        _exePath = overrideExePath ?? ResolveDefaultPath();
        _store = store;
        _gate = gate;
        _testStartStrategy = testStartStrategy;
    }

    public bool IsAvailable => (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) && File.Exists(_exePath);

    /// <summary>
    /// Maps the override to the daemon's verbosity flag, or null to leave its output
    /// alone. Only these two flags raise what reaches stdout, the channel we relay;
    /// --loglevel sets the ceiling for the daemon's own logfile instead. An argument
    /// the daemon rejects makes it print help rather than serve, so unrecognized
    /// values must not reach the command line.
    /// </summary>
    internal static string? ResolveVerbosityFlag(string? configured) =>
        configured?.Trim().ToLowerInvariant() switch
        {
            "verbose" or "v" => "-v",
            "trace" or "debug" or "vv" => "-vv",
            _ => null,
        };

    /// <summary>
    /// Kills Nexus-owned OpenRGB-headless processes left behind by a crashed or
    /// force-killed service. Never stops a user's separate OpenRGB install.
    /// </summary>
    public static void CleanupOrphans()
        => OpenRgbOrphanCleanup.Cleanup(ResolveDefaultPath(), ResolveConfigDir());

    internal static void CleanupOrphans(string expectedExePath, string expectedConfigDir)
        => OpenRgbOrphanCleanup.Cleanup(expectedExePath, expectedConfigDir);

    // A listener left after the orphan sweep may be the user's own OpenRGB or a Nexus process the sweep logged as still alive.
    internal static bool LogForeignPortHolder(int port = DefaultPort)
    {
        try
        {
            if (!IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(ep => ep.Port == port))
                return false;
            ServiceLog.Warn($"[openrgb-proc] port conflict: port {port} is still in use after the orphan sweep; whatever holds it is left running");
            return true;
        }
        catch (Exception ex)
        {
            ServiceLog.Info($"[openrgb-proc] port check skipped: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>Holds daemon spawn back while an app that uses the SMBus is being ended; replaceable in tests.</summary>
    internal SmbusKillGate KillGate { get; set; } = SmbusKillGate.Shared;

    /// <summary>Raised just before each daemon spawn, the supervisor's respawn included, so a new daemon's first detection pass is known. Handlers must not block or lock.</summary>
    internal event Action? Spawning;

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _proc is { HasExited: false };
            }
        }
    }

    /// <summary>Time since the last spawn, zero before the first; lock-free for callers on the frame path.</summary>
    public TimeSpan SinceLastSpawn
    {
        get
        {
            var t = Volatile.Read(ref _startedTicks);
            return t == 0 ? TimeSpan.Zero : TimeSpan.FromTicks(DateTime.UtcNow.Ticks - t);
        }
    }

    /// <summary>Uptime of the current daemon, zero when none; the bridge watchdog separates "not listening yet" from "stopped answering".</summary>
    public TimeSpan Uptime
    {
        get
        {
            lock (_lock)
            {
                return _proc is { HasExited: false } ? DateTime.UtcNow - _startedUtc : TimeSpan.Zero;
            }
        }
    }

    public string ExePath => _exePath;

    /// <summary>
    /// Resolved path: <c>{AppContext.BaseDirectory}/openrgb/&lt;binary&gt;</c>. The
    /// bundled binary name differs per platform: Windows ships
    /// <c>OpenRGB-headless.exe</c>, macOS <c>OpenRGB-headless</c>, and Linux
    /// <c>openrgb-headless</c>.
    /// </summary>
    public static string ResolveDefaultPath()
    {
        var name = OperatingSystem.IsWindows() ? "OpenRGB-headless.exe"
                 : OperatingSystem.IsLinux() ? "openrgb-headless"
                 : "OpenRGB-headless";
        return Path.Combine(AppContext.BaseDirectory, "openrgb", name);
    }

    /// <summary>
    /// Service-owned OpenRGB config directory, kept separate from any
    /// user-installed OpenRGB. <c>%ProgramData%\Nexus\openrgb-config</c> on
    /// Windows. On Linux and macOS <see cref="Environment.SpecialFolder.CommonApplicationData"/>
    /// resolves to <c>/usr/share</c>, which is root-owned (and read-only on
    /// immutable distros like Bazzite), so headless OpenRGB couldn't write its
    /// config there - use the per-user XDG config dir (Linux) / Application
    /// Support dir (macOS) instead.
    /// </summary>
    public static string ResolveConfigDir()
    {
        // Root system daemon: the machine root is root-owned and writable, and
        // unlike a user home it exists before anyone logs in.
        if (Nexus.Service.Persistence.NexusDataPaths.SystemDaemonRoot is { } daemonRoot)
            return Path.Combine(daemonRoot, "openrgb-config");

        string baseDir;
        if (OperatingSystem.IsLinux())
        {
            baseDir = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? "";
            if (string.IsNullOrEmpty(baseDir))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                baseDir = string.IsNullOrEmpty(home) ? Path.GetTempPath() : Path.Combine(home, ".config");
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            // CommonApplicationData is /usr/share on macOS too (root-owned);
            // OpenRGB-headless can't write its config there, so use the per-user
            // Application Support dir.
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(baseDir))
                baseDir = Path.GetTempPath();
        }
        else
        {
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrEmpty(baseDir))
            {
                baseDir = Path.GetTempPath();
            }
        }

        return Path.Combine(baseDir, "Nexus", "openrgb-config");
    }

    /// <summary>The detectors held off with Nexus Control on everywhere.</summary>
    internal static string[] BuildDisabledDetectors(bool macOS, bool linux = false)
    {
        var list = NativeDetectorClaims.ResolveDisabled(_ => true, macOS);
        if (linux)
        {
            list.AddRange(OpenRgbAmdGpuI2cDetectors.Names);
        }
        return list.ToArray();
    }

    /// <summary>Detectors held off by the Nexus Control choice (<see cref="NativeDetectorClaims.ResolveDisabled"/>). Reads the choice and the build lock, so a running vendor app's pause does not move the set; without a gate nothing is on.</summary>
    internal System.Collections.Generic.List<string> ResolveNativeDisabledDetectors()
    {
        var list = NativeDetectorClaims.ResolveDisabled(handler => _gate?.IsChosenOn(handler) == true, OperatingSystem.IsMacOS());
        if (HoldAmdGpuDetectorsOff(OperatingSystem.IsLinux(), _store))
        {
            // Probing a Radeon's I2C buses can hang the amdgpu SMU, so the AMD GPU I2C detectors stay off on Linux unless the user opted in. NVIDIA cards are not affected.
            list.AddRange(OpenRgbAmdGpuI2cDetectors.Names);
        }
        return list;
    }

    /// <summary>True when the AMD GPU I2C detectors stay force-disabled: on Linux only, and only while the AMD graphics card lighting setting is off. A persisted value is ignored off Linux.</summary>
    internal static bool HoldAmdGpuDetectorsOff(bool linux, Nexus.Service.Persistence.IConfigStore? store)
        => linux && !(store?.Load().AmdGpuLighting ?? false);

    private string _appliedNativeSignature = "";

    private static string SignatureOf(System.Collections.Generic.IEnumerable<string> names)
    {
        var sorted = new System.Collections.Generic.List<string>(names);
        sorted.Sort(StringComparer.Ordinal);
        return string.Join('|', sorted);
    }

    /// <summary>True when a native toggle moved the detector set away from what the daemon was last given.</summary>
    internal bool NativeDetectorSetChanged()
        => SignatureOf(ResolveNativeDisabledDetectors()) != Volatile.Read(ref _appliedNativeSignature);

    /// <summary>
    /// Every detector in the bundled fork that reaches a DIMM over the chipset
    /// SMBus, disabled together while Nexus Control for the SMBus device is off.
    /// DetectionManager::IsAnyDimmDetectorEnabled runs the 0x50-0x57 SPD scan
    /// while ANY REGISTER_I2C_DRAM_DETECTOR name is still enabled, so a missing
    /// name leaves the whole scan running; the plain REGISTER_I2C_DETECTOR ones
    /// walk DIMM addresses outside that gate. Names are the registration
    /// strings verbatim: "Corsair Vengeance RGB DRAM" is DDR4, "Corsair DRAM"
    /// DDR5, and each Patriot file defines its own PATRIOT_CONTROLLER_NAME.
    /// Motherboard I2C detectors share the bus and stay enabled. GPU I2C
    /// detectors stay enabled too, except on Linux where
    /// <see cref="OpenRgbAmdGpuI2cDetectors"/> holds the AMD ones off in
    /// <see cref="ResolveNativeDisabledDetectors"/>.
    /// </summary>
    internal static readonly string[] SmbusDramDetectors =
    {
        // REGISTER_I2C_DRAM_DETECTOR - the IsAnyDimmDetectorEnabled gate.
        "Corsair Vengeance RGB DRAM", "HyperX DRAM", "Kingston Fury DDR4 DRAM",
        "Kingston Fury DDR5 DRAM", "Patriot Viper", "Patriot Viper Steel",
        "T-Force Xtreem DDR4 DRAM",
        // REGISTER_I2C_DETECTOR - probe DIMM addresses on their own.
        "Corsair DRAM", "Crucial Ballistix", "ENE SMBus DRAM", "Gigabyte RGB Fusion 2 DRAM",
    };

    /// <summary>The DRAM detectors to keep off for this launch: all of them while the SMBus device is toggled off, none otherwise.</summary>
    internal System.Collections.Generic.IReadOnlyCollection<string> ResolveBusDisabledDetectors()
        => _gate is not null && !_gate.IsEnabled(Nexus.Service.Devices.Handlers.SmbusDramHandler.HandlerId)
            ? SmbusDramDetectors
            : Array.Empty<string>();

    /// <summary>Test stand-in for <see cref="ResolveConfigDir"/>.</summary>
    internal string? ConfigDirOverride { get; init; }

    private static string? _stuckRunDir;

    /// <summary>The throwaway config directory the current daemon runs on, or null when it runs on the real one.</summary>
    internal static string? StuckRunDir => Volatile.Read(ref _stuckRunDir);

    /// <summary>The config directory the current daemon runs on: <see cref="ResolveConfigDir"/>, or its throwaway copy while the RAM bus is stuck.</summary>
    internal static string ActiveConfigDir => Volatile.Read(ref _stuckRunDir) ?? ResolveConfigDir();

    // Rises when a launch starts and ends preparing its config, so detector settings worked out for one launch are never used for another.
    private readonly object _launchLock = new();
    private long _launch;

    /// <summary>False once the daemon was relaunched, or is being, since <see cref="RefreshDetectorOverrides(out long)"/> returned this launch.</summary>
    internal bool IsCurrentLaunch(long launch) => Interlocked.Read(ref _launch) == launch;

    // What the daemon was last given about the RAM bus. Written under _launchLock.
    private long _appliedRamRecoveries;
    private bool _ramDetectorsHeldOff;

    /// <summary>True when the RAM bus recovered after the daemon was last given its detectors, so it has not scanned the working bus.</summary>
    internal bool RamScanOwed => _ramBus.Recoveries != Interlocked.Read(ref _appliedRamRecoveries);

    // Only a daemon on the throwaway copy may be told to hold the RAM detectors off: it saves what it is told.
    private bool ShouldHoldRamDetectorsOff => _ramBus.Stuck && Volatile.Read(ref _stuckRunDir) is not null;

    /// <summary>True when the daemon's RAM detectors no longer match the bus; every re-detect then has to send them again.</summary>
    internal bool RamDetectorsStale => RamScanOwed || Volatile.Read(ref _ramDetectorsHeldOff) != ShouldHoldRamDetectorsOff;

    /// <summary>
    /// Writes the config for the next launch and returns the directory to launch on. While the RAM bus is stuck that is
    /// a copy with the RAM detectors off; the real config never holds them off for it. Only while no daemon runs.
    /// </summary>
    internal string PrepareConfig(string configDir)
    {
        Interlocked.Increment(ref _launch);
        Volatile.Write(ref _stuckRunDir, null);
        var retired = OpenRgbStuckRunConfig.Retire(configDir);

        // Read before Stuck, so a recovery between the two leaves a scan owed instead of lost.
        var recoveries = _ramBus.Recoveries;
        var stuck = _ramBus.Stuck;

        var native = ResolveNativeDisabledDetectors();
        EnsureDetectorOverrides(configDir, ResolvePlaceholderDetectors(), ResolveBusDisabledDetectors(), native, releasedDevices: ResolveReleasedDevices());
        Volatile.Write(ref _appliedNativeSignature, SignatureOf(native));

        // Registrations for hardware no detector can match on its own (QMK
        // boards, E1.31 devices). Re-asserted per launch for the same
        // reason as the overrides above.
        if (_store is not null)
        {
            try { OpenRgbManualDeviceConfig.Write(configDir, _store.Load().Devices.OpenRgbManualDevices); }
            catch (Exception ex) { ServiceLog.Warn($"[openrgb-proc] manual-device write skipped: {ex.GetType().Name}: {ex.Message}"); }
        }

        // A copy that could not be brought back is kept for the next launch, so this one has nowhere to make its own.
        var runDir = stuck && retired ? OpenRgbStuckRunConfig.Create(configDir, SmbusDramDetectors) : null;
        if (runDir is not null)
        {
            ServiceLog.Info("[openrgb-proc] RAM bus only times out: starting OpenRGB with the RAM detectors off until it answers");
        }
        lock (_launchLock)
        {
            Interlocked.Increment(ref _launch);
            Volatile.Write(ref _stuckRunDir, runDir);
            Volatile.Write(ref _ramDetectorsHeldOff, runDir is not null);
            Interlocked.Exchange(ref _appliedRamRecoveries, recoveries);
        }
        OpenRgbDetectorMap.Invalidate();
        return runDir ?? configDir;
    }

    /// <summary>
    /// Detector names the user excluded by turning Nexus Control off for every
    /// card of the device, plus every held-off device
    /// (<see cref="OpenRgbGamepadDefaults"/>): disabled in the denylist, and recorded in
    /// <c>placeholder_only</c> so a lifted exclusion knows what to re-enable.
    /// Null when settings could not be read - the caller then leaves the
    /// on-disk placeholder state untouched rather than re-enabling detectors
    /// whose exclusions still exist.
    /// </summary>
    private System.Collections.Generic.IReadOnlyCollection<string>? ResolvePlaceholderDetectors()
    {
        if (_store is null)
        {
            return OpenRgbGamepadDefaults.HeldOffDetectors(new Nexus.Service.Persistence.NexusSettings());
        }
        try
        {
            var settings = _store.Load();
            var names = OpenRgbGamepadDefaults.HeldOffDetectors(settings);
            foreach (var kv in settings.Devices.OpenRgbDetectorExclusions)
            {
                if (!kv.Value.PerDevice && !string.IsNullOrEmpty(kv.Value.DetectorName))
                {
                    names.Add(kv.Value.DetectorName);
                }
            }
            return names;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The devices released from control one by one (<see cref="Nexus.Service.Persistence.OpenRgbDetectorExclusion.PerDevice"/>); null when settings could not be read, which leaves the on-disk list as it is.</summary>
    private System.Collections.Generic.IReadOnlyCollection<(string Location, string Name, string Serial)>? ResolveReleasedDevices()
    {
        if (_store is null)
        {
            return Array.Empty<(string, string, string)>();
        }
        try
        {
            return OpenRgbDetectorExclusions.ReleasedDevices(_store.Load());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Re-asserts the detector overrides on disk and returns the resulting
    /// "Detectors" object, for pushing into a running daemon before a rescan.
    /// Null when the config cannot be read back or the daemon was relaunched meanwhile.
    /// </summary>
    /// <param name="launch">The launch the object is for; send it only while <see cref="IsCurrentLaunch"/> holds.</param>
    internal string? RefreshDetectorOverrides(out long launch)
    {
        launch = Interlocked.Read(ref _launch);
        var configDir = ConfigDirOverride ?? ResolveConfigDir();
        var recoveries = _ramBus.Recoveries;
        var holdRamOff = ShouldHoldRamDetectorsOff;
        var native = ResolveNativeDisabledDetectors();
        EnsureDetectorOverrides(configDir, ResolvePlaceholderDetectors(), ResolveBusDisabledDetectors(), native, releasedDevices: ResolveReleasedDevices());
        Volatile.Write(ref _appliedNativeSignature, SignatureOf(native));
        try
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(configDir, "OpenRGB.json")));
            if (root?["Detectors"] is not System.Text.Json.Nodes.JsonObject detectors)
            {
                return null;
            }
            if (holdRamOff)
            {
                OpenRgbStuckRunConfig.Disable(detectors, SmbusDramDetectors);
            }
            lock (_launchLock)
            {
                if (!IsCurrentLaunch(launch))
                {
                    return null;
                }
                Volatile.Write(ref _ramDetectorsHeldOff, holdRamOff);
                Interlocked.Exchange(ref _appliedRamRecoveries, recoveries);
            }
            return detectors.ToJsonString();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[openrgb-proc] reading back detector overrides failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Merge our detector denylist into the OpenRGB config's
    /// <c>Detectors.detectors</c> map, preserving anything OpenRGB itself wrote.
    /// Each detection pass reads it and skips disabled detectors. User exclusions
    /// are also recorded in the <c>Detectors.placeholder_only</c> array, which
    /// only the service reads: names dropped from it since the last write get
    /// their detector re-enabled. Best-effort: a failure here just
    /// means OpenRGB might surface a zombie entry, which native providers drop
    /// by the detector that produced it.
    /// </summary>
    /// <param name="nativeDisabledDetectors">Detectors held off for an enabled native driver; null holds every native-claimed detector. A claimed detector outside it and outside the other lists is returned to OpenRGB's default by dropping its entry.</param>
    /// <param name="busDisabledDetectors">Detectors held off because their shared bus is toggled off (<see cref="SmbusDramDetectors"/>). Tracked in the service-owned <c>Detectors.bus_disabled</c> array with the same drop-to-re-enable rule as user exclusions.</param>
    /// <param name="linux">Overrides the OS check, for tests.</param>
    /// <param name="releasedDevices">Written as <c>Detectors.released_devices</c>: the daemon deletes a controller matching one on location, name and serial as it registers, so it hands its device back; null leaves the array as it is.</param>
    internal static void EnsureDetectorOverrides(string configDir, System.Collections.Generic.IReadOnlyCollection<string>? placeholderOnlyDetectors,
        System.Collections.Generic.IReadOnlyCollection<string>? busDisabledDetectors = null,
        System.Collections.Generic.IReadOnlyCollection<string>? nativeDisabledDetectors = null,
        bool? linux = null,
        System.Collections.Generic.IReadOnlyCollection<(string Location, string Name, string Serial)>? releasedDevices = null)
    {
        var onLinux = linux ?? OperatingSystem.IsLinux();
        try
        {
            var path = Path.Combine(configDir, "OpenRGB.json");
            System.Text.Json.Nodes.JsonObject root;
            if (File.Exists(path))
            {
                root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject
                       ?? new System.Text.Json.Nodes.JsonObject();
            }
            else
            {
                root = new System.Text.Json.Nodes.JsonObject();
            }

            if (root["Detectors"] is not System.Text.Json.Nodes.JsonObject detectors)
            {
                detectors = new System.Text.Json.Nodes.JsonObject();
                root["Detectors"] = detectors;
            }
            if (detectors["detectors"] is not System.Text.Json.Nodes.JsonObject map)
            {
                map = new System.Text.Json.Nodes.JsonObject();
                detectors["detectors"] = map;
            }

            var changed = false;
            var nativeDisabled = nativeDisabledDetectors ?? BuildDisabledDetectors(OperatingSystem.IsMacOS(), onLinux);
            var nativeSet = new System.Collections.Generic.HashSet<string>(nativeDisabled, StringComparer.Ordinal);
            foreach (var name in nativeDisabled)
            {
                var alreadyDisabled = map[name] is System.Text.Json.Nodes.JsonValue v
                    && v.TryGetValue<bool>(out var b) && b == false;
                if (!alreadyDisabled)
                {
                    map[name] = false;
                    changed = true;
                }
            }

            // placeholder_only is wholly service-owned: any name present last
            // launch but gone now was un-ignored, so its detector re-enables.
            // Skipped entirely (state left as-is) when the exclusion list could
            // not be read, so a settings hiccup never re-enables detectors
            // whose exclusions still exist.
            if (placeholderOnlyDetectors is not null)
            {
                var previous = new System.Collections.Generic.List<string>();
                if (detectors["placeholder_only"] is System.Text.Json.Nodes.JsonArray prevArr)
                {
                    foreach (var node in prevArr)
                    {
                        if (node is System.Text.Json.Nodes.JsonValue pv && pv.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
                        {
                            previous.Add(s);
                        }
                    }
                }
                var desired = new System.Collections.Generic.HashSet<string>(placeholderOnlyDetectors, StringComparer.Ordinal);
                foreach (var name in previous)
                {
                    if (!desired.Contains(name) && !nativeSet.Contains(name))
                    {
                        map[name] = true;
                        changed = true;
                    }
                }
                foreach (var name in placeholderOnlyDetectors)
                {
                    var alreadyDisabled = map[name] is System.Text.Json.Nodes.JsonValue v
                        && v.TryGetValue<bool>(out var b) && b == false;
                    if (!alreadyDisabled)
                    {
                        map[name] = false;
                        changed = true;
                    }
                }
                if (!desired.SetEquals(previous))
                {
                    var arr = new System.Text.Json.Nodes.JsonArray();
                    foreach (var name in placeholderOnlyDetectors)
                    {
                        arr.Add((System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(name));
                    }
                    detectors["placeholder_only"] = arr;
                    changed = true;
                }
            }

            if (busDisabledDetectors is not null)
            {
                var previous = new System.Collections.Generic.List<string>();
                if (detectors["bus_disabled"] is System.Text.Json.Nodes.JsonArray prevArr)
                {
                    foreach (var node in prevArr)
                    {
                        if (node is System.Text.Json.Nodes.JsonValue pv && pv.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
                        {
                            previous.Add(s);
                        }
                    }
                }
                var desired = new System.Collections.Generic.HashSet<string>(busDisabledDetectors, StringComparer.Ordinal);
                var placeholders = placeholderOnlyDetectors is null
                    ? new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
                    : new System.Collections.Generic.HashSet<string>(placeholderOnlyDetectors, StringComparer.Ordinal);
                foreach (var name in previous)
                {
                    // A dropped name re-enables unless another list still holds it.
                    if (!desired.Contains(name) && !placeholders.Contains(name) && !nativeSet.Contains(name))
                    {
                        map[name] = true;
                        changed = true;
                    }
                }
                foreach (var name in busDisabledDetectors)
                {
                    var alreadyDisabled = map[name] is System.Text.Json.Nodes.JsonValue v
                        && v.TryGetValue<bool>(out var b) && b == false;
                    if (!alreadyDisabled)
                    {
                        map[name] = false;
                        changed = true;
                    }
                }
                if (!desired.SetEquals(previous))
                {
                    var arr = new System.Text.Json.Nodes.JsonArray();
                    foreach (var name in busDisabledDetectors)
                    {
                        arr.Add((System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(name));
                    }
                    detectors["bus_disabled"] = arr;
                    changed = true;
                }
            }

            // Skipped when the exclusion list is unknown, so a settings hiccup cannot release a held-off name.
            if (placeholderOnlyDetectors is not null)
            {
                var held = new System.Collections.Generic.HashSet<string>(placeholderOnlyDetectors, StringComparer.Ordinal);
                if (busDisabledDetectors is not null)
                {
                    held.UnionWith(busDisabledDetectors);
                }
                // On Linux the pass also releases stale GPU I2C names.
                var releasable = onLinux
                    ? NativeDetectorClaims.Universe().Concat(OpenRgbLegacyGpuI2cDetectors.Names)
                    : NativeDetectorClaims.Universe();
                foreach (var name in releasable)
                {
                    if (!nativeSet.Contains(name) && !held.Contains(name) && map[name] is System.Text.Json.Nodes.JsonValue v
                        && v.TryGetValue<bool>(out var b) && b == false)
                    {
                        map.Remove(name);
                        changed = true;
                    }
                }
            }

            if (releasedDevices is not null)
            {
                var arr = new System.Text.Json.Nodes.JsonArray();
                foreach (var (location, name, serial) in releasedDevices)
                {
                    arr.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                    {
                        ["location"] = location,
                        ["name"] = name,
                        ["serial"] = serial,
                    });
                }
                if (detectors["released_devices"]?.ToJsonString() != arr.ToJsonString())
                {
                    detectors["released_devices"] = arr;
                    changed = true;
                }
            }

            if (changed)
            {
                File.WriteAllText(path, root.ToJsonString());
                ServiceLog.Info($"[openrgb-proc] detector overrides written ({nativeDisabled.Count} native-driven, {(placeholderOnlyDetectors is null ? "unchanged" : placeholderOnlyDetectors.Count.ToString())} placeholder-only, {(busDisabledDetectors is null ? "unchanged" : busDisabledDetectors.Count.ToString())} bus-disabled, {(releasedDevices is null ? "unchanged" : releasedDevices.Count.ToString())} released) in {path}");
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Error($"[openrgb-proc] detector-override write failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Log which bundled daemon build is running, once per service lifetime. The
    /// daemon writes its commit id only to its own logfile, so a service log
    /// otherwise cannot say which fork build produced a device list. --version
    /// prints and exits, so this costs one short-lived process at first start.
    /// </summary>
    private static void LogDaemonBuildOnce(string exePath)
    {
        if (Interlocked.Exchange(ref _daemonBuildLogged, 1) != 0)
        {
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--version");

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return;
            }

            // Read before waiting: a full pipe buffer would deadlock the exit.
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(VersionProbeTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                ServiceLog.Info("[openrgb-proc] daemon version probe timed out");
                return;
            }

            ServiceLog.Info(
                $"[openrgb-proc] bundled daemon {ParseVersionField(stdout, "Version:")}"
                + $" commit {ParseVersionField(stdout, "Git Commit ID")}"
                + $" branch {ParseVersionField(stdout, "Git Branch")}");
        }
        catch (Exception ex)
        {
            ServiceLog.Info($"[openrgb-proc] daemon version probe failed: {ex.Message}");
        }
    }

    /// <summary>Pull one tab-padded field out of the daemon's --version banner.</summary>
    internal static string ParseVersionField(string output, string label)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(label, StringComparison.Ordinal))
            {
                continue;
            }

            var value = line[label.Length..].Trim();
            if (value.Length > 0)
            {
                return value;
            }
        }

        return "unknown";
    }

    // Restore the executable bit on the bundled binary (Content copy / archive
    // round-trips drop it on Unix). No-op on Windows / if the file is missing.
    private static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
            return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute
                | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
        catch { /* best effort - launch will surface the real error */ }
    }

    /// <summary>Waits for a <see cref="Start"/> in progress to end, then tells whether a daemon is running: a launch can fail, and nothing else retries it.</summary>
    internal bool IsRunningAfterPendingStart()
    {
        lock (_startGate)
        {
            return IsRunning;
        }
    }

    /// <summary>
    /// Start the subprocess if it isn't already running. Idempotent. Safe to
    /// call from any thread.
    /// </summary>
    public void Start()
    {
        if (!IsAvailable)
        {
            return;
        }

        if (_loaderFailures.GivenUp)
        {
            if (Interlocked.Exchange(ref _refusalLogged, 1) == 0)
            {
                ServiceLog.Warn("[openrgb-proc] not starting OpenRGB: it failed to load repeatedly and respawns are suspended");
            }
            return;
        }

        // Captured before the _startGate wait so a Stop issued while this caller queues behind another start aborts it.
        long startGen;
        lock (_lock)
        {
            startGen = _stopGeneration;
        }

        lock (_startGate)
        {
            lock (_lock)
            {
                if (_disposed || _shutdownLatched || _stopGeneration != startGen || _proc is { HasExited: false })
                {
                    return;
                }
            }

            // Reclaim outside _lock so a busy SMBus does not stall Stop/Dispose callers waiting on _lock.
            // _startGate serializes overlapping Start() calls so a second caller cannot sweep a daemon the first just spawned.
            if (!KillGate.WaitIfActive())
            {
                return;
            }
            if (_testStartStrategy is not null)
            {
                _testStartStrategy.CleanupOrphans();
                _testStartStrategy.ReclaimBeforeSpawn();
            }
            else
            {
                CleanupOrphans(_exePath, ResolveConfigDir());
                _ = LogForeignPortHolder();
                // A child that exited on its own can leave the mutex abandoned too, and no kill path ran for it.
                SmbusMutexReclaimer.Reclaim("before OpenRGB spawn", wait: KillGate.ReclaimWait);
            }

            lock (_lock)
            {
                if (_disposed || _shutdownLatched || _stopGeneration != startGen || _proc is { HasExited: false })
                {
                    return;
                }

                CleanupProcessLocked();
            }

            // Outside _lock like the reclaim: copying a config directory must not stall a Stop.
            // Use a service-owned config directory so we don't collide with any
            // user-installed OpenRGB. Lives under %ProgramData%\Nexus on Windows.
            var configDir = ConfigDirOverride ?? ResolveConfigDir();
            if (_testStartStrategy is null || ConfigDirOverride is not null)
            {
                try
                { Directory.CreateDirectory(configDir); }
                catch { /* will fail loudly when OpenRGB itself tries */ }

                // Keep OpenRGB from claiming devices nexus-service drives directly
                // or the user excluded. Re-asserted on every (re)launch so a
                // supervisor restart can't run an instance that re-grabs them.
                configDir = PrepareConfig(configDir);
            }

            lock (_lock)
            {
                if (_disposed || _shutdownLatched || _stopGeneration != startGen || _proc is { HasExited: false })
                {
                    return;
                }
                Spawning?.Invoke();

                if (_testStartStrategy is not null)
                {
                    var testProc = _testStartStrategy.Spawn();
                    if (testProc is not null)
                    {
                        _proc = testProc;
                        _startedUtc = DateTime.UtcNow;
                        Volatile.Write(ref _startedTicks, _startedUtc.Ticks);
                    }
                    return;
                }

                // The MSBuild Content copy (and tar/zip round-trips) drop the
                // executable bit on Linux/macOS - restore it or Process.Start fails
                // with EACCES and RGB silently never comes up.
                EnsureExecutable(_exePath);
                LogDaemonBuildOnce(_exePath);

                var authToken = GenerateAuthToken();
                Volatile.Write(ref _authToken, authToken);

                var psi = new ProcessStartInfo
                {
                    FileName = _exePath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(_exePath)!,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.Environment[AuthTokenEnvVar] = authToken;
                psi.ArgumentList.Add("--server");
                psi.ArgumentList.Add("--server-host");
                psi.ArgumentList.Add(DefaultHost);
                psi.ArgumentList.Add("--server-port");
                psi.ArgumentList.Add(DefaultPort.ToString());
                psi.ArgumentList.Add("--noautoconnect");
                psi.ArgumentList.Add("--config");
                psi.ArgumentList.Add(configDir);
                psi.ArgumentList.Add("--loglevel");
                psi.ArgumentList.Add("warning");

                var verbosity = ResolveVerbosityFlag(Environment.GetEnvironmentVariable(VerbosityEnvVar));
                if (verbosity is not null)
                {
                    ServiceLog.Info($"[openrgb-proc] {VerbosityEnvVar} set: relaying daemon output at '{verbosity}'");
                    psi.ArgumentList.Add(verbosity);
                }

                try
                {
                    var proc = Process.Start(psi);
                    if (proc is null)
                    {
                        return;
                    }

                    _proc = proc;
                    _startedUtc = DateTime.UtcNow;
                    Volatile.Write(ref _startedTicks, _startedUtc.Ticks);
                    ServiceLog.Info($"[openrgb-proc] spawned pid={proc.Id}");

#if WINDOWS
                    // Tie the headless server's lifetime to ours: an abrupt Nexus.exe
                    // exit reaps it via the kill-job instead of orphaning it (it would
                    // otherwise keep openrgb\*.dll locked against an OTA file swap).
                    Nexus.Service.Lifecycle.ChildProcessJob.Assign(proc);
#endif

                    // Drain stdout/stderr so the OS pipe buffers don't fill up. The readers are taken here, under
                    // the lock: a pool thread that dereferenced them later could find Stop() already disposed the
                    // Process and fault with nobody awaiting the task.
                    var stdoutReader = proc.StandardOutput;
                    var stderrReader = proc.StandardError;
                    _ = Task.Run(() => DrainStreamAsync(stdoutReader, "stdout"));
                    _ = Task.Run(() => DrainStreamAsync(stderrReader, "stderr"));

                    // Replace the previous CTS so Stop() can cancel only the current
                    // supervisor - and dispose the old one to avoid leaks.
                    var oldCts = _supervisorCts;
                    _supervisorCts = new CancellationTokenSource();
                    try
                    { oldCts?.Dispose(); }
                    catch { }

                    var token = _supervisorCts.Token;
                    _ = Task.Run(() => SupervisorAsync(proc, token));
                }
                catch (Exception ex)
                {
                    ServiceLog.Error($"[openrgb-proc] failed to launch {_exePath}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>How <see cref="StopGracefulAsync"/> ended the subprocess.</summary>
    public enum GracefulStopOutcome
    {
        /// <summary>No subprocess was running.</summary>
        NotRunning,

        /// <summary>The daemon exited by itself inside the deadline.</summary>
        Exited,

        /// <summary>No request was made (the caller asked for a plain stop); it was killed at once.</summary>
        KilledWithoutRequest,

        /// <summary>The daemon answered that it has no such request (an older build); it was killed at once.</summary>
        KilledUnsupported,

        /// <summary>The request never reached the daemon (no connection, a failure, or the deadline first); it was killed.</summary>
        KilledNotSent,

        /// <summary>The request was accepted but the daemon did not exit inside the deadline; it was killed.</summary>
        KilledAtDeadline,

        /// <summary>The daemon exited by itself but reported a controller left unreleased (exit code 4 cut, 5 skipped), either on a full release or a drain-exit hand-back.</summary>
        ExitedReleaseIncomplete,
    }

    /// <summary>Daemon exit codes of a release that did not hand every device back: 4 cut mid-call, 5 left without cutting a call.</summary>
    internal static bool IsReleaseIncompleteExitCode(int exitCode) => exitCode is 4 or 5;

    /// <summary>Refuses every later Start: the shutdown SPD page reset relies on no daemon touching the SMBus after the shutdown stop.</summary>
    public void LatchShutdown()
    {
        lock (_lock)
        {
            _shutdownLatched = true;
        }
    }

    /// <summary>
    /// Stops the subprocess after giving it <paramref name="deadline"/> to finish its pending device writes.
    /// <paramref name="requestExit"/> asks the daemon to do that and returns whether its exit is coming
    /// (<see cref="GracefulExitRequest.Drained"/> or <see cref="GracefulExitRequest.Exiting"/>); it runs
    /// under the deadline token; <paramref name="release"/> only labels the log, the request itself carries it. Respawning is latched off first, so the exit is not mistaken for a crash.
    /// The kill of <see cref="Stop"/> always runs afterwards: whatever the daemon did, the process is
    /// gone and its files are free when this returns. Never throws.
    /// </summary>
    public async Task<GracefulStopOutcome> StopGracefulAsync(Func<CancellationToken, Task<GracefulExitRequest>>? requestExit, TimeSpan deadline, bool release = false)
    {
        Process? proc;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            _stopGeneration++;
            proc = _proc;
            cts = _supervisorCts;
            _supervisorCts = null;
        }
        try
        { cts?.Cancel(); }
        catch { }
        try
        { cts?.Dispose(); }
        catch { }

        var outcome = GracefulStopOutcome.NotRunning;
        var exitCode = 0;
        var sw = Stopwatch.StartNew();
        try
        {
            if (proc is not null && !HasExited(proc))
            {
                outcome = GracefulStopOutcome.KilledWithoutRequest;
                if (requestExit is not null)
                {
                    using var deadlineCts = new CancellationTokenSource(deadline);
                    var request = GracefulExitRequest.NotSent;
                    try
                    { request = await requestExit(deadlineCts.Token).ConfigureAwait(false); }
                    catch { }
                    outcome = request switch
                    {
                        GracefulExitRequest.Unsupported => GracefulStopOutcome.KilledUnsupported,
                        GracefulExitRequest.NotSent => GracefulStopOutcome.KilledNotSent,
                        _ => GracefulStopOutcome.KilledAtDeadline,
                    };
                    if (outcome == GracefulStopOutcome.KilledAtDeadline)
                    {
                        try
                        {
                            await proc.WaitForExitAsync(deadlineCts.Token).ConfigureAwait(false);
                            exitCode = proc.ExitCode;
                            outcome = IsReleaseIncompleteExitCode(exitCode)
                                ? GracefulStopOutcome.ExitedReleaseIncomplete
                                : GracefulStopOutcome.Exited;
                        }
                        catch { /* deadline hit, or the process object was disposed under us */ }
                    }
                }
            }
        }
        catch { }

        if (outcome != GracefulStopOutcome.NotRunning)
        {
            ServiceLog.Info($"[openrgb-proc] graceful stop{(release ? " (release)" : "")} {outcome}{(outcome is GracefulStopOutcome.Exited or GracefulStopOutcome.ExitedReleaseIncomplete ? $" code={exitCode}" : "")} after {sw.ElapsedMilliseconds}ms");
        }
        StopCaptured(proc);
        // A daemon that gave up its drain exits mid-transaction and can leave the SMBus mutex abandoned; the kill
        // path reclaims it, a graceful exit with a non-zero code has to as well.
        if (outcome is GracefulStopOutcome.Exited or GracefulStopOutcome.ExitedReleaseIncomplete && exitCode != 0)
        {
            SmbusMutexReclaimer.Reclaim($"after OpenRGB exit code {exitCode}");
        }
        return outcome;
    }

    /// <summary>Test seam: manage an already-running process without the launch path, which sweeps every OpenRGB daemon on the machine.</summary>
    internal void AdoptForTest(Process proc)
    {
        lock (_lock)
        {
            _proc = proc;
            _supervisorCts = new CancellationTokenSource();
        }
    }

    /// <summary>Test seam: whether a crash of the child would still respawn it.</summary>
    internal bool RespawnArmed
    {
        get { lock (_lock) { return _supervisorCts is not null; } }
    }

    /// <summary>Stops the process this stop began with: a daemon started since is not ours to kill, and keeps its supervisor.</summary>
    private void StopCaptured(Process? proc)
    {
        bool current;
        lock (_lock)
        {
            current = ReferenceEquals(_proc, proc);
        }
        if (current || proc is null)
        {
            Stop();
            return;
        }
        try
        { if (!proc.HasExited) { KillAndWait(proc); } }
        catch { }
        lock (_lock) { ReleaseStoppedLocked(proc); }
    }

    /// <summary>Test seam: a kill the OS refuses.</summary>
    internal Action<Process> KillDaemon { get; init; } = static p => p.Kill(entireProcessTree: true);

    // A kill that throws can still have ended the daemon, for example when only a child could not be killed.
    private bool KillAndWait(Process proc)
    {
        try
        { KillDaemon(proc); }
        catch (Exception ex)
        { ServiceLog.Warn($"[openrgb-proc] kill failed: {ex.GetType().Name}: {ex.Message}"); }
        return proc.WaitForExit((int)PostKillWait.TotalMilliseconds);
    }

    /// <summary>False while a daemon that a stop could not end may still be running.</summary>
    internal bool ExitConfirmed
    {
        get
        {
            lock (_lock)
            {
                return _unconfirmedExits.TrueForAll(IsConfirmedExited);
            }
        }
    }

    private void ReleaseStoppedLocked(Process proc)
    {
        if (!IsConfirmedExited(proc))
        {
            _unconfirmedExits.Add(proc);
            return;
        }
        try
        { proc.Dispose(); }
        catch { }
    }

    private static bool IsConfirmedExited(Process proc)
    {
        try
        { return proc.HasExited; }
        catch (InvalidOperationException) { return true; } // disposed: another stop already confirmed it
        catch { return false; }
    }

    private static bool HasExited(Process proc)
    {
        try
        { return proc.HasExited; }
        catch { return true; }
    }

    /// <summary>
    /// Stop the subprocess. Idempotent. Sends a kill; use <see cref="StopGracefulAsync"/> where the
    /// daemon's last device writes matter.
    /// </summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            _stopGeneration++;
            cts = _supervisorCts;
            _supervisorCts = null;
            CleanupProcessLocked();
            _backoff = InitialBackoff;
        }
        try
        { cts?.Cancel(); }
        catch { }
        try
        { cts?.Dispose(); }
        catch { }
    }

    /// <summary>Re-arms respawning after a loader-failure give-up; called when lighting is re-activated.</summary>
    public void ResetLoaderFailures()
    {
        _loaderFailures.Reset();
        Volatile.Write(ref _refusalLogged, 0);
    }

    internal bool LoaderGaveUp => _loaderFailures.GivenUp;

    private void CleanupProcessLocked()
    {
        try
        {
            if (_proc is { HasExited: false })
            {
                var pid = _proc.Id;
                if (KillAndWait(_proc))
                {
                    ServiceLog.Info($"[openrgb-proc] killed pid={pid}");
                    SmbusMutexReclaimer.Reclaim("after OpenRGB kill");
                }
                else
                {
                    // Start() sweeps it again via CleanupOrphans.
                    ServiceLog.Warn($"[openrgb-proc] pid={pid} still alive {PostKillWait.TotalMilliseconds:F0}ms after kill");
                }
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[openrgb-proc] kill failed: {ex.GetType().Name}: {ex.Message}");
        }
        if (_proc is not null)
        {
            ReleaseStoppedLocked(_proc);
        }
        _proc = null;
    }

    /// <summary>Feeds one exit to the loader-failure tracker; true when respawning must stop.</summary>
    internal bool ShouldStopRespawning(int exitCode, TimeSpan uptime)
    {
        if (uptime > StableUptime)
        {
            _loaderFailures.Reset();
            return false;
        }

        var giveUp = _loaderFailures.RecordExit(exitCode);
        if (OpenRgbLoaderFailureTracker.IsLoaderFailure(exitCode, out var statusName) && _loaderFailures.IsFirstInRun)
        {
            ServiceLog.Error($"[openrgb-proc] OpenRGB cannot load (exit 0x{unchecked((uint)exitCode):X8} {statusName}); a missing or wrong-architecture DLL makes every launch fail the same way");
        }
        if (giveUp)
        {
            ServiceLog.Error("[openrgb-proc] giving up on OpenRGB respawns until lighting is re-activated or the service restarts");
        }
        return giveUp;
    }

    private async Task SupervisorAsync(Process proc, CancellationToken ct)
    {
        int exitCode;
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            exitCode = proc.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // Stop() or Start() disposed this Process between its exit and these
            // reads (Stop cancels only after cleanup); that path owns the restart.
            ServiceLog.Info($"[openrgb-proc] supervisor ended: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        var uptime = DateTime.UtcNow - _startedUtc;
        ServiceLog.Warn($"[openrgb-proc] subprocess exited code={exitCode} after {uptime.TotalSeconds:F0}s");

        if (ShouldStopRespawning(exitCode, uptime))
        {
            return;
        }

        // Reset backoff if it lived long enough to be considered "stable"
        TimeSpan backoff;
        lock (_lock)
        {
            if (uptime > StableUptime)
            {
                _backoff = InitialBackoff;
            }

            backoff = _backoff;
            // Bump for next time
            _backoff = TimeSpan.FromMilliseconds(Math.Min(_backoff.TotalMilliseconds * 2, MaxBackoff.TotalMilliseconds));
        }

        try
        { await Task.Delay(backoff, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        // Re-check disposed AND cancellation under the lock so we don't race with Stop().
        // Start() itself re-checks, but bailing here saves a process spawn we'd just kill.
        bool shouldRestart;
        lock (_lock)
        {
            shouldRestart = !_disposed && !ct.IsCancellationRequested;
        }
        if (shouldRestart)
        {
            Start();
        }
    }

    private static async Task DrainStreamAsync(StreamReader reader, string label)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (IsKnownNoise(line))
                {
                    continue;
                }

                // Terminal, not noise: the daemon dies before opening its port and
                // the supervisor respawns into the same wall forever. Distros differ
                // on which of hidapi/libusb ships by default, so name the package.
                if (line.Contains("error while loading shared libraries", StringComparison.Ordinal))
                {
                    ServiceLog.Error($"[openrgb-proc] RGB engine cannot start: {line.Trim()}. " +
                        "Install the missing library (Debian/Ubuntu/Mint: libhidapi-hidraw0 libusb-1.0-0; " +
                        "Fedora/Bazzite: hidapi libusb1; Arch: hidapi libusb), then restart Nexus.");
                    continue;
                }

                // Relay the child's own output: its stdout is informational, its
                // stderr a warning. Neither is a Nexus failure.
                if (label == "stderr")
                    ServiceLog.Warn($"[openrgb-proc/{label}] {line}");
                else
                    ServiceLog.Info($"[openrgb-proc/{label}] {line}");
            }
        }
        catch { /* pipe closed on shutdown */ }
    }

    /// <summary>
    /// Suppress upstream OpenRGB log lines that are expected on every run and
    /// don't indicate a real problem.
    /// </summary>
    private static bool IsKnownNoise(string line)
    {
        // Client disconnect - fires every time the bridge closes the TCP socket.
        if (line.Contains("recv_select failed receiving magic"))
        {
            return true;
        }
        // Optional sound card detector that always fails on machines without an AE-5.
        if (line.Contains("[Creative SoundBlaster AE-5]"))
        {
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }
}
