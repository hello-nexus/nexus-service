using System.Text.Json;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Widgets;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

/// <summary>The typed prop check a widget's source goes through, held to the SDK's own value check by generated vectors.</summary>
public sealed class WingmanWidgetContractTests
{
    private static readonly WingmanWidgetContract Contract = WingmanWidgetContract.Current;

    private static ContractLit? Lit(JsonElement e)
    {
        var t = e.GetProperty("t").GetString()!;
        string? v = null;
        if (e.TryGetProperty("v", out var value)) v = value.ValueKind == JsonValueKind.Number ? value.GetDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture) : value.ValueKind == JsonValueKind.True ? "true" : value.ValueKind == JsonValueKind.False ? "false" : value.GetString();
        var raw = e.TryGetProperty("raw", out var r) ? r.EnumerateArray().Select(Lit).ToList() : null;
        var entries = e.TryGetProperty("entries", out var en)
            ? en.EnumerateArray().Select(x => new ContractEntry(x.GetProperty("key").GetString(), x.TryGetProperty("lit", out var l) ? Lit(l) : null)).ToList()
            : null;
        return new ContractLit(t, v, raw, entries, e.TryGetProperty("opaque", out var o) && o.GetBoolean());
    }

    [Fact]
    public void Reports_the_same_problems_as_the_SDK_value_check_for_every_generated_vector()
    {
        var root = WebFactAttribute.FindServiceRoot()!;
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "data", "wingman-widget-contract-vectors.json")));
        var vectors = doc.RootElement.GetProperty("vectors");
        Assert.True(vectors.GetArrayLength() > 500);
        var failures = new List<string>();
        foreach (var vector in vectors.EnumerateArray())
        {
            var spec = WingmanWidgetContract.ParseSpec(vector.GetProperty("spec"));
            var codes = new SortedSet<string>(StringComparer.Ordinal);
            Contract.CheckSpec(spec, Lit(vector.GetProperty("lit")), "X", i => codes.Add(i.Code));
            var expected = vector.GetProperty("codes").EnumerateArray().Select(c => c.GetString()!).ToArray();
            if (!codes.SequenceEqual(expected)) failures.Add($"{vector.GetProperty("spec").GetRawText()} <- {vector.GetProperty("lit").GetRawText()}: expected [{string.Join(",", expected)}] got [{string.Join(",", codes)}]");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} vectors differ, first: {failures.FirstOrDefault()}");
    }

    private static string Widget(string body) =>
        "const { SDK, UI, React } = globalThis.__nexusRuntime;\nconst { mount } = SDK;\nconst { Stack, Text, Tabs, Button } = UI;\nconst h = React.createElement;\n" +
        $"function App() {{ return {body}; }}\nmount(App);\n";

    [Fact]
    public void A_number_where_a_string_is_required_is_blocked_with_a_fix()
    {
        var errors = Contract.Check(Widget("h(Stack, { basis: 12, grow: true })"));

        var error = Assert.Single(errors);
        Assert.Contains("Stack basis expects a string, got 12", error);
        Assert.Contains("[bad-type]", error);
        Assert.Contains("write it as a string", error);
        Assert.Contains("line 5", error);
    }

    [Fact]
    public void A_bad_enum_value_lists_what_is_allowed()
    {
        var error = Assert.Single(Contract.Check(Widget("h(Stack, { align: 'midle' })")));

        Assert.Contains("[bad-enum]", error);
        Assert.Contains("Allowed:", error);
    }

    [Fact]
    public void An_unknown_prop_points_at_the_SDK_name_and_style_props_are_refused()
    {
        var errors = Contract.Check(Widget("h(Button, { onClick: () => {}, style: { color: 'red' }, label: 'Go' })"));

        Assert.Contains(errors, e => e.Contains("onClick") && e.Contains("[unknown-prop]") && e.Contains("onPress"));
        Assert.Contains(errors, e => e.Contains("`style`") && e.Contains("[unknown-prop]"));
    }

    [Fact]
    public void A_wrong_shape_inside_an_array_prop_and_a_missing_required_prop_are_blocked()
    {
        var errors = Contract.Check(Widget("h(Tabs, { tabs: [{ key: 'a', label: 7 }] })"));

        Assert.Contains(errors, e => e.Contains("Tabs tabs entry.label expects a string") && e.Contains("[bad-type]"));
        Assert.Contains(errors, e => e.Contains("needs the `value` prop") && e.Contains("[missing-prop]"));
    }

    [Fact]
    public void A_raw_dom_tag_is_blocked()
    {
        var error = Assert.Single(Contract.Check(Widget("h('div', null)")));
        Assert.Contains("[raw-dom]", error);
        Assert.Contains("Stack", error);
    }

    [Fact]
    public void Computed_values_spreads_and_correct_literals_raise_nothing()
    {
        Assert.Empty(Contract.Check(Widget("h(Stack, { basis: size + 'px', gap: 8 * 2, ...rest, align: pick() }, h(Button, { label: 'Go', onPress: () => 1 }), h(Text, { value: `n ${count}`, tone: 'accent', size: 14 }))")));
        Assert.Empty(Contract.Check(Widget("h(Tabs, { ...props })")));
        Assert.Empty(Contract.Check(Widget("h(Stack, { direction: 'row', gap: 4, grow: true, padding: 0 })")));
    }

    [Fact]
    public void Create_and_update_refuse_a_widget_whose_props_have_a_type_error_and_say_how_to_fix_it()
    {
        using var dir = new TempDir();
        var root = dir.Dir("apps-wingman");
        var config = new TestableConfigStore(Path.Combine(dir.Root, "settings.json"));
        var registry = new AppRegistry(() => new List<AppInstallPaths.Root> { new(root, AppInstallPaths.Source.Wingman) });
        var store = new WingmanWidgetStore(registry, new WingmanWidgetApprovals(config), new WingmanWidgetErrors(), new MultiplexHub(), null, () => root);
        var gate = new WingmanAuthoringGate();
        gate.Open();
        var create = new CreateWidgetTool(gate, store);
        var update = new UpdateWidgetTool(gate, store);
        var bad = Widget("h(Stack, { basis: 12 })");

        var refused = create.ExecuteAsync(JsonSerializer.SerializeToElement(new { name = "Basis", sizes = new[] { "2x2" }, code = bad }), CancellationToken.None).Result;
        Assert.True(refused.IsError);
        Assert.Contains("Stack basis expects a string", refused.Text);
        Assert.False(registry.TryGet("local.wingman.basis", out _));

        var made = create.ExecuteAsync(JsonSerializer.SerializeToElement(new { name = "Basis", sizes = new[] { "2x2" }, code = Widget("h(Stack, { basis: '12px' })") }), CancellationToken.None).Result;
        Assert.False(made.IsError, made.Text);
        var wrongUpdate = update.ExecuteAsync(JsonSerializer.SerializeToElement(new { id = "local.wingman.basis", code = bad }), CancellationToken.None).Result;
        Assert.True(wrongUpdate.IsError);
        Assert.Contains("[bad-type]", wrongUpdate.Text);
    }

    [Fact]
    public void The_authoring_guide_example_code_has_no_contract_errors()
    {
        var guide = WingmanWidgetLimits.Guide;
        var from = guide.IndexOf("const { SDK, UI, React }", StringComparison.Ordinal);
        Assert.True(from >= 0);
        Assert.Empty(Contract.Check(guide[from..]));
    }
}
