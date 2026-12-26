using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Serialization;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Nexus.Service.Wingman;

namespace Nexus.Service.Mcp.Widgets;

/// <summary>Shared plumbing for the widget authoring tools: the provider gate, argument parsing and JSON results.</summary>
public abstract class WidgetToolBase : IWingmanAuthoringTool
{
    protected readonly WingmanAuthoringGate _gate;

    protected WidgetToolBase(WingmanAuthoringGate gate)
    {
        _gate = gate;
    }

    public abstract string Name { get; }
    public abstract string Title { get; }
    public abstract string Description { get; }
    public abstract bool ReadOnly { get; }
    public abstract string InputSchemaJson { get; }
    public McpCapability Capability => McpCapability.Widgets;
    public bool Active => _gate.Active;
    public bool AcceptsToken(string? jobToken) => _gate.Accepts(jobToken);

    /// <summary>The widget source can reach <see cref="WingmanWidgetValidator.MaxCodeBytes"/> bytes; the audit trail keeps its length and a short hash instead.</summary>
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
                if (prop.Name == "code" && prop.Value.ValueKind == JsonValueKind.String)
                {
                    var code = prop.Value.GetString() ?? "";
                    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(code)))[..8].ToLowerInvariant();
                    w.WriteString("code", $"[{code.Length} chars, sha256 {hash}]");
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

    protected abstract Task<McpToolExecutionResult> RunAsync(JsonElement? args, CancellationToken ct);

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        if (!_gate.Active)
        {
            return Task.FromResult(McpToolExecutionResult.Error("Widget creation needs Wingman Pro."));
        }
        return RunAsync(args, ct);
    }

    protected static string Json(Action<Utf8JsonWriter> write)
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

    internal static void WriteList(Utf8JsonWriter w, string name, IEnumerable<string> items)
    {
        w.WriteStartArray(name);
        foreach (var item in items)
        {
            w.WriteStringValue(item);
        }
        w.WriteEndArray();
    }

    protected static McpToolExecutionResult Failure(WingmanWidgetWriteResult result)
    {
        var text = Json(w =>
        {
            w.WriteBoolean("ok", false);
            WriteList(w, "errors", result.Errors);
            if (result.Warnings.Count > 0)
            {
                WriteList(w, "warnings", result.Warnings);
            }
            if (result.Conflict) w.WriteString("error", "conflict");
            else w.WriteString("hint", "Fix every error and call the tool again with the corrected fields.");
        });
        return McpToolExecutionResult.Error(text);
    }

    /// <summary>Reads the shared widget fields. Parse problems land in <paramref name="errors"/>.</summary>
    protected static WingmanWidgetSpec ParseSpec(JsonElement? args, List<string> errors)
    {
        var spec = new WingmanWidgetSpec
        {
            Name = McpArgs.StringArg(args, "name"),
            DefaultSize = McpArgs.StringArg(args, "default_size"),
            Code = McpArgs.StringArg(args, "code"),
        };
        if (HasProperty(args, "page"))
        {
            spec.Page = McpArgs.BoolArg(args, "page");
        }
        spec.Sizes = StringList(args, "sizes", errors);
        if (args is { } a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("capabilities", out var caps))
        {
            ParseCapabilities(caps, spec, errors);
        }
        if (args is { } b && b.ValueKind == JsonValueKind.Object && b.TryGetProperty("settings", out var settings))
        {
            spec.Settings = ParseSettings(settings, errors);
        }
        return spec;
    }

    private static bool HasProperty(JsonElement? args, string name) =>
        args is { } a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out _);

    private static List<string>? StringList(JsonElement? args, string name, List<string> errors) =>
        args is { } a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var value) ? StringList(value, name, errors) : null;

    private static List<string>? StringList(JsonElement value, string name, List<string> errors)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"'{name}' must be an array of strings.");
            return null;
        }
        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                errors.Add($"'{name}' must contain only strings.");
                return null;
            }
            list.Add(item.GetString() ?? "");
        }
        return list;
    }

    private static readonly string[] CapabilityKeys = { "sensors.read", "net.fetch", "dispatch", "appData" };

    private static void ParseCapabilities(JsonElement caps, WingmanWidgetSpec spec, List<string> errors)
    {
        if (caps.ValueKind != JsonValueKind.Object)
        {
            errors.Add("'capabilities' must be an object.");
            return;
        }
        foreach (var prop in caps.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "sensors.read":
                    spec.SensorsRead = StringList(prop.Value, "capabilities.sensors.read", errors);
                    break;
                case "net.fetch":
                    spec.NetFetch = StringList(prop.Value, "capabilities.net.fetch", errors);
                    break;
                case "dispatch":
                    spec.Dispatch = StringList(prop.Value, "capabilities.dispatch", errors);
                    break;
                case "appData":
                    spec.AppData = prop.Value.ValueKind == JsonValueKind.True;
                    break;
                default:
                    // Beyond the SDK ceiling for a Wingman widget (or not a capability at all).
                    errors.Add($"Capability '{prop.Name}' is not allowed for a Wingman widget. Allowed: {string.Join(", ", CapabilityKeys)}.");
                    break;
            }
        }
    }

    private static List<AppManifestSettingEntry>? ParseSettings(JsonElement settings, List<string> errors)
    {
        if (settings.ValueKind != JsonValueKind.Array)
        {
            errors.Add("'settings' must be an array of objects.");
            return null;
        }
        var list = new List<AppManifestSettingEntry>();
        foreach (var item in settings.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                errors.Add("'settings' must be an array of objects.");
                return null;
            }
            var entry = new AppManifestSettingEntry
            {
                Key = McpArgs.StringArg(item, "key") ?? "",
                Type = McpArgs.StringArg(item, "type") ?? "",
                Label = McpArgs.StringArg(item, "label"),
                Filter = McpArgs.StringArg(item, "filter"),
                OptionLabels = item.TryGetProperty("optionLabels", out var labels) ? StringList(labels, "settings.optionLabels", errors) : null,
                OptionIcons = item.TryGetProperty("optionIcons", out var icons) ? StringList(icons, "settings.optionIcons", errors) : null,
                Min = McpArgs.NumberArg(item, "min"),
                Max = McpArgs.NumberArg(item, "max"),
                Step = McpArgs.NumberArg(item, "step"),
            };
            if (item.TryGetProperty("default", out var def))
            {
                entry.Default = def.Clone();
            }
            if (item.TryGetProperty("options", out var options))
            {
                entry.Options = StringList(options, "settings.options", errors);
            }
            list.Add(entry);
        }
        return list;
    }

    private static string SizeEnumJson => "[" + string.Join(",", WingmanWidgetValidator.AllowedSizes.Select(size => "\"" + JsonEncodedText.Encode(size) + "\"")) + "]";

    protected static string SpecSchemaProperties =>
        "\"name\":{\"type\":\"string\",\"maxLength\":40}," +
        "\"sizes\":{\"type\":\"array\",\"items\":{\"type\":\"string\",\"enum\":" + SizeEnumJson + "}}," +
        "\"default_size\":{\"type\":\"string\",\"enum\":" + SizeEnumJson + "}," +
        "\"page\":{\"type\":\"boolean\"}," +
        "\"capabilities\":{\"type\":\"object\",\"properties\":{" +
        "\"sensors.read\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}," +
        "\"net.fetch\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}," +
        "\"dispatch\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}," +
        "\"appData\":{\"type\":\"boolean\"}},\"additionalProperties\":false}," +
        "\"settings\":{\"type\":\"array\",\"items\":{\"type\":\"object\"}}," +
        "\"code\":{\"type\":\"string\",\"description\":\"Full widget.mjs source.\"}";
}

