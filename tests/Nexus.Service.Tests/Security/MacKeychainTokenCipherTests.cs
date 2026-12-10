using Nexus.Service.Security;
using Xunit;

namespace Nexus.Service.Tests.Security;

public sealed class MacKeychainTokenCipherTests
{
    private const string Token = "rt_3f9c2a.refresh-token-value";

    [Fact]
    public void A_sealed_value_round_trips_and_is_not_the_token()
    {
        var keys = new FakeMacKeyStore();
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: true);

        var stored = cipher.Protect(Token);

        Assert.StartsWith(MacKeychainTokenCipher.Prefix, stored);
        Assert.DoesNotContain(Token, stored);
        Assert.True(cipher.IsProtected(stored));
        Assert.Equal(Token, cipher.Unprotect(stored));
        Assert.Equal(32, keys.Stored!.Length);
    }

    [Fact]
    public void The_key_is_created_once_then_served_from_memory()
    {
        var keys = new FakeMacKeyStore();
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: true);

        var first = cipher.Protect(Token);
        var readsAfterFirst = keys.Reads;
        var second = cipher.Protect(Token);
        cipher.Unprotect(first);

        Assert.Equal(1, keys.Creates);
        Assert.Equal(readsAfterFirst, keys.Reads);
        Assert.NotEqual(first, second);
        Assert.Equal(Token, cipher.Unprotect(second));
    }

    [Fact]
    public void A_second_run_reads_what_the_first_sealed_with_the_stored_key()
    {
        var keys = new FakeMacKeyStore();
        var stored = new MacKeychainTokenCipher(keys, sealNewValues: true).Protect(Token);

        var restarted = new MacKeychainTokenCipher(keys, sealNewValues: true);

        Assert.Equal(Token, restarted.Unprotect(stored));
        Assert.Equal(1, keys.Creates);
    }

    [Fact]
    public void A_plain_value_reads_as_itself_and_empty_stays_empty()
    {
        var keys = new FakeMacKeyStore();
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: true);

        Assert.Equal(Token, cipher.Unprotect(Token));
        Assert.False(cipher.IsProtected(Token));
        Assert.Equal("", cipher.Unprotect(null));
        Assert.Equal("", cipher.Unprotect(""));
        Assert.Equal("", cipher.Protect(""));
        Assert.Equal("", cipher.Protect(null));
        Assert.Equal(0, keys.Reads);
    }

    [Fact]
    public void Sealing_is_off_unless_asked_for_but_reading_is_always_on()
    {
        var keys = new FakeMacKeyStore();
        var stored = new MacKeychainTokenCipher(keys, sealNewValues: true).Protect(Token);
        var readOnly = new MacKeychainTokenCipher(keys, sealNewValues: false);

        Assert.Equal(Token, readOnly.Protect(Token));
        Assert.Equal(Token, readOnly.Unprotect(stored));
    }

    [Fact]
    public void A_reader_never_creates_a_key()
    {
        var keys = new FakeMacKeyStore();
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: false);

        cipher.Protect(Token);
        Assert.Equal("", cipher.Unprotect(MacKeychainTokenCipher.Prefix + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));

        Assert.Equal(0, keys.Creates);
        Assert.Null(keys.Stored);
    }

    [Fact]
    public void A_keychain_that_cannot_be_read_leaves_new_values_plain_and_never_replaces_the_key()
    {
        var keys = new FakeMacKeyStore();
        var stored = new MacKeychainTokenCipher(keys, sealNewValues: true).Protect(Token);
        var original = (byte[])keys.Stored!.Clone();
        keys.Refused = true;
        var otherBuild = new MacKeychainTokenCipher(keys, sealNewValues: true);

        Assert.Equal(Token, otherBuild.Protect(Token));
        Assert.Equal("", otherBuild.Unprotect(stored));
        Assert.Equal(SecretRead.Unreadable, otherBuild.TryUnprotect(stored, out _));
        Assert.Equal(1, keys.Creates);
        Assert.Equal(original, keys.Stored);
    }

    [Fact]
    public void A_keychain_that_was_locked_at_first_use_is_picked_up_later()
    {
        var keys = new FakeMacKeyStore();
        var stored = new MacKeychainTokenCipher(keys, sealNewValues: true).Protect(Token);
        keys.Locked = true;
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: true);
        Assert.Equal("", cipher.Unprotect(stored));
        Assert.Equal(SecretRead.Unavailable, cipher.TryUnprotect(stored, out _));
        Assert.Equal(Token, cipher.Protect(Token));

        keys.Locked = false;

        Assert.Equal(Token, cipher.Unprotect(stored));
        Assert.StartsWith(MacKeychainTokenCipher.Prefix, cipher.Protect(Token));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_key_that_did_not_persist_is_never_used(bool refuseCreate, bool dropCreated)
    {
        var keys = new FakeMacKeyStore { RefuseCreate = refuseCreate, DropCreated = dropCreated };
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: true);

        Assert.Equal(Token, cipher.Protect(Token));
        Assert.Null(keys.Stored);
    }

    [Fact]
    public void A_key_another_process_stored_first_is_the_one_used()
    {
        var racer = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var keys = new RacingKeyStore(racer);
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: true);

        var stored = cipher.Protect(Token);

        var other = new MacKeychainTokenCipher(new FakeMacKeyStore { Stored = racer }, sealNewValues: false);
        Assert.Equal(Token, other.Unprotect(stored));
    }

    [Theory]
    [InlineData("not base64 !!")]
    [InlineData("AAAA")]
    [InlineData("")]
    public void A_malformed_sealed_value_reads_as_empty(string payload)
    {
        var keys = new FakeMacKeyStore();
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: true);
        cipher.Protect(Token);

        Assert.Equal("", cipher.Unprotect(MacKeychainTokenCipher.Prefix + payload));
    }

    [Fact]
    public void A_tampered_value_or_a_different_key_reads_as_empty()
    {
        var keys = new FakeMacKeyStore();
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: true);
        var stored = cipher.Protect(Token);
        var bytes = Convert.FromBase64String(stored[MacKeychainTokenCipher.Prefix.Length..]);
        bytes[^1] ^= 0x01;

        Assert.Equal("", cipher.Unprotect(MacKeychainTokenCipher.Prefix + Convert.ToBase64String(bytes)));

        var otherKey = new MacKeychainTokenCipher(
            new FakeMacKeyStore { Stored = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) }, sealNewValues: true);
        Assert.Equal("", otherKey.Unprotect(stored));
    }

    [Fact]
    public void A_stored_key_of_the_wrong_size_is_not_used()
    {
        var keys = new FakeMacKeyStore { Stored = new byte[8] };
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: true);

        Assert.Equal(Token, cipher.Protect(Token));
        Assert.Equal(8, keys.Stored!.Length);
    }

    [Fact]
    public void A_read_says_whether_nothing_came_back_for_good_or_only_for_now()
    {
        var keys = new FakeMacKeyStore();
        var cipher = new MacKeychainTokenCipher(keys, sealNewValues: true);
        var stored = cipher.Protect(Token);

        Assert.Equal(SecretRead.Read, cipher.TryUnprotect(stored, out var plain));
        Assert.Equal(Token, plain);
        Assert.Equal(SecretRead.Read, cipher.TryUnprotect("plain-token", out plain));
        Assert.Equal("plain-token", plain);
        Assert.Equal(SecretRead.Read, cipher.TryUnprotect(null, out plain));
        Assert.Equal("", plain);

        // The key was deleted from the Keychain: what it sealed is gone for good.
        var keyGone = new MacKeychainTokenCipher(new FakeMacKeyStore(), sealNewValues: true);
        Assert.Equal(SecretRead.Unreadable, keyGone.TryUnprotect(stored, out plain));
        Assert.Equal("", plain);

        Assert.Equal(SecretRead.Unreadable, cipher.TryUnprotect(MacKeychainTokenCipher.Prefix + "AAAA", out _));
    }

    [Fact]
    public void Protecting_an_already_sealed_value_returns_it_unchanged()
    {
        var cipher = new MacKeychainTokenCipher(new FakeMacKeyStore(), sealNewValues: true);
        var stored = cipher.Protect(Token);

        Assert.Equal(stored, cipher.Protect(stored));
    }

    /// <summary>Reports no key, refuses the create because another process got there first, then serves that process's key.</summary>
    private sealed class RacingKeyStore(byte[] winner) : IMacKeyStore
    {
        private bool _created;

        public MacKeyRead Read(out byte[]? key)
        {
            key = _created ? (byte[])winner.Clone() : null;
            return _created ? MacKeyRead.Found : MacKeyRead.Missing;
        }

        public bool Create(byte[] key)
        {
            _created = true;
            return false;
        }
    }
}
