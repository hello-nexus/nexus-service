using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Models;
using Nexus.Service.Models.Devices;
using Nexus.Service.Serialization;
using Nexus.Service.Auth;

namespace Nexus.Service.Routes;

public static partial class DevicesRoutes
{
    /// <summary>
    /// Host-kept DPI stages of mice that refuse the stage properties (Corsair Dark Core RGB Pro and Pro SE).
    /// A mouse that keeps its own stages answers 200 with <c>editable: false</c>.
    /// </summary>
    private static void MapOpenRgbDpiStageEndpoints(WebApplication app)
    {
        app.MapGet("/devices/openrgb/{deviceId}/dpi-stages", async (string deviceId, MouseDpiStageService dpi, CancellationToken ct) =>
            DpiResult(deviceId, await dpi.GetAsync(deviceId, ct).ConfigureAwait(false))).SupportView();

        app.MapPut("/devices/openrgb/{deviceId}/dpi-stages", async (string deviceId, SetDpiStagesBody body, MouseDpiStageService dpi,
            Nexus.Service.Sockets.MultiplexHub hub, CancellationToken ct) =>
        {
            var parsed = ParseStages(body);
            if (parsed.Error is not null)
            {
                return Results.Json(ApiResponse.Fail(parsed.Error), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            var result = await dpi.SetAsync(deviceId, parsed.Stages, ct).ConfigureAwait(false);
            if (result.Outcome == MouseDpiOutcome.Ok)
            {
                Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            }
            return DpiResult(deviceId, result);
        }).SupportChange();

        app.MapPost("/devices/openrgb/{deviceId}/dpi-stages/reset", async (string deviceId, MouseDpiStageService dpi,
            Nexus.Service.Sockets.MultiplexHub hub, CancellationToken ct) =>
        {
            var result = await dpi.SetAsync(deviceId, null, ct).ConfigureAwait(false);
            if (result.Outcome == MouseDpiOutcome.Ok)
            {
                Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            }
            return DpiResult(deviceId, result);
        }).SupportChange();
    }

    internal static (IReadOnlyList<DpiStage>? Stages, string? Error) ParseStages(SetDpiStagesBody? body)
    {
        if (body?.Stages is not { } dtos)
        {
            return (null, "stages is required");
        }
        var list = new List<DpiStage>(dtos.Count);
        for (var i = 0; i < dtos.Count; i++)
        {
            if (dtos[i] is null)
            {
                return (null, $"stage {i + 1}: stage is required");
            }
            if (!DpiStage.TryParseColor(dtos[i].Color, out var r, out var g, out var b))
            {
                return (null, $"stage {i + 1}: color must be #rrggbb");
            }
            list.Add(new DpiStage(dtos[i].Dpi, r, g, b));
        }
        return (list, null);
    }

    private static IResult DpiResult(string deviceId, MouseDpiResult result)
    {
        switch (result.Outcome)
        {
            case MouseDpiOutcome.Ok:
                return Results.Json(DpiResponse(deviceId, result.State!), AppJsonContext.Default.DpiStagesResponse);
            case MouseDpiOutcome.NotFound:
                return Results.Json(ApiResponse.Fail(result.Message!), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status404NotFound);
            case MouseDpiOutcome.NotEditable:
                return Results.Json(ApiResponse.Fail(result.Message!), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);
            case MouseDpiOutcome.Invalid:
                return Results.Json(ApiResponse.Fail(result.Message!), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            default:
                return Results.Json(ApiResponse.Fail(result.Message!), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static DpiStagesResponse DpiResponse(string deviceId, MouseDpiState state)
    {
        var info = state.Info;
        var response = new DpiStagesResponse
        {
            DeviceId = deviceId,
            Editable = info.Needed,
            MinDpi = info.MinDpi,
            MaxDpi = info.MaxDpi,
            StepDpi = info.StepDpi,
            MaxStages = info.MaxStages,
            CurrentStage = info.CurrentStage,
            Custom = state.Custom,
            Applied = state.Applied,
        };
        if (info.Needed)
        {
            response.Stages = ToDtos(state.Stages);
            response.Defaults = ToDtos(info.Defaults);
        }
        else
        {
            response.OwnStages = ToDtos(info.OwnStages);
        }
        return response;
    }

    private static List<DpiStageDto> ToDtos(IReadOnlyList<DpiStage> stages)
    {
        var list = new List<DpiStageDto>(stages.Count);
        foreach (var s in stages)
        {
            list.Add(new DpiStageDto { Dpi = s.Dpi, Color = s.ColorHex });
        }
        return list;
    }
}
