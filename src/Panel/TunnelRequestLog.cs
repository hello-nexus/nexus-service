using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nexus.Service.Platform;

namespace Nexus.Service.Panel;

/// <summary>
/// Diagnostic trail for HTTP requests arriving over the Q-series reverse tunnel, so a bundle
/// shows whether the panel WebView ever requests its page and what fails. Logs method, the
/// matched route template (never the concrete path, which can carry a bearer token, nor the
/// query string), status, duration and a client class derived from the User-Agent and qshell's
/// build header; no raw header values, tokens or bodies. The first
/// <see cref="Budget"/> requests after each <see cref="Rearm"/> are logged one per line, then
/// a rate-limited summary line replaces them.
/// During a run of 401s the budget is set aside: each request kind's first occurrence is logged, the rest summarized.
/// </summary>
public sealed class TunnelRequestLog
{
    internal const int Budget = 40;
    internal static readonly TimeSpan SummaryInterval = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action<string> _sink;
    private int _remaining = Budget;
    private int _suppressed;
    private int _ok;
    private int _clientError;
    private int _serverError;
    private DateTimeOffset _lastSummaryAt;

    public TunnelRequestLog() : this(() => DateTimeOffset.UtcNow, ServiceLog.Info) { }

    internal TunnelRequestLog(Func<DateTimeOffset> clock, Action<string> sink)
    {
        _clock = clock;
        _sink = sink;
        _lastSummaryAt = clock();
    }

    /// <summary>Restores the per-request budget; called on each first sighting or re-arm of the panel.</summary>
    public void Rearm()
    {
        lock (_gate)
        {
            _remaining = Budget;
            _lastSummaryAt = _clock();
            _suppressed = _ok = _clientError = _serverError = 0;
        }
    }

    /// <summary>
    /// A logged path that cannot carry a secret: the route template when one matched, else only
    /// a plain first segment. Concrete paths are never logged.
    /// </summary>
    internal static string SafePath(string? routeTemplate, string path)
    {
        if (!string.IsNullOrEmpty(routeTemplate)) return routeTemplate;
        if (path == "/" || string.Equals(path, "/index.html", StringComparison.OrdinalIgnoreCase)) return path;
        var trimmed = path.TrimStart('/');
        var slash = trimmed.IndexOf('/');
        var first = slash < 0 ? trimmed : trimmed[..slash];
        var plain = first.Length is > 0 and <= 32 && first.All(c => char.IsAsciiLetter(c) || c == '-' || c == '_');
        if (!plain) return "(unmatched)";
        return slash < 0 ? "/" + first : "/" + first + "/*";
    }

    /// <summary>A run of 401s ends when no 401 has arrived for this long, so a later burst starts fresh.</summary>
    internal static readonly TimeSpan RunGap = TimeSpan.FromSeconds(10);

    /// <summary>Distinct method/route/status/client keys logged individually per 401 run; later ones are only counted.</summary>
    internal const int RunKeyCap = 32;

    private sealed class UnauthorizedRun
    {
        public DateTimeOffset Start;
        public DateTimeOffset Last;
        public DateTimeOffset LastSummaryAt;
        public int Count;
        public string LastRequest = "";
        public readonly HashSet<string> Seen = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Repeats = new(StringComparer.Ordinal);
        /// <summary>Requests of kinds past <see cref="RunKeyCap"/>; one counter, so memory and the summary stay bounded.</summary>
        public int Other;
    }

    private UnauthorizedRun? _run;

    /// <summary>Logs the start of a long-lived request (a socket upgrade) so a socket that never closes still shows.</summary>
    public void RecordOpen(string method, string path, string client = "") => Record(method, path, 101, null, client);

    /// <summary>
    /// While a 401 run is active the per-request budget does not apply: the first request of each
    /// method/route/status/client in the run is logged, repeats are counted into a summary at most once per
    /// <see cref="SummaryInterval"/> and at the run's end. A run ends on an authenticated success or after
    /// <see cref="RunGap"/> without a 401, checked when the next request arrives.
    /// </summary>
    public void Record(string method, string path, int status, long? durationMs, string client = "", bool authenticated = false)
    {
        // Written under the lock so lines from concurrent requests keep their order.
        lock (_gate)
        {
            var now = _clock();
            var tag = client.Length > 0 ? $" ({Sanitize(client)})" : "";
            var request = $"{Sanitize(method)} {Sanitize(path)}";
            if (_run is { } active)
            {
                if (authenticated && status < 400) EndRun(now, "an authenticated request succeeded");
                else if (now - active.Last >= RunGap) EndRun(now, $"no 401 for {RunGap.TotalSeconds:F0}s");
            }
            if (status == 401)
            {
                if (_run is null)
                {
                    _run = new UnauthorizedRun { Start = now, LastSummaryAt = now };
                    _sink($"[panel-tunnel] 401 run started: {request}{tag}");
                }
                _run.Last = now;
                _run.Count++;
                _run.LastRequest = request + tag;
            }
            if (_run is { } run)
            {
                var key = $"{request} -> {status}{tag}";
                if (run.Seen.Contains(key))
                {
                    run.Repeats[key] = run.Repeats.GetValueOrDefault(key) + 1;
                }
                else if (run.Seen.Count >= RunKeyCap)
                {
                    run.Other++;
                }
                else
                {
                    run.Seen.Add(key);
                    _sink(RequestLine(request, status, durationMs, tag));
                    return;
                }
                if (now - run.LastSummaryAt >= SummaryInterval) FlushRepeats(run, now);
            }
            else if (_remaining > 0)
            {
                _remaining--;
                _sink(RequestLine(request, status, durationMs, tag));
            }
            else
            {
                _suppressed++;
                if (status >= 500) _serverError++;
                else if (status >= 400) _clientError++;
                else _ok++;
                if (now - _lastSummaryAt >= SummaryInterval)
                {
                    _sink($"[panel-tunnel] {_suppressed} further requests: {_ok} ok, {_clientError} 4xx, {_serverError} 5xx");
                    _lastSummaryAt = now;
                    _suppressed = _ok = _clientError = _serverError = 0;
                }
            }
        }
    }

    private static string RequestLine(string request, int status, long? durationMs, string tag) =>
        durationMs is long ms
            ? $"[panel-tunnel] {request} -> {status} in {ms}ms{tag}"
            : $"[panel-tunnel] {request} -> {status} (open){tag}";

    private void EndRun(DateTimeOffset now, string reason)
    {
        var run = _run!;
        FlushRepeats(run, now);
        _sink($"[panel-tunnel] 401 run ended after {(run.Last - run.Start).TotalSeconds:F0}s ({reason}): {run.Count} 401s, last {run.LastRequest}");
        _run = null;
    }

    private void FlushRepeats(UnauthorizedRun run, DateTimeOffset now)
    {
        run.LastSummaryAt = now;
        if (run.Repeats.Count == 0 && run.Other == 0) return;
        var parts = run.Repeats.Select(kv => $"{kv.Key} x{kv.Value}");
        if (run.Other > 0) parts = parts.Append($"+{run.Other} other");
        _sink("[panel-tunnel] requests during 401 run: " + string.Join(", ", parts));
        run.Repeats.Clear();
        run.Other = 0;
    }

    // The path is client-controlled; keep a hostile one from forging log lines.
    private static string Sanitize(string value)
    {
        var clipped = value.Length > 200 ? value[..200] : value;
        return clipped.Replace('\r', '_').Replace('\n', '_');
    }
}
