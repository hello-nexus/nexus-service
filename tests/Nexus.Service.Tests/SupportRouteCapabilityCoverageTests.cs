using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
///   4. Binding owner decisions and security-review deny list are honored.
///   5. No MapGroup calls SupportView/SupportChange/SupportNever.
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
        AssertRouteClass(routeEndpoints, "GET", "/monitoring/events", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "GET", "/conflicts", SupportCapability.Never);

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

        // Decision 6: Change covers lighting, cooling within floors, displays, profiles.
        AssertRouteClass(routeEndpoints, "POST", "/cooling/curves/set", SupportCapability.Change);
        AssertRouteClass(routeEndpoints, "POST", "/lighting/global-brightness", SupportCapability.Change);
        AssertRouteClass(routeEndpoints, "POST", "/displays/{id}/brightness", SupportCapability.Change);
        AssertRouteClass(routeEndpoints, "POST", "/profiles/{id}/switch", SupportCapability.Change);
        AssertRouteClass(routeEndpoints, "DELETE", "/profiles/{id}", SupportCapability.Never);
        AssertRouteClass(routeEndpoints, "POST", "/devices/settings/{deviceId}/{field}", SupportCapability.Never);
    }

    [Fact]
    public void No_view_or_change_route_appears_in_security_review_deny_list()
    {
        var dataSource = _factory.Services.GetRequiredService<EndpointDataSource>();
        var routeEndpoints = dataSource.Endpoints.OfType<RouteEndpoint>().ToList();

        // Derived from security review C1-C3, H1-H3, L2 and Step 7 sweep categories:
        // Deck action/macro injection, preferences/updates/auto-kill/auto-launch,
        // process/path/IP/macro leaks, cooling safety floor bypasses and MCU/EEPROM writes,
        // cloud account state, file uploads, keyboard firmware lighting, device restarts, volume.
        var denyList = new (string Method, string Path)[]
        {
            // C1 + C2: Deck layout injection + preferences/update/auto-kill/auto-launch
            ("POST", "/preferences"),
            ("GET", "/preferences"),
            ("POST", "/dashboard/presets/seed"),
            ("GET", "/dashboard/presets"),
            ("POST", "/dashboard/presets"),
            ("PUT", "/dashboard/presets/{presetId}"),
            ("DELETE", "/dashboard/presets/{presetId}"),
            ("POST", "/dashboard/presets/{presetId}/activate"),
            ("POST", "/panel/devices/{id}"),
            ("GET", "/panel/devices"),
            ("GET", "/panel/devices/{id}"),
            ("GET", "/panel/devices/{id}/presets"),
            ("POST", "/panel/devices/{id}/presets"),
            ("PUT", "/panel/devices/{id}/presets/{presetId}"),
            ("DELETE", "/panel/devices/{id}/presets/{presetId}"),
            ("POST", "/panel/devices/{id}/presets/{presetId}/activate"),
            ("PUT", "/panel/devices/{id}/presets/{presetId}/apps"),

            // C3: Process names + executable paths in events
            ("GET", "/monitoring/events"),
            ("POST", "/monitoring/events"),
            ("DELETE", "/monitoring/events/{id:long}"),

            // H1: Cooling floor bypasses + MCU/EEPROM firmware writes
            ("POST", "/cooling/guard/config"),
            ("POST", "/cooling/guard/restore"),
            ("PUT", "/devices/qseries/control-mode"),
            ("PUT", "/devices/qseries/turbo"),
            ("PUT", "/devices/qseries/firmware-animation"),
            ("PUT", "/devices/qseries/firmware-curve"),
            ("PUT", "/devices/np50/firmware-defaults"),
            ("PUT", "/devices/np50/firmware-animation"),
            ("PUT", "/devices/np50/cooling-mode"),
            ("PUT", "/devices/np50/firmware-control"),
            ("PUT", "/devices/smarthub/fw-setting"),
            ("PUT", "/devices/minihub/cooling-mode"),
            ("PUT", "/devices/asiahorse-umbra/fan"),
            ("PUT", "/devices/asiahorse-umbra/ports/{index:int}"),
            ("POST", "/devices/asiahorse-umbra/auto-detect"),
            ("PUT", "/devices/asiahorse-umbra/boot"),
            ("PUT", "/devices/nollie/{id}/standalone"),
            ("PUT", "/devices/nzxt-kraken/firmware-lighting"),

            // H2: Cloud account mutation, file upload, keeb firmware lighting & layers
            ("GET", "/system/report"),
            ("PUT", "/system/report"),
            ("PUT", "/system/preview"),
            ("POST", "/devices/settings/{deviceId}/{field}"),
            ("GET", "/keeb/state"),
            ("POST", "/devices/lighting-devices/save-to-device"),
            ("GET", "/tryx/cloud/catalog"),
            ("GET", "/tryx/cloud/cover/{id:int}"),

            // H3: User paths, LAN IPs, conflict PIDs, app process bindings, OBS host
            ("GET", "/devices/openrgb/manual-devices"),
            ("GET", "/diagnostics/incidents"),
            ("GET", "/conflicts"),
            ("GET", "/conflicts/autostart"),
            ("POST", "/conflicts/whitelist"),
            ("GET", "/system/load-problems"),
            ("DELETE", "/system/load-problems/{id}"),
            ("GET", "/defaults/snapshot"),
            ("GET", "/devices/lighting-devices/layout-presets"),
            ("PUT", "/devices/lighting-devices/layout-presets/{id}/apps"),

            // L2 + device restarts
            ("POST", "/panel/devices/{id}/reset"),
            ("POST", "/devices/logitech-speaker/volume"),
            ("POST", "/devices/lianli-flex/restart-lcd"),

            // Review 2: auto-shutdown config, custom shader list, ServiceToken-gated display routes
            ("POST", "/astral/settings"),
            ("GET", "/lighting/custom-effects"),
            ("GET", "/displays/assignments"),
            ("POST", "/displays/{id}/panel"),
            ("DELETE", "/displays/{id}/panel"),
            ("POST", "/displays/{id}/rotation"),
            ("POST", "/displays/touch-routing"),

            // Write-side profile safety: full profile reset, keeb game-mode, panel allocation
            ("POST", "/profiles/{id}/reset"),
            ("POST", "/keeb/game-mode"),
            ("POST", "/panel/devices"),
        };

        var violations = new List<string>();
        foreach (var (method, path) in denyList)
        {
            var match = FindEndpoint(routeEndpoints, method, path);
            if (match is null)
            {
                violations.Add($"Deny-list route not found in app: {method} {path}");
                continue;
            }
            var cap = match.Metadata.GetMetadata<SupportCapabilityAccess>()?.Capability;
            if (cap != SupportCapability.Never)
            {
                violations.Add($"{method} {path} is {cap}, expected Never");
            }
        }

        Assert.True(violations.Count == 0, "Deny-list violations:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void No_MapGroup_in_source_attaches_support_capability_markers()
    {
        var repoRoot = FindRepoRoot();
        var srcDir = Path.Combine(repoRoot, "src");
        var pattern = new Regex(@"MapGroup\s*\([^;]*\.(SupportView|SupportChange|SupportNever)\s*\(", RegexOptions.Singleline);

        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            if (pattern.IsMatch(text))
            {
                violations.Add(Path.GetRelativePath(repoRoot, file));
            }
        }

        Assert.True(violations.Count == 0, "MapGroup must not attach support capability markers: " + string.Join(", ", violations));
    }

    private static void AssertRouteClass(
        List<RouteEndpoint> endpoints,
        string method,
        string path,
        SupportCapability expected)
    {
        var match = FindEndpoint(endpoints, method, path);
        Assert.NotNull(match);
        var marker = match!.Metadata.GetMetadata<SupportCapabilityAccess>();
        Assert.NotNull(marker);
        Assert.Equal(expected, marker!.Capability);
    }

    private static RouteEndpoint? FindEndpoint(List<RouteEndpoint> endpoints, string method, string path)
        => endpoints.FirstOrDefault(ep =>
        {
            var raw = "/" + (ep.RoutePattern.RawText ?? string.Empty).TrimStart('/');
            if (!string.Equals(raw, path, StringComparison.OrdinalIgnoreCase))
                return false;
            var methods = ep.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            return methods is null || methods.Contains(method, StringComparer.OrdinalIgnoreCase);
        });

    private static string FormatEndpoint(RouteEndpoint ep)
    {
        var methods = ep.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        var methodStr = methods is { Count: > 0 } ? string.Join(",", methods) : "ANY";
        return $"{methodStr} /{ep.RoutePattern.RawText?.TrimStart('/')}";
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
}
