using System;
using System.Linq;
using System.Collections.Generic;
using Nexus.Service.Devices;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Models.Devices;
using Nexus.Service.Peripherals.Nzxt;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting;

/// <summary>
/// Aggregates the OpenRGB-backed lighting devices (motherboard, RAM, AIO, etc.) with NP50 + MiniHub hub devices behind a
/// single <see cref="ILightingDeviceProvider"/> so the /devices/lighting-devices/* routes and the React lighting page don't
/// have to know there's more than one source. Routes by id prefix: anything starting with <c>np50:</c> or <c>minihub:</c>
/// goes to the matching hub provider; everything else stays on the OpenRGB provider. Also the layout authority - applies
/// <see cref="CanvasGridLayout"/> to every device without a persisted layout and mirrors the result into engine frames so
/// running effects sample from the same rectangles the SPA shows. Mirrors <see cref="Cooling.CompositeFanControlProvider"/>.
/// </summary>
public sealed class CompositeLightingDeviceProvider : ILightingDeviceProvider
{
    private readonly ILightingDeviceProvider _openRgb;
    private readonly Np50LightingDeviceProvider _np50;
    private readonly MiniHubLightingDeviceProvider _miniHub;
    private readonly SmartHubLightingDeviceProvider _smartHub;
    private readonly CnvsLightingDeviceProvider _cnvs;
    private readonly QSeriesLightingDeviceProvider _qseries;
    private readonly KeebLightingDeviceProvider _keeb;
    private readonly IbpPeripheralLightingDeviceProvider _ibp;
    private readonly LianLiLightingDeviceProvider _lianLi;
    private readonly Slv3LightingDeviceProvider _lianLiWireless;
    private readonly FlexLightingDeviceProvider _flex;
    private readonly CorsairLinkLightingDeviceProvider _corsair;
    private readonly StrimerLightingDeviceProvider _strimer;
    private readonly Galahad2LightingDeviceProvider _galahad2;
    private readonly NollieLightingDeviceProvider _nollie;
    private readonly KrakenLightingDeviceProvider _kraken;
    private readonly HydroShift2LightingDeviceProvider _hydroShift2;
    private readonly HydroShift2CurveLightingDeviceProvider _hydroShift2Curve;
    private readonly Galahad2LcdLightingProvider _galahad2Lcd;
    private readonly HydroShiftLcdLightingProvider _hydroShiftLcd;
    private readonly AsiahorseUmbraLightingDeviceProvider _umbra;
    private readonly GalleonSdLightingDeviceProvider _galleon;
    private readonly Y70GtLightingDeviceProvider _y70Gt;
    private readonly Peripherals.LianLiTl.TlFanHub _tl;
    private readonly Nexus.Service.Lighting.Smart.SmartLightProvider _smart;
    private readonly IConfigStore _store;
    private readonly LightingEngine _engine;

    public CompositeLightingDeviceProvider(
        ILightingDeviceProvider openRgb,
        Np50LightingDeviceProvider np50,
        MiniHubLightingDeviceProvider miniHub,
        SmartHubLightingDeviceProvider smartHub,
        CnvsLightingDeviceProvider cnvs,
        QSeriesLightingDeviceProvider qseries,
        KeebLightingDeviceProvider keeb,
        IbpPeripheralLightingDeviceProvider ibp,
        LianLiLightingDeviceProvider lianLi,
        Slv3LightingDeviceProvider lianLiWireless,
        FlexLightingDeviceProvider flex,
        CorsairLinkLightingDeviceProvider corsair,
        StrimerLightingDeviceProvider strimer,
        Galahad2LightingDeviceProvider galahad2,
        NollieLightingDeviceProvider nollie,
        KrakenLightingDeviceProvider kraken,
        HydroShift2LightingDeviceProvider hydroShift2,
        HydroShift2CurveLightingDeviceProvider hydroShift2Curve,
        Galahad2LcdLightingProvider galahad2Lcd,
        HydroShiftLcdLightingProvider hydroShiftLcd,
        AsiahorseUmbraLightingDeviceProvider umbra,
        GalleonSdLightingDeviceProvider galleon,
        Y70GtLightingDeviceProvider y70Gt,
        Peripherals.LianLiTl.TlFanHub tl,
        Nexus.Service.Lighting.Smart.SmartLightProvider smart,
        IConfigStore store,
        LightingEngine engine)
    {
        _openRgb  = openRgb;
        _np50     = np50;
        _miniHub  = miniHub;
        _smartHub = smartHub;
        _cnvs     = cnvs;
        _qseries  = qseries;
        _keeb     = keeb;
        _ibp      = ibp;
        _lianLi   = lianLi;
        _lianLiWireless = lianLiWireless;
        _flex = flex;
        _flex.DefaultRects = FlexDefaultRects;
        _corsair  = corsair;
        _strimer  = strimer;
        _galahad2 = galahad2;
        _nollie   = nollie;
        _kraken   = kraken;
        _hydroShift2 = hydroShift2;
        _hydroShift2Curve = hydroShift2Curve;
        _galahad2Lcd = galahad2Lcd;
        _hydroShiftLcd = hydroShiftLcd;
        _umbra    = umbra;
        _galleon  = galleon;
        _y70Gt    = y70Gt;
        _tl       = tl;
        _smart    = smart;
        _store    = store;
        _engine   = engine;
    }

