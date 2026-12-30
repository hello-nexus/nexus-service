using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Lighting.Mappings;

namespace Nexus.Service.Tests.Lighting.Mappings;

/// <summary>Generated chain artifacts hash as the .NET 10 builds that registered them did.</summary>
public class GeneratedChainHashGoldenTests
{
    private const string Golden = "1748454F9DBFCF3EAA2FC77A3F66D3EF8446B881A98DB9511B01A575E617DA6D";

    [Fact]
    public void Generated_chain_artifacts_hash_as_earlier_builds_did()
    {
        var hashes = new StringBuilder();
        for (var n = 1; n <= 300; n++)
        {
            hashes.Append(MappingHash.ContentHash(GenericChainArtifacts.Build(GenericChainArtifacts.FanKey, n)!)).Append('\n');
            hashes.Append(MappingHash.ContentHash(GenericChainArtifacts.Build(GenericChainArtifacts.StripKey, n)!)).Append('\n');
        }
        foreach (var product in HyteChainArtifacts.All)
            hashes.Append(MappingHash.ContentHash(HyteChainArtifacts.Build(product.Key)!)).Append('\n');
        foreach (var key in new[] { "product:lianli-lian-li-sl120-infinity", "product:lianli-lian-li-sl140-infinity" })
            hashes.Append(MappingHash.ContentHash(BuiltInMappingsCatalog.Find(key)!)).Append('\n');

        Assert.Equal(Golden, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashes.ToString()))));
    }
}
