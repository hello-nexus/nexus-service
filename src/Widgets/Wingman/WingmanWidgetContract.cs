using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nexus.Service.Widgets.Wingman;

/// <summary>One value as the source writes it: a string, number, boolean, array, object or function. An expression the source computes has no literal.</summary>
public sealed record ContractLit(string T, string? V = null, List<ContractLit?>? Raw = null, List<ContractEntry>? Entries = null, bool Opaque = false);

public sealed record ContractEntry(string? Key, ContractLit? Lit);

public sealed record ContractIssue(string Code, string Message, string? Fix);

/// <summary>What a prop may hold, as the SDK catalog declares it (kind, enum values, union members, array item, object fields).</summary>
public sealed record ContractSpec(string Kind, string? Name, bool Required, bool IconName, IReadOnlyList<string> Values, IReadOnlyList<ContractSpec> Of, ContractSpec? Item, IReadOnlyList<ContractSpec> Fields);

public sealed record ContractComponent(string Name, bool TakesChildren, IReadOnlyList<ContractSpec> Props, IReadOnlySet<string> Events);

/// <summary>
/// The typed prop check `nexus-app validate` and the host's runtime check run, applied to the props a Wingman widget's
/// source writes as literals. The rules (which props exist, their kinds, enum values, tones, icons) are the embedded
/// wingman-widget-contract.json that nexus-web generates from the SDK catalog; this class only reads literals out of the
/// source and applies the same value check. WingmanWidgetContractTests holds it to vectors generated from the SDK's own code.
/// </summary>
public sealed partial class WingmanWidgetContract
{
    public const string Resource = "wingman-widget-contract.json";

    private static readonly Lazy<WingmanWidgetContract> Loaded = new(() => Parse(ReadResource()));
    public static WingmanWidgetContract Current => Loaded.Value;

    public IReadOnlyDictionary<string, ContractComponent> Components { get; private init; } = new Dictionary<string, ContractComponent>();
    private IReadOnlySet<string> Tones { get; init; } = new HashSet<string>();
    private IReadOnlySet<string> Icons { get; init; } = new HashSet<string>();
    private IReadOnlyList<string> IconList { get; init; } = Array.Empty<string>();
    private IReadOnlyDictionary<string, string> NamedColors { get; init; } = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, string> PropAliases { get; init; } = new Dictionary<string, string>();
    private IReadOnlyList<string> NoStyle { get; init; } = Array.Empty<string>();
    private string NoStyleFix { get; init; } = "";
    private IReadOnlyDictionary<string, string> DomToSdk { get; init; } = new Dictionary<string, string>();

