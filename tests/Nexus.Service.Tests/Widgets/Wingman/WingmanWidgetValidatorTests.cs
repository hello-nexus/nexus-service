using System.Text.Json;
using System.Text.RegularExpressions;
using Nexus.Service.Mcp.Widgets;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Widgets.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

public partial class WingmanWidgetValidatorTests
{
    internal const string GoodCode =
        "const { SDK, UI, React } = globalThis.__nexusRuntime;\n" +
        "const { mount, useSensor, usePreview } = SDK;\n" +
        "const { Stack, Text } = UI;\n" +
        "const h = React.createElement;\n" +
        "function App() { const sample = usePreview(); const r = useSensor('cpu.load'); if (sample) return h(Stack, { grow: true }, h(Text, { value: '42' })); return h(Stack, { grow: true }, h(Text, { value: String(r && r.value) })); }\n" +
        "mount(App);\n";

    internal static WingmanWidgetSpec Good() => new()
    {
        Name = "CPU",
        Sizes = new List<string> { "2x2" },
        SensorsRead = new List<string> { "cpu.*" },
        Code = GoodCode,
    };

    // The shape of the widget Wingman wrote for the alpha.23 tries: its counts read the envelope and always showed 0.
    private const string AwaitedReadCode = """
        const { SDK, UI, React } = globalThis.__nexusRuntime;
        const h = React.createElement;
        const { useState } = React;
        const { Stack, Text, Button } = UI;
        function show(v) { try { return JSON.stringify(v); } catch (e) { return String(v); } }
        function App() {
          const preview = SDK.usePreview();
          const dispatch = SDK.useDispatch();
          const topic = SDK.useTopic('fps.current');
          const [res, setRes] = useState({});
          const run = (key, action, args, post) => async () => {
            let out = await dispatch(action, args);
            if (post) out = post(out);
            setRes((r) => Object.assign({}, r, { [key]: show(out) }));
          };
          const items = [
            ['sessions', 'Recent FPS sessions', 'fps.sessions', null, (o) => ({ count: o && o.sessions ? o.sessions.length : 0 })],
            ['obs', 'OBS status', 'obs.status', undefined],
            ['ha', 'Home Assistant entities', 'homeAssistant.entities', undefined, (o) => ({ count: o && o.entities ? o.entities.length : 0 })],
          ];
          const fps = preview ? '60.0' : topic.data && topic.data.active ? String(topic.data.fps) : '--';
          return h(Stack, { grow: true }, h(Text, { value: fps }),
            ...items.map((it) => h(Button, { label: it[1], onPress: preview ? undefined : run(it[0], it[2], it[3], it[4]) })),
            ...items.map((it) => h(Text, { value: preview ? '{"sample":true}' : res[it[0]] || '' })));
        }
        SDK.mount(App);
        """;

    private static WingmanWidgetSpec AwaitedRead(string code) => new()
    {
        Name = "A23 test",
        Sizes = new List<string> { "4x4" },
        Dispatch = new List<string> { "fps.current", "fps.sessions", "obs.status", "homeAssistant.entities" },
        Code = code,
    };

    [Fact]
    public void Rejects_awaited_reads_that_never_open_the_envelope_and_names_them()
    {
        var v = WingmanWidgetValidator.Validate(AwaitedRead(AwaitedReadCode));

        var error = Assert.Single(v.Errors, e => e.Contains("never reads 'result'"));
        Assert.Contains("fps.sessions, obs.status, homeAssistant.entities", error);
        Assert.DoesNotContain("fps.current", error);
        Assert.Contains("res.result", error);
    }

    [Fact]
    public void Accepts_the_same_widget_once_it_reads_result()
    {
        var code = AwaitedReadCode
            .Replace("o && o.sessions ? o.sessions.length", "o && o.ok && o.result.sessions ? o.result.sessions.length")
            .Replace("o && o.entities ? o.entities.length", "o && o.ok && o.result.entities ? o.result.entities.length");

        var v = WingmanWidgetValidator.Validate(AwaitedRead(code));
        Assert.True(v.Ok, string.Join("; ", v.Errors));
    }

