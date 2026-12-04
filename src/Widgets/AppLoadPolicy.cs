using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Store;

namespace Nexus.Service.Widgets;

public readonly record struct AppLoadDecision(AppOrigin? Origin, string? OffReason)
{
    public static AppLoadDecision Load(AppOrigin origin) => new(origin, null);
    public static AppLoadDecision Off(string reason) => new(null, reason);
}

/// <summary>Decides, per scan, whether a discovered app may load. One session reads the settings once.</summary>
public interface IAppLoadPolicy
{
    IAppLoadSession Begin();
}

public interface IAppLoadSession
{
    AppLoadDecision Decide(AppInstallPaths.Root root, string dir, AppManifest manifest);
}

/// <summary>
/// The load gate. A user-root app loads on a verified receipt, or on its migration record;
/// only an app with neither is held back (the migration records every pre-existing app first).
/// This is a default-off guard, not a security boundary against someone who can write the data folder.
/// </summary>
public sealed class AppLoadPolicy : IAppLoadPolicy
{
    private readonly IConfigStore _store;
    private readonly string _publicKey;
    private readonly Func<string?> _bundledRoot;

    public AppLoadPolicy(IConfigStore store, string publicKeySpki = StoreSignature.PublicKeySpki, Func<string?>? bundledRoot = null)
    {
        _store = store;
        _publicKey = publicKeySpki;
        _bundledRoot = bundledRoot ?? (() => AppInstallPaths.Enumerate().FirstOrDefault(r => r.Source == AppInstallPaths.Source.Bundled).Path);
    }

    public IAppLoadSession Begin()
    {
        var developerMode = false;
        var seeded = false;
        var known = new Dictionary<string, (bool Preexisting, string Version, string State)>(StringComparer.Ordinal);
        // Copied under the store's lock: Update mutates the live document in place.
        _store.Read(s =>
        {
            developerMode = s.DeveloperMode;
            seeded = s.AppSources.Seeded;
            foreach (var (id, e) in s.AppSources.Apps) known[id] = (e.Preexisting, e.Version, e.State);
        });
        var bundledRoot = _bundledRoot();
        return new Session(developerMode, seeded, known, _publicKey, id => AppReceipts.BundledHas(bundledRoot, id));
    }

    private sealed class Session : IAppLoadSession
    {
        private readonly bool _developerMode;
        private readonly bool _seeded;
        private readonly Dictionary<string, (bool Preexisting, string Version, string State)> _known;
        private readonly string _publicKey;
        private readonly Func<string, bool> _bundledHas;

        public Session(bool developerMode, bool seeded, Dictionary<string, (bool Preexisting, string Version, string State)> known, string publicKey, Func<string, bool> bundledHas)
        {
            _developerMode = developerMode;
            _seeded = seeded;
            _known = known;
            _publicKey = publicKey;
            _bundledHas = bundledHas;
        }

        public AppLoadDecision Decide(AppInstallPaths.Root root, string dir, AppManifest manifest)
        {
            switch (root.Source)
            {
                case AppInstallPaths.Source.Bundled:
                    return AppLoadDecision.Load(AppOrigin.Bundled);
                case AppInstallPaths.Source.Wingman:
                    return AppLoadDecision.Load(AppOrigin.Wingman);
                case AppInstallPaths.Source.Local:
                    return _developerMode
                        ? AppLoadDecision.Load(AppOrigin.Local)
                        : AppLoadDecision.Off(AppOffReasons.DeveloperModeOff);
            }

            switch (AppReceipts.Verify(dir, manifest, _publicKey, _bundledHas))
            {
                case AppReceiptKinds.Store:
                    return AppLoadDecision.Load(AppOrigin.Marketplace);
                case AppReceiptKinds.BundledCopy:
                    return AppLoadDecision.Load(AppOrigin.BundledCopy);
            }

            // A receipt this service issued that no longer verifies (a served file or the manifest changed) never holds the app back: it loads as unverified and the store path re-classifies it.
            if (AppReceipts.IssuedHere(dir, manifest.Id, _publicKey)) return AppLoadDecision.Load(AppOrigin.Legacy);

            // Before the first migration pass nothing is recorded, and every app keeps loading as it always did.
            if (!_seeded) return AppLoadDecision.Load(AppOrigin.Legacy);
            // A pre-existing app stays trusted across a hand update; a classified newcomer is bound to its version.
            if (_known.TryGetValue(manifest.Id, out var entry)
                && (entry.Preexisting || (entry.Version == manifest.Version && entry.State != AppSourceStates.Pending)))
            {
                return AppLoadDecision.Load(AppOrigin.Legacy);
            }
            return _developerMode
                ? AppLoadDecision.Load(AppOrigin.Unverified)
                : AppLoadDecision.Off(AppOffReasons.Unverified);
        }
    }
}
