using System.Collections.Generic;
using Nexus.Service.Diagnostics.Temperature;
using Nexus.Service.Models.Panel;

namespace Nexus.Service.Persistence;

// Shared POCOs used by both install-defaults (the seed table) and the live
// NexusSettings document. install-defaults populates the cosmetic + seed fields
// and leaves runtime-only fields (DashboardLayout, DashboardGaugeGradient,
// OverlayLayout, DetailedCollapsed) null; the live profile populates runtime-only fields and
// usually leaves Layouts null because the install-defaults table remains the
// source of truth for seeding new device records.

public sealed class ThemeSettings
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>All members are strings, so a shallow copy is a full copy.</summary>
    public ThemeSettings Copy() => (ThemeSettings)MemberwiseClone();

    public string Language { get; set; } = "en";
    public string ThemeMode { get; set; } = "system";
    public string AccentColor { get; set; } = "#2563eb";
    // The host OS light/dark theme ("dark"/"light"). Written only by the service
    // (HostThemeSync), never by clients or profile loads, so remote panels in sync
    // mode follow the desktop OS rather than their own device. Empty = no host
    // source; panels fall back to their local media query.
    public string ResolvedThemeMode { get; set; } = "";
    // Dashboard window backdrop ("glass"/"gradient"/"flat") and accent policy
    // ("system" follows the OS accent, "custom" uses AccentColor). Formerly
    // client-only (per-browser localStorage), which diverged across window
    // contexts (embedded WebView2 vs a --app temp profile). Empty = unset: a
    // client that has never written them keeps its own default and seeds the
    // server once, so an upgrade doesn't clobber an existing choice.
    public string BackgroundMode { get; set; } = "";
    public string AccentSource { get; set; } = "";
    // Kept apart from AccentColor so the palette's custom slot still shows this
    // colour after a preset is chosen. Empty = the slot has never been used.
    public string CustomAccentColor { get; set; } = "";
}

public sealed class MonitoringSettings
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    internal MonitoringSettings ShallowClone() => (MonitoringSettings)MemberwiseClone();

    /// <summary>Takes the machine-level fields (tray and status icon toggles, SMART polling, live drive activity) from <paramref name="machine"/>; the rest is per-profile view state.</summary>
    internal MonitoringSettings WithMachineFieldsFrom(MonitoringSettings machine)
    {
        ShowMacStatusBarIcon = machine.ShowMacStatusBarIcon;
        ShowWindowsTrayIcon = machine.ShowWindowsTrayIcon;
        SmartPollSeconds = machine.SmartPollSeconds;
        SmartPollDefaultSeconds = machine.SmartPollDefaultSeconds;
        SmartPollPerDrive = machine.SmartPollPerDrive;
        LiveDriveActivity = machine.LiveDriveActivity;
        return this;
    }

    public bool ShowMacStatusBarIcon { get; set; } = true;
    public bool ShowWindowsTrayIcon { get; set; } = true;
    /// <summary>IDs of sections collapsed on the Monitoring "Detailed" tab. Empty list = every section expanded. The SPA writes the full list on every toggle so the persisted state matches the current UI exactly.</summary>
    public List<string> DetailedCollapsed { get; set; } = new();
    /// <summary>Global on/off for the monitoring timeline event overlay.</summary>
    public bool EventsEnabled { get; set; } = true;
    /// <summary>Global on/off for the FPS overlay on the monitoring chart.</summary>
    public bool FpsOverlayEnabled { get; set; } = true;
    /// <summary>Event kinds the user has hidden. Unknown/new kinds default to visible.</summary>
    public List<string> EventKindsHidden { get; set; } = new();
    /// <summary>Seconds between SMART reads per drive, keyed by LHM hardware identifier ("/nvme/0"). 0 = never read. A drive with no entry uses SmartPollDefaultSeconds.</summary>
    public Dictionary<string, int> SmartPollSeconds { get; set; } = new();
    /// <summary>Seconds between SMART reads applied to every drive while SmartPollPerDrive is false.</summary>
    public int SmartPollDefaultSeconds { get; set; } = MonitoringSettings.DefaultSmartPollSeconds;
    /// <summary>False: SmartPollDefaultSeconds governs every drive. True: each drive uses its own SmartPollSeconds entry, falling back to its media type's default.</summary>
    public bool SmartPollPerDrive { get; set; }
    /// <summary>True (default): drive throughput and free space refresh every hardware walk, which touches every drive. False: drives are touched only when a SMART read is due per the SmartPoll settings, so an idle drive can sleep.</summary>
    public bool LiveDriveActivity { get; set; } = true;

    public const int DefaultSmartPollSeconds = 30;
}