    [Theory]
    [InlineData("const { ok, result } = await dispatch('fps.sessions'); n = ok ? result.sessions.length : 0;")]
    [InlineData("dispatch('obs.toggleRecording').then((r) => setOk(!!(r && r.result)));")]
    [InlineData("const { result = {} } = await dispatch('fps.sessions'); n = (result.sessions || []).length;")]
    [InlineData("const r = await dispatch('fps.sessions'); n = r && r['result'] ? r['result'].sessions.length : 0;")]
    [InlineData("dispatch('fps.sessions').then(({ result }) => setN(result ? result.sessions.length : 0));")]
    public void Accepts_awaited_dispatches_that_read_result(string line)
    {
        var code = AwaitedReadCode.Replace("let out = await dispatch(action, args);", "let out = null; " + line);
        Assert.True(WingmanWidgetValidator.Validate(AwaitedRead(code)).Ok);
    }

    [Fact]
    public void A_state_variable_named_result_does_not_count_as_reading_the_envelope()
    {
        var code = AwaitedReadCode.Replace("const [res, setRes] = useState({});", "const [res, setRes] = useState({}); const [result, setResult] = useState(null);");
        Assert.Contains(WingmanWidgetValidator.Validate(AwaitedRead(code)).Errors, e => e.Contains("never reads 'result'"));
    }

    [Fact]
    public void Accepts_reads_through_useHostAction_or_useTopic_and_writes_awaited_for_ok()
    {
        const string code = """
            const { SDK, UI, React } = globalThis.__nexusRuntime;
            const h = React.createElement;
            function App() {
              const preview = SDK.usePreview();
              const dispatch = SDK.useDispatch();
              const s = SDK.useHostAction('fps.sessions', { refreshMs: 60000 });
              const obs = SDK.useTopic("obs.status");
              const toggle = async () => { const res = await dispatch('obs.toggleRecording'); if (!res?.ok) return; };
              const n = preview ? 2 : s.data ? s.data.sessions.length : 0;
              return h(UI.Stack, { grow: true }, h(UI.Text, { value: String(n) }), h(UI.Button, { label: 'Rec', onPress: toggle }));
            }
            SDK.mount(App);
            """;
        var spec = AwaitedRead(code);
        spec.Dispatch = new List<string> { "fps.sessions", "obs.status", "obs.toggleRecording" };

        var v = WingmanWidgetValidator.Validate(spec);
        Assert.True(v.Ok, string.Join("; ", v.Errors));
    }

    [Fact]
    public void An_update_that_leaves_old_code_alone_is_not_blocked_by_the_envelope_rule()
    {
        var v = WingmanWidgetValidator.Validate(AwaitedRead(AwaitedReadCode), requireSamplePreview: false);
        Assert.DoesNotContain(v.Errors, e => e.Contains("never reads 'result'"));
    }

    [Fact]
    public void Accepts_a_minimal_widget()
    {
        var v = WingmanWidgetValidator.Validate(Good());
        Assert.True(v.Ok, string.Join("; ", v.Errors));
    }

    [Theory]
    [InlineData("import { mount } from '@hellonexus/sdk';\nmount(()=>{});globalThis.__nexusRuntime;")]
    [InlineData("const m = await import('x'); globalThis.__nexusRuntime; mount(A)")]
    [InlineData("globalThis.__nexusRuntime;\nexport default function A() {}\nmount(A)")]
    public void Rejects_module_syntax(string code)
    {
        var spec = Good();
        spec.Code = code;
        var v = WingmanWidgetValidator.Validate(spec);
        Assert.Contains(v.Errors, e => e.Contains("import"));
    }

