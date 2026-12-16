using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Sockets;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests;

/// <summary>
/// Generates and verifies the byte-stable Remote Assist capability table
/// (<c>tests/Nexus.Service.Tests/Fixtures/Assist/support-capabilities.json</c>)
/// directly from the service's runtime endpoint markers and
/// <see cref="SupportTopicAllowlist"/>.
///
/// Regenerate after intentional route or topic changes with:
/// <c>NEXUS_REGEN_SUPPORT_CAPS=1 dotnet test --filter SupportCapabilityTableTests</c>
/// </summary>
public sealed class SupportCapabilityTableTests : IClassFixture<NexusAppFactory>
{
    private const string RegenEnvVar = "NEXUS_REGEN_SUPPORT_CAPS";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        IndentCharacter = ' ',
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly NexusAppFactory _factory;

    public SupportCapabilityTableTests(NexusAppFactory factory) => _factory = factory;

    [Fact]
    public void Committed_support_capability_table_matches_runtime_markers_and_topic_allowlist()
    {
        var table = BuildTable();
        var generatedJson = RenderTableJson(table);
        var generatedBytes = Utf8NoBom.GetBytes(generatedJson);

        var repoRoot = FindRepoRoot();
        var fixturePath = Path.Combine(
            repoRoot,
            "tests",
            "Nexus.Service.Tests",
            "Fixtures",
            "Assist",
            "support-capabilities.json");

        if (string.Equals(Environment.GetEnvironmentVariable(RegenEnvVar), "1", StringComparison.Ordinal))
        {
#if DEV_TOOLS
            Assert.Fail(
                $"Refusing to regenerate {Path.GetRelativePath(repoRoot, fixturePath)} under DEV_TOOLS. " +
                $"Regenerate without -p:DevTools=true so DEV_TOOLS-only routes are never written to the committed table.");
#else
            Directory.CreateDirectory(Path.GetDirectoryName(fixturePath)!);
            File.WriteAllBytes(fixturePath, generatedBytes);
#endif
        }

        Assert.True(
            File.Exists(fixturePath),
            $"Committed capability table is missing at {fixturePath}. " +
            $"Run with {RegenEnvVar}=1 to generate it.");

        var committedBytes = File.ReadAllBytes(fixturePath);
#if DEV_TOOLS
        VerifyDevToolsTableAgainstCommitted(table, committedBytes, Path.GetRelativePath(repoRoot, fixturePath));
#else
        if (!committedBytes.AsSpan().SequenceEqual(generatedBytes))
        {
            var committedText = Utf8NoBom.GetString(committedBytes);
            var diffSummary = DescribeFirstDifference(committedText, generatedJson);
            Assert.Fail(
                $"Committed support capability table ({Path.GetRelativePath(repoRoot, fixturePath)}) " +
                $"differs from the service's runtime endpoint markers and SupportTopicAllowlist.\n" +
                $"{diffSummary}\n" +
                $"Regenerate with: {RegenEnvVar}=1 dotnet test tests/Nexus.Service.Tests/Nexus.Service.Tests.csproj --filter {nameof(SupportCapabilityTableTests)}");
        }
#endif
    }

#if DEV_TOOLS
    /// <summary>
    /// Explicit allowlist of routes registered only under <c>#if DEV_TOOLS</c>
    /// (AiAssistantRoutes, AppRoutes local-media, AppTelemetryRoutes, AssistRoutes /assist/dev/*,
    /// DevSimRoutes, DisplayRoutes /displays/dev/*, EffectMarketRoutes, StreamDeckRoutes /streamdeck/dev/*).
    /// Any route absent from the committed non-DEV_TOOLS table that is not on this list fails the test.
    /// </summary>
    private static readonly HashSet<(string Method, string Template)> ExpectedDevToolsOnlyRoutes = new(RouteKeyOrdinalIgnoreCaseComparer.Instance)
    {
        // AiAssistantRoutes (src/Program.cs #if DEV_TOOLS)
        ("GET", "/ai/assistant/status"),
        ("POST", "/ai/assistant/runtime/install"),
        ("POST", "/ai/assistant/runtime/remove"),
        ("POST", "/ai/assistant/runtime/use-system"),
        ("POST", "/ai/assistant/model/pull"),
        ("POST", "/ai/assistant/model/remove"),
        ("POST", "/ai/assistant/model/select"),
        ("POST", "/ai/assistant/query"),
        // AppRoutes (src/Routes/AppRoutes.cs #if DEV_TOOLS)
        ("GET", "/apps-api/store/local-media/{appId}/{**path}"),
        // AppTelemetryRoutes (src/Routes/AppTelemetryRoutes.cs #if DEV_TOOLS)
        ("POST", "/apps-api/telemetry/{appId}"),
        ("POST", "/apps-api/page-closed/{appId}"),
        ("GET", "/apps-api/telemetry/recent"),
#if MACOS
        // AssistRoutes (src/Routes/AssistRoutes.cs #if MACOS && DEV_TOOLS)
        ("GET", "/assist/dev/pending-approval"),
        ("POST", "/assist/dev/identity-decision"),
        ("POST", "/assist/dev/extension-decision"),
#endif
        // DevSimRoutes (src/Routes/DevSimRoutes.cs #if DEV_TOOLS)
        ("GET", "/dev/sim/events"),
        ("POST", "/dev/sim/events/{id}"),
        ("DELETE", "/dev/sim/events/{id}"),
        ("PUT", "/dev/restricted"),
        ("POST", "/dev/sim/clear"),
        ("GET", "/dev/sim/astral"),
        ("POST", "/dev/sim/astral"),
        ("DELETE", "/dev/sim/astral"),
        ("GET", "/dev/sim/logitech-speaker"),
        ("POST", "/dev/sim/logitech-speaker"),
        ("DELETE", "/dev/sim/logitech-speaker"),
        // DisplayRoutes (src/Routes/DisplayRoutes.cs #if DEV_TOOLS)
        ("GET", "/displays/dev/panel-variant"),
        ("PUT", "/displays/dev/panel-variant"),
        // EffectMarketRoutes (src/Routes/EffectMarketRoutes.cs #if DEV_TOOLS)
        ("GET", "/lighting/effect-market"),
        ("GET", "/lighting/effect-market/downloads"),
        ("GET", "/lighting/effect-market/{id}"),
        ("POST", "/lighting/effect-market"),
        ("PUT", "/lighting/effect-market/{id}"),
        ("DELETE", "/lighting/effect-market/{id}"),
        ("POST", "/lighting/effect-market/{id}/download"),
        // StreamDeckRoutes (src/Routes/StreamDeckRoutes.cs #if DEV_TOOLS)
        ("POST", "/streamdeck/dev/inject-report"),
    };

