using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Media;
using Nexus.Service.Models;
using Nexus.Service.Peripherals.Ryujin;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

public static partial class DevicesRoutes
{
    private static void MapRyujinEndpoints(WebApplication app)
    {
        app.MapGet("/devices/asus-ryujin-extreme/display", (IConfigStore store, RyujinCoolingHub hub, HardwarePresence presence) =>
            Results.Json(BuildRyujinDisplayState(store.Load().Devices.RyujinDisplay, hub.IsConnected, hub.Upload, RyujinDisplayProfile.For(RyujinDisplayProfile.ProductIdInUse(hub, presence)), hub.ReadBackBrightness, hub.ProductId, hub.ReadBackRotation), AppJsonContext.Default.RyujinDisplayStateResponse));

        app.MapPut("/devices/asus-ryujin-extreme/display", (RyujinDisplayRequest body, IConfigStore store, RyujinCoolingHub hub, HardwarePresence presence) =>
        {
            var profile = RyujinDisplayProfile.For(RyujinDisplayProfile.ProductIdInUse(hub, presence));
            if (ValidateRyujinDisplay(body, profile) is { } error)
            {
                return Results.BadRequest(ApiResponse.Fail(error));
            }
            if (body.ScreenMode == RyujinCoolingWorker.ModeImage && store.Load().Devices.RyujinDisplay.MediaSha.Length == 0)
            {
                return Results.BadRequest(ApiResponse.Fail("pick a picture or GIF first"));
            }
            store.Update(s => ApplyRyujinDisplay(s.Devices.RyujinDisplay, body, profile));
            if (body.Brightness is not null)
            {
                hub.NoteBrightnessRequest();
            }
            if (body.Rotation is not null)
            {
                hub.NoteRotationRequest();
            }
            hub.Wake.Release();
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        });

        app.MapPost("/devices/asus-ryujin-extreme/display/media", async (HttpContext ctx, IConfigStore store, RyujinCoolingHub hub) =>
        {
            if (!ctx.Request.HasFormContentType)
            {
                return Results.BadRequest(ApiResponse.Fail("Expected multipart/form-data"));
            }
            if (ctx.Request.ContentLength is > RyujinMediaBodyLimit)
            {
                return Results.Json(ApiResponse.Fail(RyujinTooLargeMessage), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status413PayloadTooLarge);
            }
            if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = RyujinMediaBodyLimit;
            }
            if (RefuseMediaPick(hub) is { } refused)
            {
                return refused;
            }
            // One read for the encode profile and the record of which cooler the pick is for.
            int pid = hub.ProductId;
            if (hub.Upload.State == "uploading" || !RyujinMediaGate.Wait(0))
            {
                return Results.Json(ApiResponse.Fail("A picture or GIF is already being processed"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);
            }
            try
            {
                Microsoft.AspNetCore.Http.IFormCollection form;
                try
                {
                    form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
                }
                catch (Exception ex) when (ex is Microsoft.AspNetCore.Http.BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } or InvalidDataException)
                {
                    return Results.Json(ApiResponse.Fail(RyujinTooLargeMessage), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status413PayloadTooLarge);
                }
                var file = form.Files.FirstOrDefault();
                if (file is null || file.Length == 0)
                {
                    return Results.BadRequest(ApiResponse.Fail("No file provided"));
                }
                if (file.Length > RyujinMediaBodyLimit)
                {
                    return Results.Json(ApiResponse.Fail(RyujinTooLargeMessage), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status413PayloadTooLarge);
                }
                var source = new byte[file.Length];
                await using (var input = file.OpenReadStream())
                {
                    await input.ReadExactlyAsync(source, ctx.RequestAborted);
                }
                var profile = RyujinDisplayProfile.For(pid);
                var encoded = profile.IsS750
                    ? await RyujinGifEncoder.EncodeAsync(source, Path.GetExtension(file.FileName), ctx.RequestAborted)
                    : await RyujinMediaEncoder.EncodeAsync(source, Path.GetExtension(file.FileName), ctx.RequestAborted);
                if (!encoded.Ok)
                {
                    return Results.BadRequest(ApiResponse.Fail(encoded.Error ?? "Conversion failed"));
                }
                var avi = encoded.Media!;
                var sha = Convert.ToHexString(SHA256.HashData(avi));
                var path = RyujinCoolingWorker.MediaPath(profile);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(tmp, avi, ctx.RequestAborted);
                    File.Move(tmp, path, overwrite: true);
                }
                catch (IOException ex)
                {
                    ServiceLog.Warn($"[ryujin-upload] encoded file not saved: {ex.Message}");
                    return Results.Json(ApiResponse.Fail("The stored file is in use; try again in a moment"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);
                }
                ServiceLog.Info(profile.IsS750
                    ? $"[ryujin-upload] picked {file.Length} byte source as a {avi.Length} byte {profile.Width}x{profile.Height} GIF"
                    : $"[ryujin-upload] picked {file.Length} byte source as {encoded.Frames} frame(s), {avi.Length} byte AVI");
                var name = Path.GetFileName(file.FileName);
                if (name.Length > RyujinMediaNameMax)
                {
                    int cut = char.IsHighSurrogate(name[RyujinMediaNameMax - 1]) ? RyujinMediaNameMax - 1 : RyujinMediaNameMax;
                    name = name[..cut];
                }
                // A pick always uploads: UploadedSha and UploadFailedSha are cleared even when the bytes match, so the user can force a re-send.
                store.Update(s =>
                {
                    var d = s.Devices.RyujinDisplay;
                    d.MediaName = name;
                    d.MediaSha = sha;
                    d.MediaPid = pid;
                    d.UploadedSha = "";
                    d.UploadFailedSha = "";
                    if (profile.IsRyujin2)
                    {
                        d.Ryujin2ScreenMode = RyujinCoolingWorker.ModeImage;
                    }
                    else
                    {
                        d.ScreenMode = RyujinCoolingWorker.ModeImage;
                    }
                });
                hub.Upload = RyujinUploadState.Idle;
                hub.Wake.Release();
                return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
            }
            finally
            {
                RyujinMediaGate.Release();
            }
        }).DisableAntiforgery();
    }

    /// <summary>The message the picker maps to its own translated text when no cooler is attached.</summary>
    internal const string NoCoolerCode = "noCooler";

    /// <summary>A pick is encoded for the attached model, so none can be taken without one.</summary>
    internal static IResult? RefuseMediaPick(RyujinCoolingHub hub) =>
        !hub.IsConnected
            ? Results.Json(ApiResponse.Fail(NoCoolerCode), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict)
            : !RyujinDisplayProfile.For(hub.ProductId).HasDisplay
                ? Results.BadRequest(ApiResponse.Fail("this model's screen is not supported"))
                : null;

    private const string ReasonWrongCooler = "wrongCooler";
    private const long RyujinMediaBodyLimit = 50L * 1024 * 1024;
    private const int RyujinMediaNameMax = 120;
    private static readonly string RyujinTooLargeMessage = $"File too large (max {RyujinMediaBodyLimit / 1024 / 1024} MB)";
    private static readonly SemaphoreSlim RyujinMediaGate = new(1, 1);

    internal static RyujinDisplayStateResponse BuildRyujinDisplayState(RyujinDisplaySettings settings, bool connected, RyujinUploadState? upload = null, RyujinDisplayProfile? profile = null, int? readBackBrightness = null, int productId = 0, int? readBackRotation = null) =>
        BuildRyujinDisplayStateCore(settings, connected, EffectiveUpload(settings, upload, connected, productId), profile ?? RyujinDisplayProfile.Extreme, readBackBrightness, readBackRotation);

    private static RyujinUploadState EffectiveUpload(RyujinDisplaySettings settings, RyujinUploadState? upload, bool connected, int productId) =>
        upload is { State: not "idle" } ? upload
        : connected && settings.MediaSha.Length > 0 && RyujinDisplayProfile.MediaPid(settings) != productId ? new RyujinUploadState("failed", 0, 0, "this file was prepared for a different cooler model; pick it again for this cooler", ReasonWrongCooler)
        : settings.MediaSha.Length > 0 && settings.UploadFailedSha == settings.MediaSha ? new RyujinUploadState("failed", 0, 0, "the last upload of this file failed", RyujinCoolingWorker.ReasonFailed)
        : RyujinUploadState.Idle;

    private static RyujinDisplayStateResponse BuildRyujinDisplayStateCore(RyujinDisplaySettings settings, bool connected, RyujinUploadState upload, RyujinDisplayProfile profile, int? readBackBrightness, int? readBackRotation) => new()
    {
        IsConnected = connected,
        Model = profile.Key,
        Brightness = readBackBrightness ?? settings.Brightness,
        Rotation = profile.IsRyujin2 ? (readBackRotation ?? (settings.Rotation == 180 ? 180 : 0)) : settings.Rotation,
        SensorCount = profile.IsRyujin2 ? RyujinMonitorSensors.Ryujin2SlotCount : RyujinMonitorSensors.NormalizeCount(settings.SensorCount),
        Slots = new List<string>(RyujinMonitorSensors.NormalizeSlots(settings.Slots, profile.IsRyujin2 ? RyujinMonitorSensors.Ryujin2SlotCount : RyujinMonitorSensors.MaxCount)),
        AvailableSensors = new List<string>(RyujinMonitorSensors.Available),
        Theme = RyujinWhiteProtocol.NormalizeHwMonitorTheme(settings.HwMonitorTheme),
        ScreenMode = profile.IsRyujin2
            ? (settings.Ryujin2ScreenMode is RyujinCoolingWorker.ModeImage or RyujinCoolingWorker.ModeDefault or RyujinCoolingWorker.ModeMonitor ? settings.Ryujin2ScreenMode : "")
            : settings.ScreenMode == RyujinCoolingWorker.ModeImage ? RyujinCoolingWorker.ModeImage : profile.HasHardwareMonitor ? RyujinCoolingWorker.ModeMonitor : RyujinCoolingWorker.ModeDefault,
        MediaName = settings.MediaName,
        MediaHeld = settings.MediaSha.Length > 0 && settings.MediaSha == settings.UploadedSha,
        UploadState = upload.State,
        UploadSent = upload.Sent,
        UploadTotal = upload.Total,
        UploadMessage = upload.Message,
        UploadReason = upload.Reason,
    };

    internal static string? ValidateRyujinDisplay(RyujinDisplayRequest body, RyujinDisplayProfile? profile = null)
    {
        profile ??= RyujinDisplayProfile.Extreme;
        if (!profile.HasDisplay)
        {
            return "this model's screen is not supported";
        }
        if (profile.IsWhite)
        {
            if (body.Rotation is not null || body.SensorCount is not null || body.Slots is not null || body.Theme is not null)
            {
                return "this model's screen has no rotation or sensor readings to set";
            }
            if (body.ScreenMode is { } whiteMode && whiteMode is not (RyujinCoolingWorker.ModeDefault or RyujinCoolingWorker.ModeImage))
            {
                return "screenMode must be default or image";
            }
            if (body.Brightness is int wb && (wb < RyujinMonitorProtocol.MinBrightness || wb > RyujinMonitorProtocol.MaxBrightness))
            {
                return $"brightness must be {RyujinMonitorProtocol.MinBrightness} to {RyujinMonitorProtocol.MaxBrightness}";
            }
            return null;
        }
        if (profile.IsRyujin2)
        {
            if (body.Brightness is not null)
            {
                return "this model's brightness is not supported";
            }
            if (body.SensorCount is not null)
            {
                return "this model always shows 4 sensors";
            }
            if (body.Rotation is int r2 && r2 is not (0 or 180))
            {
                return "rotation must be 0 or 180";
            }
            if (body.ScreenMode is { } m2 && m2 is not (RyujinCoolingWorker.ModeDefault or RyujinCoolingWorker.ModeImage or RyujinCoolingWorker.ModeMonitor))
            {
                return "screenMode must be default, image, or monitor";
            }
            if (body.Theme is int theme && (theme < RyujinWhiteProtocol.HwMonitorThemeMin || theme > RyujinWhiteProtocol.HwMonitorThemeMax))
            {
                return $"theme must be {RyujinWhiteProtocol.HwMonitorThemeMin} to {RyujinWhiteProtocol.HwMonitorThemeMax}";
            }
            if (body.Slots is { } slots2)
            {
                if (slots2.Count != RyujinMonitorSensors.Ryujin2SlotCount)
                {
                    return $"slots must list {RyujinMonitorSensors.Ryujin2SlotCount} sensors";
                }
                foreach (var id in slots2)
                {
                    if (!RyujinMonitorSensors.IsValid(id))
                    {
                        return $"unknown sensor: {id}";
                    }
                }
            }
            return null;
        }
        if (body.Theme is not null)
        {
            return "this model has no hardware-monitor theme setting";
        }
        if (body.Brightness is int brightness && (brightness < RyujinMonitorProtocol.MinBrightness || brightness > RyujinMonitorProtocol.MaxBrightness))
        {
            return $"brightness must be {RyujinMonitorProtocol.MinBrightness} to {RyujinMonitorProtocol.MaxBrightness}";
        }
        if (body.Rotation is int rotation && rotation is not (0 or 90))
        {
            return "rotation must be 0 or 90";
        }
        if (body.ScreenMode is { } mode && mode is not (RyujinCoolingWorker.ModeMonitor or RyujinCoolingWorker.ModeImage))
        {
            return "screenMode must be monitor or image";
        }
        if (body.SensorCount is int count && count is not (RyujinMonitorSensors.MinCount or RyujinMonitorSensors.MaxCount))
        {
            return "sensorCount must be 2 or 3";
        }
        if (body.Slots is { } slots)
        {
            if (slots.Count != RyujinMonitorSensors.MaxCount)
            {
                return $"slots must list {RyujinMonitorSensors.MaxCount} sensors";
            }
            foreach (var id in slots)
            {
                if (!RyujinMonitorSensors.IsValid(id))
                {
                    return $"unknown sensor: {id}";
                }
            }
        }
        return null;
    }

    internal static void ApplyRyujinDisplay(RyujinDisplaySettings target, RyujinDisplayRequest body, RyujinDisplayProfile? profile = null)
    {
        if (body.Brightness is int b)
        {
            target.Brightness = b;
        }
        if (body.Rotation is int r)
        {
            target.Rotation = r;
        }
        if (body.ScreenMode is { } screenMode)
        {
            if (profile?.IsRyujin2 == true)
            {
                target.Ryujin2ScreenMode = screenMode;
            }
            else
            {
                target.ScreenMode = screenMode;
            }
        }
        if (body.SensorCount is int c)
        {
            target.SensorCount = c;
        }
        if (body.Slots is { } slots)
        {
            target.Slots = new List<string>(slots);
        }
        if (body.Theme is int theme)
        {
            target.HwMonitorTheme = theme;
        }
    }
}

public sealed class RyujinDisplayRequest
{
    public int? Brightness { get; set; }
    public int? Rotation { get; set; }
    public int? SensorCount { get; set; }
    public List<string>? Slots { get; set; }
    public string? ScreenMode { get; set; }
    public int? Theme { get; set; }
}

public sealed class RyujinDisplayStateResponse
{
    public bool IsConnected { get; set; }

    /// <summary>Which screen the page is for: extreme, white, or ryujin2.</summary>
    public string Model { get; set; } = "extreme";
    public int Brightness { get; set; }

    public int Rotation { get; set; }
    public int SensorCount { get; set; }
    public List<string> Slots { get; set; } = new();
    public List<string> AvailableSensors { get; set; } = new();
    public int Theme { get; set; }
    public string ScreenMode { get; set; } = RyujinCoolingWorker.ModeMonitor;
    public string MediaName { get; set; } = "";
    public bool MediaHeld { get; set; }
    public string UploadState { get; set; } = "idle";
    public int UploadSent { get; set; }
    public int UploadTotal { get; set; }
    public string UploadMessage { get; set; } = "";
    public string UploadReason { get; set; } = "";
}
