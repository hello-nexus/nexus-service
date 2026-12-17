using System.Linq;
using System.Text;
using Nexus.Service.Auth;
using Nexus.Service.Cloud;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Models;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Nexus.Service.Profiles.Sessions;
using Nexus.Service.Serialization;
using Nexus.Service.Sensors;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;

namespace Nexus.Service.Routes;

/// <summary>The write behind POST /preferences, shared with Wingman's settings tool so both land the same mutation, reconcile, broadcast and telemetry.</summary>
public static class PreferencesApplier
{
    public static void Apply(PreferencesPatch body, ProfileManager pm, MultiplexHub hub, Nexus.Service.Lifecycle.FeatureReconciler reconciler, Nexus.Service.Telemetry.ITelemetry telemetry, Nexus.Service.Lighting.Rgb.RgbBridge? bridge, Nexus.Service.Widgets.Wingman.WingmanWidgetPlacer? placer = null, Nexus.Service.Panel.DashboardLayoutRevision? revision = null)
    {
        var amdGpuLightingChanged = false;
        // Captured inside the patch, emitted after it: the current mode
        // also rides the telemetry person profile, but only a recorded
        // transition separates a deliberate switch from the v15 migration
        // that seeded every pre-existing install to "advanced".
        (string From, string To)? lightingModeChange = null;
        (string From, string To)? coolingModeChange = null;
        Nexus.Service.Models.Panel.PanelLayoutDto? dashboardBefore = null;
        Nexus.Service.Models.Panel.PanelLayoutDto? dashboardAfter = null;
        // ApplyPatch runs the mutation and the Features before/after
        // transition under the reconciler's own lock, so a concurrent
        // PATCH /preferences cannot interleave its own before-snapshot
        // or mutation with this one.
        reconciler.ApplyPatch(s =>
        {
            if (body.Theme is { } theme)
            {
                if (theme.Language is not null)    s.Theme.Language    = theme.Language;
                if (theme.ThemeMode is not null)   s.Theme.ThemeMode   = theme.ThemeMode;
                if (theme.AccentColor is not null) s.Theme.AccentColor = theme.AccentColor;
                // ResolvedThemeMode is host-owned (HostThemeSync); a client value is dropped.
                if (theme.BackgroundMode is not null) s.Theme.BackgroundMode = theme.BackgroundMode;
                if (theme.AccentSource is not null) s.Theme.AccentSource = theme.AccentSource;
                if (theme.CustomAccentColor is not null) s.Theme.CustomAccentColor = theme.CustomAccentColor;
            }
            if (body.Panel is { } panel)
            {
                if (panel.AutoLaunch.HasValue)               s.Panel.AutoLaunch            = panel.AutoLaunch.Value;
                if (panel.ReserveMonitor.HasValue)           s.Panel.ReserveMonitor        = panel.ReserveMonitor.Value;
                if (panel.AlwaysOnTop.HasValue)              s.Panel.AlwaysOnTop           = panel.AlwaysOnTop.Value;
                if (panel.ThemeSyncWithDesktop.HasValue)     s.Panel.ThemeSyncWithDesktop  = panel.ThemeSyncWithDesktop.Value;
                if (panel.ThemeMode is not null)             s.Panel.ThemeMode             = panel.ThemeMode;
                if (panel.AccentSyncWithDesktop.HasValue)    s.Panel.AccentSyncWithDesktop = panel.AccentSyncWithDesktop.Value;
                if (panel.AccentColor is not null)           s.Panel.AccentColor           = panel.AccentColor;
                if (panel.BackgroundColor is not null)       s.Panel.BackgroundColor       = panel.BackgroundColor;
                if (panel.BackgroundColorLight is not null)  s.Panel.BackgroundColorLight  = panel.BackgroundColorLight;
                if (panel.BackgroundMode is not null)        s.Panel.BackgroundMode        = panel.BackgroundMode;
                if (panel.BackgroundEffect is not null)      s.Panel.BackgroundEffect      = Nexus.Service.Lighting.SimplePatternMigration.Normalize(panel.BackgroundEffect);
                if (panel.BackgroundTemplate.HasValue)       s.Panel.BackgroundTemplate    = panel.BackgroundTemplate.Value;
                if (panel.BackgroundOpacity.HasValue)        s.Panel.BackgroundOpacity     = panel.BackgroundOpacity.Value;
                if (panel.PanelOpacity.HasValue)             s.Panel.PanelOpacity          = Math.Clamp(panel.PanelOpacity.Value, 0.0, 1.0);
                if (panel.WidgetOpacity.HasValue)            s.Panel.WidgetOpacity         = panel.WidgetOpacity.Value;
                if (panel.WidgetLabels.HasValue)             s.Panel.WidgetLabels          = panel.WidgetLabels.Value;
                if (panel.DashboardLayout is not null)
                {
                    placer?.KeepRecent(panel.DashboardLayout, body.DashboardBaseRevision, s.Panel.DashboardLayout);
                    dashboardBefore = s.Panel.DashboardLayout;
                    dashboardAfter = panel.DashboardLayout;
                    s.Panel.DashboardLayout = panel.DashboardLayout;
                    revision?.Bump();
                }
                if (panel.DashboardGaugeGradient is not null) s.Panel.DashboardGaugeGradient = panel.DashboardGaugeGradient;
            }
            if (body.Monitoring is { } monitoring)
            {
                if (monitoring.ShowMacStatusBarIcon.HasValue) s.Monitoring.ShowMacStatusBarIcon = monitoring.ShowMacStatusBarIcon.Value;
                if (monitoring.ShowWindowsTrayIcon.HasValue)  s.Monitoring.ShowWindowsTrayIcon  = monitoring.ShowWindowsTrayIcon.Value;
                if (monitoring.DetailedCollapsed is not null) s.Monitoring.DetailedCollapsed   = monitoring.DetailedCollapsed;
                if (monitoring.EventsEnabled.HasValue)        s.Monitoring.EventsEnabled        = monitoring.EventsEnabled.Value;
                if (monitoring.FpsOverlayEnabled.HasValue)    s.Monitoring.FpsOverlayEnabled    = monitoring.FpsOverlayEnabled.Value;
                if (monitoring.EventKindsHidden is not null)  s.Monitoring.EventKindsHidden     = monitoring.EventKindsHidden;
                if (monitoring.SmartPollSeconds is not null)  s.Monitoring.SmartPollSeconds     = SmartPollPolicy.Sanitize(monitoring.SmartPollSeconds);
                if (monitoring.SmartPollDefaultSeconds.HasValue)
                    s.Monitoring.SmartPollDefaultSeconds = SmartPollPolicy.ClampSeconds(monitoring.SmartPollDefaultSeconds.Value);
                if (monitoring.SmartPollPerDrive.HasValue) s.Monitoring.SmartPollPerDrive = monitoring.SmartPollPerDrive.Value;
                if (monitoring.LiveDriveActivity.HasValue) s.Monitoring.LiveDriveActivity = monitoring.LiveDriveActivity.Value;
                if (monitoring.HistoryRetentionDays.HasValue)
                    s.Monitoring.HistoryRetentionDays = Nexus.Service.Monitoring.History.MetricsHistory.NormalizeRetentionDays(monitoring.HistoryRetentionDays.Value);
            }
            if (body.Cooling is { } cooling)
            {
                if (cooling.FanChannelOrder is not null) s.Cooling.FanChannelOrder = cooling.FanChannelOrder;
                // Empty string is a meaningful "clear back to auto" value, distinct
                // from null which means "client didn't send this field".
                if (cooling.PreferredCpuTempSensorId is not null)
                    s.Cooling.PreferredCpuTempSensorId = cooling.PreferredCpuTempSensorId.Length == 0 ? null : cooling.PreferredCpuTempSensorId;
                if (cooling.PreferredGpuTempSensorId is not null)
                    s.Cooling.PreferredGpuTempSensorId = cooling.PreferredGpuTempSensorId.Length == 0 ? null : cooling.PreferredGpuTempSensorId;
                if (cooling.PreferredGpuId is not null)
                    s.Cooling.PreferredGpuId = cooling.PreferredGpuId.Length == 0 ? null : cooling.PreferredGpuId;
            }
            if (body.Ui is { } ui)
            {
                if (ui.ShowConflictAlerts.HasValue) s.Ui.ShowConflictAlerts = ui.ShowConflictAlerts.Value;
                if (ui.AutoKillConflictsAtStartup.HasValue) s.Ui.AutoKillConflictsAtStartup = ui.AutoKillConflictsAtStartup.Value;
                if (ui.NotifyConflictLaunches.HasValue) s.Ui.NotifyConflictLaunches = ui.NotifyConflictLaunches.Value;
                if (ui.EndConflictsOnLaunch.HasValue) s.Ui.EndConflictsOnLaunch = ui.EndConflictsOnLaunch.Value;
                if (ui.OemAppSeeded.HasValue) s.Ui.OemAppSeeded = ui.OemAppSeeded.Value;
                if (ui.PinnedSidebarApps is not null) s.Ui.PinnedSidebarApps = ui.PinnedSidebarApps;
                if (ui.SidebarAppOrder is not null) s.Ui.SidebarAppOrder = ui.SidebarAppOrder;
                if (ui.RecentWidgets is not null)
                {
                    s.Ui.RecentWidgets = ui.RecentWidgets.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.Ordinal).Take(UiSettings.MaxRecentWidgets).ToList();
                }
                if (ui.SidebarCollapsed.HasValue) s.Ui.SidebarCollapsed = ui.SidebarCollapsed.Value;
                if (ui.DashboardAutoArrange.HasValue) s.Ui.DashboardAutoArrange = ui.DashboardAutoArrange.Value;
                if (ui.ShowUncontrolledDevices.HasValue) s.Ui.ShowUncontrolledDevices = ui.ShowUncontrolledDevices.Value;
                if (ui.ShowUncontrolledLightingDevices.HasValue) s.Ui.ShowUncontrolledLightingDevices = ui.ShowUncontrolledLightingDevices.Value;
                if (ui.ShowUncontrolledCoolingDevices.HasValue) s.Ui.ShowUncontrolledCoolingDevices = ui.ShowUncontrolledCoolingDevices.Value;
                if (ui.LightingView3d.HasValue) s.Ui.LightingView3d = ui.LightingView3d.Value;
                if (ui.CoolingView3d.HasValue) s.Ui.CoolingView3d = ui.CoolingView3d.Value;
                if (ui.CoolingCollisionShapes.HasValue) s.Ui.CoolingCollisionShapes = ui.CoolingCollisionShapes.Value;
                if (ui.CoolingFlowMode is "both" or "case" or "airflow")
                {
                    s.Ui.CoolingFlowMode = ui.CoolingFlowMode;
                }
                if (ui.HiddenSidebarDevices is not null)
                {
                    s.Ui.HiddenSidebarDevices = ui.HiddenSidebarDevices
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                }
                if (ui.RecentStaticColors is not null) s.Ui.RecentStaticColors = UiRecents.SanitizeColors(ui.RecentStaticColors);
                if (ui.RecentAnimations is not null) s.Ui.RecentAnimations = UiRecents.SanitizeKeys(ui.RecentAnimations.Select(Nexus.Service.Lighting.SimplePatternMigration.Normalize));
                if (ui.LightingDashboardMode is "simple" or "advanced")
                {
                    if (!string.Equals(s.Ui.LightingDashboardMode, ui.LightingDashboardMode, StringComparison.Ordinal))
                        lightingModeChange = (s.Ui.LightingDashboardMode, ui.LightingDashboardMode);
                    s.Ui.LightingDashboardMode = ui.LightingDashboardMode;
                }
                if (ui.CoolingDashboardMode is "simple" or "advanced")
                {
                    if (!string.Equals(s.Ui.CoolingDashboardMode, ui.CoolingDashboardMode, StringComparison.Ordinal))
                        coolingModeChange = (s.Ui.CoolingDashboardMode, ui.CoolingDashboardMode);
                    s.Ui.CoolingDashboardMode = ui.CoolingDashboardMode;
                }
            }
            if (body.Units is { } units)
            {
                if (units.MonitoringTempUnit is { } v1) s.Units.MonitoringTempUnit = v1;
                if (units.TimeFormat is { } v2) s.Units.TimeFormat = v2;
                if (units.NumberFormat is { } v3) s.Units.NumberFormat = v3;
                if (units.DateFormat is { } v4) s.Units.DateFormat = v4;
                if (units.MonitoringWholeNumbers is { } v5) s.Units.MonitoringWholeNumbers = v5;
            }
            if (body.Update is { } update)
            {
                if (update.UpdateMode is "notify" or "download" or "always") s.Update.UpdateMode = update.UpdateMode;
                if (Nexus.Service.Update.UpdateService.IsValidChannel(update.UpdateChannel)) s.Update.UpdateChannel = update.UpdateChannel!;
                if (update.LastDismissedUpdateVersion is not null) s.Update.LastDismissedUpdateVersion = update.LastDismissedUpdateVersion;
            }
            // Read once at service start; a change takes effect next boot.
            if (body.StartupDelaySeconds is { } startupDelay)
            {
                s.StartupDelaySeconds = Math.Clamp(startupDelay, 0, Nexus.Service.Lifecycle.StartupDelayGate.MaxSeconds);
            }
            // Read once at service start; a change takes effect next boot.
            if (body.DisableGpuMonitoring is { } disableGpu)
            {
                s.DisableGpuMonitoring = disableGpu;
            }
            if (body.ReadRamTemperatures is { } readRam)
            {
                s.ReadRamTemperatures = readRam;
            }
            if (body.PowerMonitorsEnabled is { } powerMonitors)
            {
                s.PowerMonitorsEnabled = powerMonitors;
            }
            if (body.AmdGpuLighting is { } amdGpu && OperatingSystem.IsLinux() && amdGpu != s.AmdGpuLighting)
            {
                s.AmdGpuLighting = amdGpu;
                amdGpuLightingChanged = true;
            }
            if (body.Features is { } features)
            {
                if (features.Lighting.HasValue) s.Features.Lighting = features.Lighting.Value;
                if (features.Cooling.HasValue) s.Features.Cooling = features.Cooling.Value;
                if (features.Monitoring.HasValue) s.Features.Monitoring = features.Monitoring.Value;
                if (features.Diagnostics.HasValue) s.Features.Diagnostics = features.Diagnostics.Value;
            }
            if (body.Diagnostics is { } diagnostics)
            {
                // Thresholds and the GPU, storage and cooling toggles are retired: older clients may still send them, so they are accepted and dropped.
                if (diagnostics.WarningLingerMinutes.HasValue)
                    s.Diagnostics.WarningLingerMinutes = Math.Max(0, diagnostics.WarningLingerMinutes.Value);
                if (diagnostics.Notifications is { } notifications)
                {
                    if (notifications.Enabled.HasValue)        s.Diagnostics.Notifications.Enabled        = notifications.Enabled.Value;
                    if (notifications.HighTemp.HasValue)       s.Diagnostics.Notifications.HighTemp       = notifications.HighTemp.Value;
                    if (notifications.StorageHealth.HasValue)  s.Diagnostics.Notifications.StorageHealth  = notifications.StorageHealth.Value;
                    if (notifications.Cooling.HasValue)        s.Diagnostics.Notifications.Cooling        = notifications.Cooling.Value;
                    if (notifications.MemoryTest.HasValue)     s.Diagnostics.Notifications.MemoryTest     = notifications.MemoryTest.Value;
                    if (notifications.SystemDevices.HasValue)  s.Diagnostics.Notifications.SystemDevices  = notifications.SystemDevices.Value;
                    if (notifications.GpuThrottle.HasValue)    s.Diagnostics.Notifications.GpuThrottle    = notifications.GpuThrottle.Value;
                    if (notifications.CooldownMinutes.HasValue)
                        s.Diagnostics.Notifications.CooldownMinutes = Math.Max(0, notifications.CooldownMinutes.Value);
                }
                if (diagnostics.Components is { } components)
                {
                    if (components.Cpu.HasValue)     s.Diagnostics.Components.Cpu     = components.Cpu.Value;
                    if (components.Ram.HasValue)     s.Diagnostics.Components.Ram     = components.Ram.Value;
                    if (components.System.HasValue)  s.Diagnostics.Components.System  = components.System.Value;
                }
                if (diagnostics.IgnoredComponents is { } ignored)
                {
                    s.Diagnostics.IgnoredComponents = ignored
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Select(id => id.Trim())
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                }
            }
        }, lightingPatchValue: body.Features?.Lighting);
        if (lightingModeChange is { } lm)
        {
            telemetry.Capture(Nexus.Service.Telemetry.TelemetryEvents.DashboardModeChanged,
                ("surface", "lighting"), ("from", lm.From), ("to", lm.To));
        }
        if (coolingModeChange is { } cm)
        {
            telemetry.Capture(Nexus.Service.Telemetry.TelemetryEvents.DashboardModeChanged,
                ("surface", "cooling"), ("from", cm.From), ("to", cm.To));
        }
        pm.MarkDirty();
        PanelTopics.BroadcastPrefs(hub);
        if (amdGpuLightingChanged)
        {
            bridge?.OnAmdGpuLightingChanged();
        }
        if (dashboardAfter is not null)
            Nexus.Service.Telemetry.AppLifecycleTelemetry.LayoutChanged(telemetry, dashboardBefore, dashboardAfter, "desktop");
    }
}