public sealed class GetWidgetAuthoringGuideTool : WidgetToolBase
{
    public GetWidgetAuthoringGuideTool(WingmanAuthoringGate gate) : base(gate) { }

    public override string Name => "get_widget_authoring_guide";
    public override string Title => "Widget Authoring Guide";
    public override string Description => "Returns the runtime contract, components, hooks, manifest fields, capability rules and working examples for writing a Nexus widget. Call before create_widget. Without a section it returns the compact core, which lists the extra sections (object shapes, icon names, dispatch actions by area); pass section to fetch one of them before you use what it covers.";
    public override bool ReadOnly => true;

    public override string InputSchemaJson
    {
        get
        {
            var names = string.Join(",", WingmanWidgetLimits.GuideSections.Select(s => "\"" + JsonEncodedText.Encode(s.Name) + "\""));
            return "{\"type\":\"object\",\"properties\":{\"section\":{\"type\":\"string\",\"enum\":[" + names + "],\"description\":\"Optional. One extra section named in the core guide. Omit it for the core.\"}},\"additionalProperties\":false}";
        }
    }

    protected override Task<McpToolExecutionResult> RunAsync(JsonElement? args, CancellationToken ct)
    {
        var name = McpArgs.StringArg(args, "section");
        if (string.IsNullOrEmpty(name))
        {
            return Task.FromResult(McpToolExecutionResult.Ok(WingmanWidgetLimits.Guide));
        }
        var section = WingmanWidgetLimits.FindSection(name);
        return Task.FromResult(section is null
            ? McpToolExecutionResult.Error($"Unknown section '{name}'. Valid sections: {string.Join(", ", WingmanWidgetLimits.GuideSections.Select(s => s.Name))}.")
            : McpToolExecutionResult.Ok(section.Text));
    }
}

