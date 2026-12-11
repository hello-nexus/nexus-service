using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Nexus.Service.Tests.Integration;

/// <summary>A dashboard page loads without a token, so an API GET on the same path answers 401 instead of the page.</summary>
public sealed class DashboardRouteCollisionTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public DashboardRouteCollisionTests(NexusAppFactory factory) => _factory = factory;

    [Fact]
    public void No_api_get_shares_a_path_with_a_dashboard_page()
    {
        var routesFile = DashboardRoutesFile();
        Assert.True(routesFile is not null, "nexus-web src/app/dashboardRoutes.json not found; set NEXUS_WEB_DIR to a nexus-web checkout.");
        using var doc = JsonDocument.Parse(File.ReadAllText(routesFile));
        var system = doc.RootElement.GetProperty("system").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var topLevel = doc.RootElement.GetProperty("topLevel").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.NotEmpty(system);

        var gets = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Order != int.MaxValue)
            .Where(e => e.Metadata.GetMetadata<IHttpMethodMetadata>() is not { } methods || methods.HttpMethods.Contains("GET"))
            .ToList();
        Assert.NotEmpty(gets);

        var collisions = gets
            .Where(e => OwnedByDashboard(e.RoutePattern, system, topLevel))
            .Select(e => e.RoutePattern.RawText)
            .ToList();

        Assert.Empty(collisions);
    }

    // A parameter segment matches any page name, so it shadows the dashboard too.
    private static bool OwnedByDashboard(RoutePattern pattern, HashSet<string> system, HashSet<string> topLevel)
    {
        if (pattern.PathSegments.Count == 0)
            return false;
        var first = Literal(pattern, 0);
        if (first is null || topLevel.Contains(first))
            return true;
        if (!string.Equals(first, "system", StringComparison.OrdinalIgnoreCase) || pattern.PathSegments.Count < 2)
            return false;
        var second = Literal(pattern, 1);
        return second is null || system.Contains(second);
    }

    private static string? Literal(RoutePattern pattern, int index) =>
        pattern.PathSegments[index].Parts is [RoutePatternLiteralPart literal] ? literal.Content : null;

    // NEXUS_WEB_DIR, else the nearest ancestor's nexus-web: the sibling submodule, or the primary checkout's from a worktree.
    private static string? DashboardRoutesFile()
    {
        var relative = Path.Combine("src", "app", "dashboardRoutes.json");
        if (Environment.GetEnvironmentVariable("NEXUS_WEB_DIR") is { Length: > 0 } env)
            return File.Exists(Path.Combine(env, relative)) ? Path.Combine(env, relative) : null;
        for (var dir = new DirectoryInfo(RepoRoot()).Parent; dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "nexus-web", relative);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Nexus.Service.csproj")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Nexus.Service.csproj not found above the test output.");
    }
}
