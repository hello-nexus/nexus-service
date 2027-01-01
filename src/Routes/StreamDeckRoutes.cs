using System.Buffers.Binary;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Auth;
using Nexus.Service.Deck;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Models;
using Nexus.Service.Models.Peripherals.StreamDeck;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Peripherals.Corsair.Galleon;
using Nexus.Service.Peripherals.StreamDeck;
using Nexus.Service.Peripherals.StreamDeck.ElgatoImport;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;

namespace Nexus.Service.Routes;

/// <summary>
/// Stream Deck REST contract (plan streamdeck-support.md §5.5). Every route
/// is LocalhostOnly - a physical deck is a desktop configuration surface, not
/// something a paired phone panel touches. test-pattern and the dev/* routes
/// (sim-press, simulate, models) are additive bench/simulator tooling, not
/// part of the desktop contract the web editor drives.
/// </summary>
public static class StreamDeckRoutes
{
    /// <summary>Key images are at most 96x96; a few hundred KB covers any BMP/JPEG encode with margin.</summary>
    private const long MaxImageBytes = 300_000;

    public static void MapStreamDeckEndpoints(this WebApplication app)
    {
        app.MapGet("/streamdeck/decks", (
            StreamDeckConnectionWorker worker, IConfigStore store, StreamDeckHandler handler, IUsbEnumerator usb, DeviceControlGate gate) =>
        {
            var settings = store.Load().StreamDeck;
            var usbDevices = usb.Enumerate();
            var warning = handler.GetWarning(usbDevices);
            var conflictAppId = ResolveConflictAppId(warning);
            var response = new GetStreamDecksResponse();
            var seenSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, surface) in worker.Surfaces)
            {
                seenSerials.Add(surface.Serial);
                settings.Decks.TryGetValue(surface.Serial, out var deck);
                response.Decks.Add(BuildSummary(worker, surface, deck, warning, conflictAppId));
            }

            // Persisted decks with no live surface (unplugged, or never seen
            // this run) still list so their name/config stay reachable.
            foreach (var (serial, deck) in settings.Decks)
            {
                if (seenSerials.Contains(serial))
                {
                    continue;
                }
                var model = StreamDeckModels.ByProductId(deck.ProductId);
                if (model is null)
                {
                    continue;
                }
                seenSerials.Add(serial);
                response.Decks.Add(BuildOfflineSummary(worker, serial, model, deck, null, null));
            }

            // A plugged-in deck Nexus has never driven has no surface or record
            // while Nexus Control is off; list it so the UI can offer the toggle.
            // A Windows instance id with '&' is synthetic, not the HID serial.
            foreach (var entry in gate.IsEnabled("streamdeck") ? new List<UsbDeviceEntry>() : usbDevices)
            {
                if (StreamDeckModels.ByProductId(entry.ProductId) is not { } model || entry.VendorId != model.VendorId
                    || string.IsNullOrEmpty(entry.Serial) || entry.Serial.Contains('&')
                    || !seenSerials.Add(entry.Serial))
                {
                    continue;
                }
                var record = settings.Decks.TryGetValue(entry.Serial, out var saved) ? saved : new PhysicalDeckSettings();
                response.Decks.Add(BuildOfflineSummary(worker, entry.Serial, model, record, warning, conflictAppId));
            }
            return response;
        }).LocalhostOnly();

        app.MapPost("/streamdeck/decks/{serial}", (
            string serial, UpdateStreamDeckBody body, StreamDeckConnectionWorker worker, IConfigStore store, MultiplexHub hub, DeckImageStore images) =>
        {
            var backgroundImage = body.DialScreenBackgroundImage;
            // The dials draw only a still; an id without one (video, no ffmpeg) is refused, not saved.
            if (backgroundImage is { Length: > 0 } && (!DeckImageStore.IsValidId(backgroundImage) || images.TryLoadStill(backgroundImage) is null))
            {
                return Results.Json(ApiResponse.Fail("dial screen image has no still picture"), AppJsonContext.Default.ApiResponse, statusCode: 400);
            }
            var screenChanged = RepaintsView(body);
            store.Update(s =>
            {
                if (!s.StreamDeck.Decks.TryGetValue(serial, out var deck))
                {
                    deck = new PhysicalDeckSettings();
                    s.StreamDeck.Decks[serial] = deck;
                }
                if (body.Name is not null)
                {
                    deck.Name = body.Name;
                }
                if (body.Brightness is not null)
                {
                    deck.Brightness = Math.Clamp(body.Brightness.Value, 0, 100);
                }
                if (body.Orientation is not null)
                {
                    deck.Orientation = ClampOrientation(body.Orientation.Value);
                }
                if (body.SleepAfterSeconds is not null)
                {
                    deck.SleepAfterSeconds = Math.Max(0, body.SleepAfterSeconds.Value);
                }
                if (body.SleepWhenLocked is not null)
                {
                    deck.SleepWhenLocked = body.SleepWhenLocked.Value;
                }
                if (NormalizeInfoScreen(body.InfoScreen) is { } infoScreen)
                {
                    deck.InfoScreen = infoScreen;
                }
                if (NormalizeDialScreenBackground(body.DialScreenBackground) is { } background)
                {
                    deck.DialScreenBackground = background.Length == 0 ? null : background;
                }
                if (backgroundImage is not null)
                {
                    deck.DialScreenBackgroundImage = backgroundImage.Length == 0 ? null : backgroundImage;
                }
                if (body.DialScreenSplit is { } split)
                {
                    deck.DialScreenSplit = split;
                }
                if (body.PageKeys is PhysicalDeckSettings.PageKeysAuto or PhysicalDeckSettings.PageKeysOff)
                {
                    deck.PageKeys = body.PageKeys;
                }
                if (GalleonRingLighting.Parse(body.RingLighting) is { } ringLighting)
                {
                    deck.RingLighting = ringLighting;
                }
                if (body.RingShowLevel is { } showLevel)
                {
                    deck.RingShowLevel = showLevel;
                }
            });
            if (screenChanged)
            {
                worker.RefreshView(serial);
            }
            // Skipped while the deck is asleep (sleep-after or the session
            // lock blanked it): the new value already persisted above and
            // applies the moment the deck wakes.
            if (body.Brightness is not null)
            {
                worker.SetBrightnessIfAwake(serial, Math.Clamp(body.Brightness.Value, 0, 100));
            }
            PanelTopics.BroadcastStreamDeck(hub, new StreamDeckChangedFrame { Kind = "decks", Serial = serial });
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        }).Produces<ApiResponse>().Produces<ApiResponse>(StatusCodes.Status400BadRequest).LocalhostOnly();

        // Mirror the desktop editor's navigation (page + folder) onto the deck.
        app.MapPost("/streamdeck/decks/{serial}/nav", (
            string serial, StreamDeckNavBody body, StreamDeckConnectionWorker worker) =>
        {
            return worker.SetNav(serial, body.Page, body.FolderPath ?? new List<int>())
                ? ApiResponse.Ok()
                : ApiResponse.Fail("deck not found");
        }).LocalhostOnly();

        // A blank-key hold-to-edit that fired while the app was closed lands
        // here on the freshly-opened dashboard, which navigates to the deck's
        // editor and selects the held key. Not cleared on read (multiple
        // dashboard readers must all see it); the intent ages out on its own
        // after PendingEditTtl, and the client dedupes on Token.
        app.MapGet("/streamdeck/pending-edit", (StreamDeckConnectionWorker worker) =>
        {
            var response = new StreamDeckPendingEditResponse();
            if (worker.TryGetPendingEdit(out var edit))
            {
                response.Edit = new StreamDeckPendingEditDto
                {
                    Serial = edit.Serial,
                    Page = edit.Page,
                    FolderPath = edit.FolderPath.ToList(),
                    KeyIndex = edit.SlotIndex,
                    Token = edit.Token,
                    DialIndex = edit.DialIndex,
                };
            }
            return Results.Json(response, AppJsonContext.Default.StreamDeckPendingEditResponse);
        }).LocalhostOnly();

        app.MapPost("/streamdeck/decks/{serial}/test-press/{slotPath}", (
            string serial, string slotPath, StreamDeckConnectionWorker worker, IConfigStore store) =>
        {
            var indices = DeckConfigNavigation.ParseSlotPath(slotPath);
            if (indices is null)
            {
                return ApiResponse.Fail("invalid slot path");
            }
            var settings = store.Load().StreamDeck;
            var preset = DeckInstanceResolver.ResolveActivePreset(settings, DeckInstanceResolver.PhysicalInstanceId(serial));
            if (preset is null)
            {
                return ApiResponse.Fail("deck not found");
            }
            // A disconnected deck with no resolvable model test-presses against
            // the preset's own grid, with page nav as for any screened deck.
            var model = ResolvePhysicalModel(serial, worker, store);
            var (gridCols, gridRows) = model is null ? (preset.Cols, preset.Rows) : (model.Columns, model.Rows);
            var config = DeckConfigNavigation.FitToGrid(preset.Cols, preset.Rows, preset.Deck, gridCols, gridRows, DeckTargetKind.Physical, model?.HasKeyDisplays ?? true,
                model is null ? null : StreamDeckConnectionWorker.PageKeysOffFor(settings, serial, model));

            // Routes through the same nav-or-dispatch decision a real key
            // press makes (HandleSlotAction), so testing a page or folder
            // slot navigates the tracked deck state exactly like pressing
            // the physical key would, not just the leaf-action executor.
            return worker.SimulatePress(serial, indices, config)
                ? ApiResponse.Ok()
                : ApiResponse.Fail("slot has no action");
        }).LocalhostOnly();

        app.MapPost("/streamdeck/decks/{serial}/test-pattern", (string serial, StreamDeckConnectionWorker worker) =>
        {
            var surface = worker.FindBySerial(serial);
            if (surface is null)
            {
                return ApiResponse.Fail("deck not found");
            }
            if (surface.Model.ImageFormat != StreamDeckImageFormat.Bmp)
            {
                return ApiResponse.Fail("test pattern only supported for gen1 BMP models");
            }

            for (var i = 0; i < surface.Model.KeyCount; i++)
            {
                var (r, g, b) = TestPatternColors[i % TestPatternColors.Length];
                var bmp = BuildSolidBmp(surface.Model.KeyPixelSize, surface.Model.KeyPixelSize, r, g, b);
                if (!surface.SetKeyImage(i, bmp))
                {
                    return ApiResponse.Fail($"key {i} image push failed");
                }
            }
            return ApiResponse.Ok();
        }).LocalhostOnly();

        // Elgato Stream Deck profile import: read-only against the local
        // Elgato software's own store. Never persists anything - the caller
        // decides whether to save the returned config as a preset via
        // POST /deck/presets with its Deck field.
        app.MapGet("/streamdeck/elgato/profiles", (ElgatoProfileLocator locator) =>
        {
            var (status, root) = locator.Resolve();
            var response = new ElgatoProfilesResponse { Status = ElgatoStatusName(status) };
            if (status == ElgatoStoreStatus.Ok && root is not null)
            {
                foreach (var profile in ElgatoProfileReader.ReadProfiles(root))
                {
                    var (_, _, label) = ElgatoModelCatalog.Resolve(profile.Model, profile.MaxColSeen, profile.MaxRowSeen);
                    response.Profiles.Add(new ElgatoProfileSummaryDto
                    {
                        Id = profile.Id,
                        Name = profile.Name,
                        Model = profile.Model,
                        ModelLabel = label,
                        PageCount = profile.TopPageIds.Count,
                        KeyCount = ElgatoProfileReader.CountKeys(profile),
                    });
                }
            }
            return Results.Json(response, AppJsonContext.Default.ElgatoProfilesResponse);
        }).LocalhostOnly();

        app.MapPost("/streamdeck/elgato/profiles/{id}/import", (
            string id, ElgatoProfileLocator locator, ElgatoProfileTranslator translator) =>
        {
            var (status, root) = locator.Resolve();
            if (status != ElgatoStoreStatus.Ok || root is null)
            {
                return Results.NotFound();
            }
            var profile = ElgatoProfileReader.ReadProfiles(root).Find(p => p.Id == id);
            if (profile is null)
            {
                return Results.NotFound();
            }
            var (config, report) = translator.Translate(profile);
            return Results.Json(
                new ImportElgatoProfileResponse { Config = config, Report = report },
                AppJsonContext.Default.ImportElgatoProfileResponse);
        }).LocalhostOnly();

        // Stream Deck simulator (in-memory fake deck, no HID hardware). Served
        // in every build, not compile-gated: the web enables the simulator UI
        // whenever its dev-tools flag is on, which includes `vite dev`
        // (import.meta.env.DEV) - a state with no compile-time service
        // counterpart to gate on. LocalhostOnly, and a release web bundle
        // strips the simulator row, so these have no reachable UI there;
        // nothing constructs a SimulatedStreamDeckSurface until a route is
        // called.
        app.MapPost("/streamdeck/dev/sim-press", (StreamDeckSimPressBody body, StreamDeckConnectionWorker worker) =>
        {
            if (worker.Surfaces.TryGetValue(StreamDeckConnectionWorker.SimulatedKey, out var sim)
                && sim is SimulatedStreamDeckSurface simulated)
            {
                simulated.Poke(body.KeyIndex, body.Pressed);
                return ApiResponse.Ok();
            }
            return ApiResponse.Fail("simulator not available");
        }).LocalhostOnly();