    [Fact]
    public void Rejects_source_with_no_sample_data_for_the_catalog_preview()
    {
        var spec = Good();
        spec.Code = GoodCode.Replace("usePreview", "usePreviewless");
        Assert.Contains(WingmanWidgetValidator.Validate(spec).Errors, e => e.Contains("usePreview()"));
        Assert.False(WingmanWidgetValidator.DeclaresSamplePreview(spec.Code));
        Assert.True(WingmanWidgetValidator.DeclaresSamplePreview(GoodCode));
        Assert.False(WingmanWidgetValidator.DeclaresSamplePreview(null));
    }

    [Fact]
    public void Rejects_source_that_never_mounts()
    {
        var spec = Good();
        spec.Code = GoodCode.Replace("mount(App);", "");
        Assert.Contains(WingmanWidgetValidator.Validate(spec).Errors, e => e.Contains("mount"));
    }

    [Fact]
    public void Rejects_a_misspelled_ui_component_in_both_access_forms()
    {
        var spec = Good();
        spec.Code = GoodCode.Replace("const { Stack, Text } = UI;", "const { Stack, Txt } = UI; const q = UI.Gaugee;");
        var errors = WingmanWidgetValidator.Validate(spec).Errors;
        Assert.Contains(errors, e => e.StartsWith("UI.Txt "));
        Assert.Contains(errors, e => e.StartsWith("UI.Gaugee "));
    }

    [Fact]
    public void Requires_a_capability_for_each_hook_that_needs_one()
    {
        var spec = Good();
        spec.SensorsRead = new List<string>();
        spec.Code = GoodCode + "useFetch('https://a.b'); useDispatch();";
        var errors = WingmanWidgetValidator.Validate(spec).Errors;
        Assert.Contains(errors, e => e.Contains("sensors.read"));
        Assert.Contains(errors, e => e.Contains("net.fetch"));
        Assert.Contains(errors, e => e.Contains("dispatch"));
    }

    [Fact]
    public void Rejects_oversized_source()
    {
        var spec = Good();
        spec.Code = GoodCode + new string('x', WingmanWidgetValidator.MaxCodeBytes);
        Assert.Contains(WingmanWidgetValidator.Validate(spec).Errors, e => e.Contains("larger than"));
    }

    [Theory]
    [InlineData("3x3")]
    [InlineData("8x8")]
    [InlineData("1x1")]
    public void Rejects_sizes_outside_the_alphabet(string size)
    {
        var spec = Good();
        spec.Sizes = new List<string> { size };
        Assert.Contains(WingmanWidgetValidator.Validate(spec).Errors, e => e.Contains(size));
    }

    [Fact]
    public void The_size_policy_offers_no_single_cell_and_the_refusal_lists_what_is_allowed()
    {
        Assert.DoesNotContain("1x1", WingmanWidgetValidator.AllowedSizes);
        var spec = Good();
        spec.Sizes = new List<string> { "1x1", "2x2" };
        var errors = WingmanWidgetValidator.Validate(spec).Errors;
        Assert.Contains(errors, e => e.Contains("1x1") && e.Contains(string.Join(", ", WingmanWidgetValidator.AllowedSizes)));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("https://api.example.com")]
    [InlineData("api.example.com/path")]
    [InlineData("printer.local")]
    [InlineData("nodots")]
    public void Rejects_hosts_that_are_not_public_hostnames(string host)
    {
        var spec = Good();
        spec.NetFetch = new List<string> { host };
        Assert.False(WingmanWidgetValidator.Validate(spec).Ok);
    }

    [Theory]
    [InlineData("api.open-meteo.com")]
    [InlineData("*.example.com")]
    public void Accepts_public_hosts(string host)
    {
        var spec = Good();
        spec.NetFetch = new List<string> { host };
        Assert.True(WingmanWidgetValidator.Validate(spec).Ok);
    }

    [Theory]
    [InlineData("app.install")]
    [InlineData("system.openUrl")]
    [InlineData("fans.set")]
    public void Rejects_dispatch_actions_beyond_the_ceiling(string action)
    {
        var spec = Good();
        spec.Dispatch = new List<string> { action };
        Assert.Contains(WingmanWidgetValidator.Validate(spec).Errors, e => e.Contains(action));
    }

