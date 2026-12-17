using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nexus.Service.Lighting.Engine.Gpu;

namespace Nexus.Service.Mcp.Tools;

/// <summary>
/// The recipe stored beside a Wingman-written shader: the sliders its hint_range declarations make, so the Lighting page
/// can list, rename and delete the effect and show those sliders. The web parses it again with the same bounds and
/// stays the final validator; a recipe it rejects hides the effect there.
/// </summary>
internal static class CodeEffectRecipe
{
    public const int MaxParams = 8;
    public const int MaxLabelChars = 40;
    public const double ValueLimit = 10000;

    /// <summary>Wire units of a neutral Studio recipe's speed, the value its compiler bakes as 1x.</summary>
    private const int NeutralSpeed = 50;

    private static readonly Regex NamePattern = new(@"^u_[A-Za-z][A-Za-z0-9_]{0,31}$", RegexOptions.CultureInvariant);
    // A uniform declaration on its own line: the type, then the name. Reading the lines in order gives the slider order.
    private static readonly Regex Declaration = new(@"^\s*uniform\s+(?:(?:lowp|mediump|highp)\s+)?(\w+)\s+(u_\w+)(\s*\[)?", RegexOptions.CultureInvariant);
    private static readonly Regex WordBreak = new(@"(?<=[a-z0-9])(?=[A-Z])|_+", RegexOptions.CultureInvariant);

    public sealed record Param(string Name, string Label, double Min, double Max, double Def);

    /// <summary>The sliders the source declares, in declaration order, or the reason it cannot be saved.</summary>
    public static (IReadOnlyList<Param> Params, string? Error) FromSource(string source)
    {
        Dictionary<string, ShaderParamSpec> specs;
        try
        {
            specs = ShaderParamSpec.Parse(source);
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            return (Array.Empty<Param>(), "a hint_range has a number that is not valid; write plain decimals like 0.05");
        }
        var declared = new List<(string Name, string Type, bool Array)>();
        foreach (var line in source.Split('\n'))
        {
            var m = Declaration.Match(line);
            if (m.Success)
            {
                declared.Add((m.Groups[2].Value, m.Groups[1].Value, m.Groups[3].Success));
            }
        }
        var found = new List<ShaderParamSpec>();
        foreach (var spec in specs.Values.Where(s => s.Declared))
        {
            var at = declared.FindIndex(d => d.Name == spec.Name);
            if (at < 0)
            {
                return (Array.Empty<Param>(), $"slider {spec.Name} must be declared alone on its line, as: uniform float {spec.Name}; // hint_range(min, max, step) = default");
            }
            if (declared[at].Array)
            {
                return (Array.Empty<Param>(), $"{spec.Name} is an array; a hint_range slider must be a single float");
            }
            if (declared[at].Type != "float")
            {
                return (Array.Empty<Param>(), $"{spec.Name} is a {declared[at].Type}; only a float uniform can have a hint_range slider (use several floats instead)");
            }
            found.Add(spec);
        }
        found = found.OrderBy(s => declared.FindIndex(d => d.Name == s.Name)).ToList();
        if (found.Count > MaxParams)
        {
            return (Array.Empty<Param>(), $"at most {MaxParams} sliders (uniforms with a hint_range) are allowed, you declared {found.Count}");
        }
        var result = new List<Param>();
        foreach (var spec in found)
        {
            if (!NamePattern.IsMatch(spec.Name))
            {
                return (Array.Empty<Param>(), $"slider {spec.Name} must be u_ then a letter, then letters, digits or underscores, at most 34 characters in all");
            }
            if (!float.IsFinite(spec.Min) || !float.IsFinite(spec.Max) || !float.IsFinite(spec.Default)
                || Math.Abs(spec.Min) > ValueLimit || Math.Abs(spec.Max) > ValueLimit || spec.Min >= spec.Max)
            {
                return (Array.Empty<Param>(), $"slider {spec.Name} needs a hint_range with min below max, both within {ValueLimit:0}");
            }
            result.Add(new Param(spec.Name, LabelFor(spec.Name), spec.Min, spec.Max, Math.Clamp(spec.Default, spec.Min, spec.Max)));
        }
        return (result, null);
    }

    /// <summary>"u_aHue" reads "A hue", "u_ring_count" reads "Ring count".</summary>
    internal static string LabelFor(string name)
    {
        var words = WordBreak.Split(name[2..]).Where(w => w.Length > 0).Select(w => w.ToLowerInvariant()).ToArray();
        var label = string.Join(' ', words);
        if (label.Length == 0)
        {
            return name;
        }
        label = char.ToUpperInvariant(label[0]) + label[1..];
        return label.Length <= MaxLabelChars ? label : label[..MaxLabelChars];
    }

    public static string Json(IReadOnlyList<Param> parameters)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("kind", "code");
            w.WritePropertyName("params");
            w.WriteStartArray();
            foreach (var p in parameters)
            {
                w.WriteStartObject();
                w.WriteString("name", p.Name);
                w.WriteString("label", p.Label);
                w.WriteNumber("min", Round(p.Min));
                w.WriteNumber("max", Round(p.Max));
                w.WriteNumber("def", Round(p.Def));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteNumber("speed", NeutralSpeed);
            w.WriteNumber("hue", 0);
            w.WriteNumber("saturation", 1);
            w.WriteNumber("contrast", 1);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // A float widened to double prints its binary noise, so values are rounded for the JSON.
    private static double Round(double v) => Math.Round(v, 4);
}
