using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.AspNetCore.Http;
#if DEV_TOOLS
using Nexus.Service.Auth;
#endif
using Nexus.Service.Common.ExternalTools;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Firmware;
using Nexus.Service.Models.Devices;
using Nexus.Service.Peripherals.Hyte.QSeriesCooler;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>
/// Firmware Updates endpoints. v1 is read-only: it reports, per connected
/// supported device, the version the device is running vs the newest version
/// bundled in this build (<see cref="BundledFirmwareCatalog"/>). The flash
/// action lands with the dfu-util flasher.
/// </summary>
public static partial class DevicesRoutes
{
    private static void MapFirmwareEndpoints(WebApplication app)
    {
        // Only devices that are (a) connected and (b) have a bundled firmware
        // image are returned - no blank rows for devices we can't offer an
        // update for. CurrentVersion may still be empty when the device hasn't
        // reported its version yet; UpdateAvailable stays false in that case.
        app.MapGet("/devices/firmware/status", async (
            DeviceManager dm,
            BundledFirmwareCatalog catalog,
            FirmwareFlasher flasher,
            ApkFlasher apkFlasher,
            IAdbDeviceRegistry adbRegistry,
            DfuRecoveryMonitor recovery,
            CancellationToken ct) =>
        {
            var result = new List<FirmwareStatusItem>();
            foreach (var d in dm.GetAll())
            {
                if (!d.Connected) continue;

                // FirmwareType is the catalog key: Id for most devices, the
                // connected variant ("q60"/"q80") for Q-series.
                var available = catalog.GetLatestVersion(d.FirmwareType);
                if (string.IsNullOrEmpty(available)) continue;

                result.Add(new FirmwareStatusItem
                {
                    DeviceType = d.Id,
                    FirmwareType = d.FirmwareType,
                    Name = d.Name,
                    Category = d.Category,
                    CurrentVersion = d.FirmwareVersion,
                    AvailableVersion = available,
                    UpdateAvailable = BundledFirmwareCatalog.IsNewer(available, d.FirmwareVersion),
                    AvailableVersions = catalog.GetAvailableVersions(d.FirmwareType).ToList(),
                    RecoverAgain = ToCandidates(flasher.RecoverAgainOptions(d.FirmwareType), catalog),
#if DEV_TOOLS
                    // Cross-branch / downgrade images for the dev-only picker.
                    // Absent from release builds so the UI can't offer them.
                    DevImages = flasher.FlashableImages(d.FirmwareType).ToList(),
#else
                    DevImages = new List<FlashableImage>(),
#endif
                });
            }

            if (RecoveryItem(recovery, catalog) is { } stranded) result.Add(stranded);

            // Panel app entry: qshell APK on the connected Q-series display.
            var panelDevice = adbRegistry.TryGet("com.hellonexus.qshell");
            if (panelDevice is not null)
            {
                var qhandler = dm.GetAll().FirstOrDefault(d => d.Id == "qseries");
                var panelName = qhandler?.FirmwareType switch
                {
                    QSeriesCoolerProtocol.VariantQ60 => "Q60 Panel App",
                    QSeriesCoolerProtocol.VariantQ80 => "Q80 Panel App",
                    _ => "Q-series Panel App",
                };
                try
                {
                    var dumpsys = await panelDevice.ShellAsync("dumpsys package com.hellonexus.qshell", ct);
                    var currentVersion = AdbHelpers.ParseVersionName(dumpsys) ?? "";
                    var installedCode = AdbHelpers.ParseVersionCode(dumpsys);
                    var latestEntry = await apkFlasher.GetLatestCachedAsync(ct);
                    var availableVersion = latestEntry?.Version ?? "";
                    // ExternalToolManager swallows every fetch failure to null, so a null
                    // entry means "could not check", not "nothing newer" - the two need
                    // different UI, since only the first leaves no version to install.
                    var availableUnknown = latestEntry is null;
                    // installedCode is -1 when qshell is absent (a 2.0->3.0 panel still on the
                    // OEM launcher): offer the first install. Otherwise gate on a newer build.
                    var updateAvailable = latestEntry?.VersionCode is int pub && (installedCode < 0 || pub > installedCode);
                    result.Add(new FirmwareStatusItem
                    {
                        DeviceType = ApkFlasher.DeviceTypeKey,
                        FirmwareType = ApkFlasher.DeviceTypeKey,
                        Name = panelName,
                        Category = "display",
                        CurrentVersion = currentVersion,
                        AvailableVersion = availableVersion,
                        UpdateAvailable = updateAvailable,
                        AvailableUnknown = availableUnknown,
                        AvailableVersions = string.IsNullOrEmpty(availableVersion) ? new() : new() { availableVersion },
                        DevImages = new(),
                    });
                }
                catch
                {
                    // The manifest fetch reports failure as null, not an exception, so
                    // reaching here means the device read (or cancellation) failed: omit
                    // the entry and let the page report the panel as disconnected.
                }
            }

#if DEV_TOOLS
            Nexus.Service.Dev.DevSimEvents.Current?.ApplyFirmware(result);
#endif
            return result;
        });

        // Start a flash (async). Body: { deviceType: <catalog key>, version }.
        // deviceType is the firmware-catalog key (the connected variant), i.e.
        // FirmwareStatusItem.FirmwareType - NOT the display id.
        app.MapPost("/devices/firmware/flash", (FlashRequest body, FirmwareFlasher flasher, ApkFlasher apkFlasher) =>
        {
            if (body.DeviceType == ApkFlasher.DeviceTypeKey)
            {
                if (apkFlasher.TryStart(body.DeviceType, body.Version, out var apkError))
                {
                    return Results.Json(new FlashStartResponse { Started = true }, AppJsonContext.Default.FlashStartResponse);
                }
                return Results.Json(new FlashStartResponse { Error = true, Msg = apkError, Started = false },
                    AppJsonContext.Default.FlashStartResponse, statusCode: StatusCodes.Status409Conflict);
            }

            if (flasher.TryStart(body.DeviceType, body.Version, out var error))
            {
                return Results.Json(new FlashStartResponse { Started = true }, AppJsonContext.Default.FlashStartResponse);
            }
            return Results.Json(new FlashStartResponse { Error = true, Msg = error, Started = false },
                AppJsonContext.Default.FlashStartResponse, statusCode: StatusCodes.Status409Conflict);
        });

#if DEV_TOOLS
        // Dev-only: install a qshell APK from the service PC's disk. Body: { path: <absolute .apk path> }.
        // Progress is read from /devices/firmware/flash/status. Localhost-only and relay-denied.
        // Plain install -r: a downgrade is refused, and a signing-key change uninstalls qshell first, wiping its panel data.
        app.MapPost("/devices/firmware/flash-local", (FlashLocalRequest body, ApkFlasher apkFlasher) =>
        {
            if (!ApkFlasher.TryValidateLocalApk(body.Path, out var invalid))
            {
                return Results.Json(new FlashStartResponse { Error = true, Msg = invalid, Started = false },
                    AppJsonContext.Default.FlashStartResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            if (apkFlasher.TryStartLocal(body.Path, out var error))
            {
                return Results.Json(new FlashStartResponse { Started = true }, AppJsonContext.Default.FlashStartResponse);
            }
            return Results.Json(new FlashStartResponse { Error = true, Msg = error, Started = false },
                AppJsonContext.Default.FlashStartResponse, statusCode: StatusCodes.Status409Conflict);
        }).LocalhostOnly();
#endif

        // The stranded-device row alone (0 or 1 items), cheap enough for banners to poll.
        app.MapGet("/devices/firmware/recovery", (DfuRecoveryMonitor recovery, BundledFirmwareCatalog catalog) =>
            RecoveryItem(recovery, catalog) is { } item ? new List<FirmwareStatusItem> { item } : new List<FirmwareStatusItem>());

        // Re-flash a device stuck in its bootloader. Body: { deviceType: <row FirmwareType>, version }.
        app.MapPost("/devices/firmware/recover", (FlashRequest body, FirmwareFlasher flasher) =>
        {
            if (flasher.TryStartRecovery(body.DeviceType, body.Version, out var error, out var reason))
            {
                return Results.Json(new FlashStartResponse { Started = true }, AppJsonContext.Default.FlashStartResponse);
            }
            return Results.Json(new FlashStartResponse { Error = true, Msg = error, Reason = reason, Started = false },
                AppJsonContext.Default.FlashStartResponse, statusCode: StatusCodes.Status409Conflict);
        });

        // After a choose-your-device recovery: put the other candidate on the board that now
        // runs the chosen image. Body: { deviceType: <a FirmwareStatusItem.RecoverAgain firmwareType>, version }.
        app.MapPost("/devices/firmware/recover-again", (FlashRequest body, FirmwareFlasher flasher) =>
        {
            if (flasher.TryStartRecoverAgain(body.DeviceType, body.Version, out var error, out var reason))
            {
                return Results.Json(new FlashStartResponse { Started = true }, AppJsonContext.Default.FlashStartResponse);
            }
            return Results.Json(new FlashStartResponse { Error = true, Msg = error, Reason = reason, Started = false },
                AppJsonContext.Default.FlashStartResponse, statusCode: StatusCodes.Status409Conflict);
        });

        // Poll flash progress. Global server-side state, so it survives the UI
        // navigating between tabs. Both FirmwareFlasher and ApkFlasher write
        // to the same FlashGate.Status object, so this endpoint covers both.
        app.MapGet("/devices/firmware/flash/status", (FirmwareFlasher flasher) => flasher.Status);
    }

    private static List<RecoveryCandidate> ToCandidates(IEnumerable<DfuDeviceIdentity> identities, BundledFirmwareCatalog catalog) =>
        identities
            .Select(i => new RecoveryCandidate { FirmwareType = i.FirmwareType, Name = i.Name, Version = catalog.GetLatestVersion(i.FirmwareType) })
            .Where(c => c.Version.Length > 0)
            .ToList();

    private static FirmwareStatusItem? RecoveryItem(DfuRecoveryMonitor recovery, BundledFirmwareCatalog catalog)
    {
        var stranded = recovery.Current;
        if (stranded is null) return null;
        var id = stranded.Identity;
        var available = id is null ? "" : catalog.GetLatestVersion(id.FirmwareType) ?? "";
        return new FirmwareStatusItem
        {
            DeviceType = id?.HandlerId ?? "dfu-recovery",
            FirmwareType = id?.FirmwareType ?? "",
            Name = id?.Name ?? "HYTE device",
            Category = id?.Category ?? "hub",
            AvailableVersion = available,
            AvailableVersions = id is null ? new() : catalog.GetAvailableVersions(id.FirmwareType).ToList(),
            NeedsRecovery = true,
            RecoveryCandidates = stranded.State == StrandedDfuState.NeedsChoice ? ToCandidates(stranded.ChoiceList, catalog) : new(),
            RecoveryState = stranded.State switch
            {
                StrandedDfuState.Identifying => "identifying",
                StrandedDfuState.Ready => "ready",
                StrandedDfuState.NeedsChoice => "choose",
                _ => "unsupported",
            },
#if DEV_TOOLS
            // Any bundled image, so a device the key cannot identify can still be
            // forced from the dev picker.
            DevImages = catalog.DeviceIds
                .SelectMany(k => catalog.GetAvailableVersions(k).Select(v => new FlashableImage { FirmwareType = k, Version = v }))
                .ToList(),
#endif
        };
    }
}
