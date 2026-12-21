using System;
using System.Collections.Generic;
using System.Text;

namespace Nexus.Service.Diagnostics;

/// <summary>
/// Default-deny log-tag classification for Remote Assist session downloads (PLAN Section 11 R1).
/// Every service log tag is classified as either session-allowed (hardware, drivers, lighting,
/// cooling, sensors, diagnostics, lifecycle, update, auth, display, network health) or
/// session-excluded (processes, activity, media, games, browsers, deck/app launches, user
/// profiles/sessions, SDK apps/widgets, third-party accounts, shell).
/// Any tag that is excluded, unknown, or missing (and all its continuation lines) is dropped
/// from Remote Assist session downloads. Local user-saved bundles are unaffected.
/// </summary>
public static class SupportSessionLogTagPolicy
{
    public sealed record ExcludedTagGroup(string GroupName, string Reason, IReadOnlyList<string> Tags);

    /// <summary>
    /// Session-excluded log tag groups with a one-line reason per group.
    /// </summary>
    public static readonly IReadOnlyList<ExcludedTagGroup> ExcludedTagGroups = new ExcludedTagGroup[]
    {
        new(
            "Processes and activity monitoring",
            "Can carry running process names, window titles, screen-time, app detection, icons, or user audio sessions.",
            new[]
            {
                "app-detection",
                "audio-mixer",
                "audio-mixer-pusher",
                "audio-sessions",
                "diagnostics-temperatures-apps",
                "gpu-process-monitor",
                "icon-extract",
                "mac-focus",
                "mac-icon",
                "monitoring-history-apps",
                "monitoring-privacy",
                "privacy-watcher",
                "process-actions",
                "process-info",
                "process-monitor",
                "screen-time",
                "screentime",
                "screentime-store",
                "window-cloak",
                "windowset-demand",
            }),
        new(
            "Media, playback, and user files",
            "Can carry media player names, track or album metadata, or user-chosen gallery, wallpaper, and media filenames.",
            new[]
            {
                "album-art-hd",
                "audio-player",
                "beats",
                "gallery-resize",
                "klipy",
                "media",
                "media-import",
                "media-klipy",
                "media-library",
                "media-linux",
                "media-mac",
                "media-pusher",
                "media-stage",
                "media-topic",
                "panel-bg",
                "panel-bg-commit",
                "panel-bg-import",
                "panel-bg-klipy",
                "panel-bg-stage",
                "soundpad",
                "wallpaper-mac",
                "wallpaper-watch",
            }),
        new(
            "Games and FPS sessions",
            "Can carry played or installed game names and game-report filenames.",
            new[]
            {
                "fps-session",
                "fps-upload",
                "game-catalog",
                "game-reports",
            }),
        new(
            "Browsers, URLs, deck, and app launches",
            "Can carry user-configured URLs, browser paths, site icons, app launch targets, or recent apps.",
            new[]
            {
                "browser",
                "deck",
                "deck-app-presets",
                "deck-image",
                "deck-presets",
                "launch-focus",
                "open-app",
                "protocol",
                "recent-apps",
                "site-icon",
                "streamdeck",
            }),
        new(
            "User profiles, interactive sessions, clipboard, and helper client paths",
            "Can carry console usernames, profile names, clipboard errors, or third-party client binary paths.",
            new[]
            {
                "assist-pipe",
                "clipboard-helper",
                "clipboard-linux",
                "clipboard-mac",
                "clipboard-win",
                "console-user-sid",
                "helper-bootstrap",
                "helper-pipe",
                "oobe-session",
                "profiles",
                "profiles-switch",
                "profiles-sync",
                "user-session-task",
            }),
        new(
            "SDK apps, widgets, and user-authored content",
            "Can carry installed SDK app IDs, author log text, custom effect names, hotkeys, or reminders.",
            new[]
            {
                "app-data",
                "app-error",
                "app-presets",
                "apps",
                "apps-folder",
                "custom-effects",
                "hotkeys",
                "panel-presets",
                "reminders",
                "store",
                "widgets",
            }),
        new(
            "Third-party integrations and personal accounts or locations",
            "Can carry Discord, Twitch, Home Assistant, calendar, weather, stocks, AI, or cloud account details.",
            new[]
            {
                "ai-event-log",
                "assistant",
                "calendar",
                "cloud",
                "cloud-device",
                "cloud-sync",
                "discord-presence",
                "discord-rich-presence-service",
                "focus",
                "home-assistant-hub",
                "mcp-audit",
                "mcp-temperature-history",
                "stocks",
                "sun",
                "transfer",
                "transfer-notify",
                "twitch",
                "twitch-chat-hub",
                "weather",
                "webcam",
            }),
        new(
            "Shell commands, input injection, and arbitrary system actions",
            "Can carry arbitrary command arguments, file paths, or user-triggered input actions.",
            new[]
            {
                "input-win",
                "inputter-mac",
                "shell",
                "system-actions",
            }),
    };

