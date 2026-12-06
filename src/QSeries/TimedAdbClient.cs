using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdvancedSharpAdbClient;
using AdvancedSharpAdbClient.DeviceCommands;
using Nexus.Service.Platform;
using AdvancedSharpAdbClient.Models;
using AdvancedSharpAdbClient.Receivers;

namespace Nexus.Service.QSeries;

/// <summary>
/// The adb client calls the Q-series watcher and its device target make, each bounded.
/// A wedged adb server or a half-open USB-FFS transport otherwise holds the tick (and
/// the firmware route) on one call with no log line. On timeout the call is abandoned,
/// "tick stalled" is logged and a <see cref="TimeoutException"/> surfaces through the
/// callers' existing failure handling.
/// </summary>
internal class TimedAdbClient
{
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    private readonly AdbClient _inner = new();

    internal static async Task<T> Bounded<T>(
        string call, TimeSpan timeout, Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var task = run(cts.Token);
        try
        {
            return await task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && (ex is TimeoutException || (ex is OperationCanceledException && cts.IsCancellationRequested)))
        {
            cts.Cancel();
            ServiceLog.Info($"[qseries-port-watcher] tick stalled: {call} exceeded {timeout.TotalSeconds:F0}s");
            throw new TimeoutException($"{call} exceeded {timeout.TotalSeconds:F0}s");
        }
        finally
        {
            // An abandoned call may still fault later; observe it on every exit path.
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    internal static async Task Bounded(
        string call, TimeSpan timeout, Func<CancellationToken, Task> run, CancellationToken ct) =>
        await Bounded<bool>(call, timeout, async t => { await run(t).ConfigureAwait(false); return true; }, ct)
            .ConfigureAwait(false);

    public virtual Task<List<DeviceData>> GetDevicesAsync(CancellationToken ct) =>
        Bounded("adb devices", CallTimeout, async t => (await _inner.GetDevicesAsync(t)).ToList(), ct);

    public virtual Task<string> ConnectAsync(string host, int port, CancellationToken ct) =>
        Bounded("adb connect", CallTimeout, t => _inner.ConnectAsync(host, port, t), ct);

    public virtual Task ExecuteShellCommandAsync(DeviceData device, string command, IShellOutputReceiver receiver, CancellationToken ct) =>
        Bounded($"adb shell '{Truncate(command)}'", CallTimeout, t => _inner.ExecuteShellCommandAsync(device, command, receiver, t), ct);

    public virtual Task ExecuteShellCommandAsync(DeviceData device, string command, CancellationToken ct) =>
        Bounded($"adb shell '{Truncate(command)}'", CallTimeout, t => _inner.ExecuteShellCommandAsync(device, command, t), ct);

    public virtual Task RebootAsync(DeviceData device, CancellationToken ct) =>
        Bounded("adb reboot", CallTimeout, t => _inner.RebootAsync(device, t), ct);

    public virtual Task RemoveReverseForwardAsync(DeviceData device, string remote, CancellationToken ct) =>
        Bounded("adb reverse --remove", CallTimeout, t => _inner.RemoveReverseForwardAsync(device, remote, t), ct);

    public virtual Task CreateReverseForwardAsync(DeviceData device, string remote, string local, bool allowRebind, CancellationToken ct) =>
        Bounded("adb reverse", CallTimeout, t => _inner.CreateReverseForwardAsync(device, remote, local, allowRebind, t), ct);

    private static string Truncate(string s) => s.Length <= 40 ? s : s[..40];
}
