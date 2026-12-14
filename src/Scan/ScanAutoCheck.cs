using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Monitoring.Events;

namespace Nexus.Service.Scan;

public enum ScanAutoCheckResult
{
    /// <summary>Nothing to do: too soon, no first scan yet, no Wingman Pro, or unsupported.</summary>
    NotDue,
    /// <summary>Due, but a scan, a cleanup, a game or a focus mode is in the way; ask again shortly.</summary>
    Deferred,
    Completed,
    Failed,
}

/// <summary>Re-checks the PC by itself once the last scan is a day old, so the findings stay current with no click.</summary>
public sealed class ScanAutoCheck
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>While something is still unexplained, a quiet re-check is allowed this often; the api only receives the items it has no answer for.</summary>
    public static readonly TimeSpan RetryUnexplainedAfter = TimeSpan.FromHours(6);

    public const string Label = "Wingman checked the PC";

    private readonly ScanService _scan;
    private readonly Func<bool> _busy;
    private readonly Action<string, string, string?> _record;
    private readonly Func<long> _now;

    /// <param name="busy">True while the user is in a game or a focus mode; the check waits.</param>
    /// <param name="record">Appends a handled event: kind, label, detail.</param>
    public ScanAutoCheck(ScanService scan, Func<bool> busy, Action<string, string, string?> record, Func<long>? now = null)
    {
        _scan = scan;
        _busy = busy;
        _record = record;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public static string Detail(ScanCheckSummary summary) => string.Create(
        CultureInfo.InvariantCulture, $"items={summary.Items};new={summary.New};recommended={summary.Recommended}");

    public async Task<ScanAutoCheckResult> RunIfDueAsync(CancellationToken ct)
    {
        if (!_scan.Supported || !_scan.FirstScanCompleted)
        {
            return ScanAutoCheckResult.NotDue;
        }
        var now = _now();
        var lastCheck = _scan.LastCheckUtcMs;
        // An age below zero means the clock moved back; the check runs and its stamp puts the schedule right.
        var aged = IsAged(now - lastCheck, Interval);
        var retry = !aged && IsAged(now - _scan.LastScanUtcMs, RetryUnexplainedAfter) && _scan.RetryableCount > 0;
        if (!aged && !retry)
        {
            return ScanAutoCheckResult.NotDue;
        }
        if (!await _scan.IsEntitledAsync(ct).ConfigureAwait(false))
        {
            return ScanAutoCheckResult.NotDue;
        }
        if (_busy())
        {
            return ScanAutoCheckResult.Deferred;
        }
        var (response, run) = _scan.StartRun(background: true, retry: !aged);
        if (!response.Started || run is null)
        {
            return ScanAutoCheckResult.Deferred;
        }
        string result;
        try
        {
            result = await run.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _scan.Cancel();
            throw;
        }
        if (result != "ok")
        {
            return ScanAutoCheckResult.Failed;
        }
        // A retry of unanswered items is not news: only the daily check reaches the Home.
        if (aged)
        {
            _record(HandledEventKinds.ScanChecked, Label, Detail(_scan.Summarize(lastCheck)));
        }
        return ScanAutoCheckResult.Completed;
    }

    private static bool IsAged(long ageMs, TimeSpan limit) => ageMs < 0 || ageMs >= (long)limit.TotalMilliseconds;
}