#if DEV_TOOLS
        app.MapPost("/streamdeck/dev/inject-report", (StreamDeckInjectReportBody body, StreamDeckConnectionWorker worker) =>
        {
            byte[] report;
            try { report = Convert.FromHexString((body.Hex ?? "").Replace(" ", "")); }
            catch (FormatException) { return ApiResponse.Fail("hex"); }
            return worker.InjectReport(body.Serial, report) ? ApiResponse.Ok() : ApiResponse.Fail("no deck or undecodable report");
        }).LocalhostOnly();
#endif

        app.MapPost("/streamdeck/dev/sim-input", (StreamDeckSimInputBody body, StreamDeckConnectionWorker worker) =>
        {
            var surface = worker.FindBySerial(body.Serial);
            if (surface is not SimulatedStreamDeckSurface simulated)
            {
                return ApiResponse.Fail("simulator not available");
            }
            if (!TrySimulateInput(simulated, body))
            {
                return ApiResponse.Fail("invalid input for this model");
            }
            worker.DrainSimulatedInput();
            return ApiResponse.Ok();
        }).LocalhostOnly();

        app.MapGet("/streamdeck/dev/models", () =>
        {
            var response = new StreamDeckDevModelsResponse();
            foreach (var model in StreamDeckModels.All)
            {
                response.Models.Add(new StreamDeckDevModelDto
                {
                    ProductId = model.ProductId,
                    Name = model.DisplayName,
                    Rows = model.Rows,
                    Columns = model.Columns,
                    KeyCount = model.KeyCount,
                    Encoders = model.Encoders,
                    Screen = ScreenDto(model),
                    TouchKeys = model.TouchKeys,
                });
            }
            return response;
        }).LocalhostOnly();

        app.MapPost("/streamdeck/dev/simulate", (
            StreamDeckSimulateBody body, StreamDeckConnectionWorker worker, IConfigStore store) =>
        {
            if (!worker.SetSimulatedModel(body.ProductId))
            {
                return Results.Json(ApiResponse.Fail("unknown model"), AppJsonContext.Default.ApiResponse, statusCode: 400);
            }
            var surface = worker.Surfaces[StreamDeckConnectionWorker.SimulatedKey];
            store.Load().StreamDeck.Decks.TryGetValue(surface.Serial, out var deck);
            return Results.Json(
                BuildSummary(worker, surface, deck, warning: null, conflictAppId: null),
                AppJsonContext.Default.StreamDeckSummaryDto);
        }).LocalhostOnly();

        app.MapDelete("/streamdeck/dev/simulate", (
            StreamDeckConnectionWorker worker, IConfigStore store) =>
        {
            worker.ClearSimulatedModel();
            // A simulated deck is ephemeral, but interacting with it (nav,
            // instance activation) persists a `sim-<pid>` deck record and
            // instance row. Left behind, GET /streamdeck/decks re-lists it as
            // an offline deck, so the sim never fully disconnects. Purge
            // every sim- record on disconnect; the preset(s) it pointed at
            // are host-wide and shared, so they are left alone.
            store.Update(s =>
            {
                foreach (var serial in s.StreamDeck.Decks.Keys.Where(k => k.StartsWith("sim-", StringComparison.Ordinal)).ToList())
                {
                    s.StreamDeck.Decks.Remove(serial);
                    s.StreamDeck.Instances.Remove(DeckInstanceResolver.PhysicalInstanceId(serial));
                }
            });
            return ApiResponse.Ok();
        }).LocalhostOnly();
    }

    private static StreamDeckSummaryDto BuildOfflineSummary(
        StreamDeckConnectionWorker worker, string serial, StreamDeckModel model, PhysicalDeckSettings deck,
        string? warning, string? conflictAppId) => new()
    {
        Serial = serial,
        Model = model.Name,
        DisplayName = model.DisplayName,
        Name = string.IsNullOrEmpty(deck.Name) ? model.DisplayName : deck.Name,
        Connected = false,
        Verified = model.Verified,
        Rows = model.Rows,
        Columns = model.Columns,
        KeyCount = model.KeyCount,
        KeyPixels = model.KeyPixelSize,
        Format = FormatName(model.ImageFormat),
        Transform = model.Transform,
        Encoders = model.Encoders,
        DialPlacement = DialPlacementName(model.DialPlacement),
        Screen = ScreenDto(model),
        TouchKeys = model.TouchKeys,
        EncoderRingLeds = model.EncoderRingLeds,
        KeyWidth = model.KeyWidth,
        KeyHeight = model.KeyHeight,
        InfoScreen = InfoScreenFor(model, deck),
        DialScreenBackground = DialScreenBackgroundFor(model, deck),
        DialScreenBackgroundImage = DialScreenBackgroundImageFor(model, deck),
        DialScreenSplit = DialScreenSplitFor(model, deck),
        PageKeys = PageKeysName(deck),
        RingLighting = RingLightingFor(model, deck),
        RingShowLevel = RingShowLevelFor(model, deck),
        Brightness = deck.Brightness,
        Orientation = deck.Orientation,
        SleepAfterSeconds = deck.SleepAfterSeconds,
        SleepWhenLocked = deck.SleepWhenLocked,
        FirmwareVersion = "",
        Warning = warning,
        ConflictAppId = conflictAppId,
        CurrentPage = worker.GetCurrentPage(serial),
        FolderPath = worker.GetFolderPath(serial).ToList(),
        InstanceId = DeckInstanceResolver.PhysicalInstanceId(serial),
    };

    /// <summary>Queues one simulated dial or touch report; false when the model lacks the control or the body is malformed.</summary>
    private static bool TrySimulateInput(SimulatedStreamDeckSurface sim, StreamDeckSimInputBody body)
    {
        var dial = body.Index ?? 0;
        var model = sim.Model;
        switch (body.Kind)
        {
            case "rotate" when dial >= 0 && dial < model.Encoders && body.Ticks is { } ticks and not 0:
                sim.PokeRotate(dial, ticks);
                return true;
            case "touchKey" when body.Index is { } key && key >= 0 && key < model.TouchKeys && body.Pressed is { } pressed:
                sim.PokeTouchKey(key, pressed);
                return true;
            case "dialDown" when dial >= 0 && dial < model.Encoders:
                sim.PokeDialPress(dial, true);
                return true;
            case "dialUp" when dial >= 0 && dial < model.Encoders:
                sim.PokeDialPress(dial, false);
                return true;
            case "tap" when model.Screen is not null && body.X is { } x && body.Y is { } y:
                sim.PokeTouch(StreamDeckTouchKind.Tap, x, y);
                return true;
            case "longTouch" when model.Screen is not null && body.X is { } lx && body.Y is { } ly:
                sim.PokeTouch(StreamDeckTouchKind.Long, lx, ly);
                return true;
            case "swipe" when model.Screen is not null && body.X is { } sx && body.Y is { } sy && body.X2 is { } ex && body.Y2 is { } ey:
                sim.PokeTouch(StreamDeckTouchKind.Flick, sx, sy, ex, ey);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Shared DTO builder for GET /streamdeck/decks and the dev-tools simulate route.</summary>
    private static StreamDeckSummaryDto BuildSummary(
        StreamDeckConnectionWorker worker, IStreamDeckSurface surface, PhysicalDeckSettings? deck, string? warning, string? conflictAppId) => new()
    {
        Serial = surface.Serial,
        Model = surface.Model.Name,
        DisplayName = surface.Model.DisplayName,
        Name = string.IsNullOrEmpty(deck?.Name) ? surface.Model.DisplayName : deck!.Name,
        Connected = surface.IsConnected,
        Verified = surface.Model.Verified,
        Rows = surface.Model.Rows,
        Columns = surface.Model.Columns,
        KeyCount = surface.Model.KeyCount,
        KeyPixels = surface.Model.KeyPixelSize,
        Format = FormatName(surface.Model.ImageFormat),
        Transform = surface.Model.Transform,
        Encoders = surface.Model.Encoders,
        DialPlacement = DialPlacementName(surface.Model.DialPlacement),
        Screen = ScreenDto(surface.Model),
        TouchKeys = surface.Model.TouchKeys,
        EncoderRingLeds = surface.Model.EncoderRingLeds,
        KeyWidth = surface.Model.KeyWidth,
        KeyHeight = surface.Model.KeyHeight,
        InfoScreen = InfoScreenFor(surface.Model, deck),
        DialScreenBackground = DialScreenBackgroundFor(surface.Model, deck),
        DialScreenBackgroundImage = DialScreenBackgroundImageFor(surface.Model, deck),
        DialScreenSplit = DialScreenSplitFor(surface.Model, deck),
        PageKeys = PageKeysName(deck),
        RingLighting = RingLightingFor(surface.Model, deck),
        RingShowLevel = RingShowLevelFor(surface.Model, deck),
        Brightness = deck?.Brightness ?? PhysicalDeckSettings.DefaultBrightness,
        Orientation = deck?.Orientation ?? 0,
        SleepAfterSeconds = deck?.SleepAfterSeconds ?? 0,
        SleepWhenLocked = deck?.SleepWhenLocked ?? true,
        FirmwareVersion = surface.FirmwareVersion,
        Warning = warning,
        ConflictAppId = conflictAppId,
        CurrentPage = worker.GetCurrentPage(surface.Serial),
        FolderPath = worker.GetFolderPath(surface.Serial).ToList(),
        InstanceId = DeckInstanceResolver.PhysicalInstanceId(surface.Serial),
    };

    private static string? DialPlacementName(StreamDeckDialPlacement placement) => placement switch
    {
        StreamDeckDialPlacement.Below => "below",
        StreamDeckDialPlacement.Above => "above",
        StreamDeckDialPlacement.Sides => "sides",
        _ => null,
    };

    private static StreamDeckScreenDto? ScreenDto(StreamDeckModel model) => model.Screen is { } screen
        ? new StreamDeckScreenDto
        {
            Width = screen.Width,
            Height = screen.Height,
            Kind = screen.Kind switch
            {
                StreamDeckScreenKind.TouchStrip => "touchStrip",
                StreamDeckScreenKind.InfoScreen => "infoScreen",
                _ => "dialScreen",
            },
        }
        : null;

    private static string? InfoScreenFor(StreamDeckModel model, PhysicalDeckSettings? deck) =>
        model.Screen?.Kind == StreamDeckScreenKind.InfoScreen ? NormalizeInfoScreen(deck?.InfoScreen) ?? "clock" : null;

    private static string PageKeysName(PhysicalDeckSettings? deck) =>
        deck?.PageKeys == PhysicalDeckSettings.PageKeysOff ? PhysicalDeckSettings.PageKeysOff : PhysicalDeckSettings.PageKeysAuto;

    private static string? RingLightingFor(StreamDeckModel model, PhysicalDeckSettings? deck) =>
        model.RingKind == StreamDeckRingKind.GalleonFeature ? GalleonRingLighting.Normalize(deck?.RingLighting) : null;

    /// <summary>Whether a deck settings PATCH changes what the deck shows now. RingShowLevel only affects the next turn.</summary>
    internal static bool RepaintsView(UpdateStreamDeckBody body) =>
        NormalizeInfoScreen(body.InfoScreen) is not null || NormalizeDialScreenBackground(body.DialScreenBackground) is not null
        || body.DialScreenBackgroundImage is not null || body.DialScreenSplit is not null
        || body.PageKeys is PhysicalDeckSettings.PageKeysAuto or PhysicalDeckSettings.PageKeysOff
        || GalleonRingLighting.Parse(body.RingLighting) is not null;

    private static bool? RingShowLevelFor(StreamDeckModel model, PhysicalDeckSettings? deck) =>
        model.RingKind == StreamDeckRingKind.GalleonFeature ? deck?.RingShowLevel ?? false : null;

    private static string? NormalizeInfoScreen(string? mode) => mode is "clock" or "page" or "off" ? mode : null;

    private static string? DialScreenBackgroundFor(StreamDeckModel model, PhysicalDeckSettings? deck) =>
        model.Screen?.Kind is StreamDeckScreenKind.TouchStrip or StreamDeckScreenKind.DialScreen ? deck?.DialScreenBackground : null;

    private static string? DialScreenBackgroundImageFor(StreamDeckModel model, PhysicalDeckSettings? deck) =>
        model.Screen?.Kind is StreamDeckScreenKind.TouchStrip or StreamDeckScreenKind.DialScreen ? deck?.DialScreenBackgroundImage : null;

    private static bool? DialScreenSplitFor(StreamDeckModel model, PhysicalDeckSettings? deck) =>
        StreamDeckConnectionWorker.CanSplitDials(model) ? deck?.DialScreenSplit ?? false : null;

    /// <summary>"#rrggbb" lower-cased, "" for a reset, or null for anything else.</summary>
    internal static string? NormalizeDialScreenBackground(string? hex)
    {
        if (hex is null)
        {
            return null;
        }
        if (hex.Length == 0)
        {
            return "";
        }
        return hex.Length == 7 && hex[0] == '#' && hex.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0 ? hex.ToLowerInvariant() : null;
    }

    private static string FormatName(StreamDeckImageFormat format) => format switch
    {
        StreamDeckImageFormat.Bmp => "bmp",
        StreamDeckImageFormat.Jpeg => "jpeg",
        _ => "",
    };

    private static string ElgatoStatusName(ElgatoStoreStatus status) => status switch
    {
        ElgatoStoreStatus.Ok => "ok",
        ElgatoStoreStatus.UnsupportedVersion => "unsupportedVersion",
        _ => "notFound",
    };

    /// <summary>Normalizes any degree value to the nearest cardinal (quarter-turn) rotation, wrapping past a full turn.</summary>
    private static int ClampOrientation(int degrees)
    {
        var normalized = ((degrees % 360) + 360) % 360;
        return normalized switch
        {
            >= 45 and < 135 => 90,
            >= 135 and < 225 => 180,
            >= 225 and < 315 => 270,
            _ => 0,
        };
    }

    /// <summary>The catalog id to kill the contending Elgato app, or null while there is no contention.</summary>
    internal static string? ResolveConflictAppId(string? warning) =>
        warning is not null ? StreamDeckHandler.ElgatoConflictAppId : null;

    /// <summary>The live or persisted model for a serial, or null when neither a live surface nor a persisted ProductId resolves one.</summary>
    private static StreamDeckModel? ResolvePhysicalModel(string serial, StreamDeckConnectionWorker worker, IConfigStore store)
    {
        var model = worker.FindBySerial(serial)?.Model;
        if (model is null && store.Load().StreamDeck.Decks.TryGetValue(serial, out var deck))
        {
            model = StreamDeckModels.ByProductId(deck.ProductId);
        }
        return model;
    }

    // Fixed, visually distinct hues so each key is identifiable on the bench.
    private static readonly (byte r, byte g, byte b)[] TestPatternColors =
    {
        (255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 0),
        (255, 0, 255), (0, 255, 255), (255, 128, 0), (128, 0, 255),
    };

    /// <summary>
    /// Hand-rolled fixed-header 24bpp BMP builder for the dev-only test
    /// pattern route. Deliberately kept local to this file (not shared with
    /// the production ClearKey path): the service's image pipeline stays
    /// web-rendered per plan streamdeck-support.md §5, so the only
    /// solid-color/arbitrary-size encoder lives behind this bench route,
    /// never a general-purpose capability.
    /// </summary>
    private static byte[] BuildSolidBmp(int width, int height, byte r, byte g, byte b)
    {
        var pixelBytes = width * height * 3;
        var bmp = new byte[54 + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2), (uint)bmp.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(34), (uint)pixelBytes);
        for (var i = 54; i < bmp.Length; i += 3)
        {
            bmp[i] = b;
            bmp[i + 1] = g;
            bmp[i + 2] = r;
        }
        return bmp;
    }
}