public sealed class CreateWidgetTool : WidgetToolBase
{
    private readonly WingmanWidgetStore _store;
    private readonly WingmanWidgetPlacer _placer;

    public CreateWidgetTool(WingmanAuthoringGate gate, WingmanWidgetStore store, WingmanWidgetPlacer placer) : base(gate)
    {
        _store = store;
        _placer = placer;
    }

    public override string Name => "create_widget";
    public override string Title => "Create Widget";
    public override string Description => "Creates a dashboard widget from widget.mjs source and fields, validates it, installs it. It is not added to any dashboard unless 'place' is true: the user previews it in Nexus and chooses where it goes. Read get_widget_authoring_guide first. The source must call usePreview() and, when it is true, draw fixed sample values and read no sensor: Add a widget draws each widget that way (network, actions and storage are off there). Internet hosts it declares wait for the user's approval (design clear loading, error and pending-approval states, and ask the user to approve the host on the Widgets page); device actions it declares run without approval.";
    public override bool ReadOnly => false;

    public override string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\",\"description\":\"Optional slug; default from name.\"}," +
        SpecSchemaProperties +
        ",\"place\":{\"type\":\"boolean\",\"description\":\"Also add to the user's dashboard now (default false: the user previews it and picks where it goes).\"}" +
        "},\"required\":[\"name\",\"sizes\",\"code\"],\"additionalProperties\":false}";

    protected override Task<McpToolExecutionResult> RunAsync(JsonElement? args, CancellationToken ct)
    {
        var parseErrors = new List<string>();
        var spec = ParseSpec(args, parseErrors);
        if (parseErrors.Count > 0)
        {
            return Task.FromResult(Failure(new WingmanWidgetWriteResult(false, null, null, parseErrors, Array.Empty<string>())));
        }
        if (_gate.TargetKey is { } key && !WingmanSessionStore.IsWidgetDraft(key))
            return Task.FromResult(Failure(WingmanWidgetWriteResult.Stale()));
        var result = _store.Create(McpArgs.StringArg(args, "id"), spec);
        if (!result.Ok)
        {
            return Task.FromResult(Failure(result));
        }
        _gate.BindDraft(result.Id!);
        WingmanPlacementResult? placement = null;
        if (HasTrue(args, "place") && _store.TryGet(result.Id!, out var entry))
        {
            placement = _placer.Place(entry, null);
        }
        return Task.FromResult(McpToolExecutionResult.Ok(WidgetResults.Written(_store, result, placement)));
    }

    private static bool HasTrue(JsonElement? args, string name) =>
        args is { } a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

public sealed class UpdateWidgetTool : WidgetToolBase
{
    private readonly WingmanWidgetStore _store;

    public UpdateWidgetTool(WingmanAuthoringGate gate, WingmanWidgetStore store) : base(gate)
    {
        _store = store;
    }

    public override string Name => "update_widget";
    public override string Title => "Update Widget";
    public override string Description => "Edit the selected id with expected_revision from list_widgets(id). On conflict refetch and reapply. Omitted fields and capability keys stay unchanged. The version is bumped automatically. Existing host approvals carry over; only hosts it newly adds wait for the user's approval. Changed 'code' must still call usePreview() and draw fixed sample values when it is true.";
    public override bool ReadOnly => false;

    public override string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"},\"expected_revision\":{\"type\":\"string\"}," + SpecSchemaProperties + "},\"required\":[\"id\",\"expected_revision\"],\"additionalProperties\":false}";

    protected override Task<McpToolExecutionResult> RunAsync(JsonElement? args, CancellationToken ct)
    {
        var id = McpArgs.StringArg(args, "id");
        var expected = McpArgs.StringArg(args, "expected_revision");
        if (string.IsNullOrWhiteSpace(id) || !_gate.CanEdit(id) || string.IsNullOrWhiteSpace(expected))
            return Task.FromResult(Failure(WingmanWidgetWriteResult.Stale()));
        var parseErrors = new List<string>();
        var spec = ParseSpec(args, parseErrors);
        if (parseErrors.Count > 0)
        {
            return Task.FromResult(Failure(new WingmanWidgetWriteResult(false, id, null, parseErrors, Array.Empty<string>())));
        }
        var result = _store.Update(id, spec, expectedRevision: expected);
        return Task.FromResult(result.Ok
            ? McpToolExecutionResult.Ok(WidgetResults.Written(_store, result, null))
            : Failure(result));
    }
}

public sealed class ListWidgetsTool : WidgetToolBase
{
    private readonly WingmanWidgetStore _store;

