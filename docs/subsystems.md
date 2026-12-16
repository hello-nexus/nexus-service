# Subsystems

Per-subsystem detail for `nexus-service`: routes, invariants, and security
notes that are too specific for the README. The generated route inventory is
`openapi.json`; WebSocket topics and cadence are in `network-transport.md`.
Paths below are relative to `src/`, except `data/` (repo root) and `db/` (the
runtime data directory).

## Monitoring

- Sensors: LibreHardwareMonitor on Windows, IOKit on macOS, sysfs/hwmon on
  Linux. CPU, GPU, RAM, network, disk, fan, temperature, FPS, battery
  (laptops), media sessions.
- Timeline events (app opens, admin elevations, USB attach/detach, user-typed
  notes) are collected by `Monitoring/Events/MonitoringEventCollector` into an
  append-only binary log and served over `GET`/`POST`/`DELETE /monitoring/events`
  for the graph's event lane. Privacy-capability access stays in its own store
  behind `GET /monitoring/privacy`.
- Per-drive SMART read intervals are configurable via
  `GET /monitoring/smart-poll` plus the `monitoring.smartPollSeconds`
  preference, applied through LibreHardwareMonitor's
  `StorageDevice.SmartUpdateCycleCount`. A SMART read is an ATA pass-through
  that reloads a parked head, which is why the interval is per drive.
- Performance overlay (Windows, off by default): settings at `GET`/`POST
  /perf-overlay` (`NexusSettings.PerfOverlay`, workstation-level) and
  `GET /overlay/perf` polled by nexus-overlay, which draws it natively and
  keeps it up while on. The Windows built-in hotkey `builtin:perf-overlay-toggle`
  (Ctrl+Alt+F10, nexus op `perfOverlayToggle`) flips the same `enabled`
  setting. The feed reuses the FPS ETW session (demand source `perf-overlay`,
  dropped while off) and a fixed present-timestamp ring for frame times,
  average and 1% low; temperature colors follow the built-in alert limits.
- Built-in hotkeys are seeded once (`HotkeySettings.DefaultsSeeded`); one added
  later is listed in `HotkeyDefaults.AddedLater` and seeded once more per
  install (`SeededLaterDefaults`), unbound if its combo is already taken, so a
  deleted or rebound built-in never comes back.
- Each 1 Hz history sample, appended event, and privacy-session upsert also
  pushes live on the `monitoring/history-tail`, `monitoring/events`, and
  `monitoring/privacy` WebSocket topics, alongside HTTP polling.

## Cooling

Fan curves, pump speed, and AIO control. The curve engine, calibration runner,
and safety limits live in `Cooling/`; each hub or cooler family contributes an
`ICoolingProvider` (Asiahorse Umbra, Corsair LINK, Galahad II, Kraken, Lian Li, Q-series
coolers, SL wireless, SmartHub, NP50, MiniHub, plus the OS-level Windows, macOS,
Linux hwmon, liquidctl and NVIDIA providers). `QSeries/` holds the transport to
Q-series screens.

## Lighting

- RGB via the bundled [headless OpenRGB](https://github.com/hello-nexus/openrgb-headless)
  child process (`Lighting/Rgb/`), plus first-party HYTE and Lian Li protocols.
- Hardware OpenRGB can only find when told it exists (QMK-OpenRGB keyboards,
  E1.31/WLED devices) is registered through `/devices/openrgb/manual-devices/*`,
  which can also adopt an existing OpenRGB install's registrations.
- Effects engine (`Lighting/Engine/`), zones and hub composition
  (`Lighting/Zones/`), LED mappings (`Lighting/Mappings/`), screen sync
  (`Lighting/Capture/`), audio sync, anime mode.
- 3D placement (`Lighting/Scene/`, `/lighting/scene*`): devices placed on
  surfaces of a desk scene (the PC case the Build portal exports, plus desk
  items) sample the effect canvas where a camera sees them. The scene lives in
  its own machine-local files; the view (on/off + camera) lives in settings and
  layout presets. Unplaced devices keep their 2D frame.
- Shared PC setup (`Lighting/Scene/PcSetup*`, `/system/setup`): one record
  (`pc-setup.json`, machine-local, revisioned) that the Build portal and the
  3D lighting scene share. Build writes the whole record (`PUT`); lighting may
  only move and turn existing items (`PATCH /system/setup/placements`). Once the
  record has resolved objects, `GET /lighting/scene` serves them in place of the
  scene file's objects. Changes ping the `system/setup` topic, and the record
  rides the manual profile Back up.
- Key reactions (`Lighting/KeyReactive/`, `/lighting/key-reactive*`): per-key
  keyboards light up as keys are pressed (ripple, sweeps, heatmap, sparks,
  lightning and more), painted by the engine over any effect. One config per
  physical device in `Lighting.KeyReactions`. On Windows the user-session
  helper reports key-downs through Raw Input while a board without its own key
  source has reactions on; the keeb reports its own presses (key-matrix
  callbacks) and is driven by those, also on macOS, and with no engine effect
  its writer has the overlay paint over black. Presses map to LEDs by the
  board's LED names (OpenRGB `Key: A`, the keeb's slot table) or by position.
