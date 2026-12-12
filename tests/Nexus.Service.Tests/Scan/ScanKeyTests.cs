using System.IO;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanKeyTests
{
    public static TheoryData<int> VectorIndexes()
    {
        var data = new TheoryData<int>();
        using var doc = LoadVectors();
        for (var i = 0; i < doc.RootElement.GetArrayLength(); i++)
        {
            data.Add(i);
        }
        return data;
    }

    // The fixture is produced by nexus-api's scanKey and is the shared contract: the same file must pass in both repos.
    [Theory]
    [MemberData(nameof(VectorIndexes))]
    public void Matches_the_api_key_for_every_shared_vector(int index)
    {
        using var doc = LoadVectors();
        var entry = doc.RootElement[index];
        var v = entry.GetProperty("input");
        string? Get(string name) => v.TryGetProperty(name, out var p) ? p.GetString() : null;

        Assert.Equal(entry.GetProperty("key").GetString(), ScanKey.ForRequest(Get("kind")!, Get("name"), Get("publisher"), Get("signer"), Get("exe")));
    }

    [Fact]
    public void Program_key_is_stable_across_version_and_case()
    {
        Assert.Equal(ScanKey.ForProgram("NZXT, Inc.", "NZXT CAM 4.76.9"), ScanKey.ForProgram("nzxt inc", "  nzxt   cam 5.0.1 "));
    }

    [Fact]
    public void Unowned_key_is_signer_and_exe_with_extension()
    {
        Assert.Equal("nzxt|service.exe", ScanKey.ForUnowned("NZXT, Inc.", @"C:\x\Service.EXE", "svc"));
        Assert.Equal("|odd task", ScanKey.ForUnowned(null, null, "Odd Task"));
    }

    private static JsonDocument LoadVectors() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "scan-key-vectors.json")));
}