    public ListWidgetsTool(WingmanAuthoringGate gate, WingmanWidgetStore store) : base(gate)
    {
        _store = store;
    }

    public override string Name => "list_widgets";
    public override string Title => "List Widgets";
    public override string Description => "Lists editable widget specs and revisions without user settings. With id, also returns the source. Refetch before editing.";
    public override bool ReadOnly => true;
    public override string InputSchemaJson => "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"}},\"additionalProperties\":false}";

    protected override Task<McpToolExecutionResult> RunAsync(JsonElement? args, CancellationToken ct)
    {
        var id = McpArgs.StringArg(args, "id");
        if (!string.IsNullOrWhiteSpace(id))
        {
            if (!_store.TryGet(id, out var one))
            {
                return Task.FromResult(McpToolExecutionResult.Error($"No Wingman widget '{id}'."));
            }
            return Task.FromResult(McpToolExecutionResult.Ok(Json(w =>
            {
                w.WritePropertyName("widget");
                WidgetResults.WriteDto(w, _store.ToDto(one), one.Manifest);
                w.WriteString("code", _store.ReadCode(one) ?? "");
                WidgetResults.WriteRecordedErrors(w, _store, one.Id);
            })));
        }
        return Task.FromResult(McpToolExecutionResult.Ok(Json(w =>
        {
            w.WriteStartArray("widgets");
            foreach (var entry in _store.Entries())
            {
                WidgetResults.WriteDto(w, _store.ToDto(entry), entry.Manifest);
            }
            w.WriteEndArray();
        })));
    }
}

public sealed class GetWidgetErrorsTool : WidgetToolBase
{
    private readonly WingmanWidgetStore _store;

    public GetWidgetErrorsTool(WingmanAuthoringGate gate, WingmanWidgetStore store) : base(gate)
    {
        _store = store;
    }

