using System;
using System.IO;
using System.Linq;
using Nexus.Service.Assist.Session;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistSessionHistoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-assist-history-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Keeps_the_newest_twenty_per_user_newest_first_and_survives_a_restart()
    {
        var history = new AssistSessionHistory(_root);
        for (var i = 1; i <= 25; i++)
            history.Add("user-a", new AssistHistoryEntry(i * 1000L, i, "rep " + i));
        history.Add("user-b", new AssistHistoryEntry(99_000L, 5, "rep b"));

        var reloaded = new AssistSessionHistory(_root);
        var a = reloaded.Get("user-a");
        Assert.Equal(AssistSessionHistory.MaxEntriesPerUser, a.Count);
        Assert.Equal(Enumerable.Range(6, 20).Reverse().Select(i => i * 1000L), a.Select(e => e.StartedAtUtcMs));
        Assert.Equal("rep b", Assert.Single(reloaded.Get("user-b")).RepDisplayName);
        Assert.Empty(reloaded.Get("user-c"));
    }

    [Fact]
    public void A_corrupt_file_reads_as_empty_and_the_next_session_replaces_it()
    {
        Directory.CreateDirectory(Path.Combine(_root, "assist"));
        File.WriteAllText(Path.Combine(_root, "assist", "history.json"), "{not json");
        var history = new AssistSessionHistory(_root, log: _ => { });

        Assert.Empty(history.Get("user-a"));
        history.Add("user-a", new AssistHistoryEntry(1000L, 3, "rep"));
        Assert.Single(new AssistSessionHistory(_root).Get("user-a"));
    }

    [Fact]
    public void Deletes_the_old_audit_folder_and_leaves_the_rest()
    {
        var audit = Path.Combine(_root, "assist", "audit");
        Directory.CreateDirectory(audit);
        File.WriteAllText(Path.Combine(audit, "receipt.json"), "{}");
        var keyState = Path.Combine(_root, "assist", "keep.json");
        File.WriteAllText(keyState, "{}");

        new AssistSessionHistory(_root).DeleteLegacyAuditData();

        Assert.False(Directory.Exists(audit));
        Assert.True(File.Exists(keyState));
    }
}
