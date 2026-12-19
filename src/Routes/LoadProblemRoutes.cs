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
        app.MapGet("/system/load-problems", (Nexus.Service.Widgets.AppRegistry apps) => Results.Json(
            new LoadProblemsResponse { Problems = Named(LoadProblems.Snapshot(), id => apps.TryGet(id, out var entry) ? entry.Manifest.Name : null) },
            AppJsonContext.Default.LoadProblemsResponse));

        app.MapDelete("/system/load-problems/{id}", (string id) =>
        {
            LoadProblems.Dismiss(id);
            return Results.Ok(ApiResponse.Ok());
        });
    }

    /// <summary>Copies of <paramref name="problems"/> with each app's current name; the listed problems are shared and never changed.</summary>
    internal static List<LoadProblem> Named(List<LoadProblem> problems, Func<string, string?> nameOf) =>
        problems.Select(p => p.AppId is null ? p : new LoadProblem
        {
            Id = p.Id,
            File = p.File,
            Sections = p.Sections,
            KeptPath = p.KeptPath,
            At = p.At,
            AppId = p.AppId,
            Restored = p.Restored,
            AppName = nameOf(p.AppId) is { Length: > 0 } name ? name : null,
        }).ToList();
}
