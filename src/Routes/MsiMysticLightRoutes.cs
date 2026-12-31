using System;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Lighting;
using Nexus.Service.Models;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

public static partial class DevicesRoutes
{
    private static void MapMsiMysticLightEndpoints(WebApplication app)
    {
        app.MapGet("/devices/msi-mystic-light/lighting", (MsiMysticLightService service) =>
            Results.Json(service.GetState(), AppJsonContext.Default.MsiMysticLightLightingResponse));

        app.MapPut("/devices/msi-mystic-light/lighting", async (
            MsiMysticLightLightingRequest body,
            MsiMysticLightService service,
            CancellationToken ct) =>
        {
            var (response, error) = await service.ApplyUpdateAsync(body, ct).ConfigureAwait(false);
            if (error is not null)
            {
                return Results.Json(
                    ApiResponse.Fail(error),
                    AppJsonContext.Default.ApiResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }
            return Results.Json(response!, AppJsonContext.Default.MsiMysticLightLightingResponse);
        });
    }
}

public sealed class MsiMysticLightEffectInfoDto
{
    public string Id { get; set; } = "";
    public int Colors { get; set; }
    public bool HasSpeed { get; set; }
    public bool HasBrightness { get; set; }
    public bool HasRainbow { get; set; }
    public bool HasDirection { get; set; }
}

public sealed class MsiMysticLightLightingResponse
{
    public bool Connected { get; set; }
    public bool NexusControl { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Effect { get; set; }
    public string[] Colors { get; set; } = Array.Empty<string>();
    public int Speed { get; set; }
    public int Brightness { get; set; }
    public bool Rainbow { get; set; }
    public int Direction { get; set; }
    public MsiMysticLightEffectInfoDto[] Effects { get; set; } = Array.Empty<MsiMysticLightEffectInfoDto>();
}

public sealed class MsiMysticLightLightingRequest
{
    public string? Effect { get; set; }
    public string[]? Colors { get; set; }
    public int? Speed { get; set; }
    public int? Brightness { get; set; }
    public bool? Rainbow { get; set; }
    public int? Direction { get; set; }
}
