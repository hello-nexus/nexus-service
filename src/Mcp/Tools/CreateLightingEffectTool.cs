using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Nexus.Service.Wingman;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Wingman's scope only: saves a custom lighting effect from model-written shader code through the save route's own Validate, compile and Put; without a source it returns the authoring guide.</summary>
public sealed class CreateLightingEffectTool : IWingmanOnlyTool
{
    /// <summary>Id prefix that marks an effect Wingman made, so a retry replaces only Wingman's own effect and never one the user built.</summary>
    public const string IdPrefix = "wm";

    /// <summary>Effects Wingman may keep; its own cap so a looping model cannot fill the shared store.</summary>
    public const int MaxEffects = 24;

    private const int MaxErrorChars = 700;
    private const int SlugChars = 16;
    private const int HashChars = 12;

    /// <summary>The Studio compiler's wheel finalize, line for line (nexus-web studioCompiler.ts WHEEL_FINALIZE); S_SAT and S_CON are its neutral baked constants.</summary>
    internal const string WheelFinalize =
        "vec3 finalize(vec3 col, float hue) {\n" +
        "  float bl = dot(max(col, 0.0), vec3(0.2126, 0.7152, 0.0722));\n" +
        "  vec3 blended = mix(vec3(bl), col, clamp(u_saturation * S_SAT, 0.0, 4.0));\n" +
        "  blended = (blended - 0.5) * clamp(u_contrast * S_CON, 0.0, 4.0) + 0.5;\n" +
        "  return max(blended, 0.0);\n" +
        "}\n";

    /// <summary>What the tool puts ahead of the model's source: the Studio's own header, then the helpers and the wheel finalize it also emits.</summary>
    internal const string Header =
        "#version 330 core\n" +
        "out vec4 fragColor;\n" +
        "uniform vec2  u_resolution;\n" +
        "uniform float u_time;\n" +
        "uniform float u_speed;      // hint_range(-2.0, 2.0, 0.02) = 1.0\n" +
        "uniform float u_hue;        // hint_range(0.0, 1.0, 0.01) = 0.0\n" +
        "uniform float u_colorize;   // hint_range(0.0, 1.0, 0.01) = 0.0\n" +
        "uniform float u_saturation; // hint_range(0.0, 4.0, 0.01) = 1.0\n" +
        "uniform float u_contrast;   // hint_range(0.0, 4.0, 0.01) = 1.0\n" +
        "const float PI = 3.14159265;\n" +
        "const float S_SAT = 1.0;\n" +
        "const float S_CON = 1.0;\n" +
        "vec2 uvCentered() {\n" +
        "  vec2 u = gl_FragCoord.xy / u_resolution;\n" +
        "  u.y = 1.0 - u.y;\n" +
        "  u = u * 2.0 - 1.0;\n" +
        "  u.x *= u_resolution.x / u_resolution.y;\n" +
        "  return u;\n" +
        "}\n" +
        "vec3 hsv2rgb(vec3 c) {\n" +
        "  vec4 K = vec4(1.0, 2.0 / 3.0, 1.0 / 3.0, 3.0);\n" +
        "  vec3 p = abs(fract(c.xxx + K.xyz) * 6.0 - K.www);\n" +
        "  return c.z * mix(K.xxx, clamp(p - K.xxx, 0.0, 1.0), c.y);\n" +
        "}\n" +
        WheelFinalize;

    /// <summary>The header for a source with color pickers. Each picker carries its own saturation and the Lighting page then shows no separate Saturation slider, so a value left from an earlier version must not tint it.</summary>
    internal static readonly string ColorHeader = Header.Replace("clamp(u_saturation * S_SAT, 0.0, 4.0)", "1.0", StringComparison.Ordinal);

    private static readonly int HeaderLines = Header.Count(c => c == '\n');

    private readonly CustomEffectStore _store;
    private readonly CustomFragCompiler _compile;
    private readonly ILightingProvider _lighting;
    private readonly MultiplexHub _hub;
    private readonly AppActionRegistry _actions;
    private readonly IServiceProvider _services;
    private readonly WingmanAuthoringGate _jobs;
    private readonly WingmanSessionStore? _sessions;

