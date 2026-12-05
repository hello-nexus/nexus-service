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

    /// <summary>
    /// The actions a local app may be allowed once instead of on every call (see <see cref="Nexus.Service.Widgets.Wingman.WingmanWidgetApprovals.InputGranted"/>).
    /// Power and launching are not on it: each of those asks every time, for every app.
    /// </summary>
    public static bool IsStandingEligible(string action) => action is "system.sendKeys" or "system.sendText";

    private const string KeysRefusal = "keys must name one key with optional Ctrl, Shift, Alt or Meta, joined by +, such as Ctrl+Shift+K";
    private const string TargetRefusal = "target must be a local path or an http, https or steam game URI";

    public static string? CheckLaunchTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target) || target.Length > MaxTargetLength || target.Any(char.IsControl) || HasInvisibleFormat(target))
        {
            return TargetRefusal;
        }
        // The dialog shows the target as written and the launch resolves it, so a target the resolver would change is refused
        // rather than shown as something other than what runs.
        if (target.Contains('%') || target.StartsWith('{') || !string.Equals(Nexus.Service.Activity.ShortcutTargets.Normalize(target), target, StringComparison.Ordinal))
        {
            return "target must be written out in full: no environment variables, known-folder prefixes, quotes or surrounding spaces";
        }
        return null;
    }

    public static string? CheckShortcutId(string? id) =>
        string.IsNullOrWhiteSpace(id) || id.Length > MaxTargetLength || id.Any(char.IsControl) || HasInvisibleFormat(id)
            ? "id must be a shortcut id from system.shortcuts"
            : null;

    /// <summary>Exactly one key, with any modifiers: a combination of several keys would run as only the last of them.</summary>
    public static string? CheckKeys(string? keys) =>
        string.IsNullOrWhiteSpace(keys) || keys.Length > MaxKeysLength || HasInvisibleFormat(keys)
            || DeckActionExecutor.KeyTokenCount(keys) != 1 || DeckActionExecutor.ParseHotkey(keys) is null
            ? KeysRefusal
            : null;

    public static string? CheckText(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxTextLength)
        {
            return $"text must be 1 to {MaxTextLength} characters";
        }
        // Line breaks and tabs are typed text; any other control character, and any character a dialog could not show, is not.
        return text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || HasInvisibleFormat(text)
            ? "text must not hold control characters or invisible formatting characters"
            : null;
    }

    /// <summary>The refusal the handler of a confirm-gated action would give for these arguments, or null. The confirm routes ask it first, so the user is never asked about a call that would be refused.</summary>
    public static string? Precheck(string action, Dictionary<string, JsonElement>? args) => action switch
    {
        "system.power" => Str(args, "action") is { } kind && PowerActions.Contains(kind) ? null : "action must be lock, sleep, shutdown, restart or logout",
        "system.launchShortcut" => CheckShortcutId(Str(args, "id")),
        "system.launch" => CheckLaunchTarget(Str(args, "target")),
        "system.sendKeys" => CheckKeys(Str(args, "keys")),
        "system.sendText" => CheckText(Str(args, "text")),
        _ => null,
    };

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
            if (CheckShortcutId(id) is { } idError)
            {
                return Task.FromResult<JsonElement?>(Ack(false, idError));
            }
            var launched = services.GetRequiredService<SystemActions>().LaunchShortcut(id!);
            return Task.FromResult<JsonElement?>(launched ? Ack(true, applied: id) : Ack(false, "shortcut not found"));
        }, AppActionTier.Phone, confirm: true);

        // The routes it reuses (/system/open-path, /system/launch-uri) are desktop only: they open what the caller names.
        registry.Register("system.launch", async (services, args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var target = Str(args, "target");
            if (CheckLaunchTarget(target) is { } targetError)
            {
                return Ack(false, targetError);
            }
            var response = await services.GetRequiredService<SystemActions>().LaunchDirectTargetAsync(target!).ConfigureAwait(false);
            return response.Error ? Ack(false, response.Msg) : Ack(true);
        }, AppActionTier.DesktopOnly, confirm: true);

        registry.Register("system.sendKeys", async (services, args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var keys = Str(args, "keys");
            if (CheckKeys(keys) is { } keysError)
            {
                return Ack(false, keysError);
            }
            var parsed = DeckActionExecutor.ParseHotkey(keys!)!.Value;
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
            if (CheckText(text) is { } textError)
            {
                return Ack(false, textError);
            }
            var response = await services.GetRequiredService<SystemActions>().SendTextAsync(text!).ConfigureAwait(false);
            return response.Error ? Ack(false, response.Msg) : Ack(true);
        }, AppActionTier.DesktopOnly, confirm: true);
    }

    public static IReadOnlyList<string> AllActions => new[]
    {
        "system.power", "system.shortcuts", "system.launchShortcut", "system.launch", "system.sendKeys", "system.sendText",
    };
}
