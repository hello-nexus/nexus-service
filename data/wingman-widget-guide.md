NEXUS WIDGET AUTHORING GUIDE FOR WINGMAN (SDK 0.8.0)

Generated from the same source as the public Nexus app developer guide, so it matches the host that serves it. A name that is not listed here does not exist: do not guess components, props, icons, actions or capabilities.

You write one plain ES module (widget.mjs source) and a few manifest fields. The service validates, installs and serves it. The user previews it live in Nexus and adds it to a screen where they want it. Call create_widget with the fields below; never write a manifest yourself.

RUNTIME CONTRACT
- The code runs in a sandboxed worker. NO import or export statements, no bare imports, no dynamic import. Read everything from the global:
  const { SDK, UI, React } = globalThis.__nexusRuntime;
- Register once with SDK.mount(App), or SDK.mount({ cell: Tile, page: Page }). There is no default export. Without a mount() call the tile renders blank and create_widget rejects the source.
- No JSX. Use React.createElement (alias it: const h = React.createElement). React hooks (useState, useEffect, useRef, useMemo, useCallback) come from React; Nexus hooks come from SDK.
- No DOM, window, document, fetch, localStorage or XMLHttpRequest. Use the SDK hooks and UI components.
- Style only through semantic props (tone, size, weight, gap, padding). There is no style or className, and no raw HTML elements.
- A handler prop is onPress (not onClick); Input uses onValueChange. A function cannot be passed for a prop that is data.
- Colors follow the user's theme. Use a tone token, never a hardcoded color. A prop of kind color takes a tone token or a hex string; a prop of kind tone takes tokens only.
- tone tokens: text | text-dim | text-faded | accent | accent-deep | accent-glow | good | warn | bad | border | bg-card | currentColor
- Hooks return what their description says: useSensor returns a reading object ({ value, formatted, name, units, ... }) or undefined, never a number. useSettings() is read only. Guard every value that can be undefined.
- Use h(UI.Stack, props, ...children). Give the root Stack grow: true so it fills the tile.