    internal static WingmanWidgetContract Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();
        static Dictionary<string, string> Map(JsonElement e) => e.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        var components = new Dictionary<string, ContractComponent>(StringComparer.Ordinal);
        foreach (var p in r.GetProperty("components").EnumerateObject())
        {
            components[p.Name] = new ContractComponent(
                p.Name,
                p.Value.GetProperty("takesChildren").GetBoolean(),
                p.Value.GetProperty("props").EnumerateArray().Select(ParseSpec).ToList(),
                Strings(p.Value.GetProperty("events")).ToHashSet(StringComparer.Ordinal));
        }
        var icons = Strings(r.GetProperty("icons"));
        return new WingmanWidgetContract
        {
            Components = components,
            Tones = Strings(r.GetProperty("tones")).ToHashSet(StringComparer.Ordinal),
            Icons = icons.ToHashSet(StringComparer.Ordinal),
            IconList = icons,
            NamedColors = Map(r.GetProperty("namedColors")),
            PropAliases = Map(r.GetProperty("propAliases")),
            NoStyle = Strings(r.GetProperty("noStyle")),
            NoStyleFix = r.GetProperty("noStyleFix").GetString()!,
            DomToSdk = Map(r.GetProperty("domToSdk")),
        };
    }

    internal static ContractSpec ParseSpec(JsonElement e)
    {
        static bool Flag(JsonElement x, string name) => x.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.True;
        IReadOnlyList<T> List<T>(string name, Func<JsonElement, T> map) =>
            e.TryGetProperty(name, out var a) ? a.EnumerateArray().Select(map).ToList() : Array.Empty<T>();
        return new ContractSpec(
            e.GetProperty("kind").GetString()!,
            e.TryGetProperty("name", out var n) ? n.GetString() : null,
            Flag(e, "required"),
            Flag(e, "iconName"),
            List("values", x => x.GetString()!),
            List("of", ParseSpec),
            e.TryGetProperty("item", out var item) ? ParseSpec(item) : null,
            List("fields", ParseSpec));
    }

    private static string ReadResource()
    {
        using var stream = typeof(WingmanWidgetContract).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"Embedded resource {Resource} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // ---- the SDK's value check (sdk/cli/contractText.mjs: accepts, checkSpec, checkObjectSpec) -------------------

    private static readonly Regex Hex = HexPattern();

    [GeneratedRegex("^#([0-9a-f]{3}|[0-9a-f]{6})$", RegexOptions.IgnoreCase)]
    private static partial Regex HexPattern();

    private bool Accepts(ContractSpec spec, ContractLit lit) => spec.Kind switch
    {
        "enum" => lit.T == "string" && spec.Values.Contains(lit.V!),
        "tone" => lit.T == "string" && Tones.Contains(lit.V!),
        "color" => lit.T == "string" && (Tones.Contains(lit.V!) || Hex.IsMatch(lit.V!)),
        "string" or "number" or "boolean" => lit.T == spec.Kind,
        "array" or "tuple" => lit.T == "array",
        "object" => lit.T == "object",
        "function" => lit.T == "function",
        "union" => spec.Of.Any(o => Accepts(o, lit)),
        _ => true,
    };

    private static string Q(string s) => "`" + s + "`";

    private static string Clip(string s, int max = 40)
    {
        var t = Regex.Replace(s, "[\\u0000-\\u001f\\u007f-\\u009f]", " ");
        return t.Length > max ? t[..max] + "..." : t;
    }

    private static string OneOf(IEnumerable<string> xs, int max = 14)
    {
        var list = xs.ToList();
        return list.Count > max ? string.Join(", ", list.Take(max)) + ", ..." : string.Join(", ", list);
    }

    private string ExpectedText(ContractSpec spec) => spec.Kind switch
    {
        "enum" => "one of " + string.Join(", ", spec.Values.Select(v => $"\"{v}\"")),
        "tone" => $"a tone token ({OneOf(Tones, 6)})",
        "color" => "a tone token or a #rgb / #rrggbb color",
        "array" or "tuple" => "an array",
        "object" => "an object",
        "union" => string.Join(" or ", spec.Of.Select(ExpectedText)),
        _ => "a " + spec.Kind,
    };

    private static string ShowLit(ContractLit lit) => lit.T switch
    {
        "string" => $"\"{Clip(lit.V!)}\"",
        "array" or "object" or "function" => "a " + lit.T,
        _ => lit.V ?? lit.T,
    };

    private static string? Closest(string name, IEnumerable<string> candidates)
    {
        var n = name.ToLowerInvariant();
        string? best = null;
        var bd = int.MaxValue;
        foreach (var c in candidates)
        {
            var d = string.Equals(c, n, StringComparison.OrdinalIgnoreCase) ? 0 : Levenshtein(n, c.ToLowerInvariant());
            if (d < bd) { bd = d; best = c; }
        }
        return bd <= Math.Max(2, n.Length / 3) ? best : null;
    }

    private static int Levenshtein(string a, string b)
    {
        var prev = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var cur = new int[b.Length + 1];
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }
            prev = cur;
        }
        return prev[b.Length];
    }

    /// <summary>Checks one literal against its spec; every problem goes to <paramref name="emit"/>.</summary>
    public void CheckSpec(ContractSpec spec, ContractLit? lit, string label, Action<ContractIssue> emit)
    {
        if (lit is null || lit.T == "null") return;
        if (lit.T == "function" && spec.Kind is not ("function" or "any" or "node"))
        {
            emit(new ContractIssue("function-prop", $"{label} cannot take a function: functions cannot cross to the host",
                spec.Kind == "enum" ? "pass one of " + string.Join(", ", spec.Values.Select(Q)) + " instead" : "pass a plain value (string, number, boolean, array or object)"));
            return;
        }
        if (spec.IconName && lit.T == "string")
        {
            if (!Icons.Contains(lit.V!))
            {
                var c = Closest(lit.V!, IconList);
                emit(new ContractIssue("unknown-icon", $"{label} \"{Clip(lit.V!)}\" is not an icon name", c is not null ? $"did you mean {Q(c)}?" : "pick a name from the icon list in the authoring guide"));
            }
            return;
        }
        if (!Accepts(spec, lit))
        {
            if (spec.Kind == "enum" && lit.T == "string")
            {
                var c = Closest(lit.V!, spec.Values);
                emit(new ContractIssue("bad-enum", $"{label} \"{Clip(lit.V!)}\" is not valid. Allowed: {string.Join(", ", spec.Values)}", c is not null ? $"did you mean {Q(c)}?" : "use one of " + string.Join(", ", spec.Values.Select(Q))));
            }
            else if ((spec.Kind is "color" or "tone" || (spec.Kind == "union" && spec.Of.Any(o => o.Kind == "color"))) && lit.T == "string")
            {
                var norm = Regex.Replace(lit.V!.ToLowerInvariant(), "[_\\s]+", "-");
                var c = Tones.FirstOrDefault(t => t.ToLowerInvariant() == norm);
                NamedColors.TryGetValue(norm, out var hex);
                emit(new ContractIssue("bad-color", $"{label} \"{Clip(lit.V!)}\" is not a tone token or hex color",
                    c is not null ? $"did you mean {Q(c)}?" : hex is not null ? $"named colors do nothing; use {Q(hex)}, or a token ({OneOf(Tones, 8)})" : $"use a token ({OneOf(Tones, 8)}) or a #rrggbb hex color; named colors and rgb() do nothing"));
            }
            else
            {
                string? fix = null;
                if (spec.Kind == "number" && lit.T == "string" && Regex.IsMatch(lit.V!, "^-?\\d+(\\.\\d+)?$")) fix = $"write it as a number: {{{Clip(lit.V!)}}}";
                else if (spec.Kind == "boolean" && lit.T == "string" && Regex.IsMatch(lit.V!, "^(true|false)$")) fix = $"write it as a boolean: {{{lit.V}}}";
                else if (spec.Kind == "string" && lit.T == "number") fix = $"write it as a string: \"{lit.V}\"";
                else if (spec.Kind == "boolean" && lit.T == "number") fix = "use `true` or `false`";
                emit(new ContractIssue("bad-type", $"{label} expects {ExpectedText(spec)}, got {ShowLit(lit)}", fix ?? $"pass {ExpectedText(spec)}"));
            }
            return;
        }
        if (lit.T == "array" && spec.Kind == "array")
        {
            if (spec.Item is not null)
            {
                foreach (var el in lit.Raw ?? new List<ContractLit?>()) CheckSpec(spec.Item, el, $"{label} entry", emit);
            }
        }
        else if (lit.T == "object" && spec.Kind == "object" && spec.Fields.Count > 0) CheckObjectSpec(spec, lit, label, emit);
        else if (lit.T == "object" && spec.Kind == "union")
        {
            var o = spec.Of.FirstOrDefault(x => x.Kind == "object" && x.Fields.Count > 0);
            if (o is not null) CheckObjectSpec(o, lit, label, emit);
        }
    }

    private void CheckObjectSpec(ContractSpec spec, ContractLit lit, string label, Action<ContractIssue> emit)
    {
        var fields = spec.Fields;
        var names = fields.Select(f => f.Name!).ToList();
        var entries = lit.Entries ?? new List<ContractEntry>();
        var keys = entries.Where(e => e.Key is not null).Select(e => e.Key!).ToList();
        var missing = lit.Opaque ? new List<ContractSpec>() : fields.Where(f => f.Required && !keys.Contains(f.Name!)).ToList();
        var known = keys.Count(k => names.Contains(k));
        var extras = entries.Count(e => e.Key is not null && !names.Contains(e.Key));
        foreach (var e in entries)
        {
            if (e.Key is null) continue;
            var field = fields.FirstOrDefault(f => f.Name == e.Key);
            if (field is null)
            {
                var c = Closest(e.Key, names);
                if (c is not null || known == 0 || missing.Count > 0 || extras > known)
                {
                    emit(new ContractIssue("unknown-field", $"{label} has no field {Q(Clip(e.Key))}", c is not null ? $"did you mean {Q(c)}? Fields: {string.Join(", ", names)}" : $"fields: {string.Join(", ", names)}"));
                }
            }
            else if (e.Lit is not null) CheckSpec(field, e.Lit, $"{label}.{e.Key}", emit);
        }
        foreach (var f in missing) emit(new ContractIssue("missing-field", $"{label} is missing the required field {Q(f.Name!)}", $"add {Q(f.Name!)}"));
    }

    // ---- reading component calls out of the source ----------------------------------------------------------------

    [GeneratedRegex(@"(?<![\w$.])(?:h|createElement|React\.createElement)\(\s*([A-Z][\w$]*)\s*,\s*\{")]
    private static partial Regex ComponentCall();

    [GeneratedRegex(@"(?<![\w$.])(?:h|createElement|React\.createElement)\(\s*(['""])([a-z][a-z0-9]*)\1")]
    private static partial Regex DomCall();

    /// <summary>The blocking problems in the props the source writes as literals; empty when it is clean.</summary>
    public IReadOnlyList<string> Check(string code)
    {
        var errors = new List<string>();
        void Add(int index, ContractIssue i) =>
            errors.Add($"Prop contract, line {1 + code.AsSpan(0, index).Count('\n')}: {i.Message} [{i.Code}]{(string.IsNullOrEmpty(i.Fix) ? "" : $". Fix: {i.Fix}")}");

        foreach (Match m in DomCall().Matches(code))
        {
            var tag = m.Groups[2].Value;
            DomToSdk.TryGetValue(tag, out var sdk);
            Add(m.Index, new ContractIssue("raw-dom", $"<{Clip(tag)}> is a raw DOM element; there is no DOM in an app", sdk is not null ? $"use {Q(sdk)}" : "compose components from `UI`"));
        }
        foreach (Match m in ComponentCall().Matches(code))
        {
            if (!Components.TryGetValue(m.Groups[1].Value, out var comp)) continue;
            var parser = new JsLiteralParser(code, m.Index + m.Length - 1);
            var props = parser.ParseValue();
            if (props is not { T: "object" }) continue;
            CheckProps(comp, props, i => Add(m.Index, i));
        }
        return errors;
    }

    private void CheckProps(ContractComponent comp, ContractLit props, Action<ContractIssue> emit)
    {
        var specs = comp.Props.ToDictionary(p => p.Name!, StringComparer.Ordinal);
        var valid = specs.Keys.Concat(comp.Events).Concat(comp.TakesChildren ? new[] { "children" } : Array.Empty<string>()).ToList();
        var given = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in props.Entries ?? new List<ContractEntry>())
        {
            if (e.Key is null) continue;
            given.Add(e.Key);
            if (specs.TryGetValue(e.Key, out var spec))
            {
                CheckSpec(spec, e.Lit, $"{comp.Name} {e.Key}", emit);
                continue;
            }
            if (comp.Events.Contains(e.Key) || e.Key is "key" or "ref" or "children") continue;
            string fix;
            if (NoStyle.Contains(e.Key)) fix = NoStyleFix;
            else if (PropAliases.TryGetValue(e.Key, out var alias) && valid.Contains(alias)) fix = $"use {Q(alias)}";
            else if (Regex.IsMatch(e.Key, "^on[A-Z]")) fix = comp.Events.Count > 0 ? $"{comp.Name} events: {string.Join(", ", comp.Events)}" : $"{comp.Name} has no events; put the handler on a pressable component";
            else
            {
                var c = Closest(e.Key, valid);
                fix = c is not null ? $"did you mean {Q(c)}?" : $"valid props: {string.Join(", ", valid)}";
            }
            emit(new ContractIssue("unknown-prop", $"{comp.Name} has no prop {Q(Clip(e.Key))}", fix));
        }
        if (props.Opaque) return;
        foreach (var p in comp.Props.Where(p => p.Required && !given.Contains(p.Name!)))
        {
            emit(new ContractIssue("missing-prop", $"{comp.Name} needs the {Q(p.Name!)} prop", $"add {p.Name}: ..."));
        }
    }
}

