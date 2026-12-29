using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Nexus.Service.Models.Sensors;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>What a battery device is doing, as far as its reader can tell.</summary>
public enum PeripheralBatteryState
{
    Connected = 0,
    Asleep = 1,
    Off = 2,
    Unavailable = 3,
}

/// <summary>One device's last report, as the tray snapshot reads it.</summary>
public sealed record PeripheralBatteryReading(string Name, float? Percent, bool? Charging, PeripheralBatteryState State, string? Level = null);

/// <summary>
/// In-memory home of every peripheral battery reading (headsets, mice, keyboards, controllers). Readers write
/// into it; the sensor providers append <see cref="Components"/> to <c>SensorExtras.Batteries</c>, so every
/// consumer of the extras (monitoring, alerts, lighting bindings, overlay) sees peripherals with no per-consumer
/// merge. A reading that goes quiet keeps its last value and is marked stale; it is never replaced by a zero.
/// </summary>
public sealed class PeripheralBatteryStore
{
    public const string IdPrefix = "battery/peripheral/";

    public const string SourceCorsair = "corsair";
    public const string SourceLogitech = "logitech";
    public const string SourceXbox = "xbox";

    private sealed record Entry(
        string Source,
        string Key,
        string Name,
        float? Percent,
        bool? Charging,
        PeripheralBatteryState State,
        string? Level);

