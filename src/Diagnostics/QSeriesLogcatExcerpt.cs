using System.Text;
using System.Text.RegularExpressions;

namespace Nexus.Service.Diagnostics;

/// <summary>Filtering, redaction and size capping for the Q-series panel logcat excerpt shipped in the support bundle.</summary>
public static partial class QSeriesLogcatExcerpt
{
    /// <summary>Cap on the filtered logcat text per panel; the newest lines win.</summary>
    internal const int MaxLogcatBytes = 300 * 1024;

    /// <summary>Per-adb-call bound so a wedged panel never blocks the export.</summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(8);

    internal const string LogcatCommand = "logcat -d -t 2000";
    internal const string QshellPackageCommand = "dumpsys package com.hellonexus.qshell";
    internal const string WebViewPackageCommand = "dumpsys package com.android.webview";
    internal const string ActivityCommand = "dumpsys activity activities";

    internal const int MaxLineChars = 400;
    internal static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(20);

    private const string SensitiveName = @"[A-Za-z_]*(?:token|key|sig|auth|code|secret|password)[A-Za-z_]*";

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

    [GeneratedRegex("(" + SensitiveName + @"\s*=\s*)[^&\s""'#]*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex SensitiveQuery();

    // Key, optional closing quote (plain or backslash-escaped), colon, then a double-quoted, escaped-quote JSON, single-quoted or bare value.
    [GeneratedRegex(@"(" + SensitiveName + @"(?:\\?[""'])?\s*:\s*)(?:""(?:\\.|[^""\\])*""|\\""(?:[^""\\]|\\(?!""))*\\""|'[^']*'|[^\s,;&}""'\\]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex SensitiveJson();

    /// <summary>Lines worth keeping, token query values blanked, lines carrying account or credential patterns dropped, newest lines kept within <paramref name="maxBytes"/>.</summary>
    internal static string FilterLogcat(string raw, int maxBytes = MaxLogcatBytes, CancellationToken budget = default)
    {
        var kept = new List<string>();
        var truncated = false;
        foreach (var full in Lines(raw))
        {
            if (budget.IsCancellationRequested)
            {
                truncated = true;
                break;
            }
            // Match on a window past the cap so a secret straddling the cut is seen whole, yet every regex runs on bounded input.
            var line = full.Length > MaxLineChars + MatchWindowExtra ? full[..(MaxLineChars + MatchWindowExtra)] : full;
            if (!Keep().IsMatch(line) || Drop().IsMatch(line) || HasOpaqueBlob(line))
            {
                continue;
            }
            var clean = SensitiveJson().Replace(SensitiveQuery().Replace(line, "$1<redacted>"), "$1<redacted>");
            kept.Add(CutAtCap(clean));
        }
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
        var probes = new (string Title, string Command, Func<string, string> Filter)[]
        {
            ("qshell package", QshellPackageCommand, FilterPackageDump),
            ("webview package", WebViewPackageCommand, FilterPackageDump),
            ("resumed activity", ActivityCommand, FilterActivityDump),
            ("logcat", LogcatCommand, raw => FilterLogcat(raw, MaxLogcatBytes, budget.Token)),
        };
        foreach (var serial in serials)
        {
            var sections = new List<(string Title, string? Body, string? Error)>();
            foreach (var (title, command, filter) in probes)
            {
                ct.ThrowIfCancellationRequested();
                if (budget.IsCancellationRequested)
                {
                    sections.Add((title, null, "export time limit"));
                    continue;
                }
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                cts.CancelAfter(perCall);
                try
                {
                    sections.Add((title, filter(await Bounded(t => shell(serial, command, t), cts.Token)), null));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    sections.Add((title, null, budget.IsCancellationRequested ? "export time limit" : ex is OperationCanceledException ? "timed out" : ex.GetType().Name));
                }
            }
            result.Add((serial, Compose(serial, sections)));
        }
        return result;
    }

    private static string GrepLines(string raw, Regex pattern) =>
        string.Join("\n", Lines(raw).Where(l => pattern.IsMatch(l)).Select(l => l.Trim()));

    private static IEnumerable<string> Lines(string raw) =>
        raw.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);
}