/// <summary>Reads one JavaScript value at a position: literals become a <see cref="ContractLit"/>, anything computed is skipped and reads as no literal.</summary>
internal sealed partial class JsLiteralParser
{
    private readonly string _s;
    private int _i;

    public JsLiteralParser(string source, int position)
    {
        _s = source;
        _i = position;
    }

    private bool End => _i >= _s.Length;

    private void SkipSpace()
    {
        while (!End)
        {
            if (char.IsWhiteSpace(_s[_i])) _i++;
            else if (_s[_i] == '/' && _i + 1 < _s.Length && _s[_i + 1] == '/') { while (!End && _s[_i] != '\n') _i++; }
            else if (_s[_i] == '/' && _i + 1 < _s.Length && _s[_i + 1] == '*') { var close = _s.IndexOf("*/", _i + 2, StringComparison.Ordinal); _i = close < 0 ? _s.Length : close + 2; }
            else break;
        }
    }

    private bool AtDelimiter()
    {
        SkipSpace();
        return End || _s[_i] is ',' or '}' or ']' or ')';
    }

    /// <summary>Advances past an expression the parser does not read, to the comma or closer that ends it.</summary>
    private void SkipExpression()
    {
        var depth = 0;
        while (!End)
        {
            var c = _s[_i];
            if (c is '\'' or '"') { SkipString(c); continue; }
            if (c == '`') { SkipTemplate(); continue; }
            if (c == '/' && _i + 1 < _s.Length && _s[_i + 1] is '/' or '*') { SkipSpace(); continue; }
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}')
            {
                if (depth == 0) return;
                depth--;
            }
            else if (c == ',' && depth == 0) return;
            _i++;
        }
    }

    private void SkipString(char quote)
    {
        _i++;
        while (!End && _s[_i] != quote)
        {
            if (_s[_i] == '\\') _i++;
            _i++;
        }
        _i++;
    }

    private void SkipTemplate()
    {
        _i++;
        while (!End && _s[_i] != '`')
        {
            if (_s[_i] == '\\') { _i += 2; continue; }
            if (_s[_i] == '$' && _i + 1 < _s.Length && _s[_i + 1] == '{')
            {
                _i += 2;
                var depth = 1;
                while (!End && depth > 0)
                {
                    if (_s[_i] is '\'' or '"') { SkipString(_s[_i]); continue; }
                    if (_s[_i] == '`') { SkipTemplate(); continue; }
                    if (_s[_i] == '{') depth++;
                    else if (_s[_i] == '}') depth--;
                    _i++;
                }
                continue;
            }
            _i++;
        }
        _i++;
    }

    /// <summary>Parses the value at the position and leaves the parser after it; null when the value is computed.</summary>
    public ContractLit? ParseValue()
    {
        SkipSpace();
        if (End) return null;
        var c = _s[_i];
        var start = _i;
        ContractLit? lit = null;
        if (c is '\'' or '"') lit = ReadString(c);
        else if (c == '`') lit = ReadTemplate();
        else if (char.IsDigit(c) || c is '-' or '+' or '.') lit = ReadNumber();
        else if (c == '[') return ReadArray();
        else if (c == '{') return ReadObject();
        else if (char.IsLetter(c) || c is '_' or '$' or '(')
        {
            lit = ReadKeywordOrFunction();
        }
        if (lit is not null && AtDelimiter()) return lit;
        // Something computed follows a literal ('a' + b, 3 * x): it has no single literal value.
        _i = lit is null ? start : _i;
        SkipExpression();
        return null;
    }

    private ContractLit? ReadString(char quote)
    {
        var sb = new StringBuilder();
        var i = _i + 1;
        while (i < _s.Length && _s[i] != quote)
        {
            if (_s[i] == '\\' && i + 1 < _s.Length)
            {
                var n = _s[i + 1];
                sb.Append(n switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => n });
                i += 2;
                continue;
            }
            sb.Append(_s[i++]);
        }
        _i = i + 1;
        return new ContractLit("string", sb.ToString());
    }

    private ContractLit? ReadTemplate()
    {
        var start = _i;
        SkipTemplate();
        var body = _s.Substring(start + 1, Math.Max(0, _i - start - 2));
        return body.Contains("${", StringComparison.Ordinal) ? null : new ContractLit("string", body);
    }

    private ContractLit? ReadNumber()
    {
        var m = NumberPattern().Match(_s, _i);
        if (!m.Success || m.Index != _i) return null;
        _i += m.Length;
        return new ContractLit("number", double.Parse(m.Value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture));
    }

    [GeneratedRegex(@"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")]
    private static partial Regex NumberPattern();

    private ContractLit? ReadKeywordOrFunction()
    {
        var rest = _s.AsSpan(_i);
        foreach (var (word, lit) in new[] { ("true", new ContractLit("boolean", "true")), ("false", new ContractLit("boolean", "false")), ("null", new ContractLit("null")), ("undefined", new ContractLit("null")) })
        {
            if (rest.StartsWith(word, StringComparison.Ordinal) && (rest.Length == word.Length || !(char.IsLetterOrDigit(rest[word.Length]) || rest[word.Length] is '_' or '$')))
            {
                _i += word.Length;
                return lit;
            }
        }
        if (FunctionStart().IsMatch(_s[_i..Math.Min(_s.Length, _i + 200)]))
        {
            SkipExpression();
            return new ContractLit("function");
        }
        return null;
    }

    [GeneratedRegex(@"^(?:async\s+)?(?:function\b|(?:\([^)]*\)|[\w$]+)\s*=>)")]
    private static partial Regex FunctionStart();

    private ContractLit ReadArray()
    {
        _i++;
        var items = new List<ContractLit?>();
        var opaque = false;
        while (true)
        {
            SkipSpace();
            if (End) break;
            if (_s[_i] == ']') { _i++; break; }
            if (_s[_i] == ',') { _i++; continue; }
            if (_s.AsSpan(_i).StartsWith("...", StringComparison.Ordinal)) { opaque = true; SkipExpression(); continue; }
            items.Add(ParseValue());
        }
        return new ContractLit("array", Raw: items, Opaque: opaque);
    }

    private ContractLit ReadObject()
    {
        _i++;
        var entries = new List<ContractEntry>();
        var opaque = false;
        while (true)
        {
            SkipSpace();
            if (End) break;
            if (_s[_i] == '}') { _i++; break; }
            if (_s[_i] == ',') { _i++; continue; }
            if (_s.AsSpan(_i).StartsWith("...", StringComparison.Ordinal)) { opaque = true; SkipExpression(); continue; }
            if (_s[_i] == '[')
            {
                opaque = true;
                _i++;
                SkipExpression();
                if (!End && _s[_i] == ']') _i++;
                SkipSpace();
                if (!End && _s[_i] == ':') { _i++; ParseValue(); }
                continue;
            }
            var key = ReadKey();
            if (key is null) { opaque = true; SkipExpression(); continue; }
            SkipSpace();
            if (!End && _s[_i] == ':') { _i++; entries.Add(new ContractEntry(key, ParseValue())); }
            else if (!End && _s[_i] == '(') { SkipExpression(); entries.Add(new ContractEntry(key, new ContractLit("function"))); }
            else entries.Add(new ContractEntry(key, null));
        }
        return new ContractLit("object", Entries: entries, Opaque: opaque);
    }

    private string? ReadKey()
    {
        var c = _s[_i];
        if (c is '\'' or '"') return ReadString(c)?.V;
        var start = _i;
        while (!End && (char.IsLetterOrDigit(_s[_i]) || _s[_i] is '_' or '$')) _i++;
        return _i > start ? _s[start.._i] : null;
    }
}
