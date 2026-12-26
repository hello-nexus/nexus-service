using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Widgets;

namespace Nexus.Service.Widgets.Wingman;

/// <summary>What a model hands the create and update tools. Null members are "leave as is" on update.</summary>
public sealed class WingmanWidgetSpec
{
    public string? Name { get; set; }
    public List<string>? Sizes { get; set; }
    public string? DefaultSize { get; set; }
    public bool? Page { get; set; }
    public List<string>? SensorsRead { get; set; }
    public List<string>? NetFetch { get; set; }
    public List<string>? Dispatch { get; set; }
    public bool? AppData { get; set; }
    public List<AppManifestSettingEntry>? Settings { get; set; }
    public string? Code { get; set; }
}

public sealed class WingmanWidgetValidation
{
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public bool Ok => Errors.Count == 0;
}

/// <summary>
/// Server-side gate for a Wingman widget: manifest shape, size limits, the capability ceiling and cheap
/// static checks on the source that catch the mistakes which otherwise render as a silent blank tile.
/// Capabilities beyond the ceiling are rejected, never trimmed, so the model learns the limit.
/// </summary>
public static partial class WingmanWidgetValidator
{
    public static int MaxCodeBytes => WingmanWidgetLimits.Current.MaxCodeBytes;
    public static int MaxNameChars => WingmanWidgetLimits.Current.MaxNameChars;
    public static int MaxListEntries => WingmanWidgetLimits.Current.MaxListEntries;
    public static int MaxSettings => WingmanWidgetLimits.Current.MaxSettings;

    public static IReadOnlyList<string> AllowedSizes => WingmanWidgetLimits.Current.Sizes;

    public static IReadOnlyList<string> SensorFamilies => WingmanWidgetLimits.Current.SensorFamilies;

    /// <summary>The device actions a widget may ask for (each still needs per-widget approval).</summary>
    public static IReadOnlyList<string> AllowedDispatch => WingmanWidgetLimits.Current.DispatchAllowed;

    public static IReadOnlyList<string> AllowedSettingTypes => WingmanWidgetLimits.Current.SettingTypes;

    /// <summary>Elements the host renders and a Wingman widget may use. Anything else throws inside the worker.</summary>
    public static IReadOnlyList<string> UiComponents => WingmanWidgetLimits.Current.Components;

