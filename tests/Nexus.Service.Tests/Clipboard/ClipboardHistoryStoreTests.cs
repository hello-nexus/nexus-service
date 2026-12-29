using Nexus.Service.Platform.Clipboard.History;
using Xunit;

namespace Nexus.Service.Tests.Clipboard;

public sealed class ClipboardHistoryStoreTests
{
    [Fact]
    public void Add_KeepsNewestFirst_AndCapsAtTenItems()
    {
        var store = new ClipboardHistoryStore();
        for (var i = 0; i < 15; i++)
        {
            store.Add(Content.Text($"item {i}"));
        }

        var items = store.Snapshot();

        Assert.Equal(ClipboardHistoryStore.MaxItems, items.Count);
        Assert.Equal("item 14", ((TextContent)items[0].Content).Text);
        Assert.Equal("item 5", ((TextContent)items[^1].Content).Text);
    }

    [Fact]
    public void Add_EvictsOldest_WhenOverMemoryBudget()
    {
        // Each image charges 100 + 4 bytes; a 250 byte budget holds two.
        var store = new ClipboardHistoryStore(maxBytes: 250);
        store.Add(Content.Image("a", pngBytes: 100));
        store.Add(Content.Image("b", pngBytes: 100));
        store.Add(Content.Image("c", pngBytes: 100));

        var keys = store.Snapshot().Select(e => e.Content.Key).ToArray();

        Assert.Equal(new[] { "i:c", "i:b" }, keys);
        Assert.True(store.TotalBytes <= 250);
    }

    [Fact]
    public void Add_KeepsNewestEntry_EvenWhenItAloneExceedsBudget()
    {
        var store = new ClipboardHistoryStore(maxBytes: 50);
        store.Add(Content.Text("older"));
        store.Add(Content.Image("big", pngBytes: 500));

        var items = store.Snapshot();

        Assert.Single(items);
        Assert.Equal("i:big", items[0].Content.Key);
    }

    [Fact]
    public void Add_DuplicateMovesExistingToTop_KeepingItsId()
    {
        var store = new ClipboardHistoryStore();
        var first = store.Add(Content.Text("same"));
        store.Add(Content.Text("other"));

        var again = store.Add(Content.Text("same"));

        var items = store.Snapshot();
        Assert.Equal(2, items.Count);
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(first.Id, items[0].Id);
    }

    [Fact]
    public void Touch_MovesToTopWithFreshTimestamp_AndRejectsUnknownId()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var store = new ClipboardHistoryStore(clock: () => now);
        var a = store.Add(Content.Text("a"));
        store.Add(Content.Text("b"));
        now = now.AddMinutes(5);

        Assert.True(store.Touch(a.Id));
        Assert.False(store.Touch("missing"));

        var top = store.Snapshot()[0];
        Assert.Equal(a.Id, top.Id);
        Assert.Equal(now, top.CopiedAt);
    }

    [Fact]
    public void RemoveAndClear_DropEntries()
    {
        var store = new ClipboardHistoryStore();
        var a = store.Add(Content.Text("a"));
        store.Add(Content.Text("b"));

        Assert.True(store.Remove(a.Id));
        Assert.False(store.Remove(a.Id));
        Assert.Single(store.Snapshot());

        store.Clear();
        Assert.Empty(store.Snapshot());
    }

    [Fact]
    public void TextContent_OverCap_IsTruncatedWithoutSplittingASurrogatePair()
    {
        // The cap lands between the halves of an emoji.
        var raw = new string('a', 9) + "\U0001F600" + "tail";

        var t = TextContent.From(raw, maxChars: 10);

        Assert.True(t.Truncated);
        Assert.Equal(raw.Length, t.OriginalLength);
        Assert.Equal(new string('a', 9), t.Text);
    }

    [Fact]
    public void TextContent_AtCap_IsNotTruncated()
    {
        var t = TextContent.From(new string('x', 10), maxChars: 10);

        Assert.False(t.Truncated);
        Assert.Equal(10, t.Text.Length);
    }
}
