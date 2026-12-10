using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Lifecycle;
using Nexus.Service.Localization;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Diagnostics;

/// <summary>Native-notification request for a diagnostics component that
/// needs attention. Consumed the same way as
/// <see cref="Nexus.Service.Transfer.TransferAttentionNotice"/>: platform
/// bootstraps subscribe and surface a tray balloon / native banner.</summary>
/// <summary>ActionId names the countdown a Cancel button on the notice applies to. Kind is the component kind ("storage", "gpu", "memory", "system", "cooling") or "thermalGuard" for a thermal guard trip, which is also the diagnostics tab slug the alert deep-links to. Urgent notices pass a focus-mode hold in <see cref="Nexus.Service.Notifications.NotificationGate"/> and wait only for onboarding. Severity ("watch" or "act") picks the toast icon, null keeps the plain info icon.</summary>
public sealed record DiagnosticsAlertNotice(string Title, string Text, string Kind, long? ActionId = null, bool Urgent = false, string? Severity = null);

/// <summary>
/// Polls <see cref="DiagnosticsHealthModel"/> every 5 minutes (first check 2
/// minutes after start) and logs one warning line per "act" component, the
/// first time its id is seen this service run. A component id is never
/// re-alerted within the same run, even if it clears and re-triggers.
///
/// Separately, raises <see cref="AlertNeedsAttention"/> for a native
/// notification per component whose mapped category is enabled under
/// <see cref="DiagnosticsSettings.Notifications"/>, gated by the master
/// enable + that category's toggle and rate-limited to one notification per
/// <see cref="DiagnosticsNotifications.CooldownMinutes"/> for the same
/// component id. Both watch and act severities can notify; only the log line
/// above is act-only and per-run.
/// </summary>
public sealed class DiagnosticsAlertService : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);

    private readonly DiagnosticsHealthModel _health;
    private readonly IConfigStore _store;
    private readonly HashSet<string> _alerted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _lastNotifiedUtc = new(StringComparer.Ordinal);
    private readonly FeatureGates _gates;
    private readonly TimeProvider _time;

    // An urgent notice must not sit out the full user cooldown after one earlier toast: a limit that keeps being crossed would otherwise stay silent for the whole window.
    private static readonly TimeSpan UrgentCooldown = TimeSpan.FromMinutes(5);

    /// <summary>Raised when a component needs attention and the user's
    /// notification settings allow it. Platform bootstraps subscribe to
    /// surface a native notification (Windows tray balloon, macOS banner,
    /// Linux notify-send).</summary>
    public event Action<DiagnosticsAlertNotice>? AlertNeedsAttention;

    public DiagnosticsAlertService(DiagnosticsHealthModel health, IConfigStore store, FeatureGates? gates = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _health = health;
        _store = store;
        _gates = gates ?? FeatureGates.AllEnabled;
    }

    /// <summary>Raises a notice outside the health poll (the thermal guard trip), still honoring the master notifications switch unless <paramref name="ignoreMaster"/> (a shutdown countdown the user opted into must always show).</summary>
    public void Raise(DiagnosticsAlertNotice notice, bool ignoreMaster = false)
    {
        if (!ignoreMaster && !_store.Load().Diagnostics.Notifications.Enabled)
        {
            return;
        }
        try
        {
            AlertNeedsAttention?.Invoke(notice);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[diagnostics-alert] notify subscriber failed: {ex.Message}");
        }
    }

    /// <summary>Raises a notice under the same gate as the health-poll notices: the master switch plus the shared cooldown, tracked per <paramref name="key"/> in the same table. The caller owns the category toggle.</summary>
    public void RaiseCooled(string key, DiagnosticsAlertNotice notice)
    {
        var notifications = _store.Load().Diagnostics.Notifications;
        if (!notifications.Enabled)
        {
            return;
        }
        var now = _time.GetUtcNow().UtcDateTime;
        var cooldown = TimeSpan.FromMinutes(notifications.CooldownMinutes);
        if (notice.Urgent && cooldown > UrgentCooldown)
        {
            cooldown = UrgentCooldown;
        }
        lock (_lastNotifiedUtc)
        {
            if (_lastNotifiedUtc.TryGetValue(key, out var last) && now - last < cooldown)
            {
                ServiceLog.Info($"[diagnostics-alert] {key} notice held back by cooldown");
                return;
            }
            _lastNotifiedUtc[key] = now;
        }
        Raise(notice);
    }

