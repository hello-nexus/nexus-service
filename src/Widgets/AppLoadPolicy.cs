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
/// </summary>
public sealed class AppLoadPolicy : IAppLoadPolicy
{
    private readonly IConfigStore _store;
    private readonly string _publicKey;

    public AppLoadPolicy(IConfigStore store, string publicKeySpki = StoreSignature.PublicKeySpki)
    {
        _store = store;
        _publicKey = publicKeySpki;
    }

    public IAppLoadSession Begin()
    {
        var settings = _store.Load();
        return new Session(settings.DeveloperMode, settings.AppSources, _publicKey);
    }

    private sealed class Session : IAppLoadSession
    {
        private readonly bool _developerMode;
        private readonly AppSourceState _state;
        private readonly string _publicKey;

        public Session(bool developerMode, AppSourceState state, string publicKey)
        {
            _developerMode = developerMode;
            _state = state;
            _publicKey = publicKey;
        }

        public AppLoadDecision Decide(AppInstallPaths.Root root, string dir, AppManifest manifest)
        {
            switch (root.Source)
            {
                case AppInstallPaths.Source.Bundled:
                    return AppLoadDecision.Load(AppOrigin.Bundled);
                case AppInstallPaths.Source.Local:
                    return _developerMode
                        ? AppLoadDecision.Load(AppOrigin.Local)
                        : AppLoadDecision.Off(AppOffReasons.DeveloperModeOff);
            }

            switch (AppReceipts.Verify(dir, manifest, _publicKey))
            {
                case AppReceiptKinds.Store:
                    return AppLoadDecision.Load(AppOrigin.Marketplace);
                case AppReceiptKinds.BundledCopy:
                    return AppLoadDecision.Load(AppOrigin.BundledCopy);
            }

            // Before the first migration pass nothing is recorded, and every app keeps loading as it always did.
            if (!_state.Seeded) return AppLoadDecision.Load(AppOrigin.Legacy);
            // A pre-existing app stays trusted across a hand update; a classified newcomer is bound to its version.
            if (_state.Apps.TryGetValue(manifest.Id, out var known)
                && (known.Preexisting || (known.Version == manifest.Version && known.State != AppSourceStates.Pending)))
            {
                return AppLoadDecision.Load(AppOrigin.Legacy);
            }
            return _developerMode
                ? AppLoadDecision.Load(AppOrigin.Unverified)
                : AppLoadDecision.Off(AppOffReasons.Unverified);
        }
    }
}
