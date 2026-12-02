using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Models;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;

namespace Nexus.Service.Routes;

/// <summary>Developer mode, the migration status of moved apps, and capability approval for apps that are not first party.</summary>
public static class AppSourceRoutes
{
    public static void MapAppSourceEndpoints(this WebApplication app)
    {
        app.MapGet("/apps-api/developer-mode", (AppSourceMigration migration) =>
            Results.Json(migration.Status(), AppJsonContext.Default.AppSourceStatus));

        app.MapPut("/apps-api/developer-mode",
            (AppDeveloperModeRequest body, AppSourceMigration migration, IConfigStore store, AppRegistry registry, MultiplexHub hub) =>
        {
            store.Update(s => s.DeveloperMode = body.Enabled);
            registry.Refresh();
            PanelTopics.BroadcastAppsChanged(hub);
            return Results.Json(migration.Status(), AppJsonContext.Default.AppSourceStatus);
        });

        app.MapPost("/apps-api/sources/dismiss-notice", (AppSourceMigration migration, IConfigStore store) =>
        {
            store.Update(s => s.AppSources.NoticeDismissed = true);
            return Results.Json(migration.Status(), AppJsonContext.Default.AppSourceStatus);
        });

        app.MapGet("/apps-api/consent", (AppRegistry registry, AppSideLoadConsent consent) =>
        {
            var response = new AppConsentListResponse();
            foreach (var entry in registry.All().Where(e => !e.FirstParty).OrderBy(e => e.Manifest.Name, System.StringComparer.OrdinalIgnoreCase))
            {
                var missing = consent.Missing(entry);
                response.Apps.Add(new AppConsentItem
                {
                    Id = entry.Id,
                    Name = entry.Manifest.Name,
                    Version = entry.Manifest.Version,
                    Origin = AppRoutes.OriginName(entry.Origin),
                    Requested = AppSideLoadConsent.Requested(entry),
                    Missing = missing,
                    Pending = missing.Count > 0,
                });
            }
            return Results.Json(response, AppJsonContext.Default.AppConsentListResponse);
        });

        app.MapPost("/apps-api/consent/{id}",
            (string id, AppConsentApproveRequest body, AppRegistry registry, AppSideLoadConsent consent, MultiplexHub hub) =>
        {
            if (!AppIds.IsValid(id) || !registry.TryGet(id, out var entry) || entry.FirstParty)
            {
                return Results.Json(ApiResponse.Fail("app not found"), AppJsonContext.Default.ApiResponse, statusCode: 404);
            }
            if (!consent.Approve(entry, body.ApprovedCapabilities))
            {
                return Results.Json(ApiResponse.Fail("approval must cover every requested capability"), AppJsonContext.Default.ApiResponse, statusCode: 400);
            }
            PanelTopics.BroadcastAppsChanged(hub);
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        });
    }
}
