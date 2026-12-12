using System.Linq;
using Nexus.Service.Monitoring.Events;
using Nexus.Service.Monitoring.History;
using Xunit;

namespace Nexus.Service.Tests.Monitoring.Events;

public class EventKindFilterTests
{
    private static IMonitoringEventStore Seeded()
    {
        IMonitoringEventStore store = new InMemoryMetricsHistoryStore();
        long t = 1_000;
        // Old auto events first, then a flood of app-open that a plain limit would let evict them.
        store.Append(t++, "auto.alert", "a", "CPU", false);
        store.Append(t++, "thermalGuard", "g", null, false);
        store.Append(t++, "auto.idle-dim", "d", null, false);
        for (var i = 0; i < 5; i++)
        {
            store.Append(t++, "app-open", "app", $"p{i}", false);
        }
        store.Append(t++, "usb-attach", "u", null, false);
        return store;
    }

    private static string[] Kinds(System.Collections.Generic.IReadOnlyList<MonitoringEvent> events) => events.Select(e => e.Kind).ToArray();

    [Fact]
    public void AbsentFilterKeepsTheCurrentBehavior()
    {
        var store = Seeded();

        Assert.Equal(store.Query(0, 100_000, 4).Select(e => e.Id), store.Query(0, 100_000, 4, null).Select(e => e.Id));
        Assert.Equal(store.Query(0, 100_000, 4).Select(e => e.Id), store.Query(0, 100_000, 4, new EventKindFilter(null, null)).Select(e => e.Id));
    }

    [Fact]
    public void ExactIncludeMatchesOnlyThatKind()
    {
        var events = Seeded().Query(0, 100_000, 100, new EventKindFilter(new[] { "usb-attach" }, null));

        Assert.Equal(new[] { "usb-attach" }, Kinds(events));
    }

    [Fact]
    public void ADotSuffixIsAPrefixAndCombinesWithExactEntries()
    {
        var events = Seeded().Query(0, 100_000, 100, new EventKindFilter(new[] { "auto.", "thermalGuard" }, null));

        Assert.Equal(new[] { "auto.alert", "thermalGuard", "auto.idle-dim" }, Kinds(events));
    }

    [Fact]
    public void ExcludeRemovesAPrefixFamily()
    {
        var events = Seeded().Query(0, 100_000, 100, new EventKindFilter(null, new[] { "auto." }));

        Assert.DoesNotContain(events, e => e.Kind.StartsWith("auto."));
        Assert.Equal(7, events.Count);
    }

    [Fact]
    public void ExcludeWinsOverInclude()
    {
        var events = Seeded().Query(0, 100_000, 100, new EventKindFilter(new[] { "auto." }, new[] { "auto.alert" }));

        Assert.Equal(new[] { "auto.idle-dim" }, Kinds(events));
    }

    [Fact]
    public void TheLimitIsAppliedAfterFilteringAndKeepsTheNewest()
    {
        var store = Seeded();

        // A plain limit of 3 holds only the newest rows (app-open and usb), none of the auto events.
        Assert.DoesNotContain(store.Query(0, 100_000, 3), e => e.Kind.StartsWith("auto."));

        var events = store.Query(0, 100_000, 1, new EventKindFilter(new[] { "auto." }, null));

        Assert.Equal(new[] { "auto.idle-dim" }, Kinds(events));
    }

    [Fact]
    public void FilteringWorksThroughTheBroadcastingDecorator()
    {
        IMonitoringEventStore store = new BroadcastingMonitoringEventStore(Seeded(), new Nexus.Service.Sockets.MultiplexHub());

        var events = store.Query(0, 100_000, 100, new EventKindFilter(new[] { "auto." }, null));

        Assert.Equal(2, events.Count);
    }

    [Fact]
    public void ParseIgnoresEmptyEntriesAndTrims()
    {
        Assert.True(EventKindFilter.TryParseList(" auto. ,, thermalGuard,", out var entries, out var error));

        Assert.Null(error);
        Assert.Equal(new[] { "auto.", "thermalGuard" }, entries);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ,")]
    public void ParseOfNothingIsAnEmptyList(string? raw)
    {
        Assert.True(EventKindFilter.TryParseList(raw, out var entries, out _));
        Assert.Empty(entries);
    }

    [Fact]
    public void ParseRejectsTooManyEntriesAndTooLongAnEntry()
    {
        var many = string.Join(",", Enumerable.Range(0, EventKindFilter.MaxEntries + 1).Select(i => "k" + i));
        var atCap = string.Join(",", Enumerable.Range(0, EventKindFilter.MaxEntries).Select(i => "k" + i));

        Assert.False(EventKindFilter.TryParseList(many, out _, out var manyError));
        Assert.NotNull(manyError);
        Assert.True(EventKindFilter.TryParseList(atCap, out _, out _));
        Assert.False(EventKindFilter.TryParseList(new string('x', EventKindFilter.MaxEntryLength + 1), out _, out var longError));
        Assert.NotNull(longError);
        Assert.True(EventKindFilter.TryParseList(new string('x', EventKindFilter.MaxEntryLength), out _, out _));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("auto.,.")]
    [InlineData(" . ")]
    public void ParseRejectsABareDot(string raw)
    {
        Assert.False(EventKindFilter.TryParseList(raw, out _, out var error));
        Assert.NotNull(error);
    }
}