SDK (SDK.*)
- useSettings<T = Record<string, unknown>>(): T: Widget settings (host-pushed, live).
- useSize(): { width: number; height: number }: Current rendered pixel size of the widget tile (host-pushed on resize).
- useSurface(): 'cell' | 'page': Which surface this render drives: 'cell' (panel tile) or 'page' (expanded full view). Static for the render. Lets a single component branch its layout; mount({ cell, page }) is the alternative when the two trees diverge a lot.
- usePreview(): boolean: Catalog preview render: host I/O is stubbed; render co-located sample data.
- useDisplay(): WidgetDisplay: This tile's shape and the operator's input method at this panel surface. Live: a promoted monitor's touch digitizer can be detected after this worker spawns, so the host may push a later change. A widget uses this to skip drag/hover affordances on a touch-only or no-input (display-only) surface, or to lay out inside a round mask. Preview always reports rect/pointer.
- useLocale(): string: Nexus's UI language as a BCP 47 tag ('en', 'de', 'pt-BR', 'zh-CN', ...), updated when the user switches it.
- useLocalState<T extends object>(defaults: T): [T, (next: Partial<T>) => void]: Per-instance local state bag. Persisted by the host across reloads; the setter merges, doing a shallow `localUpdate`-style merge.
- useTick(intervalMs: number | null): number: Re-render on an interval (the SDK's ticking primitive). Pass null to stop. Returns the current epoch ms at render time.
- useSensor(id: string): unknown [needs capability sensors.read]: Subscribes to sensor readings matching `id` (a glob; needs a matching `sensors.read` grant). Returns the latest reading object `{ id, name, type, units, value, formatted, parentId, parentName, timestamp }`, not a number, and `undefined` until the first reading arrives or when nothing matches. Typed `unknown`: narrow it before use.
- useSensors(pattern: string): SensorReading[] [needs capability sensors.read]: Subscribes to every sensor matching the glob `pattern` (needs a matching `sensors.read` grant) and returns all current matches as a list sorted by `id`: `{ id, name, type, units, value, formatted, parentId, parentName, timestamp }`. A sensor that stops reporting drops out of the list. Empty until the first frame arrives or when nothing matches.
- useFetch<T = unknown>(url: string | null, opts?: { refreshMs?: number }): { data: T | undefined; error: unknown; loading: boolean } [needs capability net.fetch]: Brokered HTTPS fetch through the host proxy (needs the net.fetch grant).
- useDispatch(): (action: string, args?: Record<string, unknown>) => Promise<unknown> [needs capability dispatch]: Emit a gated host action (see the dispatch action list). Returns the dispatch result so callers can await it; fire-and-forget is fine too.
- useHostAction<T = unknown>(action: string, opts?: { args?: Record<string, unknown>; refreshMs?: number }): { data: T | undefined; loading: boolean } [needs capability dispatch]: Host-action data source: poll a dispatch action on a refresh schedule and surface its `result`. Mirrors a `host` action poll - the way first-party widgets read host-internal state (e.g. screentime.today, the displays list) that isn't a sensor or a public HTTPS endpoint. The action must be in the manifest's capabilities.dispatch allowlist.
- useTopic<T = unknown>(name: string): { data: T | undefined; error: string | undefined; loading: boolean } [needs capability dispatch]: Push data source for the non-sensor state a dispatch read action returns. `name` is the read action it mirrors (`media.nowPlaying`, `displays.list`, `lighting.state`, `cooling.state`, `audio.volume`, `audio.mixer`, `profiles.list`, `focus.state`, `fps.current`, `homeAssistant.entities`) and needs that same action in `capabilities.dispatch`; `data` has the action's `result` shape, delivered when Nexus announces a change. An unknown or ungranted topic leaves `error` set.
- useLatest<T>(value: T): { current: T }: A stable ref to the latest value (helper for event handlers).
- useAppData<T>(key: string, initial: T): { value: T; ready: boolean; revision: number; update: (fn: (current: T) => T) => Promise<boolean>; put: (baseRevision: number, data: T) => Promise<AppDataCasResult<T>>; } [needs capability appData]: Generic per-app JSON document of the ACTIVE profile, shared by every running instance of this app (see the nexus.app/1 `appData` capability); switching profile remounts the app against that profile's document. `value` is `initial` until the first read arrives (`ready` false); a push from another instance replaces `value`/`revision` live. A failed initial read retries with backoff on its own, except a permanent error (400/403/404), which leaves the widget at `ready: false` rather than spin forever on a request that can't succeed.
- request(url: string, init?: RequestInit): Promise<Response> [needs capability net.fetch]: Imperative brokered HTTPS request - for multi-step flows (e.g. geolocate then fetch forecast). Routes through the host's SSRF-guarded proxy; needs the grant.
- clamp(value: number, lo: number, hi: number): number: Limits `value` to the range `lo` to `hi`.
- pct(value: number, lo: number, hi: number): number: Where `value` sits between `lo` and `hi`, as a fraction from 0 to 1 (0 when `lo` equals `hi`).
- formatDuration(ms: number, mode: 'auto' | 'hms' | 'ms' | 'hmsAuto' | 'hundredths' | 'msHundredths' = 'auto'): string: ms -> "H:MM:SS" / "MM:SS" / ".HH" depending on mode.
Also available from SDK: clamp, pct, formatDuration(ms, 'hmsAuto'). Not available to Wingman widgets: useAudio, track.

UI COMPONENTS (UI.*)
Props are listed as name, then =values for an enum, =kind otherwise; * marks a required prop. The icon prop takes a name from the icon list below.
### Layout
- Stack(direction=row|column, gap=number, padding=number, align=start|center|end|baseline|stretch, justify=start|center|end|between|around, wrap=boolean, grow=boolean, flex=number, basis) takes children: Flexbox row or column. The basic layout container.
- Grid(columns=number, rows=number, gap=number, padding=number, align=start|center|end|baseline|stretch, justify=start|center|end|between|around, grow=boolean) takes children: CSS grid container.
- Frame(padding=number, gap=number, direction=row|column, align=start|center|end|baseline|stretch, justify=start|center|end|between|around, tone=color, radius=number, border=boolean, grow=boolean, image) takes children: A box with a tone background, border, radius and optional cover image.
- Spacer(size=number): Empty space. With `size` a fixed gap in pixels, without it flexible space that fills the remainder.
- Divider(tone=color): A horizontal rule.
- Layer(grow=boolean, padding=number, aspect=string | number, tone=color, radius=number, interactive=boolean, gestures=boolean; events onPress) takes children: A clipped, positioned stage. `Sprite` and `Manipulable` children place themselves freely and may overlap. `onPress` reports a layer-local `{ x, y }`. With `gestures`, drag, pinch and twist edit `Manipulable` children.
- Scroll(direction=vertical|horizontal|both, gap=number, padding=number, grow=boolean) takes children: A scrollable container. Use it for any list longer than the tile.
- Animate(kind=fade|slide-up|slide-down|scale, duration=fast|normal|slow, delay=number, show=boolean, trigger=string | number, grow=boolean) takes children: Plays an enter animation on its children, and an exit animation when `show` turns false.

### Content
- Text(value=string | number, tone=color, size=number | string, weight=light|regular|medium|semibold|bold|black, align=start|center|end|baseline|stretch, transform=none|uppercase|lowercase|capitalize, mono=boolean, opacity=number, letterSpacing=number, lineHeight=number, tabular=boolean, truncate=boolean, copyable=boolean, fit=boolean, maxLines=number, href) takes children: One run of text. Pass `value` or children. Nest `Text` runs (and `Icon`s) inside one `Text` to mix weight, color and glyphs in a single wrapping line; each nested run is inline. `href` makes a link run. `tabular` keeps ticking digits from reflowing, `fit` scales one line to its box and `maxLines` clamps a wrapped run.
- Icon(name=icon, size=number, tone=color, weatherCode=number, night=boolean): A glyph by lowercase name from the list under Icon names, or a weather glyph from a WMO code with `weatherCode`.
- Image(src*, alt, fit=cover|contain|fill|none, radius=number, width=number, height=number, aspect=string | number, tone=color, pixelated=boolean): An image from an `https:`, `data:` or `blob:` URL, or an app asset.
- Video(src*, fit=cover|contain|fill|none, radius=number, width=number, height=number, aspect=string | number, tone=color, loop=boolean): A looping, muted, inline video from an `https:`, `data:` or `blob:` URL.
- YouTube(videoId*, autoplay=boolean, title, radius=number): A YouTube embed player by video id, 16:9 and as wide as its parent.
- Sprite(src*, frame=number, cols=number, cw=number, ch=number, x=number, y=number, z=number, scale=number, flip=boolean, opacity=number, pixelated=boolean, alt, glide=fast|normal|slow): One cell of a sprite atlas, placed inside a `Layer`. Ship the atlas once as a `data:` URL and animate by changing `frame`.
- Card(title, subtitle, interactive=boolean, icon=icon, compact=boolean, selected=boolean, pressed=boolean, truncateSubtitle=boolean, fillHeight=boolean; events onPress, onLongPress) takes children: A surface with an optional title and subtitle. With `interactive` it is pressable.
- Badge(label*, tone=color, icon=icon, filled=boolean, uppercase=boolean, compact=boolean, size=caption|small, iconPosition=start|end, tooltip={ title?: string; body: string }; events onPress): A small status pill. With `onPress` it is a button.
- Empty(title*, hint, icon=icon, compact=boolean, hero=boolean, actionLabel; events onPress): An empty-state block with a title, a hint and an icon, and an optional action button.
- Section(title*, grow=boolean) takes children: A titled group of children.
- Avatar(name*, src, size=number): A circular picture, or the name's initial when there is none.
- Stat(label*, value*=string | number, tone=color): A boxed value over a label. Put several in a `Grid`.
- InfoRows(rows*=InfoRow[], variant=list|zebra): Label and value rows from a data array. `list` is a bordered list, `zebra` wraps long values.
- InfoTip(message*, side=top|bottom|left|right, tone=warning|critical): A small info glyph; its message shows on hover, focus or tap. Keep it to one sentence.
- Notice(tone*=info|warning|critical, role=alert|status, actions=NoticeAction[], dismissible=boolean; events onAction, onDismiss) takes children: An inline notice block with a level, a message, optional action buttons and an optional close button.
- SettingRow(label, description, icon=icon, state=SettingRowState, disabled=boolean) takes children: A settings row: label, description and state chip on the left, a child control on the right.
- StatusRow(name*, subtitle, icon=icon, value, note, chip=StatusRowChip, toggle=boolean, selected=boolean, dimmed=boolean, danger=boolean; events onPress, onToggle): One list row for a monitored thing: name, status chip, reading and an optional switch.
- Markdown(value*, tone=color, size=number | string): Markdown text drawn by the host: paragraphs, headings, lists, bold, italic, code and https links. No HTML, no images.

### Data visualization
- Ring(value*=number, min=number, max=number, label, sublabel, tone=color, thickness=number, smooth=boolean) takes children: A circular progress ring with a centered label. Children draw in the center as well.
- Bar(value*=number, min=number, max=number, tone=color, label, smooth=boolean): A horizontal progress bar.
- Range(lo*=number, hi*=number, min=number, max=number, gradient=temp|accent, glow=boolean, height=number, radius=number, smooth=boolean): A bar that shows a low-to-high span on a scale, for example a temperature range.
- Gauge(value*=number, min=number, max=number, tone=color, label, sublabel, smooth=boolean): A 270 degree arc meter.
- Sparkline(values*=number[], min=number, max=number, tone=color, height=number, fill=boolean, strokeWidth=number, sampleCount=number): A bare single-series polyline.
- Chart(series*=ChartSeriesInput[], min=number, max=number, height=number, gridlines=boolean, tone=color, axes=boolean, mode=line|bar, legend=boolean, xFormat=time|date|datetime|number, unit, decimals=number, xTicks=number, yTicks=number, yDomain=[number | null, number | null], thresholds=ChartThreshold[], bands=ChartBand[], yAxisSide=left|right, fillGradient=boolean, selectedT=number, baseline=number; events onPointClick, onRangeSelect): A multi-series line and area chart. Set `axes` (or a bar `mode`) for axes, a hover tooltip, a legend, thresholds, bands and bars.

### Input
- Spinner(size=number, tone=color): A loading arc.
- Slider(value*=number, min=number, max=number, step=number, tone=color, label, disabled=boolean, trackFill=boolean | number, orientation=inline|stacked|bare, thumbIcon=icon, marks=SliderMark[], info, editable=boolean, showRange=boolean, zeroMarker=boolean, marker=number, band=[number, number], fillCap=number, format=percent|int|decimal1|decimal2, unit; events onInput, onChange): A value slider. `onInput` fires continuously while dragging, `onChange` on release.
- Button(label, tone=tone, variant=solid|soft|ghost, disabled=boolean, icon=icon, size=sm|md|lg, href, loading=boolean, pill=boolean, status=online|offline; events onPress, onLongPress) takes children: A button. With `href` it also opens an `https:` link in the system browser on press.
- Stepper(value*=number, min=number, max=number, step=number, label, disabled=boolean, orientation=vertical|horizontal, pad=boolean; events onChange): A numeric up and down control.
- Manipulable(id*, size=number, z=number, minScale=number, maxScale=number, editable=boolean, selected=boolean, alt, glide=fast|normal|slow, x*=number, y*=number, scale*=number, rotation*=number; events onPress, onChange, onRemove) takes children: A child of a `Layer` with `gestures` that the user can drag, pinch and twist. Reports its normalized transform.
- Input(value, placeholder, type=text|number|search|password, disabled=boolean, maxLength=number, tone=color, align=start|center|end|baseline|stretch, size=sm|md, mono=boolean, invalid=boolean, sanitize=digits|integer|decimal; events onValueChange, onEnter, onLeave, onFocused): A text input. Typing is local; read it through `onValueChange`. `value` only sets it programmatically.
- Toggle(value=boolean, disabled=boolean, label, showLabel=boolean, size=md|sm, mixed=boolean; events onChange): A boolean switch; `showLabel` draws its label beside it. Use it for every on and off setting.
- Segmented(options*=SegmentedOption[], value, disabled=boolean; events onChange): A row of icon and label pills, one active at a time.
- Select(value, options*=SelectOption[], placeholder, disabled=boolean, accentValue=boolean, triggerIconOnly=boolean, ariaLabel; events onChange): A dropdown of `{ value, label }` options.
- ChipGroup(value=string | string[], options*=ChipGroupOption[], disabled=boolean, multiple=boolean, wrap=boolean, fullWidth=boolean, ariaLabel; events onChange, onChangeMultiple): A row of selectable chips: one active at a time, or several with `multiple`.
- Color(value*; events onPreview, onChange): The native HSV color picker with a hex field.
- Curve(points*=CurvePoint[], xmin=number, xmax=number, ymin=number, ymax=number, tone=color; events onPreview, onChange): A draggable X and Y curve editor. Drag a point, double-click to add, right-click to remove.
- CopyButton(value*, size=sm|md): A ghost icon button that copies `value` to the clipboard on press.
- Checkbox(value=boolean, disabled=boolean, label*; events onChange): A labelled tick box, for a choice inside a form or dialog. Use `Toggle` for a setting that applies at once.
- Pager(page*=number, pageCount*=number; events onChange): Previous, "Page N of M" and Next. Renders nothing for a single page.
- Swatches(colors*=string[], activeIndex=number, ariaLabel; events onChange): A row of color swatches that picks a slot, for example one of a palette.
- Tabs(tabs*=TabsTab[], value*, fullWidth=boolean, ariaLabel; events onChange): A tab strip for switching between views inside a tile. It scrolls with arrows when narrow. For a page header use `ViewHeader`.
- Calendar(month=CalendarMonth, selected, weekStart=number, min, max; events onPick, onMonthChange): A month grid with header arrows and a year view. Days are `YYYY-MM-DD` strings.
- Brush(domain*=[number, number], range=[number, number], silhouette=BrushPoint[], minWindowMs=number, ariaLabel, edgeLabels=boolean, height=number; events onInput, onChange): A strip to pan, resize and zoom a window of a time domain. Pairs with a `Chart` in axis mode.
- DatePicker(value*, min, max, ariaLabel; events onChange): A date field with a month popup, kept inside the tile. Days are `YYYY-MM-DD` strings.
- EmojiPicker(value, searchable=boolean; events onSelect): A grid of native emoji in categories, with optional search.
- TimezonePicker(value*; events onChange): A searchable list of IANA time zones, with a system zone entry.

### Composites hosted natively
- WorldClock(highlightTz): The native day and night world map with a city list.
- ClockFace(nowMs*=number, design, tz, showSeconds=boolean, showDate=boolean, showTimezone=boolean, hour12=boolean, useAccentColor=boolean, size, layout=horizontal|stacked): The native clock designs.
- ViewHeader(title*, tabs=ViewHeaderTab[], activeTab; events onChange): The native page header: a title and a tab strip. Use it on a page surface.
- MediaGrid(items*=MediaGridItem[], thumbs*=Record<string, string>, activeId, thumbAspect=number, deleteAriaLabel; events onPlay, onDelete): The media library grid the panel background picker uses.
- ConfirmDialog(open*=boolean, title*, message*, note, confirmLabel, cancelLabel, destructive=boolean, bullets=string[], noteTone=info|warning|critical, size=default|wide|wider, icon=icon, hideConfirm=boolean, primaryLabel; events onConfirm, onCancel, onPrimary): The native confirm dialog. `open` is controlled by the app.
- Collapsible(title*, open*=boolean, right, compact=boolean; events onToggle) takes children: A collapsible section header. Controlled: hold `open` and flip it from `onToggle`.
- Tooltip(body*, title, side=top|bottom|left|right) takes children: A hover and focus tooltip around one child.
- PromptDialog(open*=boolean, title*, message, placeholder, initialValue, maxLength=number, confirmLabel, cancelLabel, required=boolean, charset=any|digits|identifier, error; events onValueChange, onConfirm, onCancel): The native one-line text prompt. `open` is controlled by the app; set `error` to reject a confirm.
- Popover(open*=boolean, trigger*=node, placement=bottom-start|bottom-end|right-start|right-end|top-start|top-end|left-start, ariaLabel, grow=boolean; events onClose) takes children: A card shown beside the `trigger` prop while `open`, kept inside the tile. Its children are the card content.

OBJECT SHAPES (every item, option, row and payload type the components take; one row per field)
Field names are exact and a field not listed here does not exist: a tab is { key, label }, never { value, label }. A * field is required. An item missing a required field renders nothing or breaks the component.
- SliderMark
  value*: number - Position on the scale, in [min, max].
  label*: string
  detail: string
  tone: color
  side: above|below - 'above' sits over the track with no pointer; default 'below', pointing up at the value.
  large: boolean - Larger detail text, for a headline figure.
- ManipulableTransform: The transform of a `Manipulable`: centre as 0..1 of the layer box, scale multiplier, rotation in degrees.
  x*: number
  y*: number
  scale*: number
  rotation*: number
- ChartCandle: One candle of a `mode: 'candle'` series. `t` is epoch milliseconds; give it on every candle or on none, since one candle without it makes the index the x of all of them. A swapped `h` and `l` are put right, and both are widened to hold `o` and `c`. A close at or above the open draws in the good tone, a lower close in the bad tone.
  t: number
  o*: number
  h*: number
  l*: number
  c*: number
- ChartSeriesInput
  values: number[] - The y values. Not used by a candle series, which sends `candles` instead.
  candles: ChartCandle[] - Axis mode, candle series: the candles (see Limits).
  tone: color
  area: boolean
  x: number[] - Axis mode: the time of each value, in epoch milliseconds. Without it the index is the x.
  name: string - Axis mode: the legend and tooltip name.
  mode: line|bar|candle - Axis mode: draw this series as `line`, `bar` or `candle`; overrides the chart `mode`. A candle series reads `candles`, ignores `tone`, and implies `axes`.
- ChartThreshold
  value*: number
  tone: tone
- ChartBand
  from*: number
  to*: number
  tone: tone
- ViewHeaderTab
  key*: string
  label*: string
  disabled: boolean
  icon: icon
  tooltip: string
  ariaLabel: string
- SegmentedOption
  key*: string
  label: string
  icon: icon
- SelectOption
  value*: string
  label*: string
  icon: icon - Icon name drawn before the label.
  description: string - A dimmer second line under the label in the menu.
  disabled: boolean
  divider: boolean - A thin rule between groups. `value` and `label` are ignored.
  header: boolean - A non-selectable section heading drawn from `label`.
- ChipGroupOption
  key*: string
  label: string
  disabled: boolean
  tooltip: string - Hover explanation. Not for a disabled chip: it cannot take focus.
  ariaLabel: string - Accessible name for a chip whose label is only a glyph.
- CurvePoint
  x*: number
  y*: number
- MediaGridItem: The media library grid - the real MediaGrid the panel-background picker uses. `thumbs` maps an item id to a thumbnail URL; `durationSec` (when > 0) marks an animated clip so the tile shows its length.
  id*: string
  name*: string
  durationSec: number
- InfoRow
  label*: string
  value*: string | number
  tone: tone
- NoticeAction
  key*: string
  label*: string
- TabsTab
  key*: string
  label*: string
  icon: icon
  disabled: boolean
  tooltip: string
  ariaLabel: string
- SettingRowState: The state chip a `SettingRow` can carry beside its control.
  label*: string
  tone: neutral|accent|good|warn
- StatusRowChip: The chip on a `StatusRow`.
  label*: string
  tone: color
- CalendarMonth: A month shown by `Calendar`: `month` runs 1 to 12.
  year*: number
  month*: number
- BrushPoint: A point of the silhouette behind a `Brush`.
  t*: number
  v*: number

ICON NAMES (lowercase, for every icon prop)
activity alert-circle app-window arrow-down arrow-down-right arrow-left arrow-right arrow-up arrow-up-right battery battery-charging battery-low bell bitcoin bluetooth bookmark calendar camera cart chart check check-circle chevron-down chevron-left chevron-right chevron-up clock cloud cloud-drizzle cloud-fog cloud-lightning cloud-moon cloud-rain cloud-rain-wind cloud-snow cloud-sun coffee coins copy cpu dollar download droplet dumbbell edit external-link eye eye-off fan file film filter flag flame folder gamepad gauge globe hand-helping hard-drive hash headphones heart help-circle home hourglass image info key laptop leaf life-buoy lightbulb line-chart link list lock mail map-pin memory menu message-circle mic mic-off minus monitor monitor-pc moon more music navigation news package-open palette pause phone pie-chart play plug plus power radio refresh rocket rotate-ccw save search server settings share shield skip-back skip-forward smartphone snowflake sparkles square star sticker sun sunrise sunset tag thermometer timer trash trending-down trending-up trophy tv umbrella unlock upload user users video volume volume-off warning wifi wifi-off wind wrench x x-circle zap zoom-in

create_widget / update_widget FIELDS
- name (max 40 characters), description (max 200), id (optional slug; default from name; the final id is local.wingman.<slug>).
- sizes: any of 1x1, 2x2, 4x2, 4x4 (columns x rows of the dashboard grid). default_size must be one of them. Design for every size you list; read useSize().
- page: true adds an expanded page view (mount({ cell, page })).
- capabilities (object, only these keys):
  "sensors.read": glob patterns, e.g. ["cpu.*"]. Families: cpu, gpu, memory, motherboard, storage. Ids differ per machine, so grant and read by glob and show what arrives.
  "net.fetch": bare public hostnames or "*.example.com" (max 8). No scheme, port, path or IP address. Nexus cloud hosts (hellonexus.com and its subdomains) are rejected: Wingman widgets and side-loaded apps cannot reach Nexus cloud hosts. Use a third-party API.
  "dispatch": action names from this list only: screentime.today, displays.list, displays.panelVariant, displays.setBrightness, devices.list, cooling.state, cooling.profiles, cooling.applyProfile, cooling.presets, cooling.applyPreset, cooling.setFanSpeed, cooling.releaseFan, profiles.list, profiles.switch, lighting.state, lighting.brightness, lighting.setBrightness, lighting.setColor, lighting.setMode, lighting.effects, lighting.setEffect, lighting.presets, lighting.applyPreset, media.nowPlaying, media.transport, media.seek, media.setVolume, audio.volume, audio.setMute, audio.mic, audio.setMicMute, audio.mixer, audio.setAppVolume, audio.setAppMute, audio.devices, audio.setDefaultOutput, audio.setDefaultInput, focus.state, focus.setActive, lighting.devices, lighting.setDevicePower, lighting.setDeviceBrightness, fps.current, fps.sessions, panel.pages, panel.activatePage, streamdeck.pages, streamdeck.setPage, homeAssistant.entities, homeAssistant.setEntity, obs.status, obs.toggleRecording, obs.toggleStreaming, obs.setScene, system.specs, system.power, system.shortcuts, system.launchShortcut, system.launch, system.sendKeys, system.sendText, notify.show.
  "appData": true.
  Any other capability (rgb, audio, telemetry, mediaImport, code, driver) is rejected.
- settings: [{ key, type, label, default, min, max, step, filter, options }] (max 12). Types: number, boolean, string, text, select, color, sensor. A key looks like refreshMs. The user edits them per tile; read them with useSettings(). A select needs 1 to 12 options. A setting label is at most 40 characters.
- code: the full widget.mjs source (max 128 KiB).

DISPATCH ACTIONS YOU MAY DECLARE (call with SDK.useDispatch() or SDK.useHostAction)
- screentime.today (read) args none result `{ focus: { name, totalMs, formatted } | null, history: [{ name, totalMs, formatted, pctOfMax }], totalMs, totalFormatted, maxMs, hasData }` Note: `formatted` strings look like `3h 12m`.
- displays.list (read) args none result `{ displays: [{ id, name, manufacturer, model, isInternal, isDdcCapable, ddcEnabled, capabilities, brightnessControl: { supported, min, max, current, controlPath, writeMode } }], hint }` Note: Besides the monitors it lists panels whose backlight Nexus can set: cooler and streamed LCD panels (`id` starts with `panel:`), Tryx Panorama (`tryx`) and the Q-series panel (`qseries`). Only ones attached now are listed. Read `brightnessControl.supported` before offering a slider; `current` can be null when the level is not known yet.
- displays.panelVariant (read) args none result `{ variant: string }` Note: `variant` is `y70-gw`, `y70-ina`, or an empty string when no DDC-only HYTE panel is attached.
- displays.setBrightness (write) args `{ id: string, value: integer 0..100, live?: boolean }` result `{ id, brightness, requestedBrightness, appliedBrightness, status, error }` Note: `id` comes from `displays.list`, monitors and panels alike. `value` must be a whole number (a whole number in a string is accepted for older widgets). A missing id or a value that is fractional or outside 0..100 returns a result with `status: "failed"` and the reason in `error`; nothing is written. Send each step of a slider drag with `live: true` and the final value without it. Nexus sends the calls for one display one at a time in the order issued, sends at most ten drag steps per second, keeps only the newest queued step, and sends the committing call after earlier steps without delay (a send that has not answered after ten seconds is abandoned and answers `{ ok: false, error }`, and the service drops a drag step that reaches it after a later commit), so a step never overrides the commit; a replaced step answers `status: "superseded"`. Only a streamed panel (`id` starts with `panel:`) acts on a live step, as a preview that is not saved; a monitor, `tryx` and `qseries` answer `status: "ignored"` and write nothing until the committing call. Commit on release (the slider's `onChange`).
- devices.list (read) args none result `{ devices: [{ id, name, category, connected, firmwareVersion }] }` Note: Serials and warnings stay host-side.
- cooling.state (read) args none result `{ channels: FanChannel[], sources: TemperatureSource[] }` Note: Fan channels and temperature sources. The writes are `cooling.setFanSpeed`, `cooling.releaseFan`, `cooling.applyProfile` and `cooling.applyPreset`. A topic: pushed on cooling changes and on the once-a-second fan reading, so `rpm` and `dutyPercent` stay current.
- cooling.profiles (read) args none result `{ profiles: [{ name, description }], active: string }` Note: The built-in fan profiles `off`, `silent`, `balanced`, `turbo`, `max` and `custom`, and the one in effect (`custom` once a fan has been set by hand). `off` hands every fan back to its own hardware control.
- cooling.applyProfile (write) args `{ name: string }` result `{ ok, message?, error?, applied? }` Note: Applies the profile the way the Cooling page and the Stream Deck do: fans move onto its curve, except pinned ones (pumps and GPU fans by default). The name is case-insensitive and `auto` means `off`. Errors come back as `message`: `missing name`, `unknown profile`, or `cooling disabled` when cooling is turned off in Settings. While the CPU thermal guard is on and overriding, it still raises fans above the profile's curve.
- cooling.presets (read) args none result `{ presets: [{ id, name, mode }], activeId: string \| null }` Note: The user's saved cooling presets. `mode` is the built-in profile a preset restores. The names are the user's own, so a Wingman render gets sample ones.
- cooling.applyPreset (write) args `{ id: string }` result `{ ok, message?, error?, applied? }` Note: Activates the preset the way the Cooling page and the Stream Deck do. Errors come back as `message`: `missing id`, `unknown preset`, or `cooling disabled`.
- cooling.setFanSpeed (write) args `{ channel: string, percent: number 0..100 }` result `{ ok, message?, channel, percent, mode }` Note: `channel` is a channel `id` from `cooling.state`. Holds that fan at a fixed speed, like the Cooling page's manual slider: it leaves its curve until `cooling.releaseFan` or `cooling.applyProfile` gives it one back. Unlike a curve, nothing here protects a fan or pump: a low speed is written as asked, except that some coolers enforce their own pump minimum (then `message` says the device adjusted it). The CPU thermal guard, when it is on, stays in charge: while it floors or trips cooling, or the watchdog's cooling mode is driving the fans, the guard's speed is what reaches the fan, `percent` in the result is that speed and `message` says thermal protection is holding the fan; your speed is stored and comes back when the guard stops. A GPU fan the GPU guard handed back to its driver is not written at all: `percent` is its current speed and `message` says the driver is holding it; your speed applies when Nexus control resumes. Errors come back as `{ ok: false, message }`: `missing channel`, `percent must be a number from 0 to 100`, `unknown fan channel`, `this channel is read-only` (a telemetry-only channel), `this fan is not under Nexus control` (the user took it out of Nexus control), `cooling disabled`, or `the fan controller is busy, try again` (the curve engine did not free up within two seconds; nothing was written).
- cooling.releaseFan (write) args `{ channel: string }` result `{ ok, message?, error?, applied? }` Note: Hands the fan back to its own hardware (BIOS or device) control and drops its manual speed and curve, the same as the Cooling page's Auto button. To put fans back on a curve, apply a profile other than `off` with `cooling.applyProfile`. Errors come back as `message`: `missing channel`, `unknown fan channel`, `this channel is read-only`, `cooling disabled`, or `the fan controller is busy, try again`.
- profiles.list (read) args none result `{ profiles: [{ id, name }], activeId: string \| null, switchError?: string }` Note: The user's settings profiles; the names are the user's own, so a Wingman render gets sample ones. `activeId` is what the service actually switched to. `switchError` is present only for the app whose own switch failed after it was acknowledged, and goes away at the next change of profile by anyone. A topic: it is pushed when preferences change, which includes a switch and a failed one.
- profiles.switch (write) args `{ id: string }` result `{ ok, message?, error?, applied? }` Note: Switches every per-profile setting at once: fans, lighting, layout and each app's `useAppData` document. A switch restarts every app that has `capabilities.appData`, the caller included, so the service sends the reply first and queues the switch for after the reply is written. The web host holds the restart back while this call is still outstanding, for at most five seconds. That is all it guarantees: the reply travels to the app as a message the host cannot see arrive, so code after `await dispatch(...)` can still be cut off. Keep anything you need in `useAppData` or `useLocalState`, not memory, and confirm the result from `profiles.list` or its topic (`activeId`, `switchError`). `ok: true` means the id exists and the switch is queued; requests that overlap run one at a time and the last one wins. Errors before the reply come back as `message`: `missing id` or `unknown profile`.
- lighting.state (read) args none result `{ sync: string, paused: boolean, studioLive: boolean }` Note: `sync` is the current sync mode, `none` when idle. `paused` and `studioLive` are always false today. A topic: it is pushed when lighting changes.
- lighting.brightness (read) args none result `{ value: integer 0..100, masterScalesDevices: boolean }` Note: The master brightness slider, on the same 0..100 scale as `displays.setBrightness`. The time-of-day schedule and idle dim can hold the lights lower than this value.
- lighting.setBrightness (write) args `{ value: number 0..100 }` result `{ ok, message?, error?, applied? }` Note: Sets the master brightness slider, the same change as the dashboard slider. `value` must be a JSON number (a string is refused). `applied` is the new level as a string. A missing, non-numeric or out-of-range `value` returns `ok: false` with the reason in `message`; nothing is written.
- lighting.setColor (write) args `{ hex: "#RRGGBB" }` (alias `color`) result `{ ok, message?, error?, applied? }` Note: The lights show exactly this color, as the Static look with the picked color (the same start the MCP `set_static_color` tool uses). The `#` is optional. A bad value returns `message: "hex must be #RRGGBB"`; with lighting turned off in Settings, `message: "lighting disabled"`. It is saved into the active lighting look like the lighting page and the MCP tool do, so it survives a restart and the active preset keeps it.
- lighting.setMode (write) args `{ mode: string }` (alias `sync`) result `{ ok, message?, error?, applied? }` Note: `none` and `off` stop all lighting. Without `mode` it returns `{ ok: false, message: "missing mode" }`.
- lighting.effects (read) args `{ key?: string }` result `{ effects: [{ key, name, kind, audio, params: [{ name, min, max, step, default }] }] }` Note: Every effect `lighting.setEffect` takes, including the user's custom ones. `kind` is `static`, `animate` or `custom`; `name` is an English display name; `params` lists the values the effect declares (`speed`, `hue`, `colorize`, `saturation`, `contrast` plus effect-specific ones). `key` returns just that effect; an unknown key returns `{ ok: false, message: "unknown effect" }`. The full list is large, so read it once.
- lighting.setEffect (write) args `{ key: string, params?: { [name]: number } }` result `{ ok, message?, error?, applied? }` Note: Starts the effect with its saved look, with `params` laid over it. Names are the `params[].name` of `lighting.effects`; `speed` is 1 for normal and negative runs backwards. A value outside the range is clamped. Keys match case-insensitively; an unknown key returns `message: "unknown effect"` and a name the effect does not declare returns `message: "effect 'x' has no parameter 'y'"`.
- lighting.presets (read) args none result `{ presets: [{ id, name }], activeId: string | null }` Note: The saved lighting presets.
- lighting.applyPreset (write) args `{ id: string }` result `{ ok, message?, error?, applied? }` Note: Activates the preset the way the lighting page does. An unknown id returns `message: "unknown preset"`.
- media.nowPlaying (read) args none result `null` when nothing plays, else `{ sourceAppName, isFocused, textColor, dominantColor, colorPalette, song: { title, artist, album, artVersion }, playback: { shuffled, repeatMode, playing, stopped, positionMs, durationMs, playbackRate }, controls, albumArt }` Note: `albumArt` is a `data:image/...;base64,...` URL that `Image` draws directly, or `null` when the player has no art or the art is over 1 MiB. It is sample art during a Wingman render.
- media.transport (write) args `{ action: "play" | "pause" | "playpause" | "next" | "prev", source?: string }` result `{ ok, message?, error?, applied? }` Note: `source` defaults to the focused session. With no active media: `message: "no active media"`. Action names beyond these five depend on the OS provider.
- media.seek (write) args `{ positionMs: number, source?: string }` result `{ ok, message?, error?, applied? }` Note: Absolute position in milliseconds, 0 to 1000000000. `source` defaults to the focused session. Errors come back as `message`: `no active media`, `unknown source`, or the range text. A player that does not report `controls.isSeekEnabled` ignores it.
- media.setVolume (write) args `{ value: 0..1 }` result `{ supported, volume, muted }` Note: A value outside 0..1 returns `{ ok: false, message: "value must be 0..1" }`.
- audio.volume (read) args none result `{ supported, volume, muted }` Note: The default speaker: `volume` is 0..1. A topic: Nexus checks the system volume about once a second while a panel or app is subscribed, so a change from the volume keys or the system mixer arrives within about a second on every platform.
- audio.setMute (write) args `{ muted: boolean }` result `{ supported, volume, muted }` Note: `muted` must be a JSON boolean; anything else returns `{ ok: false, message: "muted must be true or false" }`.
- audio.mic (read) args none result `{ supported, volume, muted }` Note: The default microphone, same shape as `audio.volume`. `supported` is false where the platform has no capture path. Not a topic.
- audio.setMicMute (write) args `{ muted: boolean }` result `{ supported, volume, muted }` Note: Same argument check as `audio.setMute`; returns the microphone state.
- audio.mixer (read) args none result `{ supported: boolean, sessions: [{ id, name, volume, muted, active }] }` Note: The apps playing sound on the default output, one strip per app. `id` is the lowercase process name (`spotify`) or `@system` for system sounds, and is what the two write actions take; `volume` is 0..1; `active` is false while an app holds the output but plays nothing. `supported` is false on macOS and Linux, and on Windows until the user-session helper is connected. It lists the apps the user runs, so a Wingman render gets sample strips. A topic: pushed when a strip appears, goes, or changes level, mute or activity. There is no meter peak, and a mounted tile costs nothing while nothing changes.
- audio.setAppVolume (write) args `{ id: string, volume: number 0..1 }` result `{ ok, message?, error?, applied? }` Note: Sets one app's level, the same change as the Mixer page's slider (Nexus remembers it for the app's next launch as the Mixer does). Errors come back as `message`: `missing id`, `volume must be 0..1`, or `unknown app` (the id is not in `audio.mixer` now).
- audio.setAppMute (write) args `{ id: string, muted: boolean }` result `{ ok, message?, error?, applied? }` Note: Mutes or unmutes one app. `muted` must be a JSON boolean. Errors come back as `message`: `missing id`, `muted must be true or false`, or `unknown app`.
- audio.devices (read) args none result `{ outputs: [{ id, name, isDefault }], inputs: [{ id, name, isDefault }] }` Note: The sound output and input devices Nexus sees, with the current defaults marked, in the user's saved order. Device names can carry the owner's name, so a Wingman render gets sample ones.
- audio.setDefaultOutput (write) args `{ id: string }` result `{ ok, message?, error?, applied? }` Note: Makes an output from `audio.devices` the default, the same switch as the Mixer page's. Errors come back as `message`: `missing id`, `unknown output device` (an input id or an id not in the list), or `failed to set output device`.
- audio.setDefaultInput (write) args `{ id: string }` result `{ ok, message?, error?, applied? }` Note: Makes an input from `audio.devices` the default. Errors come back as `message`: `missing id`, `unknown input device`, or `failed to set input device`.
- focus.state (read) args none result `{ activeId?: string, reason: string, modes: [{ id, name, icon, builtIn, trigger }] }` Note: The user's focus modes and the one in effect. `activeId` is absent while no mode is active. `reason` is `manual` for a mode picked by hand or `auto` for one a trigger started, and empty when none is active. `trigger` is `manual`, `game` or `obs`. The games that triggered a mode are not reported. The mode names are the user's, so a Wingman render gets sample modes. A topic: pushed when focus changes. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`).
- focus.setActive (write) args `{ id: string \| null }` result `{ ok, message?, error?, applied? }` Note: Turns the mode with that `id` on, or focus off with `null`, the same switch as the top bar chip. While a mode is active Nexus applies its effects: holding notifications, holding background network traffic, turning panel displays off or freezing their backgrounds, as set up on the Focus page (a held network gate defers only background transfers that retry on their own, such as cloud syncs, never a request the user made). A mode picks itself too when its trigger fires, a game running or OBS streaming or recording; `focus.setActive` picks one by hand whatever its trigger. Turning off a mode that a trigger started keeps it off until the trigger stops firing. Errors come back as `message`: `id must be a mode id, or null to turn focus off` or `unknown mode`. `applied` is the id, or `off`. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`).
- lighting.devices (read) args none result `{ devices: [{ id, name, type, on, brightness, controlled }] }` Note: The cards of the Lighting page, with the user's renames. `id` is opaque: it is stable for this Nexus install and is what the two device writes take, and it is not the hardware id or serial (it means nothing on another install). `on` is whether the LEDs are on, `brightness` is 0..100 and `controlled` is false for a device the user handed back to its vendor software. The list is empty while Lighting is turned off. It lists the user's devices, so a Wingman render gets sample devices.
- lighting.setDevicePower (write) args `{ id: string, on: boolean }` result `{ ok, message?, error?, applied? }` Note: Turns one device's LEDs on or off, the same as the power switch on its Lighting card; the active layout preset records it as the card does. `id` is an `id` from `lighting.devices` and `on` must be a JSON boolean. Errors come back as `message`: `missing id`, `on must be true or false`, `lighting disabled`, `unknown device`, or `this device is not under Nexus control`.
- lighting.setDeviceBrightness (write) args `{ id: string, brightness: number 0..100 }` result `{ ok, message?, error?, applied? }` Note: Sets one device's brightness, the same as the slider on its Lighting card. `brightness` is rounded to a whole percent. Errors come back as `message`: `missing id`, `brightness must be a number from 0 to 100`, `brightness must be between 0 and 100`, `lighting disabled`, `unknown device`, or `this device is not under Nexus control`.
- fps.current (read) args none result `{ supported: boolean, active: boolean, fps?: number }` Note: The frame rate of the game in front, one decimal. `active` is false, and `fps` absent, while nothing is being measured. `supported` is false off Windows. A single read never starts the measurement: it runs while at least one app, page or overlay is subscribed to the topic, and stops when the last one leaves, so read it with `useTopic('fps.current')`, not by polling. While nothing else wants it, the topic is the only thing keeping the Windows frame trace on, which costs the system some CPU, so unmount tiles that do not need it. A Wingman render gets a sample reading.
- fps.sessions (read) args `{ from: number, to: number, limit?: number }` result `{ sessions: [{ id, name, startedUtcMs, endedUtcMs, avgFps }] }` Note: The game sessions Nexus recorded that overlap the range, the data behind the Monitoring page's fps overlay, plus the one in progress. `from` and `to` are whole milliseconds since 1970 with `to` not before `from`; `limit` is a whole number from 1 to 500 and defaults to 200. `avgFps` is the session's average. It lists the user's games, so a Wingman render gets sample sessions. Errors come back as `{ ok: false, message }`: `from and to must be whole numbers of milliseconds since 1970`, `to must not be before from`, or `limit must be a whole number from 1 to 500`.
- panel.pages (read) args none result `{ panels: [{ id, name, activePageId?, pages: [{ id, name }] }] }` Note: The user's display panels with their saved display presets, which an app calls pages (the presets of the panel's Presets menu, not the swipe pages inside a layout). `activePageId` is the loaded one and is absent when none is. The names are the user's, so a Wingman render gets sample panels. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`).
- panel.activatePage (write) args `{ panel: string, page: string }` result `{ ok, message?, error?, applied? }` Note: Loads a panel's page, the same as choosing it in the panel's Presets menu or a Stream Deck display-preset key: the panel's current look is saved into the preset it leaves first. `panel` and `page` are ids from `panel.pages`. Errors come back as `message`: `missing panel`, `missing page`, `unknown panel`, or `unknown page`. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`).
- streamdeck.pages (read) args none result `{ decks: [{ id, name, connected, page, pageCount }] }` Note: The Stream Decks Nexus knows, with the page each is showing (0-based) and how many pages it has. `id` is opaque and is what `streamdeck.setPage` takes; it is not the deck's serial. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`). The names are the user's, so a Wingman render gets a sample deck.
- streamdeck.setPage (write) args `{ deck: string, page: number }` result `{ ok, message?, error?, applied? }` Note: Moves a deck to the root of page `page` and repaints its keys, the same call as the Stream Deck page navigation. `page` is a whole number below the deck's `pageCount`; a page past the end is refused, not clamped. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`). Errors come back as `message`: `missing deck`, `page must be a whole number from 0`, `unknown deck`, or `page must be below the deck's page count (N)`.
- homeAssistant.entities (read) args none result `{ configured, connected, error, entities: HaEntity[] }` Note: The Home Assistant entities Nexus tracks, as its Home Assistant page lists them, over the connection the user set up there. `HaEntity` is `{ id, name, domain, state, on, reachable, brightnessPct, supportsBrightness, supportsColor, supportsColorTemp, rgb?, colorTempK, area, unit, deviceClass, positionPct, codeRequired, hidden }`. `domain` is one of the domains Nexus supports (lights, switches, scenes, scripts, buttons, covers, locks, fans, automations and sensors among them). `configured` is false until the user connects Home Assistant in Nexus, and `connected` is false while Nexus cannot reach it; `entities` is then empty or stale, and `error` is a fixed message, never the connection's own text. They are the user's home, so a Wingman render gets sample entities. A topic: pushed when Home Assistant reports a change. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`).
- homeAssistant.setEntity (write) args `{ id: string, on?: boolean, brightnessPct?: number 0..100, rgb?: [r, g, b], colorTempK?: number 1000..10000, action?: string }` result `{ ok, message?, entity? }` Note: Controls one entity the same way Nexus's Home Assistant page does. `id` is an entity `id` from `homeAssistant.entities`. Which fields apply depends on the domain: `on` for lights, switches, fans, input booleans and automations; `brightnessPct`, `rgb` (three whole numbers 0..255) and `colorTempK` with `on` for lights; `action` `run` for scenes, scripts and buttons; `open`, `close` or `stop` for covers; `lock` or `unlock` for locks that need no code. `entity` is the entity as Home Assistant reports it afterwards, or its last known state when the command went through but reading it back failed (`ok` is still true). The command goes over Home Assistant's REST interface with a 10 second limit, so it works while the live connection is down. The `id` is matched ignoring case. Out-of-range values are refused, not clamped. Errors come back as `message`: `missing id`, a message naming the argument that is wrong, `Home Assistant is not set up in Nexus`, `unknown entity`, `that command does not apply to a <domain>`, `this lock needs a code, which Nexus cannot supply`, or `Home Assistant did not accept the command`. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`).
- obs.status (read) args none result `{ connected: boolean, reason?: string, activeScene?: string, scenes: string[], recording: boolean, streaming: boolean }` Note: OBS through the WebSocket connection the user set up in Nexus. Asking connects on demand. `connected` is false, with `reason`, when OBS is not running or its WebSocket server is off (`offline`), when it needs a password Nexus does not have (`auth`), or on any other failure (`error`). `scenes` are scene names. Scene names are the user's, so a Wingman render gets sample scenes.
- obs.toggleRecording (write) args none result `{ ok, message?, status? }` Note: Starts recording if OBS is not recording, and stops it if it is, as the Stream Deck and Nexus's OBS card do. `status` is the `obs.status` shape after the change. When OBS cannot be reached, `ok` is false and `message` says why (`OBS is not running, or its WebSocket server is turned off`, or `OBS needs its WebSocket password, set in Nexus's OBS settings`).
- obs.toggleStreaming (write) args none result `{ ok, message?, status? }` Note: Starts the stream if OBS is not streaming, and stops it if it is. A toggle, so check `obs.status` first when the app must not stop a live stream by accident. Same result and errors as `obs.toggleRecording`.
- obs.setScene (write) args `{ name: string }` result `{ ok, message?, status? }` Note: Switches OBS's program scene to the scene called `name`, which must be one of `obs.status`'s `scenes` (matched exactly). Errors come back as `message`: `missing name`, `name must be at most 256 characters`, `unknown scene`, or the OBS-unreachable messages of `obs.toggleRecording`.
- system.specs (read) args none result `{ manufacturer, model, family, serial, windowsProductKey, windowsActivated, pcName, osBuild, processor, motherboard, memory, storage, graphicsCard, monitor, soundCard, networkCard, nexusVersion }` Note: Contains the PC serial number and Windows product key. Show it only when the user asks for it.
- system.power (write) args `{ action: "lock" | "sleep" | "shutdown" | "restart" | "logout" }` result `{ ok, message?, error?, applied? }` Note: The user confirms each call in a dialog in the Nexus window (rule 9). Runs the same call as the power keys of the Stream Deck and the `/system/power/*` routes: lock the screen, put the PC to sleep, shut it down, restart it, or sign the user out. Shutdown, restart and sign out end whatever the user has open, so the dialog says exactly which one the app asked for. `applied` is the action. Errors come back as `message`: `action must be lock, sleep, shutdown, restart or logout`, or `<action> failed` when the system refused. A paired phone cannot answer the dialog, so there the call does not run.
- system.shortcuts (read) args none result `{ shortcuts: [{ id, name }] }` Note: The programs the user can launch from Nexus (the app list the Stream Deck launch key picks from): the `id` `system.launchShortcut` takes and the name to show. The target path is not included. The apps installed on a PC say a lot about its owner, so a Wingman render gets sample ones.
- system.launchShortcut (write) args `{ id: string }` result `{ ok, message?, error?, applied? }` Note: The user confirms each call in a dialog in the Nexus window (rule 9). Launches one of the user's shortcuts, the same as a Stream Deck launch key and `POST /shortcuts/launch`. `id` is an `id` from `system.shortcuts`. `applied` is the id. Errors come back as `message`: `id must be a shortcut id from system.shortcuts` or `shortcut not found`. A paired phone cannot answer the dialog, so there the call does not run.
- system.launch (write) args `{ target: string }` result `{ ok, message?, error? }` Note: The user confirms each call in a dialog in the Nexus window (rule 9). Opens a local file, folder or program, or a web or Steam link, with the default handler on the user's PC, as a Stream Deck launch key with a direct target does. `target` is a full path on a local drive (a network path is refused), an `http` or `https` URL, or a Steam game link (`steam://rungameid/<number>`); anything else is refused. It is not tied to the app's `net.fetch` hosts: the user sees the exact target in the dialog and decides. At most 2048 characters. Write the target out in full: `%VARIABLES%`, a leading `{folder}` prefix, quotes and surrounding spaces are refused, so the dialog shows exactly what opens. Errors come back as `message`: `target must be a local path or an http, https or steam game URI`, `path is not local`, `path does not exist`, `uri scheme outside http, https and steam game ids`, or the system's own reason. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`).
- system.sendKeys (write) args `{ keys: string }` result `{ ok, message?, error?, applied? }` Note: The user confirms in a dialog in the Nexus window, once per app if they choose Always allow (rule 9). Presses one key, with optional modifiers, in whatever window has focus, the same as the Stream Deck hotkey key and `POST /system/input/keys`. `keys` is modifiers and one key joined by `+`, such as `Ctrl+Shift+K`, `Alt+F4`, `F13` or `Cmd+Space`; modifiers are `Ctrl`, `Shift`, `Alt` and `Meta` (also `Cmd`, `Win`, `Option`), case does not matter, and at most 64 characters. It only sends keys. It cannot read what the user types. A combination of more than one key, such as `Ctrl+A+B`, is refused. `applied` is the `keys` you sent. Errors come back as `message`: `keys must name one key with optional Ctrl, Shift, Alt or Meta, joined by +, such as Ctrl+Shift+K`, or the system's own reason (`no interactive user session`). Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`).
- system.sendText (write) args `{ text: string }` result `{ ok, message?, error? }` Note: The user confirms in a dialog in the Nexus window, once per app if they choose Always allow (rule 9). Types text into the window that has focus, the same as the Stream Deck text key and `POST /system/input/text`: it puts the text on the clipboard and pastes it, so the clipboard holds the text afterwards. 1 to 1000 characters. The dialog shows the whole text. Control characters other than line breaks and tabs, and invisible formatting characters (zero width, direction controls, line and paragraph separators), are refused. Errors come back as `message`: `text must be 1 to 1000 characters`, `text must not hold control characters or invisible formatting characters`, `clipboard unavailable`, or the system's own reason. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`).
- notify.show (write) args `{ title: string, body?: string }` result `{ ok, message?, error? }` Note: Shows the user a notification from the app, the same toast or banner Nexus uses for its own alerts. Nexus starts the title with the word `App` and then the app's name (`App <app name>: <title>`), with the name cleaned of invisible characters and cut to 40 characters, so a notice is never mistaken for Nexus's. While a focus mode that holds notifications is on, or first-run setup is open, the notice is held and shown afterwards, in order, like Nexus's own. It does not need a confirmation, but an app gets 3 a minute: more come back with `message: "rate limit exceeded"`. `title` is 1 to 80 characters, `body` at most 300, with no control characters other than a line break in the body and no invisible formatting characters. It has no click action. Errors come back as `message`: a message naming the title or body that is wrong, or `rate limit exceeded`. Desktop only: an app running on a paired phone gets the rule 8 refusal (`null`).

