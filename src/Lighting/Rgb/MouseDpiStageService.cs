using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting.Rgb;

public enum MouseDpiOutcome
{
    Ok,
    NotFound,
    NotConnected,
    /// <summary>The device is not a host-DPI mouse, or the mouse keeps its own stages.</summary>
    NotEditable,
    Invalid,
}

public sealed record MouseDpiState(OpenRgbDpiInfo Info, IReadOnlyList<DpiStage> Stages, bool Custom, bool? Applied);

public readonly record struct MouseDpiResult(MouseDpiOutcome Outcome, string? Message, MouseDpiState? State);

/// <summary>
/// Keeps the DPI stages of mice that refuse the stage properties. The stages persist per device stable id;
/// the daemon holds them in memory only, so they are pushed after every detection, rescan and daemon restart,
/// and on every edit.
/// </summary>
public sealed class MouseDpiStageService
{
    /// <summary>OpenRGB device type of a mouse.</summary>
    internal const uint MouseType = 6;

    private readonly Func<IReadOnlyList<RgbDevice>> _devices;
    private readonly IConfigStore _store;
    private readonly IOpenRgbDpiTransport _transport;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // (connection generation, controller address) pairs already settled: pushed, unsupported or not needed.
    private readonly HashSet<(int Generation, int Address)> _settled = new();

    public MouseDpiStageService(Func<IReadOnlyList<RgbDevice>> devices, IConfigStore store, IOpenRgbDpiTransport transport)
    {
        _devices = devices;
        _store = store;
        _transport = transport;
    }

    public async Task<MouseDpiResult> GetAsync(string deviceId, CancellationToken ct)
    {
        var device = FindMouse(deviceId);
        if (device is null)
        {
            return new MouseDpiResult(MouseDpiOutcome.NotFound, "device not found", null);
        }
        var infoResult = await _transport.GetDpiInfoAsync(device.Address, ct).ConfigureAwait(false);
        if (infoResult.Outcome == OpenRgbDpiOutcome.Ok && infoResult.Info is { } info)
        {
            return new MouseDpiResult(MouseDpiOutcome.Ok, null, BuildState(deviceId, info, applied: null));
        }
        return infoResult.Outcome == OpenRgbDpiOutcome.Unsupported
            ? new MouseDpiResult(MouseDpiOutcome.NotEditable, "this device has no host DPI stages", null)
            : new MouseDpiResult(MouseDpiOutcome.NotConnected, "OpenRGB is not connected", null);
    }

