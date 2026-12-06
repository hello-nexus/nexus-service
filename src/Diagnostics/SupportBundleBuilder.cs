using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using Nexus.Service.Diagnostics.Cooling;
using Nexus.Service.Diagnostics.Storage;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;

namespace Nexus.Service.Diagnostics;

/// <summary>What a bug report needs in one ZIP: every log file, the OTA install logs, the OpenRGB daemon's own logs and config, redacted settings, live state, and the diagnostics JSON the health page shows.</summary>
public static class SupportBundleBuilder
{
    /// <summary>Append-only logs (helper, gpu, tray) never rotate; only their tail ships.</summary>
    internal const long MaxLogBytes = 5 * 1024 * 1024;

    /// <summary>Shared size cap of the whole service log stream (the live file plus its per-run archives), newest content first. Sized so <see cref="LogWindow"/> fits at the usual log rate, and <see cref="MaxBundleBytes"/> backs it up.</summary>
    internal const long MaxServiceLogBytes = 28L * 1024 * 1024;

    /// <summary>The service log stream and the Lian Li link logs ship by time: every line from this far back, unless a size limit cuts in first.</summary>
    internal static readonly TimeSpan LogWindow = TimeSpan.FromHours(72);
    internal const string ServiceLogEntry = "logs/nexus-service.log";

    /// <summary>Ceiling of the finished zip, kept under the upload limit people post it through; the log window shrinks until it fits.</summary>
    internal const long DefaultMaxBundleBytes = 9_000_000;

    private const long MinStreamSliceBytes = 64 * 1024;

