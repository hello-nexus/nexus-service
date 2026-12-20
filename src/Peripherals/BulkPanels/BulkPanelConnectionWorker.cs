using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Opens one bulk-pipe panel while it is present and Nexus Control is on for it.
///
/// Most of these will never open on a stock Windows machine: the bulk endpoints are reachable
/// only where WinUSB is bound, and a cooler still owned by its vendor's driver
/// enumerates without being openable. That is logged once per attempt at Info, not treated
/// as an error.
/// </summary>
public sealed class BulkPanelConnectionWorker : BackgroundService
{
    /// <summary>Missed presence scans in a row that end a session; one incomplete bus scan must not.</summary>
    private const int MissesToDetach = 2;

    private readonly int _connectPollMs;
    private readonly int _presencePollMs;
    private readonly int _failingReopenBaseMs;
    private readonly int _failingReopenCapMs;
    private readonly Func<int, CancellationToken, Task> _backoffWait;
    private readonly Func<int> _usbRemovals;

    /// <summary>Back-to-back sessions ended by failing writes with no successful push; reset by a push or any other session end.</summary>
    private int _failingReopens;

    private readonly IHidEnumerator _hid;
    private readonly IBulkUsbPipeFactory _pipes;
    private readonly BulkPanelHub _hub;
    private readonly DeviceControlGate _gate;
    private readonly HardwarePresence _presence;
    private readonly Func<string, string?>? _holderLookup;
    private string? _loggedHolder;