APPROVAL
Display widgets (sensors, charts, local state, app data) run immediately, and so do the device actions you declare in capabilities.dispatch: they need no approval, but only the actions listed in the ceiling above can be declared. Internet hosts are accepted but INERT until the user approves them in Nexus: net.fetch calls are refused with "waiting for the user's approval". When you declare any host, design three states on purpose: loading, error and pending approval (the call result is an error, not data until the user approves). The service refuses every request to an unapproved host at once with a "waiting for the user's approval" error, so a render can only show the state your code draws for that error: make it an explicit error or pending-approval state, never an endless spinner. The render_widget result lists the hosts in pendingHosts and says so. Tell the user plainly which hosts need approval and to approve them on the Widgets page in Nexus, then call render_widget again; once they have, the next render shows real data and you can check the data layout. Host approvals carry over across code updates: an update that adds hosts needs approval for the new ones only. A host you drop loses its approval.

WORKFLOW
1. create_widget (it validates; fix every listed error and call again). On success it is installed and shown in the user's live preview; it is NOT added to any dashboard unless you pass place true, because the user chooses where it goes.
2. LOOK AT IT. After every create_widget and every update_widget, call render_widget with the widget id. It renders each declared size with the real Nexus panel renderer, live data and the user's theme, and returns one PNG per size plus the widget's runtime errors and any device action it tried. During a render, actions that change a device (lighting, media, display brightness) do not run and answer with a preview result; harmless reads run live, while reads of personal data (system.specs, screentime.today, media.nowPlaying) answer with sample data so nothing personal is in the image. A widget that waits on a write result must still draw a sensible tile. You have a budget of 12 renders per job: render all sizes once after the first create, then only the sizes a change affects.
3. Inspect every image before you tell the user it is done. Check for: text or shapes clipped or overflowing the tile, a blank or placeholder-only tile, values that are -- or undefined when data should exist, low contrast or unreadable small text, cramped or misaligned layout, wrong or missing units, content that does not use the space of a larger size. If a render reports runtime errors, recordedErrors (including contract-issue entries with their fix) or says the tile rendered empty, fix that first. render_widget also runs the SDK's own static check over the whole source, branches the render never draws included (the error and pending-approval states), and reports a type error such as a number where the SDK needs a string as an error with its fix: those must be fixed before the widget is done.
4. Fix what you find with update_widget, then render again. A widget that needs an unapproved host cannot show its data yet: check its loading, error and pending-approval states, tell the user to approve the host, and render again after they say they have. Stop when every size looks right or the render budget is used. If the renderer is unavailable (render_widget says so), say that you could not check the result visually instead of claiming it looks right.
5. In your final message say what you checked per size and anything that still looks off. If the user reports it blank or broken later, call get_widget_errors, then update_widget with a corrected 'code'. list_widgets with an id returns the current source. Every update bumps the version automatically.
6. Keep the widget small and robust: guard undefined sensor values, never assume fetched data has a shape, cap history arrays.