    /// <summary>Points the cards a first-party provider emits for third-party hardware at the handler whose gate claims that hardware; the conflict UI folds them into the handler's row. OpenRGB cards carry competing-app ids instead, resolved by vendor string in <see cref="Rgb.OpenRgbZoneSupport.BuildCards"/>.</summary>
    private static void TagControlHandler(List<LightingDevice> cards, string handlerId)
    {
        foreach (var card in cards)
        {
            card.ControlHandlerId = handlerId;
        }
    }

    /// <summary>
    /// The TL controller has no per-LED path, so while connected it gets one card that only points at its device page.
    /// The protocol carries no LED count, so the count is the fan total, floored to a positive value so the page does not
    /// read the card as a failed detection.
    /// </summary>
    internal static LightingDevice? BuildTlCard(bool connected, Peripherals.LianLiTl.TlHubSnapshot snapshot, NexusSettings settings)
    {
        if (!connected)
        {
            return null;
        }
        const string id = "lianli-tl";
        var fans = 0;
        foreach (var count in snapshot.PortFanCounts)
        {
            fans += count;
        }
        var ledCount = Math.Max(1, fans);
        settings.Lighting.DeviceLayouts.TryGetValue(id, out var layout);
        settings.Devices.LightingDevicePrefs.TryGetValue(id, out var pref);
        return new LightingDevice
        {
            Brand = "Lian Li",
            Id = id,
            DeviceId = id,
            ParentDeviceId = id,
            Name = Devices.Handlers.LianLiTlHandler.DisplayName,
            Type = "ledstrip",
            IconType = "fan",
            LedsOn = !settings.Devices.DisabledLightingDevices.Contains(id),
            Brightness = pref?.Brightness ?? 100,
            Hue = pref?.Hue ?? 0f,
            Saturation = pref?.Saturation ?? 1f,
            LedCount = ledCount,
            EnabledLedCount = ledCount,
            CanvasX = layout?.X ?? 0f,
            CanvasY = layout?.Y ?? 0f,
            CanvasW = layout?.W ?? 80f,
            CanvasH = layout?.H ?? 80f,
            CanvasRotation = ((((layout?.Rotation ?? 0) % 360) + 360) % 360),
            ZoneIndex = 0,
            ZoneType = "linear",
            ControlHandlerId = id,
            DevicePageReason = settings.Devices.TlLighting.ArgbSync ? LightingDevice.ReasonArgbInput : LightingDevice.ReasonFirmware,
        };
    }

