using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests;

/// <summary>
/// The denylist is the whole Remote Assist policy, so a route that touches the OS and is reachable by a rep must fail here.
/// A rep acts through the customer's own dashboard, so every route not denylisted is reachable: LocalhostOnly and RequireAdmin do not exempt a route.
/// Interface and virtual calls are followed into every implementation in the service assembly.
/// </summary>
public sealed class RemoteAssistDenylistGuardTests : IClassFixture<NexusAppFactory>
{
    private const int CallDepth = 3;

    // Media encoders that run the bundled ffmpeg with fixed arguments on Nexus-owned temp files.
    private static readonly HashSet<string> FfmpegRunners = new(StringComparer.Ordinal)
    {
        "FfmpegResolver", "PanelBgImporter", "MediaImporter", "TryxKanaliEncode", "TryxThumbnailCache", "TryxPanoramaHub",
    };

    private static readonly Dictionary<ushort, OpCode> OpCodesByValue = BuildOpCodeTable();

    private static readonly string[] OsTouchingNameTokens =
    {
        "open", "launch", "kill", "pick", "capture", "screenshot", "webcam", "input", "keys", "power", "shutdown",
        "restart", "reboot", "logout", "lock", "firmware", "flash", "recover", "exec", "shell", "process", "wallpaper",
        "clipboard", "uninstall", "update", "migration", "pawnio", "service", "tunnel", "factory-reset",
    };

