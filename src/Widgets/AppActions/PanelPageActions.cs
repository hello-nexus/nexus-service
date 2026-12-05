using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Panel;
using Nexus.Service.Peripherals.StreamDeck;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions that switch what a display or a Stream Deck shows. A panel page is one of the panel's saved display
/// presets, loaded by <see cref="PanelDeviceRegistry.ActivatePreset"/> as <c>POST /panel/devices/{id}/presets/{presetId}/activate</c>
/// and the deck's displayPreset action do. A deck page is the deck's page index, moved by
/// <see cref="StreamDeckConnectionWorker.SetNav"/> as <c>POST /streamdeck/decks/{serial}/nav</c> does. Panel ids are
/// already random; deck serials are hardware ids, so decks carry an opaque id from <see cref="AppDeviceIds"/>.
/// </summary>
public static class PanelPageActions
{
    internal const string DeckIdKind = "streamdeck";
    internal const string LocalArg = "__local";
    internal const string LocalOnlyMessage = "Stream Deck pages can only be changed from this PC";

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("panel.pages", (services, _, _) =>
        {
            var registryService = services.GetRequiredService<PanelDeviceRegistry>();
            var dto = new AppPanelPagesDto();
            foreach (var record in registryService.List())
            {
                var presets = registryService.ListPresets(record.Id);
                dto.Panels.Add(new AppPanelDto
                {
                    Id = record.Id,
                    Name = record.DisplayName,
                    ActivePageId = presets?.ActiveId,
                    Pages = presets?.Presets.Select(p => new AppPanelPageDto { Id = p.Id, Name = p.Name }).ToList() ?? new(),
                });
            }
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppPanelPagesDto));
        });

        registry.Register("panel.activatePage", (services, args, _) =>
        {
            var panel = Str(args, "panel");
            var page = Str(args, "page");
            if (string.IsNullOrEmpty(panel))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing panel"));
            }
            if (string.IsNullOrEmpty(page))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing page"));
            }
            var panels = services.GetRequiredService<PanelDeviceRegistry>();
            if (panels.ListPresets(panel) is null)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown panel"));
            }
            if (panels.ActivatePreset(panel, page) is null)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown page"));
            }
            PanelTopics.BroadcastPanelDevice(services.GetRequiredService<MultiplexHub>(), panel);
            return Task.FromResult<JsonElement?>(Ack(true, applied: page));
        });

        registry.Register("streamdeck.pages", (services, args, _) =>
        {
            if (Bool(args, LocalArg) != true)
            {
                return Task.FromResult<JsonElement?>(Ack(false, LocalOnlyMessage));
            }
            var worker = services.GetService<StreamDeckConnectionWorker>();
            var dto = new AppDecksDto();
            if (worker is not null)
            {
                var ids = services.GetRequiredService<AppDeviceIds>();
                var decks = services.GetRequiredService<IConfigStore>().Load().StreamDeck.Decks;
                var connected = worker.Surfaces.Values.ToDictionary(s => s.Serial, s => s, StringComparer.OrdinalIgnoreCase);
                foreach (var serial in KnownSerials(worker, services))
                {
                    decks.TryGetValue(serial, out var saved);
                    connected.TryGetValue(serial, out var surface);
                    dto.Decks.Add(new AppDeckDto
                    {
                        Id = ids.ToOpaque(DeckIdKind, serial),
                        Name = !string.IsNullOrEmpty(saved?.Name) ? saved!.Name : surface?.Model.DisplayName ?? StreamDeckModels.ByProductId(saved?.ProductId ?? 0)?.DisplayName ?? "",
                        Connected = surface?.IsConnected ?? false,
                        Page = worker.GetCurrentPage(serial),
                        PageCount = worker.GetPageCount(serial),
                    });
                }
            }
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppDecksDto));
        });

        registry.Register("streamdeck.setPage", (services, args, _) =>
        {
            if (Bool(args, LocalArg) != true)
            {
                return Task.FromResult<JsonElement?>(Ack(false, LocalOnlyMessage));
            }
            var id = Str(args, "deck");
            if (string.IsNullOrEmpty(id))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing deck"));
            }
            if (args is null || !args.TryGetValue("page", out var pageEl) || pageEl.ValueKind != JsonValueKind.Number
                || !pageEl.TryGetDouble(out var pageNumber) || !double.IsFinite(pageNumber) || pageNumber != Math.Floor(pageNumber) || pageNumber < 0)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "page must be a whole number from 0"));
            }
            var worker = services.GetService<StreamDeckConnectionWorker>();
            var serial = worker is null ? null : services.GetRequiredService<AppDeviceIds>().Resolve(DeckIdKind, id, KnownSerials(worker, services));
            if (worker is null || serial is null)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown deck"));
            }
            var pageCount = worker.GetPageCount(serial);
            if (pageNumber >= pageCount)
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"page must be below the deck's page count ({pageCount})"));
            }
            // The nav route's call: page at the folder root, mirrored onto the hardware.
            if (!worker.SetNav(serial, (int)pageNumber, Array.Empty<int>()))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown deck"));
            }
            return Task.FromResult<JsonElement?>(Ack(true, applied: ((int)pageNumber).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        });
    }

    /// <summary>Every deck the deck list shows: the plugged-in ones, then the saved ones with a model Nexus knows.</summary>
    private static IEnumerable<string> KnownSerials(StreamDeckConnectionWorker worker, IServiceProvider services)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var surface in worker.Surfaces.Values)
        {
            if (seen.Add(surface.Serial))
            {
                yield return surface.Serial;
            }
        }
        foreach (var (serial, deck) in services.GetRequiredService<IConfigStore>().Load().StreamDeck.Decks)
        {
            if (StreamDeckModels.ByProductId(deck.ProductId) is not null && seen.Add(serial))
            {
                yield return serial;
            }
        }
    }

    public static IReadOnlyList<string> AllActions => new[] { "panel.pages", "panel.activatePage", "streamdeck.pages", "streamdeck.setPage" };
}
