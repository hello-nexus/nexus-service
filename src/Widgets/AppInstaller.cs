using System;
using System.Collections.Generic;
using System.IO;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Sensors;

namespace Nexus.Service.Widgets;

/// <summary>
/// Filesystem mover for marketplace widgets. v1 catalogue is the bundled
/// widgets discovered on disk; "install" copies the source bundle
/// into the user widgets dir (creating it if needed), "uninstall" removes
/// that user copy. The registry is refreshed afterwards so subsequent
/// list / read calls see the new state.
/// </summary>
public sealed class AppInstaller
{
    private readonly AppRegistry _registry;
    private readonly OemInfo _oemInfo;
    private readonly Nexus.Service.Telemetry.ITelemetry? _telemetry;
    private readonly Func<string?>? _userRootOverride;
    private readonly Nexus.Service.Persistence.IConfigStore? _store;

    public AppInstaller(AppRegistry registry, OemInfo oemInfo, Nexus.Service.Telemetry.ITelemetry? telemetry = null, Func<string?>? userRootOverride = null, Nexus.Service.Persistence.IConfigStore? store = null)
    {
        _store = store;
        _registry = registry;
        _oemInfo = oemInfo;
        _telemetry = telemetry;
        _userRootOverride = userRootOverride;
    }

    private string? UserRoot()
    {
        if (_userRootOverride is not null) return _userRootOverride();
        foreach (var root in AppInstallPaths.Enumerate())
        {
            if (root.Source == AppInstallPaths.Source.User) return root.Path;
        }
        return null;
    }

    /// <summary>
    /// Catalogue = every widget the registry currently sees, decorated with
    /// whether the user widgets dir holds a copy. Bundled widgets show
    /// up alongside whatever the user has installed.
    /// </summary>
    public AppCatalogResponse Catalogue()
    {
        var resp = new AppCatalogResponse();
        // First pass: dedupe by id but prefer the user copy when present.
        var seen = new Dictionary<string, AppCatalogEntry>(StringComparer.Ordinal);
        foreach (var entry in _registry.All())
        {
            // Wingman widgets are the user's own creations and side-loaded apps are not Marketplace items; neither is a catalogue entry.
            if (entry.Source is AppInstallPaths.Source.Wingman or AppInstallPaths.Source.Local) continue;
            var source = entry.Source switch
            {
                AppInstallPaths.Source.User => "user",
                AppInstallPaths.Source.Bundled => "bundled",
                _ => "unknown",
            };
            var iconUrl = !string.IsNullOrWhiteSpace(entry.Manifest.Icon)
                ? $"/apps-api/installed/{entry.Id}/asset/{entry.Manifest.Icon}"
                : null;
            // No oem block means no gate; an oem block gates preinstall on the
            // detected SMBIOS manufacturer matching one of the listed names.
            var oemMatch = entry.Manifest.Oem?.Manufacturer is not { Count: > 0 } manufacturers
                || _oemInfo.Matches(manufacturers);
            var card = new AppCatalogEntry
            {
                Id = entry.Id,
                Name = entry.Manifest.Name,
                Version = entry.Manifest.Version,
                Description = entry.Manifest.Description,
                IconUrl = iconUrl,
                Surfaces = new List<string>(entry.Manifest.Surfaces),
                Capabilities = entry.Manifest.Capabilities,
                Source = source,
                Installed = entry.Source == AppInstallPaths.Source.User,
                Preinstalled = entry.Manifest.Preinstalled && entry.Source == AppInstallPaths.Source.Bundled && oemMatch,
            };
            if (!seen.ContainsKey(entry.Id))
            {
                seen[entry.Id] = card;
            }
            else if (entry.Source == AppInstallPaths.Source.User)
            {
                seen[entry.Id] = card;
            }
        }
        resp.Entries.AddRange(seen.Values);
        resp.Entries.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return resp;
    }