    /// <summary>
    /// With the TL fans off the sync cable input, a board header whose chain is all
    /// TL fans drives nothing those fans show, so its cards point at the TL page.
    /// </summary>
    internal static void MarkIdleTlHeaderChains(List<LightingDevice> cards, bool tlConnected, NexusSettings settings)
    {
        if (!tlConnected || settings.Devices.TlLighting.ArgbSync)
        {
            return;
        }
        foreach (var card in cards)
        {
            if (card.DevicePageReason is null
                && settings.Devices.PortChains.TryGetValue(Zones.ZoneResolution.ChainKey(card.DeviceId, 0), out var chain)
                && TlArgbSyncSizer.IsTlChain(chain))
            {
                card.DevicePageReason = LightingDevice.ReasonFirmware;
                card.DevicePageId = "lianli-tl";
            }
        }
    }

    public bool IsConnected => _openRgb.IsConnected || _np50.IsConnected || _miniHub.IsConnected || _smartHub.IsConnected || _cnvs.IsConnected || _qseries.IsConnected || _keeb.IsConnected || _ibp.IsConnected || _lianLi.IsConnected || _lianLiWireless.IsConnected || _flex.IsConnected || _corsair.IsConnected || _strimer.IsConnected || _galahad2.IsConnected || _nollie.IsConnected || _kraken.IsConnected || _hydroShift2.IsConnected || _hydroShift2Curve.IsConnected || _galahad2Lcd.IsConnected || _hydroShiftLcd.IsConnected || _umbra.IsConnected || _galleon.IsConnected || _y70Gt.IsConnected || _smart.IsConnected;

    public GetLightingDevicesResponse GetAll() => Listing(mirrorIntoEngine: true);

