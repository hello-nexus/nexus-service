using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Models.Displays;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Platform.Displays;

namespace Nexus.Service.Panel;

/// <summary>
/// Promotes curated always-a-panel displays (KnownPanelDisplays, e.g. the
/// Corsair Xeneon Edge) to Nexus panels automatically, so they host a kiosk
/// out of the box the same way the Y70 does - no manual "Use as Nexus panel"
/// step. Runs the same allocation as the manual promote route, so the record,
/// grid, touch, and per-device settings behave identically.
///
/// Auto-promotion acts at most once per display MODEL per machine, tracked in
/// <see cref="NexusSettings.AutoPromotedPanelModels"/> by EDID identity
/// ("CRX:ED00"), not by the OS displayId - the displayId embeds the PnP
/// connection instance, so a port change would mint a fresh id and re-promote
/// a panel the user deleted. Consequence, accepted: a second unit of the same
/// model plugged in later is not auto-promoted (the same-pass case is; the
/// manual promote flow covers the rest).
/// </summary>
public sealed class PanelAutoPromotion
{
    private readonly PanelDeviceRegistry _registry;
    private readonly IConfigStore _store;
    // Serializes Reconcile: the topology watcher's debounce timer can fire a
    // new callback while a prior one is still inside the helper round-trip,
    // and the seen-set read below must not race its own Update.
    private readonly object _reconcileLock = new();
    private readonly IDisplayOrientationProvider? _orientation;
    // First-promotion default orientations that could not be applied yet (on
    // Windows the rotate goes through the user-session helper, which may not
    // be connected at boot). displayId -> orientation, replayed on helper
    // connect. In memory only: the model is already marked seen, so a restart
    // before the replay falls back to the manual orientation picker.
    private readonly ConcurrentDictionary<string, string> _pendingOrientation = new(StringComparer.Ordinal);
    /// <summary>Queue failed rotations for replay; only meaningful where a replay trigger exists.</summary>
    internal bool QueueFailedRotations { get; init; } =
#if WINDOWS
        true;
#else
        false;
#endif
    // Last logged facts per display id; guarded by _reconcileLock.
    private readonly Dictionary<string, string> _lastFacts = new(StringComparer.Ordinal);
    private Task _rotationTask = Task.CompletedTask;
    internal Task RotationsIdle => _rotationTask;
    // The helper's read loop starts just after Connected fires, so the first
    // replay attempt can race it; keep the attempt count small.
    private const int ReplayAttempts = 2;
    private const int ReplayGapMs = 400;

    public PanelAutoPromotion(
        PanelDeviceRegistry registry,
        IConfigStore store,
        IDisplayOrientationProvider? orientation = null
#if WINDOWS
        , Nexus.Service.Helper.HelperRegistry? helpers = null
#endif
        )
    {
        _registry = registry;
        _store = store;
        _orientation = orientation;
        // A manual rotation (POST /displays/{id}/rotation) or any later orientation write
        // supersedes a queued default.
        _registry.DisplayOrientationUpdated += id => _pendingOrientation.TryRemove(id, out _);
#if WINDOWS
        helpers?.Connected += OnHelperConnected;
#endif
    }

#if WINDOWS
    private void OnHelperConnected(Nexus.Service.Helper.HelperConnection connection)
    {
        if (_pendingOrientation.IsEmpty) return;
        _ = Task.Run(ReplayPendingAsync);
    }
#endif

    internal async Task ReplayPendingAsync()
    {
        var started = _pendingOrientation.Keys.ToArray();
        for (var attempt = 0; attempt < ReplayAttempts; attempt++)
        {
            foreach (var (displayId, orientation) in _pendingOrientation.ToArray())
            {
                if (TryApplyOrientation(displayId, orientation)) _pendingOrientation.TryRemove(displayId, out _);
            }
            if (_pendingOrientation.IsEmpty) return;
            try { await Task.Delay(ReplayGapMs).ConfigureAwait(false); }
            catch { return; }
        }
        // Only what this replay started with: a concurrent first promotion may have queued more.
        foreach (var id in started) _pendingOrientation.TryRemove(id, out _);
        ServiceLog.Warn($"[panel-auto-promote] orientation replay gave up after {ReplayAttempts} attempts");
    }

    private bool TryApplyOrientation(string displayId, string orientation)
    {
        if (_orientation is null) return false;
        var record = _registry.FindByDisplayId(displayId);
        // The panel record was removed: nothing to rotate for.
        if (record is null) return true;
        var (ok, error) = _orientation.SetDisplayOrientation(displayId, orientation, PanelDeviceRegistry.ResolveCoverBackgroundHex(record));
        ServiceLog.Info($"[panel-auto-promote] default orientation {orientation} displayId={displayId} ok={ok} detail='{error}'");
        // Same persistence as POST /displays/{id}/rotation.
        if (ok) _registry.UpdateDisplayOrientation(displayId, orientation);
        return ok;
    }

    /// <summary>Applies a first-promotion default orientation now, or queues it for the helper-connect replay.</summary>
    private void ApplyDefaultOrientation(string displayId, string orientation)
    {
        if (!TryApplyOrientation(displayId, orientation) && QueueFailedRotations) _pendingOrientation[displayId] = orientation;
    }

