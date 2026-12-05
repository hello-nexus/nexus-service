using System.Collections.Concurrent;

namespace Nexus.Service.Platform.Displays;

/// <summary>
/// Keeps a late drag step from changing a level that a later call already committed. The web host numbers the calls
/// it sends for one target in the order the widget issued them; a call that carries that number is dropped when it is
/// older than the last committing call, however the requests were delivered or whether an earlier one was abandoned by
/// the caller and is still being processed. A call without a number is not ordered.
/// </summary>
public sealed class BrightnessWriteOrder
{
    private const int MaxTrackedTargets = 512;

    private sealed class Target
    {
        public readonly object Gate = new();
        public long LastCommit = -1;
    }

    private readonly ConcurrentDictionary<string, Target> _targets = new(StringComparer.Ordinal);

    /// <summary>
    /// Runs <paramref name="write"/> unless the call is older than the last commit for <paramref name="key"/>. The write is
    /// started under the key's lock, so two calls for one target cannot interleave their start; a write that returns a task
    /// has queued its level by the time it returns.
    /// </summary>
    public T Run<T>(string key, long? seq, bool commit, Func<T> write, Func<T> superseded)
    {
        if (seq is not { } order)
        {
            return write();
        }
        if (_targets.Count > MaxTrackedTargets)
        {
            _targets.Clear();
        }
        var target = _targets.GetOrAdd(key, static _ => new Target());
        lock (target.Gate)
        {
            if (order < target.LastCommit)
            {
                return superseded();
            }
            var result = write();
            if (commit)
            {
                target.LastCommit = order;
            }
            return result;
        }
    }
}