    private GetLightingDevicesResponse Listing(bool mirrorIntoEngine)
    {
        var rgb = _openRgb.GetAll();

        // Filter out OpenRGB's NP50/MiniHub/CNVS entries when our own
        // providers are live. nexus-service now opens those COM ports
        // exclusively for hub control; OpenRGB's entries become zombies
        // the animation system can't push frames to.
        if (rgb.Devices.Count > 0)
        {
            if (_np50.IsConnected)
            {
                rgb.Devices.RemoveAll(d =>
                    d.Name.Contains("Nexus Portal NP50", StringComparison.OrdinalIgnoreCase) ||
                    d.Name.Contains("HYTE NP50", StringComparison.OrdinalIgnoreCase));
            }
            if (_miniHub.IsConnected)
            {
                rgb.Devices.RemoveAll(d =>
                    d.Name.Contains("MiniHub", StringComparison.OrdinalIgnoreCase) ||
                    d.Name.Contains("HYTE Mini", StringComparison.OrdinalIgnoreCase));
            }
            if (_smartHub.IsConnected)
            {
                rgb.Devices.RemoveAll(d =>
                    d.Name.Contains("Smart Hub", StringComparison.OrdinalIgnoreCase) ||
                    d.Name.Contains("SmartHub", StringComparison.OrdinalIgnoreCase));
            }
            if (_cnvs.IsConnected)
            {
                // OpenRGB exposes CNVS as "HYTE CNVS" (mousemat). Strip it so
                // the lighting page doesn't show two CNVS cards (zombie OpenRGB
                // entry + our live one).
                rgb.Devices.RemoveAll(d =>
                    d.Name.Contains("HYTE CNVS", StringComparison.OrdinalIgnoreCase) ||
                    d.Name.Contains("HYTE Mousemat", StringComparison.OrdinalIgnoreCase));
            }
            // Strip OpenRGB's inert Q-series zombie by the COM PORT the hub holds, not by
            // device name. OpenRGB reaches the HYTE coolers over serial and reports the port
            // as its location (StableId "openrgb-l-COM4"); matching that id survives OpenRGB
            // renaming the device, where a name substring match ("HYTE Q60" vs the actual
            // "HYTE THICC Q60") breaks.
            var qseriesZombieId = _qseries.OwnedOpenRgbDeviceId;
            if (qseriesZombieId is not null)
            {
                rgb.Devices.RemoveAll(d => string.Equals(d.Id, qseriesZombieId, StringComparison.OrdinalIgnoreCase));
            }
        }

        var hub = _np50.GetAll();
        if (hub.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || hub.IsInit;
            rgb.Devices.AddRange(hub.Devices);
        }
        var mini = _miniHub.GetAll();
        if (mini.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || mini.IsInit;
            rgb.Devices.AddRange(mini.Devices);
        }
        var nollie = _nollie.GetAll();
        if (nollie.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || nollie.IsInit;
            rgb.Devices.AddRange(nollie.Devices);
        }
        var smart = _smartHub.GetAll();
        if (smart.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || smart.IsInit;
            rgb.Devices.AddRange(smart.Devices);
        }
        var cnvs = _cnvs.GetAll();
        if (cnvs.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || cnvs.IsInit;
            rgb.Devices.AddRange(cnvs.Devices);
        }
        var qseries = _qseries.GetAll();
        if (qseries.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || qseries.IsInit;
            rgb.Devices.AddRange(qseries.Devices);
        }
        var keeb = _keeb.GetAll();
        if (keeb.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || keeb.IsInit;
            rgb.Devices.AddRange(keeb.Devices);
        }
        var ibp = _ibp.GetAll();
        if (ibp.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || ibp.IsInit;
            rgb.Devices.AddRange(ibp.Devices);
        }
        var lianLi = _lianLi.GetAll();
        if (lianLi.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || lianLi.IsInit;
            // Each card belongs to its own hub's control toggle.
            foreach (var card in lianLi.Devices) card.ControlHandlerId = card.ParentDeviceId;
            rgb.Devices.AddRange(lianLi.Devices);
        }
        var lianLiWireless = _lianLiWireless.GetAll();
        if (lianLiWireless.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || lianLiWireless.IsInit;
            TagControlHandler(lianLiWireless.Devices, "lianli-wireless");
            rgb.Devices.AddRange(lianLiWireless.Devices);
        }
        var flex = _flex.GetAll();
        if (flex.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || flex.IsInit;
            TagControlHandler(flex.Devices, "lianli-flex");
            rgb.Devices.AddRange(flex.Devices);
        }
        var corsair = _corsair.GetAll();
        if (corsair.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || corsair.IsInit;
            TagControlHandler(corsair.Devices, "corsair");
            rgb.Devices.AddRange(corsair.Devices);
        }
        var strimer = _strimer.GetAll();
        if (strimer.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || strimer.IsInit;
            TagControlHandler(strimer.Devices, "strimer");
            rgb.Devices.AddRange(strimer.Devices);
        }
        var galahad2 = _galahad2.GetAll();
        if (galahad2.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || galahad2.IsInit;
            TagControlHandler(galahad2.Devices, "lianli-aio");
            rgb.Devices.AddRange(galahad2.Devices);
        }
        var kraken = _kraken.GetAll();
        if (kraken.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || kraken.IsInit;
            TagControlHandler(kraken.Devices, KrakenHub.DeviceId);
            rgb.Devices.AddRange(kraken.Devices);
        }
        var hydroShift2 = _hydroShift2.GetAll();
        if (hydroShift2.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || hydroShift2.IsInit;
            TagControlHandler(hydroShift2.Devices, Peripherals.BulkPanels.HydroShift2LcdDriver.Id);
            rgb.Devices.AddRange(hydroShift2.Devices);
        }
        var hydroShift2Curve = _hydroShift2Curve.GetAll();
        if (hydroShift2Curve.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || hydroShift2Curve.IsInit;
            TagControlHandler(hydroShift2Curve.Devices, Peripherals.BulkPanels.HydroShift2CurveLcdDriver.Id);
            rgb.Devices.AddRange(hydroShift2Curve.Devices);
        }
        var galahad2Lcd = _galahad2Lcd.GetAll();
        if (galahad2Lcd.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || galahad2Lcd.IsInit;
            TagControlHandler(galahad2Lcd.Devices, Galahad2LcdLightingProvider.DeviceId);
            rgb.Devices.AddRange(galahad2Lcd.Devices);
        }
        var hydroShiftLcd = _hydroShiftLcd.GetAll();
        if (hydroShiftLcd.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || hydroShiftLcd.IsInit;
            TagControlHandler(hydroShiftLcd.Devices, HydroShiftLcdLightingProvider.DeviceId);
            rgb.Devices.AddRange(hydroShiftLcd.Devices);
        }
        var umbra = _umbra.GetAll();
        if (umbra.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || umbra.IsInit;
            TagControlHandler(umbra.Devices, AsiahorseUmbraLightingDeviceProvider.DeviceId);
            rgb.Devices.AddRange(umbra.Devices);
        }
        var galleon = _galleon.GetAll();
        if (galleon.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || galleon.IsInit;
            rgb.Devices.AddRange(galleon.Devices);
        }
        var y70Gt = _y70Gt.GetAll();
        if (y70Gt.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || y70Gt.IsInit;
            rgb.Devices.AddRange(y70Gt.Devices);
        }
        if (BuildTlCard(_tl.IsConnected, _tl.Snapshot, _store.Load()) is { } tlCard)
        {
            rgb.Devices.Add(tlCard);
        }
        var smartLights = _smart.GetAll();
        if (smartLights.Devices.Count > 0)
        {
            rgb.IsInit = rgb.IsInit || smartLights.IsInit;
            rgb.Devices.AddRange(smartLights.Devices);
        }

        // Non-partitionable cards (hub ports, smart lights, CNVS, Q-series)
        // are their own single-zone devices: the modal routing target is the
        // card itself and zone management stays hidden (ZoneCustomizable
        // keeps its default false; their structures set Partitionable=false).
        // Partition-aware providers set DeviceId and EnabledLedCount
        // themselves; everything else resolves disables here through the
        // identity context, on the one settings snapshot this call loads.
        var settings = _store.Load();
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;
        foreach (var dev in rgb.Devices)
        {
            if (dev.DeviceId.Length == 0)
            {
                dev.DeviceId = dev.Id;
                dev.EnabledLedCount = Nexus.Service.Lighting.Zones.ZoneResolution.CountEnabled(
                    structure: null, zone: null, dev.Id, dev.LedCount, zoneHint: 0, settings);
            }
            dev.Controlled = uncontrolled.Count == 0 || !uncontrolled.Contains(dev.Id);
        }
        MarkIdleTlHeaderChains(rgb.Devices, _tl.IsConnected, settings);

        // Must run AFTER the CNVS / NP50 / MiniHub merges so newly-added hub devices also pick up a default slot.
        ApplyDefaultLayouts(rgb.Devices, settings);

        ApplyAreaSampling(_engine, rgb.Devices, settings);

        // Mirror into engine frames so running effects sample from the same rectangles. Without this, RgbBridge's
        // existing-frame-wins rule would pin pre-grid coordinates in memory. O(N²), trivial for typical N (<30).
        if (mirrorIntoEngine)
        {
            foreach (var frame in _engine.Devices)
            {
                for (var i = 0; i < rgb.Devices.Count; i++)
                {
                    var dev = rgb.Devices[i];
                    if (dev.Id != frame.Id) continue;
                    frame.X = dev.CanvasX; frame.Y = dev.CanvasY; frame.W = dev.CanvasW; frame.H = dev.CanvasH;
                    break;
                }
            }
        }
        return rgb;
    }