#if DEV_TOOLS
    /// <summary>Dev tools: raises the notices a simulated event would, through the real evaluation (notification switches and deep links apply), once.</summary>
    public void RaiseSimulated(IReadOnlyList<HealthComponent> components)
    {
        var notifications = _store.Load().Diagnostics.Notifications;
        foreach (var notice in EvaluateNotifications(components, notifications, new Dictionary<string, DateTime>(StringComparer.Ordinal), DateTime.UtcNow, UsesFahrenheit()))
        {
            try
            {
                AlertNeedsAttention?.Invoke(notice);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[diagnostics-alert] notify subscriber failed: {ex.Message}");
            }
        }
    }
#endif

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            try { Tick(); }
            catch (Exception ex) { ServiceLog.Warn($"[diagnostics-alert] tick failed: {ex.Message}"); }
        }
        while (await WaitForNextTickSafe(timer, stoppingToken));
    }

    private static async Task<bool> WaitForNextTickSafe(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

    internal void Tick()
    {
        if (!_gates.Diagnostics)
        {
            return;
        }
        var health = _health.BuildRealHealth();
        var notifications = _store.Load().Diagnostics.Notifications;
        var now = DateTime.UtcNow;

        foreach (var component in health.Components)
        {
            if (component.Status != HealthStatuses.Act || !_alerted.Add(component.Id))
            {
                continue;
            }
            var topReason = component.Reasons.FirstOrDefault(r => r.Severity == HealthStatuses.Act)
                ?? component.Reasons.FirstOrDefault();
            var summary = topReason?.Summary ?? "no detail available";
            ServiceLog.Warn($"[diagnostics-alert] {component.Kind} issue: {component.Name} - {summary}");
        }

        IReadOnlyList<DiagnosticsAlertNotice> due;
        lock (_lastNotifiedUtc)
        {
            due = EvaluateNotifications(health.Components, notifications, _lastNotifiedUtc, now, UsesFahrenheit());
        }
        foreach (var notice in due)
        {
            try
            {
                AlertNeedsAttention?.Invoke(notice);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[diagnostics-alert] notify subscriber failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Pure evaluation of which components should raise a native notification
    /// this tick: gated by the master enable + the reason's category toggle,
    /// rate-limited per component id to one notification per CooldownMinutes.
    /// lastNotifiedUtc is read and updated in place (mirrors the per-run
    /// _alerted set above), so tests can drive it across repeated calls
    /// without constructing a real DiagnosticsHealthModel.
    /// </summary>
    internal static IReadOnlyList<DiagnosticsAlertNotice> EvaluateNotifications(
        IReadOnlyList<HealthComponent> components,
        DiagnosticsNotifications notifications,
        IDictionary<string, DateTime> lastNotifiedUtc,
        DateTime nowUtc,
        bool fahrenheit = false)
    {
        if (!notifications.Enabled)
        {
            return Array.Empty<DiagnosticsAlertNotice>();
        }

        var notices = new List<DiagnosticsAlertNotice>();
        foreach (var component in components)
        {
            if (component.Status != HealthStatuses.Act && component.Status != HealthStatuses.Watch)
            {
                continue;
            }
            // Failed Linux services are a status-card finding only; they never toast.
            if (component.Reasons.Count > 0 && component.Reasons.All(r => r.Code == "system.failedUnits"))
            {
                continue;
            }
            if (CategoryFor(component) is not { } category || !CategoryEnabled(notifications, category))
            {
                continue;
            }
            if (lastNotifiedUtc.TryGetValue(component.Id, out var last) &&
                nowUtc - last < TimeSpan.FromMinutes(notifications.CooldownMinutes))
            {
                continue;
            }

            var reason = component.Reasons.FirstOrDefault(r => r.Severity == component.Status)
                ?? component.Reasons.FirstOrDefault();
            lastNotifiedUtc[component.Id] = nowUtc;
            notices.Add(new DiagnosticsAlertNotice(NoticeTitle(component), NoticeText(component, reason, fahrenheit), component.Kind ?? ""));
        }
        return notices;
    }

    private bool UsesFahrenheit() => string.Equals(_store.Load().Units.MonitoringTempUnit, "f", StringComparison.OrdinalIgnoreCase);

    internal static string NoticeTitle(HealthComponent component) =>
        component.Id == DiagnosticsHealthModel.ThermalGuardComponentId ? ServiceText.Get("diag.thermalGuardName") : component.Name;

    /// <summary>
    /// The notice sentence in the user's UI language, chosen by reason code. A code with no entry here,
    /// or a SMART reason missing its parameter, keeps the English summary the health model wrote.
    /// </summary>
    internal static string NoticeText(HealthComponent component, HealthComponentReason? reason, bool fahrenheit = false)
    {
        if (reason is null)
        {
            return ServiceText.Get("diag.needsAttention");
        }
        var p = reason.Params;
        string? Param(string key) => p is not null && p.TryGetValue(key, out var v) ? v : null;
        switch (reason.Code)
        {
            case "storage.noSmartSource":
                return ServiceText.Get("diag.noSmartSource", component.Name);
            case "gpu.thermalThrottle":
                return ServiceText.Get("diag.gpuThrottle");
            case "smart.reallocated" or "smart.uncorrectable" or "smart.commandTimeout" or "smart.pendingSectors" or "smart.offlineUncorrectable"
                when Param("count") is { } smartCount:
                return ServiceText.Get(reason.Code, smartCount);
            case "smart.vendorHealth":
                return Param("kind") switch
                {
                    "attribute" when Param("name") is { } attribute => ServiceText.Get("smart.vendorAttr", attribute),
                    "predicts" => ServiceText.Get("smart.vendorPredicts"),
                    "summary" => ServiceText.Get("smart.vendorSummary"),
                    _ => reason.Summary,
                };
            case "nvme.criticalWarning":
                return ServiceText.Get("nvme.criticalWarning");
            case "nvme.spareLow":
                return ServiceText.Get("nvme.spareLow");
            case "nvme.wearHigh":
                return ServiceText.Get(reason.Severity == HealthStatuses.Act ? "nvme.wearAct" : "nvme.wearWatch");
            case "nvme.mediaErrors" when Param("count") is { } mediaErrors:
                return ServiceText.Get("nvme.mediaErrors", mediaErrors);
            case "storage.notResponding":
                return ServiceText.Get("storage.notResponding", Param("name") ?? ServiceText.Get("storage.thisDrive"));
            case "memory.testFailed":
                return ServiceText.Get("diag.memTestFailed");
            case "system.pnpProblems" when Param("count") is { } count:
                return ServiceText.Get("diag.pnpProblems", count);
            case "memory.hardwareCorrupted":
                return ServiceText.Get("diag.memCorrupted");
            case "memory.edacErrors":
                return ServiceText.Get(reason.Severity == HealthStatuses.Act ? "diag.edacUncorrected" : "diag.edacCorrected");
            case "memory.noHealthSource":
                return ServiceText.Get("diag.memNoSource");
            case "system.noHealthSource":
                return ServiceText.Get("diag.sysNoSource");
            case "cooling.fanStall":
            case "cooling.pumpStall":
                return ServiceText.Get(reason.Severity == HealthStatuses.Act ? "diag.fanStalled" : "diag.fanSuspect", component.Name);
            case "cooling.thermalGuardTrip" when double.TryParse(Param("peakC"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var peakC):
                // Whole degrees in the user's unit, like the health summary, so no decimal separator is involved.
                return ServiceText.Get("diag.thermalGuard", (fahrenheit ? peakC * 9 / 5 + 32 : peakC).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + (fahrenheit ? " \u00b0F" : " \u00b0C"));
            default:
                return string.IsNullOrEmpty(reason.Summary) ? ServiceText.Get("diag.needsAttention") : reason.Summary;
        }
    }

    /// <summary>SPA path for a diagnostics alert, or null when the kind has no tab; the route is /{section}/{view}/{subtab} per nexus-web useRoute.ts and the tab slugs are DiagnosticsView's own.</summary>
    public static string? AlertPath(string kind) => kind switch
    {
        "storage" => "/system/diagnostics/storage",
        "memory" => "/system/diagnostics/memory",
        "system" => "/system/diagnostics/system",
        // GPU throttling is reported on the cooling tab.
        "cooling" or "gpu" or "thermalGuard" => "/system/diagnostics/cooling",
        "sensorAlert" => "/system/diagnostics/sensors",
        "astral" or "astralCountdown" => "/system/device/curated-asus-astral",
        _ => null,
    };

    /// <summary>Maps a component to the notification category it belongs to.
    /// The "cooling" kind is split by id: per-device stall components
    /// (id "cooling:&lt;deviceId&gt;") are the cooling category, while the
    /// aggregate (id "cooling") carries no reasons and maps to none. Sensor
    /// alerts (kind "alerts") notify through the sensor alert engine.</summary>
    private static string? CategoryFor(HealthComponent component) => component.Kind switch
    {
        "storage" => "storageHealth",
        "gpu" => "gpuThrottle",
        "memory" => "memoryTest",
        "system" => "systemDevices",
        "cooling" => component.Id == "cooling" ? null : "cooling",
        _ => null,
    };

    private static bool CategoryEnabled(DiagnosticsNotifications notifications, string category) => category switch
    {
        "storageHealth" => notifications.StorageHealth,
        "cooling" => notifications.Cooling,
        "memoryTest" => notifications.MemoryTest,
        "systemDevices" => notifications.SystemDevices,
        "gpuThrottle" => notifications.GpuThrottle,
        _ => false,
    };
}
