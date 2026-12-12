using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nexus.Service.Monitoring.Events;

namespace Nexus.Service.Tests.Monitoring.Events;

internal sealed class ListEventStore : IMonitoringEventStore
{
    private readonly object _gate = new();
    private readonly List<MonitoringEvent> _events = new();
    public Exception? Throw { get; set; }

    public MonitoringEvent Append(long tUtcMs, string kind, string label, string? detail, bool custom)
    {
        if (Throw is not null)
        {
            throw Throw;
        }
        lock (_gate)
        {
            var e = new MonitoringEvent(_events.Count + 1, tUtcMs, kind, label, detail, custom);
            _events.Add(e);
            return e;
        }
    }

    public IReadOnlyList<MonitoringEvent> All
    {
        get { lock (_gate) { return _events.ToList(); } }
    }

    public IReadOnlyList<MonitoringEvent> Query(long fromUtcMs, long toUtcMs, int limit) => All;
    public bool DeleteCustom(long id) => false;
    public void PruneOlderThan(long cutoffUtcMs) { }
}

/// <summary>Swaps the process-wide recorder for one that writes inline into a list, for the length of a test.
/// Captures are serialized against each other; events other tests emit meanwhile land in the list too, so
/// assertions filter by kind and a detail unique to the test.</summary>
internal sealed class HandledEventsCapture : IDisposable
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly HandledEventRecorder _previous;

    public ListEventStore Store { get; } = new();

    public HandledEventsCapture()
    {
        Gate.Wait();
        _previous = HandledEvents.Shared;
        var recorder = new HandledEventRecorder(dispatch: work => work());
        recorder.Attach(Store);
        HandledEvents.Shared = recorder;
    }

    public IReadOnlyList<MonitoringEvent> Of(string kind) => Store.All.Where(e => e.Kind == kind).ToList();

    public void Dispose()
    {
        HandledEvents.Shared = _previous;
        Gate.Release();
    }
}
