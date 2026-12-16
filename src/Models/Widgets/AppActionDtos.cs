using System.Collections.Generic;
using System.Text.Json.Serialization;
using Nexus.Service.Models.Cooling;

namespace Nexus.Service.Models.Widgets;

/// <summary>
/// Generic acknowledgement payload for fire-and-forget host actions.
/// AOT-safe replacement for the anonymous-type
/// <c>new { ok, message }</c> idiom which silently fails under the
/// source-gen JSON context.
/// </summary>
public sealed class AppActionAckDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("applied")] public string? Applied { get; set; }
}

/// <summary>Answer to nexus.open: the place and the parameters that survived the whitelist, which the web host then opens.</summary>
public sealed class AppOpenAckDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("place")] public string? Place { get; set; }
    [JsonPropertyName("with")] public Dictionary<string, string>? With { get; set; }
}

/// <summary>Master lighting brightness read for a widget, on the same 0..100 scale
/// as the display brightness actions.</summary>
public sealed class AppLightingBrightnessDto
{
    [JsonPropertyName("value")] public int Value { get; set; }
    [JsonPropertyName("masterScalesDevices")] public bool MasterScalesDevices { get; set; }
}

/// <summary>Combined cooling read for a widget: fan channels + temperature sources.</summary>
public sealed class AppCoolingStateDto
{
    [JsonPropertyName("channels")] public List<FanChannel> Channels { get; set; } = new();
    [JsonPropertyName("sources")] public List<TemperatureSource> Sources { get; set; } = new();
}

/// <summary>One row in the screentime payload's <c>history</c> array.</summary>
public sealed class ScreentimeHistoryEntryDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("totalMs")] public long TotalMs { get; set; }
    [JsonPropertyName("formatted")] public string Formatted { get; set; } = "";
    [JsonPropertyName("pctOfMax")] public int PctOfMax { get; set; }
}

/// <summary>The active app session block.</summary>
public sealed class ScreentimeFocusDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("totalMs")] public long TotalMs { get; set; }
    [JsonPropertyName("formatted")] public string Formatted { get; set; } = "";
}

/// <summary>Top-level payload returned by the <c>screentime.today</c>
/// host action.</summary>
public sealed class ScreentimeTodayDto
{
    [JsonPropertyName("focus")] public ScreentimeFocusDto? Focus { get; set; }
    [JsonPropertyName("history")] public List<ScreentimeHistoryEntryDto> History { get; set; } = new();
    [JsonPropertyName("totalMs")] public long TotalMs { get; set; }
    [JsonPropertyName("totalFormatted")] public string TotalFormatted { get; set; } = "";
    [JsonPropertyName("maxMs")] public long MaxMs { get; set; }
    [JsonPropertyName("hasData")] public bool HasData { get; set; }
}

/// <summary>Payload returned by the <c>system.specs</c> host action: SMBIOS
/// Type 1 identity plus the pre-formatted System Specs strings. Every field
/// is a display string, empty when the platform couldn't resolve it.</summary>
public sealed class SystemInfoResponse
{
    [JsonPropertyName("manufacturer")] public string Manufacturer { get; set; } = "";
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("family")] public string Family { get; set; } = "";
    [JsonPropertyName("serial")] public string Serial { get; set; } = "";
    [JsonPropertyName("windowsProductKey")] public string WindowsProductKey { get; set; } = "";
    // True activated, false not activated; omitted from the JSON when unknown (non-Windows or the query failed).
    [JsonPropertyName("windowsActivated")] public bool? WindowsActivated { get; set; }
    [JsonPropertyName("pcName")] public string PcName { get; set; } = "";
    [JsonPropertyName("osBuild")] public string OsBuild { get; set; } = "";
    [JsonPropertyName("processor")] public string Processor { get; set; } = "";
    [JsonPropertyName("motherboard")] public string Motherboard { get; set; } = "";
    [JsonPropertyName("memory")] public string Memory { get; set; } = "";
    [JsonPropertyName("storage")] public string Storage { get; set; } = "";
    [JsonPropertyName("graphicsCard")] public string GraphicsCard { get; set; } = "";
    [JsonPropertyName("monitor")] public string Monitor { get; set; } = "";
    [JsonPropertyName("soundCard")] public string SoundCard { get; set; } = "";
    [JsonPropertyName("networkCard")] public string NetworkCard { get; set; } = "";
    // Host Nexus version (BuildInfo.Version without a leading v).
    [JsonPropertyName("nexusVersion")] public string NexusVersion { get; set; } = "";
}

