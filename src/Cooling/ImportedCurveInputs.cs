using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;

namespace Nexus.Service.Cooling;

/// <summary>
/// One-time reassignment, at import, of curve inputs naming a sensor this PC does not have. Only for
/// user-driven imports: live cloud sync must not rewrite, or two PCs would take turns overwriting each other.
/// </summary>
internal static class ImportedCurveInputs
{
    internal readonly record struct Reassignment(CurveDocument Curve, string PreviousId, TemperatureSource Assigned);

    /// <summary>The sources to rebind against. A failed read gives none, so it rebinds nothing and the import goes on.</summary>
    internal static IReadOnlyList<TemperatureSource> ReadSources(IFanControlProvider? fans)
    {
        try
        {
            return fans?.GetTemperatureSources() ?? [];
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[cooling] import: temperature sources unreadable, curve inputs kept: {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    /// <summary>Moves each missing input to the CPU temperature; curves are left alone when this PC lists no CPU sensor.</summary>
    internal static List<Reassignment> Rebind(IEnumerable<CurveDocument> curves, IReadOnlyList<TemperatureSource> sources)
    {
        var changed = new List<Reassignment>();
        var cpu = FanProfiles.PreferredInput(sources.Where(t => t.Category == "CPU").ToList());
        if (cpu is null)
        {
            return changed;
        }
        var present = sources.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var curve in curves)
        {
            var previous = curve?.Input?.Id;
            if (curve is null || string.IsNullOrEmpty(previous) || present.Contains(previous))
            {
                continue;
            }
            curve.Input = new CurveInputDocument { Id = cpu.Id, Type = "Temperature", Device = cpu.Category };
            changed.Add(new Reassignment(curve, previous, cpu));
        }
        return changed;
    }

    /// <summary><see cref="Rebind"/> plus one log line per reassigned curve.</summary>
    internal static void RebindAndLog(IEnumerable<CurveDocument>? curves, IReadOnlyList<TemperatureSource> sources)
    {
        if (curves is null)
        {
            return;
        }
        foreach (var (curve, previous, assigned) in Rebind(curves, sources))
        {
            Console.Error.WriteLine($"[cooling] import: curve '{curve.Name}' ({curve.Id}) source {previous} not on this PC, assigned {assigned.Id} ({assigned.Name})");
        }
    }

    /// <summary>The live curves of an imported profile, and the ones a heal undo would put back.</summary>
    internal static void RebindProfile(NexusSettings data, IReadOnlyList<TemperatureSource> sources)
    {
        RebindAndLog(data.Cooling?.Curves, sources);
        RebindAndLog(data.Cooling?.HealSnapshot, sources);
    }
}
