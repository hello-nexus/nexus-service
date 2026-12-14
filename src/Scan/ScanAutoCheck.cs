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
        var last = _scan.LastScanUtcMs;
        var age = _now() - last;
        var aged = age >= (long)Interval.TotalMilliseconds;
        var retry = !aged && age >= (long)RetryUnexplainedAfter.TotalMilliseconds && _scan.UnexplainedCount > 0;
        if (!aged && !retry)
        {
            return ScanAutoCheckResult.NotDue;
        }
        if (!await _scan.IsEntitledAsync(ct).ConfigureAwait(false))
        {
            return ScanAutoCheckResult.NotDue;
        }
        if (_busy() || !_scan.Start(background: true).Started)
        {
            return ScanAutoCheckResult.Deferred;
        }
        try
        {
            await _scan.Current!.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _scan.Cancel();
            throw;
        }
        if (_scan.Status().LastResult != "ok")
        {
            return ScanAutoCheckResult.Failed;
        }
        // A retry of unexplained items is not news: only the daily check reaches the Home.
        if (aged)
        {
            _record(HandledEventKinds.ScanChecked, Label, Detail(_scan.Summarize(last)));
        }
        return ScanAutoCheckResult.Completed;
    }
}