- LAN smart lights (`Lighting/Smart/`): Hue, Nanoleaf, Govee drivers.

## Devices and peripherals

- `Devices/DeviceManager` aggregates every `IDeviceHandler` and coordinates
  USB enumeration into the unified device list; `Devices/Firmware/` handles
  updates from the firmware images embedded at build time (vendor files kept
  outside this repository; see the README's Build section). One handler is
  not a USB device: `SmbusDramHandler` lists the chipset SMBus (the DIMMs)
  so its Nexus Control toggle can silence every in-process SMBus consumer
  at once, LibreHardwareMonitor's SPD path and the OpenRGB DRAM detectors,
  for boxes where a vendor app such as iCUE owns that bus. It defaults off
  where that app is installed.
- First-party drivers under `Peripherals/`: HYTE Keeb, CNVS, hubs, Y70,
  Q-series; iBUYPOWER keyboards and mice; the Lian Li Uni fan family, Galahad
  II AIO, Strimer, SL wireless; Corsair iCUE LINK and Xeneon Edge; NZXT Kraken and RGB & Fan
  Controller (fans);
  iBUYPOWER AW5; Tryx; Nollie ARGB channel controllers (the 32-channel
  board's two Strimer connectors present as one port each, pre-wired with
  the Lian Li cable; what a board runs once Nexus lets go is set through
  `/devices/nollie`, `Routes/NollieRoutes.cs`); the Asiahorse Umbra (V1, V2) ARGB/PWM
  controller (`Peripherals/AsiahorseUmbra/`, `Routes/AsiahorseUmbraRoutes.cs`),
  whose LED zones and fan channel exist only in the modes that hand them to
  Nexus; the Logitech G560 speaker's G HUB pages (Acoustics, Surround
  sound) through Logitech's speaker audio effect and a HID++ subwoofer level
  (`Peripherals/LogitechAudio/`, `Routes/LogitechSpeakerRoutes.cs`,
  `/devices/logitech-speaker`, Windows only; a dev-tools simulator sits
  under `/dev/sim/logitech-speaker`). The curated
  supported-hardware catalogs sit behind `/peripherals/supported` and
  `/peripherals/all-supported`.
- `Conflicts/` detects competing vendor software, tracks which app owns a
  device, and can stop the competitor when the user opts in.

### Tryx Panorama AIO screen

Drives the Panorama cooler's screen (custom video upload + transcode, presets,
brightness, fan, sensor overlay) over CDC-ACM serial + ADB (`Peripherals/Tryx/`),
exposed as a first-party device through `/tryx/*` (`Routes/TryxRoutes.cs`);
media uploads via `POST /tryx/media`.

### Elgato Stream Deck and Deck Modes

- Native gen1 (BMP) and gen2 (JPEG) HID transports across all 18 catalog
  models, from the button-only families to the screenless Pedal, over the
  shared HID stack (`Peripherals/StreamDeck/`). Bench-verified on the Mini;
  the rest transcribed from the MIT python-elgato-streamdeck and
  elgato-streamdeck references.
- Dials, touch strip and screens: Plus and Plus XL (dials under an
  800x100 / 1200x100 touch strip), Neo (info screen and two touch keys),
  Studio (two dials with LED rings) and the Corsair Galleon 100 SD (screen
  and two dials). A `DeckPage` or folder carries `dials`; the connection
  worker dispatches turns, presses and touches (`StreamDeckConnectionWorker.
  Dials.cs`), `Rendering/DeckStripRenderer.cs` draws the segments, and
  `Deck/DeckDialValues.cs` reads and writes the controlled levels.
  `POST /streamdeck/dev/sim-input` drives the simulator's dials and strip.
