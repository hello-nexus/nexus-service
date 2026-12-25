using System;
using System.IO;
using System.Linq;
using System.Net;
using Nexus.Service.Security;
using Xunit;

namespace Nexus.Service.Tests.Security;

public sealed class LocalHttpsCertificateRemoteNamesTests
{
    [Fact]
    public void Remote_names_list_held_addresses_before_the_machine_name_and_never_localhost()
    {
        using var dir = new TempDir();
        using var cert = LocalHttpsCertificate.LoadOrCreate(Path.Combine(dir.Root, "local-https.pfx"));

        var names = LocalHttpsCertificate.RemoteHostNames(cert).ToList();

        Assert.DoesNotContain(names, n => string.Equals(n, "localhost", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => IPAddress.TryParse(n, out var ip) && IPAddress.IsLoopback(ip));
        if (!string.IsNullOrWhiteSpace(Environment.MachineName))
        {
            Assert.Equal(Environment.MachineName, names[^1]);
        }
        var firstName = names.FindIndex(n => !IPAddress.TryParse(n, out _));
        Assert.True(firstName < 0 || names.Skip(firstName).All(n => !IPAddress.TryParse(n, out _)));
    }

    [Fact]
    public void Sha256_fingerprint_is_colon_separated_uppercase_hex_of_the_der()
    {
        using var dir = new TempDir();
        using var cert = LocalHttpsCertificate.LoadOrCreate(Path.Combine(dir.Root, "local-https.pfx"));

        var fp = LocalHttpsCertificate.ComputeSha256Fingerprint(cert);

        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cert.RawData)), fp.Replace(":", ""));
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", fp);
    }
}