    public BulkPanelConnectionWorker(
        IHidEnumerator hid, IBulkUsbPipeFactory pipes, BulkPanelHub hub, DeviceControlGate gate, HardwarePresence presence,
        int connectPollMs = 5000, int presencePollMs = 2000, Func<string, string?>? holderLookup = null,
        int failingReopenBaseMs = 5000, int failingReopenCapMs = 300_000,
        Func<int, CancellationToken, Task>? backoffWait = null, Func<int>? usbRemovals = null)
    {
        _backoffWait = backoffWait ?? ((ms, ct) => Task.Delay(ms, ct));
        _usbRemovals = usbRemovals ?? (() => BulkPipeLiveness.RemovalCount);
        _failingReopenBaseMs = failingReopenBaseMs;
        _failingReopenCapMs = failingReopenCapMs;
        _holderLookup = holderLookup;
        _connectPollMs = connectPollMs;
        _presencePollMs = presencePollMs;
        _hid = hid;
        _pipes = pipes;
        _hub = hub;
        _gate = gate;
        _presence = presence;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var driver = _hub.Driver;
        while (!stoppingToken.IsCancellationRequested)
        {
            bool sessionOpened = false;
            try
            {
                if (!_gate.IsClaimed(driver.HandlerId))
                {
                    ClearAccessDenied();
                    _hub.SetOpenFailed(false);
                    await Task.Delay(_connectPollMs, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                if (!_presence.UsbPresent(driver.VendorId, driver.ProductIds))
                {
                    ClearAccessDenied();
                    _hub.SetOpenFailed(false);
                    await Task.Delay(_connectPollMs, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                if (!TryOpen(out var pipe, out var hid) || pipe is null)
                {
                    hid?.Dispose();
                    _hub.SetOpenFailed(true);
                    await Task.Delay(_connectPollMs, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                if (!_hub.Attach(pipe, hid))
                {
                    _hub.SetOpenFailed(true);
                    await Task.Delay(_connectPollMs, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                sessionOpened = true;
                _hub.SetOpenFailed(false);
                // Past the first retry a panel whose writes keep failing reopens without logging each cycle.
                var quiet = _failingReopens >= 2;
                var writesFailed = false;
                IReadOnlyList<string> removalKeys = Array.Empty<string>();
                int[] removalEpochs = Array.Empty<int>();
                var usbRemovals = 0;
                if (!quiet)
                {
                    var pipeInfo = _hub.PipeDiagnostics;
                    ServiceLog.Info($"[{driver.HandlerId}] connected: {driver.Name}, {_hub.Width}x{_hub.Height}{(pipeInfo.Length > 0 ? $" ({pipeInfo})" : "")}");
                }
                try
                {
                    // The hub never detaches on a failed transfer, so presence, a pipe that knows its
                    // device re-enumerated, or a sustained run of failed writes ends the session.
                    int misses = 0;
                    while (!stoppingToken.IsCancellationRequested
                        && _gate.IsClaimed(driver.HandlerId)
                        && _hub.IsConnected)
                    {
                        misses = _presence.UsbPresent(driver.VendorId, driver.ProductIds) ? 0 : misses + 1;
                        if (misses >= MissesToDetach)
                        {
                            break;
                        }
                        if (_hub.PipeGone)
                        {
                            ServiceLog.Info($"[{driver.HandlerId}] device re-enumerated; reopening");
                            break;
                        }
                        if (_failingReopens > 0 && _hub.WroteSinceAttach)
                        {
                            ServiceLog.Info($"[{driver.HandlerId}] frame writes recovered after {_failingReopens} reopen(s)");
                            _failingReopens = 0;
                        }
                        if (_hub.WritesFailing)
                        {
                            writesFailed = true;
                            if (_failingReopens == 0)
                            {
                                ServiceLog.Warn($"[{driver.HandlerId}] frame writes keep failing ({BulkPipeLiveness.DescribeWriteError(_hub.LastWriteError)}); reopening");
                            }
                            else if (_failingReopens == 1)
                            {
                                ServiceLog.Warn($"[{driver.HandlerId}] frame writes still failing after a reopen ({BulkPipeLiveness.DescribeWriteError(_hub.LastWriteError)}); retrying with backoff, quiet until they recover");
                            }
                            break;
                        }
                        if (driver.RebootWanted)
                        {
                            ServiceLog.Info($"[{driver.HandlerId}] rebooting the panel");
                            break;
                        }
                        if (driver.GeometryStale && _hub.Renegotiate())
                        {
                            ServiceLog.Info($"[{driver.HandlerId}] renegotiated at {_hub.Width}x{_hub.Height}");
                        }
                        await Task.Delay(_presencePollMs, stoppingToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    // Read before the detach, so a removal that lands while the panel is released still counts.
                    removalKeys = _hub.PipeRemovalKeys;
                    removalEpochs = RemovalEpochs(removalKeys);
                    usbRemovals = _usbRemovals();
                    _hub.Detach();
                    if (!quiet || !writesFailed)
                    {
                        ServiceLog.Info($"[{driver.HandlerId}] disconnected");
                    }
                }
                _failingReopens = writesFailed ? _failingReopens + 1 : 0;
                var backoffMs = FailingReopenDelayMs(_failingReopens, _failingReopenBaseMs, _failingReopenCapMs);
                if (backoffMs > 0 && await BackoffEndedByOwnChangeAsync(backoffMs, removalKeys, removalEpochs, usbRemovals, stoppingToken).ConfigureAwait(false))
                {
                    _failingReopens = 0;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[{driver.HandlerId}] worker error: {ex.Message}");
                ClearAccessDenied();
                _hub.SetOpenFailed(!sessionOpened);
                await Task.Delay(_connectPollMs, stoppingToken).ConfigureAwait(false);
            }
        }
        _hub.Detach();
    }

    /// <summary>Wait before reopening after the given count of back-to-back failing-write sessions: none for the first, then doubling from the base up to the cap.</summary>
    internal static int FailingReopenDelayMs(int failingReopens, int baseMs, int capMs) =>
        failingReopens <= 1 ? 0 : (int)Math.Min(capMs, (long)baseMs << Math.Min(failingReopens - 2, 30));

    /// <summary>
    /// Waits out a failing-reopen backoff in presence-scan steps, ending early on any USB removal or the panel leaving the bus.
    /// True only for this panel's own change (its removal epoch moved, or it missed enough scans); a removal elsewhere keeps the streak.
    /// </summary>
    private async Task<bool> BackoffEndedByOwnChangeAsync(
        int backoffMs, IReadOnlyList<string> removalKeys, int[] epochs, int removals, CancellationToken ct)
    {
        var driver = _hub.Driver;
        var misses = 0;
        for (var remaining = backoffMs; remaining > 0;)
        {
            var step = Math.Min(Math.Max(1, _presencePollMs), remaining);
            await _backoffWait(step, ct).ConfigureAwait(false);
            remaining -= step;
            for (var i = 0; i < epochs.Length; i++)
            {
                if (BulkPipeLiveness.RemovalEpoch(removalKeys[i]) != epochs[i])
                {
                    return true;
                }
            }
            if (_usbRemovals() != removals)
            {
                return false;
            }
            misses = _presence.UsbPresent(driver.VendorId, driver.ProductIds) ? 0 : misses + 1;
            if (misses >= MissesToDetach)
            {
                return true;
            }
        }
        return false;
    }

    private static int[] RemovalEpochs(IReadOnlyList<string> keys)
    {
        var epochs = new int[keys.Count];
        for (var i = 0; i < epochs.Length; i++)
        {
            epochs[i] = BulkPipeLiveness.RemovalEpoch(keys[i]);
        }
        return epochs;
    }

    private bool TryOpen(out IBulkUsbPipe? pipe, out IHidDevice? hid)
    {
        pipe = null;
        hid = null;
        var driver = _hub.Driver;
        var denied = false;

        for (int i = 0; i < driver.ProductIds.Count; i++)
        {
            var pid = driver.ProductIds[i];
            if (driver.NeedsHidChannel)
            {
                // The commit report rides HID, so a panel that needs it is unusable
                // without both channels; open HID first and skip the bulk probe if absent.
                hid = OpenHid(driver.VendorId, pid, driver.HidOpensForInput);
                if (hid is null)
                {
                    continue;
                }
            }
            pipe = _pipes.Open(driver.VendorId, pid, driver.WritePipeId, driver.ReadPipeId, out var pidDenied);
            denied |= pidDenied;
            if (pipe is not null)
            {
                ClearAccessDenied();
                return true;
            }
            hid?.Dispose();
            hid = null;
        }
        _hub.SetOpenAccessDenied(denied);
        var holder = denied ? _holderLookup?.Invoke(driver.HandlerId) : null;
        _hub.SetOpenAccessHolder(holder);
        if (ShouldLogHolder(ref _loggedHolder, holder) && holder is not null)
        {
            ServiceLog.Info($"[{driver.HandlerId}] open denied while {holder} is running; it is the likely holder");
        }
        return false;
    }

    private void ClearAccessDenied()
    {
        _hub.SetOpenAccessDenied(false);
        _hub.SetOpenAccessHolder(null);
        _loggedHolder = null;
    }

    /// <summary>True when the holder differs from the last one logged, so a retry loop logs once per state.</summary>
    internal static bool ShouldLogHolder(ref string? logged, string? holder)
    {
        if (string.Equals(holder, logged, StringComparison.Ordinal))
        {
            return false;
        }
        logged = holder;
        return true;
    }

    private IHidDevice? OpenHid(int vendorId, int productId, bool forInput)
    {
        HidDeviceInfo? best = null;
        foreach (var info in _hid.Find(vendorId, productId))
        {
            if (best == null || info.OutputReportByteLength > best.OutputReportByteLength)
            {
                best = info;
            }
        }
        return best == null ? null : _hid.Open(best.Path, forInput);
    }
}
