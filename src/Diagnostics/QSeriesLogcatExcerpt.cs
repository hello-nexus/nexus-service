using System.Text;
using System.Text.RegularExpressions;

namespace Nexus.Service.Diagnostics;

/// <summary>Filtering and size capping for the Q-series panel logcat excerpt shipped in the support bundle. It fails closed: a line naming a credential-like field is dropped, never value-redacted. Percent-encoded names are not recognized.</summary>
public static partial class QSeriesLogcatExcerpt
{
    /// <summary>Cap on the filtered logcat text per panel; the newest lines win.</summary>
    internal const int MaxLogcatBytes = 300 * 1024;

    /// <summary>Per-adb-call bound so a wedged panel never blocks the export.</summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(8);

    internal const string PidCommand = "pidof com.hellonexus.qshell || ps -A | grep com.hellonexus.qshell";
    internal const string ScopedLogcatCommandFormat = "logcat -d -v threadtime -t 2000 --pid={0}";
    internal const string ErrorLogcatCommand = "logcat -d -v threadtime -t 300 '*:E'";
    /// <summary>The whole events buffer, bounded by the filter and the byte cap. A reboot clears it, so after a recovery reboot only the new boot is visible.</summary>
    internal const string EventsLogcatCommand = "logcat -d -b events -v threadtime";
    internal const string QshellPackageCommand = "dumpsys package com.hellonexus.qshell";
    internal const string WebViewPackageCommand = "dumpsys package com.android.webview";
    internal const string ActivityCommand = "dumpsys activity activities";

    internal const int MaxLineChars = 400;
    internal static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(20);


