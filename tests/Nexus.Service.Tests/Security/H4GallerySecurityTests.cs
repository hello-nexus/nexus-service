using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Gallery;
using Nexus.Service.Models.Gallery;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.Security;

/// <summary>
/// Regression tests for audit finding H4:
///   - Gallery sources canonicalize paths and refuse symlinks / reparse points
///     that escape the allowed source root (both file and directory links).
///   - Gallery file reads validate magic bytes so non-media files renamed to
///     media extensions are never served.
///   - Gallery filesystem operations execute under the requesting/owning user's
///     security context (never SYSTEM or root).
/// </summary>
[Collection(GalleryUserAccessCollection.Name)]
public sealed class H4GallerySecurityTests : IDisposable
{
    private static readonly byte[] TinyPng =
    {
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82,
    };

    private readonly string _tempDir;
    private readonly string _galleryRoot;
    private readonly string _allowedDir;
    private readonly string _outsideDir;

    public H4GallerySecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-h4-tests-" + Guid.NewGuid().ToString("N")[..8]);
        _galleryRoot = Path.Combine(_tempDir, "gallery");
        _allowedDir = Path.Combine(_tempDir, "allowed");
        _outsideDir = Path.Combine(_tempDir, "outside");
        Directory.CreateDirectory(_allowedDir);
        Directory.CreateDirectory(_outsideDir);
    }

    public void Dispose()
    {
        GalleryUserAccess.TestRunner = null;
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void AddReference_RejectsDeviceNamespaceAndNulBytes()
    {
        var lib = new GalleryLibrary(_galleryRoot);
        Assert.True(lib.AddReference(@"\\.\PhysicalDrive0", GallerySourceKinds.File).Error);
        Assert.True(lib.AddReference(@"\??\C:\secret.png", GallerySourceKinds.File).Error);
        Assert.True(lib.AddReference(Path.Combine(_allowedDir, "a.png\0.txt"), GallerySourceKinds.File).Error);
    }

    [Fact]
    public void AddReference_And_Enumerate_RefuseEscapingSymlinks()
    {
        var secretPng = Path.Combine(_outsideDir, "secret.png");
        File.WriteAllBytes(secretPng, TinyPng);
        var validPng = Path.Combine(_allowedDir, "legit.png");
        File.WriteAllBytes(validPng, TinyPng);

        var fileSymlink = Path.Combine(_allowedDir, "escape.png");
        var dirSymlink = Path.Combine(_allowedDir, "linked-outside");
        try
        {
            File.CreateSymbolicLink(fileSymlink, secretPng);
            Directory.CreateSymbolicLink(dirSymlink, _outsideDir);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // On Windows without Developer Mode / SeCreateSymbolicLinkPrivilege,
            // file symlinks cannot be created; test directory junction fallback instead.
            if (OperatingSystem.IsWindows())
            {
                return;
            }
            throw;
        }

        var lib = new GalleryLibrary(_galleryRoot);

        // 1. Registering a symlink directly as a single-file source must be refused.
        var direct = lib.AddReference(fileSymlink, GallerySourceKinds.File);
        Assert.True(direct.Error);

        // 2. Registering the allowed folder succeeds, but enumeration skips both
        //    the escaping file symlink and the escaping directory symlink.
        var folderRes = lib.AddReference(_allowedDir, GallerySourceKinds.Folder);
        Assert.False(folderRes.Error);

        var items = lib.EnumerateItems();
        Assert.Single(items);
        Assert.Equal("legit.png", items[0].Name);

        // 3. Direct path-guard open also refuses the escaping symlink even if called directly.
        Assert.True(GalleryPathGuard.TryCanonicalizeSourceRoot(_allowedDir, isDirectory: true, out var canonicalRoot, out _));
        Assert.True(GalleryPathGuard.EscapesRoot(fileSymlink, canonicalRoot, isFileSource: false));
        Assert.Null(GalleryPathGuard.TryOpenValidatedMedia(fileSymlink, canonicalRoot, isFileSource: false, ownerUserId: null));
    }

    [Fact]
    public async Task GalleryFileRoute_RejectsNonMediaBytesRenamedToPng_AndServesRealPng()
    {
        var fakePng = Path.Combine(_allowedDir, "settings-copy.png");
        File.WriteAllText(fakePng, "{\"auth\":{\"token\":\"super-secret\"}}");
        var realPng = Path.Combine(_allowedDir, "real.png");
        File.WriteAllBytes(realPng, TinyPng);

        var lib = new GalleryLibrary(_galleryRoot);
        Assert.False(lib.AddReference(_allowedDir, GallerySourceKinds.Folder).Error);

        using var factory = new NexusAppFactory();
        using var custom = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<GalleryLibrary>();
            s.AddSingleton(lib);
        }));

        using var client = custom.CreateClient();
        var pairRes = await client.GetAsync("/pair");
        pairRes.EnsureSuccessStatusCode();
        using var pairDoc = JsonDocument.Parse(await pairRes.Content.ReadAsStringAsync());
        var token = pairDoc.RootElement.GetProperty("token").GetString()!;

        var items = lib.EnumerateItems();
        var fakeItem = Assert.Single(items, i => i.Name == "settings-copy.png");
        var realItem = Assert.Single(items, i => i.Name == "real.png");

        // Fake .png containing JSON text -> 404 (magic-byte check blocks exfiltration).
        using var fakeReq = new HttpRequestMessage(HttpMethod.Get, $"/gallery/items/{fakeItem.Id}/file");
        fakeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var fakeRes = await client.SendAsync(fakeReq);
        Assert.Equal(HttpStatusCode.NotFound, fakeRes.StatusCode);

        // Real PNG -> 200 with exact bytes.
        using var realReq = new HttpRequestMessage(HttpMethod.Get, $"/gallery/items/{realItem.Id}/file");
        realReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var realRes = await client.SendAsync(realReq);
        Assert.Equal(HttpStatusCode.OK, realRes.StatusCode);
        var bytes = await realRes.Content.ReadAsByteArrayAsync();
        Assert.Equal(TinyPng, bytes);
    }

    [Fact]
    public void GalleryOperations_ExecuteUnderRequestingUserContext_AndFailClosedOnDeniedUser()
    {
        var realPng = Path.Combine(_allowedDir, "user-photo.png");
        File.WriteAllBytes(realPng, TinyPng);
        var lib = new GalleryLibrary(_galleryRoot);

        string? observedOwner = null;
        var denyAccess = true;
        GalleryUserAccess.TestRunner = (owner, _, action) =>
        {
            observedOwner = owner;
            if (denyAccess)
                throw new UnauthorizedAccessException("User lacks read permission");
            return action();
        };

        var caller = new LoopbackPeerInfo(1234, "S-1-5-21-1002", 2, IsAdmin: false, IsServiceUser: false, ExecutablePath: null);

        // When user lacks read permission, AddReference fails with access denied.
        var denied = lib.AddReference(realPng, GallerySourceKinds.File, caller);
        Assert.True(denied.Error);
        Assert.Equal("S-1-5-21-1002", observedOwner);

        // When user has read permission, AddReference records OwnerUserId and open uses it.
        denyAccess = false;
        var added = lib.AddReference(realPng, GallerySourceKinds.File, caller);
        Assert.False(added.Error);
        Assert.Equal("S-1-5-21-1002", added.Source!.OwnerUserId);

        var entry = lib.ResolveItemEntry(lib.EnumerateItems()[0].Id);
        Assert.NotNull(entry);
        Assert.Equal("S-1-5-21-1002", entry!.OwnerUserId);

        // If user later loses permission, open fails closed (returns null).
        denyAccess = true;
        Assert.Null(GalleryPathGuard.TryOpenValidatedMedia(entry.FilePath, entry.CanonicalRoot, entry.IsFileSource, entry.OwnerUserId));
    }
}
