using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Persistence;
using Nexus.Service.Platform.Linux.DBus;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// Loads a KWin script that moves the Nexus panel kiosk onto the Y70 and keeps
/// it fullscreen. Wayland gives clients no way to choose an output and KWin
/// places a new fullscreen window on the primary screen, so without this the
/// kiosk lands on the desktop monitor and self-registers with that monitor's
/// viewport. The script also keeps the kiosk out of the taskbar, pager and window
/// switcher. Same install path as LinuxScreenTimeProvider's nexus-focus script:
/// written by KWinScriptInstall and loaded over D-Bus on every start. Non-KDE compositors: the calls fail and are logged.
/// </summary>
internal static class LinuxKWinPanelPlacement
{
    private const string PluginName = "nexus-panel-y70";

    /// <summary>X11 WM_CLASS and Wayland app_id the Y70 kiosk is launched with (Firefox family via --name/--class, Chromium family via --class).</summary>
    internal const string PanelClass = "nexus-panel-y70";

    private const string ReportName = "org.nexus.PanelPlacement";
    private const string ReportPath = "/PanelPlacement";
    private const string KWinName = "org.kde.KWin";
    private const string BusName = "org.freedesktop.DBus";
    private const string BusPath = "/org/freedesktop/DBus";
    private const int WatchRearmMs = 600_000;

    // A bound for KWin exporting /Scripting after it claims its name, not a measured latency.
    private const int ReloadAttempts = 5;
    private const int ReloadBackoffMs = 250;

    private static readonly SemaphoreSlim LoadLock = new(1, 1);
    private static readonly BusChangeGate BusChanges = new();
    private static readonly object SetupGate = new();
    private static Func<int?> _kioskPid = static () => null;
    private static string? _wantedConnector;
    private static string? _loadedConnector;
    private static bool _loaded;
    private static bool _started;

    /// <summary>Reloads the script whenever the Y70's connector changes, and after a failed load; "" leaves only the portrait fallback.</summary>
    public static Task EnsureLoadedAsync(DBusConnection dbus, string connector, Func<int?> kioskPid)
    {
        _wantedConnector = connector;
        _kioskPid = kioskPid;
        Start(dbus);
        // A watcher parked on a bus that never came up gets another go at each kiosk spawn.
        BusChanges.Signal(busChanged: false);
        return LoadAsync(dbus, force: false);
    }

    internal static bool NeedsLoad(bool loaded, string? loadedConnector, string wanted, bool force)
        => force || !loaded || loadedConnector != wanted;

