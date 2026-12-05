using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Persistence;

/// <summary>
/// One bad number must not fail a whole settings or profile file. A fractional integer rounds and an out-of-range one
/// clamps, for every integer-typed property the persisted type graph can contain.
/// </summary>
public class TolerantNumberTests : IDisposable
{
    private readonly string _dir;

    public TolerantNumberTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexus-test-tolerant-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class Holder
    {
        public sbyte A { get; set; }
        public byte B { get; set; }
        public short C { get; set; }
        public ushort D { get; set; }
        public int E { get; set; }
        public uint F { get; set; }
        public long G { get; set; }
        public ulong H { get; set; }
        public int? N { get; set; }
        public List<int> L { get; set; } = [];
        public Dictionary<string, int> V { get; set; } = [];
        public Dictionary<int, string> K { get; set; } = [];
    }

    // The production context's options (converters, number handling) with a reflection resolver added so the
    // test-only Holder type can be read; the graph test below runs the production source-generated metadata itself.
    private static readonly JsonSerializerOptions Options = new(PersistenceJsonContext.Default.Options)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        PropertyNameCaseInsensitive = true,
    };

    [Theory]
    [InlineData("1.5", 2)]
    [InlineData("2.5", 3)]
    [InlineData("-1.5", -2)]
    [InlineData("3.0", 3)]
    [InlineData("1e2", 100)]
    [InlineData("0.49", 0)]
    [InlineData("100", 100)]
    public void Int_rounds_to_nearest_with_halves_away_from_zero(string raw, int expected)
    {
        var typeInfo = PersistenceJsonContext.Default.NexusSettings;
        var json = $$"""{ "schemaVersion": 1, "lighting": { "frameRate": {{raw}} } }""";

        var settings = JsonSerializer.Deserialize(json, typeInfo)!;

        Assert.Equal(expected, settings.Lighting.FrameRate);
    }

    [Theory]
    [InlineData("1e30", int.MaxValue, long.MaxValue, 255, ulong.MaxValue)]
    [InlineData("-1e30", int.MinValue, long.MinValue, 0, 0UL)]
    [InlineData("1e400", int.MaxValue, long.MaxValue, 255, ulong.MaxValue)]
    [InlineData("-1e400", int.MinValue, long.MinValue, 0, 0UL)]
    [InlineData("300", 300, 300L, 255, 300UL)]
    [InlineData("-1", -1, -1L, 0, 0UL)]
    public void Out_of_range_clamps_to_the_nearest_bound(string raw, int i, long l, byte b, ulong u)
    {
        var json = $$"""{ "B": {{raw}}, "E": {{raw}}, "G": {{raw}}, "H": {{raw}}, "N": {{raw}} }""";

        var holder = Deserialize(json);

        Assert.Equal(b, holder.B);
        Assert.Equal(i, holder.E);
        Assert.Equal(l, holder.G);
        Assert.Equal(u, holder.H);
        Assert.Equal(i, holder.N);
    }

    [Fact]
    public void Every_integer_width_nullable_list_and_dictionary_value_is_tolerant()
    {
        var holder = Deserialize("""
            { "A": 1.6, "B": 1.6, "C": 1.6, "D": 1.6, "E": 1.6, "F": 1.6, "G": 1.6, "H": 1.6, "N": 1.6,
              "L": [1.2, 3.8], "V": { "x": 4.5 } }
            """);

        Assert.Equal([2, 2, 2, 2, 2, 2, 2, 2], new long[] { holder.A, holder.B, holder.C, holder.D, holder.E, holder.F, holder.G, (long)holder.H });
        Assert.Equal(2, holder.N);
        Assert.Equal([1, 4], holder.L);
        Assert.Equal(5, holder.V["x"]);
    }

    [Fact]
    public void Integers_in_a_list_write_one_per_line_like_the_built_in_converter()
    {
        var json = JsonSerializer.Serialize(new Holder { L = [2, 3] }, Options);

        Assert.Contains("\"l\": [\n", json.Replace("\r\n", "\n"));
        Assert.Equal([2, 3], Deserialize(json).L);
    }

    [Fact]
    public void Integer_dictionary_keys_still_round_trip()
    {
        var holder = Deserialize("""{ "K": { "7": "seven", "-2": "minus" } }""");

        Assert.Equal("seven", holder.K[7]);
        var json = JsonSerializer.Serialize(holder, Options);
        Assert.Equal("seven", JsonSerializer.Deserialize<Holder>(json, Options)!.K[7]);
    }

    [Fact]
    public void Null_for_a_nullable_stays_null_and_a_non_number_still_throws()
    {
        Assert.Null(Deserialize("""{ "N": null }""").N);
        Assert.Throws<JsonException>(() => Deserialize("""{ "E": "abc" }"""));
        Assert.Throws<JsonException>(() => Deserialize("""{ "E": true }"""));
    }

    private static Holder Deserialize(string json) =>
        (Holder)JsonSerializer.Deserialize(json, typeof(Holder), Options)!;

    [Fact]
    public void Settings_with_a_fractional_nested_int_load_and_keep_everything_else()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """
            { "schemaVersion": 1, "theme": { "accentColor": "#abcdef" },
              "aiIntegration": { "allowDevices": false, "port": 9420.6 },
              "lighting": { "frameRate": 59.6 } }
            """);

        using var store = new JsonConfigStore(path);
        var settings = store.Load();

        Assert.Equal(9421, settings.AiIntegration.Port);
        Assert.Equal(60, settings.Lighting.FrameRate);
        Assert.False(settings.AiIntegration.AllowDevices);
        Assert.Equal("#abcdef", settings.Theme.AccentColor);
    }

    [Fact]
    public void Profile_file_with_a_fractional_int_loads_on_switch_and_keeps_everything_else()
    {
        using var store = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        using var profiles = new ProfileManager(store);
        profiles.Initialize();
        var target = profiles.CreateProfile("Target");
        profiles.CreateProfile("Other");
        File.WriteAllText(Path.Combine(_dir, $"profile-{target.Id}.json"),
            """{ "lighting": { "frameRate": 29.7, "brightnessSchedule": { "sunShift": true } } }""");

        profiles.SwitchProfile(target.Id);

        var lighting = store.Load().Lighting;
        Assert.Equal(30, lighting.FrameRate);
        Assert.True(lighting.BrightnessSchedule.SunShiftOn);
    }

    /// <summary>
    /// Walks every object type a settings or profile file can contain and feeds each integer property (and each integer
    /// list element or dictionary value) a fractional number and a number past every integer range, so an integer
    /// property the tolerant handling does not cover fails here by name instead of resetting a user's settings.
    /// </summary>
    [Fact]
    public void Every_integer_property_in_the_persisted_type_graph_tolerates_a_fractional_or_huge_number()
    {
        var failures = new List<string>();
        var checkedCount = 0;
        var converterTypes = PersistedTypeGraph.WalkConverterTypes(PersistedTypeGraph.Roots);
        foreach (var type in PersistedTypeGraph.Walk(PersistedTypeGraph.Roots))
        {
            // A type read by a hand-written converter parses its own numbers (DeckActionConverter keeps a bad one as an unknown field).
            if (converterTypes.Contains(type) || PersistenceJsonContext.Default.GetTypeInfo(type) is not { } typeInfo)
            {
                continue;
            }
            foreach (var prop in PersistedTypeGraph.Properties(type))
            {
                if (!prop.CanWrite || prop.GetCustomAttribute<JsonConverterAttribute>() is not null || IntegerShape(prop.PropertyType) is not { } shape)
                {
                    continue;
                }
                var name = prop.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(prop.Name);
                foreach (var number in new[] { "1.5", "1e30", "-1e30" })
                {
                    var value = shape switch
                    {
                        "scalar" => number,
                        "list" => $"[{number}]",
                        _ => $$"""{ "k": {{number}} }""",
                    };
                    var json = $$"""{ "{{name}}": {{value}} }""";
                    checkedCount++;
                    try
                    {
                        JsonSerializer.Deserialize(json, typeInfo);
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{type.Name}.{prop.Name} ({prop.PropertyType.Name}) with {json}: {ex.GetType().Name}");
                    }
                }
            }
        }

        Assert.True(checkedCount > 100, $"only {checkedCount} integer property checks ran; the type walk is not reaching the graph");
        Assert.True(failures.Count == 0, "Integer properties that fail on a fractional or out-of-range number:\n" + string.Join("\n", failures));
    }

    /// <summary>"scalar", "list" or "map" when the type is an integer (or nullable) or a collection of them, else null.</summary>
    private static string? IntegerShape(Type type)
    {
        if (IsInteger(type))
        {
            return "scalar";
        }
        if (type.IsGenericType)
        {
            var args = type.GetGenericArguments();
            var definition = type.GetGenericTypeDefinition();
            if (args.Length == 1 && IsInteger(args[0]) && (definition == typeof(List<>) || definition == typeof(IReadOnlyList<>) || definition == typeof(IList<>)))
            {
                return "list";
            }
            if (args.Length == 2 && args[0] == typeof(string) && IsInteger(args[1]) && (definition == typeof(Dictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)))
            {
                return "map";
            }
        }
        return null;
    }

    private static bool IsInteger(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort)
            || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong);
    }
}