    private static void VerifyDevToolsTableAgainstCommitted(
        SupportCapabilityTable runtimeTable,
        byte[] committedBytes,
        string relativeFixturePath)
    {
        var committed = JsonSerializer.Deserialize<SupportCapabilityTable>(committedBytes)
            ?? throw new InvalidOperationException($"Failed to deserialize committed capability table at {relativeFixturePath}.");

        Assert.Equal(committed.Version, runtimeTable.Version);
        Assert.Equal(committed.Topics, runtimeTable.Topics);

        var runtimeByKey = runtimeTable.Routes.ToDictionary(
            r => (r.Method, r.Template),
            r => r.Class,
            RouteKeyOrdinalIgnoreCaseComparer.Instance);
        var committedByKey = committed.Routes.ToDictionary(
            r => (r.Method, r.Template),
            r => r.Class,
            RouteKeyOrdinalIgnoreCaseComparer.Instance);

        // 1. Every committed (non-DEV_TOOLS) route must exist in the DEV_TOOLS build with the exact same class.
        var missingOrChanged = new List<string>();
        foreach (var entry in committed.Routes)
        {
            var key = (entry.Method, entry.Template);
            if (!runtimeByKey.TryGetValue(key, out var runtimeClass))
            {
                missingOrChanged.Add($"MISSING committed route: {entry.Method} {entry.Template} (expected {entry.Class})");
            }
            else if (!string.Equals(runtimeClass, entry.Class, StringComparison.Ordinal))
            {
                missingOrChanged.Add($"CLASS CHANGED on {entry.Method} {entry.Template}: committed={entry.Class}, runtime={runtimeClass}");
            }
        }

        Assert.True(
            missingOrChanged.Count == 0,
            $"Non-DEV_TOOLS routes differed from {relativeFixturePath}:\n" + string.Join("\n", missingOrChanged));

        // 2. Every route absent from the committed table must be on ExpectedDevToolsOnlyRoutes AND SupportNever.
        var devOnlyRoutes = runtimeTable.Routes
            .Where(r => !committedByKey.ContainsKey((r.Method, r.Template)))
            .ToList();
        Assert.NotEmpty(devOnlyRoutes);

        var unexpectedExtra = devOnlyRoutes
            .Where(r => !ExpectedDevToolsOnlyRoutes.Contains((r.Method, r.Template)))
            .Select(r => $"{r.Method} {r.Template} ({r.Class})")
            .ToList();
        Assert.True(
            unexpectedExtra.Count == 0,
            $"Unrecognized routes absent from {relativeFixturePath} (if non-DEV_TOOLS, regenerate support-capabilities.json; if DEV_TOOLS-only, add to ExpectedDevToolsOnlyRoutes):\n"
            + string.Join("\n", unexpectedExtra));

        var nonNeverDevRoutes = devOnlyRoutes
            .Where(r => !string.Equals(r.Class, SupportCapability.Never.ToString(), StringComparison.Ordinal))
            .Select(r => $"{r.Method} {r.Template} ({r.Class})")
            .ToList();
        Assert.True(
            nonNeverDevRoutes.Count == 0,
            "DEV_TOOLS-only routes must always be classified as SupportNever:\n" + string.Join("\n", nonNeverDevRoutes));

        // 3. Committed table must never contain any DEV_TOOLS-only route.
        var leakedDevRoutes = committed.Routes
            .Where(r => ExpectedDevToolsOnlyRoutes.Contains((r.Method, r.Template)))
            .Select(r => $"{r.Method} {r.Template}")
            .ToList();
        Assert.True(
            leakedDevRoutes.Count == 0,
            $"Committed table {relativeFixturePath} must not include DEV_TOOLS-only routes:\n" + string.Join("\n", leakedDevRoutes));

        // 4. Every route on ExpectedDevToolsOnlyRoutes must be registered at runtime under DEV_TOOLS.
        var staleExpected = ExpectedDevToolsOnlyRoutes
            .Where(k => !runtimeByKey.ContainsKey(k))
            .Select(k => $"{k.Method} {k.Template}")
            .ToList();
        Assert.True(
            staleExpected.Count == 0,
            "ExpectedDevToolsOnlyRoutes contains routes not registered at runtime under DEV_TOOLS:\n"
            + string.Join("\n", staleExpected));
    }
#endif

