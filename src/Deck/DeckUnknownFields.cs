using System.Collections.Generic;
using System.Text.Json;

namespace Nexus.Service.Deck;

/// <summary>
/// The hand-written deck converters read the keys they know and keep every other key of the object, so a build that does not
/// know a field writes it back (see <c>UnknownFields</c> for the settings convention).
/// </summary>
internal static class DeckUnknownFields
{
    /// <summary>The members of <paramref name="obj"/> the converter did not read (a name not in <paramref name="consumed"/>) and does not drop, or null when there are none.</summary>
    public static Dictionary<string, JsonElement>? Capture(JsonElement obj, ISet<string> consumed, params string[] dropped)
    {
        Dictionary<string, JsonElement>? kept = null;
        foreach (var property in obj.EnumerateObject())
        {
            if (!consumed.Contains(property.Name) && System.Array.IndexOf(dropped, property.Name) < 0)
            {
                (kept ??= new Dictionary<string, JsonElement>())[property.Name] = property.Value.Clone();
            }
        }
        return kept;
    }

    /// <summary>The members of <paramref name="obj"/> whose name is not in <paramref name="known"/>, or null when there are none.</summary>
    public static Dictionary<string, JsonElement>? Capture(JsonElement obj, params string[] known) =>
        Capture(obj, new HashSet<string>(known));

    public static void Write(Utf8JsonWriter writer, Dictionary<string, JsonElement>? kept, params string[] written) =>
        Write(writer, kept, new HashSet<string>(written));

    /// <summary>Writes the kept members, skipping a name the converter already wrote.</summary>
    public static void Write(Utf8JsonWriter writer, Dictionary<string, JsonElement>? kept, ISet<string> written)
    {
        if (kept is null)
        {
            return;
        }
        foreach (var (name, value) in kept)
        {
            if (written.Contains(name))
            {
                continue;
            }
            writer.WritePropertyName(name);
            value.WriteTo(writer);
        }
    }
}
