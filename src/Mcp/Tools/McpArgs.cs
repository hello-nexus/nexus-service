using System.Text.Json;
using Nexus.Service.Widgets.AppActions;

namespace Nexus.Service.Mcp.Tools;

/// <summary>
/// Shared tools/call argument extraction. Manual JsonElement reads, not
/// reflection-bound deserialization, so every write tool stays AOT-safe.
/// </summary>
internal static class McpArgs
{
    public static string? StringArg(JsonElement? args, string name) =>
        args is { } a && a.ValueKind == JsonValueKind.Object
            && a.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static double? NumberArg(JsonElement? args, string name) =>
        args is { } a && a.ValueKind == JsonValueKind.Object
            && a.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;

    public static bool BoolArg(JsonElement? args, string name) =>
        args is { } a && a.ValueKind == JsonValueKind.Object
            && a.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>Rounds a numeric arg to the nearest int; null if absent, non-numeric, or non-finite.</summary>
    public static int? IntArg(JsonElement? args, string name) =>
        NumberArg(args, name) is { } d && double.IsFinite(d) ? (int)System.Math.Round(d) : null;

    private const int EchoChars = 24;

    /// <summary>Longest key, device or field name a refusal echoes back.</summary>
    internal const int NameEchoChars = 48;

    /// <summary>Names a received JSON value for a refusal the model can correct itself from, such as the text "false".</summary>
    public static string Describe(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                return "the text \"" + AppActionHelpers.DisplayName(el.GetString() ?? "", EchoChars) + "\"";
            case JsonValueKind.Number:
                return "the number " + AppActionHelpers.DisplayName(el.GetRawText(), EchoChars);
            case JsonValueKind.True:
            case JsonValueKind.False:
                return "a JSON boolean";
            case JsonValueKind.Array:
                return "an array";
            case JsonValueKind.Object:
                return "an object";
            default:
                return "null";
        }
    }

    /// <summary>The refusal for a value that is not a JSON boolean, naming what arrived. Typed values are never coerced from text.</summary>
    public static string NotBoolean(string name, JsonElement el) =>
        $"{name} takes a JSON boolean (true or false), not {Describe(el)}.";

    /// <summary>The refusal for a value that is not a JSON number, naming what arrived. Typed values are never coerced from text.</summary>
    public static string NotNumber(string name, JsonElement el) =>
        $"{name} takes a JSON number, not {Describe(el)}.";

    /// <summary>Null when the arg is absent or a JSON boolean; otherwise the refusal.</summary>
    public static string? CheckBool(JsonElement? args, string name) =>
        args is { } a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v)
            && v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            ? NotBoolean(name, v)
            : null;

    /// <summary>Null when the arg is absent or a JSON number; otherwise the refusal.</summary>
    public static string? CheckNumber(JsonElement? args, string name) =>
        args is { } a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v)
            && v.ValueKind != JsonValueKind.Number
            ? NotNumber(name, v)
            : null;

    /// <summary>
    /// Reads the one typed field (on, number or option) a setting takes. Another field, two fields, none, the old 'value' or a
    /// null are refused naming the field to use; the kind inside the field is checked by the caller.
    /// </summary>
    public static string? PickTypedField(string subject, string field, string hint, JsonElement? args, out JsonElement raw)
    {
        raw = default;
        var found = false;
        foreach (var name in new[] { "on", "number", "option", "value" })
        {
            if (args is { ValueKind: JsonValueKind.Object } given && given.TryGetProperty(name, out var el))
            {
                if (name != field || found)
                {
                    return $"{subject} is {hint} Send only '{field}'.";
                }
                if (el.ValueKind == JsonValueKind.Null)
                {
                    return $"{subject} is {hint}";
                }
                found = true;
                raw = el;
            }
        }
        return found ? null : $"{subject} is {hint}";
    }

    public static bool TryGetArray(JsonElement? args, string name, out JsonElement array)
    {
        if (args is { } a && a.ValueKind == JsonValueKind.Object
            && a.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
        {
            array = value;
            return true;
        }
        array = default;
        return false;
    }
}
