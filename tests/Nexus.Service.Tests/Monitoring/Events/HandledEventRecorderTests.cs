using System;
using System.Linq;
using Nexus.Service.Monitoring.Events;
using Xunit;

namespace Nexus.Service.Tests.Monitoring.Events;

public class HandledEventRecorderTests
{
    private static (HandledEventRecorder Recorder, ListEventStore Store, Func<long> Clock, Action<long> Advance) Build()
    {
        long now = 1_000_000;
        var store = new ListEventStore();
        var recorder = new HandledEventRecorder(() => now, work => work());
        recorder.Attach(store);
        return (recorder, store, () => now, ms => now += ms);
    }

    [Fact]
    public void RecordsOneEventWithTheKindLabelAndDetail()
    {
        var (recorder, store, _, _) = Build();

        recorder.Record(HandledEventKinds.ConflictEnded, "Ended a conflicting app", "Some App");

        var e = Assert.Single(store.All);
        Assert.Equal("auto.conflict-ended", e.Kind);
        Assert.Equal("Ended a conflicting app", e.Label);
        Assert.Equal("Some App", e.Detail);
        Assert.False(e.Custom);
        Assert.Equal(1_000_000, e.TUtcMs);
    }

    [Fact]
    public void AnEmptyDetailIsStoredAsNull()
    {
        var (recorder, store, _, _) = Build();

        recorder.Record(HandledEventKinds.IdleDim, "Dimmed", "");

        Assert.Null(Assert.Single(store.All).Detail);
    }

    [Theory]
    [InlineData(59_999, 1)]
    [InlineData(60_000, 2)]
    public void TheSameKindAndDetailCoalescesInsideTheWindow(int advanceMs, int expected)
    {
        var (recorder, store, _, advance) = Build();

        recorder.Record(HandledEventKinds.DeviceReconnected, "x", "Panel A");
        advance(advanceMs);
        recorder.Record(HandledEventKinds.DeviceReconnected, "x", "Panel A");

        Assert.Equal(expected, store.All.Count);
    }

    [Fact]
    public void ADifferentDetailOrKindIsNotCoalesced()
    {
        var (recorder, store, _, _) = Build();

        recorder.Record(HandledEventKinds.DeviceReconnected, "x", "Panel A");
        recorder.Record(HandledEventKinds.DeviceReconnected, "x", "Panel B");
        recorder.Record(HandledEventKinds.Alert, "x", "Panel A");

        Assert.Equal(3, store.All.Count);
    }

    [Fact]
    public void EventsBeforeTheStoreIsAttachedAreHeldAndWrittenWithTheirOwnTime()
    {
        long now = 5_000;
        var recorder = new HandledEventRecorder(() => now, work => work());
        recorder.Record(HandledEventKinds.SettingsRescued, "Recovered");
        now = 9_000;
        var store = new ListEventStore();

        recorder.Attach(store);

        var e = Assert.Single(store.All);
        Assert.Equal("auto.settings-rescued", e.Kind);
        Assert.Equal(5_000, e.TUtcMs);
    }

    [Fact]
    public void AFailingStoreNeverThrowsIntoTheCaller()
    {
        var (recorder, store, _, _) = Build();
        store.Throw = new InvalidOperationException("disk full");

        var ex = Record.Exception(() => recorder.Record(HandledEventKinds.Alert, "x", "CPU"));

        Assert.Null(ex);
        Assert.Empty(store.All);
    }

    [Fact]
    public void AThrowingClockNeverThrowsIntoTheCaller()
    {
        var recorder = new HandledEventRecorder(() => throw new InvalidOperationException("clock"), work => work());

        Assert.Null(Record.Exception(() => recorder.Record(HandledEventKinds.Alert, "x")));
    }

    [Fact]
    public void EveryKindUsesTheAutoPrefix()
    {
        var kinds = typeof(HandledEventKinds).GetFields()
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        Assert.Equal(21, kinds.Count);
        Assert.All(kinds, k => Assert.StartsWith("auto.", k));
        Assert.Equal(kinds.Count, kinds.Distinct().Count());
    }

    [Fact]
    public void TheFirstAttachedStoreWinsAndALaterOneCannotTakeOver()
    {
        var first = new ListEventStore();
        var second = new ListEventStore();
        var recorder = new HandledEventRecorder(() => 1, work => work());
        recorder.Attach(first);
        recorder.Attach(second);

        recorder.Record(HandledEventKinds.Alert, "x", "CPU");

        Assert.Single(first.All);
        Assert.Empty(second.All);
    }

    [Fact]
    public void ADetachedStoreIsNeverWrittenToAndEventsAreHeldAgain()
    {
        var gone = new ListEventStore();
        var next = new ListEventStore();
        var recorder = new HandledEventRecorder(() => 1, work => work());
        recorder.Attach(gone);
        recorder.Detach(next);
        recorder.Record(HandledEventKinds.Alert, "x", "CPU");
        recorder.Detach(gone);
        recorder.Record(HandledEventKinds.Alert, "x", "GPU");

        Assert.Single(gone.All);

        recorder.Attach(next);
        Assert.Equal("GPU", Assert.Single(next.All).Detail);
    }
}
