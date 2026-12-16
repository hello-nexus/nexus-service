using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Audio;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Migration;
using Nexus.Service.Models.Activity;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.Monitoring.History;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Settings;
using Nexus.Service.Sockets;
using Nexus.Service.Wingman;

namespace Nexus.Service.Mcp.Settings;

internal enum SettingType { Bool, Int, Choice, Text }

internal sealed class SettingContext
{
    public SettingContext(IServiceProvider services, IConfigStore store)
    {
        Services = services;
        Store = store;
    }

    public IServiceProvider Services { get; }
    public IConfigStore Store { get; }
    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();
}

/// <summary>One setting Wingman may read and change. Read and Write go through the code the app's own routes run.</summary>
internal sealed class SettingEntry
{
    public required string Key { get; init; }
    public required string Group { get; init; }
    public required McpCapability Capability { get; init; }
    public required SettingType Type { get; init; }
    public double Min { get; init; }
    public double Max { get; init; }
    public IReadOnlyList<string>? Choices { get; init; }
    public string? Note { get; init; }
    public bool NeedsTarget { get; init; }
    public required Func<SettingContext, object?> Read { get; init; }

    /// <summary>The one-click prompt this value needs (a code from <see cref="Nexus.Service.Wingman.WingmanActionCodes"/> and its display label), or null to run unprompted. Takes the validated value.</summary>
    public Func<SettingContext, object, (string Code, string? Target)?>? Confirm { get; init; }

    /// <summary>Gets the validated value (bool, int or string) and the target; returns null on success or the refusal text.</summary>
    public required Func<SettingContext, object, string?, string?> Write { get; init; }
}

/// <summary>
/// The explicit allowlist behind list_nexus_settings and set_nexus_setting. A key not listed here cannot be read or
/// changed, so module on/off, Wingman's own permissions and token, power, deletes and anything that needs the user's
/// confirmation stay out by default.
/// </summary>
internal static partial class NexusSettingsCatalog
{
    public const string Sound = "sound";
    public const string LightingGroup = "lighting";
    public const string Tracking = "tracking";
    public const string App = "app";
    public const string Health = "health";
    public const string OverlayGroup = "overlay";
    public const string CoolingGroup = "cooling";

    public static readonly IReadOnlyList<string> Groups = new[] { Sound, LightingGroup, Tracking, App, Health, OverlayGroup, CoolingGroup };

    // Mirrors the web's DATE_FORMATS; an unlisted value is stored but the picker cannot show it.
    private static readonly string[] DateFormats =
    {
        "system",
        "ddd, d mmm", "ddd d mmm", "ddd, mmm d", "d mmm", "mmm d",
        "ddd, d mmm yyyy", "d mmm yyyy", "mmm d, yyyy",
        "dd/mm/yy", "dd/mm/yyyy", "mm/dd/yy", "mm/dd/yyyy", "dd-mm-yy", "dd-mm-yyyy", "dd.mm.yy", "dd.mm.yyyy",
        "yyyy-mm-dd", "yyyy/mm/dd", "yyyy. m. d.", "yyyy年m月d日",
    };

    public const int MaxFanNameChars = 64;

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();

    private static readonly List<SettingEntry> Items = Build();

    public static IReadOnlyList<SettingEntry> All => Items;

    private static readonly Dictionary<string, SettingEntry> ByKey = Items.ToDictionary(e => e.Key, StringComparer.Ordinal);

    public static bool TryGet(string key, out SettingEntry entry) => ByKey.TryGetValue(key, out entry!);

    private static SettingEntry Flag(string key, string group, McpCapability cap, Func<SettingContext, bool?> read, Func<SettingContext, bool, string?> write, string? note = null, Func<SettingContext, object, (string Code, string? Target)?>? confirm = null) => new()
    {
        Key = key, Group = group, Capability = cap, Type = SettingType.Bool, Note = note, Confirm = confirm,
        Read = c => read(c),
        Write = (c, v, _) => write(c, (bool)v),
    };

