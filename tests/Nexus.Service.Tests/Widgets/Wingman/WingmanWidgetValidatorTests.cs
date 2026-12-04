using Nexus.Service.Mcp.Widgets;
using Nexus.Service.Widgets.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

public class WingmanWidgetValidatorTests
{
    internal const string GoodCode =
        "const { SDK, UI, React } = globalThis.__nexusRuntime;\n" +
        "const { mount, useSensor } = SDK;\n" +
        "const { Stack, Text } = UI;\n" +
        "const h = React.createElement;\n" +
        "function App() { const r = useSensor('cpu.load'); return h(Stack, { grow: true }, h(Text, { value: String(r && r.value) })); }\n" +
        "mount(App);\n";

    internal static WingmanWidgetSpec Good() => new()
    {
        Name = "CPU",
        Sizes = new List<string> { "2x2" },
        SensorsRead = new List<string> { "cpu.*" },
        Code = GoodCode,
    };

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
    public void Rejects_sizes_outside_the_alphabet(string size)
    {
        var spec = Good();
        spec.Sizes = new List<string> { size };
        Assert.Contains(WingmanWidgetValidator.Validate(spec).Errors, e => e.Contains(size));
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
        var examples = new[]
        {
            (Between(text, "EXAMPLE 1: sensor ring (a sensor setting picks the reading)\n", "with: "), new[] { "cpu.*" }, new string[0], new string[0]),
            (Between(text, "EXAMPLE 2: fetched data plus a control (needs approval for the host and the action)\n", "with: "), new string[0], new[] { "api.open-meteo.com" }, new[] { "displays.setBrightness" }),
        };
        foreach (var (code, sensors, hosts, actions) in examples)
        {
            var spec = new WingmanWidgetSpec
            {
                Name = "Example",
                Sizes = new List<string> { "2x2" },
                SensorsRead = sensors.ToList(),
                NetFetch = hosts.ToList(),
                Dispatch = actions.ToList(),
                Code = code,
            };
            var v = WingmanWidgetValidator.Validate(spec);
            Assert.True(v.Ok, string.Join("; ", v.Errors));
        }
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal) + start.Length;
        return text[from..text.IndexOf(end, from, StringComparison.Ordinal)];
    }
}
