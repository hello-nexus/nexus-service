using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests;

public class AtomicJsonFileTests : IDisposable
{
    private readonly string _tempDir;

    public AtomicJsonFileTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-atomic-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Write_string_creates_file_with_contents()
    {
        var path = Path.Combine(_tempDir, "a.json");
        AtomicJsonFile.Write(path, "{\"hello\":1}");
        Assert.True(File.Exists(path));
        Assert.Equal("{\"hello\":1}", File.ReadAllText(path));
    }

    [Fact]
    public void Write_string_replaces_existing_file()
    {
        var path = Path.Combine(_tempDir, "b.json");
        File.WriteAllText(path, "old");
        AtomicJsonFile.Write(path, "new");
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public void Write_bytes_replaces_existing_file()
    {
        var path = Path.Combine(_tempDir, "c.bin");
        File.WriteAllText(path, "old");
        AtomicJsonFile.Write(path, new byte[] { 1, 2, 3 });
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
    }

    [Fact]
    public void Write_does_not_leave_tmp_artifact_on_success()
    {
        var path = Path.Combine(_tempDir, "d.json");
        AtomicJsonFile.Write(path, "{}");
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task Concurrent_writes_to_distinct_files_dont_collide()
    {
        var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            var path = Path.Combine(_tempDir, $"concurrent-{i}.json");
            AtomicJsonFile.Write(path, $"value-{i}");
            Assert.Equal($"value-{i}", File.ReadAllText(path));
        })).ToArray();
        await Task.WhenAll(tasks);
    }

    [Fact]
    public void Write_consumes_orphan_tmp_left_by_a_crash()
    {
        var path = Path.Combine(_tempDir, "orphan.json");
        File.WriteAllText(path, "old-good");
        File.WriteAllText(path + ".tmp", "garbage-partial"); // simulate crash mid-write

        AtomicJsonFile.Write(path, "new-good");

        Assert.Equal("new-good", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"), "the orphan tmp must be consumed");
    }

    [Fact]
    public void Write_keeps_previous_content_as_bak_and_removes_tmp()
    {
        var path = Path.Combine(_tempDir, "e.json");
        File.WriteAllText(path, "v1");
        AtomicJsonFile.Write(path, "v2", keepBackup: true);
        Assert.Equal("v2", File.ReadAllText(path));
        Assert.Equal("v1", File.ReadAllText(path + ".bak"));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Write_overwrites_an_existing_bak()
    {
        var path = Path.Combine(_tempDir, "f.json");
        AtomicJsonFile.Write(path, "v1");
        AtomicJsonFile.Write(path, "v2", keepBackup: true);
        AtomicJsonFile.Write(path, "v3", keepBackup: true);
        Assert.Equal("v3", File.ReadAllText(path));
        Assert.Equal("v2", File.ReadAllText(path + ".bak"));
    }

    [Fact]
    public void Write_keeps_no_bak_by_default()
    {
        var path = Path.Combine(_tempDir, "j.json");
        File.WriteAllText(path, "v1");
        AtomicJsonFile.Write(path, "v2");
        AtomicJsonFile.Write(path, new byte[] { 1 }, flushToDisk: false);
        Assert.False(File.Exists(path + ".bak"));
    }

    [Fact]
    public void Write_first_save_creates_no_bak()
    {
        var path = Path.Combine(_tempDir, "g.json");
        AtomicJsonFile.Write(path, "v1", keepBackup: true);
        Assert.False(File.Exists(path + ".bak"));
    }

    [Fact]
    public void Write_string_is_utf8_without_bom()
    {
        var path = Path.Combine(_tempDir, "h.json");
        const string text = "{\"n\":\"caf\u00e9\"}";
        AtomicJsonFile.Write(path, text);
        Assert.Equal(new System.Text.UTF8Encoding(false).GetBytes(text), File.ReadAllBytes(path));
    }

    [Fact]
    public void Write_truncates_a_longer_pre_created_tmp()
    {
        var path = Path.Combine(_tempDir, "i.json");
        File.WriteAllText(AtomicJsonFile.TempPathFor(path), new string('x', 500));
        AtomicJsonFile.Write(path, "short");
        Assert.Equal("short", File.ReadAllText(path));
    }

    [Fact]
    public void Write_by_rename_replaces_the_target_and_consumes_the_tmp()
    {
        var path = Path.Combine(_tempDir, "k.json");
        AtomicJsonFile.Write(path, "v1", renameOver: true);
        AtomicJsonFile.Write(path, "v2", renameOver: true);
        Assert.Equal("v2", File.ReadAllText(path));
        Assert.False(File.Exists(AtomicJsonFile.TempPathFor(path)));
    }

    // Only Windows can fail this: File.Replace is a plain rename elsewhere.
    [Fact]
    public async Task Write_by_rename_never_leaves_the_target_missing()
    {
        var path = Path.Combine(_tempDir, "l.json");
        File.WriteAllText(path, "v0");
        var done = false;
        var missing = 0;
        var watcher = Task.Run(() =>
        {
            while (!Volatile.Read(ref done))
            {
                if (!File.Exists(path)) missing++;
            }
        });

        for (var i = 0; i < 300; i++)
        {
            AtomicJsonFile.Write(path, "v" + i, flushToDisk: false, renameOver: true);
        }
        Volatile.Write(ref done, true);
        await watcher;

        Assert.Equal(0, missing);
    }

    [Fact]
    public void Write_by_rename_replaces_a_target_held_open_with_delete_sharing()
    {
        var path = Path.Combine(_tempDir, "held.json");
        File.WriteAllText(path, "old");

        // Scanners and indexers open files this way; on Windows only a POSIX rename gets past them.
        using (var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            AtomicJsonFile.Write(path, "new", renameOver: true);

            using var reader = new StreamReader(holder);
            Assert.Equal("old", reader.ReadToEnd());
        }

        Assert.Equal("new", File.ReadAllText(path));
        Assert.False(File.Exists(AtomicJsonFile.TempPathFor(path)));
    }

    /// <summary>Runs the Windows rename order with recording steps; <paramref name="move"/> stands in for MoveFileEx.</summary>
    private string RenameSteps(bool posix, Action move, bool keepTmp = true)
    {
        var path = Path.Combine(_tempDir, "steps.json");
        var tmp = AtomicJsonFile.TempPathFor(path);
        File.WriteAllText(path, "old");
        if (keepTmp) File.WriteAllText(tmp, "new"); else File.Delete(tmp);
        var steps = "";
        try
        {
            AtomicJsonFile.RenameOverOnWindows(tmp, path,
                (_, _) => { steps += "posix "; return posix; },
                (_, _) => { steps += "move "; move(); },
                (_, _) => steps += "replace ");
        }
        catch (Exception ex)
        {
            steps += ex.GetType().Name;
        }
        return steps.Trim();
    }

    [Fact]
    public void The_windows_rename_stops_at_a_posix_rename_that_worked()
    {
        Assert.Equal("posix", RenameSteps(posix: true, move: () => { }));
    }

    [Fact]
    public void The_windows_rename_falls_back_to_MoveFileEx_without_posix_semantics()
    {
        Assert.Equal("posix move", RenameSteps(posix: false, move: () => { }));
    }

    [Fact]
    public void The_windows_rename_uses_File_Replace_only_when_MoveFileEx_is_refused_with_both_files_present()
    {
        Assert.Equal("posix move replace", RenameSteps(posix: false, move: () => throw new UnauthorizedAccessException()));
        Assert.Equal("posix move UnauthorizedAccessException", RenameSteps(posix: false, move: () => throw new UnauthorizedAccessException(), keepTmp: false));
        Assert.Equal("posix move IOException", RenameSteps(posix: false, move: () => throw new IOException()));
    }
}