    // Per-frame and compositor chatter, which drowns the tail; matched anywhere in the line.
    [GeneratedRegex(@"BufferQueueProducer|BufferQueueConsumer|BLASTBufferQueue|SurfaceFlinger|Choreographer|GraphicBuffer|OpenGLRenderer|HWUI|SurfaceView|ViewRootImpl", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex Noise();

    // Bracketed surface and window names such as [com.hellonexus.qshell/...MainActivity#0] must never count as the process or tag.
    [GeneratedRegex(@"\[[^\]]*\]", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"chromium|cr_|ReactNativeJS|ReactNative|console|qshell|WebView|AndroidRuntime|FATAL|ActivityManager.*qshell", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex Keep();

    [GeneratedRegex(@"versionName|versionCode|lastUpdateTime", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex PackageFields();

    [GeneratedRegex(@"mResumedActivity|topResumedActivity", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ResumedFields();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}|account|e-?mail|password|passwd|secret|bearer\s|authorization|\btoken\b(?!=)|eyJ[A-Za-z0-9_\-]{8,}\.", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex Drop();

    [GeneratedRegex(@"[A-Za-z0-9+/=_\-]{32,}", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex BlobCandidate();

    [GeneratedRegex(@"/[a-z]{3,}(?:/|$)", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex PathSegment();

    private const int MixedCaseBlobChars = 40;

    /// <summary>True when the line carries an opaque secret-like run: a long base64, hex or id-like run holding a digit, or a longer
    /// mixed-case run without one. Runs are also split on '/' so an id inside a URL path is caught, which means paths carrying such
    /// a segment are dropped. A whole run containing '/' that does not look like a path also counts (base64 with slashes).</summary>
    internal static bool HasOpaqueBlob(string line)
    {
        foreach (Match m in BlobCandidate().Matches(line))
        {
            var run = m.Value;
            foreach (var segment in run.Split('/'))
            {
                if (segment.Length >= 32 && segment.Any(char.IsAsciiDigit))
                {
                    return true;
                }
                if (segment.Length >= MixedCaseBlobChars && segment.Any(char.IsAsciiLetterUpper) && segment.Any(char.IsAsciiLetterLower))
                {
                    return true;
                }
            }
            if (run.Contains('/') && run[0] != '/' && run.Any(char.IsAsciiDigit) && !PathSegment().IsMatch(run))
            {
                return true;
            }
        }
        return false;
    }

    // A credential-like name as a word or camelCase part: token, key, sig, auth, code, secret, password.
    [GeneratedRegex(@"(?<![A-Za-z])(?:token|key|sig|auth|code|secret|password)(?![a-z])|(?-i:(?<=[a-z])(?:Token|Key|Sig|Auth|Code|Secret|Password)(?![a-z]))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex SensitiveName();

    // One-word compounds (apikey, accesstoken, clientsecret) and cookies, matched anywhere in a word; false positives such as author are accepted.
    [GeneratedRegex(@"token|secret|passw|cookie|apikey|credential|bearer|session|auth", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex SensitiveSubstring();

    // Network and radio identity: network names, MACs and addresses other than loopback and the unspecified address.
    [GeneratedRegex(@"ssid|wlan|wifi|wpa_|bluetooth|bt_|hostapd|(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}|(?<!\d)(?<!\d\.)(?!127\.0\.0\.1(?!\d|\.\d)|0\.0\.0\.0(?!\d|\.\d))\d{1,3}(?:\.\d{1,3}){3}(?!\d|\.\d)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex NetworkIdentity();

    [GeneratedRegex(@"(?:(?<![0-9A-Za-z:])|(?<=[^:]:))[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?![0-9A-Za-z])", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex Ipv6Candidate();

    [GeneratedRegex(@"(?<![0-9A-Za-z])[0-9A-Fa-f]{12}(?![0-9A-Za-z])", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex BareMacCandidate();

    /// <summary>Network identity: names, MACs (separated or bare) and IPv4 or IPv6 addresses. A colon run counts as IPv6 only with a hex letter or a double colon, so clock times never match; loopback and the unspecified address are allowed.</summary>
    internal static bool HasNetworkIdentity(string line)
    {
        if (NetworkIdentity().IsMatch(line))
        {
            return true;
        }
        foreach (Match m in Ipv6Candidate().Matches(line))
        {
            var v = m.Value;
            if (v is "::" or "::1")
            {
                continue;
            }
            if (v.Contains("::") || v.Any(c => char.IsAsciiHexDigit(c) && !char.IsAsciiDigit(c)))
            {
                return true;
            }
        }
        foreach (Match m in BareMacCandidate().Matches(line))
        {
            if (m.Value.Any(char.IsAsciiDigit) && m.Value.Any(char.IsAsciiLetter))
            {
                return true;
            }
        }
        return false;
    }

    // System-wide error lines worth keeping, anchored on the threadtime tag field: the web stack, crashes, ANRs and process deaths. Message text never qualifies a line.
    [GeneratedRegex(@"^\S+\s+\S+\s+\d+\s+\d+\s+[VDIWEF]\s+(?:chromium|cr_\w*|ReactNative\w*|WebView\w*|AndroidRuntime|DEBUG|libc|ActivityManager|\w*qshell\w*)\s*:", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex ErrorKeep();

    // Renderer lifecycle in the events buffer: process start, death and kill, and system_server wtf, about the WebView, its sandboxed renderer or qshell.
    [GeneratedRegex(@"(?<![A-Za-z_])(?:am_proc_start|am_proc_died|am_kill|am_wtf)(?![A-Za-z_])", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex EventTag();

    [GeneratedRegex(@"com\.android\.webview|sandboxed_process|SandboxedProcessService|com\.hellonexus\.qshell", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex RendererSubject();

    /// <summary>Lines worth keeping, lines carrying account or credential patterns dropped, newest lines kept within <paramref name="maxBytes"/>.</summary>
    /// <param name="errorsOnly">True for the system-wide error tail: only the web stack, crash, ANR and process-death lines are kept.</param>
    /// <param name="eventsOnly">True for the events buffer: only process start, death, kill and wtf lines about the WebView, its sandboxed renderer or qshell are kept.</param>
    /// <param name="scoped">True for output already limited to the qshell process or to errors, where every non-noise line is kept; otherwise lines must match the relevant tags.</param>
    internal static string FilterLogcat(string raw, int maxBytes = MaxLogcatBytes, CancellationToken budget = default, bool scoped = false, bool errorsOnly = false, bool eventsOnly = false)
    {
        var kept = new List<string>();
        var truncated = false;
        // logcat prints oldest first; the events filter walks newest first so a spent budget drops the oldest lines, as the byte cap does.
        var source = eventsOnly ? Lines(raw).Reverse() : Lines(raw);
        foreach (var full in source)
        {
            // An events read keeps its newest match even when the budget is already spent.
            if (budget.IsCancellationRequested && (!eventsOnly || kept.Count > 0))
            {
                truncated = true;
                break;
            }
            // Match on a window past the cap so a secret straddling the cut is seen whole, yet every regex runs on bounded input.
            var line = full.Length > MaxLineChars + MatchWindowExtra ? full[..(MaxLineChars + MatchWindowExtra)] : full;
            if (Noise().IsMatch(line) || (!scoped && !Keep().IsMatch(Bracketed().Replace(line, ""))) || (errorsOnly && !ErrorKeep().IsMatch(line)) || (eventsOnly && !(EventTag().IsMatch(line) && RendererSubject().IsMatch(line))) || Drop().IsMatch(line) || SensitiveName().IsMatch(line) || SensitiveSubstring().IsMatch(line) || HasNetworkIdentity(line) || HasOpaqueBlob(line))
            {
                continue;
            }
            kept.Add(CutAtCap(line));
        }
        if (eventsOnly) kept.Reverse();
        var total = 0;
        var start = kept.Count;
        while (start > 0)
        {
            var cost = Encoding.UTF8.GetByteCount(kept[start - 1]) + 1;
            if (total + cost > maxBytes)
            {
                break;
            }
            total += cost;
            start--;
        }
        var text = string.Join("\n", kept.Skip(start));
        return truncated ? text + "\n(truncated: export time limit)" : text;
    }

    private const int MatchWindowExtra = 64;

    /// <summary>Cuts to the line cap and removes a partial token run left touching the cut, so no fragment of a longer secret ships.</summary>
    internal static string CutAtCap(string line)
    {
        if (line.Length <= MaxLineChars)
        {
            return line;
        }
        var end = MaxLineChars;
        if (IsRunChar(line[end]))
        {
            while (end > 0 && IsRunChar(line[end - 1]))
            {
                end--;
            }
        }
        return line[..end];
    }

    private static bool IsRunChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '_' or '-';

    internal static string FilterPackageDump(string raw) => GrepLines(raw, PackageFields());

    internal static string FilterActivityDump(string raw) => GrepLines(raw, ResumedFields());

    /// <summary>One bundle entry body. A section whose adb call failed carries a one-line note instead of output.</summary>
    internal static string Compose(string serial, IReadOnlyList<(string Title, string? Body, string? Error)> sections)
    {
        var sb = new StringBuilder();
        sb.Append("# Q-series panel ").Append(Label(serial)).Append('\n');
        foreach (var (title, body, error) in sections)
        {
            sb.Append("\n## ").Append(title).Append('\n');
            if (error is not null)
            {
                sb.Append("skipped: ").Append(error).Append('\n');
            }
            else if (string.IsNullOrWhiteSpace(body))
            {
                sb.Append("(no matching lines)\n");
            }
            else
            {
                sb.Append(body.TrimEnd('\n')).Append('\n');
            }
        }
        return sb.ToString();
    }

    /// <summary>Zip entry name for a panel; serial characters outside a safe set become underscores.</summary>
    internal static string EntryName(string serial)
    {
        var safe = new string(Label(serial).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        return "diagnostics/qseries-" + (safe.Length == 0 ? "unknown" : safe) + "-logcat.txt";
    }

    /// <summary>Collect-only receiver. The default one throws on any output line ending in "permission denied", "not found" or
    /// "No such file or directory", or containing "Unknown option", which ordinary app log lines do; the client wraps that as
    /// ShellCommandUnresponsiveException and the probe would fail.</summary>
    internal static AdvancedSharpAdbClient.Receivers.ConsoleOutputReceiver CreateReceiver() => new() { ParsesErrors = false };

    /// <summary>Awaits <paramref name="work"/> but gives up at the token even when the call itself ignores it; a late fault of the abandoned task is observed.</summary>
    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken token)
    {
        // Task.Run: work may block synchronously (a socket connect) before its first await, which WaitAsync alone cannot bound.
        var task = Task.Run(() => work(token), CancellationToken.None);
        _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return await task.WaitAsync(token);
    }

    /// <summary>A LAN address serial (ip:port) is never printed; only USB serials reach a bundle.</summary>
    private static string Label(string serial) => serial.Contains(':') ? "network" : serial;

    /// <summary>Runs the four probes per serial, each bounded by <paramref name="perCall"/>, the whole collection by <paramref name="total"/>.
    /// Hitting the total returns what was gathered and marks the rest skipped; only the caller's own cancellation propagates.</summary>
    internal static async Task<IReadOnlyList<(string Serial, string Text)>> CollectAsync(
        Func<CancellationToken, Task<IReadOnlyList<string>>> listSerials, Func<string, string, CancellationToken, Task<string>> shell,
        TimeSpan perCall, TimeSpan total, bool flashing, CancellationToken ct)
    {
        var result = new List<(string, string)>();
        if (flashing)
        {
            return result;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(total);
        IReadOnlyList<string> serials;
        try
        {
            using var listCts = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            listCts.CancelAfter(perCall);
            serials = await Bounded(listSerials, listCts.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var reason = ex is OperationCanceledException ? "timed out" : ex.GetType().Name;
            return new[] { ("unavailable", "q-series logcat skipped: " + reason + "\n") };
        }
        foreach (var serial in serials)
        {
            var sections = new List<(string Title, string? Body, string? Error)>();
            async Task<string?> Probe(string title, string command, Func<string, string> filter)
            {
                ct.ThrowIfCancellationRequested();
                if (budget.IsCancellationRequested)
                {
                    sections.Add((title, null, "export time limit"));
                    return null;
                }
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                cts.CancelAfter(perCall);
                try
                {
                    var raw = await Bounded(t => shell(serial, command, t), cts.Token);
                    sections.Add((title, filter(raw), null));
                    return raw;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    sections.Add((title, null, budget.IsCancellationRequested ? "export time limit" : ex is OperationCanceledException ? "timed out" : ex.GetType().Name));
                    return null;
                }
            }
            await Probe("qshell package", QshellPackageCommand, FilterPackageDump);
            await Probe("webview package", WebViewPackageCommand, FilterPackageDump);
            await Probe("resumed activity", ActivityCommand, FilterActivityDump);
            // Before the process and error logcats, the heavy reads that can spend the total budget: the renderer events are what the bundle exists to show.
            await Probe("renderer lifecycle (events)", EventsLogcatCommand, raw => FilterLogcat(raw, MaxLogcatBytes, budget.Token, scoped: true, eventsOnly: true));
            string? pidRaw = null;
            var pidTitle = "qshell process";
            var pidIndex = sections.Count;
            pidRaw = await Probe(pidTitle, PidCommand, raw => ParsePid(raw) is { } p ? "pid " + p : "");
            if (pidRaw is not null)
            {
                sections.RemoveAt(pidIndex);
                if (ParsePid(pidRaw) is { } pid)
                {
                    await Probe("logcat (qshell process)", string.Format(System.Globalization.CultureInfo.InvariantCulture, ScopedLogcatCommandFormat, pid),
                        raw => FilterLogcat(raw, MaxLogcatBytes, budget.Token, scoped: true));
                }
                else
                {
                    sections.Add(("logcat (qshell process)", null, "qshell is not running (no process id)"));
                }
            }
            await Probe("logcat (system errors)", ErrorLogcatCommand, raw => FilterLogcat(raw, MaxLogcatBytes, budget.Token, scoped: true, errorsOnly: true));
            result.Add((serial, Compose(serial, sections)));
        }
        return result;
    }


    /// <summary>The first process id in <c>pidof</c> output, or in a <c>ps</c> row (second column) naming the package; null when none.</summary>
    internal static int? ParsePid(string output)
    {
        foreach (var line in Lines(output))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }
            if (parts.All(p => p.All(char.IsAsciiDigit)) && int.TryParse(parts[0], out var direct) && direct > 0)
            {
                return direct;
            }
            if (parts.Length > 1 && parts[^1] == "com.hellonexus.qshell" && int.TryParse(parts[1], out var column) && column > 0)
            {
                return column;
            }
        }
        return null;
    }

    private static string GrepLines(string raw, Regex pattern) =>
        string.Join("\n", Lines(raw).Where(l => pattern.IsMatch(l)).Select(l => l.Trim()));

    private static IEnumerable<string> Lines(string raw) =>
        raw.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);
}
