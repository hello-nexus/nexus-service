using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdvancedSharpAdbClient.Models;
using AdvancedSharpAdbClient.Receivers;
using Nexus.Service.Common;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Panel;
using Nexus.Service.QSeries;

namespace Nexus.Service.Tests.QSeries;

/// <summary>A suspend advances both clocks; a wall step moves only the wall.</summary>
internal sealed class FakeHostClock : TimeProvider
{
    private long _bootNanoseconds = 5_000_000_000_000;
    private DateTimeOffset _wall = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => 1_000_000_000;

    public override long GetTimestamp() => Interlocked.Read(ref _bootNanoseconds);

    public override DateTimeOffset GetUtcNow() => _wall;

    /// <summary>Real elapsed time, suspended or not: both clocks move.</summary>
    public void Advance(TimeSpan by)
    {
        Interlocked.Add(ref _bootNanoseconds, by.Ticks * 100);
        _wall += by;
    }

    /// <summary>An NTP step or a manual set: the wall clock jumps, the monotonic clock does not.</summary>
    public void StepWall(TimeSpan by) => _wall += by;

    public long MonotonicMs => HostClock.MonotonicMs(this);
}

internal sealed class RecordingAdbClient : TimedAdbClient
{
    public List<string> Commands { get; } = new();

    public int Reboots { get; private set; }

    /// <summary>What the panel's `date` answers; null answers nothing, as an unreadable panel does.</summary>
    public Func<string?>? Readback { get; set; }

    /// <summary>Makes `cmd alarm set-time` throw, as a dropped adb connection does.</summary>
    public bool ThrowOnSetTime { get; set; }

    public int SetTimeCount => Commands.FindAll(c => c.StartsWith("cmd alarm set-time ", StringComparison.Ordinal)).Count;

    public override Task ExecuteShellCommandAsync(DeviceData device, string command, IShellOutputReceiver receiver, CancellationToken ct)
    {
        Commands.Add(command);
        if (ThrowOnSetTime && command.StartsWith("cmd alarm set-time ", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("adb dropped");
        }
        if (command == "date +%s" && Readback?.Invoke() is { } answer && receiver is ConsoleOutputReceiver console)
        {
            console.AddOutput(answer);
            console.Flush();
        }
        return Task.CompletedTask;
    }

    public override Task ExecuteShellCommandAsync(DeviceData device, string command, CancellationToken ct)
    {
        Commands.Add(command);
        return Task.CompletedTask;
    }

    /// <summary>What `adb devices` answers; empty when unset.</summary>
    public Func<List<DeviceData>>? Devices { get; set; }

    public override Task<List<DeviceData>> GetDevicesAsync(CancellationToken ct) =>
        Task.FromResult(Devices?.Invoke() ?? []);

    public override Task RebootAsync(DeviceData device, CancellationToken ct)
    {
        Reboots++;
        return Task.CompletedTask;
    }
}

/// <summary>A watcher on a fake clock and adb client, driven through the same per-device passes a tick runs.</summary>
internal sealed class QSeriesWatcherRig
{
    public const string Serial = "TESTPANEL0001";

    public FakeHostClock Clock { get; } = new();

    public RecordingAdbClient Adb { get; } = new();

    public PanelTunnelMonitor Monitor { get; }

    public QSeriesPortWatcher Watcher { get; }

    public DeviceData Device { get; } = new() { Serial = Serial, State = DeviceState.Online };

    public QSeriesWatcherRig(
        UsbDeviceEntry[]? usb = null, Func<string, string?>? findUsbInstanceId = null, Func<string, bool>? resetPanelUsb = null,
        Func<bool>? restartAdbServer = null, IUsbEnumerator? usbEnumerator = null,
        Nexus.Service.Devices.Firmware.FlashGate? flashGate = null, Nexus.Service.Common.ExternalTools.IAdbDeviceRegistry? deviceRegistry = null)
    {
        var store = new InMemoryConfigStore();
        Adb.Readback = () => Clock.GetUtcNow().ToUnixTimeSeconds().ToString();
        Monitor = new PanelTunnelMonitor(9401, () => Clock.MonotonicMs);
        Watcher = new QSeriesPortWatcher(
            9400,
            new HardwarePresence(usbEnumerator ?? new FixedUsbEnumerator(usb ?? [])),
            new PanelDeviceRegistry(store),
            new DeviceControlGate(store),
            store,
            new QSeriesTransportStore(Path.Combine(Path.GetTempPath(), $"nexus-qseries-rig-{Guid.NewGuid():N}.json")),
            deviceRegistry: deviceRegistry,
            tunnelMonitor: Monitor,
            flashGate: flashGate,
            clock: Clock,
            adbClient: Adb)
        {
            FindUsbInstanceIdOverride = findUsbInstanceId,
            ResetPanelUsbOverride = resetPanelUsb,
            RestartAdbServerOverride = restartAdbServer,
        };
    }

    /// <summary>The first-sighting pass: anchors the grace clocks.</summary>
    public Task SightAsync() => Watcher.EnsureQshellForegroundAsync(Device, CancellationToken.None);

    public Task StaleSessionPassAsync() => Watcher.TryRebootStaleSessionAsync(Device, CancellationToken.None);

    public Task EscalationPassAsync() => Watcher.TryEscalateRebootAsync(Device, CancellationToken.None);

    public Task ClockSyncPassAsync() => Watcher.SyncDeviceClockAsync(Device, CancellationToken.None);
}