EXAMPLE 1: sensor ring (a sensor setting picks the reading)
// No build step and no import statements: a worker has no import map, so everything
// comes from the host runtime. Elements are React.createElement calls, not JSX.
const { React, UI, SDK } = globalThis.__nexusRuntime;
const { createElement: h, useEffect } = React;
const { Stack, Text, Ring } = UI;
const { mount, useLocalState, useSensor, useSettings } = SDK;

function App() {
  const { sensor } = useSettings();
  // A glob returns whichever matching reading arrived last, so pin the first id that matched.
  const [pin, setPin] = useLocalState({ pattern: '', id: '' });
  const id = pin.pattern === sensor && pin.id ? pin.id : sensor;
  // The reading is an object, not a number, and undefined until the first one arrives.
  const reading = useSensor(id);
  useEffect(() => {
    if (reading && reading.id !== pin.id) setPin({ pattern: sensor, id: reading.id });
  }, [reading, pin.id, sensor]);
  return h(
    Stack,
    { direction: 'column', align: 'center', justify: 'center', gap: 6, padding: 12, grow: true },
    h(Ring, { value: reading ? reading.value : 0, min: 0, max: 100, label: reading ? reading.formatted : '...' }),
    h(Text, { value: reading ? reading.name : sensor, tone: 'text-dim', size: 12, truncate: true }),
  );
}

