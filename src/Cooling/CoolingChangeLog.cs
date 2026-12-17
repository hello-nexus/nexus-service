using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Cooling;

/// <summary>Writes one service log line when the cooling preset or the curve a fan is assigned to changes: old value, new value and the <see cref="CoolingChangeCause"/>. It reacts to saved settings only, so control ticks, speed changes and curve edits write nothing.</summary>
public sealed class CoolingChangeLog
{
    private const string None = "none";

    private readonly IConfigStore _store;
    private readonly Action<string> _write;
    // Read and replaced only inside IConfigStore.Read, whose lock orders concurrent comparisons.
    private State _last = null!;

    public CoolingChangeLog(IConfigStore store, Action<string>? write = null)
    {
        _store = store;
        _write = write ?? ServiceLog.Info;
        var blankInstall = false;
        store.Read(s =>
        {
            _last = Capture(s.Cooling);
            // The condition FanProfiles.SeedDefaultPresetCurves treats as a blank install.
            blankInstall = !s.Cooling.CurvesSeeded && s.Cooling.Curves.Count == 0;
        });
        if (blankInstall)
        {
            _write(PresetLine(None, _last.Preset.Label, CoolingChangeCause.InstallDefault));
        }
        store.OnChanged += () =>
        {
            if (!CoolingChangeCause.TryDefer(this))
            {
                LogChanges(CoolingChangeCause.Unknown);
            }
        };
    }

    internal void LogChanges(string cause)
    {
        try
        {
            State before = null!, after = null!;
            _store.Read(s =>
            {
                before = _last;
                after = _last = Capture(s.Cooling);
            });
            if (before.Preset.Key != after.Preset.Key)
            {
                _write(PresetLine(before.Preset.Label, after.Preset.Label, cause));
            }
            foreach (var fan in before.Curves.Keys.Union(after.Curves.Keys).Order(StringComparer.Ordinal))
            {
                if (before.CurveKey(fan) != after.CurveKey(fan))
                {
                    _write($"[cooling] fan {fan} curve {before.CurveLabel(fan)} -> {after.CurveLabel(fan)}, cause: {cause}");
                }
            }
        }
        catch (Exception ex)
        {
            // Runs inside the store's OnChanged chain: a throw would skip every later subscriber.
            ServiceLog.Warn($"[cooling] change log failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string PresetLine(string from, string to, string cause) => $"[cooling] preset {from} -> {to}, cause: {cause}";

    private static State Capture(CoolingSettings cooling)
    {
        var curves = new Dictionary<string, Value>(StringComparer.Ordinal);
        foreach (var curve in cooling.Curves)
        {
            if (curve?.Outputs is null)
            {
                continue;
            }
            var label = curve.Preset ?? $"{ServiceLog.Redactable("curve", curve.Name)} ({curve.Id})";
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
        return new State(CapturePreset(cooling), curves, cooling.ManualSpeeds.Keys.ToHashSet(StringComparer.Ordinal));
    }

    private static Value CapturePreset(CoolingSettings cooling)
    {
        var mode = string.IsNullOrEmpty(cooling.ActivePreset) ? None : cooling.ActivePreset;
        if (cooling.ActivePresetId is not { Length: > 0 } id)
        {
            return new Value(mode, mode);
        }
        var name = cooling.Presets.Find(p => p.Id == id)?.Name;
        return new Value($"{mode}|{id}", $"{mode} (saved preset {ServiceLog.Redactable("cooling-preset", name ?? id)})");
    }

    /// <summary>Compared by Key (ids), so renaming a curve or a saved preset is not a change.</summary>
    private readonly record struct Value(string Key, string Label);

    private sealed record State(Value Preset, Dictionary<string, Value> Curves, HashSet<string> Manual)
    {
        public string? CurveKey(string fan) => Curves.TryGetValue(fan, out var curve) ? curve.Key : null;

        public string CurveLabel(string fan) =>
            Curves.TryGetValue(fan, out var curve) ? curve.Label : Manual.Contains(fan) ? "none (manual speed)" : None;
    }
}