public sealed class PanelSettings
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Runtime visibility of the Y70 panel kiosk. When true, the
    /// nexus-overlay sidecar opens the kiosk window (and auto-relaunches when
    /// the Y70 reconnects). Default on. Surfaced as "Show Panel" in the UI.</summary>
    public bool AutoLaunch { get; set; } = true;
    /// <summary>When true, the overlay keeps the Y70 panel monitor exclusive to
    /// the kiosk - foreign windows that land on it are relocated back to a
    /// normal monitor. Default on. Surfaced as "Keep panel clear of other
    /// windows" under Panel settings.</summary>
    public bool ReserveMonitor { get; set; } = true;
    /// <summary>False drops the Y70 kiosk out of the topmost band so other windows can cover it. Default on.</summary>
    public bool AlwaysOnTop { get; set; } = true;
    public bool ThemeSyncWithDesktop { get; set; } = true;
    public string ThemeMode { get; set; } = "system";
    public bool AccentSyncWithDesktop { get; set; } = true;
    public string? AccentColor { get; set; }
    public string? BackgroundColor { get; set; }
    public string? BackgroundColorLight { get; set; }
    public string BackgroundMode { get; set; } = "solid";
    public string BackgroundEffect { get; set; } = "plasma";
    public int BackgroundTemplate { get; set; }
    public double BackgroundOpacity { get; set; } = 1.0;
    /// <summary>Opacity of the entire panel surface itself (0 = fully transparent,
    /// desktop wallpaper visible through the kiosk; 1 = fully opaque). Distinct
    /// from BackgroundOpacity which is the dim of the background effect over the
    /// panel's widgets. Surfaced as "Panel Opacity" on monitor-style panels only.</summary>
    public double PanelOpacity { get; set; } = 1.0;
    public double WidgetOpacity { get; set; } = 1.0;
    public bool WidgetLabels { get; set; } = false;
    /// <summary>Layout seeds for new device records + first-time desktop dashboard. Populated in install-defaults; null in the live profile (the embedded install-defaults table remains the source of truth for seeding new device records).</summary>
    public PanelLayoutsDefaults? Layouts { get; set; }
    /// <summary>Active desktop dashboard layout (profile-scoped). Null in install-defaults; null in the live profile means "seed from Layouts.Desktop on first load".</summary>
    public PanelLayoutDto? DashboardLayout { get; set; }
    /// <summary>Named dashboard layouts (profile-scoped). Null = never seeded; see <see cref="Nexus.Service.Panel.DashboardPresets"/>.</summary>
    public List<DashboardPreset>? DashboardPresets { get; set; }
    public string? DashboardActivePresetId { get; set; }
    /// <summary>The desktop dashboard's gauge colour stops (profile-scoped); null = the client default. Device panels keep theirs on the device record.</summary>
    public List<PanelGaugeGradientStop>? DashboardGaugeGradient { get; set; }
}

/// <summary>
/// The retired desktop overlay's persisted block. Read only by
/// <see cref="Nexus.Service.Panel.DesktopWidgetsMigration"/>, which hands the widgets to a panel record and
/// then clears every legacy field, so a migrated settings file carries only the markers. The legacy fields
/// are nullable so a cleared block writes nothing; null reads as the old default.
/// </summary>
public sealed class LegacyOverlaySettings
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool? Enabled { get; set; }
    public bool? AlwaysOnTop { get; set; }
    public int? Scale { get; set; }
    public double? Opacity { get; set; }
    public int? Monitor { get; set; }
    public List<LegacyOverlayWidget>? Layout { get; set; }
    /// <summary>The widgets were handed to a panel record (or there were none). Per profile; marks the block done.</summary>
    public bool MigratedToPanels { get; set; }
    /// <summary>The record that received the widgets; null when nothing was handed over.</summary>
    public string? MigratedRecordId { get; set; }
    /// <summary>Accumulated ms the legacy monitor index has been missing from the host's monitor map; cleared once it resolves or the widgets migrate.</summary>
    public long? MonitorMissingForMs { get; set; }

    /// <summary>True while the block still holds widgets to migrate.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasWidgets => Layout is { Count: > 0 };

    /// <summary>Drops every legacy field, leaving the markers.</summary>
    public void ClearLegacy()
    {
        Enabled = null;
        AlwaysOnTop = null;
        Scale = null;
        Opacity = null;
        Monitor = null;
        Layout = null;
    }
}