- A physical deck (`streamdeck:<serial>`) and the panel's on-screen Deck
  widget (`widget:<panelWidgetId>`) are both deck INSTANCES that point at a
  host-wide, grid-independent preset (`Persistence/NexusSettings.cs`
  `StreamDeckSettings.Presets`/`Instances`; `Routes/DeckRoutes.cs` serves
  `/deck/presets[...]` and `/deck/instances[...]`). `DeckConfigNavigation.
  FitToGrid` projects a preset onto whatever grid an instance actually has -
  identity when the key count matches, otherwise trimmed/padded or chunked
  across synthetic next/prev pages. `Routes/StreamDeckRoutes.cs` keeps only
  the per-deck HID prefs (name/brightness/orientation/sleep), nav, and
  bench/simulator routes (test pattern, `dev/*` sim-press, simulate, models).
- `Rendering/DeckKeyRenderer.cs` renders every visible key's face
  (background, icon, label) service-side and caches the encoded wire bytes;
  `StreamDeckConnectionWorker` resolves each key through instance -> preset
  -> `FitToGrid` -> the renderer and broadcasts it on `streamdeckTiles`,
  matching the monitoring/weather tiles it already rendered.
- Bindings share the `DeckAction` union with the panel's Deck widget (`Deck/`),
  dispatched headlessly by `DeckActionExecutor`; `Routes/PanelDeckRoutes.cs`
  resolves a widget press the same way, fitted to `innerGridForSize(widget.
  size)`.
- A read-only importer (`Peripherals/StreamDeck/ElgatoImport/`,
  `GET`/`POST /streamdeck/elgato/*`) translates a local Elgato Stream Deck
  software profile (ProfilesV3 store) into a `DeckConfig` the caller saves as
  a preset via `POST /deck/presets`, without touching the Elgato install's
  own files.
- Key icons can be user-supplied images (`DeckIcon` kind `image`), stored
  content-addressed and served through `POST`/`GET /deck/images`
  (`Deck/DeckImageStore.cs`). A key bound to a URL shows that site's icon,
  fetched and cached per origin service-side via `GET /deck/site-icon?url=`
  (`Deck/SiteIconResolver.cs`), since a panel has no route to the internet. A
  key bound to an executable path resolves the file's icon through the same
  `GET /shortcuts/icon` a Start Menu app uses.

### Deck dispatch policy

A panel's own deck keys are dispatched the same way as a Stream Deck's: the
panel names a slot (`POST /panel/deck/dispatch`, `Routes/PanelDeckRoutes.cs`)
and the service executes the action stored in that panel's layout. The keys
that open a file, send a key chord, type text, or play an audio file never take
their file, keys, or text from the panel request. The raw routes
(`/system/open-path`, `/system/input/*`, `/system/audio/play`) are desktop-token
only, and a panel session cannot author such keys into its layout
(`Deck/DeckLayoutPolicy.cs`); it can only trigger the ones set up from the
desktop app.

## Diagnostics

Hardware failure surveillance (`Diagnostics/`, `/diagnostics/*`): SMART/NVMe
drive health, Windows event-log incidents (WHEA, bugchecks, TDRs, disk errors,
app and game crashes), GPU throttle telemetry via the driver's NVML, AIO pump
and fan stall detection, Windows Memory Diagnostic scheduling, and a PnP problem
sweep. Aggregated into per-component health verdicts with tray alerts and a
support-bundle ZIP export.

## Panels

- Pairs and serves the React panel UIs for the HYTE Y70 secondary touch panel,
  the mobile companion (`/panel/phone`), and Q-series on-device screens
  (`Panel/`).
- Streamed panels: panels rendered off-screen and piped as H.264 or raw BGRA
  frames to USB display devices through swappable transports
  (`Panel/Streams/`, `/panel/streams/*`). The renderer is the overlay's stream
  engine on Windows and the overlay helper on macOS
  (`Bundled/macos/overlay-helper/streamhost.swift`: an off-screen WKWebView
  captured by ScreenCaptureKit, raw frames only, needs the Screen Recording
  grant). Bulk-pipe screens open over WinUSB on Windows and IOUSBHost on macOS
  (`Peripherals/BulkPanels/`). A glass that reports touch (driver `HasTouch` plus
  a `CreateTouchDecoder`) streams its contacts back to the render host on
  `GET /panel/streams/{sessionId}/touch`; the Windows host replays them as CDP
  touch events, the macOS host as mouse events under `touchViaPointer=injected`. The ArtInChip D213 reference transport is
  dev-tools only.

## Apps and the store