    private readonly object _lock = new();
    private Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Raised after a mutation that changed what <see cref="Readings"/> returns; never under the store lock.</summary>
    public event Action? Changed;

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // A listener failure must never reach a reader loop.
        }
    }

    /// <summary>
    /// Creates or updates one device. A null <paramref name="percent"/> or <paramref name="charging"/> keeps what the
    /// device last reported. Any state other than Connected marks the readings stale and keeps their values.
    /// </summary>
    public void Update(string source, string key, string name, float? percent = null, bool? charging = null, PeripheralBatteryState state = PeripheralBatteryState.Connected, string? level = null)
    {
        bool changed;
        lock (_lock)
        {
            var next = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal);
            next.TryGetValue(key, out var prior);
            var entry = new Entry(
                source,
                key,
                name,
                percent ?? prior?.Percent,
                charging ?? prior?.Charging,
                state,
                level);
            changed = prior != entry;
            next[key] = entry;
            _entries = next;
        }
        if (changed)
        {
            RaiseChanged();
        }
    }

    /// <summary>Marks a known device asleep, off or unavailable without touching its last values. No-op for an unknown key.</summary>
    public void MarkState(string key, PeripheralBatteryState state)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var prior) || prior.State == state)
            {
                return;
            }
            var next = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal) { [key] = prior with { State = state } };
            _entries = next;
        }
        RaiseChanged();
    }

    /// <summary>Renames a known device without touching its readings or state. No-op for an unknown key.</summary>
    public void Rename(string key, string name)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var prior) || prior.Name == name)
            {
                return;
            }
            _entries = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal) { [key] = prior with { Name = name } };
        }
        RaiseChanged();
    }

    public bool Contains(string key)
    {
        lock (_lock)
        {
            return _entries.ContainsKey(key);
        }
    }

    public void Remove(string key)
    {
        lock (_lock)
        {
            if (!_entries.ContainsKey(key))
            {
                return;
            }
            var next = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal);
            next.Remove(key);
            _entries = next;
        }
        RaiseChanged();
    }

    /// <summary>Drops every device a source published (reader stopped, receiver unplugged, kill switch).</summary>
    public void RemoveSource(string source)
    {
        lock (_lock)
        {
            if (!_entries.Values.Any(e => e.Source == source))
            {
                return;
            }
            _entries = _entries.Values.Where(e => e.Source != source).ToDictionary(e => e.Key, StringComparer.Ordinal);
        }
        RaiseChanged();
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        }
        RaiseChanged();
    }

    /// <summary>Keys currently held for a source.</summary>
    public IReadOnlyList<string> KeysFor(string source)
    {
        lock (_lock)
        {
            return _entries.Values.Where(e => e.Source == source).Select(e => e.Key).ToList();
        }
    }

    /// <summary>A fresh list of what each device last reported, ordered like <see cref="Components"/>.</summary>
    public List<PeripheralBatteryReading> Readings()
    {
        Dictionary<string, Entry> snapshot;
        lock (_lock)
        {
            snapshot = _entries;
        }
        return snapshot.Values
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => new PeripheralBatteryReading(e.Name, e.Percent, e.Charging, e.State, e.Level))
            .ToList();
    }

    /// <summary>A fresh component list per call; nothing the caller does touches the store.</summary>
    public List<HardwareComponent> Components()
    {
        Dictionary<string, Entry> snapshot;
        lock (_lock)
        {
            snapshot = _entries;
        }
        return snapshot.Values.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Key, StringComparer.Ordinal).Select(Build).ToList();
    }

    /// <summary>Appends this store's components to a provider's battery list.</summary>
    public void AppendTo(SensorExtras extras)
    {
        extras.Batteries.AddRange(Components());
    }

    private static HardwareComponent Build(Entry e)
    {
        var id = IdPrefix + e.Key;
        var parent = new SensorParent { Id = id, Name = e.Name };
        var stale = e.State != PeripheralBatteryState.Connected;
        var sensors = new List<HardwareSensor>();
        if (e.Percent is { } percent)
        {
            // The percent may not reflect the cell while charging; a stale device keeps its last reading.
            var chargingNow = e.Charging == true && !stale;
            sensors.Add(new HardwareSensor
            {
                Id = id + "/level",
                Name = "Charge Level",
                Type = "Level",
                Value = percent,
                Units = "%",
                TheoreticalMaximum = 100f,
                Formatted = chargingNow ? ChargingText() : e.Level is { } level ? LevelText(level) : FormatPercent(percent),
                Coarse = e.Level is null ? null : true,
                Charging = chargingNow ? true : null,
                Parent = parent,
                Stale = stale,
            });
        }
        if (e.Charging is { } charging)
        {
            sensors.Add(new HardwareSensor
            {
                Id = id + "/charging",
                Name = "Charge State",
                Type = "Text",
                Value = charging ? 1f : 0f,
                Formatted = charging ? ChargingText() : DischargingText(),
                Parent = parent,
                Stale = stale,
            });
        }
        sensors.Add(new HardwareSensor
        {
            Id = id + "/status",
            Name = "Status",
            Type = "Text",
            Value = (float)e.State,
            Formatted = StateText(e.State),
            Parent = parent,
        });
        return new HardwareComponent { Id = id, Name = e.Name, Sensors = sensors };
    }

    // The step word in the UI language, read on every build so a language change applies at once; an unknown word passes through.
    private static string LevelText(string level)
    {
        var key = "battery.level." + level.ToLowerInvariant();
        var text = Nexus.Service.Localization.ServiceText.Get(key);
        return text == key ? level : text;
    }

    /// <summary>The charging word in the UI language, read on every build so a language change applies at once.</summary>
    public static string ChargingText()
    {
        const string key = "battery.charging";
        var text = Nexus.Service.Localization.ServiceText.Get(key);
        return text == key ? "Charging" : text;
    }

    private static string DischargingText()
    {
        const string key = "battery.discharging";
        var text = Nexus.Service.Localization.ServiceText.Get(key);
        return text == key ? "Discharging" : text;
    }

    /// <summary>The connected, asleep, off or unavailable word in the UI language.</summary>
    public static string StateText(PeripheralBatteryState state)
    {
        var english = state switch
        {
            PeripheralBatteryState.Asleep => "Asleep",
            PeripheralBatteryState.Off => "Off",
            PeripheralBatteryState.Unavailable => "Unavailable",
            _ => "Connected",
        };
        var key = "battery.state." + english.ToLowerInvariant();
        var text = Nexus.Service.Localization.ServiceText.Get(key);
        return text == key ? english : text;
    }

    // Battery levels show as whole percents on every surface.
    private static string FormatPercent(float percent) =>
        MathF.Round(percent, MidpointRounding.AwayFromZero).ToString("F0", CultureInfo.InvariantCulture) + "%";
}
