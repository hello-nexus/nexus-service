using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Devices;

namespace Nexus.Service.Telemetry;

/// <summary>
/// Picks the attached USB peripherals a specs event reports. Ids identify the
/// model; the name is only a label for hardware nobody has curated yet.
/// Serials are never read here - they identify the machine, not the model.
/// </summary>
internal static class FleetDeviceCollector
{
    /// <summary>Bounds the fleet's fact table; the server enforces the same cap.</summary>
    internal const int MaxDevices = 32;

    /// <summary>
    /// Bus plumbing every machine has: root hubs and host controllers. They say
    /// nothing about what a user owns and would crowd real peripherals out of
    /// the cap.
    /// </summary>
    private static readonly HashSet<int> InfrastructureVendors = new()
    {
        0x1d6b, // Linux Foundation - root hubs
        0x8087, // Intel - integrated hubs/controllers
        0x0438, // AMD
        0x1022, // AMD
    };

    private static readonly string[] InfrastructureNames =
    {
        "root hub",
        "host controller",
    };

    /// <summary>
    /// Ordered by (vid, pid) so an enumeration that comes back in a different
    /// order does not look like a hardware change to the specs hash.
    /// </summary>
    public static List<FleetEventDevice> Collect(IEnumerable<UsbDeviceEntry> usb, Nexus.Service.Devices.Detection.IUsbDeviceStrings? strings = null,
        IReadOnlyList<FleetUsbModelStrings>? lastDelivered = null)
    {
        strings ??= Nexus.Service.Devices.Detection.EntryUsbDeviceStrings.Instance;
        var byId = new Dictionary<(int Vid, int Pid), FleetEventDevice>();
        var units = new Dictionary<(int Vid, int Pid, string Unit), (string Product, string Manufacturer, bool Failed)>();
        var readFailed = new HashSet<(int Vid, int Pid)>();
        var readRetryable = new HashSet<(int Vid, int Pid)>();
        var row = 0;
        foreach (var d in usb)
        {
            var vid = d.VendorId;
            var pid = d.ProductId;
            if (vid is <= 0 or > 0xffff || pid is <= 0 or > 0xffff)
                continue;
            if (InfrastructureVendors.Contains(vid))
                continue;
            if (IsInfrastructureName(d.Name))
                continue;

            var labels = strings.Read(d);
            if (labels.DeviceManufacturer is null)
            {
                readFailed.Add((vid, pid));
                if (!labels.DeviceReadExhausted)
                    readRetryable.Add((vid, pid));
            }
            // Interface rows share their device node's id; without one, each row is its own unit.
            row++;
            var unit = (vid, pid, d.DeviceInstanceId.Length > 0 ? d.DeviceInstanceId.ToUpperInvariant() : $"#{row}");
            var (product, manufacturer, failed) = (Trim(d.ProductString), Trim(labels.DeviceManufacturer), labels.DeviceManufacturer is null);
            if (units.TryGetValue(unit, out var seen))
            {
                if (product.Length == 0) product = seen.Product;
                if (manufacturer.Length == 0) manufacturer = seen.Manufacturer;
                failed &= seen.Failed;
            }
            units[unit] = (product, manufacturer, failed);

            var candidate = new FleetEventDevice
            {
                Vid = vid,
                Pid = pid,
                Name = Trim(d.Name),
                Manufacturer = Trim(labels.Manufacturer),
            };
            // Composite devices enumerate one row per interface; the first row
            // carrying a real product string is the better label.
            if (!byId.TryGetValue((vid, pid), out var existing)
                || (string.IsNullOrEmpty(existing.Name) && !string.IsNullOrEmpty(candidate.Name)))
            {
                byId[(vid, pid)] = candidate;
            }
        }

        var read = units.Where(u => !u.Value.Failed).Select(u => (u.Key.Vid, u.Key.Pid)).ToHashSet();

        // Both strings come from one unit, so the pair is one that a device reported; a unit that was read beats one that was not.
        var sources = new Dictionary<(int Vid, int Pid), (string Product, string Manufacturer, bool Remembered)>();
        foreach (var ((vid, pid, _), (product, manufacturer, failed)) in units)
        {
            if (failed && read.Contains((vid, pid)))
                continue;
            // With no unit read, the one showing the last delivered product keeps the report steady when another unit's read fails next time.
            var remembered = !read.Contains((vid, pid))
                && lastDelivered?.Any(m => m.Vid == vid && m.Pid == pid && (m.Product ?? "") == product) == true;
            if (product.Length == 0 && manufacturer.Length == 0 && !remembered)
                continue;
            if (!sources.TryGetValue((vid, pid), out var best)
                || (remembered != best.Remembered ? remembered : Precedes((product, manufacturer), (best.Product, best.Manufacturer))))
            {
                sources[(vid, pid)] = (product, manufacturer, remembered);
            }
        }

        foreach (var (id, device) in byId)
        {
            device.DeviceReadFailed = readFailed.Contains(id);
            device.DeviceUnread = device.DeviceReadFailed && !read.Contains(id);
            device.DeviceReadRetryable = readRetryable.Contains(id);
            if (!sources.TryGetValue(id, out var source))
                continue;
            device.DeviceProduct = source.Product.Length > 0 ? source.Product : null;
            device.DeviceManufacturer = source.Manufacturer.Length > 0 ? source.Manufacturer : null;
        }

        return byId.Values
            .OrderBy(d => d.Vid)
            .ThenBy(d => d.Pid)
            .Take(MaxDevices)
            .ToList();
    }

    // "USB2.0 Hub", "USB3.1 Hub", "Generic USB Hub". Requires the usb prefix so a branded lighting hub ("Uni Hub") stays a reported peripheral.
    private static readonly System.Text.RegularExpressions.Regex HubWord = new(@"\busb[0-9. ]*\s*hub\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsInfrastructureName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var lower = name.Trim().ToLowerInvariant();
        return InfrastructureNames.Any(n => lower.Contains(n, StringComparison.Ordinal))
            || HubWord.IsMatch(lower);
    }

    // A total order over (product, manufacturer), so enumeration order never picks the unit.
    private static bool Precedes((string Product, string Manufacturer) a, (string Product, string Manufacturer) b)
    {
        var byProduct = CompareEmptyLast(a.Product, b.Product);
        return byProduct != 0 ? byProduct < 0 : CompareEmptyLast(a.Manufacturer, b.Manufacturer) < 0;
    }

    private static int CompareEmptyLast(string a, string b) =>
        a.Length == 0 || b.Length == 0 ? b.Length.CompareTo(a.Length) : string.CompareOrdinal(a, b);

    private const int MaxStringLength = 64;

    private static string Trim(string? value)
    {
        var v = (value ?? "").Trim();
        if (v.Length <= MaxStringLength)
            return v;
        // The value is final here: nexus-api and the hash must see exactly what is sent, so no half surrogate and no trailing space.
        var end = char.IsHighSurrogate(v[MaxStringLength - 1]) ? MaxStringLength - 1 : MaxStringLength;
        return v[..end].TrimEnd();
    }
}
