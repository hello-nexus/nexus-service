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
    private readonly HashSet<string> _rejectedLogged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _rawLogged = new(StringComparer.Ordinal);

    public XboxBatteryIngest(PeripheralBatteryStore store, Func<bool> enabled, PeripheralBatteryLog log)
    {
        _store = store;
        _enabled = enabled;
        _log = log;
    }

    public void Apply(XboxBatterySnapshotPayload payload)
    {
        if (!_enabled())
        {
            _store.RemoveSource(PeripheralBatteryStore.SourceXbox);
            return;
        }
        var present = new HashSet<string>(StringComparer.Ordinal);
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
                entry.Name.Length == 0 ? XboxBatteryMapping.DefaultName : entry.Name,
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
            _rawLogged.Remove(key);
        }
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
        _store.RemoveSource(PeripheralBatteryStore.SourceXbox);
        _rawLogged.Clear();
    }
}