- `Widgets/` hosts `nexus.app/1` SDK apps with sensor bindings and a sandboxed
  Web Worker runtime. Legacy `nexus.widget/2` manifests still load.
- `Store/StoreCatalogProxy` fetches the listing from the cloud API
  (`NEXUS_CLOUD_API` overrides the base) and rewrites asset URLs onto
  `/apps-api/store/media/*`: the CSP allows the catalog fetch (`connect-src`
  lists api.hellonexus.com) but `img-src` has no entry for
  assets.hellonexus.com.
- `Store/StoreInstaller` composes the artifact URL from the app id and version
  rather than trusting a URL from the response, verifies the download against
  the catalog's sha256 (a missing hash is refused; the size is checked only
  when the caller supplies a nonzero one), and extracts into a staging dir that
  is moved into place only after the unpacked `manifest.json` agrees on id and
  version.
- `Store/StoreEntitlements` is the account half: an install first asks the
  cloud for a download grant with the active account's token, so an install
  without a linked account is refused here (`sign_in_required`) rather than in
  the UI, and the grant's hash supersedes whatever the caller sent. It also
  serves Manage purchases, joining the account's cloud entitlements with what
  is on disk.
- Routes: `GET /apps-api/store/apps`, `GET /apps-api/store/apps/{appId}`,
  `GET /apps-api/store/media/{**path}`, `POST /apps-api/store/install`,
  `GET /apps-api/store/library` (`Routes/AppRoutes.cs`).

## Activity and integrations

- Screen time, app detection, shortcuts (`Activity/`); installed-game catalog
  for Steam, Epic and Ubisoft with a per-game FPS session recorder (`Games/`,
  `Fps/`, Windows).
- Steam, Discord (Rich Presence), OBS, Twitch (anonymous IRC-over-WS chat
  reader + emote CDN proxy, fanned out on `twitch/chat/{channel}`), and Home
  Assistant (`Integrations/HomeAssistant/`, `GET`/`POST /home-assistant/*`):
  light/switch entities plus any entity a fetched Lovelace dashboard references
  (`GET /home-assistant/dashboards`, `/dashboard?id=`, served over a short-lived
  second WebSocket), with state broadcasts coalesced on the `homeAssistant` topic.
- Focus modes (`FocusModes/`, `/api/focus*`, live on the `focus` topic): a
  named mode activates on a trigger (a catalog game's process, OBS
  streaming/recording, or by hand), holds native notifications for release
  afterwards, and defers periodic cloud egress (heartbeat, telemetry flush,
  fleet retries, FPS upload, OTA polling, cloud device reports). An opt-in
  extra puts every Nexus-rendered panel display to sleep. One mode is active
  at a time, by list order.
- Calendar (`Calendar/`, `/api/calendar/*`, live on the `calendar` topic, a
  revision ping with no event data): read-only subscriptions to ICS feed URLs.
  Sources live in `<NexusRoot>/calendar/sources.json` (not `NexusSettings`, so
  support bundles, settings exports and cloud backup never see them); the URL
  is stored through `SecretProtector` and no route returns it, only its host.
  `CalendarSyncWorker` ticks every 30 s and syncs what is due (service-wide
  interval of 5, 15, 30 or 60 min; exponential backoff to 2 h on errors; manual
  refresh throttled to 30 s). Parsed feeds are cached per source and read on
  startup; recurrence is expanded at query time from the cached masters, so
  any range works. Titles, locations, notes and URLs are never logged: a sync
  logs only the source id, status code, byte count and error code. The hand
  written parser (`Calendar/Ics/`) resolves TZIDs through the host database,
  a Windows/IANA name map, then the feed's own VTIMEZONE, because invariant
  globalization drops the ICU id conversion on Windows.
