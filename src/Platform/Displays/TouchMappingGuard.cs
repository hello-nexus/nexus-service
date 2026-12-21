using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Displays;
using Nexus.Service.Platform;

namespace Nexus.Service.Platform.Displays;

public enum TouchMappingPassResult
{
    NoHelper,
    NoPanel,
    NoDigitizer,
    AlreadyCorrect,
    Ambiguous,
    Repaired,
    Failed,
}

/// <summary>Detail is a short machine-readable reason, populated on Failed
/// ("devnode-restart-failed", "verify-timeout") and Ambiguous
/// ("ambiguous-digitizers"); empty otherwise.</summary>
public sealed record TouchMappingPassOutcome(TouchMappingPassResult Result, string Detail = "", TimeSpan? RecheckAfter = null);

/// <summary>
/// Detects and repairs a mis-mapped touch digitizer: Windows can associate a
/// touch panel's digitizer with the wrong monitor (documented fallback when
/// container-id matching fails), which sends touch input to the wrong
/// screen. Registry write
/// and devnode restart both run session-independent, so this class needs no
/// user-session access itself; ITouchMapSnapshotSource is the only dependency
/// that does (implemented via the helper on Windows).
/// </summary>
public sealed class TouchMappingGuard
{
    private static readonly TimeSpan DefaultVerifyTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultVerifyPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly ITouchMapSnapshotSource _snapshotSource;
    private readonly IDigimonRegistryWriter _registryWriter;
    private readonly ITouchDigitizerDevnodeRestarter _devnodeRestarter;
    private readonly IEdgeSwipePolicy? _edgeSwipePolicy;
    private readonly TimeSpan _verifyTimeout;
    private readonly TimeSpan _verifyPollInterval;
    private readonly TouchDigitizerRecovery? _recovery;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private TimeSpan? _recheckDelay;
    private string _lastPanelFacts = "";

    /// <summary>verifyTimeout/verifyPollInterval override the bench-derived
    /// defaults for tests; production callers (DI) always get the defaults.
    /// edgeSwipePolicy is optional so non-Windows hosts (no registration)
    /// resolve to the parameter default.</summary>
    public TouchMappingGuard(
        ITouchMapSnapshotSource snapshotSource,
        IDigimonRegistryWriter registryWriter,
        ITouchDigitizerDevnodeRestarter devnodeRestarter,
        IEdgeSwipePolicy? edgeSwipePolicy = null,
        TimeSpan? verifyTimeout = null,
        TimeSpan? verifyPollInterval = null,
        TouchDigitizerRecovery? recovery = null)
    {
        _recovery = recovery;
        _snapshotSource = snapshotSource;
        _registryWriter = registryWriter;
        _devnodeRestarter = devnodeRestarter;
        _edgeSwipePolicy = edgeSwipePolicy;
        _verifyTimeout = verifyTimeout ?? DefaultVerifyTimeout;
        _verifyPollInterval = verifyPollInterval ?? DefaultVerifyPollInterval;
    }

    /// <summary>
    /// One detect-and-repair pass. Serialized against concurrent callers (the
    /// background trigger and the manual route can fire close together) so
    /// two passes never race a registry write. A panel can expose multiple
    /// mismatched digitizer collections in one pass; all are repaired before
    /// verification, and the result reflects the whole set (Repaired only if
    /// every one of them verifies).
    /// </summary>
    public async Task<TouchMappingPassOutcome> RunPassAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _recheckDelay = null;
            var outcome = await RunPassLockedAsync(ct).ConfigureAwait(false);
            // Read under the gate so the delay belongs to this pass.
            return outcome with { RecheckAfter = _recheckDelay };
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<TouchMappingPassOutcome> RunPassLockedAsync(CancellationToken ct)
    {
        var snapshot = await _snapshotSource.GetSnapshotAsync(ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            _recovery?.Reset();
            Log("no helper connected; skipping");
            return new TouchMappingPassOutcome(TouchMappingPassResult.NoHelper);
        }

        var (outcome, plans) = TouchMappingDecision.Decide(snapshot);
        AssertEdgeSwipePolicy(snapshot);
        ObserveRecovery(snapshot, outcome);
        LogUnconfirmedPanels(snapshot, outcome);
        switch (outcome)
        {
            case TouchMappingOutcome.NoPanel:
                Log("no catalog touch panel display attached; no-op");
                return new TouchMappingPassOutcome(TouchMappingPassResult.NoPanel);
            case TouchMappingOutcome.NoDigitizer:
                Log("catalog panel attached but its digitizer is not present; no-op");
                return new TouchMappingPassOutcome(TouchMappingPassResult.NoDigitizer);
            case TouchMappingOutcome.AlreadyCorrect:
                Log("digitizer already mapped to its panel display; no-op");
                return new TouchMappingPassOutcome(TouchMappingPassResult.AlreadyCorrect);
            case TouchMappingOutcome.Ambiguous:
                Log("several matching digitizers and none on the panel display; not remapping (use the setup wizard)");
                return new TouchMappingPassOutcome(TouchMappingPassResult.Ambiguous, "ambiguous-digitizers");
        }

        var anyRestartFailed = false;
        foreach (var repairPlan in plans)
        {
            var tierLabel = repairPlan.Tier == TouchMappingTier.Generic ? "generic tier" : "catalog tier";
            Log($"{tierLabel}: mismatch detected, repairing: digitizer '{repairPlan.DigitizerInterfacePath}' -> display '{repairPlan.PanelDisplayId}'");
            _registryWriter.Write(repairPlan.DigitizerInterfacePath, repairPlan.PanelMonitorInterfacePath);
            if (!_devnodeRestarter.Restart(repairPlan.DigitizerInterfacePath))
            {
                Log($"devnode restart failed for digitizer '{repairPlan.DigitizerInterfacePath}'");
                anyRestartFailed = true;
            }
        }
        if (anyRestartFailed)
            return new TouchMappingPassOutcome(TouchMappingPassResult.Failed, "devnode-restart-failed");

        // The registry write alone is inert; Windows only re-reads the
        // mapping at digitizer arrival (bench-proven). The restart is
        // sub-second on the bench but carries no completion signal this
        // process can await, so poll the bounded window instead.
        var pending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var repairPlan in plans) pending.Add(repairPlan.DigitizerInterfacePath);

