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
/// it afterwards, exactly as for Nexus's own notices. The title starts with a fixed word and the app's cleaned, capped name, so an app cannot pass as Nexus.
/// </summary>
public static class NotifyActions
{
    public const int MaxTitleLength = 80;
    public const int MaxBodyLength = 300;
    public const int MaxNameLength = 40;

    // A toast takes the user's attention each time, so an app gets a few a minute, not the shared dispatch rate.
    private static readonly OpenUrlActions.LaunchLimiter Shown = new(3, TimeSpan.FromMinutes(1));

    /// <summary>Starts every app notice, ahead of the app's own name.</summary>
    public const string AppNoticePrefix = "App";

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
            if (title.Length == 0 || title.Length > MaxTitleLength || title.Any(char.IsControl) || HasInvisibleFormat(title))
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"title must be 1 to {MaxTitleLength} characters with no line breaks"));
            }
            if (body.Length > MaxBodyLength || body.Any(c => char.IsControl(c) && c != '\n') || HasInvisibleFormat(body))
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"body must be at most {MaxBodyLength} characters"));
            }
            if (!Shown.TryAcquire(appId, DateTime.UtcNow))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "rate limit exceeded"));
            }

            var apps = services.GetRequiredService<AppRegistry>();
            var shown = apps.TryGet(appId, out var entry) ? DisplayName(entry.Manifest.Name ?? "", MaxNameLength) : "";
            // The leading word is not the app's to choose, so the toast cannot read as one of Nexus's own whatever the app is called.
            // Wingman is Nexus's own assistant, not an installed app, so its notice reads "Wingman".
            var name = appId == Mcp.Tools.NexusActionTool.CallerId ? "Wingman" : $"{AppNoticePrefix} {(shown.Length > 0 ? shown : appId)}";
            // The diagnostics master switch is for diagnostics alerts; this is the app's own notice.
            services.GetRequiredService<DiagnosticsAlertService>()
                .Raise(new DiagnosticsAlertNotice($"{name}: {title}", body, NoticeKind), ignoreMaster: true);
            return Task.FromResult<JsonElement?>(Ack(true));
        }, AppActionTier.DesktopOnly);
    }

    public static IReadOnlyList<string> AllActions => new[] { "notify.show" };
}
