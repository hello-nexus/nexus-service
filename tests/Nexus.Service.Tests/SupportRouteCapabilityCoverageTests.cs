using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests;

/// <summary>
/// Enumerates every registered endpoint in the real Nexus application and
/// enforces the Remote Assist route-classification invariants:
///   1. Every route has exactly one SupportCapabilityAccess marker (no missing, no duplicates).
///   2. Every RequireAdminAccess route is Never.
///   3. Every LocalhostOnlyAccess route is Never, except the exact two diagnostics export routes (decision 7).
///   4. Binding owner decisions (process list Never, diagnostics exports View, firmware/cloud/power/shell/files Never).
/// </summary>
public sealed class SupportRouteCapabilityCoverageTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public SupportRouteCapabilityCoverageTests(NexusAppFactory factory) => _factory = factory;

    [Fact]
    public void Every_registered_endpoint_has_exactly_one_support_capability_class()
    {
        var dataSource = _factory.Services.GetRequiredService<EndpointDataSource>();
        var routeEndpoints = dataSource.Endpoints.OfType<RouteEndpoint>().ToList();

        Assert.NotEmpty(routeEndpoints);

        var missing = new List<string>();
        var duplicates = new List<string>();
        var adminViolations = new List<string>();
        var localhostViolations = new List<string>();

        foreach (var ep in routeEndpoints)
        {
            var label = FormatEndpoint(ep);
            var markers = ep.Metadata.GetOrderedMetadata<SupportCapabilityAccess>();

            if (markers.Count == 0)
            {
                missing.Add(label);
                continue;
            }
            if (markers.Count > 1)
            {
                duplicates.Add($"{label} ({markers.Count} markers)");
                continue;
            }

            var cap = markers[0].Capability;
            if (ep.Metadata.GetMetadata<RequireAdminAccess>() is not null && cap != SupportCapability.Never)
            {
                adminViolations.Add($"{label} is RequireAdmin but marked {cap}");
            }

            if (ep.Metadata.GetMetadata<LocalhostOnlyAccess>() is not null && cap != SupportCapability.Never)
            {
                var pattern = "/" + (ep.RoutePattern.RawText ?? string.Empty).TrimStart('/');
                var isAllowedExport =
                    string.Equals(pattern, SupportAuthPolicy.SupportBundlePath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pattern, SupportAuthPolicy.DiagnosticsReportPath, StringComparison.OrdinalIgnoreCase);
                if (!isAllowedExport)
                {
                    localhostViolations.Add($"{label} is LocalhostOnly but marked {cap}");
                }
            }
        }

        Assert.True(missing.Count == 0, $"Unclassified endpoints ({missing.Count}):\n" + string.Join("\n", missing));
        Assert.True(duplicates.Count == 0, $"Duplicate capability markers ({duplicates.Count}):\n" + string.Join("\n", duplicates));
        Assert.True(adminViolations.Count == 0, $"RequireAdmin violations:\n" + string.Join("\n", adminViolations));
        Assert.True(localhostViolations.Count == 0, $"LocalhostOnly violations:\n" + string.Join("\n", localhostViolations));
    }

    [Fact]
    public void Owner_decisions_are_honored_in_registered_route_classes()
    {
        var dataSource = _factory.Services.GetRequiredService<EndpointDataSource>();
        var routeEndpoints = dataSource.Endpoints.OfType<RouteEndpoint>().ToList();

        // Decision 7: diagnostics bundle and PDF report are View.
        AssertRouteClass(routeEndpoints, "GET", "/diagnostics/support-bundle/download", SupportCapability.View);
        AssertRouteClass(routeEndpoints, "GET", "/diagnostics/report.pdf", SupportCapability.View);

        // Decision 10: no process list in View.
        AssertRouteClass(routeEndpoints, "GET", "/monitoring/process-info", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "POST", "/monitoring/process-kill", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "POST", "/monitoring/process-open-location", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "GET", "/monitoring/history/apps", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "GET", "/monitoring/process-icon", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "GET", "/diagnostics/temperatures/apps", SupportCapability.Never);

        // Never invariants: firmware, files, shell/input, credentials, cloud, power, updates, installs.
        AssertRouteClass(routeEndpoints, "GET", "/pair", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "POST", "/system/power/shutdown", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "POST", "/system/input/keys", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "POST", "/system/open-path", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "POST", "/devices/firmware/flash", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "POST", "/service/stop", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "GET", "/update/status", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "POST", "/apps-api/install", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "GET", "/apps-api/installed", SupportCapability.View);

        // Decision 6: Change covers lighting, cooling, displays/panel layout, device settings, profiles.
        AssertRouteClass(routeEndpoints, "POST", "/cooling/curves/set", SupportCapability.Change);
        AssertRouteClass(routeEndpoints, "POST", "/lighting/global-brightness", SupportCapability.Change);
        AssertRouteClass(routeEndpoints, "POST", "/displays/{id}/brightness", SupportCapability.Change);
        AssertRouteClass(routeEndpoints, "POST", "/devices/settings/{deviceId}/{field}", SupportCapability.Change);
        AssertRouteClass(routeEndpoints, "POST", "/profiles/{id}/switch", SupportCapability.Change);
        AssertRouteClass(routeEndpoints, "DELETE", "/profiles/{id}", SupportCapability.Never);
    }

    private static void AssertRouteClass(
        List<RouteEndpoint> endpoints,
        string method,
        string path,
        SupportCapability expected)
    {
        var match = endpoints.FirstOrDefault(ep =>
        {
            var raw = "/" + (ep.RoutePattern.RawText ?? string.Empty).TrimStart('/');
            if (!string.Equals(raw, path, StringComparison.OrdinalIgnoreCase))
                return false;
            var methods = ep.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            return methods is null || methods.Contains(method, StringComparer.OrdinalIgnoreCase);
        });

        Assert.NotNull(match);
        var marker = match!.Metadata.GetMetadata<SupportCapabilityAccess>();
        Assert.NotNull(marker);
        Assert.Equal(expected, marker!.Capability);
    }

    private static string FormatEndpoint(RouteEndpoint ep)
    {
        var methods = ep.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        var methodStr = methods is { Count: > 0 } ? string.Join(",", methods) : "ANY";
        return $"{methodStr} /{ep.RoutePattern.RawText?.TrimStart('/')}";
    }
}