// The only registration. Forgetting it gives a blank tile and no error.
mount(App);
with: sizes ["2x2"], capabilities {"sensors.read":["cpu.*"]}, settings [{"key":"sensor","type":"sensor","label":"Sensor","filter":"cpu.*","default":"cpu.*.temperature.*"}]

EXAMPLE 2: fetched data plus a control (the host needs approval, the action does not)
const { SDK, UI, React } = globalThis.__nexusRuntime;
const { mount, useFetch, useDispatch } = SDK;
const { Stack, Text, Button, Badge } = UI;
const h = React.createElement;
function App() {
  const dispatch = useDispatch();
  const { data, error, loading } = useFetch('https://api.open-meteo.com/v1/forecast?latitude=52.5&longitude=13.4&current=temperature_2m', { refreshMs: 600000 });
  const temp = data && data.current ? data.current.temperature_2m : null;
  return h(Stack, { direction: 'column', padding: 12, gap: 8, grow: true, justify: 'center', align: 'center' },
    h(Text, { value: temp === null ? (error ? 'Waiting for approval' : loading ? '...' : '--') : temp.toFixed(1) + ' C', size: '2em', weight: 'bold' }),
    h(Button, { label: 'Dim displays', variant: 'soft', onPress: () => { dispatch('displays.setBrightness', { id: '1', value: 20 }); } }),
    error ? h(Badge, { label: 'Needs approval', tone: 'warn' }) : null);
}
mount(App);
with: sizes ["2x2"], capabilities {"net.fetch":["api.open-meteo.com"],"dispatch":["displays.setBrightness"]}
