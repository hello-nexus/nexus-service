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
        ["/conflicts/whitelist"] = "Nexus conflict list",
        ["/api/steam/config"] = "Nexus integration settings, secrets redacted",
        ["/diagnostics/support-bundle/download"] = "diagnostics export, LocalhostOnly exempt",
        ["/diagnostics/report.pdf"] = "diagnostics export, LocalhostOnly exempt",
        ["/system/mic"] = "Nexus microphone-mute setting",
        ["/system/mic/mute"] = "toggles microphone mute",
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
        ["/clipboard/history"] = "Nexus clipboard history list and clear",
        ["/clipboard/history/{id}"] = "removes one Nexus clipboard history item",
        ["/clipboard/history/{id}/thumbnail"] = "thumbnail of a Nexus clipboard history item",
        ["/clipboard/history/paused"] = "Nexus clipboard history setting; the route that writes the OS clipboard is denylisted",
        ["/deck/recent-apps"] = "Deck recent app list",
        ["/deck/recent-apps/excluded"] = "Deck recent app list",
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
        ["/devices/openrgb/manual-devices/remove"] = "OpenRGB manual device",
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
    };

    // Exact OS-reaching calls a reachable route makes, each with the reason the call is safe for a rep. A new call on a listed route still fails.
    private const string SpeakerEq = "numeric sound settings under the speaker driver's own registry key";

    private static readonly Dictionary<string, Dictionary<string, string>> ReviewedCalls = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/system/specs"] = Calls("reads hardware facts with fixed commands", "ShellExecutor.Run"),
        ["/system/accent"] = Calls("reads the OS accent color with a fixed command", "ShellExecutor.Run", "Process.Start", "Process.Kill", "ProcessStartInfo..ctor"),
        ["/system/volume"] = Calls("system volume through the Nexus mixer", "ShellExecutor.Run"),
        ["/system/volume/mute"] = Calls("system volume through the Nexus mixer", "ShellExecutor.Run"),
        ["/system/volume/target"] = Calls("system volume through the Nexus mixer", "ShellExecutor.Run", "HelperConnection.SendAsync"),
        ["/system/volume/target/mute"] = Calls("system volume through the Nexus mixer", "ShellExecutor.Run", "HelperConnection.SendAsync"),
        ["/system/audio/mixer/volume"] = Calls("app volume through the Nexus mixer", "HelperConnection.SendAsync"),
        ["/system/audio/mixer/mute"] = Calls("app volume through the Nexus mixer", "HelperConnection.SendAsync"),
        ["/system/audio/devices"] = Calls("lists audio devices; a stalled pactl is killed at its timeout", "ShellExecutor.Run", "Process.Kill"),
        ["/system/audio/order"] = Calls("Nexus audio device order; a stalled pactl is killed at its timeout", "ShellExecutor.Run", "Process.Kill"),
        ["/system/audio/default-output"] = Calls("audio device selection through the Nexus mixer", "ShellExecutor.RunExit"),
        ["/system/audio/default-input"] = Calls("audio device selection through the Nexus mixer", "ShellExecutor.RunExit"),
        ["/system/audio/mixer/presets"] = Calls("Nexus mixer presets", "ShellExecutor.Run"),
        ["/system/audio/mixer/presets/apply"] = Calls("applies a Nexus mixer preset", "ShellExecutor.Run", "ShellExecutor.RunExit", "HelperConnection.SendAsync"),
        ["/lighting/render-gpu"] = Calls("lists GPUs with a fixed command and stores the GPU choice for Nexus's own programs", "ShellExecutor.Run", "RegistryKey.CreateSubKey", "RegistryKey.SetValue", "RegistryKey.DeleteValue"),
        ["/lighting/screen/monitors"] = Calls("lists displays", "HelperConnection.SendCommandAsync"),
        ["/lighting/screen/reselect"] = Calls("stops Nexus's own capture child process", "Process.Kill"),
        ["/streamdeck/decks"] = Calls("lists USB decks with a fixed read-only command", "Process.Start", "ProcessStartInfo..ctor"),
        ["/deck/presets"] = Calls("fixed plist read for shortcuts; OS-touching actions are refused by DeckActionPolicy", "Process.Start", "ProcessStartInfo..ctor"),
        ["/deck/templates"] = Calls("fixed plist read for shortcuts", "Process.Start", "ProcessStartInfo..ctor", "HelperConnection.SendCommandAsync"),
        ["/displays/{id}/rotation"] = Calls("rotates a display Nexus manages, fixed arguments", "Process.Start", "Process.Kill", "ProcessStartInfo..ctor", "HelperConnection.SendCommandAsync"),
        ["/displays/identify"] = Calls("starts and stops Nexus's own identify overlay host", "Process.Start", "Process.Kill", "ProcessStartInfo..ctor"),
        ["/shortcuts"] = Calls("fixed plist read for the shortcut list", "Process.Start", "ProcessStartInfo..ctor", "HelperConnection.SendCommandAsync"),
        ["/shortcuts/icon"] = Calls("converts a shortcut icon with fixed arguments", "Process.Start", "ProcessStartInfo..ctor", "HelperConnection.SendCommandAsync"),
        ["/monitoring/process-icon"] = Calls("reads the icon of a running program", "HelperConnection.SendCommandAsync"),
        ["/displays/topology"] = Calls("lists displays", "HelperConnection.SendCommandAsync"),
        ["/panel/devices"] = Calls("lists displays", "HelperConnection.SendCommandAsync"),
        ["/clipboard/history"] = Calls("clears Nexus's own history; reading it is refused", "HelperConnection.SendCommandAsync"),
        ["/clipboard/history/{id}/thumbnail"] = Calls("reading it is refused", "HelperConnection.SendCommandAsync"),
        ["/clipboard/history/{id}"] = Calls("removes one entry of Nexus's own history; reading it is refused", "HelperConnection.SendCommandAsync"),
        ["/clipboard/history/paused"] = Calls("pauses Nexus's own history", "HelperConnection.SendCommandAsync"),
        ["/devices/logitech-speaker/eq"] = Calls(SpeakerEq, "RegistryKey.CreateSubKey", "RegistryKey.SetValue"),
        ["/devices/logitech-speaker/surround"] = Calls(SpeakerEq, "RegistryKey.CreateSubKey", "RegistryKey.SetValue"),
        ["/devices/logitech-speaker/channel"] = Calls(SpeakerEq, "RegistryKey.CreateSubKey", "RegistryKey.SetValue"),
        ["/devices/logitech-speaker/presets/import"] = Calls(SpeakerEq, "RegistryKey.CreateSubKey", "RegistryKey.SetValue"),
        ["/diagnostics/support-bundle/download"] = Calls("diagnostics export with fixed commands", "ShellExecutor.Run", "Process.Start", "Process.Kill"),
        ["/tryx/media"] = Calls("adb against the Tryx panel with fixed arguments", "Process.Start", "ProcessStartInfo..ctor"),
        ["/tryx/media/delete"] = Calls("adb against the Tryx panel with fixed arguments", "Process.Start", "ProcessStartInfo..ctor"),
    };

    // Routes that open a network connection, each with the reason the caller cannot choose where it goes.
    private static readonly Dictionary<string, string> ReviewedConnections = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/api/calendar/refresh"] = "customer's own saved calendar feeds",
        ["/api/fps/games/{gameKey}/art"] = "fixed game store and service hosts",
        ["/api/klipy/thumb/{slug}"] = "fixed game store and service hosts",
        ["/api/steam/achievements/{appId:int}"] = "fixed game store and service hosts",
        ["/api/steam/app-details/{appId:int}"] = "fixed game store and service hosts",
        ["/api/steam/current-players/{appId:int}"] = "fixed game store and service hosts",
        ["/api/steam/friends"] = "fixed game store and service hosts",
        ["/api/steam/global-achievements/{appId:int}"] = "fixed game store and service hosts",
        ["/api/steam/news/{appId:int}"] = "fixed game store and service hosts",
        ["/api/steam/owned-games"] = "fixed game store and service hosts",
        ["/api/steam/profile"] = "fixed game store and service hosts",
        ["/api/steam/recent-games"] = "fixed game store and service hosts",
        ["/api/steam/user-stats/{appId:int}"] = "fixed game store and service hosts",
        ["/api/stocks"] = "fixed game store and service hosts",
        ["/api/twitch/emote/{emoteId}"] = "fixed game store and service hosts",
        ["/api/weather"] = "fixed game store and service hosts",
        ["/api/weather/geocode"] = "fixed game store and service hosts",
        ["/devices/nzxt-kraken/lcd/klipy"] = "fixed game store and service hosts",
        ["/media/klipy/stage"] = "fixed game store and service hosts",
        ["/panel/devices/{deviceId}/background-media/klipy/stage"] = "fixed game store and service hosts",
        ["/tryx/cloud/catalog"] = "fixed game store and service hosts",
        ["/tryx/cloud/cover/{id:int}"] = "fixed game store and service hosts",
        ["/tryx/cloud/install"] = "fixed game store and service hosts",
        ["/assist/apps/{appId}/status"] = "fixed nexus-api host, and a rep may only read",
        ["/assist/session/end"] = "fixed nexus-api host; only reports the end of the running session",
        ["/apps-api/proxy"] = "hosts come from the installed app's manifest, private addresses are refused, and a rep may only read",
        ["/apps-api/store/apps"] = "Nexus API and its download host",
        ["/apps-api/store/apps/{appId}"] = "Nexus API and its download host",
        ["/apps-api/store/install"] = "Nexus API and its download host",
        ["/apps-api/store/library"] = "Nexus API and its download host",
        ["/apps-api/store/media/{**path}"] = "Nexus API and its download host",
        ["/devices/lighting-devices/{id}/mapping"] = "Nexus API and its download host",
        ["/devices/lighting-devices/{id}/mappings/apply"] = "Nexus API and its download host",
        ["/devices/lighting-devices/{id}/mappings/assign"] = "Nexus API and its download host",
        ["/devices/lighting-devices/{id}/mappings/import"] = "Nexus API and its download host",
        ["/lighting/effect-market"] = "Nexus API and its download host",
        ["/lighting/effect-market/downloads"] = "Nexus API and its download host",
        ["/lighting/effect-market/{id}"] = "Nexus API and its download host",
        ["/system/preview"] = "Nexus API and its download host",
        ["/system/report"] = "Nexus API and its download host",
        ["/update/channel-target"] = "Nexus API and its download host",
        ["/api/obs/status"] = "address the customer saved",
        ["/home-assistant/dashboard"] = "address the customer saved",
        ["/home-assistant/dashboards"] = "address the customer saved",
        ["/devices/lighting-devices/controlled"] = "lights the customer already paired, or a local network scan",
        ["/devices/lighting-devices/identify"] = "lights the customer already paired, or a local network scan",
        ["/smart-lights/all"] = "lights the customer already paired, or a local network scan",
        ["/smart-lights/discover"] = "lights the customer already paired, or a local network scan",
        ["/smart-lights/scan"] = "lights the customer already paired, or a local network scan",
        ["/devices/openrgb/manual-devices/qmk"] = "the bundled OpenRGB process on this PC",
        ["/devices/openrgb/manual-devices/remove"] = "the bundled OpenRGB process on this PC",
        ["/diagnostics/support-bundle/download"] = "reads this PC's own host name",
        ["/panel/host-name"] = "reads this PC's own host name",
        ["/ping"] = "reads this PC's own host name",
        ["/ai/assistant/status"] = "the AI runtime on this PC",
        ["/api/media"] = "the Linux desktop's own message bus",
        ["/api/media/{source}/album-art"] = "cover address reported by the customer's running media player",
        ["/api/media/{source}/album-art-hd"] = "fixed cover art service",
        ["/api/media/{source}/lyrics"] = "fixed lyrics service",
        ["/cloud/account/devices"] = "Nexus API and its download host",
        ["/cloud/benchmarks/leaderboard"] = "Nexus API and its download host",
        ["/cloud/benchmarks/ranges"] = "Nexus API and its download host",
        ["/cloud/benchmarks/versions"] = "Nexus API and its download host",
        ["/cloud/fps/signature"] = "Nexus API and its download host",
        ["/cloud/fps/table/{sigKey}"] = "Nexus API and its download host",
        ["/cloud/games/scores"] = "Nexus API and its download host",
        ["/cloud/profiles/library"] = "Nexus API and its download host",
        ["/panel/phone/service-info"] = "reads this PC's own host name",
    };

    // Routes whose request names an address or a path, each with the reason it stays inside Nexus.
    private static readonly Dictionary<string, string> ReviewedAddressInputs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/apps-api/code/{sessionId}/{**path}"] = "file inside an installed app's folder",
        ["/apps-api/installed/{id}/asset/{**path}"] = "file inside an installed app's folder",
        ["/apps-api/store/local-media/{appId}/{**path}"] = "file inside an installed app's folder",
        ["/apps-api/store/media/{**path}"] = "path on the Nexus store media host",
        ["/apps-api/proxy"] = "hosts come from the installed app's manifest and private addresses are refused",
    };

    private static Dictionary<string, string> Calls(string reason, params string[] calls) => calls.ToDictionary(c => c, _ => reason, StringComparer.Ordinal);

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
            if (ep.Metadata.GetMetadata<MethodInfo>() is not { } handler)
                continue;

            var hits = new Dictionary<string, string>(StringComparer.Ordinal);
            CollectForbiddenCalls(handler, CallDepth, new HashSet<MethodBase>(), hits);
            ReviewedCalls.TryGetValue(template, out var allowed);
            foreach (var (id, detail) in hits)
            {
                if (allowed is null || !allowed.ContainsKey(id))
                    offenders.Add($"{Label(ep)} reaches {id} ({detail})");
            }
        }

        Assert.True(
            offenders.Count == 0,
            "These routes reach OS APIs and are not denylisted. Denylist them, or list the exact call in ReviewedCalls with a reason:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Routes_reachable_by_assist_connect_only_where_reviewed()
    {
        var cache = new Dictionary<MethodBase, List<MethodBase>>();
        var offenders = new List<string>();
        foreach (var ep in ReachableIncludingReads())
        {
            if (ep.Metadata.GetMetadata<MethodInfo>() is { } handler
                && !ReviewedConnections.ContainsKey(Template(ep))
                && FindConnection(handler, cache) is { } path)
            {
                offenders.Add($"{Label(ep)} connects through {path}");
            }
        }

        Assert.True(
            offenders.Count == 0,
            "These routes open a network connection. Denylist them, or add them to ReviewedConnections with the reason the caller cannot choose the address:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Routes_reachable_by_assist_take_an_address_or_a_path_only_where_reviewed()
    {
        var services = _factory.Services.GetRequiredService<IServiceProviderIsService>();
        var offenders = new List<string>();
        foreach (var ep in ReachableIncludingReads())
        {
            if (ep.Metadata.GetMetadata<MethodInfo>() is not { } handler || ReviewedAddressInputs.ContainsKey(Template(ep)))
                continue;

            var found = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var parameter in handler.GetParameters())
            {
                if (parameter.ParameterType == typeof(string))
                {
                    if (NamesAnAddress(parameter.Name!))
                        found.Add(parameter.Name!);
                }
                else if (!services.IsService(parameter.ParameterType))
                {
                    CollectAddressInputs(parameter.ParameterType, parameter.Name!, 0, found);
                }
            }
            foreach (var body in JsonBodyTypes(handler))
                CollectAddressInputs(body, body.Name, 0, found);
            if (found.Count > 0)
                offenders.Add($"{Label(ep)} takes {string.Join(", ", found)}");
        }

        Assert.True(
            offenders.Count == 0,
            "These routes take an address or a path from the caller. Denylist them, or add them to ReviewedAddressInputs with a reason:\n" + string.Join("\n", offenders));
    }

#if DEV_TOOLS
    // Only a dev-tools build maps every reviewed route.
    [Fact]
    public void Reviewed_connections_and_address_inputs_still_name_reachable_routes()
    {
        var reachable = ReachableIncludingReads().Select(Template).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var stale = ReviewedConnections.Keys.Concat(ReviewedAddressInputs.Keys).Where(k => !reachable.Contains(k)).ToList();

        Assert.True(stale.Count == 0, "Remove these entries:\n" + string.Join("\n", stale));
    }
#endif

    /// <summary>Every endpoint a rep-marked request gets through to: reads pass the write denylist and are refused only by the read denylist.</summary>
    private IEnumerable<RouteEndpoint> ReachableIncludingReads()
        => _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(ep => ep.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods is { } methods && methods.All(m => m is "GET" or "HEAD")
                ? !RemoteAssistDenylist.IsReadDenied(ep.RoutePattern.RawText, null)
                : !RemoteAssistDenylist.IsRouteDenied(ep.RoutePattern.RawText));

    private static string? FindConnection(MethodBase handler, Dictionary<MethodBase, List<MethodBase>> cache)
    {
        const int depth = 6;
        var seen = new HashSet<MethodBase> { handler };
        var queue = new Queue<(MethodBase Method, int Depth, string Path)>();
        queue.Enqueue((handler, 0, ""));
        while (queue.Count > 0)
        {
            var (method, at, path) = queue.Dequeue();
            if (!cache.TryGetValue(method, out var callees))
                cache[method] = callees = Callees(method).Distinct().ToList();
            foreach (var callee in callees)
            {
                if (OpensConnection(callee))
                    return $"{path}{callee.DeclaringType!.Name}.{callee.Name}";
                if (at == depth || callee.DeclaringType?.Assembly != ServiceAssembly)
                    continue;
                foreach (var next in Implementations(callee).Prepend(callee))
                {
                    if (seen.Add(next))
                        queue.Enqueue((next, at + 1, $"{path}{next.DeclaringType!.Name}.{next.Name} > "));
                }
            }
        }
        return null;
    }

    private static bool OpensConnection(MethodBase m) => m.DeclaringType?.FullName switch
    {
        "System.Net.Http.HttpClient" or "System.Net.Http.HttpMessageInvoker"
            => !m.IsConstructor && !m.IsSpecialName && m.Name is not ("Dispose" or "CancelPendingRequests"),
        "System.Net.WebSockets.ClientWebSocket" => m.Name == "ConnectAsync",
        "System.Net.Sockets.Socket" or "System.Net.Sockets.TcpClient" or "System.Net.Sockets.UdpClient"
            => m.Name.StartsWith("Connect", StringComparison.Ordinal) || m.Name.StartsWith("Send", StringComparison.Ordinal),
        "System.Net.Dns" or "System.Net.NetworkInformation.Ping" => true,
        _ => false,
    };

    /// <summary>Types a handler reads from the request body itself: any generic call that turns a <c>JsonTypeInfo&lt;T&gt;</c> into a T.</summary>
    private static IEnumerable<Type> JsonBodyTypes(MethodInfo handler)
        => Callees(handler).OfType<MethodInfo>()
            .Where(m => m.IsGenericMethod && m.GetGenericArguments() is [var body]
                && m.GetParameters().Any(p => p.ParameterType.Name.StartsWith("JsonTypeInfo", StringComparison.Ordinal))
                && (m.ReturnType == body || m.ReturnType.IsGenericType && m.ReturnType.GetGenericArguments()[0] == body))
            .Select(m => m.GetGenericArguments()[0])
            .Distinct();

    private static void CollectAddressInputs(Type type, string path, int depth, SortedSet<string> found)
    {
        if (type.IsArray)
            type = type.GetElementType()!;
        if (type.IsGenericType && type.Assembly != ServiceAssembly)
        {
            foreach (var argument in type.GetGenericArguments())
                CollectAddressInputs(argument, path, depth + 1, found);
            return;
        }
        // Deck actions and layouts are checked by DeckActionPolicy when they are saved.
        if (type.Assembly != ServiceAssembly || type.IsEnum || type.IsInterface || depth > 5
            || type == typeof(Nexus.Service.Deck.DeckAction) || type == typeof(Nexus.Service.Deck.DeckConfig)
            || type == typeof(Nexus.Service.Models.Panel.PanelLayoutDto))
        {
            return;
        }
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
        {
            var name = $"{path}.{property.Name}";
            if (property.PropertyType == typeof(string) || typeof(IEnumerable<string>).IsAssignableFrom(property.PropertyType))
            {
                if (NamesAnAddress(property.Name))
                    found.Add(name);
            }
            else
            {
                CollectAddressInputs(property.PropertyType, name, depth + 1, found);
            }
        }
    }

    private static readonly HashSet<string> AddressWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "paths", "file", "files", "filename", "folder", "folders", "dir", "directory", "url", "urls", "uri", "href", "link",
        "host", "hosts", "hostname", "address", "ip", "server", "endpoint", "port", "broker", "webhook", "origin", "exe", "executable",
    };

    private static bool NamesAnAddress(string name)
        => System.Text.RegularExpressions.Regex.Matches(name, "[A-Z]?[a-z]+|[A-Z]+(?![a-z])").Any(word => AddressWords.Contains(word.Value));

    [Fact]
    public void Reviewed_names_are_not_already_denylisted()
    {
        var dead = ReviewedByName.Keys.Concat(ReviewedCalls.Keys).Where(RemoteAssistDenylist.IsRouteDenied).Distinct().ToList();

        Assert.True(dead.Count == 0, "These reviewed entries are denylisted, so the review is dead:\n" + string.Join("\n", dead));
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
    [InlineData("/assist/session/extend")]
    [InlineData("/assist/session")]
    [InlineData("/assist/session/end/{id}")]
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
    [InlineData("/home-assistant/entity/set")]
    [InlineData("/api/obs/recording/toggle")]
    [InlineData("/api/obs/streaming/toggle")]
    [InlineData("/api/discord/voice/mute")]
    [InlineData("/api/discord/presence")]
    [InlineData("/system/audio/play")]
    [InlineData("/system/soundpad/play")]
    [InlineData("/api/media/{source}/control")]
    [InlineData("/displays/touch-mapping/setup-wizard")]
    [InlineData("/conflicts/autostart/disable")]
    [InlineData("/conflicts/dynamic-lighting")]
    [InlineData("/clipboard/history/{id}/copy")]
    [InlineData("/clipboard/text")]
    [InlineData("/keeb/macro/{index}")]
    [InlineData("/panel/phone/pair-broadcast")]
    [InlineData("/diagnostics/events/open-viewer")]
    [InlineData("/diagnostics/devices/open-manager")]
    [InlineData("/api/obs/config")]
    [InlineData("/api/obs/connect")]
    [InlineData("/home-assistant/config")]
    [InlineData("/api/calendar/probe")]
    [InlineData("/api/calendar/calendars")]
    [InlineData("/api/calendar/calendars/{id}")]
    [InlineData("/smart-lights/pair")]
    [InlineData("/devices/openrgb/manual-devices/e131")]
    [InlineData("/devices/openrgb/manual-devices/import")]
    [InlineData("/profiles/import")]
    [InlineData("/profiles/import/inspect")]
    [InlineData("/streamdeck/elgato/profiles/{id}/import")]
    [InlineData("/panel/devices/{id}/factory-reset")]
    [InlineData("/panel/devices/{id}/reset-hardware")]
    [InlineData("/keeb/layer/{layer}/key")]
    public void Known_OS_and_auth_routes_are_denylisted(string template)
    {
        Assert.True(RemoteAssistDenylist.IsRouteDenied(template));
    }

    [Theory]
    [InlineData("/lighting/global-brightness")]
    [InlineData("/lighting/custom-effects/{id}")]
    [InlineData("/devices/lighting-devices/{id}/mappings/apply")]
    [InlineData("/apps-api/installed/{id}/asset/{**path}")]
    [InlineData("/apps-api/store/install")]
    [InlineData("/apps-api/installed")]
    [InlineData("/hotkeys/{id}")]
    [InlineData("/clipboard/history/{id}")]
    [InlineData("/cooling/fan/{id}/speed")]
    [InlineData("/assist/session/end")]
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

    private static void CollectForbiddenCalls(MethodBase method, int depth, HashSet<MethodBase> visited, Dictionary<string, string> hits)
    {
        if (IsFfmpegRunner(method) || !visited.Add(method))
            return;

        foreach (var callee in Callees(method))
        {
            if (IsFfmpegRunner(callee))
                continue;
            if (IsForbidden(callee))
                hits.TryAdd($"{callee.DeclaringType?.Name}.{callee.Name}", $"in {method.DeclaringType?.Name}.{method.Name}");
        }

        if (depth == 0)
            return;

        foreach (var callee in Callees(method))
        {
            if (callee.DeclaringType?.Assembly != ServiceAssembly)
                continue;
            CollectForbiddenCalls(callee, depth - 1, visited, hits);
            foreach (var implementation in Implementations(callee))
                CollectForbiddenCalls(implementation, depth - 1, visited, hits);
        }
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

    /// <summary>Every way the service reaches the OS on Windows, macOS or Linux: processes and shells, user-session launchers, helper-pipe commands, synthetic input, capture, power, registry writes, service control and clipboard writes.</summary>
    private static bool IsForbidden(MethodBase m)
    {
        var type = m.DeclaringType?.FullName ?? string.Empty;
        var typeName = m.DeclaringType?.Name ?? string.Empty;
        if (type == "System.Diagnostics.Process" && m.Name is "Start" or "Kill")
            return true;
        if (type == "System.Diagnostics.ProcessStartInfo" && m.IsConstructor)
            return true;
        if (type == "Microsoft.Win32.RegistryKey" && m.Name is "SetValue" or "DeleteValue" or "DeleteSubKey" or "DeleteSubKeyTree" or "CreateSubKey")
            return true;
        if (type == "System.ServiceProcess.ServiceController" && m.Name is "Start" or "Stop" or "Pause" or "Continue")
            return true;
        if (typeName == "ShellLauncher" && m.Name == "Start")
            return true;
        if (typeName == "ShellExecutor" && m.Name.StartsWith("Run", StringComparison.Ordinal))
            return true;
        if (typeName == "HelperConnection" && m.Name is "SendCommandAsync" or "SendAsync")
            return true;
        if (typeName.Contains("Clipboard", StringComparison.Ordinal) && m.Name == "SetText")
            return true;
        return m.Name is "RunInUserSession" or "FocusWindowElevated" or "SendInput" or "keybd_event" or "mouse_event" or "SetCursorPos"
            or "BitBlt" or "ExitWindowsEx" or "SetSuspendState" or "LockWorkStation" or "ShellExecuteEx" or "ShellExecute"
            or "ShellExecuteExW" or "ShellExecuteW" or "InitiateSystemShutdownEx" or "CreateProcess" or "CreateProcessW"
            or "CreateProcessAsUser" or "CreateProcessAsUserW" or "TerminateProcess" or "CopyFromScreen" or "CGDisplayCreateImage"
            or "CGEventPost";
    }

    private static IEnumerable<MethodBase> Callees(MethodBase method)
    {
        var bodies = new List<MethodBase> { method };
        if (method.GetCustomAttribute<StateMachineAttribute>() is { } sm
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
    [InlineData("/assist/session/end/../extend")]
    [InlineData("/assist/session/end%2F..%2Fextend")]
    public void Obfuscated_paths_to_denylisted_routes_are_denied_after_normalization(string path)
    {
        Assert.True(RemoteAssistDenylist.IsPathDenied(path));
    }

    [Theory]
    [InlineData("/deck/site-icon")]
    [InlineData("/clipboard/history")]
    [InlineData("/clipboard/history/7/thumbnail")]
    [InlineData("/streamdeck/elgato/profiles")]
    [InlineData("/webcam/status")]
    [InlineData("/panel/phone/pair-qr")]
    [InlineData("/Deck//site-icon/")]
    public void Reads_that_reach_outside_Nexus_are_refused(string path)
    {
        Assert.True(RemoteAssistDenylist.IsReadDenied(null, path));
    }

    [Theory]
    [InlineData("/deck/presets")]
    [InlineData("/home-assistant/config")]
    [InlineData("/cloud/accounts")]
    public void Ordinary_reads_stay_allowed(string path)
    {
        Assert.False(RemoteAssistDenylist.IsReadDenied(path, path));
    }

    [Theory]
    [InlineData("/lighting/global-brightness")]
    [InlineData("/apps-api/store/install")]
    [InlineData("/system/volume")]
    [InlineData("/assist/session/end")]
    [InlineData("/ASSIST/session//end/")]
    public void Ordinary_paths_stay_allowed_after_normalization(string path)
    {
        Assert.False(RemoteAssistDenylist.IsPathDenied(path));
    }
}
