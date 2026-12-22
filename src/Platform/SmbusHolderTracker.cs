using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace Nexus.Service.Platform;

/// <summary>
/// Tracks in-process SMBus users and abandoned-acquire events so HeldByOther logs distinguish an
/// in-process holder from another process without holding OS handles or polling.
/// </summary>
internal sealed class SmbusHolderTracker
{
    internal static SmbusHolderTracker Shared { get; } = new();

    private readonly Func<long> _nowMs;
    private readonly object _gate = new();
    private readonly List<ActiveEntry> _active = new();
    private long _nextId;
    private LastEntry? _last;
    private AbandonedEntry? _lastAbandoned;
    private long _abandonedCount;
    private string? _lastLoggedHeldKey;

    internal SmbusHolderTracker(Func<long>? nowMs = null) =>
        _nowMs = nowMs ?? (() => Environment.TickCount64);

    internal bool TryDescribeActive(out string detail)
    {
        lock (_gate)
        {
            if (_active.Count == 0)
            {
                detail = "";
                return false;
            }
            var sb = new StringBuilder();
            AppendActiveLocked(sb, _nowMs());
            detail = sb.ToString();
            return true;
        }
    }

    internal Scope Enter(string user)
    {
        var now = _nowMs();
        var tid = Environment.CurrentManagedThreadId;
        var name = Thread.CurrentThread.Name;
        long id;
        lock (_gate)
        {
            id = ++_nextId;
            _active.Add(new ActiveEntry(id, user, tid, name, now));
            _last = new LastEntry(user, tid, name, now, ReleasedAtMs: null);
        }
        return new Scope(this, id);
    }

    internal void RecordAbandoned(string user)
    {
        var now = _nowMs();
        var tid = Environment.CurrentManagedThreadId;
        var name = Thread.CurrentThread.Name;
        lock (_gate)
        {
            _abandonedCount++;
            _lastAbandoned = new AbandonedEntry(user, tid, name, now);
        }
    }

    internal void ObserveNonHeld()
    {
        lock (_gate)
        {
            _lastLoggedHeldKey = null;
        }
    }

    internal bool TryDescribeHeldOnChange(out string detail)
    {
        lock (_gate)
        {
            var key = BuildStateKeyLocked();
            if (string.Equals(key, _lastLoggedHeldKey, StringComparison.Ordinal))
            {
                detail = "";
                return false;
            }
            _lastLoggedHeldKey = key;
            detail = DescribeLocked(_nowMs());
            return true;
        }
    }

    internal string DescribeCurrent()
    {
        lock (_gate)
        {
            return DescribeLocked(_nowMs());
        }
    }

    private void Exit(long id)
    {
        var now = _nowMs();
        lock (_gate)
        {
            for (var i = _active.Count - 1; i >= 0; i--)
            {
                if (_active[i].Id != id)
                {
                    continue;
                }
                var entry = _active[i];
                _active.RemoveAt(i);
                _last = new LastEntry(entry.User, entry.ThreadId, entry.ThreadName, entry.AcquiredAtMs, ReleasedAtMs: now);
                break;
            }
        }
    }

    private string BuildStateKeyLocked()
    {
        var sb = new StringBuilder();
        sb.Append("a=");
        for (var i = 0; i < _active.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }
            sb.Append(_active[i].User).Append('#').Append(_active[i].ThreadId);
        }
        sb.Append("|l=");
        if (_last is { } last)
        {
            sb.Append(last.User).Append('#').Append(last.ThreadId).Append(last.ReleasedAtMs.HasValue ? ":r" : ":a");
        }
        sb.Append("|ab=").Append(_abandonedCount);
        return sb.ToString();
    }

    private void AppendActiveLocked(StringBuilder sb, long now)
    {
        sb.Append("in-process active=");
        for (var i = 0; i < _active.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }
            var a = _active[i];
            var heldMs = Math.Max(0, now - a.AcquiredAtMs);
            sb.Append(a.User).Append(" (tid=").Append(a.ThreadId);
            if (!string.IsNullOrEmpty(a.ThreadName))
            {
                sb.Append(" name=").Append(a.ThreadName);
            }
            sb.Append(" held=").Append(heldMs).Append("ms)");
        }
    }

    private string DescribeLocked(long now)
    {
        var sb = new StringBuilder();
        if (_active.Count > 0)
        {
            AppendActiveLocked(sb, now);
        }
        else
        {
            sb.Append("in-process active=none (likely another process, or our untracked RAM re-detection)");
            if (_last is { } last)
            {
                var agoMs = Math.Max(0, now - (last.ReleasedAtMs ?? last.AcquiredAtMs));
                sb.Append("; last=").Append(last.User).Append(" (tid=").Append(last.ThreadId);
                if (!string.IsNullOrEmpty(last.ThreadName))
                {
                    sb.Append(" name=").Append(last.ThreadName);
                }
                sb.Append(' ').Append(agoMs).Append("ms ago)");
            }
            else
            {
                sb.Append("; last=none");
            }
        }
        if (_abandonedCount > 0 && _lastAbandoned is { } ab)
        {
            var abAgoMs = Math.Max(0, now - ab.AtMs);
            sb.Append("; abandoned=").Append(_abandonedCount)
              .Append(" (last=").Append(ab.User).Append(" tid=").Append(ab.ThreadId);
            if (!string.IsNullOrEmpty(ab.ThreadName))
            {
                sb.Append(" name=").Append(ab.ThreadName);
            }
            sb.Append(' ').Append(abAgoMs).Append("ms ago)");
        }
        return sb.ToString();
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly SmbusHolderTracker? _tracker;
        private readonly long _id;

        internal Scope(SmbusHolderTracker tracker, long id)
        {
            _tracker = tracker;
            _id = id;
        }

        public void Dispose() => _tracker?.Exit(_id);
    }

    private readonly record struct ActiveEntry(long Id, string User, int ThreadId, string? ThreadName, long AcquiredAtMs);

    private readonly record struct LastEntry(string User, int ThreadId, string? ThreadName, long AcquiredAtMs, long? ReleasedAtMs);

    private readonly record struct AbandonedEntry(string User, int ThreadId, string? ThreadName, long AtMs);
}
