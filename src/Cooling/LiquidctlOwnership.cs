using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Cooling;

internal sealed record LiquidctlListEntry(string Address, int? VendorId, int? ProductId, string Description);

internal static class LiquidctlOwnership
{
    internal const int CorsairVendorId = 0x1B1C;
    // Every product id the OpenRGB fork's Commander Core detector registers.
    private static readonly int[] CommanderCoreProductIds = { 0x0C1C, 0x0C1D, 0x0C2A, 0x0C32, 0x0C3C, 0x0C3D, 0x0C3E, NexusCoolingProtocol.DuoProductId };

    /// <summary>liquidctl wraps each status read in a wake/sleep pair; the sleep is byte-identical to OpenRGB's hardware-mode command.</summary>
    public static bool IsCommanderCoreFamily(LiquidctlListEntry e)
        => (e.VendorId == CorsairVendorId && e.ProductId is int pid && Array.IndexOf(CommanderCoreProductIds, pid) >= 0)
            || e.Description.Contains("Commander Core", StringComparison.OrdinalIgnoreCase)
            || IsDuoDescription(e)
            || e.Description.Contains("Commander ST", StringComparison.OrdinalIgnoreCase);

    private static bool IsDuoDescription(LiquidctlListEntry e) =>
        (e.VendorId is null or CorsairVendorId)
        && (e.ProductId is null or NexusCoolingProtocol.DuoProductId)
        && e.Description.Contains("Commander Duo", StringComparison.OrdinalIgnoreCase);

    // Detector names the OpenRGB fork registers; the plain name must be matched exactly because the XT name contains it.
    private const string CoreDetectorName = "Corsair Commander Core";
    private const string CoreXtDetectorName = "Corsair Commander Core XT";
    private const int CoreXtProductId = 0x0C2A;

    public readonly record struct Policy(bool BridgeActive, bool CoreExcluded, bool CoreXtExcluded, bool DuoExcluded)
    {
        public bool WithholdsAnything => BridgeActive && !(CoreExcluded && CoreXtExcluded && DuoExcluded);
    }

    public static Policy BuildPolicy(bool bridgeActive, IEnumerable<string>? excludedDetectorNames)
    {
        var core = false;
        var xt = false;
        var duo = false;
        if (excludedDetectorNames is not null)
        {
            foreach (var name in excludedDetectorNames)
            {
                if (string.Equals(name, CoreDetectorName, StringComparison.OrdinalIgnoreCase))
                    core = true;
                else if (string.Equals(name, CoreXtDetectorName, StringComparison.OrdinalIgnoreCase))
                    xt = true;
                else if (string.Equals(name, NexusCoolingProtocol.DuoName, StringComparison.OrdinalIgnoreCase))
                    duo = true;
            }
        }
        return new Policy(bridgeActive, core, xt, duo);
    }

    /// <summary>A Core description alone cannot distinguish the Core and XT detectors.</summary>
    public static bool IsWithheld(LiquidctlListEntry e, Policy policy)
    {
        if (!policy.BridgeActive || !IsCommanderCoreFamily(e))
            return false;
        if (e.VendorId == CorsairVendorId && e.ProductId is int pid && Array.IndexOf(CommanderCoreProductIds, pid) >= 0)
        {
            return pid switch
            {
                NexusCoolingProtocol.DuoProductId => !policy.DuoExcluded,
                CoreXtProductId => !policy.CoreXtExcluded,
                _ => !policy.CoreExcluded,
            };
        }
        return IsDuoDescription(e) ? !policy.DuoExcluded : !(policy.CoreExcluded && policy.CoreXtExcluded);
    }

    public static string[] StatusArgs(LiquidctlListEntry e) => new[] { "--json", "--address", e.Address, "status" };

    /// <summary>Parses <c>liquidctl --json list</c>.</summary>
    public static List<LiquidctlListEntry> ParseList(string json)
    {
        var result = new List<LiquidctlListEntry>();
        if (string.IsNullOrWhiteSpace(json))
            return result;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch { return result; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object)
                    continue;
                var address = Str(el, "address");
                if (address.Length == 0)
                    continue;
                result.Add(new LiquidctlListEntry(address, Id(el, "vendor_id"), Id(el, "product_id"), Str(el, "description")));
            }
        }
        return result;
    }

    private static string Str(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int? Id(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
            return n;
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString() ?? "";
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(2);
            if (int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h))
                return h;
        }
        return null;
    }
}
