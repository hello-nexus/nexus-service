using System;
using System.Linq;
using System.Threading;
using Nexus.Service.Platform;

namespace Nexus.Service.Panel;

/// <summary>
/// Diagnostic trail for HTTP requests arriving over the Q-series reverse tunnel, so a bundle
/// shows whether the panel WebView ever requests its page and what fails. Logs method, the
/// matched route template (never the concrete path, which can carry a bearer token, nor the
/// query string), status and duration: no headers, tokens or bodies. The first
/// <see cref="Budget"/> requests after each <see cref="Rearm"/> are logged one per line, then
/// a rate-limited summary line replaces them.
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

    /// <summary>Logs the start of a long-lived request (a socket upgrade) so a socket that never closes still shows.</summary>
    public void RecordOpen(string method, string path) => Record(method, path, 101, null);

    public void Record(string method, string path, int status, long? durationMs)
    {
        string? line = null;
        lock (_gate)
        {
            if (_remaining > 0)
            {
                _remaining--;
                line = durationMs is long ms
                    ? $"[panel-tunnel] {Sanitize(method)} {Sanitize(path)} -> {status} in {ms}ms"
                    : $"[panel-tunnel] {Sanitize(method)} {Sanitize(path)} -> {status} (open)";
            }
            else
            {
                _suppressed++;
                if (status >= 500) _serverError++;
                else if (status >= 400) _clientError++;
                else _ok++;
                var now = _clock();
                if (now - _lastSummaryAt >= SummaryInterval)
                {
                    line = $"[panel-tunnel] {_suppressed} further requests: {_ok} ok, {_clientError} 4xx, {_serverError} 5xx";
                    _lastSummaryAt = now;
                    _suppressed = _ok = _clientError = _serverError = 0;
                }
            }
        }
        if (line is not null) _sink(line);
    }

    // The path is client-controlled; keep a hostile one from forging log lines.
    private static string Sanitize(string value)
    {
        var clipped = value.Length > 200 ? value[..200] : value;
        return clipped.Replace('\r', '_').Replace('\n', '_');
    }
}