        var deadline = DateTime.UtcNow + _verifyTimeout;
        while (DateTime.UtcNow < deadline && pending.Count > 0)
        {
            await Task.Delay(_verifyPollInterval, ct).ConfigureAwait(false);
            var verify = await _snapshotSource.GetSnapshotAsync(ct).ConfigureAwait(false);
            if (verify is null) continue;
            var (_, stillMismatched) = TouchMappingDecision.Decide(verify);
            var stillPending = new HashSet<string>(StringComparer.Ordinal);
            foreach (var repairPlan in stillMismatched) stillPending.Add(repairPlan.DigitizerInterfacePath);
            pending.IntersectWith(stillPending);
        }
        if (pending.Count == 0)
        {
            Log("repair verified");
            return new TouchMappingPassOutcome(TouchMappingPassResult.Repaired);
        }
        Log("repair could not be verified within the timeout");
        return new TouchMappingPassOutcome(TouchMappingPassResult.Failed, "verify-timeout");
    }

    /// <summary>
    /// Feeds the digitizer-absent recovery. It only restarts on NoDigitizer;
    /// every other outcome merely resets its pending window, and the repair
    /// and already-correct paths below are untouched.
    /// </summary>
    private void ObserveRecovery(TouchMapSnapshot snapshot, TouchMappingOutcome outcome)
    {
        if (_recovery is null) return;
        try { _recheckDelay = _recovery.Observe(snapshot, outcome); }
        catch (Exception ex) { Log($"digitizer recovery check failed: {ex.Message}"); }
    }

    /// <summary>
    /// Logs, once per change, every touch digitizer Windows lists while a
    /// panel whose digitizer is unconfirmed is attached, so a support bundle
    /// shows which device is the panel's when the catalog id is wrong.
    /// </summary>
    private void LogUnconfirmedPanels(TouchMapSnapshot snapshot, TouchMappingOutcome outcome)
    {
        var facts = DescribeUnconfirmedPanels(snapshot, outcome);
        if (facts == _lastPanelFacts) return;
        _lastPanelFacts = facts;
        if (facts.Length > 0) Log(facts);
    }

    internal static string DescribeUnconfirmedPanels(TouchMapSnapshot snapshot, TouchMappingOutcome outcome)
    {
        var lines = new List<string>();
        foreach (var display in snapshot.Displays)
        {
            var entry = TouchPanelCatalog.MatchDisplay(display.MonitorInterfacePath, display.Width, display.Height);
            if (entry is not { DigitizerUnconfirmed: true }) continue;
            var expected = snapshot.Digitizers.Exists(d => TouchPanelCatalog.MatchesDigitizer(entry, d));
            lines.Add($"{entry.Family} touch: display '{display.Id}' {display.Width}x{display.Height}, outcome {outcome}, expected digitizer {(expected ? "present" : "NOT FOUND")}");
        }
        if (lines.Count == 0) return "";
        lines.Add($"pointer query ok={snapshot.PointerQueryOk}, touch input enabled={snapshot.TouchInputEnabled}, unnamed touch pointers={snapshot.UnnamedTouchPointers}, digitizers={snapshot.Digitizers.Count}");
        foreach (var digitizer in snapshot.Digitizers)
            lines.Add($"digitizer '{digitizer.InterfacePath}' usb={digitizer.IsUsbAttached} on display '{digitizer.AssociatedDisplayId}'");
        return string.Join("; ", lines);
    }

    /// <summary>
    /// Edge-swipe suppression rides display presence, not the repair
    /// outcome: any touch-expected display attached means Windows edge
    /// overlays would open over the kiosk glass, whatever state the
    /// digitizer mapping is in. Failures are logged on their own so they
    /// are never misattributed to the mapping pass.
    /// </summary>
    private void AssertEdgeSwipePolicy(TouchMapSnapshot snapshot)
    {
        if (_edgeSwipePolicy is null) return;
        if (!TouchMappingDecision.HasTouchExpectedDisplay(snapshot)) return;
        try
        {
            if (_edgeSwipePolicy.EnsureDisabled())
                Log("edge-swipe policy set (AllowEdgeSwipe=0); applies at next logon/explorer restart");
        }
        catch (Exception ex)
        {
            Log($"edge-swipe policy write failed: {ex.Message}");
        }
    }

    private static void Log(string message) => ServiceLog.Info($"[touch-map] {message}");
}