    public CreateLightingEffectTool(CustomEffectStore store, CustomFragCompiler compile, ILightingProvider lighting, MultiplexHub hub,
        AppActionRegistry actions, IServiceProvider services, WingmanAuthoringGate jobs, WingmanSessionStore? sessions = null)
    {
        _store = store;
        _compile = compile;
        _lighting = lighting;
        _hub = hub;
        _actions = actions;
        _services = services;
        _jobs = jobs;
        _sessions = sessions ?? services.GetService<WingmanSessionStore>();
    }

    public string Name => "create_lighting_effect";
    public string Title => "Create Lighting Effect";

    public string Description =>
        "Saves a custom animated lighting effect from GLSL fragment shader code you write, and optionally applies it. " +
        "Read the selected id without source to get the guide, source and revision. Edit with that id, expected_revision and full source. Refetch on conflict. Omit id only for a new effect.";

    public McpCapability Capability => McpCapability.Lighting;
    public bool ReadOnly => false;

    /// <summary>The source is large and untrusted; the audit trail keeps its length and a short hash instead.</summary>
    public string AuditArgsJson(JsonElement? args)
    {
        if (args is not { ValueKind: JsonValueKind.Object } obj)
        {
            return "{}";
        }
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name == "source" && prop.Value.ValueKind == JsonValueKind.String)
                {
                    var src = prop.Value.GetString() ?? "";
                    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(src)))[..8].ToLowerInvariant();
                    w.WriteString("source", $"[{src.Length} chars, sha256 {hash}]");
                }
                else
                {
                    prop.WriteTo(w);
                }
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Over /mcp/wingman only the running job's token reaches it, so a client that merely holds the AI Integration token cannot.</summary>
    public bool AcceptsToken(string? jobToken) => _jobs.Accepts(jobToken);

    public bool IsAudited(JsonElement? args) => !string.IsNullOrEmpty(McpArgs.StringArg(args, "source"));

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"id\":{\"type\":\"string\",\"description\":\"Selected Wingman effect id. Omit source to read its current revision and code.\"}," +
        "\"expected_revision\":{\"type\":\"string\",\"description\":\"Required for edits. Copy revision from the last read of this id.\"}," +
        "\"name\":{\"type\":\"string\",\"description\":\"Required for creation. On edit omit to keep the current name.\"}," +
        "\"source\":{\"type\":\"string\",\"description\":\"GLSL after the standard header: uniform declarations, helper functions and void main(). Omit to get the guide.\"}," +
        "\"apply\":{\"type\":\"boolean\",\"description\":\"true applies the effect to every synced device right after saving.\"}" +
        "},\"additionalProperties\":false}";

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var source = McpArgs.StringArg(args, "source");
        var selected = McpArgs.StringArg(args, "id");
        var expected = McpArgs.StringArg(args, "expected_revision");
        var requestedName = McpArgs.StringArg(args, "name");
        if (!_store.EnsureAvailable()) return McpToolExecutionResult.Error(CustomEffectStore.UnavailableMessage);
        CustomEffectEntry? own = null;
        if (selected is not null)
        {
            if (!selected.StartsWith(IdPrefix, StringComparison.Ordinal) || !_jobs.CanEdit(WingmanSessionStore.EffectKey(selected))
                || (own = _store.Get(selected)) is null)
            {
                return Conflict();
            }
        }
        if (string.IsNullOrWhiteSpace(source))
        {
            if (own is null && _jobs.TargetKey is { } target && WingmanSessionStore.EffectIdOf(target) is { } effectId)
            {
                return effectId.StartsWith(IdPrefix, StringComparison.Ordinal) && _store.Get(effectId) is { } current
                    ? McpToolExecutionResult.Ok(GuideFor(current, null)) : Conflict();
            }
            return McpToolExecutionResult.Ok(GuideFor(own, requestedName));
        }
        if (own is null)
        {
            if ((_jobs.TargetKey is { } keyTarget && !WingmanSessionStore.IsEffectDraft(keyTarget))
                || (args is { ValueKind: JsonValueKind.Object } obj && (obj.TryGetProperty("id", out _) || obj.TryGetProperty("expected_revision", out _))))
            {
                return Conflict();
            }
        }
        else if (string.IsNullOrWhiteSpace(expected) || own.EditRevision != expected)
        {
            return Conflict();
        }
        var name = (requestedName ?? own?.Name ?? "").Trim();
        if (name.Length == 0 || name.Any(char.IsControl) || AppActionHelpers.HasInvisibleFormat(name))
        {
            return McpToolExecutionResult.Error("'name' is required: plain text, no control or invisible characters.");
        }
        if (source.Contains("#version", StringComparison.Ordinal))
        {
            return McpToolExecutionResult.Error("Do not write #version or the header; the tool adds it. Start with your uniform declarations or helper functions.");
        }

        var id = own?.Id ?? FreshId(name);
        var controls = CodeEffectRecipe.FromSource(source);
        if (controls.Error is not null)
        {
            return Refused(controls.Error);
        }
        var recipe = CodeEffectRecipe.Json(controls);
        var frag = (controls.Colors.Count > 0 ? ColorHeader : Header) + source;
        // The save route's order from here: the store's own rules, the GL compile, then the write.
        var problem = CustomEffectStore.Validate(id, name, recipe, frag);
        if (problem is not null)
        {
            return Refused(problem);
        }
        var compileError = _compile(frag);
        if (compileError is not null)
        {
            return Refused(compileError);
        }
        var existed = own is not null;
        if (!existed && _store.List().Count(e => e.Id.StartsWith(IdPrefix, StringComparison.Ordinal)) >= MaxEffects)
        {
            return McpToolExecutionResult.Error(
                $"Nothing was saved: you already have {MaxEffects} custom effects. Edit an existing id, or ask the user to delete one on the Lighting page.");
        }
        ct.ThrowIfCancellationRequested();
        var (entry, error, created) = _store.Put(id, name, recipe, frag, expectedRevision: expected ?? "");
        if (error == CustomEffectStore.RevisionConflict) return Conflict();
        if (error == CustomEffectStore.NameTakenMessage)
        {
            return McpToolExecutionResult.Error("Nothing was saved. That name is taken. Choose a different name. To edit an existing Wingman effect, read it by id first.");
        }
        if (entry is null)
        {
            return McpToolExecutionResult.Error(
                $"Nothing was saved: the custom effect list is full ({Sanitize(error ?? "rejected").TrimEnd('.')}). Ask the user to delete a custom effect on the Lighting page.");
        }
        // A new effect reusing the id of a deleted one must start with an empty, writable session so a draft can attach to it.
        if (created)
        {
            _jobs.BindDraft(WingmanSessionStore.EffectKey(id));
            _sessions?.Reset(WingmanSessionStore.EffectKey(id));
        }
        var key = ShaderLibrary.CustomPrefix + id;
        _lighting.ReloadCustomEffect(key);
        PanelTopics.BroadcastLighting(_hub);

        string? applyNote = null;
        var applied = false;
        var wasRunning = !created && _lighting.IsRunningEffect(key);
        if (McpArgs.BoolArg(args, "apply") || wasRunning)
        {
            (applied, applyNote) = await ApplyAsync(key, ct).ConfigureAwait(false);
            if (applied && wasRunning && !McpArgs.BoolArg(args, "apply"))
            {
                applyNote = "It was the running effect, so it was applied again.";
            }
        }
        return McpToolExecutionResult.Ok(Json(w =>
        {
            w.WriteBoolean("ok", true);
            w.WriteString("key", key);
            w.WriteString("name", entry.Name);
            w.WriteString("status", created ? "created" : "replaced");
            w.WriteString("id", entry.Id);
            w.WriteString("revision", entry.EditRevision);
            w.WriteBoolean("applied", applied);
            if (applyNote is not null)
            {
                w.WriteString("note", applyNote);
            }
        }));
    }

    private static McpToolExecutionResult Conflict() => McpToolExecutionResult.Error(
        "Conflict. Nothing was saved. Refetch the selected effect with create_lighting_effect(id) without source, then reapply the changes with its id and new expected_revision. Never retry by name.");

    private string GuideFor(CustomEffectEntry? entry, string? name)
    {
        var trimmed = (name ?? "").Trim();
        entry ??= trimmed.Length == 0 ? null : FindOwn(trimmed);
        if (entry is null)
        {
            return trimmed.Length == 0
                ? LightingEffectGuide.Text
                : $"There is no Wingman effect named \"{Sanitize(trimmed)}\", so this is the guide for a new one.\n\n" + LightingEffectGuide.Text;
        }
        var own = ModelSource(entry.Frag);
        var controls = CodeEffectRecipe.FromSource(own);
        var text = new StringBuilder(LightingEffectGuide.Text);
        text.Append("\n\nEDITING \"").Append(entry.Name).Append("\". id: ").Append(entry.Id)
            .Append(", revision: ").Append(entry.EditRevision).Append(". Send this id, expected_revision and the full changed source. ");
        text.Append("Sliders now: ");
        text.Append(controls.Error is not null ? "could not be read (" + controls.Error + ")" : controls.Params.Count == 0 ? "none" : string.Join(", ", controls.Params.Select(p => $"{p.Name} {p.Min:0.###} to {p.Max:0.###}, default {p.Def:0.###}")));
        if (controls.Colors.Count > 0)
        {
            text.Append(". Color pickers now: ").AppendJoin(", ", controls.Colors.Select(c => $"{c.Name} (shown as {c.Label})"));
        }
        text.Append(".\nCURRENT SOURCE:\n").Append(own);
        return text.ToString();
    }

    /// <summary>The effect Wingman made that is called this now, ignoring case. The id says nothing here: a rename on the Lighting page changes the name and keeps the id.</summary>
    private CustomEffectEntry? FindOwn(string name)
    {
        var key = CustomEffectStore.NameKey(name);
        return _store.List().FirstOrDefault(e => e.Id.StartsWith(IdPrefix, StringComparison.Ordinal) && CustomEffectStore.NameKey(e.Name) == key);
    }

    /// <summary>The id a new effect of this name takes: the name's own, unless a renamed effect still holds it.</summary>
    private string FreshId(string name)
    {
        var id = IdFor(name);
        for (var n = 1; _store.Get(id) is not null; n++)
        {
            id = IdFor(name + "\u0001" + n);
        }
        return id;
    }

    /// <summary>What the model wrote: the stored fragment less the header the tool added.</summary>
    internal static string ModelSource(string frag) =>
        frag.StartsWith(Header, StringComparison.Ordinal) ? frag[Header.Length..]
        : frag.StartsWith(ColorHeader, StringComparison.Ordinal) ? frag[ColorHeader.Length..]
        : frag;

    private async Task<(bool Applied, string? Note)> ApplyAsync(string key, CancellationToken ct)
    {
        // The same handler lighting.setEffect runs, with the caller fixed to Wingman.
        if (!_actions.TryGet("lighting.setEffect", out var handler))
        {
            return (false, "Saved, but applying is not available here.");
        }
        // The key is the id prefix plus lowercase letters and digits, so it needs no escaping.
        using var doc = JsonDocument.Parse($"\"{key}\"");
        var args = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["key"] = doc.RootElement.Clone() };
        var result = await handler(_services, Nexus.Service.Routes.AppRoutes.EnrichArgs(args, NexusActionTool.CallerId), ct).ConfigureAwait(false);
        if (result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
        {
            return (true, null);
        }
        var why = result is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        return (false, $"Saved, but it was not applied: {Sanitize(why ?? "refused")}");
    }

    /// <summary>The store id for a name: the prefix, a short ASCII slug for readability and a hash of the case-folded full name, so one name always maps to one id and two names never share one.</summary>
    internal static string IdFor(string name)
    {
        var folded = CustomEffectStore.NameKey(name);
        var slug = new string(folded.Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9').Take(SlugChars).ToArray());
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folded)))[..HashChars].ToLowerInvariant();
        return IdPrefix + slug + hash;
    }

    private static McpToolExecutionResult Refused(string message) =>
        McpToolExecutionResult.Error("Shader refused, nothing was saved: " + Sanitize(message).TrimEnd('.') + ". Fix the source and call create_lighting_effect again.");

    private static readonly Regex PathLike = new(
        @"(?:[A-Za-z]:[\\/]|\\\\|/(?:Users|home|var|tmp|private|opt|usr|etc|Library|mnt)/)[^\s'""]*", RegexOptions.CultureInvariant);
    private static readonly Regex GlLine = new(@"\b0[:(](\d+)\)?", RegexOptions.CultureInvariant);

    /// <summary>A compiler or validator message the model can act on: no host paths, line numbers counted from the model's own source, one capped paragraph.</summary>
    internal static string Sanitize(string message)
    {
        var text = GlLine.Replace(message, m =>
            !int.TryParse(m.Groups[1].Value, out var n) ? m.Value : n > HeaderLines ? $"line {n - HeaderLines}" : "the standard header (not your code)");
        text = PathLike.Replace(text, "<path>");
        text = Regex.Replace(text, @"[\p{C}\s]+", " ").Trim();
        return text.Length <= MaxErrorChars ? text : text[..MaxErrorChars] + "...";
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