    private SupportCapabilityTable BuildTable()
    {
        var dataSource = _factory.Services.GetRequiredService<EndpointDataSource>();
        var routeEndpoints = dataSource.Endpoints.OfType<RouteEndpoint>().ToList();
        Assert.NotEmpty(routeEndpoints);

        var missing = new List<string>();
        var duplicateMarkers = new List<string>();
        var conflictingRoutes = new List<string>();
        var routesByKey = new Dictionary<(string Method, string Template), SupportCapability>();
        var caseInsensitiveCheck = new Dictionary<(string Method, string Template), (string Template, SupportCapability Capability)>(
            RouteKeyOrdinalIgnoreCaseComparer.Instance);

        foreach (var ep in routeEndpoints)
        {
            var template = "/" + (ep.RoutePattern.RawText ?? string.Empty).TrimStart('/');
            var markers = ep.Metadata.GetOrderedMetadata<SupportCapabilityAccess>();
            var httpMethods = ep.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            var methods = httpMethods is { Count: > 0 }
                ? httpMethods.Select(m => m.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray()
                : ["ANY"];

            if (markers.Count == 0)
            {
                missing.Add($"{string.Join(",", methods)} {template}");
                continue;
            }

            if (markers.Count > 1)
            {
                duplicateMarkers.Add($"{string.Join(",", methods)} {template} ({markers.Count} markers)");
                continue;
            }

            var capability = markers[0].Capability;
            Assert.True(
                capability is SupportCapability.View or SupportCapability.Change or SupportCapability.Never,
                $"Unexpected support capability '{capability}' on {string.Join(",", methods)} {template}.");

            foreach (var method in methods)
            {
                var key = (method, template);
                if (caseInsensitiveCheck.TryGetValue(key, out var existing))
                {
                    if (existing.Capability != capability)
                    {
                        conflictingRoutes.Add(
                            $"{method} {template} has conflicting classes: {existing.Capability} (on {existing.Template}) vs {capability}");
                        continue;
                    }
                }
                else
                {
                    caseInsensitiveCheck[key] = (template, capability);
                }

                routesByKey[key] = capability;
            }
        }

        Assert.True(
            missing.Count == 0,
            $"Unclassified endpoints ({missing.Count}):\n" + string.Join("\n", missing));
        Assert.True(
            duplicateMarkers.Count == 0,
            $"Endpoints with multiple capability markers ({duplicateMarkers.Count}):\n" + string.Join("\n", duplicateMarkers));
        Assert.True(
            conflictingRoutes.Count == 0,
            $"Routes listed with conflicting classes ({conflictingRoutes.Count}):\n" + string.Join("\n", conflictingRoutes));

        var routes = routesByKey
            .Select(kvp => new SupportCapabilityRouteEntry(
                kvp.Key.Method,
                kvp.Key.Template,
                kvp.Value.ToString()))
            .OrderBy(r => r.Template, StringComparer.Ordinal)
            .ThenBy(r => r.Method, StringComparer.Ordinal)
            .ToArray();

        var topics = SupportTopicAllowlist.Allowed
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(routes);
        Assert.NotEmpty(topics);

        return new SupportCapabilityTable(1, routes, topics);
    }

    private static string RenderTableJson(SupportCapabilityTable table)
        => JsonSerializer.Serialize(table, JsonOptions) + "\n";

    private static string DescribeFirstDifference(string committed, string generated)
    {
        var committedLines = committed.Split('\n');
        var generatedLines = generated.Split('\n');
        var max = Math.Max(committedLines.Length, generatedLines.Length);
        for (var i = 0; i < max; i++)
        {
            var left = i < committedLines.Length ? committedLines[i] : "<EOF>";
            var right = i < generatedLines.Length ? generatedLines[i] : "<EOF>";
            if (!string.Equals(left, right, StringComparison.Ordinal))
            {
                return $"First difference at line {i + 1}:\n  committed: {left}\n  generated: {right}";
            }
        }

        return $"Byte-level difference (e.g. BOM or encoding): committed {committed.Length} chars, generated {generated.Length} chars.";
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src"))
                && Directory.Exists(Path.Combine(dir.FullName, "tests")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root from " + AppContext.BaseDirectory);
    }

    private sealed class RouteKeyOrdinalIgnoreCaseComparer : IEqualityComparer<(string Method, string Template)>
    {
        public static readonly RouteKeyOrdinalIgnoreCaseComparer Instance = new();

        public bool Equals((string Method, string Template) x, (string Method, string Template) y)
            => string.Equals(x.Method, y.Method, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.Template, y.Template, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Method, string Template) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Method),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Template));
    }

    private sealed record SupportCapabilityTable(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("routes")] SupportCapabilityRouteEntry[] Routes,
        [property: JsonPropertyName("topics")] string[] Topics);

    private sealed record SupportCapabilityRouteEntry(
        [property: JsonPropertyName("method")] string Method,
        [property: JsonPropertyName("template")] string Template,
        [property: JsonPropertyName("class")] string Class);
}
