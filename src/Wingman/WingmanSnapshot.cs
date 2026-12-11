using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;

namespace Nexus.Service.Wingman;

/// <summary>A few lines of current PC state, read once when an ask starts, so a typical question needs no
/// tool call (each tool round is another model call that re-reads the whole prompt). Built from the
/// same read tools the model would call, through the registry, so consent applies: a piece whose
/// capability is off is simply absent. Goes in the request, not the system prompt, which stays
/// byte-identical for prompt caching.</summary>
public static class WingmanSnapshot
{
    public const int MaxFans = 12;
    public const int MaxSensors = 14;
    public const int MaxProfiles = 12;

    public static async Task<string?> BuildAsync(McpToolRegistry registry, CancellationToken ct)
    {
        var lines = new List<string>();
        var overview = await ReadAsync(registry, "get_system_overview", ct).ConfigureAwait(false);
        var cooling = await ReadAsync(registry, "get_cooling_state", ct).ConfigureAwait(false);
        var lighting = await ReadAsync(registry, "get_lighting_state", ct).ConfigureAwait(false);
        var profiles = await ReadAsync(registry, "list_profiles", ct).ConfigureAwait(false);
        try
        {
            AddOverview(lines, overview);
            AddCooling(lines, cooling);
            AddLighting(lines, lighting);
            AddProfiles(lines, profiles);
        }
        finally
        {
            overview?.Dispose();
            cooling?.Dispose();
            lighting?.Dispose();
            profiles?.Dispose();
        }
        if (lines.Count > 0)
        {
            // History tools take and return local time; the model has no clock of its own.
            lines.Insert(0, "Time: " + DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:ssK (dddd)", System.Globalization.CultureInfo.InvariantCulture) + " PC local, UTC" + DateTimeOffset.Now.ToString("zzz", System.Globalization.CultureInfo.InvariantCulture));
        }
        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    private static async Task<JsonDocument?> ReadAsync(McpToolRegistry registry, string name, CancellationToken ct)
    {
        if (!registry.TryGetTool(name, out var tool))
        {
            return null;
        }
        try
        {
            var result = await registry.CallAsync(tool, null, ct).ConfigureAwait(false);
            return result.IsError ? null : JsonDocument.Parse(result.Text);
        }
        catch (Exception ex) when (ex is McpToolExecutionException or JsonException)
        {
            return null;
        }
    }

    private static void AddOverview(List<string> lines, JsonDocument? doc)
    {
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        var root = doc.RootElement;
        var hw = new List<string>();
        if (Str(root, "cpuModel") is { Length: > 0 } cpu)
        {
            hw.Add("CPU " + cpu);
        }
        if (root.TryGetProperty("gpuModels", out var gpus) && gpus.ValueKind == JsonValueKind.Array)
        {
            var names = gpus.EnumerateArray().Where(g => g.ValueKind == JsonValueKind.String).Select(g => g.GetString()!).ToList();
            if (names.Count > 0)
            {
                hw.Add("GPU " + string.Join(" + ", names));
            }
        }
        if (Str(root, "memoryTotal") is { Length: > 0 } mem)
        {
            hw.Add("RAM " + mem);
        }
        if (hw.Count > 0)
        {
            lines.Add(string.Join("; ", hw));
        }
        if (root.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Array)
        {
            var parts = summary.EnumerateArray()
                .Select(s => (Name: Str(s, "name"), Value: Str(s, "formatted")))
                .Where(s => !string.IsNullOrEmpty(s.Name) && !string.IsNullOrEmpty(s.Value))
                .Take(MaxSensors)
                .Select(s => $"{s.Name} {s.Value}")
                .ToList();
            if (parts.Count > 0)
            {
                lines.Add("Now: " + string.Join(", ", parts));
            }
        }
    }

    private static void AddCooling(List<string> lines, JsonDocument? doc)
    {
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        var root = doc.RootElement;
        if (root.TryGetProperty("fanChannels", out var fans) && fans.ValueKind == JsonValueKind.Array)
        {
            var parts = fans.EnumerateArray().Take(MaxFans).Select(f =>
            {
                var name = Str(f, "name");
                var sb = new StringBuilder(string.IsNullOrEmpty(name) ? Str(f, "id") ?? "fan" : name);
                sb.Append(' ').Append(Num(f, "dutyPercent")).Append("% ");
                sb.Append(Flag(f, "rpmUnavailable") ? "rpm n/a" : Num(f, "rpm") + " rpm");
                if (Str(f, "mode") is { Length: > 0 } mode)
                {
                    sb.Append(' ').Append(mode);
                }
                if (Flag(f, "readOnly") || !string.IsNullOrEmpty(Str(f, "controlBlocked")))
                {
                    sb.Append(" read-only");
                }
                if (f.TryGetProperty("controlled", out var controlled) && controlled.ValueKind == JsonValueKind.False)
                {
                    sb.Append(" not controlled by Nexus");
                }
                return sb.ToString();
            }).ToList();
            if (parts.Count > 0)
            {
                var extra = fans.GetArrayLength() - parts.Count;
                lines.Add("Fans: " + string.Join("; ", parts) + (extra > 0 ? $"; +{extra} more" : ""));
            }
        }
        var cool = new List<string>();
        if (Str(root, "activePreset") is { Length: > 0 } preset)
        {
            cool.Add("preset " + preset);
        }
        if (root.TryGetProperty("globalSpeedModifier", out var mod) && mod.ValueKind == JsonValueKind.Number)
        {
            cool.Add("speed modifier " + mod.GetRawText());
        }
        if (root.TryGetProperty("thermalGuard", out var guard) && guard.ValueKind == JsonValueKind.Object && Str(guard, "state") is { Length: > 0 } state)
        {
            cool.Add($"thermal guard {state}" + (guard.TryGetProperty("limitC", out var lim) && lim.ValueKind == JsonValueKind.Number ? $" (limit {lim.GetRawText()} C)" : ""));
        }
        if (cool.Count > 0)
        {
            lines.Add("Cooling: " + string.Join(", ", cool));
        }
    }

    private static void AddLighting(List<string> lines, JsonDocument? doc)
    {
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        var root = doc.RootElement;
        var parts = new List<string>();
        foreach (var (key, label) in new[] { ("sync", "sync"), ("currentEffect", "effect"), ("globalBrightness", "brightness"), ("staticColor", "static color") })
        {
            if (root.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                // Brightness is a 0 to 1 fraction on the wire; the write tool and the user speak percent.
                var text = v.ValueKind == JsonValueKind.String
                    ? v.GetString()
                    : key == "globalBrightness" && v.TryGetDouble(out var fraction) ? $"{Math.Round(fraction * 100)}%" : v.GetRawText();
                if (!string.IsNullOrEmpty(text))
                {
                    parts.Add($"{label} {text}");
                }
            }
        }
        if (parts.Count > 0)
        {
            lines.Add("Lighting: " + string.Join(", ", parts));
        }
    }

    private static void AddProfiles(List<string> lines, JsonDocument? doc)
    {
        if (doc is null || !doc.RootElement.TryGetProperty("profiles", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        var parts = list.EnumerateArray().Take(MaxProfiles).Select(p =>
            (Str(p, "name") ?? "?") + (p.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True ? " (active)" : "")).ToList();
        lines.Add("Profiles: " + (parts.Count == 0 ? "none" : string.Join(", ", parts)));
    }

    private static string? Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Flag(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    private static string Num(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetRawText() : "?";
}
