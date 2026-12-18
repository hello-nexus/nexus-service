using System;

namespace Nexus.Service.Assist.Identity;

/// <summary>
/// Platform selector for the per-install device identity key provider (Spec Section 6.2).
/// Windows always uses TPM 2.0 / CNG machine key storage (no silent fallback to file store).
/// macOS and Linux fail closed in production builds; DevTools builds may use the file-based store.
/// </summary>
public static class DeviceIdentityKeyProviderFactory
{
    public static IDeviceIdentityKeyProvider CreateDefault()
    {
#if WINDOWS
        return new WindowsDeviceIdentityKeyStore();
#elif DEV_TOOLS
        return new ProtectedFileDeviceIdentityKeyStore();
#else
        return new UnavailableDeviceIdentityKeyProvider(
            "Remote assistance device identity key store is only supported on Windows.");
#endif
    }

    internal sealed class UnavailableDeviceIdentityKeyProvider : IDeviceIdentityKeyProvider
    {
        private readonly DeviceKeyCapabilityStatus _status;

        public UnavailableDeviceIdentityKeyProvider(string reason)
        {
            _status = new DeviceKeyCapabilityStatus(
                DeviceKeyCapabilityState.UnavailableUnsupportedPlatform,
                Backend: null,
                ProviderName: null,
                IsHardwareBacked: false,
                IsExportable: false,
                Reason: reason);
        }

        public IDeviceIdentityKey GetOrCreateKey() =>
            throw new PlatformNotSupportedException(_status.Reason);

        public bool TryGetOrCreateKey(out IDeviceIdentityKey? key, out DeviceKeyCapabilityStatus status)
        {
            key = null;
            status = _status;
            return false;
        }

        public DeviceKeyCapabilityStatus GetCapabilityStatus() => _status;

        public void Dispose()
        {
        }
    }
}