// Layout seed types - used by install-defaults to define starter widget sets
// per surface. Live PanelDeviceRecord.Layout and PanelSettings.DashboardLayout
// use the richer PanelLayoutDto with ids + per-instance widget config.

public sealed class PanelLayoutsDefaults
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public PanelLayoutDefault Desktop { get; set; } = new();
    public PanelLayoutDefault Y70 { get; set; } = new();
    public PanelLayoutDefault Phone { get; set; } = new();
    public PanelLayoutDefault Q60 { get; set; } = new();
    /// <summary>A monitor-surface panel on a 4:1 strip (Universal Screen 8.8), where the desktop seed fills a quarter.</summary>
    public PanelLayoutDefault Strip { get; set; } = new();
}

public sealed class PanelLayoutDefault
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int LayoutSchemaVersion { get; set; } = 2;
    public string Surface { get; set; } = "";
    public List<PanelLayoutWidget> Widgets { get; set; } = new();
}

public sealed class PanelLayoutWidget
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Type { get; set; } = "";
    public string Size { get; set; } = "";
    public int Col { get; set; }
    public int Row { get; set; }
    /// <summary>Optional per-instance seed config copied verbatim into the new widget instance when this seed is materialized. Same shape as <see cref="PanelWidgetDto.Config"/>: keys are widget-defined; values are raw JSON.</summary>
    public Dictionary<string, System.Text.Json.JsonElement>? Config { get; set; }
}

// GET /preferences response. Mirrors PreferencesPatch shape so the SPA reads
// and writes through the same nested keys. CoolingPrefs is a slim projection
// of CoolingSettings (only the prefs surface - the full cooling view has its
// own endpoints).
public sealed class Preferences
{
    public ThemeSettings Theme { get; set; } = new();
    public PanelSettings Panel { get; set; } = new();
    public MonitoringSettings Monitoring { get; set; } = new();
    public CoolingPrefs Cooling { get; set; } = new();
    public UiSettings Ui { get; set; } = new();
    public UnitsSettings Units { get; set; } = new();
    public UpdatePrefs Update { get; set; } = new();
    public DiagnosticsSettings Diagnostics { get; set; } = new();
    public int StartupDelaySeconds { get; set; }
    public bool DisableGpuMonitoring { get; set; }
    public bool ReadRamTemperatures { get; set; } = true;
    public bool PowerMonitorsEnabled { get; set; } = true;
    public bool AmdGpuLighting { get; set; }
    /// <summary>Read-only: true on Linux, where <see cref="AmdGpuLighting"/> has an effect. Ignored on write.</summary>
    public bool AmdGpuLightingApplicable { get; set; }
    public FeaturesSettings Features { get; set; } = new();
}

public sealed class CoolingPrefs
{
    public List<string>? FanChannelOrder { get; set; }
    public string? PreferredCpuTempSensorId { get; set; }
    public string? PreferredGpuTempSensorId { get; set; }
    /// <summary>Primary GPU (by model name) for monitoring/sensor display. null = auto.</summary>
    public string? PreferredGpuId { get; set; }
}

/// <summary>Per-kind temperature ceiling in Celsius. Defaults come from
/// <see cref="TemperatureInsights"/>'s threshold constants, the same values the
/// graph-history episode shading uses; keep them the single source.</summary>
public sealed class DiagnosticsThresholds
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public double CpuC { get; set; } = TemperatureInsights.CpuThresholdC;
    public double GpuC { get; set; } = TemperatureInsights.GpuThresholdC;
    public double StorageC { get; set; } = TemperatureInsights.StorageThresholdC;
    public double RamC { get; set; } = TemperatureInsights.RamThresholdC;
}

public sealed class DiagnosticsThresholdsPatch
{
    public double? CpuC { get; set; }
    public double? GpuC { get; set; }
    public double? StorageC { get; set; }
    public double? RamC { get; set; }
}

