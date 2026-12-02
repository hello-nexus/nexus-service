using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Nzxt;

/// <summary>
/// Opens the RGB & Fan Controller's HID interface next to OpenRGB's handle and keeps the
/// fan status flowing. Fans only: no lighting report is ever written.
/// </summary>
public sealed class NzxtFanControllerConnectionWorker : BackgroundService
{
    private const int ConnectPollMs = 5000;

    // Smallest report that carries a fan command; the device's other HID collections are shorter.
    private const int MinUsableReportLength = NzxtFanControllerProtocol.ReportLength;

    private readonly IHidEnumerator _hid;
    private readonly NzxtFanControllerHub _hub;
    private readonly NzxtFanControllerCoolingProvider _cooling;
    private readonly DeviceControlGate _gate;
    private readonly HardwarePresence _presence;

    public NzxtFanControllerConnectionWorker(
        IHidEnumerator hid,
        NzxtFanControllerHub hub,
        NzxtFanControllerCoolingProvider cooling,
        DeviceControlGate gate,
        HardwarePresence presence)
    {
        _hid = hid;
        _hub = hub;
        _cooling = cooling;
        _gate = gate;
        _presence = presence;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bool connectFailureLogged = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_gate.IsEnabled(NzxtFanControllerHub.DeviceId)
                    || !_presence.UsbPresent(NzxtFanControllerProtocol.VendorId, NzxtFanControllerProtocol.ProductIds))
                {
                    await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                var device = FindAndOpen();
                if (device == null)
                {
                    await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                _hub.Attach(device);
                bool started = false;
                string detachCause = "worker error";
                bool usbAbsentWhileWaiting = false;
                try
                {
                    var keepWaiting = ConnectGuard.Create(
                        () => _gate.IsEnabled(NzxtFanControllerHub.DeviceId),
                        () => _presence.UsbPresent(NzxtFanControllerProtocol.VendorId, NzxtFanControllerProtocol.ProductIds),
                        () => usbAbsentWhileWaiting = true);
                    if (_hub.Connect(stoppingToken, keepWaiting))
                    {
                        started = true;
                        connectFailureLogged = false;
                        if (_hub.LogConnectionCycle)
                        {
                            ServiceLog.Info($"[nzxt-fan-controller] connected: {_hub.Fans.Length} fan channel(s)");
                        }
                        while (true)
                        {
                            if (stoppingToken.IsCancellationRequested)
                            {
                                detachCause = "service stopping";
                                break;
                            }
                            if (!_gate.IsEnabled(NzxtFanControllerHub.DeviceId))
                            {
                                detachCause = "gate turned off";
                                break;
                            }
                            if (_hub.Poll())
                            {
                                _cooling.ReassertControl();
                            }
                            else if (_hub.Lost)
                            {
                                detachCause = DescribeLoss();
                                break;
                            }
                        }
                    }
                    else
                    {
                        if (usbAbsentWhileWaiting)
                        {
                            ServiceLog.Info("[nzxt-fan-controller] usb device absent while waiting for the first status; retrying");
                        }
                        else if (!connectFailureLogged
                            && !stoppingToken.IsCancellationRequested
                            && _gate.IsEnabled(NzxtFanControllerHub.DeviceId))
                        {
                            connectFailureLogged = true;
                            ServiceLog.Warn("[nzxt-fan-controller] connect failed (init write or read error); retrying");
                        }
                        await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _hub.Detach();
                    if (started && _hub.LogDisconnect)
                    {
                        ServiceLog.Info($"[nzxt-fan-controller] disconnected: {detachCause}; {_hub.DescribeSilence()}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[nzxt-fan-controller] worker error: {ex.Message}");
                await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private string DescribeLoss()
    {
        if (!_presence.UsbPresent(NzxtFanControllerProtocol.VendorId, NzxtFanControllerProtocol.ProductIds))
        {
            return "usb device absent";
        }
        return _hub.LastReadFailed ? "hid read error" : "lost by silence";
    }

    private bool _multipleLogged;

    private IHidDevice? FindAndOpen()
    {
        HidDeviceInfo? best = null;
        var usablePids = new SortedSet<int>();
        foreach (var info in NzxtFanControllerProtocol.ProductIds
            .SelectMany(pid => _hid.Find(NzxtFanControllerProtocol.VendorId, pid)))
        {
            if (info.OutputReportByteLength < MinUsableReportLength
                || info.InputReportByteLength < MinUsableReportLength)
            {
                continue;
            }
            usablePids.Add(info.ProductId);
            if (best == null || info.InputReportByteLength > best.InputReportByteLength)
            {
                best = info;
            }
        }
        if (usablePids.Count > 1 && !_multipleLogged)
        {
            _multipleLogged = true;
            var skipped = string.Join(", ", usablePids.Where(p => p != best!.ProductId).Select(p => $"0x{p:X4}"));
            ServiceLog.Warn($"[nzxt-fan-controller] several controllers present, driving pid 0x{best!.ProductId:X4}, skipping pid {skipped}");
        }
        // forInput so Read honors its timeout instead of busy-spinning on Windows.
        return best == null ? null : _hid.Open(best.Path, forInput: true);
    }
}

/// <summary>
/// The enabled check handed to <see cref="NzxtFanControllerHub.Connect"/>: the gate every
/// window, USB presence every few windows so a replug during a silent wait ends it.
/// </summary>
internal static class ConnectGuard
{
    internal const int PresenceCheckEveryWindows = 4;

    internal static Func<bool> Create(Func<bool> gateEnabled, Func<bool> usbPresent, Action onUsbAbsent)
    {
        int windows = 0;
        return () =>
        {
            if (!gateEnabled())
            {
                return false;
            }
            if (windows++ % PresenceCheckEveryWindows != PresenceCheckEveryWindows - 1 || usbPresent())
            {
                return true;
            }
            onUsbAbsent();
            return false;
        };
    }
}