/// <summary>One device row returned by the <c>devices.list</c> host action.
/// Deliberately narrower than the internal device list: only identity,
/// display name, category, presence and firmware string cross into an app.</summary>
public sealed class AppDeviceListItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("connected")] public bool Connected { get; set; }
    [JsonPropertyName("firmwareVersion")] public string FirmwareVersion { get; set; } = "";
}

/// <summary>Payload returned by the <c>devices.list</c> host action: every
/// registered device with its presence flag, so the app filters itself.</summary>
public sealed class AppDeviceListResponse
{
    [JsonPropertyName("devices")] public List<AppDeviceListItem> Devices { get; set; } = new();
}

/// <summary>One tunable value of a lighting effect, in the units setEffect takes.</summary>
public sealed class AppEffectParamDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("min")] public float Min { get; set; }
    [JsonPropertyName("max")] public float Max { get; set; }
    [JsonPropertyName("step")] public float Step { get; set; }
    [JsonPropertyName("default")] public float Default { get; set; }
}

/// <summary>One lighting effect an app can start.</summary>
public sealed class AppLightingEffectDto
{
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    /// <summary>"static" (still fills and patterns), "animate" (built-in animated) or "custom" (user-made).</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("audio")] public bool Audio { get; set; }
    /// <summary>False for a still fill or pattern: it never moves and takes no speed.</summary>
    [JsonPropertyName("animates")] public bool Animates { get; set; }
    /// <summary>Independent color slots the effect takes (a, b, c, d hue); left out when 1 (an effect colored by the global wheel alone).</summary>
    [JsonPropertyName("colors")] public int? Colors { get; set; }
    /// <summary>One line on what the effect looks like, written only where the name does not say.</summary>
    [JsonPropertyName("look")] public string? Look { get; set; }
    [JsonPropertyName("params")] public List<AppEffectParamDto> Params { get; set; } = new();
}

public sealed class AppLightingEffectsDto
{
    [JsonPropertyName("effects")] public List<AppLightingEffectDto> Effects { get; set; } = new();
}

public sealed class AppLightingPresetDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

public sealed class AppLightingPresetsDto
{
    [JsonPropertyName("presets")] public List<AppLightingPresetDto> Presets { get; set; } = new();
    [JsonPropertyName("activeId")] public string? ActiveId { get; set; }
}

/// <summary>One built-in fan profile a widget can apply.</summary>
public sealed class AppFanProfileDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
}

/// <summary>Built-in fan profiles and the one in effect.</summary>
public sealed class AppCoolingProfilesDto
{
    [JsonPropertyName("profiles")] public List<AppFanProfileDto> Profiles { get; set; } = new();
    [JsonPropertyName("active")] public string Active { get; set; } = "";
}

/// <summary>One saved cooling preset; <c>mode</c> is the built-in profile it restores.</summary>
public sealed class AppCoolingPresetDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("mode")] public string Mode { get; set; } = "";
}

public sealed class AppCoolingPresetsDto
{
    [JsonPropertyName("presets")] public List<AppCoolingPresetDto> Presets { get; set; } = new();
    [JsonPropertyName("activeId")] public string? ActiveId { get; set; }
}

/// <summary>Result of a manual fan speed write: what the hardware accepted, which can differ from what was asked.</summary>
public sealed class AppFanWriteDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("channel")] public string Channel { get; set; } = "";
    [JsonPropertyName("percent")] public int Percent { get; set; }
    [JsonPropertyName("mode")] public string Mode { get; set; } = "";
}

public sealed class AppProfileDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

/// <summary>Settings profiles and the active one.</summary>
public sealed class AppProfilesDto
{
    [JsonPropertyName("profiles")] public List<AppProfileDto> Profiles { get; set; } = new();
    [JsonPropertyName("activeId")] public string? ActiveId { get; set; }
    /// <summary>Why the last switch an app asked for failed after it was acknowledged; omitted when it worked.</summary>
    [JsonPropertyName("switchError")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SwitchError { get; set; }
}

/// <summary>One app strip of the volume mixer. The meter peak is left out: an app mixer needs levels and mute, not a meter.</summary>
public sealed class AppAudioSessionDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("volume")] public double Volume { get; set; }
    [JsonPropertyName("muted")] public bool Muted { get; set; }
    [JsonPropertyName("active")] public bool Active { get; set; }
}

public sealed class AppAudioMixerDto
{
    [JsonPropertyName("supported")] public bool Supported { get; set; }
    [JsonPropertyName("sessions")] public List<AppAudioSessionDto> Sessions { get; set; } = new();
}

