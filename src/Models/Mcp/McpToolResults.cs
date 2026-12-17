using System.Collections.Generic;
using Nexus.Service.Models.Activity;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Models.Sensors;

namespace Nexus.Service.Models.Mcp;

/// <summary>Payload for the get_system_overview MCP tool.</summary>
public sealed class McpSystemOverviewResult
{
    public string CpuModel { get; set; } = "";
    public List<string> GpuModels { get; set; } = new();
    public string MemoryTotal { get; set; } = "";
    /// <summary>CPU/GPU/memory temp, usage, and clock in one fixed-order list; see SummarySensors.Build.</summary>
    public List<HardwareSensor> Summary { get; set; } = new();
    public List<FanChannel> FanChannels { get; set; } = new();
    public string ActiveCoolingPreset { get; set; } = "";
}

/// <summary>Payload for the get_sensors MCP tool.</summary>
public sealed class McpSensorsResult
{
    /// <summary>Echoes the requested device: cpu, gpu, memory, motherboard, or storage.</summary>
    public string Device { get; set; } = "";
    public List<HardwareSensor> Sensors { get; set; } = new();
    /// <summary>Optional guidance when expected sensors are absent because a setting is turned off.</summary>
    public string? Note { get; set; }
}

/// <summary>Payload for the get_cooling_state MCP tool.</summary>
public sealed class McpCoolingStateResult
{
    public List<FanChannel> FanChannels { get; set; } = new();
    public List<TemperatureSource> TemperatureSources { get; set; } = new();
    public List<Curve> Curves { get; set; } = new();
    public string ActivePreset { get; set; } = "";
    public double GlobalSpeedModifier { get; set; }
    public ThermalGuardResponse? ThermalGuard { get; set; }
}

/// <summary>Payload for the get_lighting_state MCP tool.</summary>
public sealed class McpLightingStateResult
{
    /// <summary>Active sync mode, or the running effect's key when one is live.</summary>
    public string Sync { get; set; } = "";
    public string CurrentEffect { get; set; } = "";
    /// <summary>0..1 master brightness.</summary>
    public float GlobalBrightness { get; set; }
    /// <summary>True when master multiplies each device's brightness; false when it caps it.</summary>
    public bool MasterScalesDevices { get; set; }
    /// <summary>Last static color as "#rrggbb".</summary>
    public string StaticColor { get; set; } = "";
    /// <summary>The active saved lighting preset, when one is applied.</summary>
    public McpLightingPreset? ActivePreset { get; set; }
    /// <summary>Saved lighting presets, applied by id through nexus_action lighting.applyPreset.</summary>
    public List<McpLightingPreset> Presets { get; set; } = new();
    /// <summary>Every lighting device; its id is the one nexus_action takes in 'devices'.</summary>
    public List<McpLightingDevice> Devices { get; set; } = new();
    /// <summary>Custom effects whose current source the effect preview could not compile.</summary>
    public List<McpLightingPreviewProblem> PreviewProblems { get; set; } = new();
}

public sealed class McpLightingPreviewProblem
{
    public string Effect { get; set; } = "";
    public string Name { get; set; } = "";
    public string Error { get; set; } = "";
    /// <summary>True for an effect Wingman made, which create_lighting_effect can replace under the same name.</summary>
    public bool ByWingman { get; set; }
}

public sealed class McpLightingPreset
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class McpLightingDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public bool On { get; set; }
    public int Brightness { get; set; }
    /// <summary>False when the device is handed to its vendor software and Nexus does not write to it.</summary>
    public bool Controlled { get; set; }
    /// <summary>The device's own look as "kind:effect or color"; empty when it follows the global mode.</summary>
    public string Pin { get; set; } = "";
}

/// <summary>Payload for the apply_cooling_preset MCP tool.</summary>
public sealed class McpApplyCoolingPresetResult
{
    /// <summary>Canonical preset name actually applied.</summary>
    public string Applied { get; set; } = "";
}