    public AppInstallResponse Install(string id)
    {
        if (!AppIds.IsValid(id))
        {
            return new AppInstallResponse { Id = id, Installed = false, Error = "invalid widget id" };
        }
        if (!_registry.TryGet(id, out var entry))
        {
            return new AppInstallResponse { Id = id, Installed = false, Error = "source widget not found" };
        }
        if (entry.Source == AppInstallPaths.Source.Wingman)
        {
            return new AppInstallResponse { Id = id, Installed = false, Error = "Wingman widgets are managed from Wingman" };
        }

        // A side-loaded app is never copied into the Marketplace root.
        if (entry.Source == AppInstallPaths.Source.Local)
        {
            return new AppInstallResponse { Id = id, Installed = false, Error = "side-loaded apps cannot be installed" };
        }

        // Compute the user widgets dir from the install paths enumerator;
        // it's the entry whose Source is User. (Windows: %ProgramData%\Nexus\apps;
        // the per-user data dir on macOS/Linux.)
        var userRoot = UserRoot();
        if (userRoot is null)
        {
            return new AppInstallResponse { Id = id, Installed = false, Error = "no user widgets directory" };
        }

        string? previousVersion = null;
        string? failure = null;
        // The copy is staged outside the gate; only the swap holds it.
        var staging = Path.Combine(userRoot, $".{id}.{Guid.NewGuid():N}.copy");
        try
        {
            // Lock the root ACL before writing into it (prod / LocalSystem only).
            AppInstallPaths.SecureUserRoots();
            Directory.CreateDirectory(userRoot);
            CopyDir(entry.RootPath, staging);
            if (entry.Source == AppInstallPaths.Source.Bundled)
            {
                AppReceipts.Write(staging, new AppReceipt
                {
                    Kind = AppReceiptKinds.BundledCopy,
                    AppId = entry.Id,
                    Version = entry.Manifest.Version,
                    ManifestSha256 = AppReceipts.ManifestHash(staging),
                    Files = AppReceipts.HashFiles(staging),
                    IssuedAt = DateTimeOffset.UtcNow,
                });
            }
            var ran = AppInstallGates.TryRun(id, () =>
            {
                try
                {
                    var dest = Path.Combine(userRoot, id);
                    previousVersion = Directory.Exists(dest) ? Nexus.Service.Telemetry.AppLifecycleTelemetry.ReadVersion(dest) : null;
                    if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
                    Directory.Move(staging, dest);
                }
                catch (Exception ex)
                {
                    failure = ex.Message;
                }
            });
            if (!ran) failure = "another install of this app is in progress";
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { /* best effort */ }
        }
        if (failure is not null)
        {
            return new AppInstallResponse { Id = id, Installed = false, Error = failure };
        }

        _registry.Refresh();
        if (_registry.TryGet(id, out var installed) && installed.Manifest.Version != previousVersion)
            Nexus.Service.Telemetry.AppLifecycleTelemetry.Installed(_telemetry, id, installed.Manifest.Version, Nexus.Service.Telemetry.AppLifecycleTelemetry.ReasonUser);
        return new AppInstallResponse { Id = id, Installed = true };
    }

    public AppInstallResponse Uninstall(string id, string reason = Nexus.Service.Telemetry.AppLifecycleTelemetry.ReasonUser)
    {
        if (!AppIds.IsValid(id))
        {
            return new AppInstallResponse { Id = id, Installed = false, Error = "invalid widget id" };
        }
        var userRoot = UserRoot();
        if (userRoot is null)
        {
            return new AppInstallResponse { Id = id, Installed = false, Error = "no user widgets directory" };
        }
        var path = Path.Combine(userRoot, id);
        string? removedVersion = null;
        string? error = null;
        var ranUninstall = AppInstallGates.TryRun(id, () =>
        {
            try
            {
                if (Directory.Exists(path))
                {
                    removedVersion = Nexus.Service.Telemetry.AppLifecycleTelemetry.ReadVersion(path) ?? "unknown";
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        });
        if (!ranUninstall) error = "another install of this app is in progress";
        if (error is not null)
        {
            return new AppInstallResponse { Id = id, Installed = false, Error = error };
        }
        // The source ledger describes a folder that is gone; a later folder under this id starts fresh.
        _store?.Update(s => s.AppSources.Apps.Remove(id));
        _registry.Refresh();
        if (removedVersion is not null)
            Nexus.Service.Telemetry.AppLifecycleTelemetry.Uninstalled(_telemetry, id, removedVersion, reason);
        // Bundled widgets remain visible after uninstall (the user copy
        // shadowed nothing). Mark Installed=false so the dashboard updates.
        return new AppInstallResponse { Id = id, Installed = false };
    }

    private static void CopyDir(string source, string dest)
    {
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(dir.Replace(source, dest, StringComparison.Ordinal));
        }
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = file.Replace(source, dest, StringComparison.Ordinal);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
