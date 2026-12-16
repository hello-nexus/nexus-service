namespace Nexus.Service.Assist.Identity;

/// <summary>
/// Platform selector for the per-install device identity key provider (Spec Section 6.2).
/// Windows selects TPM 2.0 / CNG machine key storage; macOS and Linux use the protected data root.
/// </summary>
public static class DeviceIdentityKeyProviderFactory
{
    public static IDeviceIdentityKeyProvider CreateDefault(string? protectedDataRoot = null)
    {
#if WINDOWS
        if (string.IsNullOrWhiteSpace(protectedDataRoot))
            return new WindowsDeviceIdentityKeyStore();
        return new ProtectedFileDeviceIdentityKeyStore(protectedDataRoot);
#else
        return new ProtectedFileDeviceIdentityKeyStore(protectedDataRoot);
#endif
    }
}
