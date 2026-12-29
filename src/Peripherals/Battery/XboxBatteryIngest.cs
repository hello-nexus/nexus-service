using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>
/// Turns the helper's Xbox snapshots into store updates. A controller that disappears from a snapshot (powered off, out of
/// range) keeps its last level and is marked off; a changed helper, or the kill switch, drops them all.
/// </summary>
public sealed class XboxBatteryIngest
{
    private readonly PeripheralBatteryStore _store;
    private readonly Func<bool> _enabled;
    private readonly PeripheralBatteryLog _log;
    // Apply runs on the helper pipe thread, Clear on settings and helper changes.
    private readonly object _lock = new();
    private readonly HashSet<string> _rejectedLogged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _rawLogged = new(StringComparer.Ordinal);
    // Store key to its unnumbered name and its number among controllers of that name; a number stays with its key until Clear.
    private readonly Dictionary<string, (string Name, int Number)> _names = new(StringComparer.Ordinal);

    public XboxBatteryIngest(PeripheralBatteryStore store, Func<bool> enabled, PeripheralBatteryLog log)
    {
        _store = store;
        _enabled = enabled;
        _log = log;
    }

    public void Apply(XboxBatterySnapshotPayload payload)
    {
        lock (_lock)
        {
            ApplyLocked(payload);
        }
    }

    private void ApplyLocked(XboxBatterySnapshotPayload payload)
    {
        if (!_enabled())
        {
            _store.RemoveSource(PeripheralBatteryStore.SourceXbox);
            _names.Clear();
            return;
        }
        var present = new HashSet<string>(StringComparer.Ordinal);
        var listed = new HashSet<string>(_store.KeysFor(PeripheralBatteryStore.SourceXbox), StringComparer.Ordinal);
        foreach (var entry in payload.Controllers)
        {
            if (entry.Id.Length > 0 && entry.Percent is > 0 and <= 100)
            {
                var incoming = XboxBatteryMapping.StoreKey(entry.Id);
                Register(incoming, entry.Name.Length == 0 ? XboxBatteryMapping.DefaultName : entry.Name);
                listed.Add(incoming);
            }
        }
        foreach (var entry in payload.Controllers)
        {
            if (entry.Id.Length == 0 || entry.Percent is <= 0 or > 100)
            {
                if (entry.Id.Length > 0 && _rejectedLogged.Add(entry.Id))
                {
                    _log.Write("xbox", $"controller '{entry.Name}' reported {entry.Percent}%, not a usable reading, not published");
                }
                continue;
            }
            var key = XboxBatteryMapping.StoreKey(entry.Id);
            present.Add(key);
            LogRawOnChange(key, entry);
            var known = _store.Contains(key);
            _store.Update(
                PeripheralBatteryStore.SourceXbox,
                key,
                NameOf(key, listed),
                percent: entry.Percent,
                charging: entry.Charging,
                level: XboxBatteryMapping.LevelLabel(entry.Level));
            if (!known)
            {
                _log.Write("xbox", $"controller '{entry.Name}' reported {XboxBatteryMapping.LevelLabel(entry.Level) ?? entry.Percent + "%"} charging {entry.Charging}");
            }
        }
        foreach (var key in _store.KeysFor(PeripheralBatteryStore.SourceXbox).Where(k => !present.Contains(k)))
        {
            _store.MarkState(key, PeripheralBatteryState.Off);
            _store.Rename(key, NameOf(key, listed));
            _rawLogged.Remove(key);
        }
    }

    private void Register(string key, string name)
    {
        if (_names.TryGetValue(key, out var known) && known.Name == name)
        {
            return;
        }
        var number = 1;
        while (_names.Any(kv => kv.Key != key && kv.Value.Name == name && kv.Value.Number == number))
        {
            number++;
        }
        _names[key] = (name, number);
    }

    // "<name> <number>" while another controller of that name is listed (connected or off), so two pads of one model can be told apart.
    private string NameOf(string key, HashSet<string> listed)
    {
        if (!_names.TryGetValue(key, out var own))
        {
            return XboxBatteryMapping.DefaultName;
        }
        var twins = _names.Count(kv => kv.Value.Name == own.Name && (kv.Key == key || listed.Contains(kv.Key)));
        return twins > 1 ? $"{own.Name} {own.Number}" : own.Name;
    }

    // The raw report, so a support bundle shows whether the controller sent a fixed step or a real capacity, and over what link.
    private void LogRawOnChange(string key, XboxBatteryEntry entry)
    {
        var wireless = entry.Wireless is { } w ? (w ? "wireless" : "wired") : "unknown";
        var raw = $"remaining={entry.RemainingMilliwattHours?.ToString() ?? "null"}mWh full={entry.FullChargeMilliwattHours?.ToString() ?? "null"}mWh status={entry.Status} link={wireless} vid={entry.VendorId:X4} pid={entry.ProductId:X4} level={entry.Level} source={(entry.Source.Length == 0 ? "unknown" : entry.Source)} bluetoothBattery={entry.BluetoothPercent?.ToString() ?? "null"} bluetoothNode={(entry.BluetoothNode.Length == 0 ? "none" : entry.BluetoothNode)}";
        if (_rawLogged.TryGetValue(key, out var last) && last == raw)
        {
            return;
        }
        _rawLogged[key] = raw;
        _log.Write("xbox", $"raw report for '{entry.Name}' {raw}");
    }

    /// <summary>The helper went away or another user's helper took over: nothing it reported is current.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _store.RemoveSource(PeripheralBatteryStore.SourceXbox);
            _rawLogged.Clear();
            _names.Clear();
        }
    }
}