    /// <summary>Stamps each card with its sampling mode and, for a cell mode, the nearest-LED cells of the engine frame it is sampled from. Read only: the engine follows the same settings dictionary through its mode source.</summary>
    internal static void ApplyAreaSampling(LightingEngine engine, List<LightingDevice> devices, NexusSettings settings)
    {
        var modes = settings.Devices.SamplingModes;
        var colorModes = settings.Devices.ColorSamplingModes;
        var frames = engine.Devices;
        foreach (var dev in devices)
        {
            dev.ColorSampling = ColorSamplings.Name(ColorSamplings.Of(colorModes, dev.Id));
            var mode = SamplingModes.Of(modes, dev.Id);
            dev.Sampling = SamplingModes.Name(mode);
            if (mode == SamplingMode.Led)
            {
                continue;
            }
            DeviceFrame? frame = null;
            foreach (var f in frames)
            {
                if (f.Id == dev.Id)
                {
                    frame = f;
                    break;
                }
            }
            // Exactly what the engine samples for this card id (frames are created under their card's id). A card with no
            // frame is never sampled, so its cells are all empty; the list always has LedCount entries.
            dev.AreaCells = engine.AreaCellsForCard(frame, dev.LedCount, mode);
        }
    }

    /// <summary>
    /// Gives every device without a persisted layout its default rect: the whole canvas on a
    /// <see cref="NexusSettings.MaximizedCanvasDefaults"/> install, else a grid slot. The grid's totalCount counts
    /// persisted devices too so the slot for any one device is stable across calls (resetting one card doesn't
    /// shuffle the others).
    /// </summary>
    internal static void ApplyDefaultLayouts(List<LightingDevice> devices, NexusSettings settings)
    {
        var layouts = settings.Lighting.DeviceLayouts;
        // One slot per device, except that all zones of one Flex fan share the fan's slot (the fan lands
        // on the canvas as one block, its LEDs sit in it by position). With no Flex device this is the
        // plain one-slot-per-device grid.
        var slotOf = new int[devices.Count];
        var flexSlots = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        for (var i = 0; i < devices.Count; i++)
        {
            var fan = FlexFanKey(devices[i].Id);
            if (fan is not null && flexSlots.TryGetValue(fan, out var shared))
            {
                slotOf[i] = shared;
                continue;
            }
            slotOf[i] = total;
            if (fan is not null)
            {
                flexSlots[fan] = total;
            }
            total++;
        }
        for (var i = 0; i < devices.Count; i++)
        {
            var dev = devices[i];
            if (layouts.ContainsKey(dev.Id)) continue;
            var (x, y, w, h) = settings.MaximizedCanvasDefaults ? CanvasGridLayout.Full : CanvasGridLayout.Slot(slotOf[i], total);
            dev.CanvasX = x; dev.CanvasY = y; dev.CanvasW = w; dev.CanvasH = h;
        }
    }

