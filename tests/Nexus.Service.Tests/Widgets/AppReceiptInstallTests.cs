using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Sensors;
using Nexus.Service.Store;
using Nexus.Service.Tests.Store;
using Nexus.Service.Widgets;
using Xunit;

namespace Nexus.Service.Tests.Widgets;

/// <summary>The install paths write the provenance the load gate reads, and the side-load root can never be installed from.</summary>
public class AppReceiptInstallTests : IDisposable
{
    private readonly AppSourceRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private sealed class Bytes : HttpMessageHandler
    {
        private readonly byte[] _body;
        public Bytes(byte[] body) => _body = body;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_body) });
    }

    private static byte[] Artifact(string id, string version)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
                w.Write($"{{\"schema\":\"nexus.app/1\",\"id\":\"{id}\",\"version\":\"{version}\",\"name\":\"T\",\"runtime\":\"sdk\",\"sizes\":[\"2x2\"]}}");
            using (var w = new StreamWriter(zip.CreateEntry("widget.mjs").Open())) w.Write("export default 1;");
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task A_store_install_writes_a_receipt_and_loads_as_marketplace_even_with_a_seeded_empty_ledger()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var bytes = Artifact("com.hellonexus.aquarium", "2.5.1");
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var installer = new StoreInstaller(new HttpClient(new Bytes(bytes)), _rig.Registry, () => _rig.UserRoot, StoreTestSigning.PublicKeySpki);

        var res = await installer.InstallAsync(new StoreInstallRequest
        {
            AppId = "com.hellonexus.aquarium", Version = "2.5.1", Sha256 = sha,
            Signature = StoreTestSigning.Sign("com.hellonexus.aquarium", "2.5.1", sha),
        }, default);

        Assert.True(res.Ok);
        Assert.True(File.Exists(Path.Combine(_rig.UserRoot, "com.hellonexus.aquarium", AppReceipts.FileName)));
        Assert.True(_rig.Registry.TryGet("com.hellonexus.aquarium", out var entry));
        Assert.Equal(AppOrigin.Marketplace, entry.Origin);
    }

    [Fact]
    public async Task An_update_replaces_the_receipt_with_the_new_versions()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        foreach (var version in new[] { "1.0.0", "1.1.0" })
        {
            var bytes = Artifact("com.hellonexus.aquarium", version);
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var installer = new StoreInstaller(new HttpClient(new Bytes(bytes)), _rig.Registry, () => _rig.UserRoot, StoreTestSigning.PublicKeySpki);
            Assert.True((await installer.InstallAsync(new StoreInstallRequest
            {
                AppId = "com.hellonexus.aquarium", Version = version, Sha256 = sha,
                Signature = StoreTestSigning.Sign("com.hellonexus.aquarium", version, sha),
            }, default)).Ok);
        }

        Assert.True(_rig.Registry.TryGet("com.hellonexus.aquarium", out var entry));
        Assert.Equal("1.1.0", entry.Manifest.Version);
        Assert.Equal(AppOrigin.Marketplace, entry.Origin);
        Assert.Equal("1.1.0", AppReceipts.Read(entry.RootPath)!.Version);
    }

    [Fact]
    public void Installing_a_bundled_app_writes_a_bundled_copy_receipt_that_the_gate_trusts()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        _rig.InstallReal(AppSourceRig.IBuyPowerId, _rig.BundledRoot);
        _rig.Registry.Refresh();
        var installer = new AppInstaller(_rig.Registry, new OemInfo(), userRootOverride: () => _rig.UserRoot);

        var res = installer.Install(AppSourceRig.IBuyPowerId);

        Assert.True(res.Installed);
        Assert.True(_rig.Registry.TryGet(AppSourceRig.IBuyPowerId, out var entry));
        Assert.Equal(AppInstallPaths.Source.User, entry.Source);
        Assert.Equal(AppOrigin.BundledCopy, entry.Origin);
    }

    [Fact]
    public void A_side_loaded_app_cannot_be_installed_into_the_marketplace_root_and_is_not_in_the_catalogue()
    {
        _rig.InstallReal(AppSourceRig.AvatarId, _rig.LocalRoot);
        _rig.SetDeveloperMode(true);
        var installer = new AppInstaller(_rig.Registry, new OemInfo(), userRootOverride: () => _rig.UserRoot);

        var res = installer.Install(AppSourceRig.AvatarId);

        Assert.False(res.Installed);
        Assert.NotNull(res.Error);
        Assert.False(Directory.Exists(Path.Combine(_rig.UserRoot, AppSourceRig.AvatarId)));
        Assert.DoesNotContain(installer.Catalogue().Entries, e => e.Id == AppSourceRig.AvatarId);
    }

    [Fact]
    public void Install_paths_report_source_local_for_side_loaded_apps_and_the_local_root_name_is_stable()
    {
        Assert.Equal("apps-local", AppInstallPaths.LocalRootName);
        Assert.DoesNotContain(AppInstallPaths.Enumerate(), r => r.Source == AppInstallPaths.Source.Local);
        Assert.Contains(AppInstallPaths.EnumerateAll(), r => r.Source == AppInstallPaths.Source.Local && Path.GetFileName(r.Path) == "apps-local");
    }
}
