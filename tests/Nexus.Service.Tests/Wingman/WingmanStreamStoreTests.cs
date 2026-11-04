using System;
using System.IO;
using System.Linq;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

public sealed class WingmanStreamStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-wingman-store-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, "wingman", "stream.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static WingmanExchange Ex(int n) => new()
    {
        Id = "id" + n,
        Ts = DateTimeOffset.UnixEpoch.AddMinutes(n),
        Question = "q" + n,
        Answer = "a" + n,
        Provider = "ollama",
        Model = "m",
        Effort = "medium",
        Actions = { new WingmanAction { Tool = "t", Ok = true, Summary = "s", Ts = DateTimeOffset.UnixEpoch } },
        Usage = new WingmanUsage { InputTokens = 1, CostUsd = 0.5 },
    };

    [Fact]
    public void Exchanges_persist_across_a_new_store_instance()
    {
        new WingmanStreamStore(FilePath).Append(Ex(1));

        var reloaded = new WingmanStreamStore(FilePath).Page(10, null).Exchanges;

        var e = Assert.Single(reloaded);
        Assert.Equal("q1", e.Question);
        Assert.Equal("t", Assert.Single(e.Actions).Tool);
        Assert.Equal(0.5, e.Usage!.CostUsd);
        Assert.Equal("{}", e.Actions[0].Args.GetRawText());
    }

    [Fact]
    public void Paging_returns_oldest_first_and_walks_backward_with_before()
    {
        var store = new WingmanStreamStore(FilePath);
        for (var i = 1; i <= 5; i++)
        {
            store.Append(Ex(i));
        }

        var newest = store.Page(2, null);
        Assert.Equal(new[] { "id4", "id5" }, newest.Exchanges.Select(e => e.Id).ToArray());
        Assert.True(newest.HasMore);

        var middle = store.Page(2, "id4");
        Assert.Equal(new[] { "id2", "id3" }, middle.Exchanges.Select(e => e.Id).ToArray());
        Assert.True(middle.HasMore);

        var oldest = store.Page(2, "id2");
        Assert.Equal(new[] { "id1" }, oldest.Exchanges.Select(e => e.Id).ToArray());
        Assert.False(oldest.HasMore);
    }

    [Fact]
    public void Clear_empties_memory_and_disk()
    {
        var store = new WingmanStreamStore(FilePath);
        store.Append(Ex(1));

        store.Clear();

        Assert.Empty(store.Page(10, null).Exchanges);
        Assert.False(File.Exists(FilePath));
        Assert.Empty(new WingmanStreamStore(FilePath).Page(10, null).Exchanges);
    }

    [Fact]
    public void The_stream_is_bounded_and_drops_the_oldest()
    {
        var store = new WingmanStreamStore(FilePath);
        for (var i = 1; i <= WingmanStreamStore.MaxExchanges + 3; i++)
        {
            store.Append(Ex(i));
        }

        var all = store.Page(WingmanStreamStore.MaxExchanges, null);
        Assert.Equal(WingmanStreamStore.MaxExchanges, all.Exchanges.Count);
        Assert.Equal("id4", all.Exchanges[0].Id);
        Assert.False(all.HasMore);
    }

    [Fact]
    public void A_corrupt_file_is_moved_aside_not_overwritten_by_the_next_append()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, "{not json");
        var store = new WingmanStreamStore(FilePath);

        Assert.Empty(store.Page(10, null).Exchanges);
        store.Append(Ex(1));

        var aside = Directory.GetFiles(Path.GetDirectoryName(FilePath)!, "stream.json.corrupt-*");
        Assert.Equal("{not json", File.ReadAllText(Assert.Single(aside)));
        Assert.Single(new WingmanStreamStore(FilePath).Page(10, null).Exchanges);
    }

    [Fact]
    public void A_failed_save_does_not_throw_and_the_exchange_stays_in_memory()
    {
        var blocker = Path.Combine(_dir, "blocker");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(blocker, "x");
        var store = new WingmanStreamStore(Path.Combine(blocker, "stream.json"));

        store.Append(Ex(1));

        Assert.Single(store.Page(10, null).Exchanges);
    }

    [Fact]
    public void Clear_also_removes_the_backup_copy()
    {
        var store = new WingmanStreamStore(FilePath);
        store.Append(Ex(1));
        store.Append(Ex(2));
        Assert.True(File.Exists(FilePath + ".bak"));

        store.Clear();

        Assert.False(File.Exists(FilePath + ".bak"));
    }
}
