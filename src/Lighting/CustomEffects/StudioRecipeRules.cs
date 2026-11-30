using System.Collections.Generic;
using System.Text.Json;

namespace Nexus.Service.Lighting.CustomEffects;

/// <summary>
/// Checks a recipe authored outside the Studio against the color wheel rule. Only the color stage
/// puts hue into a Studio shader, so exactly one wheelcolor block, with the palette and colors blocks
/// and per-block color values refused, means every color in the shader comes from the wheel.
/// Everything else (block types, params, limits) is checked by the dashboard compiler.
/// </summary>
public static class StudioRecipeRules
{
    public const string WheelBlock = "wheelcolor";
    private static readonly HashSet<string> OwnColorBlocks = new(System.StringComparer.Ordinal) { "palette", "colors" };

    /// <summary>The first problem, or null when the recipe follows the rule.</summary>
    public static string? Validate(string? recipeJson)
    {
        if (string.IsNullOrWhiteSpace(recipeJson))
        {
            return "recipe is required";
        }
        try
        {
            using var doc = JsonDocument.Parse(recipeJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("blocks", out var blocks)
                || blocks.ValueKind != JsonValueKind.Array)
            {
                return "recipe must be an object with a blocks array";
            }
            var wheel = 0;
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object
                    || !block.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                {
                    return "every block needs a string type";
                }
                var name = type.GetString()!;
                if (OwnColorBlocks.Contains(name))
                {
                    return $"the '{name}' block carries colors of its own; colors must come from the color wheel, so use one 'wheelcolor' block instead";
                }
                if (block.TryGetProperty("colors", out _))
                {
                    return "blocks may not set colors; colors must come from the color wheel (set recipe hue and colorize to choose the wheel range)";
                }
                if (name == WheelBlock)
                {
                    wheel++;
                }
            }
            return wheel == 1
                ? null
                : $"exactly one '{WheelBlock}' block is required (found {wheel}); it colors the effect from the color wheel";
        }
        catch (JsonException)
        {
            return "recipe is not valid JSON";
        }
    }
}