    // Routes whose names look OS-touching but only change Nexus state, each with the reason it is safe for a rep.
    private static readonly Dictionary<string, string> ReviewedByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/devices/qseries/reboot"] = "reboots the Q-series display firmware, not the PC",
        ["/devices/lianli-flex/restart-lcd"] = "restarts one LCD output",
        ["/devices/openrgb/{deviceId}/dpi-stages"] = "device-stored mouse setting",
        ["/devices/openrgb/{deviceId}/dpi-stages/reset"] = "device-stored mouse setting",
        ["/devices/nzxt-kraken/firmware-lighting"] = "device-stored lighting mode",
        ["/devices/np50/firmware-animation"] = "device-stored lighting mode",
        ["/devices/np50/firmware-control"] = "device-stored fan control mode",
        ["/devices/np50/firmware-defaults"] = "device-stored defaults",
        ["/devices/qseries/firmware-animation"] = "device-stored lighting mode",
        ["/devices/qseries/firmware-curve"] = "device-stored fan curve",
        ["/devices/smarthub/fw-setting"] = "device-stored hub setting",
        ["/keeb/firmware/lighting"] = "device-stored lighting mode",
        ["/lighting/screen/effect"] = "selects the screen-sampling lighting effect; the preview frame route is denylisted",
        ["/lighting/screen/monitors"] = "lists monitor geometry",
        ["/lighting/screen/reselect"] = "re-picks the sampled monitor",
        ["/lighting/screen/headless-start"] = "starts the lighting effect, no pixels leave the PC",
        ["/lighting/media/effect"] = "selects a lighting effect",
        ["/lighting/key-reactive/{id}/press"] = "plays a lighting effect",
        ["/lighting/key-reactive/{id}"] = "lighting preset",
        ["/lighting/key-reactive/{id}/preview"] = "lighting preview",
        ["/profiles/{id}/reset/{category}"] = "resets Nexus profile data",
        ["/profiles/{id}/reset"] = "resets Nexus profile data",
        ["/panel/devices/{id}/reset"] = "resets a panel device layout",
        ["/panel/devices/{id}/reset-hardware"] = "resets a panel device",
        ["/panel/devices/{id}/factory-reset"] = "factory resets a panel device",
        ["/conflicts/whitelist"] = "Nexus conflict list",
        ["/api/steam/config"] = "Nexus integration settings, secrets redacted",
        ["/api/obs/config"] = "Nexus integration settings, secrets redacted",
        ["/home-assistant/config"] = "Nexus integration settings, secrets redacted",
        ["/diagnostics/support-bundle/download"] = "diagnostics export, LocalhostOnly exempt",
        ["/diagnostics/report.pdf"] = "diagnostics export, LocalhostOnly exempt",
        ["/system/mic"] = "Nexus microphone-mute setting",
        ["/system/mic/mute"] = "toggles microphone mute",
        ["/system/soundpad/play"] = "plays a sound",
        ["/system/audio/play"] = "plays a sound",
        ["/system/audio/default-input"] = "audio device selection",
        ["/system/audio/default-output"] = "audio device selection",
        ["/system/audio/spatial"] = "audio setting",
        ["/system/volume"] = "volume",
        ["/system/volume/mute"] = "volume",
        ["/system/volume/target"] = "volume",
        ["/system/volume/target/mute"] = "volume",
        ["/system/preview"] = "Nexus setup preview toggle",
        ["/system/report"] = "Nexus report setting",
        ["/system/load-problems"] = "Nexus load problem list",
        ["/system/load-problems/{id}"] = "Nexus load problem list",
        ["/overlay/state"] = "overlay state",
        ["/overlay/monitors"] = "overlay monitor choice",
        ["/overlay/perf"] = "overlay data",
        ["/overlay/perf/frames"] = "overlay data",
        ["/hotkeys"] = "Nexus hotkey bindings",
        ["/hotkeys/reset-defaults"] = "Nexus hotkey bindings",
        ["/hotkeys/suspend"] = "Nexus hotkey bindings",
        ["/hotkeys/{id}"] = "Nexus hotkey bindings",
        ["/onboarding/panel-swipe"] = "Nexus onboarding state",
        ["/onboarding/panel-swipe/complete"] = "Nexus onboarding state",
        ["/onboarding/panel-swipe/immersive/complete"] = "Nexus onboarding state",
        ["/deck/recent-apps"] = "Deck recent app list",
        ["/deck/recent-apps/excluded"] = "Deck recent app list",
        ["/session/recent-apps"] = "Nexus recent app list",
        ["/displays/touch-mapping/setup-wizard"] = "Nexus touch mapping",
        ["/displays/touch-permission/open"] = "Nexus touch permission",
        ["/displays/touch-routing"] = "Nexus touch mapping",
        ["/shortcuts"] = "lists shortcuts",
        ["/shortcuts/icon"] = "shortcut icon",
        ["/cooling/profile/{name}"] = "cooling profile",
        ["/cooling/profile/{name}/reset"] = "cooling profile",
        ["/devices/lighting-devices/save-to-device"] = "device-stored lighting",
        ["/tryx/media"] = "runs adb against the Tryx panel with fixed arguments",
        ["/tryx/media/delete"] = "runs adb against the Tryx panel with fixed arguments",
        ["/devices/lighting-devices/power"] = "toggles device lighting power",
        ["/devices/openrgb/zones"] = "OpenRGB zone listing",
        ["/devices/openrgb/zones/size"] = "OpenRGB zone size",
        ["/devices/openrgb/manual-devices"] = "OpenRGB manual device list",
        ["/devices/openrgb/manual-devices/qmk"] = "OpenRGB manual device",
        ["/devices/openrgb/manual-devices/e131"] = "OpenRGB manual device",
        ["/devices/openrgb/manual-devices/remove"] = "OpenRGB manual device",
        ["/devices/openrgb/manual-devices/import"] = "OpenRGB manual device",
        ["/monitoring/process-icon"] = "icon for a running process name",
        ["/monitoring/process-info"] = "read-only process list",
        ["/apps-api/uninstall"] = "uninstalls an SDK app inside Nexus",
        ["/apps-api/page-opened/{appId}"] = "SDK app page lifecycle",
        ["/tryx/sleep-when-locked"] = "Tryx display setting",
        ["/devices/lianli-wireless/lock"] = "Lian Li receiver lock setting",
        ["/lighting/lock-blackout"] = "lighting setting for the lock screen",
        ["/system/accent"] = "reads the OS accent color",
        ["/streamdeck/decks"] = "lists decks; the Mac enumerator runs a fixed read-only command",
        ["/deck/presets"] = "stores Nexus presets; the Mac shortcut reader runs a fixed plist read, and OS-touching actions are refused by DeckActionPolicy",
        ["/deck/templates"] = "lists bundled templates; the Mac shortcut reader runs a fixed plist read",
        ["/displays/{id}/rotation"] = "Nexus display rotation setting",
        ["/displays/identify"] = "flashes Nexus's own identify overlay",
        ["/api/media/{source}/control"] = "media transport control",
        ["/api/media/{source}/seek"] = "media transport control",
        ["/api/media/{source}/album-art"] = "reads album art through a fixed command",
    };

    private readonly NexusAppFactory _factory;

    public RemoteAssistDenylistGuardTests(NexusAppFactory factory) => _factory = factory;

    [Fact]
    public void Routes_reachable_by_assist_that_look_OS_touching_are_denylisted_or_reviewed()
    {
        var offenders = new List<string>();
        foreach (var ep in ReachableEndpoints())
        {
            var template = Template(ep);
            var tokens = OsTouchingNameTokens.Where(t => template.Contains(t, StringComparison.OrdinalIgnoreCase)).ToList();
            if (tokens.Count > 0 && !ReviewedByName.ContainsKey(template))
                offenders.Add($"{Label(ep)} matches [{string.Join(",", tokens)}]");
        }

        Assert.True(
            offenders.Count == 0,
            "Add these to RemoteAssistDenylist, or to ReviewedByName with a reason:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Routes_reachable_by_assist_do_not_call_process_input_capture_or_power_APIs()
    {
        var offenders = new List<string>();
        foreach (var ep in ReachableEndpoints())
        {
            var template = Template(ep);
            if (ReviewedByName.ContainsKey(template))
                continue;
            if (ep.Metadata.GetMetadata<MethodInfo>() is not { } handler)
                continue;

            var hit = FindForbiddenCall(handler, CallDepth, new HashSet<MethodBase>());
            if (hit is not null)
                offenders.Add($"{Label(ep)} reaches {hit}");
        }

        Assert.True(
            offenders.Count == 0,
            "These routes reach OS APIs and are not denylisted, LocalhostOnly or RequireAdmin:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Every_reviewed_name_still_matches_a_registered_route()
    {
        var templates = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(Template)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var stale = ReviewedByName.Keys.Where(k => !templates.Contains(k)).ToList();

        Assert.True(stale.Count == 0, "Stale ReviewedByName entries:\n" + string.Join("\n", stale));
    }

    [Theory]
    [InlineData("/gallery/pick")]
    [InlineData("/system/open-path")]
    [InlineData("/system/pick-path")]
    [InlineData("/system/input/keys")]
    [InlineData("/system/screen-capture")]
    [InlineData("/system/power/shutdown")]
    [InlineData("/devices/firmware/flash")]
    [InlineData("/monitoring/process-kill")]
    [InlineData("/webcam/stream")]
    [InlineData("/cloud/login")]
    [InlineData("/panel/phone/pair-code/start")]
    [InlineData("/assist/status")]
    [InlineData("/assist/approval/decide")]
    [InlineData("/assist/cobrowse")]
    [InlineData("/pair/request")]
    [InlineData("/cloud/logout")]
    [InlineData("/cloud/account")]
    [InlineData("/session/accounts")]
    [InlineData("/subscription/checkout")]
    [InlineData("/billing/portal")]
    [InlineData("/update/start")]
    [InlineData("/service/restart")]
    [InlineData("/apps-api/install")]
    [InlineData("/shortcuts/launch")]
    [InlineData("/system/open-url")]
    [InlineData("/api/steam/launch")]
    [InlineData("/streamdeck/decks/{serial}/test-press/{slotPath}")]
    public void Known_OS_and_auth_routes_are_denylisted(string template)
    {
        Assert.True(RemoteAssistDenylist.IsRouteDenied(template));
    }

    [Theory]
    [InlineData("/lighting/global-brightness")]
    [InlineData("/apps-api/installed/{id}/asset/{**path}")]
    [InlineData("/apps-api/store/install")]
    [InlineData("/apps-api/installed")]
    [InlineData("/hotkeys/{id}")]
    public void Nexus_internal_routes_stay_reachable(string template)
    {
        Assert.False(RemoteAssistDenylist.IsRouteDenied(template));
    }

    private IEnumerable<RouteEndpoint> ReachableEndpoints()
        => _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(ep => !RemoteAssistDenylist.IsRouteDenied(ep.RoutePattern.RawText));

    private static string Template(RouteEndpoint ep) => "/" + (ep.RoutePattern.RawText ?? string.Empty).TrimStart('/');

    private static string Label(RouteEndpoint ep)
    {
        var methods = ep.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
        return $"{(methods is null ? "*" : string.Join(",", methods))} {Template(ep)}";
    }

    private static string? FindForbiddenCall(MethodBase method, int depth, HashSet<MethodBase> visited)
    {
        if (IsFfmpegRunner(method) || !visited.Add(method))
            return null;

        foreach (var callee in Callees(method))
        {
            if (IsFfmpegRunner(callee))
                continue;
            if (IsForbidden(callee))
                return $"{callee.DeclaringType?.Name}.{callee.Name} (in {method.DeclaringType?.Name}.{method.Name})";
        }

        if (depth == 0)
            return null;

        foreach (var callee in Callees(method))
        {
            if (callee.DeclaringType?.Assembly != ServiceAssembly)
                continue;
            if (FindForbiddenCall(callee, depth - 1, visited) is { } deeper)
                return deeper;
            foreach (var implementation in Implementations(callee))
            {
                if (FindForbiddenCall(implementation, depth - 1, visited) is { } viaImplementation)
                    return viaImplementation;
            }
        }
        return null;
    }

    private static readonly Assembly ServiceAssembly = typeof(RemoteAssistDenylist).Assembly;

    private static readonly Lazy<Type[]> ServiceTypes = new(() =>
    {
        try { return ServiceAssembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null).ToArray()!; }
    });

    /// <summary>A call through an interface or virtual method has no body; the bodies that can run are every override or implementation in the service assembly.</summary>
    private static IEnumerable<MethodBase> Implementations(MethodBase callee)
    {
        if (callee is not MethodInfo { DeclaringType: { } declaring } target || !(declaring.IsInterface || target.IsAbstract || target.IsVirtual))
            yield break;
        foreach (var type in ServiceTypes.Value)
        {
            if (type.IsInterface || !Derives(type, declaring))
                continue;
            foreach (var candidate in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                var name = candidate.Name;
                if ((name == target.Name || name.EndsWith("." + target.Name, StringComparison.Ordinal))
                    && candidate.GetParameters().Length == target.GetParameters().Length
                    && !candidate.IsAbstract)
                {
                    yield return candidate;
                }
            }
        }
    }

    private static bool Derives(Type type, Type declaring)
    {
        if (declaring.IsInterface)
        {
            return type.GetInterfaces().Any(i => i == declaring
                || (i.IsGenericType && declaring.IsGenericType && i.GetGenericTypeDefinition() == declaring.GetGenericTypeDefinition()));
        }
        return type != declaring && type.IsSubclassOf(declaring);
    }

    private static bool IsFfmpegRunner(MethodBase m)
        => m.DeclaringType is { } t && FfmpegRunners.Contains((t.DeclaringType ?? t).Name);

    private static bool IsForbidden(MethodBase m)
    {
        var type = m.DeclaringType?.FullName ?? string.Empty;
        if (type == "System.Diagnostics.Process" && m.Name is "Start" or "Kill")
            return true;
        if (type == "System.Diagnostics.ProcessStartInfo" && m.IsConstructor)
            return true;
        return m.Name is "SendInput" or "keybd_event" or "mouse_event" or "BitBlt" or "ExitWindowsEx" or "SetSuspendState"
            or "LockWorkStation" or "ShellExecuteEx" or "ShellExecute" or "InitiateSystemShutdownEx" or "CopyFromScreen"
            or "CGDisplayCreateImage" or "CGEventPost";
    }

    private static IEnumerable<MethodBase> Callees(MethodBase method)
    {
        var bodies = new List<MethodBase> { method };
        if (method.GetCustomAttribute<AsyncStateMachineAttribute>() is { } sm
            && sm.StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is { } moveNext)
        {
            bodies.Add(moveNext);
        }

        foreach (var body in bodies)
        {
            if (body.GetMethodBody()?.GetILAsByteArray() is not { } il)
                continue;

            var module = body.Module;
            var typeArgs = body.DeclaringType is { IsGenericType: true } ? body.DeclaringType.GetGenericArguments() : null;
            var methodArgs = body.IsGenericMethod ? body.GetGenericArguments() : null;
            for (var i = 0; i < il.Length;)
            {
                ushort value = il[i++];
                if (value == 0xFE && i < il.Length)
                    value = (ushort)(0xFE00 | il[i++]);
                if (!OpCodesByValue.TryGetValue(value, out var op))
                    break;

                var operandSize = OperandSize(op, il, i);
                if (op.OperandType == OperandType.InlineMethod && i + 4 <= il.Length)
                {
                    MethodBase? target = null;
                    try { target = module.ResolveMethod(BitConverter.ToInt32(il, i), typeArgs, methodArgs); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or BadImageFormatException) { }
                    if (target is not null)
                        yield return target;
                }
                i += operandSize;
            }
        }
    }

    private static int OperandSize(OpCode op, byte[] il, int at) => op.OperandType switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, at),
        _ => 4,
    };

    private static Dictionary<ushort, OpCode> BuildOpCodeTable()
    {
        var table = new Dictionary<ushort, OpCode>();
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (f.GetValue(null) is OpCode op)
                table[(ushort)op.Value] = op;
        }
        return table;
    }

    [Theory]
    [InlineData("/System/Open-Url")]
    [InlineData("//system//open-url")]
    [InlineData("/system/open-url/")]
    [InlineData("/system/./open-url")]
    [InlineData("/system/x/../open-url")]
    [InlineData("/system/%6Fpen-url")]
    [InlineData("/system/%256Fpen-url")]
    [InlineData("/%73ystem/open-url")]
    [InlineData("\\system\\open-url")]
    [InlineData("/system/open-url.")]
    [InlineData("/cloud/../cloud/login")]
    [InlineData("/ASSIST/cobrowse/")]
    public void Obfuscated_paths_to_denylisted_routes_are_denied_after_normalization(string path)
    {
        Assert.True(RemoteAssistDenylist.IsPathDenied(path));
    }

    [Theory]
    [InlineData("/lighting/global-brightness")]
    [InlineData("/apps-api/store/install")]
    [InlineData("/system/volume")]
    public void Ordinary_paths_stay_allowed_after_normalization(string path)
    {
        Assert.False(RemoteAssistDenylist.IsPathDenied(path));
    }
}