- Reminders (`Reminders/`, `/api/reminders/*`, live on the `reminders` topic, a
  revision ping with no data): local lists and items, no external sync. The
  store lives in `<NexusRoot>/reminders/reminders.json` (not `NexusSettings`)
  and every mutation is written atomically under a single lock before it is
  acknowledged. A failed write rolls the change back and the route answers 500
  `saveFailed`, with no topic ping (a staged `.tmp` left by the failed write is
  deleted). One invariant governs loading: a file that exists is never
  overwritten or seeded over unless it parsed into a usable store (at least one
  list) or was moved aside as `.corrupt-*` first. A missing or unusable main
  file is replaced by promoting, with a move, the `.bak` (the last acknowledged
  state), else the staged `.tmp` (an unacknowledged attempt, used only when no
  usable `.bak` exists; a failed File.Replace can leave one after the client got
  `saveFailed`). The other sibling stays in place. Unusable
  siblings are moved aside too. The seed is written only when main, `.tmp` and
  `.bak` are all absent. A file that cannot be read (a lock,
  access denied) or cannot be moved aside is left untouched and the routes
  answer 503 `unavailable` for reads and writes until a later load succeeds; the
  load is retried lazily on requests, at most once per 10 s by monotonic time,
  so a cleared lock recovers without a restart. A fresh store seeds one list
  named Reminders. All routes are panel reachable so phones and panels can tick
  items off. Caps: 100 lists, 5000 items, 500 char titles, 10000 char notes,
  100 char list names, 2048 char URLs, `order` 0 to 1000000. URLs must be
  http or https; a list icon is a Lucide-style name (letters, digits, `-`, `_`) or
  `emoji:<glyph>` (glyph capped at 32 UTF-16 code units, ZWJ, variation selectors and tag
  characters allowed inside a sequence but not alone; no control, whitespace,
  invisible formatting, unassigned or private-use characters), 64 characters in all; the last
  list cannot be deleted. A reorder must name exactly the list's current items
  or it fails `stale`. Titles, notes and URLs are never logged.
- Volume mixer (`Audio/AudioMixerService.cs`, `/system/audio/mixer/*`, live on
  `audio/mixer`): per-application levels on the default output, one strip per
  process. Windows only: the Core Audio session walk runs in the user-session
  helper, since Session 0 sees none of the interactive session's audio.
  Levels are remembered by process name and re-applied when the app next
  plays; named presets apply a whole set at once. The device list
  (`/system/audio/devices`) also carries the default output's spatial sound
  state (Windows Sonic, Dolby Atmos, DTS:X), switched via
  `/system/audio/spatial` through the undocumented `IPolicyConfig` in
  `Activity/WindowsAudioDeviceProvider.cs`; unsupported elsewhere.

## Remote access and pairing

- Local TLS on `:9443` with SPKI-pinned client sessions (the mobile apps and
  the dashboard), 6-digit pair codes with SAS verification, host-side approval
  (the pending request is visible to desktop sockets only, and only the phone
  that submitted the code can confirm it).
- `/pair` and the desktop token are honored only from loopback AND under a
  Host header naming this machine (localhost, an IP literal, or the machine
  name), so a browser page whose domain was DNS-rebound to 127.0.0.1 cannot
  fetch the token.
- A relayed phone session reaches exactly the `.AllowPanel()` routes a LAN
  phone session reaches.
- Relay client (`Relay/`) so the phone panel keeps working away from the LAN;
  the nearest regional relay is picked via the cloud API. An opportunistic
  WebRTC DataChannel direct P2P upgrade (`Rtc/`, STUN only, signaled over the
  relay tunnel via `POST /rtc/offer`) drops the relay hop once a direct path
  exists.
- Every sealed session channel (relay, LAN `/secure-tunnel`, direct; the
  one-shot pair-claim frame stays v1) runs the protocol-v2 in-band rekey: the
  client's first sealed frame is `{"c":"hello2"}`, the host answers with a
  sealed 16-byte nonce, and both switch to a key derived from the session root,
  the client salt and that nonce (`Relay/SealedChannelKeys.cs`), so a recorded
  connection cannot be replayed against a later one. A v1 client is still
  served on the connection key until `SealedChannelKeys.RequireRekey` is
  turned on.
- Webcam (`Webcam/`): the mobile companion streams its camera into an OS
  virtual camera device, with per-OS backends.

## Cloud accounts

Optional Nexus account (email/password). The service holds the tokens and
backs this machine's profile library up to the account (debounced push,
revision-based conflict resolution) and reports device specs, all through
local `/cloud/*` routes (desktop-bearer only, never exposed to a paired
phone). Profiles are keyed per machine, so a sync pass only touches rows this
machine owns; copying config between machines is an explicit import
(`/cloud/profiles/library` to browse, `/cloud/profiles/import` to apply,
`DELETE /cloud/profiles/{installId}/{profileId}` to remove) that overwrites
only the categories the user picks.
Sync payloads carry the shareable categories only: no integration credential
and no machine-scoped state leaves the box. `NEXUS_API_BASE` overrides the API
base URL, except in an internal-alpha build, which always uses production.