    private static SettingEntry Number(string key, string group, McpCapability cap, int min, int max, Func<SettingContext, int?> read, Func<SettingContext, int, string?> write, string? note = null) => new()
    {
        Key = key, Group = group, Capability = cap, Type = SettingType.Int, Min = min, Max = max, Note = note,
        Read = c => read(c),
        Write = (c, v, _) => write(c, (int)v),
    };

    private static SettingEntry Pick(string key, string group, McpCapability cap, IReadOnlyList<string> choices, Func<SettingContext, string?> read, Func<SettingContext, string, string?> write, string? note = null, Func<SettingContext, object, (string Code, string? Target)?>? confirm = null) => new()
    {
        Key = key, Group = group, Capability = cap, Type = SettingType.Choice, Choices = choices, Note = note, Confirm = confirm,
        Read = c => read(c),
        Write = (c, v, _) => write(c, (string)v),
    };

    private static SettingEntry Text(string key, string group, McpCapability cap, Func<SettingContext, string?> read, Func<SettingContext, string, string?, string?> write, string note, bool needsTarget = false) => new()
    {
        Key = key, Group = group, Capability = cap, Type = SettingType.Text, Note = note, NeedsTarget = needsTarget,
        Read = c => read(c),
        Write = (c, v, t) => write(c, (string)v, t),
    };

    private static string? Prefs(SettingContext c, PreferencesPatch patch)
    {
        PreferencesApplier.Apply(
            patch,
            c.Get<ProfileManager>(),
            c.Get<MultiplexHub>(),
            c.Get<FeatureReconciler>(),
            c.Get<Nexus.Service.Telemetry.ITelemetry>(),
            c.Services.GetService<Nexus.Service.Lighting.Rgb.RgbBridge>(),
            c.Services.GetService<Nexus.Service.Widgets.Wingman.WingmanWidgetPlacer>(),
            c.Services.GetService<Nexus.Service.Panel.DashboardLayoutRevision>());
        return null;
    }

    private static string? Overlay_(SettingContext c, PerfOverlaySettingsPatch patch) =>
        PerfOverlayRoutes.ApplyPatch(c.Store, patch) ? null : "That overlay setting was not accepted.";

    private static PerfOverlaySettings OverlayNow(SettingContext c) => PerfOverlayRules.Normalized(c.Store.Load().PerfOverlay);

    private static IdleDimSettings IdleNow(SettingContext c) => c.Store.Load().Lighting.IdleDim ?? new();

    private static string? IdleDimWrite(SettingContext c, bool? enabled = null, int? timeout = null, int? level = null) =>
        AppSettingOps.SetIdleDim(c.Store, c.Get<MultiplexHub>(), enabled, timeout, level);

    private static int? VolumePercent(VolumeState state) => state.Supported ? (int)Math.Round(state.Volume * 100.0) : null;

