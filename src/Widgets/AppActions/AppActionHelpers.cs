using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Serialization;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>Shared helpers for host-action handlers: an AOT-safe ack payload
/// and typed argument extraction.</summary>
internal static class AppActionHelpers
{
    public static JsonElement Ack(bool ok, string? message = null, string? applied = null)
    {
        var dto = new AppActionAckDto { Ok = ok, Message = message, Applied = applied };
        var json = JsonSerializer.Serialize(dto, AppJsonContext.Default.AppActionAckDto);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>A source-generated serialization of <paramref name="value"/> as a detached element, for a handler's result.</summary>
    public static JsonElement ToElement<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(value, typeInfo);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// True when the text holds a character a reader cannot see or that reorders what they see: Unicode format characters
    /// (bidi controls, zero width joiners and spaces) and line or paragraph separators. A dialog or toast showing such a
    /// string would not show what it holds, so the actions that put app text in front of the user refuse it.
    /// </summary>
    public static bool HasInvisibleFormat(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>An app-controlled name made safe to show beside text the app does not control: invisible and control characters dropped, runs of space collapsed, capped.</summary>
    public static string DisplayName(string name, int maxLength)
    {
        var kept = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Control)
            {
                continue;
            }
            kept.Append(category == UnicodeCategory.SpaceSeparator ? ' ' : rune.ToString());
        }
        var clean = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length <= maxLength) return clean;
        // Cut on whole code points: a UTF-16 cut would split a surrogate pair and leave a lone half.
        var cut = new StringBuilder();
        var units = 0;
        foreach (var rune in clean.EnumerateRunes())
        {
            if (units + rune.Utf16SequenceLength > maxLength) break;
            cut.Append(rune.ToString());
            units += rune.Utf16SequenceLength;
        }
        return cut.ToString().TrimEnd() + "...";
    }

    public static string? Str(Dictionary<string, JsonElement>? args, string key)
        => args != null && args.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    public static double? Num(Dictionary<string, JsonElement>? args, string key)
        => args != null && args.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : null;

    /// <summary>A JSON true or false; anything else (including the strings "true" and "false") is null.</summary>
    public static bool? Bool(Dictionary<string, JsonElement>? args, string key)
        => args != null && args.TryGetValue(key, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : null;

    /// <summary>Announces a lighting change on the same socket topic the routes use, so panels and app topics refetch.</summary>
    public static void BroadcastLighting(IServiceProvider services)
    {
        if (services.GetService<Nexus.Service.Sockets.MultiplexHub>() is { } hub)
        {
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
        }
    }

    /// <summary>Announces a volume or mute change on the topic the volume routes use.</summary>
    public static void BroadcastVolume(IServiceProvider services)
    {
        if (services.GetService<Nexus.Service.Sockets.MultiplexHub>() is { } hub)
        {
            Nexus.Service.Sockets.PanelTopics.BroadcastVolume(hub);
        }
    }
}
