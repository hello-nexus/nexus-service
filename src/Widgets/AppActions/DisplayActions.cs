using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Peripherals.Hyte.Y70Display;
using Nexus.Service.Models.Displays;
using Nexus.Service.Platform.Displays;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;
using Nexus.Service.Serialization;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions exposed to declarative widgets for display brightness
/// + enumeration. Mirrors the panel-internal /displays endpoints but
/// gates each through the widget manifest's <c>capabilities.dispatch</c>
/// allowlist (handled by the dispatch route).
/// </summary>
public static class DisplayActions
{
    public static void RegisterAll(AppActionRegistry registry)
    {
        // Monitors from the display controller, then the panels with a settable backlight
        // (streamed panels, Tryx Panorama, the Q-series panel) in the same shape.
        registry.Register("displays.list", (services, _, _) =>
        {
            var controller = services.GetRequiredService<DisplayBrightnessController>();
            var dto = controller.ListDisplays();
            if (services.GetService<PanelBrightnessTargets>() is { } panels)
            {
                var attached = panels.List();
                dto.Displays.AddRange(attached);
                if (attached.Count > 0) dto.Hint = "";
            }
            // Re-serialise into a JsonElement so the dispatch response
            // can pass it through under AOT (source-generated context).
            var json = JsonSerializer.Serialize(dto, AppJsonContext.Default.DisplayListResponse);
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        }, AppActionTier.Phone);

        // Args: id (from displays.list), value (whole number 0..100), live (optional, true on a drag
        // step). A bad argument returns a failed result with the reason, never null or a thrown error.
        // Only a streamed panel has a cheap preview path, so a live step on any other target is answered
        // "ignored" and writes nothing; the committing call is the one that reaches the hardware.
        registry.MarkLiveCapable("displays.setBrightness");
        registry.Register("displays.setBrightness", async (services, args, ct) =>
        {
            var id = Str(args, "id") ?? "";
            if (id.Length == 0) return Brightness(Rejected(id, "id must be a display id from displays.list"));
            if (!TryWholePercent(args, out var brightness, out var problem)) return Brightness(Rejected(id, problem));
            var live = args is not null && args.TryGetValue("live", out var liveEl) && liveEl.ValueKind == JsonValueKind.True;

            // The host numbers the calls it sends for one target; an older call than the last commit is dropped.
            var epoch = Str(args, "__epoch") ?? "";
            long? seq = args is not null && args.TryGetValue("__seq", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number && seqEl.TryGetInt64(out var n) ? n : null;
            var key = $"{Str(args, "__appId")}|{epoch}|{id}";
            var order = services.GetService<BrightnessWriteOrder>();

            Task<DisplayBrightnessDto> Write()
            {
                if (services.GetService<PanelBrightnessTargets>() is { } panels && panels.Owns(id))
                {
                    return Task.FromResult(panels.Set(id, brightness, live));
                }
                if (live)
                {
                    return Task.FromResult(new DisplayBrightnessDto
                    {
                        Id = id,
                        RequestedBrightness = brightness,
                        Status = DisplayBrightnessWriteStatuses.Ignored,
                    });
                }
                // The level is queued by the time this returns, so the order lock covers the part that matters.
                return services.GetRequiredService<DisplayBrightnessController>().SetBrightnessAsync(id, brightness, ct);
            }

            Task<DisplayBrightnessDto> Superseded() => Task.FromResult(new DisplayBrightnessDto
            {
                Id = id,
                RequestedBrightness = brightness,
                Status = DisplayBrightnessWriteStatuses.Superseded,
            });

            var result = await (order is null ? Write() : order.Run(key, seq, !live, Write, Superseded));
            return Brightness(result);
        }, AppActionTier.Phone);

        // Which DDC-only HYTE panel is attached, as a Y70DisplayProtocol
        // variant key ("y70-gw" / "y70-ina"), or "" when none is. An app whose
        // content ships with one specific panel gates itself on this rather
        // than enumerating displays itself.
        registry.Register("displays.panelVariant", (services, _, _) =>
        {
            var topology = services.GetRequiredService<DisplayTopologyService>();
            var variant = topology.DdcOnlyY70Variant();
#if DEV_TOOLS
            // The Tools-page override stands in for a panel that is not attached.
            if (variant.Length == 0) variant = DevPanelVariantOverride.Variant;
#endif
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("variant", variant);
                writer.WriteEndObject();
            }
            using var doc = JsonDocument.Parse(buffer.WrittenMemory);
            return System.Threading.Tasks.Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        });
    }

    private static DisplayBrightnessDto Rejected(string id, string reason) => new()
    {
        Id = id,
        Status = DisplayBrightnessWriteStatuses.Failed,
        Error = reason,
    };

    private static JsonElement? Brightness(DisplayBrightnessDto dto)
    {
        var json = JsonSerializer.Serialize(dto, AppJsonContext.Default.DisplayBrightnessDto);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>The value argument as a whole percent 0..100. A JSON number, or a whole number in a string (kept for older widgets); a fraction, a
    /// non-finite value or anything else is refused with the reason.</summary>
    internal static bool TryWholePercent(Dictionary<string, JsonElement>? args, out int percent, out string problem)
    {
        percent = 0;
        problem = "value must be a whole number from 0 to 100";
        if (args is null || !args.TryGetValue("value", out var el)) return false;
        double number;
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (!el.TryGetDouble(out number)) return false;
        }
        else if (el.ValueKind == JsonValueKind.String
            && int.TryParse(el.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var whole))
        {
            // Widgets written before the argument was checked may pass the level as text; a whole number in text stays accepted.
            number = whole;
        }
        else
        {
            return false;
        }
        if (!double.IsFinite(number) || number != Math.Floor(number)) return false;
        if (number < 0 || number > 100)
        {
            problem = "value must be between 0 and 100";
            return false;
        }
        percent = (int)number;
        return true;
    }

    /// <summary>Convenience list of all action names this module owns -
    /// used by tests and the documented allowlist for the bundled
    /// displays widget.</summary>
    public static IReadOnlyList<string> AllActions => new[]
    {
        "displays.list", "displays.setBrightness", "displays.panelVariant",
    }.ToList();
}