    /// <summary>
    /// Evaluate the current topology and promote unseen curated displays.
    /// Returns the record ids of panels created by this call (for hub
    /// broadcasts); empty when nothing changed.
    /// </summary>
    public IReadOnlyList<string> Reconcile(DisplayTopologyResponse topology)
    {
        List<(string DisplayId, string Orientation)>? rotations = null;
        IReadOnlyList<string> result;
        lock (_reconcileLock)
        {
            List<string>? promoted = null;
            List<string>? markSeen = null;
            // Snapshot so two same-model displays in one topology both
            // promote; the seen mark lands once, after the pass.
            var seen = new HashSet<string>(_store.Load().AutoPromotedPanelModels, StringComparer.OrdinalIgnoreCase);
            foreach (var display in topology.Displays)
            {
                if (string.IsNullOrEmpty(display.Id)) continue;
                if (display.IsY70 || !display.HostingSupported) continue;
                var known = KnownPanelDisplays.Match(
                    display.Manufacturer, display.Model, display.Name, display.Resolution?.Width, display.Resolution?.Height, display.Native);
                if (known is null)
                {
                    if (KnownPanelDisplays.HasMeridianEdidId(display.Manufacturer, display.Model)) LogFacts("unmatched", display);
                    continue;
                }
                if (known.LogFacts) LogFacts(known.Family, display);
                var identity = ModelIdentity(display);
                if (seen.Contains(identity)) continue;

                // A record for this display (enabled or disabled, auto or
                // manual) means the user already manages it: mark seen, never
                // touch it. AssignedPanelDeviceId only reflects ENABLED
                // records, so check the registry directly.
                if (display.AssignedPanelDeviceId is not null || _registry.FindByDisplayId(display.Id) is not null)
                {
                    (markSeen ??= new List<string>()).Add(identity);
                    continue;
                }

                var capabilities = DisplayTopologyService.BuildPromotedCapabilities(
                    display.Manufacturer, display.Model, display.Name,
                    display.Resolution?.Width ?? 0, display.Resolution?.Height ?? 0,
                    display.ScaleFactor, display.IsTouch, display.Orientation, display.Dpi, display.Native);
                var (record, _) = _registry.AllocateForDisplay(display.Id, display.Name, capabilities, display.Fingerprint);
                (markSeen ??= new List<string>()).Add(identity);
                (promoted ??= new List<string>()).Add(record.Id);
                if (known.DefaultOrientation is { } target && IsLandscape(display))
                {
                    (rotations ??= new List<(string, string)>()).Add((display.Id, target));
                }
                ServiceLog.Info($"[panel-auto-promote] '{display.Name}' ({identity}) promoted to panel {record.Id}");
            }

            if (markSeen is not null)
            {
                _store.Update(s =>
                {
                    foreach (var identity in markSeen)
                    {
                        if (!s.AutoPromotedPanelModels.Contains(identity)) s.AutoPromotedPanelModels.Add(identity);
                    }
                });
            }
            result = (IReadOnlyList<string>?)promoted ?? Array.Empty<string>();
        }
        // Off this thread: the rotate is a blocking helper round-trip, and the
        // display change it causes triggers a fresh topology pass.
        if (rotations is not null)
        {
            var batch = rotations;
            _rotationTask = Task.Run(() =>
            {
                foreach (var (displayId, orientation) in batch)
                {
                    try { ApplyDefaultOrientation(displayId, orientation); }
                    catch (Exception ex) { ServiceLog.Warn($"[panel-auto-promote] default orientation failed displayId={displayId}: {ex.Message}"); }
                }
            });
        }
        return result;
    }

    /// <summary>Logs, once per change, what the OS reports for a panel not yet confirmed on hardware.</summary>
    private void LogFacts(string family, DisplayTopologyEntryDto display)
    {
        var facts = DescribeFacts(family, display);
        if (_lastFacts.TryGetValue(display.Id, out var last) && last == facts) return;
        _lastFacts[display.Id] = facts;
        ServiceLog.Info($"[panel-auto-promote] {facts}");
    }

    internal static string DescribeFacts(string family, DisplayTopologyEntryDto display)
    {
        var edidDensity = display.Dpi is { } measured ? $"{measured} dpi" : "missing or implausible";
        var orientation = string.IsNullOrEmpty(display.Orientation) ? "not reported" : display.Orientation;
        var native = display.Native is { } facts ? $"{facts.Width}x{facts.Height} name '{facts.ProductName}' USB touch={facts.MeridianTouchPresent}" : "not reported";
        return $"{family} display '{display.Id}': mode {display.Resolution?.Width ?? 0}x{display.Resolution?.Height ?? 0}, native {native}, orientation {orientation}, scale {display.ScaleFactor}, EDID size {edidDensity}, digitizer associated by the OS={display.IsTouch}";
    }

    private static bool IsLandscape(DisplayTopologyEntryDto display)
    {
        if (!string.IsNullOrEmpty(display.Orientation))
        {
            return display.Orientation is DisplayOrientations.Landscape or DisplayOrientations.LandscapeFlipped;
        }
        return display.Resolution is { } size && size.Width > size.Height;
    }

    private static string ModelIdentity(DisplayTopologyEntryDto display)
        => $"{display.Manufacturer}:{display.Model}".ToUpperInvariant();
}
