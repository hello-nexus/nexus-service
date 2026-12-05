using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Diagnostics;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host action that shows the user a native notification from an app. It raises the same notice the diagnostics alerts do
/// (<see cref="DiagnosticsAlertService.Raise"/>), which every platform shell turns into its toast or banner through
/// <see cref="Nexus.Service.Notifications.NotificationGate"/>, so a focus mode or first-run onboarding holds it and releases
/// it afterwards, exactly as for Nexus's own notices. The title carries the app's name, so an app cannot pass as Nexus.
/// </summary>
public static class NotifyActions
{
    public const int MaxTitleLength = 80;
    public const int MaxBodyLength = 300;

    // A toast takes the user's attention each time, so an app gets a few a minute, not the shared dispatch rate.
    private static readonly OpenUrlActions.LaunchLimiter Shown = new(3, TimeSpan.FromMinutes(1));

    /// <summary>The kind the notice carries: it has no diagnostics tab, so a click opens nothing.</summary>
    public const string NoticeKind = "app";

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("notify.show", (services, args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var appId = Str(args, "__appId") ?? "";
            var title = Str(args, "title")?.Trim() ?? "";
            var body = Str(args, "body")?.Trim() ?? "";
            if (args is not null && args.TryGetValue("body", out var bodyEl) && bodyEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "body must be text"));
            }
            if (title.Length == 0 || title.Length > MaxTitleLength || title.Any(char.IsControl))
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"title must be 1 to {MaxTitleLength} characters with no line breaks"));
            }
            if (body.Length > MaxBodyLength || body.Any(c => char.IsControl(c) && c != '\n'))
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"body must be at most {MaxBodyLength} characters"));
            }
            if (!Shown.TryAcquire(appId, DateTime.UtcNow))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "rate limit exceeded"));
            }

            var apps = services.GetRequiredService<AppRegistry>();
            var name = apps.TryGet(appId, out var entry) && !string.IsNullOrWhiteSpace(entry.Manifest.Name) ? entry.Manifest.Name : appId;
            // The diagnostics master switch is for diagnostics alerts; this is the app's own notice.
            services.GetRequiredService<DiagnosticsAlertService>()
                .Raise(new DiagnosticsAlertNotice($"{name}: {title}", body, NoticeKind), ignoreMaster: true);
            return Task.FromResult<JsonElement?>(Ack(true));
        }, AppActionTier.DesktopOnly);
    }

    public static IReadOnlyList<string> AllActions => new[] { "notify.show" };
}
