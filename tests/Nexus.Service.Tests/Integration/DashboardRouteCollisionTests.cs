using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// A window opened or reloaded on a dashboard page loads it without a token, so an API GET on the
/// same path answers 401 instead of the page. data/dashboard-routes.json is nexus-web's
/// src/app/dashboardRoutes.json (npm run export:dashboard-routes).
/// </summary>
public sealed class DashboardRouteCollisionTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public DashboardRouteCollisionTests(NexusAppFactory factory) => _factory = factory;

    [Fact]
    public void No_api_get_shares_a_path_with_a_dashboard_page()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "data", "dashboard-routes.json")));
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

    private static bool OwnedByDashboard(RoutePattern pattern, HashSet<string> system, HashSet<string> topLevel)
    {
        var first = Literal(pattern, 0);
        if (first is null)
            return false;
        if (topLevel.Contains(first))
            return true;
        var second = Literal(pattern, 1);
        return string.Equals(first, "system", StringComparison.OrdinalIgnoreCase) && second is not null && system.Contains(second);
    }

    private static string? Literal(RoutePattern pattern, int index) =>
        index < pattern.PathSegments.Count
        && pattern.PathSegments[index].Parts is [RoutePatternLiteralPart literal]
            ? literal.Content
            : null;

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Nexus.Service.csproj")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Nexus.Service.csproj not found above the test output.");
    }
}