    [GeneratedRegex(@"^(?:\*\.)?[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"^[a-z][a-zA-Z0-9_]{0,31}$")]
    private static partial Regex SettingKeyPattern();

    [GeneratedRegex(@"^[a-z]+\.[a-z0-9_.*-]{1,60}$")]
    private static partial Regex SensorPattern();

    [GeneratedRegex(@"(?m)^\s*import\s*[\w{*""']|\bimport\s*\(|(?m)^\s*export\s")]
    private static partial Regex ModuleSyntax();

    [GeneratedRegex(@"\bmount\s*\(")]
    private static partial Regex MountCall();

    [GeneratedRegex(@"\bUI\.([A-Za-z_$][\w$]*)")]
    private static partial Regex UiMember();

    [GeneratedRegex(@"(?:const|let|var)\s*\{([^}]*)\}\s*=\s*(?:globalThis\.__nexusRuntime\.)?UI\b")]
    private static partial Regex UiDestructure();

    [GeneratedRegex(@"\busePreview\s*\(")]
    private static partial Regex UsesPreview();

    [GeneratedRegex(@"\buseSensors?\s*\(")]
    private static partial Regex UsesSensor();

    [GeneratedRegex(@"\b(?:useFetch|request)\s*\(")]
    private static partial Regex UsesFetch();

    [GeneratedRegex(@"\b(?:useDispatch|useHostAction|useTopic)\s*\(")]
    private static partial Regex UsesDispatch();

    [GeneratedRegex(@"([A-Za-z_$][\w$]*)\s*=\s*(?:SDK\s*\.\s*)?useDispatch\s*\(\s*\)")]
    private static partial Regex DispatchBinding();

    // r.result, r['result'], or result named in a destructuring pattern ({ ok, result } = ..., ({ result }) => ...).
    [GeneratedRegex(@"\.\s*result\b|\[\s*['""]result['""]\s*\]|\{(?:[^{}]|\{\})*\bresult\b(?:[^{}]|\{\})*\}\s*\)?\s*=")]
    private static partial Regex ReadsResult();

    [GeneratedRegex(@"\buseAppData\s*\(")]
    private static partial Regex UsesAppData();

    [GeneratedRegex(@"(?<![\w.])(?:fetch|XMLHttpRequest|WebSocket|importScripts|eval)\b|\bdocument\.|\bwindow\.|\blocalStorage\b")]
    private static partial Regex SandboxEscape();

    /// <summary>
    /// Whether the source draws sample data for the catalog preview. The host renders the Add a widget tile with
    /// usePreview() true, so a widget that never reads it has nothing to show there.
    /// </summary>
    public static bool DeclaresSamplePreview(string? code) => code is not null && UsesPreview().IsMatch(code);

    /// <summary>
    /// Validates a complete widget. On update, pass the merged spec. <paramref name="requireSamplePreview"/> is false for
    /// an update that leaves the code alone, so an older widget can still change its name, settings or capabilities.
    /// </summary>
    public static WingmanWidgetValidation Validate(WingmanWidgetSpec spec, bool requireSamplePreview = true, bool restoring = false)
    {
        var v = new WingmanWidgetValidation();
        ValidateName(spec, v);
        ValidateSizes(spec, v, restoring);
        ValidateCapabilities(spec, v);
        ValidateSettings(spec, v);
        ValidateCode(spec, v, requireSamplePreview);
        return v;
    }

    /// <summary>Checks the name alone, for a rename: stored code a newer rule would refuse must not block it.</summary>
    public static WingmanWidgetValidation ValidateNameOnly(WingmanWidgetSpec spec)
    {
        var v = new WingmanWidgetValidation();
        ValidateName(spec, v);
        return v;
    }

    private static void ValidateName(WingmanWidgetSpec spec, WingmanWidgetValidation v)
    {
        var name = spec.Name?.Trim() ?? "";
        if (name.Length == 0) v.Errors.Add("'name' is required.");
        else if (name.Length > MaxNameChars) v.Errors.Add($"'name' must be at most {MaxNameChars} characters.");
        else if (name.Any(char.IsControl)) v.Errors.Add("'name' must not contain control characters.");
    }

    private static void ValidateSizes(WingmanWidgetSpec spec, WingmanWidgetValidation v, bool restoring)
    {
        var sizes = spec.Sizes;
        if (sizes is null || sizes.Count == 0)
        {
            v.Errors.Add($"'sizes' is required: one or more of {string.Join(", ", AllowedSizes)}.");
            return;
        }
        foreach (var size in sizes.Where(s => !AllowedSizes.Contains(s)))
        {
            // Undo can reinstate a saved grid size that is no longer offered for new widgets.
            if (restoring && size is [>= '1' and <= '9', 'x', >= '1' and <= '9']) continue;
            v.Errors.Add($"Size '{size}' is not allowed for a Wingman widget. Use only {string.Join(", ", AllowedSizes)} in 'sizes' and 'default_size'. A widget made when more sizes were allowed must resend both fields without '{size}'.");
        }
        if (sizes.Distinct(StringComparer.Ordinal).Count() != sizes.Count) v.Errors.Add("'sizes' must not repeat a size.");
        if (spec.DefaultSize is { Length: > 0 } def && !sizes.Contains(def)) v.Errors.Add($"'default_size' '{def}' must be one of 'sizes'.");
    }

    private static void ValidateCapabilities(WingmanWidgetSpec spec, WingmanWidgetValidation v)
    {
        CheckList(spec.SensorsRead, "capabilities.sensors.read", v, s =>
            SensorPattern().IsMatch(s) && SensorFamilies.Contains(s[..s.IndexOf('.')]) ? null : $"Sensor pattern '{s}' is not allowed. Use '<family>.<path or *>' with family one of {string.Join(", ", SensorFamilies)}, e.g. 'cpu.*'.");
        CheckList(spec.NetFetch, "capabilities.net.fetch", v, h =>
        {
            if (h.Contains("://") || h.Contains('/') || h.Contains(':')) return $"Host '{h}' must be a bare hostname: no scheme, port or path.";
            if (IPAddress.TryParse(h, out _)) return $"Host '{h}' is an IP address; only public hostnames are allowed.";
            if (NexusCloudHosts.IsCloudHost(h.StartsWith("*.", StringComparison.Ordinal) ? h[2..] : h)) return $"Host '{h}' is a Nexus cloud host. Wingman widgets and side-loaded apps cannot reach Nexus cloud hosts; use a third-party API.";
            if (!HostPattern().IsMatch(h)) return $"Host '{h}' is not a valid hostname (lowercase, optional leading '*.' wildcard).";
            if (h is "localhost" || h.EndsWith(".localhost", StringComparison.Ordinal) || h.EndsWith(".local", StringComparison.Ordinal) || h.EndsWith(".internal", StringComparison.Ordinal))
            {
                return $"Host '{h}' is not a public internet host.";
            }
            return null;
        });
        CheckList(spec.Dispatch, "capabilities.dispatch", v, a =>
            AllowedDispatch.Contains(a) ? null : $"Action '{a}' is not allowed for a Wingman widget. Allowed: {string.Join(", ", AllowedDispatch)}.");
    }

    private static void CheckList(List<string>? items, string field, WingmanWidgetValidation v, Func<string, string?> check)
    {
        if (items is null) return;
        if (items.Count > MaxListEntries) v.Errors.Add($"'{field}' allows at most {MaxListEntries} entries.");
        foreach (var item in items)
        {
            if (check(item.Trim()) is { } problem) v.Errors.Add(problem);
        }
    }

    private static void ValidateSettings(WingmanWidgetSpec spec, WingmanWidgetValidation v)
    {
        if (spec.Settings is null) return;
        if (spec.Settings.Count > MaxSettings) v.Errors.Add($"'settings' allows at most {MaxSettings} entries.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var setting in spec.Settings)
        {
            if (!SettingKeyPattern().IsMatch(setting.Key)) v.Errors.Add($"Setting key '{setting.Key}' must match [a-z][a-zA-Z0-9_]* (at most 32 characters).");
            else if (!keys.Add(setting.Key)) v.Errors.Add($"Setting key '{setting.Key}' is repeated.");
            if (!AllowedSettingTypes.Contains(setting.Type)) v.Errors.Add($"Setting '{setting.Key}' has type '{setting.Type}'. Use one of {string.Join(", ", AllowedSettingTypes)}.");
            if (setting.Type == "select" && (setting.Options is not { Count: > 0 } || setting.Options.Count > WingmanWidgetLimits.Current.MaxSelectOptions)) v.Errors.Add($"Setting '{setting.Key}' is a select and needs 1 to {WingmanWidgetLimits.Current.MaxSelectOptions} 'options'.");
            if (setting.Label is { } label && label.Length > WingmanWidgetLimits.Current.MaxSettingLabelChars) v.Errors.Add($"Setting '{setting.Key}' label is longer than {WingmanWidgetLimits.Current.MaxSettingLabelChars} characters.");
        }
    }

    private static void ValidateCode(WingmanWidgetSpec spec, WingmanWidgetValidation v, bool requireSamplePreview)
    {
        var code = spec.Code;
        if (string.IsNullOrWhiteSpace(code))
        {
            v.Errors.Add("'code' (the widget.mjs source) is required.");
            return;
        }
        if (Encoding.UTF8.GetByteCount(code) > MaxCodeBytes)
        {
            v.Errors.Add($"'code' is larger than {MaxCodeBytes / 1024} KiB. Make the widget smaller.");
            return;
        }
        if (ModuleSyntax().IsMatch(code))
        {
            v.Errors.Add("The source must not use 'import' or 'export'. The worker has no import map: read everything from globalThis.__nexusRuntime (SDK, UI, React) and register with mount(App).");
        }
        if (!code.Contains("__nexusRuntime", StringComparison.Ordinal))
        {
            v.Errors.Add("The source never reads globalThis.__nexusRuntime. Start with: const { SDK, UI, React } = globalThis.__nexusRuntime;");
        }
        if (!MountCall().IsMatch(code))
        {
            v.Errors.Add("The source never calls mount(...). Without it the tile renders blank. End with mount(App) or mount({ cell: App, page: Page }).");
        }
        CheckUiNames(code, v);
        if (requireSamplePreview && !UsesPreview().IsMatch(code))
        {
            v.Errors.Add("The source never calls usePreview(). Add a widget draws each widget with usePreview() true: network, actions and storage are off there, but sensors can still be live. When it is true, draw the tile from fixed sample values (a reading, a list, a status) at every declared size and read no sensor.");
        }

        if (UsesSensor().IsMatch(code) && spec.SensorsRead is not { Count: > 0 })
            v.Errors.Add("The source calls useSensor or useSensors but 'capabilities.sensors.read' is empty. Declare e.g. [\"cpu.*\"].");
        if (UsesFetch().IsMatch(code) && spec.NetFetch is not { Count: > 0 })
            v.Errors.Add("The source calls useFetch or request but 'capabilities.net.fetch' is empty. Declare the hosts it needs.");
        if (UsesDispatch().IsMatch(code) && spec.Dispatch is not { Count: > 0 })
            v.Errors.Add("The source calls useDispatch, useHostAction or useTopic but 'capabilities.dispatch' is empty. Declare the actions it needs.");
        if (requireSamplePreview) CheckDispatchReads(spec, code, v);
        if (UsesAppData().IsMatch(code) && spec.AppData != true)
            v.Warnings.Add("The source calls useAppData but 'capabilities.appData' is not true, so the data is not saved.");
        if (SandboxEscape().IsMatch(code))
            v.Warnings.Add("The source mentions fetch, document, window, localStorage, XMLHttpRequest, WebSocket, importScripts or eval. None work in the sandbox: use useFetch for network and useLocalState or useAppData to store data.");
    }

    // A read action awaited through useDispatch answers { ok, result }; code that never reads result shows nothing.
    private static void CheckDispatchReads(WingmanWidgetSpec spec, string code, WingmanWidgetValidation v)
    {
        if (spec.Dispatch is not { Count: > 0 } || ReadsResult().IsMatch(code)) return;
        var awaited = DispatchBinding().Matches(code).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal)
            .Any(name => Regex.IsMatch(code, $@"\bawait\s+{Regex.Escape(name)}\s*\(|(?<![\w$.]){Regex.Escape(name)}\s*\([^;]*?\)\s*\.\s*then\s*\("));
        if (!awaited) return;
        var reads = spec.Dispatch
            .Where(a => WingmanWidgetLimits.Current.DispatchReads.Contains(a))
            .Where(a => !Regex.IsMatch(code, $@"\b(?:useHostAction|useTopic)\s*\(\s*['""`]{Regex.Escape(a)}['""`]"))
            .ToList();
        if (reads.Count == 0) return;
        v.Errors.Add($"The source awaits dispatch(...) for {string.Join(", ", reads)} but never reads 'result'. An awaited dispatch gives the envelope {{ ok, result }}, not the action's result: check res?.ok, then read res.result (for example res.result.sessions). Or read the action with useHostAction or useTopic, which give the result itself.");
    }

    private static void CheckUiNames(string code, WingmanWidgetValidation v)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Match m in UiMember().Matches(code)) names.Add(m.Groups[1].Value);
        foreach (Match m in UiDestructure().Matches(code))
        {
            foreach (var part in m.Groups[1].Value.Split(','))
            {
                var name = part.Split(':')[0].Trim();
                if (name.Length > 0) names.Add(name);
            }
        }
        foreach (var name in names.Where(n => !UiComponents.Contains(n)))
        {
            v.Errors.Add($"UI.{name} does not exist; using it crashes the widget. Components: {string.Join(", ", UiComponents)}.");
        }
    }
}