    /// <summary>Validates and stores <paramref name="stages"/> (null resets to the defaults), then pushes them.</summary>
    public async Task<MouseDpiResult> SetAsync(string deviceId, IReadOnlyList<DpiStage>? stages, CancellationToken ct)
    {
        var device = FindMouse(deviceId);
        if (device is null)
        {
            return new MouseDpiResult(MouseDpiOutcome.NotFound, "device not found", null);
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var infoResult = await _transport.GetDpiInfoAsync(device.Address, ct).ConfigureAwait(false);
            if (infoResult.Outcome == OpenRgbDpiOutcome.Unsupported)
            {
                return new MouseDpiResult(MouseDpiOutcome.NotEditable, "this device has no host DPI stages", null);
            }
            if (infoResult.Outcome != OpenRgbDpiOutcome.Ok || infoResult.Info is not { } info)
            {
                return new MouseDpiResult(MouseDpiOutcome.NotConnected, "OpenRGB is not connected", null);
            }
            if (!info.Needed)
            {
                return new MouseDpiResult(MouseDpiOutcome.NotEditable, "this mouse keeps its own DPI stages", null);
            }
            if (stages is not null && Validate(stages, info) is { } problem)
            {
                return new MouseDpiResult(MouseDpiOutcome.Invalid, problem, null);
            }
            _store.Update(s =>
            {
                if (stages is null)
                {
                    s.Devices.OpenRgbMouseDpiStages.Remove(deviceId);
                    return;
                }
                var list = new List<MouseDpiStageEntry>(stages.Count);
                foreach (var st in stages)
                {
                    list.Add(new MouseDpiStageEntry { Dpi = st.Dpi, Color = st.ColorHex });
                }
                s.Devices.OpenRgbMouseDpiStages[deviceId] = list;
            });
            var effective = stages ?? info.Defaults;
            var outcome = await _transport.SetDpiStagesAsync(device.Address, effective, ct).ConfigureAwait(false);
            var applied = outcome == OpenRgbDpiOutcome.Ok;
            if (applied)
            {
                _settled.Add((_transport.ConnectionGeneration, device.Address));
            }
            else
            {
                _settled.Remove((_transport.ConnectionGeneration, device.Address));
            }
            return new MouseDpiResult(MouseDpiOutcome.Ok, null, BuildState(deviceId, info, applied));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Pushes the stored (else default) stages to every mouse that needs host stages and was not settled on
    /// this daemon connection. A transport failure leaves the mouse unsettled so the next pass retries.
    /// </summary>
    public async Task SyncAsync(CancellationToken ct)
    {
        var generation = _transport.ConnectionGeneration;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _settled.RemoveWhere(k => k.Generation != generation);
            foreach (var device in _devices())
            {
                if (device.Type != MouseType || _settled.Contains((generation, device.Address)))
                {
                    continue;
                }
                var infoResult = await _transport.GetDpiInfoAsync(device.Address, ct).ConfigureAwait(false);
                if (infoResult.Outcome is OpenRgbDpiOutcome.Failed or OpenRgbDpiOutcome.UnknownController)
                {
                    continue;
                }
                if (infoResult.Outcome != OpenRgbDpiOutcome.Ok || infoResult.Info is not { Needed: true } info)
                {
                    _settled.Add((generation, device.Address));
                    continue;
                }
                var stages = EffectiveStages(device.StableId, info);
                var outcome = await _transport.SetDpiStagesAsync(device.Address, stages, ct).ConfigureAwait(false);
                if (outcome == OpenRgbDpiOutcome.Ok)
                {
                    _settled.Add((generation, device.Address));
                    ServiceLog.Info($"[dpi-stages] {device.Name}: {stages.Count} stage(s) pushed");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static string? Validate(IReadOnlyList<DpiStage> stages, OpenRgbDpiInfo info)
    {
        if (stages.Count == 0)
        {
            return "at least one stage is required";
        }
        if (stages.Count > info.MaxStages)
        {
            return $"at most {info.MaxStages} stages";
        }
        for (var i = 0; i < stages.Count; i++)
        {
            if (!DpiInRange(stages[i].Dpi, info))
            {
                return $"stage {i + 1}: dpi must be {info.MinDpi}..{info.MaxDpi}" + (info.StepDpi > 1 ? $" in steps of {info.StepDpi}" : "");
            }
        }
        return null;
    }

    private static bool DpiInRange(int dpi, OpenRgbDpiInfo info) =>
        dpi >= info.MinDpi && dpi <= info.MaxDpi && (info.StepDpi <= 1 || (dpi - info.MinDpi) % info.StepDpi == 0);

    private IReadOnlyList<DpiStage> EffectiveStages(string deviceId, OpenRgbDpiInfo info, out bool custom)
    {
        custom = false;
        if (_store.Load().Devices.OpenRgbMouseDpiStages.TryGetValue(deviceId, out var stored) && stored.Count > 0)
        {
            var list = new List<DpiStage>(stored.Count);
            foreach (var e in stored)
            {
                if (!DpiStage.TryParseColor(e.Color, out var r, out var g, out var b))
                {
                    list = null;
                    break;
                }
                list.Add(new DpiStage(e.Dpi, r, g, b));
            }
            // A stored list the mouse's limits no longer accept falls back to the defaults rather than failing the push.
            if (list is not null && Validate(list, info) is null)
            {
                custom = true;
                return list;
            }
        }
        return info.Defaults;
    }

    private IReadOnlyList<DpiStage> EffectiveStages(string deviceId, OpenRgbDpiInfo info) => EffectiveStages(deviceId, info, out _);

    private MouseDpiState BuildState(string deviceId, OpenRgbDpiInfo info, bool? applied)
    {
        var stages = EffectiveStages(deviceId, info, out var custom);
        return new MouseDpiState(info, stages, custom, applied);
    }

    private RgbDevice? FindMouse(string deviceId)
    {
        foreach (var d in _devices())
        {
            if (d.Type == MouseType && d.StableId == deviceId)
            {
                return d;
            }
        }
        return null;
    }
}

/// <summary>Pushes stored DPI stages to the daemon shortly after a mouse appears or the daemon restarts.</summary>
public sealed class MouseDpiStageWorker : BackgroundService
{
    internal static readonly TimeSpan Period = TimeSpan.FromSeconds(3);

    private readonly MouseDpiStageService _service;
    private readonly RgbBridge _bridge;

    public MouseDpiStageWorker(MouseDpiStageService service, RgbBridge bridge)
    {
        _service = service;
        _bridge = bridge;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Period, stoppingToken).ConfigureAwait(false);
                if (_bridge.IsActive && _bridge.IsConnected)
                {
                    await _service.SyncAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[dpi-stages] sync failed: {ex.Message}");
            }
        }
    }
}