    private static List<SettingEntry> Build()
    {
        const McpCapability Dev = McpCapability.Devices;
        const McpCapability Lit = McpCapability.Lighting;
        const McpCapability Hist = McpCapability.History;

        return new List<SettingEntry>
        {
            Number("sound.volume", Sound, Dev, 0, 100,
                c => VolumePercent(c.Get<IVolumeProvider>().GetState()),
                (c, v) =>
                {
                    var volume = c.Get<IVolumeProvider>();
                    if (!volume.GetState().Supported)
                    {
                        return "Speaker volume is not available on this PC.";
                    }
                    AppSettingOps.SetOutputVolume(volume, c.Get<MultiplexHub>(), v / 100.0);
                    return null;
                }, "percent of the default speaker"),
            Number("sound.micVolume", Sound, Dev, 0, 100,
                c => VolumePercent(c.Get<IVolumeProvider>().GetCaptureState()),
                (c, v) =>
                {
                    var volume = c.Get<IVolumeProvider>();
                    if (!volume.GetCaptureState().Supported)
                    {
                        return "Microphone level is not available on this PC.";
                    }
                    AppSettingOps.SetMicVolume(volume, v / 100.0);
                    return null;
                }, "percent of the default microphone"),

            Flag("lighting.masterScalesDevices", LightingGroup, Lit,
                c => c.Store.Load().MasterScalesDevices,
                (c, v) =>
                {
                    MasterBrightnessSettings.Apply(c.Store, c.Get<MultiplexHub>(), null, v);
                    return null;
                }, "true: master brightness multiplies each device's own brightness; false: it caps it"),
            Flag("lighting.paused", LightingGroup, Lit,
                c => c.Get<ILightingProvider>().IsPaused,
                (c, v) =>
                {
                    var lighting = c.Get<ILightingProvider>();
                    AppSettingOps.SetLightingPaused(lighting, c.Get<MultiplexHub>(), v);
                    return lighting.IsPaused == v ? null : "No lighting effect is running, so there is nothing to pause.";
                }),
            Flag("lighting.musicReactive", LightingGroup, Lit,
                c => c.Store.Load().Lighting.MusicReactive,
                (c, v) =>
                {
                    AppSettingOps.SetMusicReactive(c.Get<ILightingProvider>(), c.Get<MultiplexHub>(), v);
                    return null;
                }),
            Text("lighting.audioSource", LightingGroup, Lit,
                c => string.IsNullOrEmpty(c.Store.Load().Lighting.AudioOutputDeviceId) ? "default" : c.Store.Load().Lighting.AudioOutputDeviceId,
                (c, v, _) =>
                {
                    var hub = c.Get<MultiplexHub>();
                    if (v == "default")
                    {
                        return AppSettingOps.SetAudioOutput(c.Store, hub, "", "", "output");
                    }
                    var list = c.Get<AudioMixerService>().ListDevices();
                    var output = list.Outputs.FirstOrDefault(d => string.Equals(d.Id, v, StringComparison.Ordinal));
                    var input = output is null ? list.Inputs.FirstOrDefault(d => string.Equals(d.Id, v, StringComparison.Ordinal)) : null;
                    var device = output ?? input;
                    return device is null
                        ? "Unknown audio device. Use 'default' or an id from the nexus_action audio.devices list."
                        : AppSettingOps.SetAudioOutput(c.Store, hub, device.Id, device.Name, output is not null ? "output" : "input");
                }, "what music-reactive lighting listens to: 'default' or an audio.devices id"),
            Flag("lighting.sleepBlackout", LightingGroup, Lit,
                c => c.Store.Load().Lighting.SleepBlackout,
                (c, v) =>
                {
                    AppSettingOps.SetSleepBlackout(c.Store, c.Get<SleepBlackoutCoordinator>(), v);
                    return null;
                }, "lights off while the PC sleeps"),
            Flag("lighting.lockBlackout", LightingGroup, Lit,
                c => c.Store.Load().Lighting.LockBlackout,
                (c, v) =>
                {
                    AppSettingOps.SetLockBlackout(c.Store, c.Get<SleepBlackoutCoordinator>(), v);
                    return null;
                }, "lights off while the PC is locked"),
            Flag("lighting.idleDim.enabled", LightingGroup, Lit,
                c => IdleNow(c).Enabled,
                (c, v) => IdleDimWrite(c, enabled: v)),
            Number("lighting.idleDim.timeoutSeconds", LightingGroup, Lit, 0, Lighting.IdleDim.IdleDimController.MaxTimeoutSeconds,
                c => IdleNow(c).TimeoutSeconds,
                (c, v) => IdleDimWrite(c, timeout: v),
                $"seconds idle before dimming: 0 follows the OS screen-off, otherwise {Lighting.IdleDim.IdleDimController.MinTimeoutSeconds} or more"),
            Number("lighting.idleDim.level", LightingGroup, Lit, 0, 100,
                c => Math.Clamp(IdleNow(c).Level, 0, 100),
                (c, v) => IdleDimWrite(c, level: v), "percent brightness while idle"),
            Flag("lighting.brightnessSchedule", LightingGroup, Lit,
                c => c.Store.Load().Lighting.BrightnessSchedule?.Enabled ?? false,
                (c, v) =>
                {
                    var current = c.Store.Load().Lighting.BrightnessSchedule ?? new BrightnessSchedule();
                    var body = new BrightnessScheduleBody { Enabled = v, Points = current.Points.ToList() };
                    var (_, error) = LightingRoutes.SaveBrightnessSchedule(body, c.Store, c.Get<MultiplexHub>(), c.Get<Nexus.Service.Lighting.Sun.SunLocationResolver>());
                    return error;
                }, "on/off only; the times are edited on the Lighting page"),

            Flag("tracking.fps", Tracking, Hist,
                c => c.Store.Load().Fps?.TrackingEnabled ?? true,
                (c, v) =>
                {
                    AppSettingOps.SetFpsTracking(c.Store, v);
                    return null;
                }),
            Flag("tracking.gameReports", Tracking, Hist,
                c => c.Store.Load().Fps?.SessionReportsEnabled ?? true,
                (c, v) =>
                {
                    AppSettingOps.SetFpsReports(c.Store, v);
                    return null;
                }),
            Flag("tracking.screenTime", Tracking, Hist,
                c => c.Store.Load().ScreenTime?.TrackingEnabled ?? true,
                (c, v) =>
                {
                    AppSettingOps.SetScreenTimeTracking(c.Store, v);
                    return null;
                }),

            Pick("app.themeMode", App, Dev, new[] { "system", "dark", "light" },
                c => c.Store.Load().Theme.ThemeMode,
                (c, v) => Prefs(c, new PreferencesPatch { Theme = new ThemeSettingsPatch { ThemeMode = v } })),
            Pick("app.language", App, Dev, Nexus2Translator.SupportedLocales,
                c => c.Store.Load().Theme.Language,
                (c, v) => Prefs(c, new PreferencesPatch { Theme = new ThemeSettingsPatch { Language = v } })),
            Text("app.accent", App, Dev,
                c =>
                {
                    var theme = c.Store.Load().Theme;
                    return theme.AccentSource == "system" ? "system" : theme.AccentColor;
                },
                (c, v, _) =>
                {
                    if (string.Equals(v, "system", StringComparison.OrdinalIgnoreCase))
                    {
                        return Prefs(c, new PreferencesPatch { Theme = new ThemeSettingsPatch { AccentSource = "system" } });
                    }
                    return HexColor().IsMatch(v)
                        ? Prefs(c, new PreferencesPatch { Theme = new ThemeSettingsPatch { AccentColor = v.ToLowerInvariant(), AccentSource = "custom" } })
                        : "accent must be 'system' or a color like #2563eb.";
                }, "'system' follows the OS accent, or a #rrggbb color"),
            Pick("app.tempUnit", App, Dev, new[] { "c", "f" },
                c => c.Store.Load().Units.MonitoringTempUnit,
                (c, v) => Prefs(c, new PreferencesPatch { Units = new UnitsSettingsPatch { MonitoringTempUnit = v } })),
            Pick("app.timeFormat", App, Dev, new[] { "system", "12h", "24h" },
                c => c.Store.Load().Units.TimeFormat,
                (c, v) => Prefs(c, new PreferencesPatch { Units = new UnitsSettingsPatch { TimeFormat = v } })),
            Pick("app.numberFormat", App, Dev, new[] { "system", "dot", "comma" },
                c => c.Store.Load().Units.NumberFormat,
                (c, v) => Prefs(c, new PreferencesPatch { Units = new UnitsSettingsPatch { NumberFormat = v } })),
            Pick("app.dateFormat", App, Dev, DateFormats,
                c => c.Store.Load().Units.DateFormat,
                (c, v) => Prefs(c, new PreferencesPatch { Units = new UnitsSettingsPatch { DateFormat = v } })),
            Flag("app.wholeNumbers", App, Dev,
                c => c.Store.Load().Units.MonitoringWholeNumbers,
                (c, v) => Prefs(c, new PreferencesPatch { Units = new UnitsSettingsPatch { MonitoringWholeNumbers = v } }),
                "show monitoring values without decimals"),
            Flag("app.startAtStartup", App, Dev,
                c => ServiceControlRoutes.ReadAutoStart(c.Get<IStartupProvider>()),
                (c, v) =>
                {
                    var provider = c.Get<IStartupProvider>();
                    return ServiceControlRoutes.WriteAutoStart(v, provider) && ServiceControlRoutes.ReadAutoStart(provider) == v
                        ? null
                        : "The startup setting could not be changed on this PC.";
                }, "start Nexus when the PC starts; turning it off asks the user to confirm",
                confirm: (_, v) => (bool)v ? null : (WingmanActionCodes.StartupOff, null)),
            Number("app.startupDelaySeconds", App, Dev, 0, StartupDelayGate.MaxSeconds,
                c => c.Store.Load().StartupDelaySeconds,
                (c, v) => Prefs(c, new PreferencesPatch { StartupDelaySeconds = v }), "takes effect at the next start"),
            Pick("app.updateMode", App, Dev, new[] { "notify", "download", "always" },
                c => c.Store.Load().Update.UpdateMode,
                (c, v) => Prefs(c, new PreferencesPatch { Update = new UpdatePrefsPatch { UpdateMode = v } }),
                "notify only tells; download fetches; always installs when ready; any change asks the user to confirm",
                confirm: (c, v) => string.Equals((string)v, c.Store.Load().Update.UpdateMode, StringComparison.Ordinal) ? null : (WingmanActionCodes.UpdatesChange, (string)v)),
            Pick("app.updateChannel", App, Dev, new[] { "production", "beta" },
                c => c.Store.Load().Update.UpdateChannel,
                (c, v) => Prefs(c, new PreferencesPatch { Update = new UpdatePrefsPatch { UpdateChannel = v } }),
                "any change asks the user to confirm",
                confirm: (c, v) => string.Equals((string)v, c.Store.Load().Update.UpdateChannel, StringComparison.Ordinal) ? null : (WingmanActionCodes.UpdatesChange, (string)v)),
            Number("app.historyRetentionDays", App, Dev, MetricsHistory.RetentionChoicesDays.Min(), MetricsHistory.RetentionChoicesDays.Max(),
                c => c.Store.Load().Monitoring.HistoryRetentionDays,
                (c, v) =>
                {
                    if (!MetricsHistory.RetentionChoicesDays.Contains(v))
                    {
                        return $"historyRetentionDays must be one of {string.Join(", ", MetricsHistory.RetentionChoicesDays)}.";
                    }
                    // A lower value deletes older history at the next flush, so only the user may lower it.
                    if (v < MetricsHistory.NormalizeRetentionDays(c.Store.Load().Monitoring.HistoryRetentionDays))
                    {
                        return "Lowering history retention deletes older history, so it can only be raised here. The user can lower it in Settings.";
                    }
                    return Prefs(c, new PreferencesPatch { Monitoring = new MonitoringSettingsPatch { HistoryRetentionDays = v } });
                }, $"one of {string.Join(", ", MetricsHistory.RetentionChoicesDays)}; can only be raised"),
            Flag("app.fpsOverlay", App, Dev,
                c => c.Store.Load().Monitoring.FpsOverlayEnabled,
                (c, v) => Prefs(c, new PreferencesPatch { Monitoring = new MonitoringSettingsPatch { FpsOverlayEnabled = v } })),

            HealthFlag("health.notifications", s => s.Enabled, v => new() { Enabled = v }, "master switch for health notifications"),
            HealthFlag("health.highTemp", s => s.HighTemp, v => new() { HighTemp = v }),
            HealthFlag("health.storageHealth", s => s.StorageHealth, v => new() { StorageHealth = v }),
            HealthFlag("health.cooling", s => s.Cooling, v => new() { Cooling = v }),
            HealthFlag("health.memoryTest", s => s.MemoryTest, v => new() { MemoryTest = v }),
            HealthFlag("health.systemDevices", s => s.SystemDevices, v => new() { SystemDevices = v }),
            HealthFlag("health.gpuThrottle", s => s.GpuThrottle, v => new() { GpuThrottle = v }),

            Pick("overlay.mode", OverlayGroup, Dev, PerfOverlayRules.Modes, c => OverlayNow(c).Mode,
                (c, v) => Overlay_(c, new PerfOverlaySettingsPatch { Mode = v }), "the in-game performance overlay: off, always, or only in games"),
            Flag("overlay.hideFromCapture", OverlayGroup, Dev, c => OverlayNow(c).HideFromCapture,
                (c, v) => Overlay_(c, new PerfOverlaySettingsPatch { HideFromCapture = v })),
            Pick("overlay.corner", OverlayGroup, Dev, PerfOverlayRules.Corners, c => OverlayNow(c).Corner,
                (c, v) => Overlay_(c, new PerfOverlaySettingsPatch { Corner = v })),
            Number("overlay.scalePercent", OverlayGroup, Dev, PerfOverlayRules.MinScalePercent, PerfOverlayRules.MaxScalePercent, c => OverlayNow(c).ScalePercent,
                (c, v) => Overlay_(c, new PerfOverlaySettingsPatch { ScalePercent = v })),
            Number("overlay.offsetX", OverlayGroup, Dev, 0, PerfOverlayRules.MaxOffsetPercent, c => OverlayNow(c).OffsetX,
                (c, v) => Overlay_(c, new PerfOverlaySettingsPatch { OffsetX = v })),
            Number("overlay.offsetY", OverlayGroup, Dev, 0, PerfOverlayRules.MaxOffsetPercent, c => OverlayNow(c).OffsetY,
                (c, v) => Overlay_(c, new PerfOverlaySettingsPatch { OffsetY = v })),
            Pick("overlay.layout", OverlayGroup, Dev, PerfOverlayRules.Layouts, c => OverlayNow(c).Layout,
                (c, v) => Overlay_(c, new PerfOverlaySettingsPatch { Layout = v })),
            Pick("overlay.graphSize", OverlayGroup, Dev, PerfOverlayRules.GraphSizes, c => OverlayNow(c).GraphSize,
                (c, v) => Overlay_(c, new PerfOverlaySettingsPatch { GraphSize = v })),
            Flag("overlay.outline", OverlayGroup, Dev, c => OverlayNow(c).Outline,
                (c, v) => Overlay_(c, new PerfOverlaySettingsPatch { Outline = v })),
            Flag("overlay.thresholdColors", OverlayGroup, Dev, c => OverlayNow(c).ThresholdColors,
                (c, v) => Overlay_(c, new PerfOverlaySettingsPatch { ThresholdColors = v })),

            Text("cooling.fanName", CoolingGroup, McpCapability.Cooling,
                _ => null,
                (c, v, target) =>
                {
                    if (string.IsNullOrEmpty(target) || !c.Get<IFanControlProvider>().GetFanChannels().Any(f => f.Id == target))
                    {
                        return "target must be a fan channel id from get_cooling_state.";
                    }
                    if (v.Length > MaxFanNameChars || v.Any(char.IsControl) || Nexus.Service.Widgets.AppActions.AppActionHelpers.HasInvisibleFormat(v))
                    {
                        return $"A fan name is at most {MaxFanNameChars} characters with no line breaks or invisible characters.";
                    }
                    AppSettingOps.SetFanName(c.Store, c.Get<MultiplexHub>(), target, v);
                    return null;
                }, $"target = fan channel id; value = new name (up to {MaxFanNameChars} characters), empty clears it", needsTarget: true),
        };
    }

    private static SettingEntry HealthFlag(string key, Func<DiagnosticsNotifications, bool> read, Func<bool, DiagnosticsNotificationsPatch> patch, string? note = null) => Flag(
        key, Health, McpCapability.Devices,
        c => read(c.Store.Load().Diagnostics.Notifications),
        (c, v) => Prefs(c, new PreferencesPatch { Diagnostics = new DiagnosticsSettingsPatch { Notifications = patch(v) } }),
        note is null ? "turning it off asks the user to confirm" : note + "; turning it off asks the user to confirm",
        confirm: (c, v) => (bool)v || !read(c.Store.Load().Diagnostics.Notifications) ? null : (WingmanActionCodes.HealthAlertsOff, key["health.".Length..]));
}
