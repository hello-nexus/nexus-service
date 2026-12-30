using System;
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
    /// <summary>Missed scans a panel the service rebooted is allowed before it counts as removed.</summary>
    private const int RebootMissLimit = 12;

    private readonly int _connectPollMs;
    private readonly int _presencePollMs;

    private readonly IHidEnumerator _hid;
    private readonly IBulkUsbPipeFactory _pipes;
    private readonly BulkPanelHub _hub;
    private readonly DeviceControlGate _gate;
    private readonly HardwarePresence _presence;
    private readonly Func<string, string?>? _holderLookup;
    private string? _loggedHolder;
    private int _misses;
    private readonly int _rebootMissLimit;
    // A rebooting panel leaves the bus on the service's own order: misses still forgiven for that.
    private int _rebootMissesLeft;

    public BulkPanelConnectionWorker(
        IHidEnumerator hid, IBulkUsbPipeFactory pipes, BulkPanelHub hub, DeviceControlGate gate, HardwarePresence presence,
        int connectPollMs = 5000, int presencePollMs = 2000, Func<string, string?>? holderLookup = null, int rebootMissLimit = RebootMissLimit)
    {
        _rebootMissLimit = rebootMissLimit;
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

                if (!ScanPresence())
                {
                    ClearAccessDenied();
                    _hub.SetOpenFailed(false);
                    // A first miss is confirmed at the session's pace.
                    var confirming = _misses < MissesToDetach && !_hub.IsRemoved;
                    await Task.Delay(confirming ? _presencePollMs : _connectPollMs, stoppingToken).ConfigureAwait(false);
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
                _rebootMissesLeft = 0;
                _hub.SetOpenFailed(false);
                ServiceLog.Info($"[{driver.HandlerId}] connected: {driver.Name}, {_hub.Width}x{_hub.Height}");
                try
                {
                    // The hub never detaches on a failed transfer, so presence, or a pipe that knows its
                    // device re-enumerated, is what ends the session after an unplug.
                    while (!stoppingToken.IsCancellationRequested
                        && _gate.IsClaimed(driver.HandlerId)
                        && _hub.IsConnected)
                    {
                        ScanPresence();
                        if (_misses >= MissesToDetach)
                        {
                            break;
                        }
                        if (_hub.PipeGone)
                        {
                            ServiceLog.Info($"[{driver.HandlerId}] device re-enumerated; reopening");
                            break;
                        }
                        if (driver.RebootWanted)
                        {
                            ServiceLog.Info($"[{driver.HandlerId}] rebooting the panel");
                            _rebootMissesLeft = _rebootMissLimit;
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
                    _hub.Detach();
                    ServiceLog.Info($"[{driver.HandlerId}] disconnected");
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

    // Consecutive misses carry across a reopen, so an unplug the pipe noticed first is confirmed at once.
    private bool ScanPresence()
    {
        if (_presence.UsbPresent(_hub.Driver.VendorId, _hub.Driver.ProductIds))
        {
            // Back after being gone: the reboot is over, whether or not it attaches.
            if (_misses > 0)
            {
                _rebootMissesLeft = 0;
            }
            _misses = 0;
            _hub.SetRemoved(false);
            return true;
        }
        _misses++;
        if (_rebootMissesLeft > 0)
        {
            _rebootMissesLeft--;
        }
        else if (_misses >= MissesToDetach)
        {
            _hub.SetRemoved(true);
        }
        return false;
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