/// <summary>Payload for the set_global_fan_speed MCP tool.</summary>
public sealed class McpSetGlobalFanSpeedResult
{
    public int Percent { get; set; }
}

/// <summary>Payload for the set_fan_curve MCP tool.</summary>
public sealed class McpSetFanCurveResult
{
    public string CurveId { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Outputs { get; set; } = new();
}

/// <summary>Payload for the apply_lighting_scenario MCP tool.</summary>
public sealed class McpApplyLightingScenarioResult
{
    public string Scenario { get; set; } = "";
}

/// <summary>Payload for the set_static_color MCP tool.</summary>
public sealed class McpSetStaticColorResult
{
    /// <summary>Echoes the requested color as "#rrggbb".</summary>
    public string Color { get; set; } = "";
}

/// <summary>Payload for the set_brightness MCP tool.</summary>
public sealed class McpSetBrightnessResult
{
    public int Percent { get; set; }
    public bool MasterScalesDevices { get; set; }
}

/// <summary>One dominant icon color. Hue, saturation and value are on the 0 to 1 color wheel scale.</summary>
public sealed class McpPaletteColor
{
    public string Hex { get; set; } = "";
    public float Hue { get; set; }
    public float Saturation { get; set; }
    public float Value { get; set; }
    /// <summary>Share of the icon's opaque pixels the color covers, 0 to 1.</summary>
    public float Share { get; set; }
}

/// <summary>A ready-to-use look for create_app_lighting_preset: an effect and its parameters.</summary>
public sealed class McpPaletteLook
{
    public string Name { get; set; } = "";
    public string Effect { get; set; } = "";
    public Dictionary<string, float> Params { get; set; } = new();
}

/// <summary>Payload for the get_app_palette MCP tool.</summary>
public sealed class McpAppPaletteResult
{
    public string App { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public List<McpPaletteColor> Colors { get; set; } = new();
    public List<McpPaletteLook> Looks { get; set; } = new();
}

/// <summary>Payload for the create_app_lighting_preset MCP tool.</summary>
public sealed class McpCreateAppLightingPresetResult
{
    public string PresetId { get; set; } = "";
    public string Preset { get; set; } = "";
    public string App { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public string Effect { get; set; } = "";
    /// <summary>The preset the lighting returns to when the app loses focus: the one already active, or the Default just saved.</summary>
    public string? PreviousPreset { get; set; }
    /// <summary>True when the current look was saved as a Default preset first, since none was active.</summary>
    public bool SavedDefault { get; set; }
}

/// <summary>Payload for the stop_lighting MCP tool.</summary>
public sealed class McpStopLightingResult
{
    public bool Stopped { get; set; }
}

/// <summary>Payload for the end_process MCP tool.</summary>
public sealed class McpEndProcessResult
{
    public string Name { get; set; } = "";
    public int Ended { get; set; }
    public int Failed { get; set; }
}

/// <summary>Payload for the list_profiles MCP tool.</summary>
public sealed class McpProfileListResult
{
    public List<McpProfileSummary> Profiles { get; set; } = new();
}

public sealed class McpProfileSummary
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Active { get; set; }
}

/// <summary>Payload for the apply_profile MCP tool.</summary>
public sealed class McpApplyProfileResult
{
    public string Switched { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>One point on a query_sensor_history series.</summary>
public sealed class McpHistoryPoint
{
    /// <summary>Unix milliseconds, the slot start.</summary>
    public long T { get; set; }
    /// <summary>Mean over the slot.</summary>
    public double Avg { get; set; }
    /// <summary>Highest reading inside the slot.</summary>
    public double Max { get; set; }
}

/// <summary>Payload for the query_sensor_history MCP tool.</summary>
public sealed class McpQuerySensorHistoryResult
{
    public string SensorId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Unit { get; set; } = "";
    /// <summary>"raw" | "1m" | "5m" - which tier the points were sourced from.</summary>
    public string Tier { get; set; } = "";
    /// <summary>Unix milliseconds of the window actually read.</summary>
    public long From { get; set; }
    public long To { get; set; }
    /// <summary>The window and the peak slot as local ISO with the PC's UTC offset.</summary>
    public string FromLocal { get; set; } = "";
    public string ToLocal { get; set; } = "";
    /// <summary>Seconds each point spans.</summary>
    public int StepSeconds { get; set; }
    /// <summary>Highest slot max in the window and the start of the slot that held it (its time is only as exact as StepSeconds).</summary>
    public double? Peak { get; set; }
    public long? PeakAt { get; set; }
    public string PeakAtLocal { get; set; } = "";
    public List<McpHistoryPoint> Points { get; set; } = new();
}

/// <summary>Min/max/avg/latest for one recorded sensor, part of get_history_summary.</summary>
public sealed class McpSensorSummary
{
    public string SensorId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Unit { get; set; } = "";
    public double Min { get; set; }
    public double Max { get; set; }
    public double Avg { get; set; }
    public double Latest { get; set; }
    /// <summary>Unix milliseconds of the Latest reading.</summary>
    public long LatestAtUtc { get; set; }
    public int Samples { get; set; }
    /// <summary>Unix milliseconds of the slot that held Max (start of the slot, so only as exact as the summary's resolution).</summary>
    public long MaxAtUtc { get; set; }
    public string MaxAtLocal { get; set; } = "";
}

/// <summary>Payload for the get_history_summary MCP tool.</summary>
public sealed class McpHistorySummaryResult
{
    public int Minutes { get; set; }
    /// <summary>Unix milliseconds of the window actually read.</summary>
    public long From { get; set; }
    public long To { get; set; }
    public string FromLocal { get; set; } = "";
    public string ToLocal { get; set; } = "";
    public List<McpSensorSummary> Sensors { get; set; } = new();
}

/// <summary>One row from query_events.</summary>
public sealed class McpHistoryEvent
{
    /// <summary>Unix milliseconds.</summary>
    public long TUtc { get; set; }
    /// <summary>"ai_write" | "lifecycle".</summary>
    public string Type { get; set; } = "";
    /// <summary>Tool name for an ai_write event, event name for a lifecycle event.</summary>
    public string Name { get; set; } = "";
    public string ArgsJson { get; set; } = "";
    public bool Success { get; set; }
    public string? ErrorText { get; set; }
}

/// <summary>Payload for the query_events MCP tool.</summary>
public sealed class McpQueryEventsResult
{
    public List<McpHistoryEvent> Events { get; set; } = new();
    public bool Truncated { get; set; }
}

/// <summary>One app's window-average/max for get_top_apps.</summary>
public sealed class McpTopApp
{
    public string Name { get; set; } = "";
    public double Avg { get; set; }
    public double Max { get; set; }
    /// <summary>Unix milliseconds of the sample that held Max; null past the lookup cap.</summary>
    public long? MaxAt { get; set; }
    public string MaxAtLocal { get; set; } = "";
}

/// <summary>Payload for the get_top_apps MCP tool.</summary>
public sealed class McpTopAppsResult
{
    public string Metric { get; set; } = "";
    public int Minutes { get; set; }
    /// <summary>Unix milliseconds of the window actually read.</summary>
    public long From { get; set; }
    public long To { get; set; }
    public string FromLocal { get; set; } = "";
    public string ToLocal { get; set; } = "";
    public List<McpTopApp> Apps { get; set; } = new();
}

/// <summary>One point on a query_app_history series.</summary>
public sealed class McpAppHistoryPoint
{
    /// <summary>Unix milliseconds, the slot start.</summary>
    public long T { get; set; }
    public double Avg { get; set; }
    public double Max { get; set; }
}

/// <summary>Payload for the query_app_history MCP tool.</summary>
public sealed class McpAppHistoryResult
{
    public string Metric { get; set; } = "";
    public string App { get; set; } = "";
    /// <summary>Window-average dedicated VRAM in MB; only populated for a gpu/vram metric.</summary>
    public double? VramAvgMb { get; set; }
    /// <summary>Unix milliseconds of the window actually read.</summary>
    public long From { get; set; }
    public long To { get; set; }
    public string FromLocal { get; set; } = "";
    public string ToLocal { get; set; } = "";
    /// <summary>Seconds each point spans.</summary>
    public int StepSeconds { get; set; }
    /// <summary>Highest raw sample in the window and when it happened.</summary>
    public double? Peak { get; set; }
    public long? PeakAt { get; set; }
    public string PeakAtLocal { get; set; } = "";
    public List<McpAppHistoryPoint> Points { get; set; } = new();
}

// History and action tools

/// <summary>One temperature bucket for get_temperature_history, optionally
/// annotated with the slot's dominant foreground app.</summary>
public sealed class McpTemperaturePoint
{
    /// <summary>Unix milliseconds, the bucket's start.</summary>
    public long T { get; set; }
    public double Avg { get; set; }
    public double Max { get; set; }
    /// <summary>Most-used foreground app in this slot; null with no recorded activity.</summary>
    public string? DominantApp { get; set; }
}

/// <summary>One component's temperature series for get_temperature_history.</summary>
public sealed class McpTemperatureSeries
{
    /// <summary>cpu, gpu:&lt;id&gt;, storage:&lt;serial&gt;, or ram:&lt;id&gt;.</summary>
    public string Id { get; set; } = "";
    /// <summary>cpu | gpu | storage | ram.</summary>
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public List<McpTemperaturePoint> Points { get; set; } = new();
}

/// <summary>Payload for the get_temperature_history MCP tool.</summary>
public sealed class McpTemperatureHistoryResult
{
    public int BucketMinutes { get; set; }
    public List<McpTemperatureSeries> Series { get; set; } = new();
}

/// <summary>One game's fps rollup across every stored session, part of get_game_sessions.</summary>
public sealed class McpGameSummary
{
    public string GameKey { get; set; } = "";
    public string Name { get; set; } = "";
    public string Store { get; set; } = "";
    public int Sessions { get; set; }
    public long FocusedSec { get; set; }
    public long Frames { get; set; }
    public int MinFps { get; set; }
    public int MaxFps { get; set; }
    public double AvgFps { get; set; }
    /// <summary>Unix milliseconds of the most recent session.</summary>
    public long LastPlayedUtcMs { get; set; }
}

/// <summary>One recorded session for one game, part of get_game_sessions.</summary>
public sealed class McpGameSessionEntry
{
    public long StartedUtcMs { get; set; }
    public long EndedUtcMs { get; set; }
    public double AvgFps { get; set; }
    public int MinFps { get; set; }
    public int MaxFps { get; set; }
    public int DispW { get; set; }
    public int DispH { get; set; }
    public int RefreshHz { get; set; }
    public bool Fullscreen { get; set; }
    public bool Capped { get; set; }
    public int CapValue { get; set; }
}

/// <summary>Payload for the get_game_sessions MCP tool. Games is populated when
/// called without 'game'; Game/Sessions are populated when 'game' is given.</summary>
public sealed class McpGameSessionsResult
{
    /// <summary>False off Windows, where no fps recorder is registered.</summary>
    public bool Supported { get; set; } = true;
    public bool TrackingEnabled { get; set; } = true;
    public List<McpGameSummary>? Games { get; set; }
    public string? Game { get; set; }
    public List<McpGameSessionEntry>? Sessions { get; set; }
    /// <summary>Per-run reports, newest first; populated when called with reports.</summary>
    public List<McpGameReport>? Reports { get; set; }
    /// <summary>The frame rate being captured right now; null when nothing is being captured.</summary>
    public double? CurrentFps { get; set; }
}

/// <summary>One game run's report headline from the run-report store.</summary>
public sealed class McpGameReport
{
    public string GameKey { get; set; } = "";
    public string Name { get; set; } = "";
    public long StartedUtcMs { get; set; }
    public long EndedUtcMs { get; set; }
    public int FocusedSec { get; set; }
    public double? AvgFps { get; set; }
    /// <summary>Average of the per-second 1% low readings.</summary>
    public double? Low1Fps { get; set; }
    public double? MaxCpuTemp { get; set; }
    public double? MaxGpuTemp { get; set; }
}

/// <summary>Payload for the get_screen_time MCP tool. Exactly one of Day,
/// Range, App, Hour is populated, matching the requested mode.</summary>
public sealed class McpScreenTimeResult
{
    public bool TrackingEnabled { get; set; } = true;
    /// <summary>day | range | app | hour.</summary>
    public string Mode { get; set; } = "";
    public DayBreakdown? Day { get; set; }
    public List<DayTotal>? Range { get; set; }
    public AppHistory? App { get; set; }
    public List<AppUsage>? Hour { get; set; }
}

/// <summary>Payload for the add_monitoring_event MCP tool.</summary>
public sealed class McpAddMonitoringEventResult
{
    public long Id { get; set; }
    /// <summary>Unix milliseconds.</summary>
    public long T { get; set; }
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
}

/// <summary>Payload for the calibrate_fans MCP tool.</summary>
public sealed class McpCalibrateFansResult
{
    public bool Started { get; set; }
    /// <summary>Echoes the requested fan channel id; null when every fan was calibrated.</summary>
    public string? Fan { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>One settable field of a device in the list_device_settings result.</summary>
public sealed class McpDeviceSettingField
{
    public string Name { get; set; } = "";
    /// <summary>"int", "bool" or "enum".</summary>
    public string Type { get; set; } = "";
    /// <summary>Current value as text: a number, "true"/"false", or one of <see cref="Options"/>.</summary>
    public string Value { get; set; } = "";
    public int? Min { get; set; }
    public int? Max { get; set; }
    public string? Unit { get; set; }
    public List<string>? Options { get; set; }
    public string? Description { get; set; }

    /// <summary>Consent domain that gates this field. Not on the wire.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Nexus.Service.Mcp.McpCapability Capability { get; }

    /// <summary>The consent domain is a constructor argument so no field can be built without choosing one.</summary>
    public McpDeviceSettingField(Nexus.Service.Mcp.McpCapability capability) { Capability = capability; }

    /// <summary>A second domain the field also needs, e.g. a pump mode that is cooling control on a device. Not on the wire.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Nexus.Service.Mcp.McpCapability? AlsoRequires { get; set; }

    /// <summary>The first consent domain the live settings withhold from this field, or null when it is allowed.</summary>
    public Nexus.Service.Mcp.McpCapability? DeniedBy(Nexus.Service.Persistence.AiIntegrationSettings s)
    {
        if (!Nexus.Service.Mcp.McpCapabilityExtensions.IsAllowed(Capability, s))
        {
            return Capability;
        }

        return AlsoRequires is { } also && !Nexus.Service.Mcp.McpCapabilityExtensions.IsAllowed(also, s) ? also : null;
    }
}

/// <summary>One device in the list_device_settings result.</summary>
public sealed class McpDeviceSettingsDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Family { get; set; } = "";
    public List<McpDeviceSettingField> Fields { get; set; } = new();
}

/// <summary>Payload for the list_device_settings MCP tool.</summary>
public sealed class McpDeviceSettingsListResult
{
    public List<McpDeviceSettingsDevice> Devices { get; set; } = new();
    /// <summary>Families that could not be listed (error or timeout), one line each; the rest are still returned.</summary>
    public List<string> Skipped { get; set; } = new();
}

/// <summary>Payload for the set_device_setting MCP tool.</summary>
public sealed class McpSetDeviceSettingResult
{
    public string DeviceId { get; set; } = "";
    public string Field { get; set; } = "";
    /// <summary>The value as applied, in the same text form list_device_settings reports.</summary>
    public string Value { get; set; } = "";
}
