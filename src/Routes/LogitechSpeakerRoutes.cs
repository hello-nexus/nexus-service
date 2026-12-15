using System;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Models;
using Nexus.Service.Models.Devices;
using Nexus.Service.Peripherals.LogitechAudio;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

public static partial class DevicesRoutes
{
    // A Logitech speaker's acoustics (G560): G HUB's Acoustics and Surround sound pages.
    // Every change answers with the state after it, so the page redraws from what the
    // speaker effect really holds.
    private static void MapLogitechSpeakerEndpoints(WebApplication app)
    {
        app.MapGet("/devices/logitech-speaker", (IServiceProvider sp) =>
            Results.Json(Speaker(sp)?.GetState() ?? new LogitechSpeakerStateDto(), AppJsonContext.Default.LogitechSpeakerStateDto)).SupportView();

        app.MapPost("/devices/logitech-speaker/eq", (LogitechSpeakerEqRequest body, IServiceProvider sp) =>
            SpeakerChange(sp, s => s.SetEq(body.Enabled, body.Bands, body.Preset))).SupportChange();

        app.MapPost("/devices/logitech-speaker/surround", (LogitechSpeakerSurroundRequest body, IServiceProvider sp) =>
            SpeakerChange(sp, s => s.SetSurround(body.Enabled, body.Room))).SupportChange();

        app.MapPost("/devices/logitech-speaker/channel", (LogitechSpeakerChannelRequest body, IServiceProvider sp) =>
            SpeakerChange(sp, s => body.Channel is not null && body.Gain is null ? SpeakerStatus.Invalid : s.SetChannelGain(body.Channel, body.Gain ?? 1))).SupportChange();

        app.MapPost("/devices/logitech-speaker/volume", (LogitechSpeakerLevelRequest body, IServiceProvider sp) =>
            SpeakerChange(sp, s => body.Level is { } level ? s.SetVolume(level) : SpeakerStatus.Invalid)).SupportChange();

        app.MapPost("/devices/logitech-speaker/subwoofer", (LogitechSpeakerLevelRequest body, IServiceProvider sp) =>
            SpeakerChange(sp, s => body.Level is { } level && float.IsFinite(level) ? s.SetSubwoofer((int)Math.Round(level)) : SpeakerStatus.Invalid)).SupportChange();

        app.MapPost("/devices/logitech-speaker/presets", (LogitechSpeakerPresetRequest body, IServiceProvider sp) =>
            SpeakerChange(sp, s => body.Name is { } name && body.Bands is { } bands ? s.SavePreset(name, bands) : SpeakerStatus.Invalid)).SupportChange();

        app.MapDelete("/devices/logitech-speaker/presets/{name}", (string name, IServiceProvider sp) =>
            SpeakerChange(sp, s => s.DeletePreset(name))).SupportChange();

        app.MapGet("/devices/logitech-speaker/presets/{name}/export", (string name, IServiceProvider sp) =>
        {
            if (Speaker(sp) is not { } speaker)
            {
                return SpeakerError("no Logitech speaker support on this platform", StatusCodes.Status404NotFound);
            }
            var preset = speaker.GetState().Presets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (preset is null)
            {
                return SpeakerError("no such speaker or preset", StatusCodes.Status404NotFound);
            }
            var payload = new LogitechEqPreset { Name = preset.Name, Bands = new System.Collections.Generic.List<float>(preset.Bands) };
            var bytes = PresetPackage.WriteSpeakerEq(payload);
            var fileName = PresetPackage.SafeExportFileName(preset.Name) + ".nexus-preset";
            return Results.File(bytes, "application/zip", fileName);
        }).LocalhostOnly().SupportNever();

        app.MapPost("/devices/logitech-speaker/presets/import", async (HttpContext ctx, IServiceProvider sp) =>
        {
            if (Speaker(sp) is not { } speaker)
            {
                return SpeakerError("no Logitech speaker support on this platform", StatusCodes.Status404NotFound);
            }
            using var body = await PresetPackage.ReadRequestBodyAsync(ctx);
            if (body is null)
            {
                return SpeakerError(PresetPackageError.InvalidFile, StatusCodes.Status400BadRequest);
            }
            var read = PresetPackage.Read(body, PresetPackageKind.LogitechSpeaker);
            if (!read.Ok)
            {
                return SpeakerError(read.ErrorCode!, StatusCodes.Status400BadRequest);
            }
            var eq = read.Manifest!.SpeakerEq!;
            if (eq.Bands.Count != LogitechSpeakerProtocol.BandCount)
            {
                return SpeakerError(PresetPackageError.InvalidFile, StatusCodes.Status400BadRequest);
            }
            var state = speaker.GetState();
            var uniqueName = PresetPackage.DedupeName(read.Manifest.Name, state.Presets.Select(p => p.Name), maxLength: 20);
            var saved = speaker.SavePreset(uniqueName, eq.Bands);
            if (!saved.Ok)
            {
                return Failure(saved.Status);
            }
            speaker.SetEq(true, null, uniqueName);
            return Results.Json(speaker.GetState(), AppJsonContext.Default.LogitechSpeakerStateDto);
        }).LocalhostOnly().SupportNever();

        app.MapPost("/devices/logitech-speaker/test", (LogitechSpeakerTestRequest body, IServiceProvider sp) =>
        {
            if (Speaker(sp) is not { } speaker)
            {
                return SpeakerError("no Logitech speaker support on this platform", StatusCodes.Status404NotFound);
            }
            var result = body.Channel is { } channel ? speaker.TestChannel(channel) : SpeakerStatus.Invalid;
            return result.Ok
                ? Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse)
                : Failure(result.Status);
        }).SupportNever();
    }

    // The speaker service runs on Windows only.
    private static LogitechSpeakerService? Speaker(IServiceProvider sp) => sp.GetService<LogitechSpeakerService>();

    private static IResult SpeakerChange(IServiceProvider sp, Func<LogitechSpeakerService, SpeakerResult> change)
    {
        if (Speaker(sp) is not { } speaker)
        {
            return SpeakerError("no Logitech speaker support on this platform", StatusCodes.Status404NotFound);
        }
        var result = change(speaker);
        return result.Ok ? Results.Json(speaker.GetState(), AppJsonContext.Default.LogitechSpeakerStateDto) : Failure(result.Status);
    }

    private static IResult Failure(SpeakerStatus status) => status switch
    {
        SpeakerStatus.Invalid => SpeakerError("the request is not valid for the speaker", StatusCodes.Status400BadRequest),
        SpeakerStatus.NotFound => SpeakerError("no such speaker or preset", StatusCodes.Status404NotFound),
        _ => SpeakerError("the speaker did not take the change", StatusCodes.Status409Conflict),
    };

    private static IResult SpeakerError(string message, int status) =>
        Results.Json(ApiResponse.Fail(message), AppJsonContext.Default.ApiResponse, statusCode: status);
}
