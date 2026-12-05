using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Actions;
using Nexus.Service.Activity;
using Nexus.Service.Deck;
using Nexus.Service.Models.Activity;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions that act on the user's machine the way their Stream Deck keys do: power, launching a shortcut or a
/// program, file, folder or link, key presses and typed text. Each one runs the same <see cref="SystemActions"/> method the
/// matching route and deck key run, and each needs the user's confirmation of that exact call: the registry marks them
/// and the dispatch gate refuses one that carries no <see cref="AppActionConfirmations"/> token.
/// </summary>
public static class SystemControlActions
{
    public const int MaxTargetLength = 2048;
    public const int MaxKeysLength = 64;
    public const int MaxTextLength = 1000;

    public static readonly IReadOnlyList<string> PowerActions = new[] { "lock", "sleep", "shutdown", "restart", "logout" };

    public static void RegisterAll(AppActionRegistry registry)
    {
        // Power is reachable from a paired phone's own deck keys, so it carries the phone tier of /system/power/*.
        registry.Register("system.power", (services, args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var action = Str(args, "action");
            if (action is null || !PowerActions.Contains(action))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "action must be lock, sleep, shutdown, restart or logout"));
            }
            var done = services.GetRequiredService<SystemActions>().RunPower(action) == true;
            return Task.FromResult<JsonElement?>(done ? Ack(true, applied: action) : Ack(false, $"{action} failed"));
        }, AppActionTier.Phone, confirm: true);

        registry.Register("system.shortcuts", (services, _, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var dto = new AppShortcutsDto
            {
                Shortcuts = services.GetRequiredService<IShortcutsProvider>().GetAll()
                    .Select(s => new AppShortcutDto { Id = s.Id, Name = s.Name }).ToList(),
            };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppShortcutsDto));
        }, AppActionTier.Phone);

        registry.Register("system.launchShortcut", (services, args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var id = Str(args, "id");
            if (string.IsNullOrWhiteSpace(id) || id.Length > MaxTargetLength)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "id must be a shortcut id from system.shortcuts"));
            }
            var launched = services.GetRequiredService<SystemActions>().LaunchShortcut(id);
            return Task.FromResult<JsonElement?>(launched ? Ack(true, applied: id) : Ack(false, "shortcut not found"));
        }, AppActionTier.Phone, confirm: true);

        // The routes it reuses (/system/open-path, /system/launch-uri) are desktop only: they open what the caller names.
        registry.Register("system.launch", async (services, args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var target = Str(args, "target");
            if (string.IsNullOrWhiteSpace(target) || target.Length > MaxTargetLength || target.Any(char.IsControl))
            {
                return Ack(false, "target must be a local path or an http, https or steam game URI");
            }
            var response = await services.GetRequiredService<SystemActions>().LaunchDirectTargetAsync(target).ConfigureAwait(false);
            return response.Error ? Ack(false, response.Msg) : Ack(true);
        }, AppActionTier.DesktopOnly, confirm: true);

        registry.Register("system.sendKeys", async (services, args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var keys = Str(args, "keys");
            if (string.IsNullOrWhiteSpace(keys) || keys.Length > MaxKeysLength || DeckActionExecutor.ParseHotkey(keys) is not { } parsed)
            {
                return Ack(false, "keys must name one key with optional Ctrl, Shift, Alt or Meta, joined by +, such as Ctrl+Shift+K");
            }
            var response = await services.GetRequiredService<SystemActions>().SendKeysAsync(new SendKeysBody
            {
                Key = parsed.Key,
                Ctrl = parsed.Ctrl,
                Shift = parsed.Shift,
                Alt = parsed.Alt,
                Meta = parsed.Meta,
            }).ConfigureAwait(false);
            return response.Error ? Ack(false, response.Msg) : Ack(true, applied: keys);
        }, AppActionTier.DesktopOnly, confirm: true);

        registry.Register("system.sendText", async (services, args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var text = Str(args, "text");
            if (string.IsNullOrEmpty(text) || text.Length > MaxTextLength)
            {
                return Ack(false, $"text must be 1 to {MaxTextLength} characters");
            }
            var response = await services.GetRequiredService<SystemActions>().SendTextAsync(text).ConfigureAwait(false);
            return response.Error ? Ack(false, response.Msg) : Ack(true);
        }, AppActionTier.DesktopOnly, confirm: true);
    }

    public static IReadOnlyList<string> AllActions => new[]
    {
        "system.power", "system.shortcuts", "system.launchShortcut", "system.launch", "system.sendKeys", "system.sendText",
    };
}
