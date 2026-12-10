using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Fps;
using Nexus.Service.Games;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for frame rate. <c>fps.current</c> is the reading behind the monitoring page's fps sensor
/// (<see cref="IFpsProvider.TryReadCurrentFps"/>); <c>fps.sessions</c> is <c>GET /api/fps/sessions</c>
/// (<see cref="FpsRoutes.QuerySessionsOverview"/>). A single read never starts the trace: capture runs while the
/// <c>fps</c> socket topic has a subscriber, which is what an app's <c>fps.current</c> topic is.
/// </summary>
public static class FpsActions
{
    private const int MinLimit = FpsRoutes.MinSessionsOverviewLimit;
    // The SDK contract documents 1 to 500; the route's own cap is higher for the Monitoring page.
    private const int MaxLimit = 500;

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("fps.current", (services, _, _) =>
        {
            var provider = services.GetRequiredService<IFpsProvider>();
            var dto = new AppFpsCurrentDto { Supported = provider is not StubFpsProvider };
            if (dto.Supported && provider.TryReadCurrentFps(out var fps))
            {
                dto.Active = true;
                dto.Fps = Math.Round(fps, 1);
            }
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppFpsCurrentDto));
        }, AppActionTier.Phone);

        registry.Register("fps.sessions", (services, args, _) =>
        {
            if (!TryWhole(args, "from", out var from) || !TryWhole(args, "to", out var to))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "from and to must be whole numbers of milliseconds since 1970"));
            }
            if (to < from)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "to must not be before from"));
            }
            int? limit = null;
            if (args is not null && args.ContainsKey("limit"))
            {
                if (!TryWhole(args, "limit", out var l) || l < MinLimit || l > MaxLimit)
                {
                    return Task.FromResult<JsonElement?>(Ack(false, $"limit must be a whole number from {MinLimit} to {MaxLimit}"));
                }
                limit = (int)l;
            }
            var sessions = FpsRoutes.QuerySessionsOverview(from, to, limit, services.GetRequiredService<BinaryFpsSessionStore>(), services);
            var dto = new AppFpsSessionsDto
            {
                Sessions = sessions.Select(s => new AppFpsSessionDto
                {
                    Id = s.Id,
                    Name = s.Name,
                    StartedUtcMs = s.StartedUtcMs,
                    EndedUtcMs = s.EndedUtcMs,
                    AvgFps = s.AvgFps,
                }).ToList(),
            };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppFpsSessionsDto));
        }, AppActionTier.Phone);
    }

    /// <summary>A JSON number that is finite, whole and not negative, within the range a timestamp or count can hold exactly.</summary>
    private static bool TryWhole(Dictionary<string, JsonElement>? args, string key, out long value)
    {
        value = 0;
        if (args is null || !args.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Number
            || !el.TryGetDouble(out var d) || !double.IsFinite(d) || d < 0 || d > 9_007_199_254_740_991d || d != Math.Floor(d))
        {
            return false;
        }
        value = (long)d;
        return true;
    }

    public static IReadOnlyList<string> AllActions => new[] { "fps.current", "fps.sessions" };
}
