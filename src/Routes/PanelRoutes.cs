using System.IO;
using Nexus.Service.Auth;
using Nexus.Service.Models;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Platform.Displays;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;

namespace Nexus.Service.Routes;

public static class PanelRoutes
{
    /// <summary>User-facing error text shown by shipped mobile apps when Wi-Fi pairing is not armed.</summary>
    internal const string PairingNotArmedUserMessage =
        "Open Pair remote in Nexus on your PC, then tap to connect again.";

    /// <summary>The not-armed text per web app locale; each names the dashboard's own "Pair remote" label (phonePair.title).</summary>
    private static readonly Dictionary<string, string> PairingNotArmedMessages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = PairingNotArmedUserMessage,
        ["cs"] = "Na PC otevřete v Nexusu „Spárovat ovládání“ a pak znovu klepněte na připojení.",
        ["de"] = "Öffnen Sie „Fernbedienung koppeln“ in Nexus auf Ihrem PC und tippen Sie dann erneut auf Verbinden.",
        ["es"] = "Abre «Emparejar remoto» en Nexus en tu PC y vuelve a tocar para conectar.",
        ["fr"] = "Ouvrez « Associer la télécommande » dans Nexus sur votre PC, puis touchez à nouveau pour vous connecter.",
        ["fur"] = "Vierç «Associe il telecomant» in Nexus sul to PC, po tocje di gnûf par coneti.",
        ["it"] = "Apri «Associa remoto» in Nexus sul PC, poi tocca di nuovo per connetterti.",
        ["ja"] = "PC の Nexus で「リモコンをペアリング」を開いてから、もう一度タップして接続してください。",
        ["ko"] = "PC의 Nexus에서 '리모컨 페어링'을 연 다음 다시 탭하여 연결하세요.",
        ["nl"] = "Open 'Afstandsbediening koppelen' in Nexus op je pc en tik daarna opnieuw om te verbinden.",
        ["pl"] = "Otwórz „Sparuj pilota” w Nexusie na komputerze, a potem dotknij ponownie, aby się połączyć.",
        ["pt-BR"] = "Abra \"Parear remoto\" no Nexus no seu PC e toque novamente para conectar.",
        ["pt"] = "Abre \"Emparelhar remoto\" no Nexus no PC e toca novamente para ligar.",
        ["ru"] = "Откройте «Сопряжение пульта» в Nexus на ПК, затем снова нажмите, чтобы подключиться.",
        ["tr"] = "PC'nizde Nexus'ta \"Kumandayı eşleştir\" seçeneğini açın, ardından bağlanmak için yeniden dokunun.",
        ["zh-CN"] = "请在电脑上的 Nexus 中打开“配对遥控器”，然后再次轻点以连接。",
        ["zh-TW"] = "請在電腦上的 Nexus 中開啟「配對遙控器」，然後再次輕觸以連線。",
    };

    /// <summary>Picks the not-armed text for the first Accept-Language entry (by q) that matches a shipped locale; English otherwise.</summary>
    internal static string PairingNotArmedMessageFor(string? acceptLanguage)
    {
        if (string.IsNullOrWhiteSpace(acceptLanguage)
            || !Microsoft.Net.Http.Headers.StringWithQualityHeaderValue.TryParseList(acceptLanguage.Split(','), out var ranges))
        {
            return PairingNotArmedUserMessage;
        }
        foreach (var range in ranges.Where(r => r.Quality is not 0).OrderByDescending(r => r.Quality ?? 1))
        {
            var tag = range.Value.Value ?? "";
            if (PairingNotArmedMessages.TryGetValue(tag, out var exact))
                return exact;
            var parts = tag.Split('-');
            var lang = parts[0];
            if (lang.Equals("zh", StringComparison.OrdinalIgnoreCase))
            {
                // zh-Hant and the regions that write it use Traditional; every other zh tag gets Simplified.
                var traditional = parts.Skip(1).Any(p => p.Equals("Hant", StringComparison.OrdinalIgnoreCase)
                    || p.Equals("TW", StringComparison.OrdinalIgnoreCase) || p.Equals("HK", StringComparison.OrdinalIgnoreCase)
                    || p.Equals("MO", StringComparison.OrdinalIgnoreCase));
                return PairingNotArmedMessages[traditional ? "zh-TW" : "zh-CN"];
            }
            if (PairingNotArmedMessages.TryGetValue(lang, out var byLanguage))
                return byLanguage;
        }
        return PairingNotArmedUserMessage;
    }

    /// <summary>
    /// Stamps displayAttached on display-bound records. The virtual monitor a USB device owns reads as
    /// detached, so a leftover panel record on it never gets a sidebar entry next to the device's own.
    /// </summary>
    internal static void MarkDisplayAttached(IEnumerable<PanelDeviceRecord> devices, HashSet<string>? attached, string ownedDisplayId)
    {
        foreach (var device in devices)
        {
            if (string.IsNullOrEmpty(device.DisplayId)) continue;
            device.DisplayAttached = ownedDisplayId.Length > 0 && device.DisplayId == ownedDisplayId
                ? false
                : attached?.Contains(device.DisplayId);
        }
    }

    public static void MapPanelEndpoints(this WebApplication app)
    {
        app.MapGet("/panel/status", (PanelKioskLauncher launcher, MultiplexHub hub) =>
        {
            var phoneSubscribers = hub.TopicSubscriberCount(PanelPhonePairingService.PresenceTopic);
            return new PanelStatusResponse
            {
                Msg = launcher.IsRunning ? "running" : "stopped",
                KioskRunning = launcher.IsRunning,
                PhoneConnected = phoneSubscribers > 0,
                PhoneSubscribers = phoneSubscribers,
#if LINUX
                RendererUnavailable = Platform.Linux.LinuxStreamRenderHost.RendererUnavailable(),
#endif
            };
        }).AllowPanel();

        app.MapGet("/panel/phone/pair-qr", (string? hold, PanelPhonePairingService pairing) =>
            pairing.CreatePairQr(hold));

        app.MapPost("/panel/phone/claim", (HttpContext ctx, PanelPhoneClaimBody body, PanelPhonePairingService pairing) =>
        {
            var result = pairing.Claim(body.PairToken, body.DeviceId, body.DeviceName, ctx, body.SupportsSasApproval);
            if (result.Paired && !string.IsNullOrWhiteSpace(result.Token))
            {
                ctx.Response.Cookies.Append(
                    PanelPhonePairingService.SessionCookieName,
                    result.Token,
                    new CookieOptions
                    {
                        HttpOnly = true,
                        Secure = ctx.Request.IsHttps,
                        SameSite = SameSiteMode.Lax,
                        Path = "/",
                        MaxAge = PanelPhonePairingService.SessionIdle,
                    });
            }

            if (result.Paired || result.NeedsApproval)
            {
                return Results.Ok(result);
            }
            return Results.BadRequest(result);
        }).AllowPublic();

        app.MapGet("/panel/phone/service-info", (PanelPhonePairingService pairing) =>
            Results.Json(
                pairing.GetServiceInfo(),
                AppJsonContext.Default.PanelPhoneServiceInfoResponse))
            .AllowPanel();

        // User-overridable host PC display name. Reads pass through the
        // pairing service's settings-backed resolver, so a write here is
        // visible on the next /ping or /panel/phone/service-info call.
        // .AllowPanel() lets the panel settings sheet (kiosk + paired phones)
        // write directly; the field is cosmetic so any panel-authed surface
        // editing it is not a security concern.
        app.MapPost("/panel/host-name", (PanelHostNameBody? body, PanelPhonePairingService pairing) =>
        {
            var resolved = pairing.SetHostDisplayName(body?.Name);
            return Results.Json(
                new PanelHostNameResponse { MachineName = resolved },
                AppJsonContext.Default.PanelHostNameResponse);
        }).AllowPanel();

        app.MapGet("/panel/phone/sessions", (HttpContext ctx, PanelPhonePairingService pairing, MultiplexHub hub, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            var phoneSubscribers = hub.TopicSubscriberCount(PanelPhonePairingService.PresenceTopic);
            return Results.Json(
                pairing.GetSessions(phoneSubscribers),
                AppJsonContext.Default.PanelPhoneSessionsResponse);
        });

        app.MapDelete("/panel/phone/sessions", async (HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            var removed = await pairing.RevokeAllSessionsAsync();
            return Results.Ok(ApiResponse.Ok($"revoked {removed} sessions"));
        });

        app.MapPost("/panel/phone/sessions/{id}/name", (string id, PanelPhoneSessionNameBody body, HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(body.Name))
                return Results.BadRequest(ApiResponse.Fail("name is required"));

            return pairing.RenameSession(id, body.Name)
                ? Results.Ok(ApiResponse.Ok("renamed"))
                : Results.NotFound(ApiResponse.Fail("session not found"));
        });

        app.MapPost("/panel/phone/sessions/{id}/permissions", (string id, PanelPhoneSessionPermissionsBody body, HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            return pairing.SetSessionPermissions(id, body.AllowPower, body.AllowScreenCapture)
                ? Results.Ok(ApiResponse.Ok("updated"))
                : Results.NotFound(ApiResponse.Fail("session not found"));
        });

        app.MapDelete("/panel/phone/sessions/{id}", async (string id, HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            return await pairing.RevokeSessionAsync(id)
                ? Results.Ok(ApiResponse.Ok("revoked"))
                : Results.NotFound(ApiResponse.Fail("session not found"));
        });

        // Pair Remote killswitch. GET is public (the auth middleware whitelists
        // the path) so a locked-out phone can poll for re-enable instead of
        // freezing on stale data. POST is desktop-token only: paired remotes
        // can never re-enable themselves after being kicked, and the panel
        // kiosk cannot accidentally take its own remotes offline. The local
        // desktop UI already has the /pair token.
        app.MapGet("/panel/phone/remote-control", (PanelPhonePairingService pairing) =>
        {
            return Results.Json(
                new RemoteControlStateResponse { Enabled = pairing.GetRemoteControlEnabled() },
                AppJsonContext.Default.RemoteControlStateResponse);
        }).AllowPublic();

        app.MapPost("/panel/phone/remote-control", async (RemoteControlToggleRequest body, HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            await pairing.SetRemoteControlEnabledAsync(body.Enabled);
            return Results.Json(
                new RemoteControlStateResponse { Enabled = pairing.GetRemoteControlEnabled() },
                AppJsonContext.Default.RemoteControlStateResponse);
        });

        // Cloud-relay transport opt-in. GET is public (same rationale as the
        // killswitch GET: a relay client / panel can read the state without a
        // token). POST is desktop-token only - only a user at the PC may turn
        // the relay on/off, matching the remote-control toggle. Persisting the
        // change fires IConfigStore.OnChanged, which RelayConnectionService
        // listens on to open / tear down its host sockets (no poll loop).
        app.MapGet("/panel/phone/relay", (PanelPhonePairingService pairing) =>
        {
            return Results.Json(
                new RelayStateResponse { Enabled = pairing.GetRelayEnabled() },
                AppJsonContext.Default.RelayStateResponse);
        }).AllowPublic();

        app.MapPost("/panel/phone/relay", (RelayToggleRequest body, HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            pairing.SetRelayEnabled(body.Enabled);
            return Results.Json(
                new RelayStateResponse { Enabled = pairing.GetRelayEnabled() },
                AppJsonContext.Default.RelayStateResponse);
        });

        // Windows Public-network firewall toggle (LocalSubnet-scoped when on,
        // blocked on Public when off; Private and Domain always stay allowed).
        // Loopback + desktop-token only; POST also requires machine control
        // (.RequireAdmin()) so non-admin secondary sessions cannot mutate host
        // firewall rules.
        app.MapGet("/panel/phone/public-network", (HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            return Results.Json(
                new PublicNetworkStateResponse
                {
                    Enabled = pairing.GetPublicNetworkAllowed(),
                    Supported = OperatingSystem.IsWindows(),
                    Applied = true,
                },
                AppJsonContext.Default.PublicNetworkStateResponse);
        }).LocalhostOnly();

        app.MapPost("/panel/phone/public-network", (PublicNetworkToggleRequest body, HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            var result = pairing.UpdatePublicNetworkAllowed(body.Enabled);
            var statusCode = result.Applied
                ? StatusCodes.Status200OK
                : string.Equals(result.Error, "unsupported", StringComparison.Ordinal)
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status500InternalServerError;
            return Results.Json(
                result,
                AppJsonContext.Default.PublicNetworkStateResponse,
                statusCode: statusCode);
        }).LocalhostOnly().RequireAdmin();

        // Wi-Fi (mDNS) discoverability preference. Public read; desktop-token write.
        app.MapGet("/panel/phone/pair-broadcast", (PanelPhonePairingService pairing) =>
        {
            var (mode, until) = pairing.GetPairBroadcast();
            return Results.Json(
                new PairBroadcastStateResponse { Mode = mode, UntilUnixSeconds = until },
                AppJsonContext.Default.PairBroadcastStateResponse);
        }).AllowPublic(requireLoopbackOrHttps: true);

        app.MapPost("/panel/phone/pair-broadcast", (PairBroadcastSetRequest body, HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            pairing.SetPairBroadcast(body.Mode ?? "always", body.UntilUnixSeconds);
            var (mode, until) = pairing.GetPairBroadcast();
            return Results.Json(
                new PairBroadcastStateResponse { Mode = mode, UntilUnixSeconds = until },
                AppJsonContext.Default.PairBroadcastStateResponse);
        });

        // Explicit pairing arm/disarm endpoints for the desktop UI. Opening QR
        // or manual code pairing already arms Wi-Fi pairing automatically; these
        // allow explicit arming or immediate disarm on modal close.
        app.MapPost("/panel/phone/pair-arm", (PanelPhonePairArmBody? body, HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            var state = pairing.ArmWifiPairing(body?.TtlSeconds);
            return Results.Json(state, AppJsonContext.Default.PanelPhonePairArmResponse);
        });

        // With ?hold=<id> only that dialog's window ends; without it every window ends.
        app.MapDelete("/panel/phone/pair-arm", (string? hold, HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();

            if (hold is null)
                pairing.DisarmWifiPairing();
            else
                pairing.ReleaseWifiPairingHold(hold);
            return Results.Json(new PanelPhonePairArmResponse { Armed = pairing.IsWifiPairingArmed(), ExpiresAt = 0 }, AppJsonContext.Default.PanelPhonePairArmResponse);
        });

        // iOS/Android Wi-Fi discovery -> tap -> initiate. Requires pairing to be
        // actively armed on the PC so LAN hosts cannot raise unsolicited prompts.
        app.MapPost("/panel/phone/pair-wifi/initiate", (HttpContext ctx, PairWifiInitiateRequest body, PanelPhonePairingService pairing) =>
        {
            var result = pairing.InitiatePairWifi(body?.DeviceName ?? "", ctx);
            if (result.Accepted)
                return Results.Json(result, AppJsonContext.Default.PanelPhonePairCodeSubmitResponse);
            var statusCode = result.Error switch
            {
                "rate-limited" => 429,
                "pairing-not-armed" => 403,
                _ => 400,
            };
            if (result.Error == "pairing-not-armed")
            {
                result = new PanelPhonePairCodeSubmitResponse
                {
                    Accepted = false,
                    Error = PairingNotArmedMessageFor(ctx.Request.Headers.AcceptLanguage.ToString()),
                    ErrorCode = "pairing-not-armed",
                };
            }
            return Results.Json(result, AppJsonContext.Default.PanelPhonePairCodeSubmitResponse, statusCode: statusCode);
        }).AllowPublic();

        // Manual pair-code flow. /start + /host-decision require the desktop
        // token (only a user at the PC can mint / approve a code). /submit
        // and /confirm are public so the phone (no session yet) can drive its
        // half; the auth bypass is added to the middleware list in Program.cs.
        app.MapPost("/panel/phone/pair-code/start", (string? hold, HttpContext ctx, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            return Results.Json(pairing.StartPairCode(hold), AppJsonContext.Default.PanelPhonePairCodeStartResponse);
        });

        app.MapPost("/panel/phone/pair-code/submit", (HttpContext ctx, PanelPhonePairCodeSubmitBody body, PanelPhonePairingService pairing) =>
        {
            var result = pairing.SubmitPairCode(body?.Code ?? "", ctx);
            return result.Accepted
                ? Results.Json(result, AppJsonContext.Default.PanelPhonePairCodeSubmitResponse)
                : Results.Json(result, AppJsonContext.Default.PanelPhonePairCodeSubmitResponse, statusCode: result.Error == "rate-limited" ? 429 : 400);
        }).AllowPublic();

        app.MapPost("/panel/phone/pair-code/confirm", (HttpContext ctx, PanelPhonePairCodeConfirmBody body, PanelPhonePairingService pairing) =>
        {
            var result = pairing.ConfirmPairCode(body?.RequestId ?? "", body?.Approved ?? false, ctx);
            if (result.Status == "approved" && !string.IsNullOrEmpty(result.Token))
            {
                ctx.Response.Cookies.Append(
                    PanelPhonePairingService.SessionCookieName,
                    result.Token,
                    new CookieOptions
                    {
                        HttpOnly = true,
                        Secure = ctx.Request.IsHttps,
                        SameSite = SameSiteMode.Lax,
                        Path = "/",
                        MaxAge = PanelPhonePairingService.SessionIdle,
                    });
            }
            return Results.Json(result, AppJsonContext.Default.PanelPhonePairCodeConfirmResponse);
        }).AllowPublic();

        app.MapPost("/panel/phone/pair-code/host-decision", (HttpContext ctx, PanelPhonePairCodeHostDecisionBody body, PanelPhonePairingService pairing, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            var result = pairing.HostDecisionPairCode(body?.RequestId ?? "", body?.Approved ?? false);
            return Results.Json(result, AppJsonContext.Default.PanelPhonePairCodeHostDecisionResponse);
        });

        // The console user's current wallpaper, cropped to the requesting
        // panel monitor's resolution when the shell has that crop cached.
        // Panels render it as the background-off ("desktop") background: the
        // wallpaper look without icons, taskbar, or windows. no-cache: the
        // client busts via a revision query param on wallpaper-change frames.
        app.MapGet("/panel/desktop-wallpaper", (HttpContext ctx, int? width, int? height) =>
        {
            var path = DesktopWallpaperProvider.TryResolve(width ?? 0, height ?? 0);
            if (path is null)
                return Results.NotFound(ApiResponse.Fail("wallpaper unavailable"));
            // Explorer rewrites TranscodedWallpaper in place; a sharing violation mid-rewrite is transient.
            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            ctx.Response.Headers.CacheControl = "no-cache";
            return Results.File(stream, WallpaperContentTypeFor(path), lastModified: File.GetLastWriteTimeUtc(path));
        }).AllowPanel().AllowQueryToken();

        app.MapGet("/panel/devices", (
            PanelDeviceRegistry registry,
            Platform.Displays.DisplayTopologyService topology,
            Platform.Displays.TouchRoutingStatus touchRouting,
            Nexus.Service.Panel.Streams.StreamedPanelCoordinator streams) =>
        {
            var devices = registry.List().ToList();
            // Streamed panels (Kraken LCD, D213) have no curated device and no display
            // behind them, so the list is the only place their presence can be reported.
            var streamed = streams.LivePanelDeviceIds();
            if (streamed.Count > 0)
            {
                var monitors = streams.SecondaryMonitorStates();
                foreach (var device in devices)
                {
                    if (streamed.Contains(device.Id))
                        device.Streamed = true;
                    if (monitors.TryGetValue(device.Id, out var monitorState))
                        ApplyMonitorState(device, monitorState, streams);
                }
            }
            // displayAttached is response-only state for display-bound records
            // (promoted monitors): false hides the row while the monitor is
            // unplugged, null = topology unknown (no helper), so the UI keeps
            // showing the panel rather than flickering it away.
            if (devices.Any(d => !string.IsNullOrEmpty(d.DisplayId)))
            {
                MarkDisplayAttached(devices, topology.GetAttachedIds(), topology.OwnedVirtualDisplayId());
                foreach (var device in devices)
                {
                    if (!string.IsNullOrEmpty(device.DisplayId))
                        device.Warning = touchRouting.WarningFor(device.DisplayId);
                }
            }
            return Results.Json(
                new PanelDeviceListResponse { Devices = devices },
                AppJsonContext.Default.PanelDeviceListResponse);
        }).AllowPanel();

        app.MapPost("/panel/devices", (PanelDeviceCreateBody? body, HttpContext ctx, IServiceProvider sp, PanelDeviceRegistry registry, MultiplexHub hub) =>
        {
            var record = registry.Allocate(body?.DisplayName, body?.Capabilities);
            Nexus.Service.QSeries.QSeriesPortWatcher.NotifyTunnelRecordServed(ctx, sp);
            BroadcastDeviceChanged(hub, record.Id);
            return Results.Json(record, AppJsonContext.Default.PanelDeviceRecord);
        }).AllowPanel();

        app.MapGet("/panel/devices/{id}", (string id, HttpContext ctx, PanelDeviceRegistry registry, IServiceProvider sp, Nexus.Service.Panel.Streams.StreamedPanelCoordinator streams) =>
        {
            var record = registry.Get(id);
            if (record is null)
            {
                if (Nexus.Service.QSeries.QSeriesPortWatcher.NotifyTunnelRecordMissing(ctx, sp, id))
                {
                    ctx.Response.Headers[PanelSurfaces.SurfaceHeader] = PanelSurfaces.Q60;
                }
                return Results.NotFound(ApiResponse.Fail("device not found"));
            }
            // Persisted layout if present, else the surface-specific
            // starter. The starter isn't written back; it only persists once
            // the client posts an edit. Falls back to the y70 seed when the
            // device record has no capabilities yet (pre-handshake GETs).
            if (record.Layout is null)
            {
                record.Layout = PanelLayoutDefaults.WithStableIds(
                    PanelLayoutDefaults.StripSeedFor(record)
                        ?? PanelLayoutDefaults.ForSurface(record.Capabilities?.Surface ?? "y70"),
                    record.Id);
            }
            registry.Touch(id);
            Nexus.Service.QSeries.QSeriesPortWatcher.NotifyTunnelRecordServed(ctx, sp);
            if (streams.SecondaryMonitorStates().TryGetValue(id, out var monitorState))
                ApplyMonitorState(record, monitorState, streams);
            return Results.Json(record, AppJsonContext.Default.PanelDeviceRecord);
        }).AllowPanel();

        // Live slider step: puts the level on the backlight with no record write or broadcast, so a
        // drag stays cheap. The record POST commits the final value; a drag nobody finishes is
        // written to the record by the coordinator's idle sweep.
        app.MapPost("/panel/devices/{id}/backlight-preview", (string id, PanelDevicePatch body, PanelDeviceRegistry registry, Nexus.Service.Panel.Streams.StreamedPanelCoordinator streams) =>
        {
            var record = registry.Get(id);
            if (record is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));
            if (record.Capabilities?.SupportsBrightness != true || !body.LcdBrightness.HasValue)
                return Results.Json(ApiResponse.Fail("backlight_not_supported"), AppJsonContext.Default.ApiResponse, statusCode: 400);
            streams.PreviewBrightness(id, body.LcdBrightness.Value);
            return Results.Ok(ApiResponse.Ok("previewed"));
        }).AllowPanel();

        app.MapPost("/panel/devices/{id}", (string id, PanelDevicePatch body, HttpContext ctx, PanelDeviceRegistry registry, MultiplexHub hub, TokenService tokens, Nexus.Service.Panel.Streams.StreamedPanelCoordinator streams, Nexus.Service.Deck.ListedAppIds listed, Nexus.Service.Telemetry.ITelemetry telemetry, Nexus.Service.Panel.Streams.FanLcdPanelRotation screenRotation) =>
        {
            // A panel session may rearrange or remove the deck keys it has, but
            // authoring a key that opens a file, sends a key chord, types text or
            // plays an audio file is desktop-only: PanelDeckRoutes executes those
            // in the user's session on the panel's behalf.
            if (body.Layout is not null && !HasServiceToken(ctx, tokens)
                && Nexus.Service.Deck.DeckLayoutPolicy.IntroducesPrivilegedActions(
                    body.Layout,
                    // A patch that also turns the glass lands in the other orientation's slot, which this layout is not compared against.
                    body.Rotation.HasValue || body.Flip180.HasValue || body.Portrait.HasValue ? null : registry.Get(id)?.Layout,
                    listed.Snapshot()))
            {
                return Results.Json(ApiResponse.Fail("deck_action_requires_desktop"), AppJsonContext.Default.ApiResponse, statusCode: 403);
            }
            if (body.Layout is not null && RemoteAssistRequest.IsRepMarked(ctx)
                && Nexus.Service.Deck.DeckActionPolicy.IntroducesOsTouching(
                    body.Layout,
                    body.Rotation.HasValue || body.Flip180.HasValue || body.Portrait.HasValue ? null : registry.Get(id)?.Layout))
            {
                return RemoteAssistRequest.RefuseOsAction();
            }
            if (body.RestrictedMode.HasValue && !HasServiceToken(ctx, tokens))
                return Results.Json(ApiResponse.Fail("restricted_mode_requires_desktop"), AppJsonContext.Default.ApiResponse, statusCode: 403);
            if (body.Font is not null && !Nexus.Service.Panel.PanelFontValue.TryNormalize(body.Font, out _))
            {
                return Results.Json(ApiResponse.Fail("invalid_font"), AppJsonContext.Default.ApiResponse, statusCode: 400);
            }
            if (body.SkinOverrides is not null && Nexus.Service.Panel.PanelSkinOverrides.Validate(body.SkinOverrides) is { } skinOverridesError)
            {
                return Results.Json(ApiResponse.Fail(skinOverridesError), AppJsonContext.Default.ApiResponse, statusCode: 400);
            }
            if (body.Skin is not null && !Nexus.Service.Panel.PanelSkinValue.TryNormalize(body.Skin, out _))
            {
                return Results.Json(ApiResponse.Fail("invalid_skin"), AppJsonContext.Default.ApiResponse, statusCode: 400);
            }
            PanelDeviceRecord? before = null;
            if (body.Rotation.HasValue || body.Flip180.HasValue || body.Portrait.HasValue)
            {
                before = registry.Get(id);
                if (before is not null)
                {
                    if (!PanelRotation.TryResolve(before, body, out var resolved))
                    {
                        return Results.Json(ApiResponse.Fail("invalid_rotation"), AppJsonContext.Default.ApiResponse, statusCode: 400);
                    }
                    // A firmware-rotated screen takes the turn on its own settings; the record never stores it.
                    if (PanelRotation.IsFirmwareRotatedFamily(before.Capabilities?.Family)
                        && resolved is { } degrees
                        && degrees != before.Rotation
                        && !screenRotation.Set(id, degrees))
                    {
                        return Results.Json(ApiResponse.Fail("screen_unavailable"), AppJsonContext.Default.ApiResponse, statusCode: 409);
                    }
                }
            }
            before ??= registry.Get(id);
            var layoutsBefore = body.Layout is null ? null : registry.StoredLayouts(id);
            var updated = body.LcdBrightness.HasValue
                ? streams.CommitBrightness(id, () => registry.Patch(id, body))
                : registry.Patch(id, body);
            if (updated is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));
            // Registry mutations go through _store.Update -> OnChanged ->
            // ProfileManager.MarkDirty, so a look edit reaches the active
            // profile's Panels data on the next flush with no explicit pulse.
            if (body.SecondaryMonitor.HasValue)
            {
                streams.ApplySecondaryMonitor(updated.Id);
                streams.Wake();
            }
            // A glass turned into or out of the quarter class renders at another size: the next discovery pass re-mints its session.
            if (body.FpsCap.HasValue
                || (before is not null && PanelLayoutSlots.UsesPortraitSlot(before) != PanelLayoutSlots.UsesPortraitSlot(updated)))
            {
                streams.Wake();
            }
            BroadcastDeviceChanged(hub, id);
            if (body.Layout is not null)
            {
                // Compared slot to slot: a patch that also turns the glass lands in the other slot.
                var slotBefore = layoutsBefore is { } stored
                    ? (PanelLayoutSlots.UsesPortraitSlot(updated) ? stored.Portrait : stored.Landscape)
                    : null;
                Nexus.Service.Telemetry.AppLifecycleTelemetry.LayoutChanged(telemetry, slotBefore, updated.Layout);
            }
            return Results.Json(updated, AppJsonContext.Default.PanelDeviceRecord);
        }).AllowPanel();

        // Atomic active-page switch (used by cross-panel Deck "Panel page" keys).
        app.MapPost("/panel/devices/{id}/page", (string id, PanelPageSwitchBody body, PanelDeviceRegistry registry, MultiplexHub hub) =>
        {
            if (registry.Get(id) is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));
            if (body.Op is not ("goto" or "next" or "prev"))
                return Results.BadRequest(ApiResponse.Fail("invalid op"));
            if (registry.SetActivePage(id, body.Op, body.PageId))
                BroadcastDeviceChanged(hub, id);
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        }).AllowPanel();

        // Named personalization snapshots per panel. Dashboard-only, like the
        // lighting preset routes; PanelPresetSwitcher loads them on app focus.
        app.MapGet("/panel/devices/{id}/presets", (string id, PanelDeviceRegistry registry) =>
        {
            var presets = registry.ListPresets(id);
            if (presets is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));
            return Results.Json(presets, AppJsonContext.Default.PanelPresetsResponse);
        });

        app.MapPost("/panel/devices/{id}/presets", (string id, PanelPresetNameBody body, PanelDeviceRegistry registry, MultiplexHub hub) =>
        {
            var name = (body.Name ?? "").Trim();
            if (name.Length == 0)
                return Results.BadRequest(ApiResponse.Fail("preset name required"));
            var presets = registry.CreatePreset(id, name, out var capped, body.Fresh);
            if (capped)
                return Results.BadRequest(ApiResponse.Fail($"Preset cap of {PanelPresets.Cap} reached"));
            if (presets is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));
            if (body.Fresh)
                BroadcastDeviceChanged(hub, id);
            return Results.Json(presets, AppJsonContext.Default.PanelPresetsResponse);
        });

        app.MapPut("/panel/devices/{id}/presets/{presetId}", (string id, string presetId, PanelPresetNameBody body, PanelDeviceRegistry registry) =>
        {
            var name = (body.Name ?? "").Trim();
            if (name.Length == 0)
                return Results.BadRequest(ApiResponse.Fail("preset name required"));
            var presets = registry.RenamePreset(id, presetId, name);
            if (presets is null)
                return Results.NotFound(ApiResponse.Fail("preset not found"));
            return Results.Json(presets, AppJsonContext.Default.PanelPresetsResponse);
        });

        app.MapDelete("/panel/devices/{id}/presets/{presetId}", (string id, string presetId, PanelDeviceRegistry registry, MultiplexHub hub) =>
        {
            var presets = registry.DeletePreset(id, presetId);
            if (presets is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));
            // Deleting the loaded preset loads its neighbor into the live record.
            BroadcastDeviceChanged(hub, id);
            return Results.Json(presets, AppJsonContext.Default.PanelPresetsResponse);
        });

        app.MapPost("/panel/devices/{id}/presets/{presetId}/activate", (string id, string presetId, PanelDeviceRegistry registry, MultiplexHub hub) =>
        {
            var presets = registry.ActivatePreset(id, presetId);
            if (presets is null)
                return Results.NotFound(ApiResponse.Fail("preset not found"));
            BroadcastDeviceChanged(hub, id);
            return Results.Json(presets, AppJsonContext.Default.PanelPresetsResponse);
        });

        app.MapGet("/panel/devices/{id}/presets/{presetId}/export", (string id, string presetId, PanelDeviceRegistry registry, PanelBgLibrary bgLibrary,
            Nexus.Service.Persistence.IConfigStore store, Nexus.Service.Deck.DeckImageStore images) =>
        {
            var preset = registry.GetPresetForExport(id, presetId, out var surface);
            if (preset is null)
                return Results.NotFound(ApiResponse.Fail("preset not found"));
            var bytes = Nexus.Service.Profiles.PresetPackage.WritePanel(preset, id, surface, bgLibrary, store.Load().StreamDeck, images);
            var fileName = Nexus.Service.Profiles.PresetPackage.SafeExportFileName(preset.Name) + ".nexus-preset";
            return Results.File(bytes, "application/zip", fileName);
        }).LocalhostOnly();

        app.MapPost("/panel/devices/{id}/presets/import", async (HttpContext ctx, string id, PanelDeviceRegistry registry, PanelBgLibrary bgLibrary, MultiplexHub hub,
            Nexus.Service.Persistence.IConfigStore store, Nexus.Service.Deck.DeckImageStore images, Nexus.Service.Deck.ListedAppIds listed, TokenService tokens) =>
        {
            var record = registry.Get(id);
            if (record is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));

            var existing = registry.ListPresets(id);
            if (existing is not null && !Nexus.Service.Profiles.PresetListRules.Fits(
                    existing.Presets.Count, existing.Presets.Exists(p => p.Id == existing.ActiveId), PanelPresets.Cap))
            {
                return Results.BadRequest(ApiResponse.Fail(Nexus.Service.Profiles.PresetPackageError.CapReached));
            }

            using var body = await Nexus.Service.Profiles.PresetPackage.ReadRequestBodyAsync(ctx);
            if (body is null)
                return Results.BadRequest(ApiResponse.Fail(Nexus.Service.Profiles.PresetPackageError.InvalidFile));

            var read = Nexus.Service.Profiles.PresetPackage.Read(body, Nexus.Service.Profiles.PresetPackageKind.Panel, record.Capabilities?.Surface);
            if (!read.Ok)
                return Results.BadRequest(ApiResponse.Fail(read.ErrorCode!));

            if (RemoteAssistRequest.IsRepMarked(ctx)
                && (Nexus.Service.Deck.DeckActionPolicy.IntroducesOsTouching(read.Manifest!.Panel!.Layout, stored: null)
                    || Nexus.Service.Deck.DeckActionPolicy.IntroducesOsTouching(read.Manifest.Panel.PortraitLayout, stored: null)
                    || Nexus.Service.Profiles.PresetDeckBundle.IntroducesOsTouching(read.Manifest)))
            {
                return RemoteAssistRequest.RefuseOsAction();
            }

            var panel = read.Manifest!.Panel!;
            var isListed = listed.Snapshot();
            if (DeckImportPrivilege.Check(ctx, tokens,
                    Nexus.Service.Profiles.PresetDeckBundle.PrivilegedActions(read.Manifest, [panel.Layout, panel.PortraitLayout], isListed),
                    out var dropPrivileged) is { } refusal)
            {
                return refusal;
            }
            if (dropPrivileged)
            {
                Nexus.Service.Deck.DeckLayoutPolicy.StripPrivileged(panel.Layout, isListed);
                Nexus.Service.Deck.DeckLayoutPolicy.StripPrivileged(panel.PortraitLayout, isListed);
            }
            Nexus.Service.Profiles.PresetPackage.RestorePanelBgAssets(bgLibrary, id, read.PanelBgAssets, panel);
            Nexus.Service.Profiles.PresetPackage.RestoreDeckImages(images, read.DeckImages);
            var deckAdded = false;
            var result = registry.ImportPreset(id, panel, read.Manifest.Name, out var capped, ctx.Request.Query["liveName"].ToString(),
                s => deckAdded = Nexus.Service.Profiles.PresetDeckBundle.Restore(
                    s, read.Manifest, [panel.Layout, panel.PortraitLayout], dropPrivileged, isListed));
            if (deckAdded)
            {
                DeckRoutes.BroadcastPresetsChanged(hub, store);
            }
            if (capped)
                return Results.BadRequest(ApiResponse.Fail(Nexus.Service.Profiles.PresetPackageError.CapReached));
            if (result is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));

            BroadcastDeviceChanged(hub, id);
            return Results.Json(result, AppJsonContext.Default.PanelPresetsResponse);
        }).LocalhostOnly();

        // Mirrors PUT /devices/lighting-devices/layout-presets/{id}/apps, scoped
        // to one panel: the same app may also drive a lighting preset, a deck
        // preset, or another panel's preset.
        app.MapPut("/panel/devices/{id}/presets/{presetId}/apps", (
            string id,
            string presetId,
            Nexus.Service.Models.Devices.SetPresetAppsBody body,
            PanelDeviceRegistry registry,
            Nexus.Service.Activity.IShortcutsProvider shortcuts) =>
        {
            var current = registry.ListPresets(id);
            if (current is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));
            // Resolution can fail transiently, so a re-save keeps a name it
            // resolved before rather than downgrading it to empty.
            var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var preset in current.Presets)
            {
                foreach (var b in preset.Apps)
                {
                    if (b.ProcessName.Length > 0) known[b.Id] = b.ProcessName;
                }
            }
            var resolved = new List<PresetAppBinding>();
            foreach (var a in body.Apps)
            {
                if (string.IsNullOrWhiteSpace(a.Id)
                    || resolved.Exists(r => string.Equals(r.Id, a.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                var processName = DevicesRoutes.ResolveBindingProcessName(a.Id, shortcuts);
                if (processName.Length == 0 && known.TryGetValue(a.Id, out var previous))
                    processName = previous;
                resolved.Add(new PresetAppBinding { Id = a.Id, Name = a.Name, ProcessName = processName });
            }

            var presets = registry.SetPresetApps(id, presetId, resolved, out var conflict);
            if (conflict is { } c)
            {
                return Results.Json(
                    new Nexus.Service.Models.Devices.PresetAppConflictResponse
                    {
                        Error = true,
                        Msg = "app_already_bound",
                        AppName = c.AppName,
                        PresetName = c.PresetName,
                    },
                    AppJsonContext.Default.PresetAppConflictResponse,
                    statusCode: 409);
            }
            if (presets is null)
                return Results.NotFound(ApiResponse.Fail("preset not found"));
            return Results.Json(presets, AppJsonContext.Default.PanelPresetsResponse);
        });

        // Personalization reset: the record's layout/theme/background/widget
        // fields return to their just-allocated state (defaults reseed on the
        // next read) and every uploaded media asset is deleted. Identity,
        // display binding, capabilities, and hardware-scoped settings
        // survive. Dashboard-only (service token), same trust level as
        // deleting the device.
        app.MapPost("/panel/devices/{id}/reset", (string id, HttpContext ctx, PanelDeviceRegistry registry, PanelBgLibrary bgLibrary, MultiplexHub hub, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            var reset = ResetPersonalization(registry, bgLibrary, id);
            if (reset is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));
            BroadcastDeviceChanged(hub, id);
            return Results.Json(reset, AppJsonContext.Default.PanelDeviceRecord);
        });

        // Hardware-settings reset: everything the device's Settings tab
        // drives returns to defaults and is APPLIED to the hardware - Y70
        // brightness/orientation/screen + panel auto-launch, Q-series
        // brightness/orientation/screen/sleep-with-host, Xeneon Edge DDC
        // picture values - plus the record's monitor behavior
        // (ReserveMonitor/AutoOrient/KeepCursorOff/AlwaysOnTop). Personalization is untouched.
        // Factory reset: everything the user configured for this panel, plus the
        // panel's own software. Composes the personalization reset above and the
        // hardware reset below with an APK uninstall + reinstall, matching what
        // Nexus 2's factory reset did (it reset the Q60 hardware AND software
        // profiles alongside the uninstall). Q-series only - no other surface runs
        // an APK Nexus installs. Progress rides the shared flash status
        // (GET /devices/firmware/flash/status).
        app.MapPost("/panel/devices/{id}/factory-reset", (string id, HttpContext ctx, PanelDeviceRegistry registry, PanelBgLibrary bgLibrary, IConfigStore store, IServiceProvider sp, MultiplexHub hub, TokenService tokens) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            var record = registry.Get(id);
            if (record is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));
            if (!string.Equals(record.Capabilities?.Surface, PanelSurfaces.Q60, StringComparison.Ordinal))
                return Results.Conflict(ApiResponse.Fail("factory reset is only supported on Q-series panels"));

            // Start the flash first: it validates the panel is attached and takes
            // the flash gate, so a rejected request leaves the user's settings alone.
            var flasher = sp.GetRequiredService<Nexus.Service.Devices.Firmware.ApkFlasher>();
            if (!flasher.TryStartFactoryReset(out var error))
                return Results.Conflict(ApiResponse.Fail(error));

            // The flash is already running, so a throw here would leave the panel
            // wiped, the record half-reset, and clients never told. Broadcast
            // whatever landed and report the partial rather than a bare 500.
            try
            {
                ResetPersonalization(registry, bgLibrary, id);
                var streams = sp.GetService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>();
                if (streams is null)
                    registry.ResetHardwareSettings(id);
                else
                    streams.CommitBrightness(id, () => registry.ResetHardwareSettings(id));
                registry.Patch(id, new PanelDevicePatch { RestrictedMode = false });
                sp.GetService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>()?.ApplySecondaryMonitor(id);
                RestoreQSeriesDisplayDefaults(store, sp);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[panel] factory reset: host-side reset for '{id}' failed: {ex.GetType().Name}: {ex.Message}");
                BroadcastDeviceChanged(hub, id);
                return Results.Json(ApiResponse.Fail("the panel software is being reinstalled, but its settings could not be fully reset"), AppJsonContext.Default.ApiResponse, statusCode: 207);
            }
            BroadcastDeviceChanged(hub, id);
            return Results.Accepted(value: ApiResponse.Ok());
        });

        app.MapPost("/panel/devices/{id}/reset-hardware", async (string id, HttpContext ctx, PanelDeviceRegistry registry, IConfigStore store, IServiceProvider sp, MultiplexHub hub, TokenService tokens, CancellationToken ct) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            var resetStreams = sp.GetService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>();
            var record = resetStreams is null
                ? registry.ResetHardwareSettings(id)
                : resetStreams.CommitBrightness(id, () => registry.ResetHardwareSettings(id));
            if (record is null)
                return Results.NotFound(ApiResponse.Fail("device not found"));
            sp.GetService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>()?.ApplySecondaryMonitor(id);
            var screenRotation = sp.GetRequiredService<Nexus.Service.Panel.Streams.FanLcdPanelRotation>();
            if (PanelRotation.IsFirmwareRotatedFamily(record.Capabilities?.Family))
            {
                if (screenRotation.Set(id, 0))
                {
                    BroadcastDeviceChanged(hub, id);
                }
            }

            var surface = record.Capabilities?.Surface;
            var family = record.Capabilities?.Family;
            if (string.Equals(surface, PanelSurfaces.Y70, StringComparison.Ordinal))
            {
                var defaults = new Y70Settings();
                // AutoLaunch (which gates every panel kiosk) and AlwaysOnTop
                // are workstation-level, but their toggles live on the Y70
                // Settings tab and the Y70 is single-instance per host, so its
                // device reset owns them. Broadcast so open dashboards see the flip.
                store.Update(s =>
                {
                    s.Panel.AutoLaunch = new PanelSettings().AutoLaunch;
                    s.Panel.AlwaysOnTop = new PanelSettings().AlwaysOnTop;
                    s.Y70.CompatibilityRendering = defaults.CompatibilityRendering;
                    s.Y70.KeepCursorOff = defaults.KeepCursorOff;
                });
                PanelTopics.BroadcastPrefs(hub);
                var y70 = sp.GetRequiredService<Peripherals.Y70.IY70Provider>();
                y70.SetOrientation(defaults.Orientation);
                y70.SetForceOrientation(defaults.ForceOrientation);
                y70.ApplyEffectiveOrientation();
                y70.SetBrightness(defaults.Brightness);
                y70.SetToggle(defaults.ScreenOff);
            }
            else if (string.Equals(surface, PanelSurfaces.Q60, StringComparison.Ordinal))
            {
                RestoreQSeriesDisplayDefaults(store, sp);
                // The Q60 carries an AIO cooler, so its hardware settings include
                // the cooler's own firmware: turbo, the pump/fan curves, and the
                // LED animation. A serial failure must not sink the display half
                // that already landed, so it is logged rather than thrown.
                var cooler = sp.GetService<Peripherals.Hyte.QSeriesCooler.QSeriesCoolerHub>();
                if (cooler is not null)
                {
                    bool coolerOk;
                    try { coolerOk = cooler.ResetFirmwareToDefaults(); }
                    catch (Exception ex)
                    {
                        coolerOk = false;
                        ServiceLog.Warn($"[panel] reset-hardware: cooler firmware reset threw: {ex.GetType().Name}: {ex.Message}");
                    }
                    if (!coolerOk)
                        ServiceLog.Warn("[panel] reset-hardware: cooler firmware reset did not fully apply");
                }
            }
            else if (string.Equals(family, KnownPanelDisplays.XeneonEdgeFamily, StringComparison.Ordinal)
                && record.DisplayId is { Length: > 0 } displayId)
            {
                var xeneon = sp.GetService<Peripherals.Corsair.XeneonEdge.XeneonEdgeOrientationWorker>();
                if (xeneon is null || !await xeneon.RestoreDefaultsAsync(ct))
                {
                    // The record-side reset above already flushed; broadcast
                    // it so clients don't render a silently reverted record,
                    // then surface the DDC failure (the POST is idempotent,
                    // a retry re-runs everything).
                    BroadcastDeviceChanged(hub, id);
                    return Results.UnprocessableEntity(ApiResponse.Fail("hardware restore failed"));
                }
                registry.UpdateXeneonEdgeSettings(displayId, new XeneonEdgeSettingsDto
                {
                    Brightness = Peripherals.Corsair.XeneonEdge.XeneonEdgeDefaults.Brightness,
                    Backlight = Peripherals.Corsair.XeneonEdge.XeneonEdgeDefaults.Backlight,
                    Contrast = Peripherals.Corsair.XeneonEdge.XeneonEdgeDefaults.Contrast,
                    Red = Peripherals.Corsair.XeneonEdge.XeneonEdgeDefaults.Red,
                    Green = Peripherals.Corsair.XeneonEdge.XeneonEdgeDefaults.Green,
                    Blue = Peripherals.Corsair.XeneonEdge.XeneonEdgeDefaults.Blue,
                });
            }
            BroadcastDeviceChanged(hub, id);
            var updated = registry.Get(id);
            return updated is null
                ? Results.NotFound(ApiResponse.Fail("device not found"))
                : Results.Json(updated, AppJsonContext.Default.PanelDeviceRecord);
        });

        app.MapDelete("/panel/devices/{id}", (string id, HttpContext ctx, PanelDeviceRemover remover, TokenService tokens, Nexus.Service.Panel.Streams.StreamedPanelCoordinator streams) =>
        {
            if (!HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            if (!remover.Remove(id))
                return Results.NotFound(ApiResponse.Fail("device not found"));
            streams.ClearBrightnessPreview(id);
            return Results.Ok(ApiResponse.Ok("removed"));
        });
    }

    private static void ApplyMonitorState(PanelDeviceRecord device, string state, Nexus.Service.Panel.Streams.StreamedPanelCoordinator streams)
    {
        device.SecondaryMonitorState = state;
        if (state == Nexus.Service.Panel.Streams.SecondaryMonitorStates.InUse)
            device.SecondaryMonitorHolder = streams.MonitorOwner()?.Name;
    }

    private static void BroadcastDeviceChanged(MultiplexHub hub, string deviceId)
        => PanelTopics.BroadcastPanelDevice(hub, deviceId);

    /// <summary>Clears the record's personalization and its uploaded media. Null when the id is unknown.</summary>
    private static PanelDeviceRecord? ResetPersonalization(PanelDeviceRegistry registry, PanelBgLibrary bgLibrary, string id)
    {
        var reset = registry.ResetToDefaults(id);
        if (reset is null) return null;
        if (!bgLibrary.DeleteDeviceMedia(id))
            ServiceLog.Warn($"[panel] reset: media dir for '{id}' could not be fully removed");
        return reset;
    }

    /// <summary>
    /// Restores the Q60 host-side display settings. Property initializers carry
    /// the install defaults; the watcher diffs against confirmed state and applies.
    /// </summary>
    private static void RestoreQSeriesDisplayDefaults(IConfigStore store, IServiceProvider sp)
    {
        store.Update(s => s.QSeries = new QSeriesSettings());
        sp.GetService<Nexus.Service.QSeries.QSeriesPortWatcher>()?.AnnounceDisplayChange();
    }

    private static bool HasServiceToken(HttpContext ctx, TokenService tokens)
        => Auth.ServiceTokenRequests.HasServiceToken(ctx, tokens);

    // Windows/macOS wallpapers are always jpg; Linux serves the file as-is
    // (often png), so unmatched extensions keep defaulting to jpeg.
    private static string WallpaperContentTypeFor(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            _ => "image/jpeg",
        };
}