public sealed class AppAudioDeviceDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("isDefault")] public bool IsDefault { get; set; }
}

public sealed class AppAudioDevicesDto
{
    [JsonPropertyName("outputs")] public List<AppAudioDeviceDto> Outputs { get; set; } = new();
    [JsonPropertyName("inputs")] public List<AppAudioDeviceDto> Inputs { get; set; } = new();
}

public sealed class AppFocusModeDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("icon")] public string Icon { get; set; } = "";
    [JsonPropertyName("builtIn")] public bool BuiltIn { get; set; }
    [JsonPropertyName("trigger")] public string Trigger { get; set; } = "";
}

/// <summary>Focus modes and the one in effect. The games that triggered a mode stay out: their names are the user's library.</summary>
public sealed class AppFocusStateDto
{
    [JsonPropertyName("activeId")] public string? ActiveId { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [JsonPropertyName("modes")] public List<AppFocusModeDto> Modes { get; set; } = new();
}

/// <summary>One lighting card as an app sees it: an opaque id in place of the hardware id.</summary>
public sealed class AppLightingDeviceDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("on")] public bool On { get; set; }
    [JsonPropertyName("brightness")] public int Brightness { get; set; }
    [JsonPropertyName("controlled")] public bool Controlled { get; set; }
}

public sealed class AppLightingDevicesDto
{
    [JsonPropertyName("devices")] public List<AppLightingDeviceDto> Devices { get; set; } = new();
}

/// <summary>The frame rate of the game in front. <c>fps</c> is absent while nothing is being measured.</summary>
public sealed class AppFpsCurrentDto
{
    [JsonPropertyName("supported")] public bool Supported { get; set; }
    [JsonPropertyName("active")] public bool Active { get; set; }
    [JsonPropertyName("fps")] public double? Fps { get; set; }
}

public sealed class AppFpsSessionDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("startedUtcMs")] public long StartedUtcMs { get; set; }
    [JsonPropertyName("endedUtcMs")] public long EndedUtcMs { get; set; }
    [JsonPropertyName("avgFps")] public double AvgFps { get; set; }
}

public sealed class AppFpsSessionsDto
{
    [JsonPropertyName("sessions")] public List<AppFpsSessionDto> Sessions { get; set; } = new();
}

/// <summary>One saved display preset of a panel, which apps call a page.</summary>
public sealed class AppPanelPageDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

public sealed class AppPanelDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("activePageId")] public string? ActivePageId { get; set; }
    [JsonPropertyName("pages")] public List<AppPanelPageDto> Pages { get; set; } = new();
}

public sealed class AppPanelPagesDto
{
    [JsonPropertyName("panels")] public List<AppPanelDto> Panels { get; set; } = new();
}

/// <summary>One Stream Deck with its page position. The id is opaque: the deck's serial stays host-side.</summary>
public sealed class AppDeckDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("connected")] public bool Connected { get; set; }
    [JsonPropertyName("page")] public int Page { get; set; }
    [JsonPropertyName("pageCount")] public int PageCount { get; set; }
}

public sealed class AppDecksDto
{
    [JsonPropertyName("decks")] public List<AppDeckDto> Decks { get; set; } = new();
}

/// <summary>Home Assistant answer for a write: the entity as Home Assistant reports it afterwards.</summary>
public sealed class AppHomeAssistantSetDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("entity")] public Nexus.Service.Integrations.HomeAssistant.HaEntityDto? Entity { get; set; }
}

/// <summary>OBS as the app sees it. Host and port stay out; <c>reason</c> says why a down connection is down.</summary>
public sealed class AppObsStatusDto
{
    [JsonPropertyName("connected")] public bool Connected { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("activeScene")] public string? ActiveScene { get; set; }
    [JsonPropertyName("scenes")] public List<string> Scenes { get; set; } = new();
    [JsonPropertyName("recording")] public bool Recording { get; set; }
    [JsonPropertyName("streaming")] public bool Streaming { get; set; }
}

public sealed class AppObsWriteDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("status")] public AppObsStatusDto? Status { get; set; }
}

/// <summary>One of the user's launcher shortcuts: the id <c>system.launchShortcut</c> takes and the name it shows. The target path stays out.</summary>
public sealed class AppShortcutDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

public sealed class AppShortcutsDto
{
    [JsonPropertyName("shortcuts")] public List<AppShortcutDto> Shortcuts { get; set; } = new();
}