    private static readonly System.Text.RegularExpressions.Regex ServiceArchive = new(@"^logs/nexus-service-\d{8}-\d{6}\.log$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private const string StartupSnapshotStart = "===== Nexus startup snapshot =====";
    private const string StartupSnapshotEnd = "===== end snapshot =====";

    public sealed class Sources
    {
        public string LogsDirectory { get; init; } = "";
        /// <summary>Per-user fallback log dirs (user-session writers land there when the shared dir is not writable for them), keyed by user label.</summary>
        public IReadOnlyList<(string Label, string Directory)> UserLogDirectories { get; init; } = Array.Empty<(string, string)>();
        /// <summary>Per-profile temp dirs searched for a hand-run installer's Setup Log, keyed by user label.</summary>
        public IReadOnlyList<(string Label, string Directory)> InstallerLogDirectories { get; init; } = Array.Empty<(string, string)>();
        /// <summary>Machine-wide temp dirs (not under a user profile) searched for the same Setup Log.</summary>
        public IReadOnlyList<string> InstallerSystemDirectories { get; init; } = Array.Empty<string>();
        /// <summary>Per-profile Nexus\updater dirs, where the update splash writes splash.log.</summary>
        public IReadOnlyList<(string Label, string Directory)> SplashLogDirectories { get; init; } = Array.Empty<(string, string)>();
        /// <summary>macOS launchd stdout and stderr files.</summary>
        public IReadOnlyList<string> LaunchdLogPaths { get; init; } = Array.Empty<string>();
        /// <summary>Linux journal text for the Nexus unit, collected by the caller; counted against the log budget.</summary>
        public string JournalText { get; init; } = "";
        /// <summary>The OTA staging dir: a failed silent install leaves its only trace in the Inno log there.</summary>
        public string UpdatesDirectory { get; init; } = "";
        public string OpenRgbConfigDirectory { get; init; } = "";
        public NexusSettings? Settings { get; init; }
        public SupportInfo Info { get; init; } = new();
        public string StartupSnapshot { get; init; } = "";
        public DiagnosticsHealthResponse? Health { get; init; }
        public IncidentsResponse? Incidents { get; init; }
        public SmartSnapshot? Smart { get; init; }
        public MemoryHealthResponse? Memory { get; init; }
        public GpuHealthResponse? Gpu { get; init; }
        public CoolingStallSnapshot? Cooling { get; init; }
        /// <summary>Every provider's live fan channels: duty, mode and RPM as each provider reports them (the chain's echoed duty for
        /// Lian Li wireless), which cooling.json (target duty only) does not carry. Settings-derived fields (Locked, Controlled,
        /// Role, Offset, renames) stay at their defaults here; settings.json holds them.</summary>
        public List<FanChannel>? Fans { get; init; }
        public SystemDiagnosticsResponse? System { get; init; }
        public UsbTopologyReport? UsbTopology { get; init; }
        /// <summary>Per attached Q-series panel, the composed logcat excerpt text keyed by adb serial.</summary>
        public IReadOnlyList<(string Serial, string Text)> QSeriesLogcats { get; init; } = Array.Empty<(string, string)>();
        /// <summary>The saved PC setup record, shaped like GET /system/setup; written with free-text item names blanked.</summary>
        public Models.Lighting.PcSetupResponse? PcSetup { get; init; }
        /// <summary>OS account names whose home paths are rewritten to a placeholder in every text file.</summary>
        public IReadOnlyList<string> UserNames { get; init; } = Array.Empty<string>();
        public string MachineName { get; init; } = "";
        /// <summary>Further host names the logs carry for this PC, such as the DNS name behind a 15-character NetBIOS name.</summary>
        public IReadOnlyList<string> OtherHostNames { get; init; } = Array.Empty<string>();
        /// <summary>Logon names that logs print as bare words.</summary>
        public IReadOnlyList<string> AccountNames { get; init; } = Array.Empty<string>();
        /// <summary>Clock for the log window; null means now.</summary>
        public DateTime? NowUtc { get; init; }
        /// <summary>Ceiling of the finished zip; the log window shrinks until the bundle fits.</summary>
        public long MaxBundleBytes { get; init; } = DefaultMaxBundleBytes;
        /// <summary>Uncompressed bytes for the logs outside the time-windowed ones, newest files first.</summary>
        public long LogBudgetBytes { get; init; } = DefaultLogBudgetBytes;
    }

    internal const long DefaultLogBudgetBytes = 72L * 1024 * 1024;

    /// <summary>A log file that may ship; its cost against the budget is its length capped at <see cref="MaxLogBytes"/>.</summary>
    internal sealed record LogCandidate(string EntryName, string Path, DateTime LastWriteUtc, long Length, bool MustBeUnder, string? ExpectedPrefix)
    {
        public long Cost => Math.Min(Length, CapFor(EntryName));
    }

    internal static long CapFor(string entryName) => entryName == ServiceLogEntry ? MaxServiceLogBytes : MaxLogBytes;

    private static readonly System.Text.RegularExpressions.Regex LineTimestamp = new(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?Z", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsServiceStream(string entryName) => entryName == ServiceLogEntry || ServiceArchive.IsMatch(entryName);

    private static bool IsLinkLog(string entryName) =>
        entryName.StartsWith("logs/", StringComparison.Ordinal) && Peripherals.LianLiWireless.Slv3LinkDiag.IsLogFileName(entryName[5..]);

    private static bool IsWindowed(string entryName) => IsServiceStream(entryName) || IsLinkLog(entryName);

    private static DateTime? TryStamp(string line)
    {
        var m = LineTimestamp.Match(line);
        return m.Success && DateTime.TryParse(m.Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    }

    /// <summary>Where a windowed log starts shipping: byte offset read from, lines skipped after it, and what would ship. A leading unstamped fragment ships only when nothing stamped is older than the window.</summary>
    internal sealed record WindowPlan(LogCandidate Candidate, long Start, int SkipLines, long Bytes, string First, string Last, bool CapCut);

    private static WindowPlan? PlanWindow(LogCandidate c, long cap, DateTime cutoffUtc)
    {
        try
        {
            using var stream = OpenLog(c);
            if (stream is null)
            {
                return null;
            }
            var start = Math.Max(0, stream.Length - cap);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var idx = 0;
            var skip = 0;
            long leadBytes = 0;
            long bytes = 0;
            var seenStamp = false;
            var inWindow = false;
            string first = "", last = "";
            while (reader.ReadLine() is { } line)
            {
                var m = LineTimestamp.Match(line);
                if (!inWindow)
                {
                    if (!m.Success)
                    {
                        if (!seenStamp)
                        {
                            leadBytes += line.Length + 1;
                        }
                    }
                    else
                    {
                        var stamped = DateTime.TryParse(m.Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t);
                        if (!stamped || t >= cutoffUtc)
                        {
                            inWindow = true;
                            skip = seenStamp ? idx : 0;
                            bytes = (seenStamp ? 0 : leadBytes) + line.Length + 1;
                            first = m.Value;
                            last = m.Value;
                        }
                        seenStamp = true;
                    }
                }
                else
                {
                    bytes += line.Length + 1;
                    if (m.Success)
                    {
                        last = m.Value;
                    }
                }
                idx++;
            }
            if (!seenStamp)
            {
                return new WindowPlan(c, start, 0, leadBytes, "", "", start > 0);
            }
            return new WindowPlan(c, start, skip, bytes, first, last, start > 0 && skip == 0 && inWindow);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static FileStream? OpenLog(LogCandidate c)
    {
        if (!File.Exists(c.Path))
        {
            return null;
        }
        var stream = new FileStream(c.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (c.MustBeUnder && !Lifecycle.UserDataSafety.HandleIsUnder(stream.SafeFileHandle, c.ExpectedPrefix))
        {
            stream.Dispose();
            return null;
        }
        return stream;
    }

    /// <summary>Redacts and writes a planned window line by line, so a large log never sits in memory as one string.</summary>
    private static void WriteWindow(ZipArchive zip, BundleRedactor r, WindowPlan plan, TimeSpan window)
    {
        try
        {
            using var stream = OpenLog(plan.Candidate);
            if (stream is null)
            {
                return;
            }
            stream.Seek(-1, SeekOrigin.End);
            var endsWithNewline = stream.ReadByte() == '\n';
            stream.Seek(plan.Start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var entry = zip.CreateEntry(plan.Candidate.EntryName);
            using var output = entry.Open();
            using var writer = new StreamWriter(output);
            if (plan.CapCut)
            {
                writer.Write(r.Apply($"[support-bundle] newest {plan.Bytes} bytes of {plan.Candidate.Length}\n"));
            }
            else if (plan.SkipLines > 0)
            {
                writer.Write($"[support-bundle] lines from the last {(int)window.TotalHours} h only\n");
            }
            for (var i = 0; i < plan.SkipLines; i++)
            {
                reader.ReadLine();
            }
            var pending = reader.ReadLine();
            while (pending is not null)
            {
                var next = reader.ReadLine();
                writer.Write(r.Apply(pending));
                if (next is not null || endsWithNewline)
                {
                    writer.Write('\n');
                }
                pending = next;
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The first and last line timestamps of a log text, empty when no line carries one.</summary>
    internal static (string First, string Last) TimestampSpan(string text)
    {
        var first = LineTimestamp.Match(text);
        if (!first.Success)
        {
            return ("", "");
        }
        var last = first;
        for (var m = first.NextMatch(); m.Success; m = m.NextMatch())
        {
            last = m;
        }
        return (first.Value, last.Value);
    }

    private static bool IsPinned(LogCandidate c) =>
        c.EntryName is ServiceLogEntry or "logs/" + DeviceIncidentLog.FileName or "logs/device-incidents.1.log"
        || (c.EntryName.StartsWith("logs/", StringComparison.Ordinal) && Peripherals.LianLiWireless.Slv3LinkDiag.IsLogFileName(c.EntryName[5..]));

    /// <summary>Newest first, taking each file that still fits in what is left of the budget.</summary>
    internal static List<LogCandidate> SelectWithinBudget(IEnumerable<LogCandidate> candidates, long budget)
    {
        var chosen = new List<LogCandidate>();
        // The current service log, the device incident logs and the wireless link diagnostics always ship, then the rest fill what is left, newest first.
        var ordered = candidates.OrderByDescending(IsPinned).ThenByDescending(c => c.LastWriteUtc).ThenBy(c => c.EntryName, StringComparer.Ordinal);
        foreach (var c in ordered)
        {
            if (IsPinned(c))
            {
                budget -= c.Cost;
                chosen.Add(c);
            }
            else if (c.Cost <= budget)
            {
                budget -= c.Cost;
                chosen.Add(c);
            }
        }
        return chosen;
    }

    public static byte[] Build(Sources src)
    {
        var now = src.NowUtc ?? DateTime.UtcNow;
        var window = LogWindow;
        var bytes = BuildOnce(src, now, window);
        // The zip is the thing that must stay postable: shrink the time window, oldest content first, until it fits.
        for (var attempt = 0; attempt < 4 && bytes.Length > src.MaxBundleBytes && window > TimeSpan.FromHours(1); attempt++)
        {
            window = TimeSpan.FromTicks((long)(window.Ticks * Math.Min(0.8, src.MaxBundleBytes * 0.85 / bytes.Length)));
            bytes = BuildOnce(src, now, window);
        }
        return bytes;
    }

    private static byte[] BuildOnce(Sources src, DateTime now, TimeSpan window)
    {
        using var ms = new MemoryStream();
        var r = new BundleRedactor(src.UserNames, src.MachineName, src.OtherHostNames, src.AccountNames);
        var logs = new List<LogCandidate>();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteJson(zip, r, "support-info.json", src.Info, AppJsonContext.Default.SupportInfo);
            if (src.Settings is not null)
            {
                WriteJson(zip, r, "settings.json", Redact(src.Settings), PersistenceJsonContext.Default.NexusSettings);
            }
            WriteText(zip, r, "system-profile.txt", src.StartupSnapshot);
            AddLogs(logs, "logs/", src.LogsDirectory, "*.log");
            foreach (var pattern in SupportBundleExtras.ExtraLogPatterns)
            {
                AddLogs(logs, "logs/", src.LogsDirectory, pattern, accept: SupportBundleExtras.IsExtraLogCandidate);
            }
            AddPerUserLogs(logs, "logs/user-", src.UserLogDirectories, Path.Combine("AppData", "Local", "Nexus", "logs"), new[] { "*.log" });
            foreach (var pattern in SupportBundleExtras.ExtraLogPatterns)
            {
                AddPerUserLogs(logs, "logs/user-", src.UserLogDirectories, Path.Combine("AppData", "Local", "Nexus", "logs"), new[] { pattern }, SupportBundleExtras.IsExtraLogCandidate);
            }
            AddPerUserLogs(logs, "splash/user-", src.SplashLogDirectories, Path.Combine("AppData", "Local", "Nexus", "updater"), new[] { "splash.log" });
            var installerLogs = new List<LogCandidate>();
            AddPerUserLogs(installerLogs, "installer/user-", src.InstallerLogDirectories, Path.Combine("AppData", "Local", "Temp"), new[] { SupportBundleExtras.InstallerLogPattern }, SupportBundleExtras.IsNexusInstallerLog);
            var systemIndex = 0;
            foreach (var dir in src.InstallerSystemDirectories)
            {
                AddLogs(installerLogs, $"installer/system-{++systemIndex}/", dir, SupportBundleExtras.InstallerLogPattern, accept: SupportBundleExtras.IsNexusInstallerLog);
            }
            logs.AddRange(installerLogs.OrderByDescending(c => c.LastWriteUtc).ThenBy(c => c.EntryName, StringComparer.Ordinal).Take(SupportBundleExtras.InstallerLogKeep));
            foreach (var path in src.LaunchdLogPaths)
            {
                AddLogs(logs, "launchd/", Path.GetDirectoryName(path) ?? "", Path.GetFileName(path), mustBeUnder: true);
            }
            AddLogs(logs, "updates/", src.UpdatesDirectory, Update.UpdateInstaller.InstallLogGlob);
            AddFile(zip, r, "updates/" + Update.StagedInstallMarkerStore.MarkerFileName, Path.Combine(src.UpdatesDirectory, Update.StagedInstallMarkerStore.MarkerFileName));
            AddLogs(logs, "openrgb/logs/", Path.Combine(src.OpenRgbConfigDirectory, "logs"), "OpenRGB_*.log");
            AddFile(zip, r, "openrgb/OpenRGB.json", Path.Combine(src.OpenRgbConfigDirectory, "OpenRGB.json"));
            AddFile(zip, r, "openrgb/detector-map.json", Path.Combine(src.OpenRgbConfigDirectory, "detector-map.json"));
            if (src.Health is not null) WriteJson(zip, r, "diagnostics/health.json", src.Health, AppJsonContext.Default.DiagnosticsHealthResponse);
            if (src.Incidents is not null) WriteJson(zip, r, "diagnostics/incidents.json", src.Incidents, AppJsonContext.Default.IncidentsResponse);
            if (src.Smart is not null) WriteJson(zip, r, "diagnostics/smart.json", src.Smart, AppJsonContext.Default.SmartSnapshot);
            if (src.Memory is not null) WriteJson(zip, r, "diagnostics/memory.json", src.Memory, AppJsonContext.Default.MemoryHealthResponse);
            if (src.Gpu is not null) WriteJson(zip, r, "diagnostics/gpu.json", src.Gpu, AppJsonContext.Default.GpuHealthResponse);
            if (src.Cooling is not null) WriteJson(zip, r, "diagnostics/cooling.json", src.Cooling, AppJsonContext.Default.CoolingStallSnapshot);
            if (src.Fans is not null) WriteJson(zip, r, "diagnostics/fans.json", src.Fans, AppJsonContext.Default.ListFanChannel);
            if (src.System is not null) WriteJson(zip, r, "diagnostics/system.json", src.System, AppJsonContext.Default.SystemDiagnosticsResponse);
            if (src.UsbTopology is not null) WriteJson(zip, r, "diagnostics/usb-topology.json", src.UsbTopology, AppJsonContext.Default.UsbTopologyReport);
            if (src.PcSetup is not null) WriteJson(zip, r, "diagnostics/pc-setup.json", RedactPcSetup(src.PcSetup), AppJsonContext.Default.PcSetupResponse);
            var logcatNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (serial, text) in src.QSeriesLogcats)
            {
                var baseName = QSeriesLogcatExcerpt.EntryName(serial);
                var name = baseName;
                for (var n = 2; !logcatNames.Add(name); n++)
                {
                    name = baseName.Replace("-logcat.txt", $"-{n}-logcat.txt");
                }
                WriteText(zip, r, name, text);
            }
            var budget = src.LogBudgetBytes;
            if (src.JournalText.Length > 0)
            {
                WriteText(zip, r, "logs/journal-" + SupportBundleExtras.JournalUnitName + ".txt", src.JournalText);
                budget = Math.Max(0, budget - src.JournalText.Length);
            }
            var spans = new StringBuilder();
            var cutoff = now - window;
            var fullCutoff = now - LogWindow;
            var shrunk = window < LogWindow;
            var plans = new List<WindowPlan>();
            var rest = new List<LogCandidate>();
            foreach (var c in logs.Where(c => !IsWindowed(c.EntryName)))
            {
                rest.Add(c);
            }
            // The live service log and its per-run archives are one stream, newest first, sharing one cap.
            var remaining = MaxServiceLogBytes;
            var streamTrimmed = shrunk;
            var streamFirst = "";
            foreach (var c in logs.Where(c => IsServiceStream(c.EntryName)).OrderByDescending(c => c.LastWriteUtc).ThenBy(c => c.EntryName, StringComparer.Ordinal))
            {
                if (c.LastWriteUtc < cutoff)
                {
                    spans.Append(c.EntryName).Append(" nothing in window\n");
                    continue;
                }
                if (remaining < MinStreamSliceBytes)
                {
                    streamTrimmed = true;
                    spans.Append(c.EntryName).Append(" not shipped, service log cap reached\n");
                    continue;
                }
                if (PlanWindow(c, remaining, cutoff) is not { } plan)
                {
                    continue;
                }
                if (plan.Bytes == 0)
                {
                    spans.Append(c.EntryName).Append(" nothing in window\n");
                    continue;
                }
                streamTrimmed |= plan.CapCut;
                remaining -= plan.Bytes;
                if (plan.First.Length > 0 && (streamFirst.Length == 0 || string.CompareOrdinal(plan.First, streamFirst) < 0))
                {
                    streamFirst = plan.First;
                }
                plans.Add(plan);
            }
            foreach (var c in logs.Where(c => IsLinkLog(c.EntryName)))
            {
                if (c.LastWriteUtc < cutoff)
                {
                    spans.Append(c.EntryName).Append(" nothing in window\n");
                    continue;
                }
                if (PlanWindow(c, MaxLogBytes, cutoff) is not { } plan)
                {
                    continue;
                }
                if (plan.Bytes == 0)
                {
                    spans.Append(c.EntryName).Append(" nothing in window\n");
                    continue;
                }
                plans.Add(plan);
            }
            foreach (var plan in plans)
            {
                WriteWindow(zip, r, plan, window);
                var line = $"{plan.Candidate.EntryName} {plan.First} .. {plan.Last}";
                if (IsLinkLog(plan.Candidate.EntryName) && (plan.CapCut || shrunk) && ShortOfWindow(plan.First, fullCutoff))
                {
                    line += ShortNote(shrunk, MaxLogBytes, src.MaxBundleBytes);
                }
                spans.Append(line).Append('\n');
            }
            if (streamTrimmed && ShortOfWindow(streamFirst, fullCutoff))
            {
                spans.Append("service log stream ").Append(streamFirst).Append(ShortNote(shrunk, MaxServiceLogBytes, src.MaxBundleBytes)).Append('\n');
            }
            budget = Math.Max(0, budget - plans.Sum(p => p.Bytes));
            foreach (var c in SelectWithinBudget(rest, budget))
            {
                if (AddFile(zip, r, c.EntryName, c.Path, c.MustBeUnder, c.ExpectedPrefix) is { } span)
                {
                    spans.Append(span).Append('\n');
                }
            }
            if (spans.Length > 0)
            {
                WriteText(zip, r, "logs/included-spans.txt", spans.ToString());
            }
        }
        return ms.ToArray();
    }

    private static bool ShortOfWindow(string firstStamp, DateTime fullCutoff) =>
        DateTime.TryParse(firstStamp, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t) && t > fullCutoff;

    private static string ShortNote(bool shrunk, long cap, long maxBundle) =>
        $" SHORT: less than {(int)LogWindow.TotalHours} h shipped, " + (shrunk ? $"compressed bundle ceiling of {maxBundle / 1_000_000} MB reached" : $"size cap of {cap / (1024 * 1024)} MB reached");

    /// <summary>A copy with the user's own item names blanked; the source-gen round-trip keeps it AOT-safe.</summary>
    internal static Models.Lighting.PcSetupResponse RedactPcSetup(Models.Lighting.PcSetupResponse response)
    {
        var json = JsonSerializer.Serialize(response, AppJsonContext.Default.PcSetupResponse);
        var copy = JsonSerializer.Deserialize(json, AppJsonContext.Default.PcSetupResponse) ?? new Models.Lighting.PcSetupResponse();
        foreach (var item in copy.Setup.Items)
        {
            if (item.Custom is { } custom)
            {
                custom.Name = "<redacted>";
            }
        }
        // nexus-build derives each resolved object's label from the item's name.
        foreach (var obj in copy.Setup.Resolved.Objects)
        {
            if (obj.Label is not null)
            {
                obj.Label = "<redacted>";
            }
        }
        return copy;
    }

    /// <summary>A copy with every credential blanked; the source-gen round-trip keeps it AOT-safe and shaped like the file on disk.</summary>
    internal static NexusSettings Redact(NexusSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, PersistenceJsonContext.Default.NexusSettings);
        var copy = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings) ?? new NexusSettings();
        const string blank = "<redacted>";
        if (copy.Auth is not null)
        {
            copy.Auth.Token = blank;
            foreach (var session in copy.Auth.PanelPhoneSessions)
            {
                session.Hash = blank;
                session.RelayKey = blank;
                // A device push token is a credential to alert that phone.
                session.PushTarget = null;
                // The name is whatever the user called the phone, often their own.
                session.Name = blank;
            }
            var accountIndex = 0;
            var accountAliases = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var account in copy.Auth.CloudAccounts)
            {
                account.RefreshToken = blank;
                account.Email = blank;
                account.Username = blank;
                account.AvatarLarge = "";
                account.AvatarSmall = "";
                // A stable alias keeps "which account is active" readable without naming the cloud id.
                var alias = "account-" + ++accountIndex;
                // A settings file edited by hand can hold a JSON null where a string belongs; the export must survive it.
                accountAliases[account.AccountId ?? ""] = alias;
                account.AccountId = alias;
            }
            if (copy.Auth.ActiveCloudAccountId is { } active)
            {
                copy.Auth.ActiveCloudAccountId = accountAliases.GetValueOrDefault(active, blank);
            }
            if (copy.Auth.LibraryOwnerAccountId is { } owner)
            {
                copy.Auth.LibraryOwnerAccountId = accountAliases.GetValueOrDefault(owner, blank);
            }
            if (copy.Auth.LibraryHeldFor is { } heldFor)
            {
                copy.Auth.LibraryHeldFor = accountAliases.GetValueOrDefault(heldFor, blank);
            }
        }
        foreach (var assignment in copy.ProfileAssignments)
        {
            // A Windows SID and account name identify a person.
            assignment.UserId = blank;
            assignment.DisplayName = blank;
        }
        copy.HostDisplayName = string.IsNullOrEmpty(copy.HostDisplayName) ? "" : blank;
        copy.Steam.SteamId = string.IsNullOrEmpty(copy.Steam.SteamId) ? "" : blank;
        foreach (var location in copy.Weather.Locations)
        {
            // Saved coordinates are as precise as a street address; the label is kept only when it is a plain place name.
            location.Lat = 0;
            location.Lon = 0;
            if (location.Label is { } label && label.Any(char.IsDigit))
            {
                location.Label = blank;
            }
        }
        // The install id is what the mapping registry keys provenance and caps on.
        copy.Telemetry.InstallId = blank;
        copy.AiIntegration.Token = blank;
        copy.Obs.Password = blank;
        copy.Steam.ApiKey = blank;
        copy.Discord.ClientSecret = blank;
        copy.HomeAssistant.Token = blank;
        foreach (var light in copy.SmartLights.Devices)
        {
            light.Token = blank;
            light.StableKey = blank;
        }
        return copy;
    }

    /// <summary>The per-user fallback log dir of every profile, deduplicated, labeled by profile folder name.</summary>
    internal static List<(string Label, string Directory)> UserLogDirectoriesFor(IEnumerable<string> profiles) =>
        ProfileSubdirectoriesFor(profiles, "AppData", "Local", "Nexus", "logs");

    /// <summary>The same relative folder under every profile, deduplicated, labeled by profile folder name.</summary>
    internal static List<(string Label, string Directory)> ProfileSubdirectoriesFor(IEnumerable<string> profiles, params string[] relative)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string, string)>();
        foreach (var profile in profiles)
        {
            var trimmed = profile.TrimEnd('\\', '/');
            if (trimmed.Length == 0 || !seen.Add(trimmed))
            {
                continue;
            }
            var label = Path.GetFileName(trimmed);
            result.Add((label.Length == 0 ? "user" : label, Path.Combine(new[] { trimmed }.Concat(relative).ToArray())));
        }
        return result;
    }

    /// <summary>Per-user dirs sit under a profile the user controls while SYSTEM reads them: one user's folder must never break the export for everyone, so any failure skips that user. Junctioned dirs and linked files are refused, and each opened file must still resolve under the expected dir.</summary>
    private static void AddPerUserLogs(List<LogCandidate> logs, string prefix, IReadOnlyList<(string Label, string Directory)> dirs, string tailUnderProfile, string[] patterns, Func<string, bool>? accept = null)
    {
        var levels = tailUnderProfile.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).Length;
        var userIndex = 0;
        foreach (var (_, dir) in dirs)
        {
            try
            {
                if (Lifecycle.UserDataSafety.ChainHasReparsePoint(dir, levels))
                {
                    continue;
                }
                ++userIndex;
                string? profile = dir;
                for (var i = 0; i < levels; i++)
                {
                    profile = Path.GetDirectoryName(profile);
                }
                var expected = profile is null ? null : Lifecycle.UserDataSafety.ExpectedFinalPrefix(profile, tailUnderProfile);
                foreach (var pattern in patterns)
                {
                    AddLogs(logs, $"{prefix}{userIndex}/", dir, pattern, mustBeUnder: true, expectedPrefix: expected, accept: accept);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private static void AddLogs(List<LogCandidate> logs, string prefix, string dir, string pattern, bool mustBeUnder = false, string? expectedPrefix = null, Func<string, bool>? accept = null)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }
        foreach (var path in Directory.EnumerateFiles(dir, pattern))
        {
            if (mustBeUnder && Lifecycle.UserDataSafety.IsReparsePoint(path))
            {
                continue;
            }
            if (accept is not null && !accept(path))
            {
                continue;
            }
            try
            {
                var info = new FileInfo(path);
                logs.Add(new LogCandidate(prefix + info.Name, path, info.LastWriteTimeUtc, info.Length, mustBeUnder, expectedPrefix));
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Copies a file that the service may still be writing; a file past <see cref="MaxLogBytes"/> ships as its tail behind one header line.</summary>
    private static string? AddFile(ZipArchive zip, BundleRedactor r, string name, string path, bool mustBeUnder = false, string? expectedPrefix = null)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (mustBeUnder && !Lifecycle.UserDataSafety.HandleIsUnder(stream.SafeFileHandle, expectedPrefix))
            {
                return null;
            }
            var header = "";
            var cap = CapFor(name);
            if (stream.Length > cap)
            {
                header = $"[support-bundle] last {cap / (1024 * 1024)} MB of {stream.Length} bytes\n";
                stream.Seek(-cap, SeekOrigin.End);
            }
            using var reader = new StreamReader(stream);
            var raw = reader.ReadToEnd();
            var (first, last) = TimestampSpan(raw);
            var text = r.Apply(header + raw);
            var entry = zip.CreateEntry(name);
            using var output = entry.Open();
            using var writer = new StreamWriter(output);
            writer.Write(text);
            return $"{name} {first} .. {last}";
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The default encoder writes the placeholders' angle brackets as \u003C and \u003E; both are valid raw inside a JSON string.
    private static void WriteJson<T>(ZipArchive zip, BundleRedactor r, string name, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) =>
        WriteText(zip, r, name, UnescapeAngleBrackets(JsonSerializer.Serialize(value, typeInfo)));

    // An escaped backslash followed by u003C is literal text, not an escape: only an even run of backslashes before the backslash-u keeps the match an escape.
    private static readonly System.Text.RegularExpressions.Regex AngleEscape = new(@"(?<!\\)((?:\\\\)*)\\u003([CcEe])", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string UnescapeAngleBrackets(string json) =>
        AngleEscape.Replace(json, m => m.Groups[1].Value + (m.Groups[2].Value is "C" or "c" ? "<" : ">"));

    private static void WriteText(ZipArchive zip, BundleRedactor r, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream);
        writer.Write(r.Apply(content));
    }

    /// <summary>The startup-diagnostics block of the current run's log, so the hardware profile is readable without grepping the log.</summary>
    internal static string ReadStartupSnapshot()
    {
        var path = ServiceLog.LogFilePath ?? Path.Combine(ServiceLog.LogsDirectory, "nexus-service.log");
        if (!File.Exists(path))
        {
            return "";
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            var capturing = false;
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (!capturing && line.Contains(StartupSnapshotStart, StringComparison.Ordinal))
                {
                    capturing = true;
                }
                if (capturing)
                {
                    lines.Add(line);
                }
                if (capturing && line.Contains(StartupSnapshotEnd, StringComparison.Ordinal))
                {
                    break;
                }
            }
            return string.Join(Environment.NewLine, lines);
        }
        catch (IOException)
        {
            return "";
        }
    }
}

/// <summary>Live state captured at export time, next to the logs it explains.</summary>
public sealed class SupportInfo
{
    public string Version { get; set; } = "";
    public bool DevTools { get; set; }
    public string Os { get; set; } = "";
    public string MachineName { get; set; } = "";
    public string ExportedAtUtc { get; set; } = "";
    public double ServiceUptimeSeconds { get; set; }
    public List<string> ConflictsRunning { get; set; } = new();
    public bool ConflictScanReady { get; set; }

    /// <summary>Windows Dynamic Lighting state: available, enabled and LampArray count.</summary>
    public string DynamicLighting { get; set; } = "";
    public bool LightingBridgeActive { get; set; }
    public bool LightingRescanning { get; set; }
    public List<string> LightingDevices { get; set; } = new();
    public bool OpenRgbDaemonRunning { get; set; }
    public double OpenRgbDaemonUptimeSeconds { get; set; }

    /// <summary>Every NEXUS_* environment variable the service sees; values of TOKEN, KEY, SECRET and PASSWORD names are redacted.</summary>
    public Dictionary<string, string> NexusEnvironment { get; set; } = new();

    /// <summary>Override files the service reads that currently exist, keyed by path relative to the Nexus data dir.</summary>
    public Dictionary<string, string> OverrideFiles { get; set; } = new();

    /// <summary>Allowlisted vendor RGB apps by catalog id: install state, version when known, running.</summary>
    public Dictionary<string, string> VendorSoftware { get; set; } = new();
}
