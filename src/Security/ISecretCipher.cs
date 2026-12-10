namespace Nexus.Service.Security;

/// <summary>At-rest protection for one secret kept in the settings file.</summary>
public interface ISecretCipher
{
    /// <summary>The value to store. Falls back to <paramref name="plain"/> itself when protection is not available, never to nothing.</summary>
    string Protect(string? plain);

    /// <summary>The secret behind a stored value; empty when it cannot be read here.</summary>
    string Unprotect(string? stored);

    /// <summary>Like <see cref="Unprotect"/>, and says why nothing came back: for good, or only for now.</summary>
    SecretRead TryUnprotect(string? stored, out string plain);

    /// <summary>Whether a stored value is already in this cipher's protected form.</summary>
    bool IsProtected(string? stored);
}

/// <summary>Outcome of reading a stored secret.</summary>
public enum SecretRead
{
    /// <summary>The value was read; it is empty when nothing was stored.</summary>
    Read,

    /// <summary>The value is sealed in a way this build will never open: its key is gone, belongs to another build, or the text is damaged.</summary>
    Unreadable,

    /// <summary>The key store did not answer; a later read may succeed.</summary>
    Unavailable,
}

/// <summary>What the Keychain answered when asked for the key.</summary>
internal enum MacKeyRead
{
    Found,

    /// <summary>The Keychain answered and holds no such item.</summary>
    Missing,

    /// <summary>The item exists and the Keychain will not hand it to this build: it was created under a different code signature.</summary>
    Refused,

    /// <summary>The Keychain could not be asked: locked, or none in this session.</summary>
    Unavailable,
}

/// <summary>Seam over the one Keychain item that holds the key, so the cipher is testable without a Keychain.</summary>
internal interface IMacKeyStore
{
    MacKeyRead Read(out byte[]? key);

    /// <summary>Stores a new key. False when an item already exists or the Keychain refused; an existing item is never replaced.</summary>
    bool Create(byte[] key);
}