    /// <summary>"lianli-flex:{MAC}" for a Flex zone id (the zones of one fan share it), else null.</summary>
    internal static string? FlexFanKey(string id)
    {
        if (!IsFlexId(id))
        {
            return null;
        }
        var second = id.IndexOf(':', "lianli-flex:".Length);
        return second < 0 ? id : id[..second];
    }

    /// <summary>
    /// The grid rect of every Flex zone without a saved layout, from one listing that does not touch the
    /// engine's frames (the Flex provider asks while it builds them).
    /// </summary>
    private IReadOnlyDictionary<string, (float x, float y, float w, float h)> FlexDefaultRects()
    {
        var saved = _store.Load().Lighting.DeviceLayouts;
        var rects = new Dictionary<string, (float, float, float, float)>(StringComparer.Ordinal);
        foreach (var device in Listing(mirrorIntoEngine: false).Devices)
        {
            if (IsFlexId(device.Id) && !saved.ContainsKey(device.Id))
            {
                rects[device.Id] = (device.CanvasX, device.CanvasY, device.CanvasW, device.CanvasH);
            }
        }
        return rects;
    }

    public void SetDisabled(IReadOnlyList<string> ids)
    {
        // Per-id routing: split the ids and dispatch each batch to its owner.
        // Keeps each provider's "I own these ids" invariants intact.
        var rgbIds        = new List<string>(ids.Count);
        var np50Ids       = new List<string>(ids.Count);
        var miniIds       = new List<string>(ids.Count);
        var smartIds      = new List<string>(ids.Count);
        var cnvsIds       = new List<string>(ids.Count);
        var qseriesIds    = new List<string>(ids.Count);
        var keebIds       = new List<string>(ids.Count);
        var ibpIds        = new List<string>(ids.Count);
        var lianLiIds     = new List<string>(ids.Count);
        var lianLiWirelessIds = new List<string>(ids.Count);
        var flexIds = new List<string>(ids.Count);
        var corsairIds    = new List<string>(ids.Count);
        var strimerIds    = new List<string>(ids.Count);
        var galahad2Ids   = new List<string>(ids.Count);
        var krakenIds     = new List<string>(ids.Count);
        var hydroShift2Ids = new List<string>(ids.Count);
        var hydroShift2CurveIds = new List<string>(ids.Count);
        var galahad2LcdIds = new List<string>(ids.Count);
        var hydroShiftLcdIds = new List<string>(ids.Count);
        var umbraIds      = new List<string>(ids.Count);
        var galleonIds    = new List<string>(ids.Count);
        var y70GtIds      = new List<string>(ids.Count);
        var smartLightIds = new List<string>(ids.Count);
        foreach (var id in ids)
        {
            if (IsNp50Id(id))           np50Ids.Add(id);
            else if (IsMiniHubId(id))   miniIds.Add(id);
            else if (IsSmartHubId(id))  smartIds.Add(id);
            else if (IsCnvsId(id))      cnvsIds.Add(id);
            else if (IsQSeriesId(id))   qseriesIds.Add(id);
            else if (IsKeebId(id))      keebIds.Add(id);
            else if (IsIbpId(id))       ibpIds.Add(id);
            else if (IsLianLiId(id))    lianLiIds.Add(id);
            else if (IsLianLiWirelessId(id)) lianLiWirelessIds.Add(id);
            else if (IsFlexId(id))      flexIds.Add(id);
            else if (IsCorsairId(id))   corsairIds.Add(id);
            else if (IsStrimerId(id))   strimerIds.Add(id);
            else if (IsGalahad2Id(id))  galahad2Ids.Add(id);
            else if (IsKrakenId(id))    krakenIds.Add(id);
            else if (HydroShift2LightingDeviceProvider.IsHydroShift2Id(id)) hydroShift2Ids.Add(id);
            else if (HydroShift2CurveLightingDeviceProvider.IsHydroShift2CurveId(id)) hydroShift2CurveIds.Add(id);
            else if (Galahad2LcdLightingProvider.IsGalahad2LcdId(id)) galahad2LcdIds.Add(id);
            else if (HydroShiftLcdLightingProvider.IsHydroShiftLcdId(id)) hydroShiftLcdIds.Add(id);
            else if (AsiahorseUmbraLightingDeviceProvider.IsUmbraId(id)) umbraIds.Add(id);
            else if (GalleonSdLightingDeviceProvider.IsGalleonId(id)) galleonIds.Add(id);
            else if (Y70GtLightingDeviceProvider.IsY70GtId(id)) y70GtIds.Add(id);
            else if (_smart.Owns(id))   smartLightIds.Add(id);
            else                        rgbIds.Add(id);
        }
        if (rgbIds.Count > 0)        _openRgb.SetDisabled(rgbIds);
        if (np50Ids.Count > 0)       _np50.SetDisabled(np50Ids);
        if (miniIds.Count > 0)       _miniHub.SetDisabled(miniIds);
        if (smartIds.Count > 0)      _smartHub.SetDisabled(smartIds);
        if (cnvsIds.Count > 0)       _cnvs.SetDisabled(cnvsIds);
        if (qseriesIds.Count > 0)    _qseries.SetDisabled(qseriesIds);
        if (keebIds.Count > 0)       _keeb.SetDisabled(keebIds);
        if (ibpIds.Count > 0)        _ibp.SetDisabled(ibpIds);
        if (lianLiIds.Count > 0)     _lianLi.SetDisabled(lianLiIds);
        if (lianLiWirelessIds.Count > 0) _lianLiWireless.SetDisabled(lianLiWirelessIds);
        if (flexIds.Count > 0)       _flex.SetDisabled(flexIds);
        if (corsairIds.Count > 0)    _corsair.SetDisabled(corsairIds);
        if (strimerIds.Count > 0)    _strimer.SetDisabled(strimerIds);
        if (galahad2Ids.Count > 0)   _galahad2.SetDisabled(galahad2Ids);
        if (krakenIds.Count > 0)     _kraken.SetDisabled(krakenIds);
        if (hydroShift2Ids.Count > 0) _hydroShift2.SetDisabled(hydroShift2Ids);
        if (hydroShift2CurveIds.Count > 0) _hydroShift2Curve.SetDisabled(hydroShift2CurveIds);
        if (galahad2LcdIds.Count > 0) _galahad2Lcd.SetDisabled(galahad2LcdIds);
        if (hydroShiftLcdIds.Count > 0) _hydroShiftLcd.SetDisabled(hydroShiftLcdIds);
        if (umbraIds.Count > 0)      _umbra.SetDisabled(umbraIds);
        if (galleonIds.Count > 0)    _galleon.SetDisabled(galleonIds);
        if (y70GtIds.Count > 0)      _y70Gt.SetDisabled(y70GtIds);
        if (smartLightIds.Count > 0) _smart.SetDisabled(smartLightIds);
    }

