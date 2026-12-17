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
/// The recipe stored beside a Wingman-written shader: the sliders and color pickers its hint_range declarations make, so the Lighting page
/// can list, rename and delete the effect and show those sliders. The web parses it again with the same bounds and
/// stays the final validator; a recipe it rejects hides the effect there.
/// </summary>
internal static class CodeEffectRecipe
{
    public const int MaxParams = 8;
    public const int MaxColors = 4;
    public const int MaxLabelChars = 40;
    public const double ValueLimit = 10000;

    /// <summary>Wire units of a neutral Studio recipe's speed, the value its compiler bakes as 1x.</summary>
    private const int NeutralSpeed = 50;

    private static readonly Regex NamePattern = new(@"^u_[A-Za-z][A-Za-z0-9_]{0,31}$", RegexOptions.CultureInvariant);
    // A uniform declaration on its own line: the type, then the name. Reading the lines in order gives the slider order.
    private static readonly Regex Declaration = new(@"^\s*uniform\s+(?:(?:lowp|mediump|highp)\s+)?(\w+)\s+(u_\w+)(\s*\[)?", RegexOptions.CultureInvariant);
    // The three parts of a color picker: one name, then Hue, Sat or Val, as the built-in effects' color slots are named.
    private static readonly Regex ColorPart = new(@"^(u_[A-Za-z]\w*)(Hue|Sat|Val)$", RegexOptions.CultureInvariant);
    private static readonly Regex WordBreak = new(@"(?<=[a-z0-9])(?=[A-Z])|_+", RegexOptions.CultureInvariant);

    public sealed record Param(string Name, string Label, double Min, double Max, double Def);

    /// <summary>One color picker: uniforms Name + Hue, Sat and Val, each 0 to 1.</summary>
    public sealed record Color(string Name, string Label, double Hue, double Sat, double Val);

    public sealed record Controls(IReadOnlyList<Param> Params, IReadOnlyList<Color> Colors, string? Error = null)
    {
        public static Controls Refused(string error) => new(Array.Empty<Param>(), Array.Empty<Color>(), error);
    }

    /// <summary>The sliders and color pickers the source declares, in declaration order, or the reason it cannot be saved.</summary>
    public static Controls FromSource(string source)
    {
        Dictionary<string, ShaderParamSpec> specs;
        try
        {
            specs = ShaderParamSpec.Parse(source);
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            return Controls.Refused("a hint_range has a number that is not valid; write plain decimals like 0.05");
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
        var result = new List<Param>();
        var found = new List<ShaderParamSpec>();
        foreach (var spec in specs.Values.Where(s => s.Declared))
        {
            var at = declared.FindIndex(d => d.Name == spec.Name);
            if (at < 0)
            {
                return Controls.Refused($"slider {spec.Name} must be declared alone on its line, as: uniform float {spec.Name}; // hint_range(min, max, step) = default");
            }
            if (declared[at].Array)
            {
                return Controls.Refused($"{spec.Name} is an array; a hint_range slider must be a single float");
            }
            if (declared[at].Type != "float")
            {
                return Controls.Refused($"{spec.Name} is a {declared[at].Type}; only a float uniform can have a hint_range slider (use several floats instead)");
            }
            found.Add(spec);
        }
        found = found.OrderBy(s => declared.FindIndex(d => d.Name == s.Name)).ToList();
        foreach (var spec in found)
        {
            if (!NamePattern.IsMatch(spec.Name))
            {
                return Controls.Refused($"slider {spec.Name} must be u_ then a letter, then letters, digits or underscores, at most 34 characters in all");
            }
            if (!float.IsFinite(spec.Min) || !float.IsFinite(spec.Max) || !float.IsFinite(spec.Default)
                || Math.Abs(spec.Min) > ValueLimit || Math.Abs(spec.Max) > ValueLimit || spec.Min >= spec.Max)
            {
                return Controls.Refused($"slider {spec.Name} needs a hint_range with min below max, both within {ValueLimit:0}");
            }
            result.Add(new Param(spec.Name, LabelFor(spec.Name), spec.Min, spec.Max, Math.Clamp(spec.Default, spec.Min, spec.Max)));
        }
        return GroupColors(result);
    }

    /// <summary>Takes every complete Hue, Sat and Val set out of the sliders and makes it one color picker; a lone hue stays a slider.</summary>
    private static Controls GroupColors(List<Param> all)
    {
        var sliders = new List<Param>();
        var colors = new List<Color>();
        foreach (var p in all)
        {
            var part = ColorPart.Match(p.Name);
            var name = part.Groups[1].Value;
            var hue = part.Success ? all.Find(x => x.Name == name + "Hue") : null;
            var sat = part.Success ? all.Find(x => x.Name == name + "Sat") : null;
            var val = part.Success ? all.Find(x => x.Name == name + "Val") : null;
            if (hue is null || sat is null || val is null)
            {
                sliders.Add(p);
                continue;
            }
            if (p.Min != 0 || p.Max != 1)
            {
                return Controls.Refused($"{p.Name} is part of color {name} and needs hint_range(0.0, 1.0, 0.01)");
            }
            if (!colors.Exists(c => c.Name == name))
            {
                colors.Add(new Color(name, ColorLabelFor(name), hue.Def, sat.Def, val.Def));
            }
        }
        if (colors.Count > MaxColors)
        {
            return Controls.Refused($"at most {MaxColors} colors are allowed, you declared {colors.Count}");
        }
        if (sliders.Count + colors.Count > MaxParams)
        {
            return Controls.Refused($"at most {MaxParams} sliders (uniforms with a hint_range, a color counting as one) are allowed, you declared {sliders.Count + colors.Count}");
        }
        return new Controls(sliders, colors);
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

    /// <summary>"u_glow" reads "Glow"; a single letter says nothing alone, so "u_a" reads "Color A".</summary>
    private static string ColorLabelFor(string name) => name.Length == 3 ? "Color " + char.ToUpperInvariant(name[2]) : LabelFor(name);

    public static string Json(Controls controls)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("kind", "code");
            w.WritePropertyName("params");
            w.WriteStartArray();
            foreach (var p in controls.Params)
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
            if (controls.Colors.Count > 0)
            {
                w.WritePropertyName("colors");
                w.WriteStartArray();
                foreach (var c in controls.Colors)
                {
                    w.WriteStartObject();
                    w.WriteString("name", c.Name);
                    w.WriteString("label", c.Label);
                    w.WriteNumber("hue", Round(c.Hue));
                    w.WriteNumber("sat", Round(c.Sat));
                    w.WriteNumber("val", Round(c.Val));
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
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
