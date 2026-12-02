using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.Galahad2;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting;

public sealed class Galahad2LightingFrameWriter : IHostedService, IDisposable
{
    private const int TickPeriodMs = 200;

    private readonly LightingEngine _engine;
    private readonly Galahad2Hub _hub;
    private readonly IConfigStore _store;
    private readonly Galahad2LightingDeviceProvider _provider;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    // Tracks last canvas LED colors to commit only on change.
    private byte _lastInnerR, _lastInnerG, _lastInnerB;
    private byte _lastOuterR, _lastOuterG, _lastOuterB;
    private bool _lastWasCanvas;

    // Null forces re-commit on next firmware-mode tick even when settings are unchanged.
    private int? _lastFirmwareSig;

    private readonly FeatureGates _gates;

    public Galahad2LightingFrameWriter(LightingEngine engine, Galahad2Hub hub, IConfigStore store, Galahad2LightingDeviceProvider provider, FeatureGates? gates = null)
    {
        _engine   = engine;
        _hub      = hub;
        _store    = store;
        _provider = provider;
        _gates    = gates ?? FeatureGates.AllEnabled;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts  = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken); }
            catch { /* shutdown best-effort */ }
        }
        _cts?.Dispose();
        _cts  = null;
        _loop = null;
    }

    public void Dispose() => StopAsync(default).GetAwaiter().GetResult();

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TickPeriodMs));
        while (!ct.IsCancellationRequested)
        {
            try { Tick(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[galahad2-lighting-writer] tick exception: {ex.GetType().Name}: {ex.Message}");
            }
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Tick()
    {
        if (!_gates.Lighting) return;
        if (!_hub.IsConnected)
        {
            _lastFirmwareSig = null;
            _lastWasCanvas   = false;
            return;
        }

        var settings         = _store.Load();
        var ls               = settings.Devices.Galahad2Lighting;
        var globalBrightness = MasterBrightness.Resolve(settings);
        var brightnessRaw    = (byte)Math.Clamp((int)Math.Round(globalBrightness.CombineSteps(ls.Brightness, 4.0)), 0, 4);

        // Both rings share one wire packet: only leave the AIO alone entirely
        // once every ring is uncontrolled. A single uncontrolled ring stays on the
        // wire (TickCanvas blacks its color slot; the shared packet can't
        // omit it without also silencing the still-controlled ring). Clearing
        // both caches forces a resend on the next tick after re-enabling,
        // rather than waiting on a color or setting change that may never
        // come while an external app owns the AIO. Resolved against the
        // live zones (not the default ring ids) so a persisted custom
        // partition still gates correctly.
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        var structure = _provider.BuildStructure();
        var zones = ZoneResolution.Resolve(structure, settings);
        if (ZoneResolution.IsFullyUncontrolled(zones, uncontrolled))
        {
            _lastFirmwareSig = null;
            _lastWasCanvas   = false;
            return;
        }

        if (ls.Mode == "canvas")
        {
            _lastFirmwareSig = null;
            TickCanvas(brightnessRaw, zones, uncontrolled, settings.Devices.LightingDevicePrefs);
            return;
        }

        var mode = Galahad2LightingModes.Find(ls.Mode);
        if (mode == null)
        {
            return;
        }

        var innerOrder = DeviceColorAdjust.OrderOf(settings.Devices.LightingDevicePrefs, "lianli-aio:ring:inner");
        var outerOrder = DeviceColorAdjust.OrderOf(settings.Devices.LightingDevicePrefs, "lianli-aio:ring:outer");
        var sig = ComputeFirmwareSig(ls, brightnessRaw, innerOrder, outerOrder);
        if (_lastFirmwareSig.HasValue && sig == _lastFirmwareSig.Value)
        {
            return;
        }

        _lastWasCanvas = false;
        CommitFirmwareMode(ls, mode, brightnessRaw, innerOrder, outerOrder);
        _lastFirmwareSig = sig;
    }

    private void TickCanvas(byte brightnessRaw, System.Collections.Generic.IReadOnlyList<ResolvedZone> zones, System.Collections.Generic.IReadOnlyList<string> uncontrolled, System.Collections.Generic.Dictionary<string, LightingDevicePreference> orders)
    {
        var devices = _engine.Devices;
        byte innerR = 0, innerG = 0, innerB = 0;
        byte outerR = 0, outerG = 0, outerB = 0;
        foreach (var frame in devices)
        {
            if (frame.Id == "lianli-aio:ring:inner" && frame.LedCount > 0)
            {
                var b = frame.LedBytes;
                innerR = b[0]; innerG = b[1]; innerB = b[2];
            }
            else if (frame.Id == "lianli-aio:ring:outer" && frame.LedCount > 0)
            {
                var b = frame.LedBytes;
                outerR = b[0]; outerG = b[1]; outerB = b[2];
            }
        }
        if (ZoneResolution.IsSegmentFullyUncontrolled(zones, Galahad2LightingDeviceProvider.InnerSegment, uncontrolled))
        {
            innerR = 0; innerG = 0; innerB = 0;
        }
        if (ZoneResolution.IsSegmentFullyUncontrolled(zones, Galahad2LightingDeviceProvider.OuterSegment, uncontrolled))
        {
            outerR = 0; outerG = 0; outerB = 0;
        }

        // One color per ring goes out and every LED of the ring shows it, at the brightness step sent with it.
        ReportRing("lianli-aio:ring:inner", devices, innerR, innerG, innerB, brightnessRaw);
        ReportRing("lianli-aio:ring:outer", devices, outerR, outerG, outerB, brightnessRaw);
        DeviceColorAdjust.ReorderChannels(DeviceColorAdjust.OrderOf(orders, "lianli-aio:ring:inner"), ref innerR, ref innerG, ref innerB);
        DeviceColorAdjust.ReorderChannels(DeviceColorAdjust.OrderOf(orders, "lianli-aio:ring:outer"), ref outerR, ref outerG, ref outerB);

        if (_lastWasCanvas
            && innerR == _lastInnerR && innerG == _lastInnerG && innerB == _lastInnerB
            && outerR == _lastOuterR && outerG == _lastOuterG && outerB == _lastOuterB)
        {
            return;
        }

        // One R_BOTH (ring=2) packet: slot0=inner, slot1=outer. Matches OpenRGB SetMode_StaticColor.
        var bothColors = new byte[] { innerR, innerG, innerB, outerR, outerG, outerB };
        _hub.SendLighting(2, 0x03, brightnessRaw, 0, 0, bothColors);

        _lastInnerR = innerR; _lastInnerG = innerG; _lastInnerB = innerB;
        _lastOuterR = outerR; _lastOuterG = outerG; _lastOuterB = outerB;
        _lastWasCanvas = true;
    }

    /// <summary>Assumes the step is linear in the level the writer asked for (<see cref="MasterLevel.CombineSteps"/> over the top step); the device's own step table is not documented.</summary>
    private const double MaxBrightnessStep = 4.0;

    internal static byte AtBrightnessStep(byte channel, byte step) => (byte)(channel * (step / MaxBrightnessStep));

    private void ReportRing(string id, DeviceFrame[] devices, byte r, byte g, byte b, byte step)
    {
        if (!_engine.Live.Enabled)
        {
            return;
        }
        foreach (var frame in devices)
        {
            if (frame.Id == id && frame.LedCount > 0)
            {
                _engine.Live.ReportSolid(id, AtBrightnessStep(r, step), AtBrightnessStep(g, step), AtBrightnessStep(b, step), frame.LedCount, step == 0 ? (byte)0 : r, step == 0 ? (byte)0 : g, step == 0 ? (byte)0 : b);
                return;
            }
        }
    }

    private void CommitFirmwareMode(Galahad2LightingSettings ls, Galahad2ModeInfo mode, byte brightnessRaw, string? innerOrder, string? outerOrder)
    {
        var speed     = (byte)Math.Clamp(ls.Speed, 0, 4);
        var direction = (byte)Math.Clamp(ls.Direction, 0, 1);

        _hub.SendLighting(2, mode.WireByte, brightnessRaw, speed, direction, BuildColorBytes(ls, mode, innerOrder, outerOrder));
    }

    // staticColor: slot0 = InnerColor, slot1 = OuterColor. All other modes use ls.Colors.
    // The inner ring's color order also covers the shared palette modes: they send
    // one list for both rings, so there is no per-ring split to honor.
    internal static byte[] BuildColorBytes(Galahad2LightingSettings ls, Galahad2ModeInfo mode, string? innerOrder = null, string? outerOrder = null)
    {
        if (mode.Key == "staticColor")
        {
            var (ir, ig, ib) = ParseHex(ls.InnerColor);
            var (or2, og, ob) = ParseHex(ls.OuterColor);
            DeviceColorAdjust.ReorderChannels(innerOrder, ref ir, ref ig, ref ib);
            DeviceColorAdjust.ReorderChannels(outerOrder, ref or2, ref og, ref ob);
            return new byte[] { ir, ig, ib, or2, og, ob };
        }
        var maxColors  = mode.ColorsMax;
        var colorCount = Math.Min(ls.Colors.Count, maxColors);
        var colorBytes = new byte[colorCount * 3];
        for (var i = 0; i < colorCount; i++)
        {
            var (r, g, b) = ParseHex(ls.Colors[i]);
            DeviceColorAdjust.ReorderChannels(innerOrder, ref r, ref g, ref b);
            colorBytes[i * 3]     = r;
            colorBytes[i * 3 + 1] = g;
            colorBytes[i * 3 + 2] = b;
        }
        return colorBytes;
    }

    private static (byte r, byte g, byte b) ParseHex(string hex)
    {
        if (hex == null || hex.Length < 7 || hex[0] != '#')
        {
            return (0, 0, 0);
        }
        if (!byte.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, null, out var r)
            || !byte.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, null, out var g)
            || !byte.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, null, out var b))
        {
            return (0, 0, 0);
        }
        return (r, g, b);
    }

    private static int ComputeFirmwareSig(Galahad2LightingSettings ls, byte brightnessRaw, string? innerOrder, string? outerOrder)
    {
        var hc = new HashCode();
        hc.Add(ls.Mode);
        hc.Add(ls.Speed);
        hc.Add(ls.Direction);
        hc.Add(brightnessRaw);
        hc.Add(ls.InnerColor);
        hc.Add(ls.OuterColor);
        hc.Add(innerOrder);
        hc.Add(outerOrder);
        foreach (var c in ls.Colors)
        {
            hc.Add(c);
        }
        return hc.ToHashCode();
    }
}
