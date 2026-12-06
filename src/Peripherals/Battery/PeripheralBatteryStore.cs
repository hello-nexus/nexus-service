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
        PeripheralBatteryState State);

    private readonly object _lock = new();
    private Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates or updates one device. A null <paramref name="percent"/> or <paramref name="charging"/> keeps what the
    /// device last reported. Any state other than Connected marks the readings stale and keeps their values.
    /// </summary>
    public void Update(string source, string key, string name, float? percent = null, bool? charging = null, PeripheralBatteryState state = PeripheralBatteryState.Connected)
    {
        lock (_lock)
        {
            var next = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal);
            next.TryGetValue(key, out var prior);
            next[key] = new Entry(
                source,
                key,
                name,
                percent ?? prior?.Percent,
                charging ?? prior?.Charging,
                state);
            _entries = next;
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
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        }
    }

    /// <summary>Keys currently held for a source.</summary>
    public IReadOnlyList<string> KeysFor(string source)
    {
        lock (_lock)
        {
            return _entries.Values.Where(e => e.Source == source).Select(e => e.Key).ToList();
        }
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
            sensors.Add(new HardwareSensor
            {
                Id = id + "/level",
                Name = "Level",
                Type = "Level",
                Value = percent,
                Units = "%",
                TheoreticalMaximum = 100f,
                Formatted = FormatPercent(percent),
                Parent = parent,
                Stale = stale,
            });
        }
        if (e.Charging is { } charging)
        {
            sensors.Add(new HardwareSensor
            {
                Id = id + "/charging",
                Name = "Charging",
                Type = "Text",
                Value = charging ? 1f : 0f,
                Formatted = charging ? "Charging" : "Discharging",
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
            Formatted = e.State switch
            {
                PeripheralBatteryState.Asleep => "Asleep",
                PeripheralBatteryState.Off => "Off",
                PeripheralBatteryState.Unavailable => "Unavailable",
                _ => "Connected",
            },
            Parent = parent,
        });
        return new HardwareComponent { Id = id, Name = e.Name, Sensors = sensors };
    }

    private static string FormatPercent(float percent) =>
        (percent == MathF.Round(percent)
            ? percent.ToString("F0", CultureInfo.InvariantCulture)
            : percent.ToString("F1", CultureInfo.InvariantCulture)) + "%";
}