    public void SetPower(string id, bool on) { Pick(id).SetPower(id, on); }
    public void SetBrightness(string id, int brightness) { Pick(id).SetBrightness(id, brightness); }
    public void SetHue(string id, float hue) { Pick(id).SetHue(id, hue); }
    public void SetSaturation(string id, float saturation) { Pick(id).SetSaturation(id, saturation); }
    public void SetZoneLedCount(string id, int count) { Pick(id).SetZoneLedCount(id, count); }
    public void Identify(string id, int durationMs) { Pick(id).Identify(id, durationMs); }

    private ILightingDeviceProvider Pick(string id)
        => IsNp50Id(id)      ? _np50
        : IsMiniHubId(id)    ? _miniHub
        : IsSmartHubId(id)   ? _smartHub
        : IsCnvsId(id)       ? _cnvs
        : IsQSeriesId(id)    ? _qseries
        : IsKeebId(id)       ? _keeb
        : IsIbpId(id)        ? _ibp
        : IsLianLiId(id)     ? _lianLi
        : IsLianLiWirelessId(id) ? _lianLiWireless
        : IsFlexId(id)       ? _flex
        : IsCorsairId(id)    ? _corsair
        : IsStrimerId(id)    ? _strimer
        : IsGalahad2Id(id)   ? _galahad2
        : IsNollieId(id)     ? _nollie
        : IsKrakenId(id)     ? _kraken
        : HydroShift2LightingDeviceProvider.IsHydroShift2Id(id) ? _hydroShift2
        : HydroShift2CurveLightingDeviceProvider.IsHydroShift2CurveId(id) ? _hydroShift2Curve
        : Galahad2LcdLightingProvider.IsGalahad2LcdId(id) ? _galahad2Lcd
        : HydroShiftLcdLightingProvider.IsHydroShiftLcdId(id) ? _hydroShiftLcd
        : AsiahorseUmbraLightingDeviceProvider.IsUmbraId(id) ? _umbra
        : GalleonSdLightingDeviceProvider.IsGalleonId(id) ? _galleon
        : Y70GtLightingDeviceProvider.IsY70GtId(id) ? _y70Gt
        : _smart.Owns(id)    ? _smart
        : _openRgb;

