using System.Reflection;
using System.Text.Json.Serialization;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.Persistence;

/// <summary>Walks the types a settings or profile file can contain, so a class added later is checked without a hand-kept list.</summary>
internal static class PersistedTypeGraph
{
    public static readonly Type[] Roots = [typeof(NexusSettings), typeof(ProfileExport), typeof(ProfileManifest)];

    /// <summary>Every object type serialized as a JSON object somewhere under <paramref name="roots"/>.</summary>
    public static IReadOnlyCollection<Type> Walk(params Type[] roots)
    {
        var seen = new HashSet<Type>();
        foreach (var root in roots)
        {
            Visit(root, seen, null);
        }
        return seen;
    }

    /// <summary>Types under <paramref name="roots"/> read and written by a hand-written converter, which owns what is kept of an unknown field.</summary>
    public static IReadOnlyCollection<Type> WalkConverterTypes(params Type[] roots)
    {
        var converters = new HashSet<Type>();
        foreach (var root in roots)
        {
            Visit(root, new HashSet<Type>(), converters);
        }
        return converters;
    }

    private static void Visit(Type type, HashSet<Type> seen, HashSet<Type>? converters)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsArray)
        {
            Visit(type.GetElementType()!, seen, converters);
            return;
        }
        if (type.IsGenericType && type.Assembly != typeof(NexusSettings).Assembly)
        {
            foreach (var arg in type.GetGenericArguments())
            {
                Visit(arg, seen, converters);
            }
            return;
        }
        if (type.IsClass && type.Assembly == typeof(NexusSettings).Assembly && type.GetCustomAttribute<JsonConverterAttribute>() is not null)
        {
            converters?.Add(type);
            return;
        }
        if (!IsPersistedObject(type) || !seen.Add(type))
        {
            return;
        }
        foreach (var prop in Properties(type))
        {
            Visit(prop.PropertyType, seen, converters);
        }
    }

    public static IEnumerable<PropertyInfo> Properties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0
                && p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always }
                && p.GetCustomAttribute<JsonExtensionDataAttribute>() is null);

    private static bool IsPersistedObject(Type type) =>
        type.IsClass
        && type != typeof(string)
        && type != typeof(object)
        && type.Assembly == typeof(NexusSettings).Assembly
        && !type.IsAbstract
        && !type.IsGenericTypeDefinition
        && type.GetCustomAttribute<JsonConverterAttribute>() is null;

    public static bool HasExtensionData(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Any(p => p.GetCustomAttribute<JsonExtensionDataAttribute>() is not null);
}
