using System.Collections.Generic;
using System.Text.Json;

namespace Nexus.Service.Deck;

/// <summary>
/// The hand-written deck converters read the keys they know and keep every other key of the object, so a build that does not
/// know a field writes it back (see <c>UnknownFields</c> for the settings convention).
/// </summary>
internal static class DeckUnknownFields
{
    /// <summary>The members of <paramref name="obj"/> whose name is not in <paramref name="known"/>, or null when there are none.</summary>
    public static Dictionary<string, JsonElement>? Capture(JsonElement obj, params string[] known)
    {
        Dictionary<string, JsonElement>? kept = null;
        foreach (var property in obj.EnumerateObject())
        {
            if (System.Array.IndexOf(known, property.Name) < 0)
            {
                (kept ??= new Dictionary<string, JsonElement>())[property.Name] = property.Value.Clone();
            }
        }
        return kept;
    }

    /// <summary>Writes the kept members, skipping a name the converter already wrote.</summary>
    public static void Write(Utf8JsonWriter writer, Dictionary<string, JsonElement>? kept, params string[] written)
    {
        if (kept is null)
        {
            return;
        }
        foreach (var (name, value) in kept)
        {
            if (System.Array.IndexOf(written, name) >= 0)
            {
                continue;
            }
            writer.WritePropertyName(name);
            value.WriteTo(writer);
        }
    }
}