    /// <summary>True when a NameOwnerChanged body says org.kde.KWin gained an owner (first start or restart).</summary>
    internal static bool KWinAppeared(byte[] body)
    {
        try
        {
            var r = new DBusReader(body);
            var name = r.ReadString();
            r.ReadString();
            var newOwner = r.ReadString();
            return name == KWinName && newOwner.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The text a script report carries, or null for a body that is not a single string.</summary>
    internal static string? ReadReport(byte[] body)
    {
        try
        {
            return new DBusReader(body).ReadString();
        }
        catch
        {
            return null;
        }
    }

    private const int MaxReportLength = 200;

    /// <summary>A script report made safe for the log: control and format characters dropped, length capped without splitting a surrogate pair.</summary>
    internal static string SanitizeReport(string text)
    {
        var clean = new string(text.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format).ToArray());
        if (clean.Length <= MaxReportLength) return clean;
        var end = char.IsHighSurrogate(clean[MaxReportLength - 1]) ? MaxReportLength - 1 : MaxReportLength;
        return clean[..end];
    }

    /// <summary>KWin answers loadScript with -1 when the plugin name is still loaded or the script file is missing or unreadable; that is no script to run.</summary>
    internal static bool IsLoadedScriptId(int id) => id >= 0;

    private static async Task ClaimReportNameAsync(DBusConnection dbus)
    {
        try
        {
            // The first claim can come before anything has connected the bus.
            await dbus.StartAsync();
            var reply = await dbus.RequestNameAsync(ReportName);
            Console.Error.WriteLine($"[panel-kiosk] RequestName {ReportName} -> {reply}");
        }
        catch (Exception ex) { Console.Error.WriteLine($"[panel-kiosk] placement report name not owned: {ex.Message}"); }
    }

    private static readonly KioskWindowLatch Latch = new();

    /// <summary>Called right after the Y70 kiosk process starts; its windows are claimed against this spawn.</summary>
    internal static void KioskStarted(int kioskPid) => Latch.Begin(kioskPid);

    /// <summary>The service's answer to the script's Claim ("pid|window id"): whether this window is the one the kiosk process owns.</summary>
    internal static KioskPidOwnership.Verdict ClaimVerdict(string claimText, KioskWindowLatch latch, int? kioskPid, Func<int, int?> parentOf)
        => KioskPidOwnership.ParseClaim(claimText) is { } claim
            ? latch.Claim(claim.WindowId, claim.Pid, kioskPid, parentOf)
            : KioskPidOwnership.Verdict.NotOurs;

    private static DBusMessage? HandleReport(DBusConnection dbus, DBusMessage msg)
    {
        if (msg.Interface == ReportName && msg.Member == "Report" && ReadReport(msg.Body) is { } text)
        {
            Console.Error.WriteLine($"[panel-kiosk] placement: {SanitizeReport(text)}");
            return dbus.MakeReply(msg, "", null);
        }
        if (msg.Interface == ReportName && msg.Member == "Claim" && ReadReport(msg.Body) is { } claimText)
        {
            var verdict = ClaimVerdict(claimText, Latch, _kioskPid(), KioskPidOwnership.ReadParentPid);
            if (verdict == KioskPidOwnership.Verdict.Ours)
                Console.Error.WriteLine($"[panel-kiosk] placement: claimed the kiosk window ({SanitizeReport(claimText)})");
            return dbus.MakeReply(msg, "s", w => w.WriteString(KioskPidOwnership.Wire(verdict)));
        }
        if (msg.Interface == ReportName && msg.Member == "Adopt" && KioskPidOwnership.ParseClaim(ReadReport(msg.Body) ?? "") is { } adopted)
        {
            Latch.Adopt(adopted.WindowId, adopted.Pid, _kioskPid(), KioskPidOwnership.ReadParentPid);
            return dbus.MakeReply(msg, "", null);
        }
        return dbus.MakeErrorReply(msg, "org.freedesktop.DBus.Error.UnknownMethod", $"{msg.Interface}.{msg.Member}");
    }

    private static void Start(DBusConnection dbus)
    {
        lock (SetupGate)
        {
            if (_started) return;
            _started = true;
        }
        dbus.RegisterHandler(ReportPath, msg => HandleReport(dbus, msg));
        _ = ClaimReportNameAsync(dbus);
        dbus.Reconnected += () => OnBusChanged(dbus);
        LinuxSession.SessionAdopted += () => OnBusChanged(dbus);
        _ = Task.Run(() => WatchAsync(dbus));
    }

    // A new connection or session means a new KWin that has none of our scripts.
    private static void OnBusChanged(DBusConnection dbus)
    {
        _ = ClaimReportNameAsync(dbus);
        BusChanges.Signal(busChanged: true);
        _ = Task.Run(async () =>
        {
            await LoadLock.WaitAsync();
            try { _loaded = false; }
            finally { LoadLock.Release(); }
            await LoadAsync(dbus, force: false);
        });
    }

    // The one task that touches the NameOwnerChanged waiter. It survives bus loss: match rules die with the connection, so it re-arms after each reconnect.
    private static async Task WatchAsync(DBusConnection dbus)
    {
        // Kept across iterations: re-arming would orphan a live waiter, whose timeout then removes the new one's key.
        Task<DBusMessage>? next = null;
        var matchedFor = -1;
        while (true)
        {
            var seen = BusChanges.Version;
            var generation = BusChanges.Generation;
            try
            {
                await dbus.StartAsync();
                // Once per connection: only a bus change invalidates the match rule.
                if (matchedFor != generation)
                {
                    await dbus.AddMatchAsync(
                        $"type='signal',sender='{BusName}',interface='{BusName}',member='NameOwnerChanged',arg0='{KWinName}'");
                    matchedFor = generation;
                }
                // A waiter faulted by a disconnect belongs to the dead connection; a timed-out one is still re-armable.
                if (next is { IsFaulted: true } && next.Exception?.InnerException is not TimeoutException)
                    next = null;
                // Armed before the owner check so an appearance in between is not missed.
                next ??= dbus.WaitForSignalAsync(BusPath, "NameOwnerChanged", WatchRearmMs);
                // A bus change since the match was added may have left it on a dead connection.
                if (BusChanges.Version != seen) continue;
                if (await HasOwnerAsync(dbus))
                    await LoadWithRetryAsync(dbus, force: false);
                while (true)
                {
                    DBusMessage? signal = null;
                    // A bus change wakes the loop even when the waiter was armed on a connection that had just dropped.
                    var change = BusChanges.WaitAfterAsync(seen);
                    if (await Task.WhenAny(next, change) == change) break;
                    try { signal = await next; }
                    catch (TimeoutException) { }
                    next = dbus.WaitForSignalAsync(BusPath, "NameOwnerChanged", WatchRearmMs);
                    if (signal is not null && KWinAppeared(signal.Body))
                        await LoadWithRetryAsync(dbus, force: true);
                    if (BusChanges.Version != seen) break;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[panel-kiosk] KWin watch interrupted: {ex.Message}");
                // Only a dead-connection waiter is dropped; a live one is reused so its timeout cannot remove a replacement.
                if (next is { IsFaulted: true } && next.Exception?.InnerException is not TimeoutException)
                    next = null;
                matchedFor = -1;
                await BusChanges.WaitAfterAsync(seen);
            }
        }
    }

    private static async Task<bool> HasOwnerAsync(DBusConnection dbus)
    {
        try
        {
            await dbus.CallAsync(BusName, BusPath, BusName, "GetNameOwner", "s", w => w.WriteString(KWinName));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task LoadWithRetryAsync(DBusConnection dbus, bool force)
    {
        for (var attempt = 1; attempt <= ReloadAttempts; attempt++)
        {
            if (await LoadAsync(dbus, force)) return;
            if (attempt < ReloadAttempts) await Task.Delay(ReloadBackoffMs * attempt);
        }
    }

    private static async Task<bool> LoadAsync(DBusConnection dbus, bool force)
    {
        await LoadLock.WaitAsync();
        try
        {
            var connector = _wantedConnector;
            if (connector is null) return true;
            if (!NeedsLoad(_loaded, _loadedConnector, connector, force)) return true;
            _loaded = await LoadCoreAsync(dbus, connector);
            _loadedConnector = _loaded ? connector : null;
            return _loaded;
        }
        finally
        {
            LoadLock.Release();
        }
    }

    private static async Task<bool> LoadCoreAsync(DBusConnection dbus, string connector)
    {
        var scriptPath = WriteScript(connector);
        if (scriptPath is null) return false;
        try
        {
            try { await dbus.StartAsync(); } catch { }
            try
            {
                await dbus.CallAsync(KWinName, "/Scripting", "org.kde.kwin.Scripting", "unloadScript", "s",
                    w => w.WriteString(PluginName));
            }
            catch { }
            var reply = await dbus.CallAsync(KWinName, "/Scripting", "org.kde.kwin.Scripting", "loadScript", "ss",
                w =>
                {
                    w.WriteString(scriptPath);
                    w.WriteString(PluginName);
                });
            var id = new DBusReader(reply.Body).ReadInt32();
            if (!IsLoadedScriptId(id))
            {
                Console.Error.WriteLine($"[panel-kiosk] KWin placement script not loaded: loadScript returned {id}");
                return false;
            }
            try
            {
                await dbus.CallAsync(KWinName, $"/Scripting/Script{id}", "org.kde.kwin.Script", "run", "", null);
            }
            catch { }
            // KWin numbers a new script by the count of loaded ones, so after an unload that is not the
            // newest script the id equals a live script's and Script{id}.run never reaches this one.
            // Scripting.start runs every loaded script that is not running yet. It also unloads a
            // script package that is not EnabledByDefault, which the metadata below guards against.
            try
            {
                await dbus.CallAsync(KWinName, "/Scripting", "org.kde.kwin.Scripting", "start", "", null);
            }
            catch { }
            Console.Error.WriteLine($"[panel-kiosk] KWin placement script loaded (id {id})");
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[panel-kiosk] KWin placement script not loaded: {ex.Message}");
            return false;
        }
    }

    /// <summary>Counts bus changes so a waiter that missed one between reading the count and waiting still wakes.</summary>
    internal sealed class BusChangeGate
    {
        private readonly object _lock = new();
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _version;
        private int _generation;

        public int Version
        {
            get { lock (_lock) return _version; }
        }

        /// <summary>Counts only real bus changes (reconnect, new session), not spawn wake-ups.</summary>
        public int Generation
        {
            get { lock (_lock) return _generation; }
        }

        public void Signal(bool busChanged)
        {
            TaskCompletionSource old;
            lock (_lock)
            {
                _version++;
                if (busChanged) _generation++;
                old = _next;
                _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            old.TrySetResult();
        }

        public Task WaitAfterAsync(int seen)
        {
            lock (_lock) return _version != seen ? Task.CompletedTask : _next.Task;
        }
    }

    private static string? WriteScript(string connector)
    {
        try
        {
            return KWinScriptInstall.Install(PluginName, MetadataJson, Script(connector));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[panel-kiosk] KWin placement script write failed: {ex.Message}");
            return null;
        }
    }

    internal const string MetadataJson = """
{
  "KPackageStructure": "KWin/Script",
  "KPlugin": {
    "Id": "nexus-panel-y70",
    "Name": "Nexus panel on the Y70",
    "Description": "Pins the Nexus panel kiosk window to the Y70 and keeps it fullscreen.",
    "Version": "1.0",
    "EnabledByDefault": true,
    "Authors": [{ "Name": "Nexus" }]
  },
  "X-Plasma-API": "javascript",
  "X-Plasma-MainScript": "code/main.js"
}
""";

    internal static string Script(string connector)
    {
        var safe = new string(connector.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
        return ScriptTemplate
            .Replace("__TARGET_OUTPUT__", safe, StringComparison.Ordinal)
            .Replace("__PANEL_CLASS__", PanelClass, StringComparison.Ordinal);
    }

    // A native Chromium app window carries an app_id ending in the kiosk URL's
    // suffix, behind a browser-specific prefix. A Flatpak browser reports its
    // Flatpak app id for every window, the user's own included, so one window per
    // kiosk process is claimed by process ancestry instead: the service answers
    // Claim for the first window whose client pid descends from the kiosk it spawned.
    private const string ScriptTemplate = """
const TARGET_OUTPUT = "__TARGET_OUTPUT__";
const CHROMIUM_SUFFIX = "-localhost__panel-Default";
const PANEL_CLASS = "__PANEL_CLASS__";
const MIN_ASPECT = 3;
const MAX_ASKS = 3;
const SERVICE = "org.nexus.PanelPlacement";
const PATH = "/PanelPlacement";
const IFACE = "org.nexus.PanelPlacement";

function isPanel(w) {
  const c = String(w.resourceClass || "");
  return c === PANEL_CLASS || c.endsWith(CHROMIUM_SUFFIX);
}

function targetOutput() {
  const screens = workspace.screens;
  for (let i = 0; i < screens.length; i++) {
    if (TARGET_OUTPUT && screens[i].name === TARGET_OUTPUT) return screens[i];
  }
  for (let i = 0; i < screens.length; i++) {
    const s = screens[i];
    if (s.geometry.height > s.geometry.width && s.geometry.height / s.geometry.width >= MIN_ASPECT) return s;
  }
  return null;
}

// callDBus never runs its callback when the call errors, so no state waits on
// it: a failed ask just leaves the window unowned, and the per-window budget
// bounds how often the service is asked.
function claim(w, state, again) {
  if (state.owned || state.asks >= MAX_ASKS || !w.normalWindow) return;
  const pid = Number(w.pid);
  if (!(pid > 1)) return;
  state.asks++;
  callDBus(SERVICE, PATH, IFACE, "Claim", pid + "|" + String(w.internalId), function (reply) {
    if (String(reply) === "1") {
      state.owned = true;
      again(false);
    }
  });
}

function report(text) {
  callDBus("org.nexus.PanelPlacement", "/PanelPlacement", "org.nexus.PanelPlacement", "Report", text);
}

function screenNames() {
  const names = [];
  for (let i = 0; i < workspace.screens.length; i++) names.push(workspace.screens[i].name);
  return names.join(",");
}

// Window titles are personal data, so a report names the class and outputs only.
function describe(w) {
  return "class=" + w.resourceClass;
}

// Returns what it did so track() can report each distinct outcome once per window.
function place(w, state, again, mayClaim) {
  if (isPanel(w) && !state.adopted) {
    // A class match is the kiosk's own window: it takes the service's one-window latch so no later descendant can.
    state.adopted = true;
    callDBus(SERVICE, PATH, IFACE, "Adopt", Number(w.pid) + "|" + String(w.internalId));
  }
  if (!isPanel(w) && !state.owned) {
    if (mayClaim) claim(w, state, again);
    return String(w.caption || "").indexOf("Nexus") === 0 ? "unmatched " + describe(w) : "";
  }
  w.skipTaskbar = true;
  w.skipPager = true;
  w.skipSwitcher = true;
  const target = targetOutput();
  if (!target) return "no target output, screens=" + screenNames() + " " + describe(w);
  const from = w.output ? w.output.name : "none";
  if (from !== target.name) workspace.sendClientToScreen(w, target);
  w.fullScreen = true;
  return describe(w) + " from=" + from + " target=" + target.name;
}

// Chromium maps the surface first and sets the app_id afterwards, so the
// class seen at windowAdded can still be the launcher's. Re-check on every
// signal that follows the app_id: class, caption (set once the page loads)
// and geometry (the first configure after map).
function track(w) {
  if (!w) return;
  let last = "";
  const state = { owned: false, adopted: false, asks: 0 };
  const again = function (mayClaim) {
    const text = place(w, state, again, mayClaim);
    if (text && text !== last) {
      last = text;
      report(text);
    }
  };
  again(true);
  // Geometry fires per frame while a window is dragged, so it never asks the service.
  const triggers = [["windowClassChanged", true], ["captionChanged", true], ["frameGeometryChanged", false]];
  for (const [name, mayClaim] of triggers) {
    const sig = w[name];
    if (sig && typeof sig.connect === "function") sig.connect(function () { again(mayClaim); });
  }
}

workspace.windowList().forEach(track);
workspace.windowAdded.connect(track);
""";
}
