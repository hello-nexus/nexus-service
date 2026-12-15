using Microsoft.AspNetCore.Http;
using Nexus.Service.Models;
using Nexus.Service.Serialization;
using System.Threading;
using Nexus.Service.Devices;
using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Models.Devices;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Auth;

namespace Nexus.Service.Routes;

public static partial class DevicesRoutes
{
    private static void MapDeviceSettingsEndpoints(WebApplication app)
    {
        app.MapGet("/devices/cnvs", (IDeviceProvider d) => d.GetCnvs()).SupportView();
        app.MapPost("/devices/cnvs", (SetCnvsSettingsBody body, IDeviceProvider d) => d.SetCnvs(body)).SupportChange();

        // The adapter registry the MCP tools use, for the Deck's device setting key: present devices with each
        // field's type, range, options and current value. No AI consent filter; this is the dashboard's own view.
        app.MapGet("/devices/settings", async (DeviceSettingsService settings, CancellationToken ct) =>
            Results.Json(await settings.ListAsync(null, ct), AppJsonContext.Default.McpDeviceSettingsListResult)).SupportView();

        app.MapPost("/devices/settings/{deviceId}/{field}", async (
            string deviceId, string field, DeviceSettingWriteRequest body, DeviceSettingsService settings, CancellationToken ct) =>
        {
            var (target, failure, error) = await settings.ResolveAsync(deviceId, ct);
            if (target is null)
            {
                return DeviceFail(
                    failure == DeviceSettingsService.ResolveFailure.Unavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound,
                    error!);
            }

            var spec = DeviceSettingsService.FindField(target.Device, field);
            if (spec is null)
            {
                return DeviceFail(StatusCodes.Status404NotFound, $"'{target.Device.Name}' has no setting '{field}'.");
            }

            var canonical = DeviceSettingsService.Canonicalize(spec, body.Value, out var problem);
            if (canonical is null)
            {
                return DeviceFail(StatusCodes.Status400BadRequest, problem);
            }

            var applyError = await settings.ApplyAsync(target, spec.Name, canonical, ct);
            return applyError is null
                ? Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse)
                : DeviceFail(StatusCodes.Status502BadGateway, applyError);
        }).SupportChange();
    }
}