The refresh token is the only account credential on disk. On Windows it is
DPAPI-protected. On macOS the service can read a token sealed with AES-GCM
under a key held in the user's login Keychain (`Security/MacLoginKeychain.cs`,
`MacKeychainTokenCipher.cs`); sealing new tokens is off unless
`NEXUS_KEYCHAIN_TOKENS=1`, because a build without the reader would present
the sealed text as the token and be signed out. With it on, tokens stored
plain are sealed at the first refresh, and a Keychain that cannot be used
leaves them plain. The Keychain item is bound to the build's code signature:
a build signed with another identity cannot open it, and an account whose
token it sealed is signed out there. A locked Keychain is treated as the
cloud being unreachable and the account is kept. On Linux the token stays
plain.

In dev-tools and internal-alpha builds the account's subscription is managed
through `/cloud/billing/*` (`CloudBillingService`): each call is relayed to `nexus-api`'s `/billing/*` as
the active account, and the cloud's status and body come back untouched,
except that a missing or ended cloud session answers 403 `no_session`, never
401, which the dashboard reserves for its own pairing token. The
service keeps only the last billing summary, to know whether the account may
use paid features. Card entry never happens in the app's own origin: it is either a hosted
checkout page opened in the default browser, or the checkout page the cloud
API serves, shown in a frame. For the frame these builds add the cloud API's
origin to the page policy's `frame-src`; a release build's policy is unchanged.

## AI Integration

- An in-process MCP (Model Context Protocol) server, off by default (`Mcp/`,
  tools in `Mcp/Tools/`), lets an AI client read this PC's telemetry,
  diagnostics (health verdict, SMART, GPU throttling, crash incidents, driver
  problems, conflicts, updates) and history (sensors, temperatures, apps,
  screen time, game FPS sessions), and control cooling, lighting and profiles,
  over a dedicated listener speaking Streamable HTTP, loopback unless the
  user opts into remote connections (`AllowRemote`, then all interfaces).
- A bearer token separate from the dashboard's pairing token; per-capability
  consent (telemetry, cooling, lighting, profiles, history) checked live on
  every call; every non-read-only call audited to an append-only binary log
  (`db/ai-history/events.log`). Configured via `/ai/status`, `/ai/config`,
  `/ai/token/rotate` (`Routes/AiRoutes.cs`). User guide:
  https://hellonexus.com/docs/guides/ai/mcp-server.
- Local assistant (dev-tools and internal-alpha builds only; a release build
  compiles out its DI registration and routes): a natural-language query bar backed by a
  self-managed [Ollama](https://ollama.com) runtime and a small local model,
  off until the user installs it (`Mcp/Assistant/`). The service downloads the
  official portable Ollama archive over HTTPS, verifies its SHA-256 against
  the release's published `sha256sum.txt`, and supervises `ollama serve` as a
  loopback child. Reusing an Ollama already on the PC is an explicit opt-in
  (`POST /ai/assistant/runtime/use-system`, `AiIntegration.UseSystemOllama`);
  off, the service never probes or adopts a foreign listener, since the
  adopted runtime receives every prompt and drives every tool call. Runtime
  and model data live under the data dir's `assistant/` subfolder; on Windows
  the runtime dir is ACL-locked to SYSTEM + Administrators before anything is
  extracted or launched. A query builds tool definitions from the same
  `McpToolRegistry` the MCP listener uses and runs every tool call through it,
  so the same consent and audit gate applies. Surfaced at `/ai/assistant/*`
  (`Routes/AiAssistantRoutes.cs`) with progress on the `aiAssistant` topic.
- Wingman Pro (dev-tools and internal-alpha builds carrying the build
  credential only): the
  Wingman agent's cloud provider (`Wingman/NexusCloudWingmanProvider.cs`). The
  model runs behind `nexus-api`'s metered `POST /ai/v1/messages` on the
  signed-in account's subscription; the tool loop stays in the service, so
  tool calls run through the same `McpToolRegistry` gate. The question, the PC
  snapshot and tool results leave the machine for that request. Availability
  and the allowance meter come from the account's billing summary and are
  reported on `GET /wingman/status`.

## Lifecycle

Windows service install, scheduled-task launcher and system tray; macOS
launchd; a Linux root systemd daemon that adopts the login session for tray
and media. Single instance, self-elevation when needed (`Lifecycle/`). The
user-session helper (`Helper/`) runs the work Session 0 cannot do on Windows:
audio sessions, screen capture, process actions and shortcuts. `Migration/`
imports Nexus 2 personalization and FanControl configurations.
