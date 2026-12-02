namespace Nexus.Service.Mcp.Widgets;

/// <summary>The authoring contract handed to the model. Mirrors nexus-web sdk/docs/CAPABILITIES.md and the validator's limits; update both together.</summary>
public static class WidgetAuthoringGuide
{
    public static readonly string Text =
"""
NEXUS WIDGET AUTHORING GUIDE

You write one plain ES module (widget.mjs source) and a few manifest fields. The service validates, installs and serves it, and puts it on the user's dashboard. Call create_widget with the fields below; never write a manifest yourself.

RUNTIME CONTRACT
- The code runs in a sandboxed worker. NO import or export statements, no bare imports, no dynamic import. Read everything from the global:
  const { SDK, UI, React } = globalThis.__nexusRuntime;
- Register with SDK.mount(App) (or mount({ cell: Tile, page: Page })). There is no default export. Without a mount() call the tile renders blank, and create_widget rejects the source.
- No JSX. Use React.createElement (alias it: const h = React.createElement). React hooks (useState, useEffect, useRef, useMemo, useCallback) come from React; Nexus hooks come from SDK.
- No DOM, window, document, fetch, localStorage, timers beyond useTick. Misspelled UI names crash the widget: only the components below exist.
- Style only through semantic props (tone, size, weight, gap, padding). There is no style or className.
- tone: text | text-dim | text-faded | accent | accent-deep | accent-glow | good | warn | bad | border | bg-card | currentColor. Colors follow the user's theme; do not hardcode any.

SDK HOOKS (SDK.*)
- useSettings(): read-only per-instance settings object, keys from your 'settings' schema.
- useLocalState(defaults): [state, set]; set(patch) merges shallowly; persisted per tile.
- useTick(ms|null): re-renders on a timer, returns epoch ms (minimum 16 ms). null stops it.
- useSize(): { width, height } of the tile in px.
- useSensor(id): latest reading object or undefined (read .value, a number). Needs capabilities 'sensors.read' globs. Ids look like cpu.load, cpu.package.temperature, gpu.temperature, memory.load; unsure of an id: use a glob and show what arrives.
- useFetch(url, { refreshMs }): { data, error, loading } over HTTPS through the host proxy (refreshMs minimum 30000). request(url, init) is the imperative form returning a Response-like object (ok, status, text(), json()). Needs capabilities 'net.fetch'; the user must approve each host.
- useDispatch(): dispatch(action, args) returns { ok, result }. useHostAction(action, { refreshMs }): polls a read action ({ data, loading }). Needs capabilities 'dispatch'; the user must approve each action.
- useAppData(key, initial): { value, ready, update(fn), put } persistent JSON shared by every instance. Needs capabilities appData true.
- useSurface() ('cell' | 'page'), usePreview() (true in the catalog preview: show sample data), useDisplay() ({ shape, input }), useLocale(), useLatest(v), clamp, pct, formatDuration(ms, 'hmsAuto').

UI COMPONENTS (UI.*), props
- Layout: Stack(direction row|column, gap, padding, align start|center|end|stretch, justify start|center|end|between|around, wrap, grow), Grid(columns, rows, gap, padding), Frame(padding, gap, direction, tone, radius, border, grow), Spacer(size), Divider, Scroll(direction, gap, padding, grow), Layer + Sprite (free 2D placement), Card(title, subtitle, interactive, onPress), Section(title).
- Content: Text(value or children, tone, size number|"1.6em", weight light|regular|medium|semibold|bold|black, align, mono, tabular, truncate, opacity), Icon(name lucide lowercase e.g. cpu, thermometer, play; size, tone), Image(src https/data, fit, radius, width, height), Badge(label, tone, icon), Empty(title, hint, icon), Spinner.
- Data: Ring(value, min, max, label, sublabel, tone, thickness), Gauge(value, min, max, label, sublabel, tone), Bar(value, min, max, tone, label), Sparkline(values[], min, max, tone), Chart(series [{values[], tone, area}], min, max, height, gridlines), Range(lo, hi, min, max).
- Input: Button(label, tone, variant solid|soft|ghost, size sm|md|lg, icon, onPress, disabled), Toggle(value, label, onChange(bool)), Slider(value, min, max, step, label, onChange(n)), Stepper(value, min, max, step, onChange), Segmented(options [{key, label, icon}], value, onChange(key)), Select, Input(placeholder, onValueChange(str)), Color(value, onChange(hex)).
- Also: ClockFace, WorldClock, Canvas, ViewHeader, Collapsible, ConfirmDialog, Tooltip, CopyButton, ChipGroup, MediaGrid, Video, YouTube, Curve, Manipulable, MediaImport (needs capabilities this tool does not allow).
- Use h(UI.Stack, props, ...children). Give the root Stack grow: true so it fills the tile.

create_widget / update_widget FIELDS
- name (max 40), description (max 200), id (optional slug; default from name; final id is local.wingman.<slug>).
- sizes: any of 1x1, 2x2, 4x2, 4x4 (columns x rows of the dashboard grid). default_size must be one of them. Design for every size you list; check useSize().
- page: true adds an expanded page view (mount({ cell, page })).
- capabilities (object, only these keys): "sensors.read": ["cpu.*"] (families cpu, gpu, memory, motherboard, storage); "net.fetch": ["api.open-meteo.com"] (bare public hostnames or "*.example.com", max 8); "dispatch": actions from this list only: screentime.today, displays.list, displays.panelVariant, displays.setBrightness, devices.list, cooling.state, lighting.state, lighting.setColor, lighting.setMode, media.nowPlaying, media.transport, media.setVolume, system.specs; "appData": true.
  Any other capability (rgb, audio, telemetry, mediaImport, code, driver, cooling writes) is rejected.
- settings: [{ key, type number|boolean|string|text|select|color|sensor, label, default, min, max, step, options }] (max 12; key like refreshMs). The user edits them per tile; read them with useSettings().
- code: the full widget.mjs source (max 128 KiB).

APPROVAL
Display widgets (sensors, charts, local state, app data) run immediately. Internet hosts and device actions are accepted but INERT until the user approves them in Nexus: net.fetch calls and dispatch calls are refused with "waiting for the user's approval". When you declare any, tell the user plainly which hosts and actions need approval, and render a sensible empty state meanwhile (the call result is an error, not data). Approvals carry over across code updates: an update that adds hosts or actions needs approval for the new ones only. A host or action you drop loses its approval.

WORKFLOW
1. create_widget (it validates; fix every listed error and call again). On success it is added to the dashboard the user is on, unless place is false.
2. If the user reports it blank or broken, call get_widget_errors (load and runtime errors the app reported), then update_widget with a corrected 'code'. list_widgets with an id returns the current source. Every update bumps the version automatically.
3. Keep the widget small and robust: guard undefined sensor values, never assume fetched data has a shape, cap history arrays.

EXAMPLE 1: sensor chart
const { SDK, UI, React } = globalThis.__nexusRuntime;
const { mount, useSensor, useSettings } = SDK;
const { Stack, Text, Chart } = UI;
const { createElement: h, useRef } = React;
function App() {
  const s = useSettings();
  const reading = useSensor('cpu.load');
  const hist = useRef([]);
  const v = reading && typeof reading.value === 'number' ? reading.value : 0;
  hist.current = hist.current.concat(v).slice(-30);
  return h(Stack, { direction: 'column', padding: 12, gap: 8, grow: true },
    h(Text, { value: (s.label || 'CPU') + ': ' + v.toFixed(0) + '%', size: '1.6em', weight: 'bold' }),
    h(Chart, { series: [{ values: hist.current.length > 1 ? hist.current : [0, 0], area: true }], min: 0, max: 100, height: 60 }));
}
mount(App);
with: sizes ["2x2","4x2"], capabilities {"sensors.read":["cpu.*"]}, settings [{"key":"label","type":"string","label":"Label","default":"CPU"}]

EXAMPLE 2: fetched data plus a control (needs approval for the host and the action)
const { SDK, UI, React } = globalThis.__nexusRuntime;
const { mount, useFetch, useDispatch, useLocalState } = SDK;
const { Stack, Text, Button, Badge } = UI;
const h = React.createElement;
function App() {
  const [s, set] = useLocalState({ bright: 50 });
  const dispatch = useDispatch();
  const { data, error, loading } = useFetch('https://api.open-meteo.com/v1/forecast?latitude=52.5&longitude=13.4&current=temperature_2m', { refreshMs: 600000 });
  const temp = data && data.current ? data.current.temperature_2m : null;
  return h(Stack, { direction: 'column', padding: 12, gap: 8, grow: true, justify: 'center', align: 'center' },
    h(Text, { value: temp === null ? (error ? 'Waiting for approval' : loading ? '...' : '--') : temp.toFixed(1) + ' C', size: '2em', weight: 'bold' }),
    h(Button, { label: 'Dim displays', variant: 'soft', onPress: () => { set({ bright: 20 }); dispatch('displays.setBrightness', { id: '1', brightness: 20 }); } }),
    error ? h(Badge, { label: 'Needs approval', tone: 'warn' }) : null);
}
mount(App);
with: capabilities {"net.fetch":["api.open-meteo.com"],"dispatch":["displays.setBrightness"]}
""";
}
