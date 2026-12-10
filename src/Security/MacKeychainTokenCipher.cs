using System;
using System.Security.Cryptography;
using System.Text;

namespace Nexus.Service.Security;

/// <summary>
/// macOS counterpart of the DPAPI path in <see cref="SecretProtector"/>: the
/// value is sealed with AES-GCM under a random key that lives only in the
/// user's login Keychain, so the settings file alone no longer yields it. The
/// Keychain is read once and the key kept in memory; a value is written to the
/// Keychain never, which keeps a rotating token's write path on the settings
/// file alone.
///
/// Reading a sealed value is always on. Sealing new values is opt-in
/// (<see cref="WritesEnvVar"/>): a build without this reader sends the sealed
/// text to the cloud as if it were the token and is signed out, so the reader
/// has to be in the field before anything is sealed.
/// </summary>
internal sealed class MacKeychainTokenCipher : ISecretCipher
{
    public const string Prefix = "mackey1:";
    public const string WritesEnvVar = "NEXUS_KEYCHAIN_TOKENS";

    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private readonly IMacKeyStore _keys;
    private readonly bool _sealNewValues;
    private readonly object _lock = new();
    private byte[]? _key;

    public MacKeychainTokenCipher(IMacKeyStore keys, bool sealNewValues)
    {
        _keys = keys;
        _sealNewValues = sealNewValues;
    }

    public static bool WritesEnabled => Environment.GetEnvironmentVariable(WritesEnvVar) == "1";

    public bool IsProtected(string? stored) => stored is not null && stored.StartsWith(Prefix, StringComparison.Ordinal);

    public string Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain))
        {
            return "";
        }
        if (IsProtected(plain) || !_sealNewValues || !AesGcm.IsSupported)
        {
            return plain;
        }
        var (key, _) = Key(create: true);
        if (key is null)
        {
            return plain;
        }
        try
        {
            var data = Encoding.UTF8.GetBytes(plain);
            var packed = new byte[NonceBytes + TagBytes + data.Length];
            var nonce = packed.AsSpan(0, NonceBytes);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(nonce, data, packed.AsSpan(NonceBytes + TagBytes), packed.AsSpan(NonceBytes, TagBytes));
            return Prefix + Convert.ToBase64String(packed);
        }
        catch (CryptographicException)
        {
            return plain;
        }
    }

    public string Unprotect(string? stored) => TryUnprotect(stored, out var plain) == SecretRead.Read ? plain : "";

    public SecretRead TryUnprotect(string? stored, out string plain)
    {
        plain = "";
        if (!IsProtected(stored))
        {
            plain = SecretProtector.Unprotect(stored);
            return SecretRead.Read;
        }
        if (!AesGcm.IsSupported)
        {
            return SecretRead.Unavailable;
        }
        var (key, read) = Key(create: false);
        if (key is null)
        {
            // A locked Keychain opens again; a key that is gone, or that belongs to another build, does not come back.
            return read == MacKeyRead.Unavailable ? SecretRead.Unavailable : SecretRead.Unreadable;
        }
        try
        {
            var packed = Convert.FromBase64String(stored![Prefix.Length..]);
            if (packed.Length < NonceBytes + TagBytes)
            {
                return SecretRead.Unreadable;
            }
            var data = new byte[packed.Length - NonceBytes - TagBytes];
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(packed.AsSpan(0, NonceBytes), packed.AsSpan(NonceBytes + TagBytes), packed.AsSpan(NonceBytes, TagBytes), data);
            plain = Encoding.UTF8.GetString(data);
            return SecretRead.Read;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return SecretRead.Unreadable;
        }
    }

    /// <summary>
    /// The key, from memory or the Keychain. A failed read is not remembered, so a Keychain that
    /// was locked at startup is picked up on a later call. A key is created only when the
    /// Keychain says there is none; one that exists but cannot be read is left alone, since
    /// another build of the app may be able to read it. A null key comes with what the Keychain said.
    /// </summary>
    private (byte[]? Key, MacKeyRead Read) Key(bool create)
    {
        lock (_lock)
        {
            if (_key is not null)
            {
                return (_key, MacKeyRead.Found);
            }
            var read = _keys.Read(out var existing);
            if (read == MacKeyRead.Found && existing is { Length: KeyBytes })
            {
                return (_key = existing, read);
            }
            if (read != MacKeyRead.Missing || !create)
            {
                return (null, read);
            }
            var fresh = RandomNumberGenerator.GetBytes(KeyBytes);
            _keys.Create(fresh);
            // Only a key the Keychain hands back is used: nothing is sealed under a key that did not persist.
            read = _keys.Read(out var stored);
            return read == MacKeyRead.Found && stored is { Length: KeyBytes } ? (_key = stored, read) : (null, read);
        }
    }
}
