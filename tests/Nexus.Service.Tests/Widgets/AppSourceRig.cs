using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Store;
using Nexus.Service.Tests.Store;
using Nexus.Service.Widgets;

namespace Nexus.Service.Tests.Widgets;

/// <summary>Temp user, bundled and side-load roots plus a registry gated the way the service gates it.</summary>
internal sealed class AppSourceRig : IDisposable
{
    public static readonly string RealInstalls = Path.Combine(AppContext.BaseDirectory, "Widgets", "Fixtures", "real-installs");
    public static readonly string MacApps = Path.Combine(RealInstalls, "mac-2026-10", "apps");
    public static readonly string StoreCurrent = Path.Combine(RealInstalls, "store-current");

    public const string AquariumId = "com.hellonexus.aquarium";
    public const string AvatarId = "com.hellonexus.avatar";
    public const string HyteId = "com.hyte.account";
    public const string IBuyPowerId = "com.ibuypower.control";

    public readonly string Base = Path.Combine(Path.GetTempPath(), "nexus-sources-" + Guid.NewGuid().ToString("N")[..10]);
    public string UserRoot => Path.Combine(Base, "apps");
    public string BundledRoot => Path.Combine(Base, "bundled");
    public string LocalRoot => Path.Combine(Base, "apps-local");
    public TestableConfigStore Store { get; }
    public AppRegistry Registry { get; }
    public DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
    public int Announced;
    public readonly Dictionary<string, StoreProbe> Probes = new(StringComparer.Ordinal);
    public readonly List<string> Probed = new();
    public IReadOnlySet<string>? Owned = new HashSet<string>(StringComparer.Ordinal);
    public bool ProbeThrows;
    public AppSourceMigration Migration { get; }

    public AppSourceRig()
    {
        Directory.CreateDirectory(UserRoot);
        Directory.CreateDirectory(BundledRoot);
        Store = new TestableConfigStore(Path.Combine(Base, "settings.json"));
        Registry = new AppRegistry(
            () => new List<AppInstallPaths.Root>
            {
                new(UserRoot, AppInstallPaths.Source.User),
                new(BundledRoot, AppInstallPaths.Source.Bundled),
                new(LocalRoot, AppInstallPaths.Source.Local),
            },
            new AppLoadPolicy(Store, StoreTestSigning.PublicKeySpki, () => BundledRoot));
        Migration = NewMigration();
    }

    public AppSourceMigration NewMigration(Func<string?>? localRoot = null) => new(
        Store,
        Registry,
        (id, _) =>
        {
            Probed.Add(id);
            if (ProbeThrows) throw new HttpRequestExceptionStub();
            return Task.FromResult(Probes.TryGetValue(id, out var p) ? p : new StoreProbe(StoreProbeOutcome.Unavailable, null));
        },
        _ => Task.FromResult(Owned),
        (_, work, _) => Task.FromResult(work()),
        () => Announced++,
        () => Now,
        () => UserRoot,
        localRoot ?? (() => LocalRoot),
        StoreTestSigning.PublicKeySpki,
        () => BundledRoot);

    private sealed class HttpRequestExceptionStub : System.Net.Http.HttpRequestException { }

    public static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)), overwrite: true);
    }

    /// <summary>Puts a real installed app (from the Mac state) into the user root.</summary>
    public string InstallReal(string id) { var d = Path.Combine(UserRoot, id); CopyDir(Path.Combine(MacApps, id), d); return d; }

    public string InstallReal(string id, string root) { var d = Path.Combine(root, id); CopyDir(Path.Combine(MacApps, id), d); return d; }

    public string InstallCurrent(string id, string root) { var d = Path.Combine(root, id); CopyDir(Path.Combine(StoreCurrent, id), d); return d; }

    /// <summary>Writes a store receipt the way the installer does: a signed record plus the hashes of every file.</summary>
    public static void WriteStoreReceipt(string dir, string id, string version, string? sha = null)
    {
        sha ??= new string('c', 64);
        AppReceipts.Write(dir, new AppReceipt
        {
            Kind = AppReceiptKinds.Store,
            AppId = id,
            Version = version,
            ManifestSha256 = AppReceipts.ManifestHash(dir),
            Files = AppReceipts.HashFiles(dir),
            Sha256 = sha,
            Signature = StoreTestSigning.Sign(id, version, sha),
        });
    }

    public void SetDeveloperMode(bool on) { Store.Update(s => s.DeveloperMode = on); Registry.Refresh(); }

    public void Dispose()
    {
        try { Directory.Delete(Base, recursive: true); } catch { /* best effort */ }
    }

    public static StoreProbe Known(string version = "9.9.9", string? id = null, string? sha = null) =>
        new(StoreProbeOutcome.Known, version is null ? null : new StoreCatalogVersion
        {
            Version = version,
            Sha256 = sha ?? new string('a', 64),
            Signature = id is null ? null : StoreTestSigning.Sign(id, version, sha ?? new string('a', 64)),
        });

    public static readonly StoreProbe Absent = new(StoreProbeOutcome.Absent, null);
    public static readonly StoreProbe Unavailable = new(StoreProbeOutcome.Unavailable, null);
}
