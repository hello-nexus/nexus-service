using Nexus.Service.Security;
using Xunit;

namespace Nexus.Service.Tests.Security;

/// <summary>
/// Against the real login Keychain, so opt-in: set NEXUS_TEST_REAL_KEYCHAIN=1 on a Mac with a
/// logged-in session. Each run uses its own item name and removes it.
/// </summary>
public sealed class MacLoginKeychainLiveTests
{
    /// <summary>A fact that reports skipped, not passed, wherever the real Keychain is not opted into.</summary>
    private sealed class LiveKeychainFactAttribute : FactAttribute
    {
        public LiveKeychainFactAttribute()
        {
            if (!OperatingSystem.IsMacOS())
            {
                Skip = "The login Keychain exists on macOS only.";
            }
            else if (Environment.GetEnvironmentVariable("NEXUS_TEST_REAL_KEYCHAIN") != "1")
            {
                Skip = "Touches the real login Keychain: set NEXUS_TEST_REAL_KEYCHAIN=1 to run it.";
            }
        }
    }

    [LiveKeychainFact]
    public void The_key_item_is_created_read_back_never_replaced_and_seals_a_token()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }
        var keychain = new MacLoginKeychain("com.hellonexus.panel.service.test", "token-key-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Equal(MacKeyRead.Missing, keychain.Read(out var none));
            Assert.Null(none);

            var cipher = new MacKeychainTokenCipher(keychain, sealNewValues: true);
            var stored = cipher.Protect("live-refresh-token");
            Assert.StartsWith(MacKeychainTokenCipher.Prefix, stored);

            Assert.Equal(MacKeyRead.Found, keychain.Read(out var key));
            Assert.Equal(32, key!.Length);
            Assert.False(keychain.Create(new byte[32]));
            Assert.Equal(MacKeyRead.Found, keychain.Read(out var again));
            Assert.Equal(key, again);

            Assert.Equal("live-refresh-token", new MacKeychainTokenCipher(keychain, sealNewValues: false).Unprotect(stored));
        }
        finally
        {
            keychain.Delete();
        }
        Assert.Equal(MacKeyRead.Missing, keychain.Read(out _));
    }
}
