using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Models;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Auth;

namespace Nexus.Service.Routes;

/// <summary>Files that did not load in full (see <see cref="LoadProblems"/>), listed so the dashboard can tell the user what was reset and where the original is.</summary>
public static class LoadProblemRoutes
{
    public static void MapLoadProblemEndpoints(this WebApplication app)
    {
        app.MapGet("/system/load-problems", () => Results.Json(
            new LoadProblemsResponse { Problems = LoadProblems.Snapshot() },
            AppJsonContext.Default.LoadProblemsResponse)).SupportView();

        app.MapDelete("/system/load-problems/{id}", (string id) =>
        {
            LoadProblems.Dismiss(id);
            return Results.Ok(ApiResponse.Ok());
        }).SupportChange();
    }
}