    /// <summary>
    /// Session-allowed tags: hardware, device drivers, lighting engines, cooling, sensors,
    /// diagnostics, lifecycle, update, display topology, and network/relay health.
    /// </summary>
    public static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        // Hardware, sensors, cooling, and diagnostics
        "amd-dll",
        "amd-fan",
        "amd-sensors",
        "astral",
        "benchmark",
        "calibration",
        "cooling",
        "cooling-layout",
        "cooling-stall",
        "curve-engine",
        "diagnostics",
        "diagnostics-alert",
        "diagnostics-notify",
        "diagnostics-report",
        "diagnostics-temperatures",
        "drive-writes",
        "error-report",
        "event-log-monitor",
        "fan-control",
        "fan-names",
        "gpu",
        "gpu-luid",
        "gpu-probe",
        "hardware-inventory",
        "hub-sensors",
        "lhm",
        "lhm-warmup-service",
        "liquidctl",
        "metrics-history",
        "metrics-history-store",
        "metrics-sampler",
        "metrics-source",
        "monitoring-broadcaster",
        "monitoring-events",
        "monitoring-history",
        "oem-info",
        "pnp-problems",
        "sensor-alerts",
        "sensor-feed",
        "smart",
        "smbus",
        "startup-diagnostics",
        "support-bundle",
        "system-specs",
        "system-specs-prewarm-service",
        "thermal-guard",
        "write-health",

        // Peripherals, USB, HID, firmware, and lighting drivers
        "apk-flash",
        "asiahorse-umbra",
        "asiahorse-umbra-cooling",
        "asiahorse-umbra-lighting-writer",
        "asrock-lcd",
        "asus-ryujin-cooling",
        "asus-slc4-lcd",
        "aw5",
        "bulk-panel",
        "cmdcore-cooling",
        "cnvs",
        "cnvs-conn",
        "cnvs-lighting-writer",
        "conflict-notify",
        "conflict-startup-shutdown",
        "conflicts",
        "corsair",
        "corsair-cooling",
        "corsair-lcd",
        "corsair-lighting-writer",
        "corsair-nautilus-lcd",
        "corsair-psu",
        "d213",
        "deepcool-mystique",
        "desktop-mode",
        "device-control",
        "dfu-recovery",
        "dpi-stages",
        "driver-autolaunch",
        "dxgi-capture",
        "firmware",
        "firmware-store",
        "galahad2-lighting-writer",
        "galleon-sd",
        "galleon-sd-conn",
        "galleon-sd-dials-writer",
        "galleon-sd-onboard",
        "galleon-sd-writer",
        "govee-lan",
        "hid",
        "hid-mac",
        "hue-entertainment",
        "ibp",
        "ibp-conn",
        "ibp-lighting-writer",
        "io",
        "jpeg",
        "keeb",
        "keeb-conn",
        "keeb-input",
        "keeb-lighting-writer",
        "key-press",
        "lcd-lock",
        "lianli",
        "lianli-aio",
        "lianli-aio-cooling",
        "lianli-aio-lcd-cooling",
        "lianli-cooling",
        "lianli-flex",
        "lianli-flex-lcd",
        "lianli-flex-lighting-writer",
        "lianli-lighting-writer",
        "lianli-tl",
        "lianli-tl-cooling",
        "lianli-wireless",
        "lianli-wireless-cooling",
        "lianli-wireless-lcd",
        "lianli-wireless-lighting-writer",
        "lighting",
        "lighting-engine",
        "lighting-lock",
        "lighting-scene",
        "lighting-sleep",
        "lighting-stop",
        "live-sync",
        "logitech-speaker",
        "mappings",
        "minihub",
        "minihub-cooling",
        "minihub-heartbeat",
        "minihub-lighting-writer",
        "nollie",
        "nollie-lighting-writer",
        "np50",
        "np50-cooling",
        "np50-heartbeat",
        "np50-lighting-writer",
        "nzxt-fan-controller",
        "nzxt-fan-controller-cooling",
        "nzxt-kraken",
        "nzxt-kraken-cooling",
        "nzxt-kraken-lighting-writer",
        "openrgb",
        "openrgb-import",
        "openrgb-proc",
        "pawnio",
        "pawnio-install",
        "pawnio-notify",
        "pc-setup",
        "qseries-cooler",
        "qseries-cooler-heartbeat",
        "qseries-lighting-writer",
        "qseries-port-watcher",
        "qseries-transport-store",
        "render",
        "rgb-bridge",
        "ryujin-upload",
        "schedule-follow",
        "slv3-divisor-reset",
        "slv3-live-interlude",
        "slv3-upload-held",
        "smart-lights",
        "smart-lights-writer",
        "smarthub",
        "smarthub-cooling",
        "smarthub-heartbeat",
        "smarthub-lighting-writer",
        "steelseries-apex-oled",
        "streamdeck-conn",
        "streamdeck-input",
        "streamed-panel",
        "streamed-panel-store",
        "strimer",
        "strimer-lighting-writer",
        "tryx",
        "tryx-heartbeat",
        "usb-enum",
        "usb-notify",
        "usb-phone-watcher",
        "winusb",
        "xeneon-orient",
        "y70-case",
        "y70-display",
        "y70-display-heartbeat",
        "y70-orient",
        "y70-sync",
        "y70gt-lighting-writer",