    [Fact]
    public void Accepts_every_ceiling_action()
    {
        var spec = Good();
        spec.Dispatch = WingmanWidgetValidator.AllowedDispatch.ToList();
        spec.NetFetch = new List<string>();
        spec.Code = GoodCode + "useDispatch();";
        // The ceiling list is longer than the per-widget entry cap on purpose: a widget names few.
        Assert.Contains(WingmanWidgetValidator.Validate(spec).Errors, e => e.Contains("at most"));
        spec.Dispatch = WingmanWidgetValidator.AllowedDispatch.Take(WingmanWidgetValidator.MaxListEntries).ToList();
        Assert.True(WingmanWidgetValidator.Validate(spec).Ok);
    }

    [Fact]
    public void Rejects_sensor_patterns_outside_the_known_families()
    {
        var spec = Good();
        spec.SensorsRead = new List<string> { "fan.*" };
        Assert.False(WingmanWidgetValidator.Validate(spec).Ok);
    }

    [Fact]
    public void The_authoring_guide_examples_pass_validation()
    {
        var text = WingmanWidgetLimits.Guide;
        var heads = new[]
        {
            "EXAMPLE 1: sensor ring (a sensor setting picks the reading)\n",
            "EXAMPLE 2: fetched data plus a control (the host needs approval, the action does not)\n",
        };
        foreach (var head in heads)
        {
            var from = text.IndexOf(head, StringComparison.Ordinal);
            Assert.True(from >= 0, head);
            var rest = text[(from + head.Length)..];
            var withAt = rest.IndexOf("\nwith: ", StringComparison.Ordinal);
            var code = rest[..(withAt + 1)];
            var line = rest[(withAt + 1)..].Split('\n')[0];
            var m = WithLine().Match(line);
            Assert.True(m.Success, line);
            var caps = JsonDocument.Parse(m.Groups["c"].Value).RootElement;
            List<string> Caps(string key) => caps.TryGetProperty(key, out var e) ? e.EnumerateArray().Select(x => x.GetString()!).ToList() : new();
            var spec = new WingmanWidgetSpec
            {
                Name = "Example",
                Sizes = JsonSerializer.Deserialize<List<string>>(m.Groups["s"].Value),
                SensorsRead = Caps("sensors.read"),
                NetFetch = Caps("net.fetch"),
                Dispatch = Caps("dispatch"),
                Settings = m.Groups["t"].Success ? JsonSerializer.Deserialize<List<AppManifestSettingEntry>>(m.Groups["t"].Value) : null,
                Code = code,
            };
            var v = WingmanWidgetValidator.Validate(spec);
            Assert.True(v.Ok, string.Join("; ", v.Errors));
        }
    }

    [GeneratedRegex(@"^with: sizes (?<s>\[.*?\]), capabilities (?<c>\{.*?\})(?:, settings (?<t>\[.*\]))?$")]
    private static partial Regex WithLine();

    [Theory]
    [InlineData("useSensors('cpu.*')")]
    [InlineData("useSensor('cpu.load')")]
    public void Sensor_hooks_need_a_sensors_read_declaration(string call)
    {
        var spec = Good();
        spec.SensorsRead = null;
        spec.Code = GoodCode.Replace("useSensor('cpu.load')", call);
        Assert.Contains(WingmanWidgetValidator.Validate(spec).Errors, e => e.Contains("sensors.read"));
    }

    [Fact]
    public void useTopic_needs_a_dispatch_declaration()
    {
        var spec = Good();
        spec.Code = GoodCode.Replace("useSensor('cpu.load')", "useTopic('media.nowPlaying')");
        Assert.Contains(WingmanWidgetValidator.Validate(spec).Errors, e => e.Contains("capabilities.dispatch"));
        spec.Dispatch = new List<string> { "media.nowPlaying" };
        Assert.DoesNotContain(WingmanWidgetValidator.Validate(spec).Errors, e => e.Contains("capabilities.dispatch"));
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal) + start.Length;
        return text[from..text.IndexOf(end, from, StringComparison.Ordinal)];
    }
}