/// <summary>Master + per-category native-notification toggles for diagnostics
/// alerts, plus the minimum gap between repeat alerts for the same
/// component. DiagnosticsAlertService only raises
/// a native notification when Enabled and the reason's own category are
/// both true.</summary>
public sealed class DiagnosticsNotifications
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    // On for a new install. JsonConfigStore forces it off for any stored file that lacks the key (older builds defaulted it off).
    public bool Enabled { get; set; } = true;
    public bool HighTemp { get; set; } = true;
    public bool StorageHealth { get; set; } = true;
    public bool Cooling { get; set; } = true;
    public bool MemoryTest { get; set; } = true;
    public bool SystemDevices { get; set; } = true;
    public bool GpuThrottle { get; set; } = true;
    public int CooldownMinutes { get; set; } = 60;
    /// <summary>Retired: sensor alerts follow <see cref="Enabled"/> and <see cref="CooldownMinutes"/>. Kept, frozen, for downgrade; never read.</summary>
    public bool SensorAlerts { get; set; } = true;
    /// <summary>Retired with <see cref="SensorAlerts"/>: frozen for downgrade, never read.</summary>
    public int SensorCooldownMinutes { get; set; } = 60;
}

public sealed class DiagnosticsNotificationsPatch
{
    public bool? Enabled { get; set; }
    public bool? HighTemp { get; set; }
    public bool? StorageHealth { get; set; }
    public bool? Cooling { get; set; }
    public bool? MemoryTest { get; set; }
    public bool? SystemDevices { get; set; }
    public bool? GpuThrottle { get; set; }
    public int? CooldownMinutes { get; set; }
    public bool? SensorAlerts { get; set; }
    public int? SensorCooldownMinutes { get; set; }
}

/// <summary>Per-area enable flag for diagnostics health status + alerts. A
/// disabled area is excluded from GET /diagnostics/health aggregation and
/// never produces a notification.</summary>
public sealed class DiagnosticsComponents
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Cpu { get; set; } = true;
    public bool Gpu { get; set; } = true;
    public bool Storage { get; set; } = true;
    public bool Ram { get; set; } = true;
    public bool Cooling { get; set; } = true;
    public bool System { get; set; } = true;
}

public sealed class DiagnosticsComponentsPatch
{
    public bool? Cpu { get; set; }
    public bool? Gpu { get; set; }
    public bool? Storage { get; set; }
    public bool? Ram { get; set; }
    public bool? Cooling { get; set; }
    public bool? System { get; set; }
}

public sealed class DiagnosticsSettings
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public DiagnosticsThresholds Thresholds { get; set; } = new();
    /// <summary>Retired: the built-in sensor rules replaced it. Kept, frozen, so a downgrade
    /// still finds the value the user had.</summary>
    public int WarningLingerMinutes { get; set; }
    public DiagnosticsNotifications Notifications { get; set; } = new();
    public DiagnosticsComponents Components { get; set; } = new();
    /// <summary>Health component ids (the HealthComponent.Id values, e.g.
    /// "storage:&lt;serial&gt;", "cooling:&lt;deviceId&gt;") the user
    /// chose to ignore. An ignored component is dropped from GET
    /// /diagnostics/health, so it never colours the overall status, the panel
    /// widget or a notification; its own tab still lists the device.</summary>
    public List<string> IgnoredComponents { get; set; } = new();
    /// <summary>User sensor threshold rules, machine-wide. Capped at <see cref="Nexus.Service.Diagnostics.Alerts.SensorAlertRules.MaxRules"/> by the routes.</summary>
    public List<SensorAlertRule> SensorAlerts { get; set; } = new();
    /// <summary>Generation of the built-in sensor rules; below the per-device generation, the legacy per-kind templates are still to be seeded from the old fields.</summary>
    public int BuiltInSensorsVersion { get; set; }
    /// <summary>Generation of the health-check switches; past the first step the retired GPU, storage and cooling toggles are folded into the per-drive ignore list and the per-fan Watchlist entries, and past the second the per-GPU ignore entries are gone.</summary>
    public int HealthChecksVersion { get; set; }
    /// <summary>Set by the migration when the cooling toggle was off: every fan channel known at first sight is added to the ignore list, then this clears.</summary>
    public bool PendingFansOff { get; set; }
    /// <summary>Set by the migration when the storage toggle was off: every drive known at first sight is added to the ignore list, then this clears.</summary>
    public bool PendingDrivesOff { get; set; }
}

public sealed class DiagnosticsSettingsPatch
{
    public DiagnosticsThresholdsPatch? Thresholds { get; set; }
    public int? WarningLingerMinutes { get; set; }
    public DiagnosticsNotificationsPatch? Notifications { get; set; }
    public DiagnosticsComponentsPatch? Components { get; set; }
    /// <summary>Replaces the whole list when present.</summary>
    public List<string>? IgnoredComponents { get; set; }
}

