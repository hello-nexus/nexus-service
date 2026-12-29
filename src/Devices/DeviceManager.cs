using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Models.Devices;
using Nexus.Service.Plugins;

namespace Nexus.Service.Devices;

/// <summary>
/// Aggregates all registered IDeviceHandler instances and coordinates USB enumeration
/// to produce the unified device list. This is the single entry point for device queries.
/// </summary>
public sealed class DeviceManager
{
    private readonly IReadOnlyList<IDeviceHandler> _handlers;
    private readonly IUsbEnumerator _enumerator;
    private readonly IUsbDeviceStrings _usbStrings;
    private readonly PluginProviderRegistry _registry;
    private readonly DeviceControlGate _gate;
    private readonly Nexus.Service.Lighting.LightingWriteHealth? _writeHealth;
    private readonly Nexus.Service.Platform.Displays.TouchPresenceTracker? _touchPresence;

    public DeviceManager(IEnumerable<IDeviceHandler> handlers, IUsbEnumerator enumerator, PluginProviderRegistry registry, DeviceControlGate gate,
        Nexus.Service.Lighting.LightingWriteHealth? writeHealth = null,
        Nexus.Service.Platform.Displays.TouchPresenceTracker? touchPresence = null,
        IUsbDeviceStrings? usbStrings = null)
    {
        _usbStrings = usbStrings ?? EntryUsbDeviceStrings.Instance;
        _touchPresence = touchPresence;
        _writeHealth = writeHealth;
        _handlers = handlers.ToList();
        _enumerator = enumerator;
        _registry = registry;
        _gate = gate;
    }

    // First-party handlers (static DI) + any plugin handlers (registry snapshot,
    // read fresh each call so a plugin registered at runtime is detected).
    private IEnumerable<IDeviceHandler> AllHandlers => _handlers.Concat(_registry.Handlers);

    /// <summary>
    /// Enumerates USB devices, checks each handler, and returns the full device list.
    /// </summary>
    public List<DeviceListItem> GetAll()
    {
        var usbDevices = _enumerator.Enumerate();
        // Only first-party handlers have a gate-honoring connection worker; the
        // on/off switch is a no-op for plugin handlers, so don't advertise it.
        // A first-party handler that only reports presence opts out the same way.
        var firstParty = new HashSet<IDeviceHandler>(_handlers);
        return AllHandlers.Select(h =>
        {
            var supportsControl = firstParty.Contains(h) && h.SupportsNexusControl;
            var chosenOn = _gate.IsChosenOn(h.Id);
            return new DeviceListItem
            {
                Id = h.Id,
                Name = h.Name,
                Category = h.Category,
                Connected = h.IsConnected(usbDevices),
                FirmwareVersion = h.GetFirmwareVersion(),
                FirmwareType = h.FirmwareType,
                SupportsNexusControl = supportsControl,
                Experimental = supportsControl && DeviceControlPolicy.IsExperimental(h.Id),
                RequiresBeta = supportsControl && DeviceControlPolicy.RequiresBeta(h.Id),
                NexusControlEnabled = chosenOn,
                WriteHealth = chosenOn && _writeHealth?.IsHandlerFailing(h.Id) == true ? Nexus.Service.Lighting.LightingWriteHealth.Failing : null,
                Warning = h.GetWarning(usbDevices),
                TouchState = _touchPresence?.StateFor(h.Id),
                ConflictAppId = DeviceControlPolicy.ConflictAppFor(h.Id),
                HasPage = h.HasPage,
                Bus = DeviceControlPolicy.BusFor(h.Id),
            };
        }).ToList();
    }

    /// <summary>True when the handler exists, Nexus Control is on for it, and a connected device has a display it drives.</summary>
    public bool IsDisplayInUse(string handlerId) => InUse(handlerId, displayOnly: true);

    /// <summary>True when the handler exists, Nexus Control is on for it, and one of its devices is present.</summary>
    public bool IsHandlerInUse(string handlerId) => InUse(handlerId, displayOnly: false);

    /// <summary>True when the handler exists and one of its devices is present, whatever Nexus Control says.</summary>
    public bool IsHandlerPresent(string handlerId)
    {
        var handler = AllHandlers.FirstOrDefault(h => string.Equals(h.Id, handlerId, System.StringComparison.OrdinalIgnoreCase));
        if (handler is null) return false;
        return handler.IsConnected(_enumerator.Enumerate());
    }

    private bool InUse(string handlerId, bool displayOnly)
    {
        if (!_gate.IsEnabled(handlerId)) return false;
        var handler = AllHandlers.FirstOrDefault(h => string.Equals(h.Id, handlerId, System.StringComparison.OrdinalIgnoreCase));
        if (handler is null) return false;
        var present = _enumerator.Enumerate();
        return displayOnly ? handler.DrivesDisplay(present) : handler.IsConnected(present);
    }

    /// <summary>
    /// One row per physical device: a composite's interface nodes fold into its
    /// device node, which holds the real serial. Display only; handlers match
    /// on the raw enumerator list.
    /// </summary>
    public List<UsbDeviceDetail> GetUsbDevices() => GetUsbDevices(withDeviceStrings: true);

    /// <summary>False skips the device string reads and leaves Manufacturer and Serial empty, for pollers that need only ids and names.</summary>
    public List<UsbDeviceDetail> GetUsbDevices(bool withDeviceStrings)
    {
        var rows = new List<UsbDeviceEntry>();
        var index = new Dictionary<string, int>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var e in _enumerator.Enumerate())
        {
            var key = e.DeviceInstanceId.Length > 0
                ? e.DeviceInstanceId
                : $"{e.VendorId:X4}:{e.ProductId:X4}:{e.Name}:{e.Manufacturer}";
            if (!index.TryGetValue(key, out var at))
            {
                index[key] = rows.Count;
                rows.Add(e);
            }
            else if (UsbDeviceEntryBuilder.IsInterfaceNode(rows[at].HardwareId) && !UsbDeviceEntryBuilder.IsInterfaceNode(e.HardwareId))
            {
                rows[at] = e;
            }
        }

        var result = new List<UsbDeviceDetail>(rows.Count);
        foreach (var e in rows)
        {
            var labels = withDeviceStrings ? _usbStrings.Read(e) : default;
            result.Add(new UsbDeviceDetail
            {
                VendorId = $"0x{e.VendorId:X4}",
                ProductId = $"0x{e.ProductId:X4}",
                Name = e.Name,
                Manufacturer = labels.Manufacturer ?? "",
                Serial = labels.Serial ?? "",
                Location = e.Location,
                Class = e.Class,
                Speed = e.Speed,
                Driver = e.Driver,
                HardwareId = e.HardwareId,
            });
        }
        return result;
    }
}