        // Displays, panels, audio hardware, and platform UI
        "accent",
        "audio-linux",
        "audio-mac",
        "audio-win",
        "ddc",
        "ddc-scan",
        "desktop-migration",
        "displays",
        "displays-linux",
        "displays-mac",
        "displays-win",
        "idle-dim",
        "kwin-script",
        "mac-app",
        "mac-app-window",
        "mac-idle-dim",
        "mac-lock",
        "mac-lock-input",
        "mac-notify",
        "mac-startup",
        "mac-status-bar",
        "mac-theme",
        "mirror-diag",
        "monitor-enum",
        "overlay-helper",
        "overlay-host",
        "overlay-supervisor",
        "panel",
        "panel-auto-promote",
        "panel-kiosk",
        "panel-orientation",
        "panel-relink",
        "panel-render",
        "panel-tunnel",
        "perf-overlay-editing",
        "perf-overlay-tray",
        "radios",
        "screen-capture-pusher",
        "screen-frame-source",
        "screen-mirror",
        "screen-preview",
        "screencast",
        "screencast-helper",
        "screencast-helper/gst",
        "theme-sync",
        "toast",
        "touch-map",
        "tray",
        "ui-language",
        "virtual-monitor",
        "volume",
        "volume-mac",

        // Service lifecycle, updates, persistence, auth, and network health
        "auto-restore",
        "boot",
        "child-job",
        "config-store",
        "data-migration",
        "data-paths",
        "dbus",
        "defaults",
        "dev-sim",
        "factory-reset",
        "features",
        "firewall",
        "fleet-event",
        "heartbeat",
        "helper",
        "helper-client",
        "helper-outbound",
        "helper-registry",
        "helper-sync",
        "install",
        "install-integrity",
        "launcher",
        "lifetime",
        "linux-startup",
        "machine-case",
        "mdns-advertiser",
        "multiplex-hub",
        "network",
        "network-address-change-listener",
        "network-win",
        "nexus-service",
        "nexus2",
        "nexus2-import",
        "ota-install",
        "ota-marker",
        "pair-notify",
        "persistence",
        "power-events",
        "profile",
        "relay-connection-service",
        "reopen-route",
        "resume",
        "rtc-session-manager",
        "sentry",
        "service-control",
        "service-log",
        "service-text",
        "session",
        "session-lock",
        "session-ready",
        "shutdown",
        "startup-delay",
        "system-case",
        "system-fonts",
        "system-preview",
        "telemetry",
        "tools",
        "tools:adb",
        "update",
        "usage",
    };

    /// <summary>
    /// Allowed dynamic tag prefixes emitted by hardware drivers (e.g. openrgb-proc/{label}).
    /// </summary>
    public static readonly string[] AllowedTagPrefixes =
    {
        "openrgb-proc/",
    };

    public static readonly HashSet<string> ExcludedTags = BuildExcludedSet();

    private static HashSet<string> BuildExcludedSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in ExcludedTagGroups)
        {
            foreach (var tag in group.Tags)
                set.Add(tag);
        }
        return set;
    }

    public static bool IsAllowedTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        if (ExcludedTags.Contains(tag))
            return false;
        if (AllowedTags.Contains(tag))
            return true;
        foreach (var prefix in AllowedTagPrefixes)
        {
            if (tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsClassifiedTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        if (AllowedTags.Contains(tag) || ExcludedTags.Contains(tag))
            return true;
        foreach (var prefix in AllowedTagPrefixes)
        {
            if (tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Parses a canonical timestamped log line (<c>YYYY-MM-DDTHH:mm:ss[.fff]Z LVL [tag] ...</c>).
    /// Sets <paramref name="isEntryStart"/> to true when the line begins a new timestamped entry,
    /// and extracts <paramref name="tag"/> if a bracketed tag immediately follows the level token.
    /// Lines without a timestamp prefix are continuation lines (<paramref name="isEntryStart"/> = false).
    /// </summary>
    public static void ParseLine(ReadOnlySpan<char> line, out bool isEntryStart, out string tag)
    {
        isEntryStart = false;
        tag = string.Empty;

        // Minimum canonical ISO-8601 UTC prefix: "2026-12-16T11:55:00Z " (21 chars)
        if (line.Length < 20
            || !char.IsDigit(line[0]) || !char.IsDigit(line[1]) || !char.IsDigit(line[2]) || !char.IsDigit(line[3])
            || line[4] != '-' || !char.IsDigit(line[5]) || !char.IsDigit(line[6])
            || line[7] != '-' || !char.IsDigit(line[8]) || !char.IsDigit(line[9])
            || line[10] != 'T')
        {
            return;
        }

        // Advance past timestamp token to first space
        var pos = 11;
        while (pos < line.Length && line[pos] != ' ')
            pos++;
        if (pos >= line.Length || line[pos - 1] != 'Z')
            return;

        isEntryStart = true;

        // Skip spaces after timestamp
        while (pos < line.Length && line[pos] == ' ')
            pos++;
        if (pos >= line.Length)
            return;

        // Optional level token (INF, WRN, ERR, DBG, INFO, WARN, ERROR, DEBUG)
        if (line[pos] != '[')
        {
            var lvlStart = pos;
            while (pos < line.Length && line[pos] != ' ')
                pos++;
            if (pos == lvlStart || pos >= line.Length)
                return;
            while (pos < line.Length && line[pos] == ' ')
                pos++;
        }

        if (pos >= line.Length || line[pos] != '[')
            return;

        var tagStart = pos + 1;
        var closeIdx = line[tagStart..].IndexOf(']');
        if (closeIdx <= 0)
            return;

        tag = line.Slice(tagStart, closeIdx).ToString();
    }

    /// <summary>
    /// Applies default-deny log-tag filtering (and drops continuation lines of excluded/unknown/untagged entries)
    /// to a multi-line log string for Remote Assist session downloads, redacting each kept line.
    /// Synthetic <c>[support-bundle] </c> header lines are preserved.
    /// </summary>
    public static string FilterLogTextForSession(string text, Func<string, string> redactLine)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var sb = new StringBuilder(text.Length);
        var keepCurrentEntry = false;
        var start = 0;
        var len = text.Length;

        while (start < len)
        {
            var nl = text.IndexOf('\n', start);
            var lineEnd = nl < 0 ? len : nl;
            var hasCr = lineEnd > start && text[lineEnd - 1] == '\r';
            var contentEnd = hasCr ? lineEnd - 1 : lineEnd;
            var lineSpan = text.AsSpan(start, contentEnd - start);

            bool emit;
            if (lineSpan.StartsWith("[support-bundle] ", StringComparison.Ordinal))
            {
                emit = true;
            }
            else
            {
                ParseLine(lineSpan, out var isEntryStart, out var tag);
                if (isEntryStart)
                {
                    keepCurrentEntry = IsAllowedTag(tag);
                    emit = keepCurrentEntry;
                }
                else
                {
                    emit = keepCurrentEntry;
                }
            }

            if (emit)
            {
                sb.Append(redactLine(lineSpan.ToString()));
                if (nl >= 0)
                    sb.Append('\n');
            }

            start = nl < 0 ? len : nl + 1;
        }

        return sb.ToString();
    }
}
