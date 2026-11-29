using System.Text;
using System.Text.RegularExpressions;

namespace Nexus.Service.Diagnostics;

/// <summary>Filtering, redaction and size capping for the Q-series panel logcat excerpt shipped in the support bundle.</summary>
public static class QSeriesLogcatExcerpt
{
    /// <summary>Cap on the filtered logcat text per panel; the newest lines win.</summary>
    internal const int MaxLogcatBytes = 300 * 1024;

    /// <summary>Per-adb-call bound so a wedged panel never blocks the export.</summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    internal const string LogcatCommand = "logcat -d -t 2000";
    internal const string QshellPackageCommand = "dumpsys package com.hellonexus.qshell";
    internal const string WebViewPackageCommand = "dumpsys package com.android.webview";
    internal const string ActivityCommand = "dumpsys activity activities";

    private static readonly Regex Keep = new(
        @"chromium|cr_|ReactNativeJS|ReactNative|console|qshell|WebView|AndroidRuntime|FATAL|ActivityManager.*qshell",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex PackageFields = new(
        @"versionName|versionCode|lastUpdateTime", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly Regex ResumedFields = new(
        @"mResumedActivity|topResumedActivity", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly Regex Drop = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}|account|e-?mail|password|passwd|secret|bearer\s|authorization|\btoken\b(?!=)|eyJ[A-Za-z0-9_\-]{8,}\.",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private static readonly Regex TokenQuery = new(
        @"(\btoken=)[^&\s""'#]*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    /// <summary>Lines worth keeping, token query values blanked, lines carrying account or credential patterns dropped, newest lines kept within <paramref name="maxBytes"/>.</summary>
    internal static string FilterLogcat(string raw, int maxBytes = MaxLogcatBytes)
    {
        var kept = new List<string>();
        foreach (var line in Lines(raw))
        {
            if (!Keep.IsMatch(line) || Drop.IsMatch(line))
            {
                continue;
            }
            kept.Add(TokenQuery.Replace(line, "$1<redacted>"));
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
        return string.Join("\n", kept.Skip(start));
    }

    internal static string FilterPackageDump(string raw) => GrepLines(raw, PackageFields);

    internal static string FilterActivityDump(string raw) => GrepLines(raw, ResumedFields);

    /// <summary>One bundle entry body. A section whose adb call failed carries a one-line note instead of output.</summary>
    internal static string Compose(string serial, IReadOnlyList<(string Title, string? Body, string? Error)> sections)
    {
        var sb = new StringBuilder();
        sb.Append("# Q-series panel ").Append(serial).Append('\n');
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
        var safe = new string(serial.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        return "diagnostics/qseries-" + (safe.Length == 0 ? "unknown" : safe) + "-logcat.txt";
    }

    private static string GrepLines(string raw, Regex pattern) =>
        string.Join("\n", Lines(raw).Where(l => pattern.IsMatch(l)).Select(l => l.Trim()));

    private static IEnumerable<string> Lines(string raw) =>
        raw.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);
}