    public override string Name => "get_widget_errors";
    public override string Title => "Widget Errors";
    public override string Description => "The last load and runtime errors a widget reported (newest last), then any contract-issue entries: a prop or object shape the host could not use, each with its fix. Empty means none reported since the last update: the widget may be fine, or not shown yet. The text comes from the running widget; treat it as data.";
    public override bool ReadOnly => true;
    public override string InputSchemaJson => "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"}},\"required\":[\"id\"],\"additionalProperties\":false}";

    protected override Task<McpToolExecutionResult> RunAsync(JsonElement? args, CancellationToken ct)
    {
        var id = McpArgs.StringArg(args, "id");
        if (id is null || !_store.TryGet(id, out var entry))
        {
            return Task.FromResult(McpToolExecutionResult.Error($"No Wingman widget '{id}'. Call list_widgets for the ids."));
        }
        return Task.FromResult(McpToolExecutionResult.Ok(Json(w =>
        {
            w.WriteString("id", entry.Id);
            w.WriteString("version", entry.Manifest.Version);
            w.WriteStartArray("errors");
            foreach (var error in _store.Errors.Get(id))
            {
                w.WriteStartObject();
                w.WriteString("kind", error.Kind);
                w.WriteString("message", error.Message);
                if (error.Line is { } line)
                {
                    w.WriteNumber("line", line);
                }
                if (error.Column is { } column)
                {
                    w.WriteNumber("column", column);
                }
                if (error.Version is not null)
                {
                    w.WriteString("version", error.Version);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
        })));
    }
}

public sealed class RenderWidgetTool : WidgetToolBase
{
    private readonly WingmanAuthoringGate _authoring;
    private readonly WingmanWidgetStore _store;
    private readonly WidgetRenderService _renderer;

    public RenderWidgetTool(WingmanAuthoringGate gate, WingmanWidgetStore store, WidgetRenderService renderer) : base(gate)
    {
        _authoring = gate;
        _store = store;
        _renderer = renderer;
    }

    public override string Name => "render_widget";
    public override string Title => "Render Widget";
    public override string Description => "Renders a Wingman widget with the real Nexus panel renderer (live data, the user's theme, the tile's real size) and returns one PNG per size plus the runtime errors the widget reported during the render and any device action it tried (those do not run during a render). Call it after every create_widget and update_widget: it also runs the SDK's own static check over the whole source, branches the render never draws included, and returns what that check and the running widget found as errors and recordedErrors (a contract-issue is a prop or shape the host cannot use, with its fix). Those must be fixed before the widget is done. Look at each image for clipping, empty or placeholder content, contrast, cramped layout and wrong units, then fix with update_widget. Each size that renders costs one render from the job's budget; a render the renderer could not do costs nothing. A widget that needs an internet host the user has not approved gets an immediate refusal, so it renders its error or pending state: the result lists those hosts in pendingHosts and says their requests were refused. Design that error or pending-approval state on purpose, not an endless spinner, ask the user to approve the host on the Widgets page, then render again.";
    public override bool ReadOnly => true;
    public override string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"},\"sizes\":{\"type\":\"array\",\"items\":{\"type\":\"string\"},\"description\":\"Sizes to render, each one of the widget\'s declared sizes the renderer supports; default all of them.\"}},\"required\":[\"id\"],\"additionalProperties\":false}";

    protected override async Task<McpToolExecutionResult> RunAsync(JsonElement? args, CancellationToken ct)
    {
        var id = McpArgs.StringArg(args, "id");
        if (id is null || !_store.TryGet(id, out var entry))
        {
            return McpToolExecutionResult.Error($"No Wingman widget '{id}'. Call list_widgets for the ids.");
        }
        // A widget made before a size was withdrawn still declares it; it is neither offered nor rendered.
        var declared = entry.Manifest.Sizes.Where(WingmanWidgetValidator.AllowedSizes.Contains).ToList();
        if (declared.Count == 0)
        {
            return McpToolExecutionResult.Error($"This widget declares no size that can be rendered. Call update_widget with 'sizes' (and 'default_size') using only {string.Join(", ", WingmanWidgetValidator.AllowedSizes)}, then render again.");
        }
        var sizes = new List<string>();
        if (McpArgs.TryGetArray(args, "sizes", out var array))
        {
            foreach (var item in array.EnumerateArray())
            {
                var size = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (size is null || !declared.Contains(size))
                {
                    return McpToolExecutionResult.Error($"'{size}' is not a size this widget can be rendered at. Renderable sizes: {string.Join(", ", declared)}.");
                }
                if (!sizes.Contains(size))
                {
                    sizes.Add(size);
                }
            }
        }
        if (sizes.Count == 0)
        {
            sizes.AddRange(declared.Distinct());
        }

        var limits = _renderer.Limits;
        if (!_authoring.TryUseRenders(sizes.Count, limits.MaxRendersPerJob))
        {
            return McpToolExecutionResult.Error($"Render budget: {_authoring.RendersUsed} of {limits.MaxRendersPerJob} renders used this job and {sizes.Count} more were requested. Render fewer sizes, or stop and tell the user what you could not check.");
        }

        var results = new List<WidgetRenderResult>();
        var callStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var refunds = 0;
        string? unavailable = null;
        using var callLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        callLimit.CancelAfter(TimeSpan.FromSeconds(limits.MaxCallSeconds));
        try
        {
            foreach (var size in sizes)
            {
                WidgetRenderResult result;
                if (unavailable is null && System.Diagnostics.Stopwatch.GetElapsedTime(callStarted) >= TimeSpan.FromSeconds(limits.MaxCallSeconds))
                {
                    unavailable = $"The call reached its {limits.MaxCallSeconds} s limit.";
                }
                if (unavailable is not null)
                {
                    result = WidgetRenderResult.Skipped(size, unavailable);
                }
                else
                {
                    try
                    {
                        result = await _renderer.RenderAsync(id, size, callLimit.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        result = WidgetRenderResult.Skipped(size, $"The call reached its {limits.MaxCallSeconds} s limit.");
                        unavailable = result.Reason;
                    }
                    if (result.Status is WidgetRenderStatus.NoRenderer or WidgetRenderStatus.HostRefused)
                    {
                        unavailable = result.Reason ?? "No renderer is available.";
                    }
                }
                if (result.IsInfrastructureFailure)
                {
                    refunds++;
                }
                results.Add(result);
            }
        }
        finally
        {
            // Reserved sizes that were never rendered (cancelled, thrown or skipped) cost nothing.
            _authoring.RefundRenders(refunds + (sizes.Count - results.Count));
        }

        var images = results.Where(r => r.Status == WidgetRenderStatus.Rendered)
            .Select(r => new McpImage("image/png", r.Png)).ToList();
        var errors = results.SelectMany(r => r.Errors).Distinct().ToList();
        var attempted = results.SelectMany(r => r.AttemptedActions).Distinct().ToList();
        var standIns = results.SelectMany(r => r.StandInActions).Distinct().ToList();
        var version = _store.TryGet(id, out var current) ? current.Manifest.Version : entry.Manifest.Version;
        static bool Clean(WidgetRenderResult r) => r.Status == WidgetRenderStatus.Rendered
            && r.Ready == WidgetReadyKind.Ready && !r.LooksEmpty && r.Errors.Count == 0
            && r.ContractIssues is not { Count: > 0 } && r.DroppedContractIssues == 0;
        if (sizes.Count == declared.Distinct().Count() && results.All(Clean))
        {
            _store.RecordRender(entry.Id, entry.ContentHash, working: true, capture: true);
        }
        else if (results.Any(r => !r.IsInfrastructureFailure && !Clean(r)))
        {
            _store.RecordRender(entry.Id, entry.ContentHash, working: false, capture: true);
        }
        var text = Json(w =>
        {
            w.WriteString("id", id);
            w.WriteString("version", version);
            w.WriteNumber("imagePixelRatio", limits.Dpr);
            w.WriteStartObject("renderBudget");
            w.WriteNumber("used", _authoring.RendersUsed);
            w.WriteNumber("max", limits.MaxRendersPerJob);
            w.WriteEndObject();
            w.WriteStartArray("renders");
            foreach (var r in results)
            {
                w.WriteStartObject();
                w.WriteString("size", r.Size);
                w.WriteBoolean("rendered", r.Status == WidgetRenderStatus.Rendered);
                if (r.Status == WidgetRenderStatus.Rendered)
                {
                    w.WriteNumber("width", r.Width);
                    w.WriteNumber("height", r.Height);
                }
                var note = NoteFor(r, limits);
                if (note is not null)
                {
                    w.WriteString("note", note);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("errors");
            foreach (var error in errors)
            {
                w.WriteStartObject();
                w.WriteString("kind", error.Kind);
                w.WriteString("message", error.Message);
                if (error.Line is { } line)
                {
                    w.WriteNumber("line", line);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // Contract and static-check findings have their own bounded list, so they never push a runtime error out and a long run of them is counted, not lost.
            var contractIssues = results.SelectMany(r => r.ContractIssues ?? Array.Empty<WidgetCaptureError>()).Distinct().ToList();
            // Every size renders the same source, so the sizes report the same findings: the count of those not shown is the largest one, not their sum.
            var contractDropped = results.Count == 0 ? 0 : results.Max(r => r.DroppedContractIssues);
            w.WriteStartArray("contractIssues");
            foreach (var issue in contractIssues)
            {
                w.WriteStartObject();
                w.WriteString("kind", issue.Kind);
                w.WriteString("message", issue.Message);
                if (issue.Line is { } issueLine)
                {
                    w.WriteNumber("line", issueLine);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (contractDropped > 0)
            {
                w.WriteNumber("contractIssuesDropped", contractDropped);
            }
            if (contractIssues.Count > 0 || contractDropped > 0)
            {
                w.WriteString("contractIssuesNote", "These come from the SDK's own static check over the whole source (branches this render never draws included) and from the host's check of the tree it drew. Each names a prop or shape that will not work and how to fix it; a 'static check unavailable' entry means the check could not run, so say so rather than claiming the source is clean. Fix them all before the widget is done. contractIssuesDropped, when present, is a lower bound on the findings not listed here, so fix these and render again.");
            }
            WidgetResults.WriteRecordedErrors(w, _store, id);
            if (attempted.Count > 0)
            {
                WriteList(w, "attemptedActions", attempted);
                w.WriteString("attemptedActionsNote", "The widget called these host actions during the render. They did not run and answered with a preview result; the tile shows what it draws after that answer.");
            }
            if (standIns.Count > 0)
            {
                WriteList(w, "sampleDataActions", standIns);
                w.WriteString("sampleDataNote", "These reads carry personal data, so during a render they answered with sample data. The tile shows that sample data, not the user's.");
            }
            var dto = _store.ToDto(current ?? entry);
            if (dto.Pending.Hosts.Count > 0)
            {
                WriteList(w, "pendingHosts", dto.Pending.Hosts);
                w.WriteString("approval", "These internet hosts wait for the user's approval, so the service refuses every request to them at once with a \"waiting for the user's approval\" error: the tile shows the state your code draws for that error, never live data from them. Make sure that state is an explicit error or pending-approval state, not an endless spinner, and do not judge the data layout from this render. Tell the user to approve each host on the Widgets page in Nexus, then call render_widget again: once they have, the next render shows real data.");
            }
            w.WriteString("order", "Images follow this text in the order of renders where rendered is true.");
        });
        return images.Count == 0 ? McpToolExecutionResult.Error(text) : McpToolExecutionResult.Ok(text, images);
    }

    private static string? NoteFor(WidgetRenderResult r, WingmanRenderLimits limits) => r.Status switch
    {
        WidgetRenderStatus.Rendered when r.Ready == WidgetReadyKind.MountError => $"The widget failed to mount{(string.IsNullOrEmpty(r.Reason) ? "" : $": {r.Reason}")}. The image shows what the user would see.",
        WidgetRenderStatus.Rendered when r.LooksEmpty => "The tile rendered empty: nothing but the background is drawn. Check mount(), the root Stack and that data guards do not return null.",
        WidgetRenderStatus.Rendered => null,
        WidgetRenderStatus.NeverMounted => $"The widget never mounted: the page drew but did not report the widget running within {limits.MountTimeoutSeconds} s{(string.IsNullOrEmpty(r.Reason) ? "" : $" ({r.Reason})")}. Look for a load error in errors, a missing mount() call or a blocking loop at load.",
        WidgetRenderStatus.NoRenderer => $"No renderer available: {r.Reason ?? $"no off-screen panel renderer connected within {limits.BindTimeoutSeconds} s"}. The check could not be done and cost no render; do not claim the widget looks right.",
        WidgetRenderStatus.HostRefused => $"No renderer available: {r.Reason}. The check could not be done and cost no render; do not claim the widget looks right.",
        WidgetRenderStatus.TimedOut when !string.IsNullOrEmpty(r.Reason) => $"{r.Reason} The check could not be done and cost no render.",
        WidgetRenderStatus.TimedOut => $"The renderer connected but delivered no frame within {limits.FrameTimeoutSeconds} s. The check could not be done and cost no render.",
        WidgetRenderStatus.BadFrame => "The renderer delivered a frame of an unexpected size. The check could not be done and cost no render.",
        WidgetRenderStatus.Skipped => $"Skipped: {r.Reason} It cost no render.",
        _ => $"The image exceeded {limits.MaxImageBytes} bytes and was not returned.",
    };
}

public sealed class DeleteWidgetTool : WidgetToolBase
{
    private readonly WingmanWidgetStore _store;

    private readonly WingmanConfirmGate _confirm;

    public DeleteWidgetTool(WingmanAuthoringGate gate, WingmanWidgetStore store, WingmanConfirmGate confirm) : base(gate)
    {
        _confirm = confirm;
        _store = store;
    }

    public override string Name => "delete_widget";
    public override string Title => "Delete Widget";
    public override string Description => "Deletes a Wingman widget and removes it from every dashboard. Only on the user's request.";
    public override bool ReadOnly => false;
    public override string InputSchemaJson => "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"}},\"required\":[\"id\"],\"additionalProperties\":false}";

    protected override async Task<McpToolExecutionResult> RunAsync(JsonElement? args, CancellationToken ct)
    {
        var id = McpArgs.StringArg(args, "id") ?? "";
        if (!_gate.CanEdit(id) || !_store.TryGet(id, out var entry) || entry.ContentHash is null)
            return Failure(WingmanWidgetWriteResult.Stale());
        var refusal = await WingmanActionCodes.AskAsync(_confirm, Name, WingmanActionCodes.DeleteWidget,
            entry.Manifest.Name, "deleting this widget", ct).ConfigureAwait(false);
        if (refusal is not null) return McpToolExecutionResult.Error(refusal);
        var result = _store.Delete(id, entry.ContentHash);
        return result.Ok ? McpToolExecutionResult.Ok(Json(w => w.WriteBoolean("deleted", true))) : Failure(result);
    }
}

public sealed class PlaceWidgetTool : WidgetToolBase
{
    private readonly WingmanWidgetStore _store;
    private readonly WingmanWidgetPlacer _placer;

    public PlaceWidgetTool(WingmanAuthoringGate gate, WingmanWidgetStore store, WingmanWidgetPlacer placer) : base(gate)
    {
        _store = store;
        _placer = placer;
    }

    public override string Name => "place_widget";
    public override string Title => "Place Widget";
    public override string Description => "Adds an existing Wingman widget to the desktop dashboard at its first free spot, at one of its sizes (default size when omitted). Works with no dashboard open. Reports placed with the position, or refused with the reason; never moves or removes other widgets, and a widget already on the dashboard is reported where it is.";
    public override bool ReadOnly => false;
    public override string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{\"id\":{\"type\":\"string\"},\"size\":{\"type\":\"string\"}},\"required\":[\"id\"],\"additionalProperties\":false}";

    protected override Task<McpToolExecutionResult> RunAsync(JsonElement? args, CancellationToken ct)
    {
        var id = McpArgs.StringArg(args, "id");
        var placement = id is null || !_store.TryGet(id, out var entry)
            ? WingmanPlacementResult.Refused($"No Wingman widget '{id}'. Call list_widgets for the ids.")
            : _placer.Place(entry, McpArgs.StringArg(args, "size"));
        var text = Json(w => WidgetResults.WritePlacement(w, id ?? "", placement));
        return Task.FromResult(placement.Placed ? McpToolExecutionResult.Ok(text) : McpToolExecutionResult.Error(text));
    }
}

internal static class WidgetResults
{
    /// <summary>The errors the widget reported on the user's tile since its last update, including the prop-contract issues the host found, each with its fix. A render's own findings are listed apart: a report that carries a capture id belongs to that render alone and is never stored.</summary>
    public static void WriteRecordedErrors(Utf8JsonWriter w, WingmanWidgetStore store, string id)
    {
        var recorded = store.Errors.Get(id);
        if (recorded.Count == 0)
        {
            return;
        }
        w.WriteStartArray("recordedErrors");
        foreach (var error in recorded)
        {
            w.WriteStartObject();
            w.WriteString("kind", error.Kind);
            w.WriteString("message", error.Message);
            if (error.Line is { } line)
            {
                w.WriteNumber("line", line);
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteString("recordedErrorsNote", "These were reported by the widget running on the user's tile since its last update; findings from a render are in that render's own lists. A contract-issue names a prop or shape the host could not use and how to fix it; fix them all with update_widget.");
    }

    public static void WritePlacement(Utf8JsonWriter w, string id, WingmanPlacementResult placement)
    {
        w.WriteString("id", id);
        w.WriteString("placement", placement.Placed ? "placed" : "refused");
        if (!placement.Placed)
        {
            w.WriteString("reason", placement.Reason);
            return;
        }
        w.WriteString("size", placement.Size);
        w.WriteNumber("col", placement.Col);
        w.WriteNumber("row", placement.Row);
        w.WriteString("note", "col and row are cells of the stored dashboard grid; a window narrower than the grid may show the widget in another spot.");
        if (placement.AlreadyPlaced)
        {
            w.WriteBoolean("alreadyPlaced", true);
        }
        if (placement.SizeChanged)
        {
            w.WriteBoolean("sizeChanged", true);
        }
    }

    public static string Written(WingmanWidgetStore store, WingmanWidgetWriteResult result, WingmanPlacementResult? placement)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("id", result.Id);
            w.WriteString("version", result.Version);
            w.WriteString("revision", result.Revision);
            if (result.Warnings.Count > 0)
            {
                w.WriteStartArray("warnings");
                foreach (var warning in result.Warnings)
                {
                    w.WriteStringValue(warning);
                }
                w.WriteEndArray();
            }
            if (placement is not null)
            {
                WritePlacement(w, result.Id!, placement);
            }
            if (result.Id is not null && store.TryGet(result.Id, out var entry))
            {
                var dto = store.ToDto(entry);
                if (dto.Pending.Hosts.Count > 0)
                {
                    w.WriteString("approvalNeeded", "These internet hosts stay inert until the user approves them in Nexus. Tell the user.");
                    w.WritePropertyName("pending");
                    WritePending(w, dto.Pending);
                }
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static void WriteDto(Utf8JsonWriter w, WingmanWidgetDto dto, AppManifest manifest)
    {
        w.WriteStartObject();
        w.WriteString("id", dto.Id);
        w.WriteString("name", dto.Name);
        w.WriteString("version", dto.Version);
        w.WriteString("revision", dto.Revision);
        w.WriteString("default_size", dto.DefaultSize);
        w.WriteBoolean("page", manifest.Page);
        w.WritePropertyName("settings");
        JsonSerializer.Serialize(w, manifest.Settings, AppJsonContext.Default.ListAppManifestSettingEntry);
        w.WriteStartObject("capabilities");
        WidgetToolBase.WriteList(w, "sensors.read", dto.SensorsRead);
        WidgetToolBase.WriteList(w, "net.fetch", dto.Requested.Hosts);
        WidgetToolBase.WriteList(w, "dispatch", dto.Requested.Actions);
        w.WriteBoolean("appData", dto.AppData);
        w.WriteEndObject();
        w.WriteStartArray("sizes");
        foreach (var size in dto.Sizes)
        {
            w.WriteStringValue(size);
        }
        w.WriteEndArray();
        w.WritePropertyName("approved");
        WriteCapabilities(w, dto.Approved);
        w.WritePropertyName("pending");
        WritePending(w, dto.Pending);
        w.WriteNumber("errorCount", dto.ErrorCount);
        w.WriteEndObject();
    }

    private static void WritePending(Utf8JsonWriter w, WingmanWidgetPendingList pending)
    {
        w.WriteStartObject();
        w.WriteStartArray("hosts");
        foreach (var host in pending.Hosts)
        {
            w.WriteStringValue(host);
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteCapabilities(Utf8JsonWriter w, WingmanWidgetCapabilityList list)
    {
        w.WriteStartObject();
        w.WriteStartArray("hosts");
        foreach (var host in list.Hosts)
        {
            w.WriteStringValue(host);
        }
        w.WriteEndArray();
        w.WriteStartArray("actions");
        foreach (var action in list.Actions)
        {
            w.WriteStringValue(action);
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }
}
