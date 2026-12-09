using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Persistence;

namespace Nexus.Service.Cooling;

/// <summary>
/// Copies of the live cooling collections the store hands out. A route thread can edit them
/// while the engine walks them; a copy that races a structural change is retried.
/// </summary>
internal static class CoolingSnapshots
{
    private const int Attempts = 4;

    public static List<CurveDocument> Curves(CoolingSettings cooling) => Retry(() => cooling.Curves.ToList());

    public static List<CurveOutputDocument> Outputs(CurveDocument curve) => Retry(() => curve.Outputs.ToList());

    public static List<string> OutputIds(CurveDocument curve) => Retry(() => curve.Outputs.Select(o => o.Id).ToList());

    public static Dictionary<string, int> ManualSpeeds(CoolingSettings cooling) => Retry(() => Copy(cooling.ManualSpeeds));

    public static Dictionary<string, string> FanRoles(CoolingSettings cooling) => Retry(() => Copy(cooling.FanRoles));

    public static Dictionary<string, string> FanNames(CoolingSettings cooling) => Retry(() => Copy(cooling.FanNames));

    public static HashSet<string> Uncontrolled(CoolingSettings cooling) =>
        Retry(() => new HashSet<string>(cooling.UncontrolledFanChannels, StringComparer.Ordinal));

    public static Dictionary<string, bool> PinOverrides(CoolingSettings cooling) =>
        Retry(() =>
        {
            var copy = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var kv in cooling.FanPinOverrides)
            {
                copy[kv.Key] = kv.Value;
            }
            return copy;
        });

    public static Dictionary<string, int> FanOffsets(CoolingSettings cooling) => Retry(() => Copy(cooling.FanOffsets));

    public static Dictionary<string, int> GpuManualBackup(CoolingSettings cooling) => Retry(() => Copy(cooling.GpuManualBackup));

    private static Dictionary<string, string> Copy(Dictionary<string, string> source)
    {
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in source)
        {
            copy[kv.Key] = kv.Value;
        }
        return copy;
    }

    private static Dictionary<string, int> Copy(Dictionary<string, int> source)
    {
        var copy = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in source)
        {
            copy[kv.Key] = kv.Value;
        }
        return copy;
    }

    internal static T Retry<T>(Func<T> read)
    {
        for (var i = 1; i < Attempts; i++)
        {
            try { return read(); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { }
        }
        return read();
    }
}
