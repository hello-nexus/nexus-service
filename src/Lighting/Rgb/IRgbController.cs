using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// The OpenRGB SDK connection. Per-controller operations take the controller's
/// <see cref="RgbDevice.Address"/>.
/// </summary>
public interface IRgbController : IAsyncDisposable
{
    bool IsConnected { get; }

    /// <summary>The daemon's device list changed, or a new connection came up.</summary>
    event Action? DeviceListChanged;

    /// <summary>True when the daemon starts a detection pass, false when it completes one.</summary>
    event Action<bool>? DetectionStateChanged;

    /// <summary>A detector ran: inside a pass, or alone when hotplug registers a device (no STARTED/COMPLETE around it).</summary>
    event Action? DetectionProgress;

    /// <summary>The daemon refused a write: controller address, packet id, ACK status.</summary>
    event Action<int, uint, uint>? WriteRejected;

    Task<bool> TryConnectAsync(CancellationToken ct = default);

    Task DisconnectAsync();

    /// <summary>
    /// Asks the daemon to finish the device writes it holds and exit. <paramref name="drainBudget"/> yields the
    /// time the daemon itself may spend and is called right before the packet is written; <paramref name="ct"/> bounds
    /// the wait for its answer. Freezes frame output first; the daemon drains the frames it already holds. A daemon that
    /// cannot honor it answers <see cref="GracefulExitRequest.Unsupported"/>, after the frames written so far were ACKed.
    /// </summary>
    Task<GracefulExitRequest> RequestGracefulExitAsync(Func<TimeSpan> drainBudget, CancellationToken ct = default, bool release = false) =>
        Task.FromResult(GracefulExitRequest.NotSent);

    /// <summary>Restores the session a stop needs to send its request, without telling anyone the device list may have changed.</summary>
    Task<bool> ReconnectForExitAsync(CancellationToken ct = default) => TryConnectAsync(ct);

    /// <summary>Controller addresses in list order; touches no controller, so a controller stuck on its bus cannot stall it.</summary>
    Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default);

    Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default);

    Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default);

    Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default);

    /// <summary>
    /// Applies <paramref name="mode"/> live without writing onboard memory (the daemon's UpdateMode), returning true
    /// once the daemon has queued it for the device, not once the device ran it. False when unsupported, refused or not connected.
    /// </summary>
    Task<bool> UpdateModeAsync(int address, RgbMode mode, CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>
    /// Applies <paramref name="mode"/> and commits it to the device's onboard memory (the daemon's SaveMode),
    /// returning true once the daemon has acknowledged it as processed. False when unsupported, refused or not connected.
    /// </summary>
    Task<bool> SaveModeAsync(int address, RgbMode mode, CancellationToken ct = default) => Task.FromResult(false);

    Task SetOffAsync(int address, int ledCount, CancellationToken ct = default);

    Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default);

    Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default);

    /// <summary>Re-run detection inside the running daemon. False when the daemon did not accept it.</summary>
    Task<bool> RescanAsync(CancellationToken ct = default);

    /// <summary>Replace one top-level key of the daemon's live settings (memory only; the next detection reads it). False when not accepted.</summary>
    Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default);

    /// <summary>Sends the settings only when <paramref name="stillValid"/> holds once the connection they go out on is fixed, so a value meant for one daemon never reaches the next.</summary>
    Task<bool> SetSettingsAsync(string key, string valueJson, Func<bool> stillValid, CancellationToken ct = default)
        => stillValid() ? SetSettingsAsync(key, valueJson, ct) : Task.FromResult(false);
}
