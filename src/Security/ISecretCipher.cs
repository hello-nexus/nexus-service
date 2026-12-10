namespace Nexus.Service.Security;

/// <summary>At-rest protection for one secret kept in the settings file.</summary>
public interface ISecretCipher
{
    /// <summary>The value to store. Falls back to <paramref name="plain"/> itself when protection is not available, never to nothing.</summary>
    string Protect(string? plain);

    /// <summary>The secret behind a stored value; empty when it cannot be read here.</summary>
    string Unprotect(string? stored);

    /// <summary>Whether a stored value is already in this cipher's protected form.</summary>
    bool IsProtected(string? stored);
}

/// <summary>What the Keychain answered when asked for the key.</summary>
internal enum MacKeyRead
{
    Found,

    /// <summary>The Keychain answered and holds no such item.</summary>
    Missing,

    /// <summary>The item could not be read: locked, refused for this build's signature, or no Keychain in this session.</summary>
    Unavailable,
}

/// <summary>Seam over the one Keychain item that holds the key, so the cipher is testable without a Keychain.</summary>
internal interface IMacKeyStore
{
    MacKeyRead Read(out byte[]? key);

    /// <summary>Stores a new key. False when an item already exists or the Keychain refused; an existing item is never replaced.</summary>
    bool Create(byte[] key);
}
