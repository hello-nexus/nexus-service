using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Nexus.Service.Persistence;

/// <summary>A top-level property of a persisted file that did not deserialize on its own, with its text exactly as the file wrote it.</summary>
internal sealed record SectionFailure(string Name, string Raw);

/// <summary>What <see cref="TolerantJson.Parse"/> read: the value built from the sections that parsed, and the ones that did not.</summary>
internal sealed class TolerantParse<T>(T value, List<SectionFailure> failures, string keptJson) where T : class
{
    public T Value { get; } = value;
    public List<SectionFailure> Failures { get; } = failures;

    /// <summary>The document without the failed sections, for the raw-text checks a migration makes against the file's content.</summary>
    public string KeptJson { get; } = keptJson;
}

/// <summary>
/// Reads a persisted file one top-level section at a time when the whole document does not deserialize, so one bad value
/// resets the section it sits in instead of the whole file. Each section is deserialized alone through the same
/// source-generated type info, so the result matches what a full read would have produced for it.
/// </summary>
internal static class TolerantJson
{
    /// <summary>Null when the text is not a JSON object (nothing to salvage); otherwise the value, with <see cref="TolerantParse{T}.Failures"/> empty on a clean read.</summary>
    public static TolerantParse<T>? Parse<T>(string json, JsonTypeInfo<T> typeInfo) where T : class
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            try
            {
                if (JsonSerializer.Deserialize(json, typeInfo) is { } whole)
                {
                    return new TolerantParse<T>(whole, [], json);
                }
            }
            catch (Exception)
            {
                // Falls through to the section-by-section read.
            }

            var failedNames = new HashSet<string>(StringComparer.Ordinal);
            var raw = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!Reads(typeInfo, prop))
                {
                    failedNames.Add(prop.Name);
                }
                // A duplicated key keeps its last text, the one a full read would have applied.
                raw[prop.Name] = prop.Value.GetRawText();
            }

            using var stream = new System.IO.MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!failedNames.Contains(prop.Name))
                    {
                        prop.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            var kept = System.Text.Encoding.UTF8.GetString(stream.ToArray());
            try
            {
                if (JsonSerializer.Deserialize(kept, typeInfo) is not { } value)
                {
                    return null;
                }
                var failures = new List<SectionFailure>();
                foreach (var name in failedNames)
                {
                    failures.Add(new SectionFailure(name, raw[name]));
                }
                return new TolerantParse<T>(value, failures, kept);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private static bool Reads<T>(JsonTypeInfo<T> typeInfo, JsonProperty prop)
    {
        using var stream = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            prop.WriteTo(writer);
            writer.WriteEndObject();
        }
        try
        {
            return JsonSerializer.Deserialize(stream.ToArray(), typeInfo) is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
