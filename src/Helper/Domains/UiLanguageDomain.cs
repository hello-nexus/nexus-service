#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Serialization;

namespace Nexus.Service.Helper.Domains;

// Payload for ui.language. Service-to-helper push on connect and whenever the saved UI
// language changes: the helper owns the tray menu and balloons but has no settings of its own.
public sealed class UiLanguagePayload
{
    public string Language { get; set; } = "en";
}

[SupportedOSPlatform("windows")]
public static class UiLanguageCommands
{
    public const string Type = "ui.language";

    public static Task PushAsync(HelperRegistry registry, string language, CancellationToken ct = default) =>
        registry.SendToAllAsync(conn => conn.SendAsync(
            type: Type,
            payload: new UiLanguagePayload { Language = language },
            payloadType: AppJsonContext.Default.UiLanguagePayload,
            ct: ct));

    public static Task PushAsync(HelperConnection conn, string language, CancellationToken ct = default) =>
        conn.SendAsync(
            type: Type,
            payload: new UiLanguagePayload { Language = language },
            payloadType: AppJsonContext.Default.UiLanguagePayload,
            ct: ct);
}

[SupportedOSPlatform("windows")]
public sealed class UiLanguageHandler
{
    private readonly Action<string> _onLanguage;

    public UiLanguageHandler(Action<string> onLanguage)
    {
        _onLanguage = onLanguage;
    }

    public void Register(HelperHandlerRegistry registry)
    {
        registry.Register(UiLanguageCommands.Type, (env, _) =>
        {
            if (env.Payload is null)
            {
                return Task.FromResult(env.Ok());
            }
            var p = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.UiLanguagePayload);
            if (p is not null)
            {
                _onLanguage(p.Language);
            }
            return Task.FromResult(env.Ok());
        });
    }
}
#endif