// PATCH wrappers. POST /preferences accepts PreferencesPatch with optional
// per-domain sub-patches; each sub-patch's fields are nullable so the handler
// can distinguish "client left this out" from "client explicitly sent value".

public sealed class PreferencesPatch
{
    public ThemeSettingsPatch? Theme { get; set; }
    public PanelSettingsPatch? Panel { get; set; }
    public MonitoringSettingsPatch? Monitoring { get; set; }
    public CoolingPrefsPatch? Cooling { get; set; }
    public UiSettingsPatch? Ui { get; set; }
    public UnitsSettingsPatch? Units { get; set; }
    public UpdatePrefsPatch? Update { get; set; }
    public DiagnosticsSettingsPatch? Diagnostics { get; set; }
    public int? StartupDelaySeconds { get; set; }
    public bool? DisableGpuMonitoring { get; set; }
    public bool? ReadRamTemperatures { get; set; }
    public bool? PowerMonitorsEnabled { get; set; }
    public bool? AmdGpuLighting { get; set; }
    public FeaturesSettingsPatch? Features { get; set; }
}

public sealed class FeaturesSettingsPatch
{
    public bool? Lighting { get; set; }
    public bool? Cooling { get; set; }
    public bool? Monitoring { get; set; }
    public bool? Diagnostics { get; set; }
}

public sealed class ThemeSettingsPatch
{
    public string? Language { get; set; }
    public string? ThemeMode { get; set; }
    public string? AccentColor { get; set; }
    public string? ResolvedThemeMode { get; set; }
    public string? BackgroundMode { get; set; }
    public string? AccentSource { get; set; }
    public string? CustomAccentColor { get; set; }
}

public sealed class PanelSettingsPatch
{
    public bool? AutoLaunch { get; set; }
    public bool? ReserveMonitor { get; set; }
    public bool? AlwaysOnTop { get; set; }
    public bool? ThemeSyncWithDesktop { get; set; }
    public string? ThemeMode { get; set; }
    public bool? AccentSyncWithDesktop { get; set; }
    public string? AccentColor { get; set; }
    public string? BackgroundColor { get; set; }
    public string? BackgroundColorLight { get; set; }
    public string? BackgroundMode { get; set; }
    public string? BackgroundEffect { get; set; }
    public int? BackgroundTemplate { get; set; }
    public double? BackgroundOpacity { get; set; }
    public double? PanelOpacity { get; set; }
    public double? WidgetOpacity { get; set; }
    public bool? WidgetLabels { get; set; }
    public PanelLayoutDto? DashboardLayout { get; set; }
    public List<PanelGaugeGradientStop>? DashboardGaugeGradient { get; set; }
}

public sealed class MonitoringSettingsPatch
{
    public bool? ShowMacStatusBarIcon { get; set; }
    public bool? ShowWindowsTrayIcon { get; set; }
    public List<string>? DetailedCollapsed { get; set; }
    public bool? EventsEnabled { get; set; }
    public bool? FpsOverlayEnabled { get; set; }
    public List<string>? EventKindsHidden { get; set; }
    public Dictionary<string, int>? SmartPollSeconds { get; set; }
    public int? SmartPollDefaultSeconds { get; set; }
    public bool? SmartPollPerDrive { get; set; }
    public bool? LiveDriveActivity { get; set; }
}

public sealed class UpdatePrefs
{
    public string UpdateMode { get; set; } = "always";
    public string UpdateChannel { get; set; } = "production";
    public string LastDismissedUpdateVersion { get; set; } = "";
    public string LastRunVersion { get; set; } = "";
}

public sealed class UpdatePrefsPatch
{
    public string? UpdateMode { get; set; }
    public string? UpdateChannel { get; set; }
    public string? LastDismissedUpdateVersion { get; set; }
    public string? LastRunVersion { get; set; }
}

public sealed class CoolingPrefsPatch
{
    public List<string>? FanChannelOrder { get; set; }
    // The two sensor-id fields reuse `string?` for both "field omitted" and
    // "reset to auto" - null on the wire means the client did not send it
    // (handler preserves the stored value); an empty string means the user
    // explicitly cleared their pinned choice (handler stores null). Do not
    // collapse these into a single semantic without updating ProfileRoutes.
    public string? PreferredCpuTempSensorId { get; set; }
    public string? PreferredGpuTempSensorId { get; set; }
    // Same omitted-vs-reset semantics as the temp sensor fields above: null =
    // not sent (preserve stored), empty string = reset to auto (store null).
    public string? PreferredGpuId { get; set; }
}
