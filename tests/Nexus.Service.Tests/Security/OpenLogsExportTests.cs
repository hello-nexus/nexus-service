using System.IO.Compression;
using Nexus.Service.Diagnostics;
using Nexus.Service.Gallery;
using Nexus.Service.Routes;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.Security;

/// <summary>Open logs folder on Windows: an unpacked support bundle in the user's own profile.</summary>
[Collection(GalleryUserAccessCollection.Name)]
public sealed class OpenLogsExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-logs-export-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        GalleryUserAccess.TestRunner = null;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public void Export_unpacks_the_bundle_into_a_new_folder()
    {
        var dir = LogsFolder.Export(Zip(("logs/nexus-service.log", "line")), _root);

        Assert.Equal(_root, Path.GetDirectoryName(dir));
        Assert.Equal("line", File.ReadAllText(Path.Combine(dir, "logs", "nexus-service.log")));
    }

    [Fact]
    public void Export_keeps_only_the_previous_one_and_leaves_other_folders_alone()
    {
        var other = Directory.CreateDirectory(Path.Combine(_root, "mine")).FullName;
        foreach (var day in new[] { "20200101", "20200102", "20200103" })
            Directory.CreateDirectory(Path.Combine(_root, $"nexus-logs-{day}-000000-000", "logs"));

        var dir = LogsFolder.Export(Zip(("a.txt", "a")), _root);

        Assert.Equal(
            new[] { other, Path.Combine(_root, "nexus-logs-20200103-000000-000"), dir }.Order(StringComparer.Ordinal),
            Directory.GetDirectories(_root).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Export_refuses_an_entry_that_leaves_the_folder()
    {
        Assert.ThrowsAny<IOException>(() => LogsFolder.Export(Zip(("../../escaped.txt", "x")), _root));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_root)!, "escaped.txt")));
    }

    [Fact]
    public async Task The_shared_bundle_builder_resolves_everything_it_needs()
    {
        using var factory = new NexusAppFactory();
        var bytes = await DiagnosticsHealthRoutes.BuildSupportBundleAsync(factory.Services, CancellationToken.None);

        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.NotEmpty(zip.Entries);
        // Every entry must also unpack under the names it was given.
        Assert.NotEmpty(Directory.GetFileSystemEntries(LogsFolder.Export(bytes, _root)));
    }

    [Fact]
    public void Nothing_is_written_outside_the_signed_in_users_context()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        var sid = me.User!.Value;
        (string? Owner, int? Session) asked = default;
        GalleryUserAccess.TestRunner = (owner, session, _) =>
        {
            asked = (owner, session);
            return _root;
        };

        // The runner never runs the export, so any folder that appears was made outside it.
        Assert.Equal(_root, LogsFolder.ExportForUser(Zip(("a.txt", "a")), sid, 7));
        Assert.Equal((sid, (int?)7), asked);
        Assert.False(Directory.Exists(_root));
    }
}