    private static bool IsNp50Id(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("np50:", StringComparison.Ordinal);

    private static bool IsMiniHubId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("minihub:", StringComparison.Ordinal);

    private static bool IsSmartHubId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("smarthub:", StringComparison.Ordinal);

    private static bool IsNollieId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("nollie-", StringComparison.Ordinal);

    private static bool IsCnvsId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("cnvs:", StringComparison.Ordinal);

    private static bool IsQSeriesId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("qseries:", StringComparison.Ordinal);

    private static bool IsKeebId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("keeb:", StringComparison.Ordinal);

    private static bool IsIbpId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith(Peripherals.Ibp.IbpPeripheralProtocol.DeviceIdPrefix, StringComparison.Ordinal);

    private static bool IsLianLiId(string id) =>
        !string.IsNullOrEmpty(id) && id.Contains(':', StringComparison.Ordinal) && Nexus.Service.Peripherals.LianLi.LianLiHubSet.OwnsId(id);

    private static bool IsLianLiWirelessId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("lianli-wireless:", StringComparison.Ordinal);

    internal static bool IsFlexId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("lianli-flex:", StringComparison.Ordinal);

    private static bool IsCorsairId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("corsair:", StringComparison.Ordinal);

    private static bool IsStrimerId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("strimer:", StringComparison.Ordinal);

    private static bool IsGalahad2Id(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("lianli-aio:", StringComparison.Ordinal);

    private static bool IsKrakenId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("nzxt-kraken:", StringComparison.Ordinal);
}
