using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Cooling;

/// <summary>Writes one service log line when the cooling preset or the curve a fan is assigned to changes: old value, new value and the <see cref="CoolingChangeCause"/>. It reacts to saved settings only, so control ticks, speed changes and curve edits write nothing.</summary>
public sealed class CoolingChangeLog
{
    private const string None = "none";

    private static readonly Value NoCurve = new("", None);

    private readonly Action<string> _write;
    private readonly ConcurrentQueue<Change> _unscoped = new();
    // Touched only under the store lock.
    private State _last = null!;

    public CoolingChangeLog(IConfigStore store, Action<string>? write = null)
    {
        _write = write ?? ServiceLog.Info;
        var blankInstall = false;
        store.Read(s =>
        {
            _last = Capture(s.Cooling);
            // The condition FanProfiles.SeedDefaultPresetCurves treats as a blank install.
            blankInstall = s.Cooling is { CurvesSeeded: false, Curves.Count: 0 };
        });
        if (blankInstall)
        {
            Write(new Change("preset", NoCurve, _last.Preset), CoolingChangeCause.InstallDefault);
        }
        store.OnMutated += Compare;
        store.OnChanged += WriteUnscoped;
    }

    /// <summary>Runs under the store lock, so the difference is the work of this thread's update alone.</summary>
    private void Compare(NexusSettings settings)
    {
        var before = _last;
        var after = _last = Capture(settings.Cooling);
        if (before.Preset != after.Preset)
        {
            Record(new Change("preset", before.Preset, after.Preset));
        }
        foreach (var fan in before.Curves.Keys.Union(after.Curves.Keys).Union(before.Manual).Union(after.Manual).Order(StringComparer.Ordinal))
        {
            var (from, to) = (before.CurveOf(fan), after.CurveOf(fan));
            if (from != to)
            {
                Record(new Change($"fan {fan} curve", from, to));
            }
        }
    }

    private void Record(Change change)
    {
        if (!CoolingChangeCause.TryAdd(this, change) && change.IsReal)
        {
            _unscoped.Enqueue(change);
        }
    }

    private void WriteUnscoped()
    {
        while (_unscoped.TryDequeue(out var change))
        {
            Write(change, CoolingChangeCause.Unknown);
        }
    }

    internal void Write(Change change, string cause) => _write($"[cooling] {change.Subject} {change.From.Label} -> {change.To.Label}, cause: {cause}");

    /// <summary>Explicit nulls in settings.json survive loading, so every collection can be null.</summary>
    private static State Capture(CoolingSettings? cooling)
    {
        var curves = new Dictionary<string, Value>(StringComparer.Ordinal);
        foreach (var curve in cooling?.Curves ?? new())
        {
            if (curve?.Outputs is null)
            {
                continue;
            }
            // An imported curve's id is built from its name, so both are inside the marker.
            var label = curve.Preset ?? ServiceLog.Redactable("curve", $"{curve.Name} ({curve.Id})");
            foreach (var output in curve.Outputs)
            {
                if (output?.Id is { } fan)
                {
                    curves[fan] = curves.TryGetValue(fan, out var other)
                        ? new Value($"{other.Key}|{curve.Id}", $"{other.Label} + {label}")
                        : new Value(curve.Id, label);
                }
            }
        }
        return new State(CapturePreset(cooling), curves, (cooling?.ManualSpeeds ?? new()).Keys.ToHashSet(StringComparer.Ordinal));
    }

    private static Value CapturePreset(CoolingSettings? cooling)
    {
        var mode = cooling?.ActivePreset is { Length: > 0 } active ? active : None;
        if (cooling?.ActivePresetId is not { Length: > 0 } id)
        {
            return new Value(mode, mode);
        }
        var name = cooling.Presets?.Find(p => p?.Id == id)?.Name;
        return new Value($"{mode}|{id}", $"{mode} (saved preset {ServiceLog.Redactable("cooling-preset", name ?? id)})");
    }

    /// <summary>Key holds ids, so a new Label alone (a rename, a first manual speed) is not a change of its own.</summary>
    internal readonly record struct Value(string Key, string Label);

    internal readonly record struct Change(string Subject, Value From, Value To)
    {
        public bool IsReal => From.Key != To.Key;
    }

    private sealed record State(Value Preset, Dictionary<string, Value> Curves, HashSet<string> Manual)
    {
        public Value CurveOf(string fan) =>
            Curves.TryGetValue(fan, out var curve) ? curve : Manual.Contains(fan) ? NoCurve with { Label = "none (manual speed)" } : NoCurve;
    }
}
