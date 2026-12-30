using System.IO.Compression;

namespace Nexus.Service.Tests.Integration;

/// <summary>Reads <c>profile.json</c> out of the zip <c>GET /profiles/{id}/export</c> returns.</summary>
internal static class ProfileExportFile
{
    public static async Task<string> ReadJsonAsync(HttpContent content)
    {
        using var zip = new ZipArchive(new MemoryStream(await content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("profile.json")!.Open());
        return await reader.ReadToEndAsync();
    }

    public static async Task<string> GetJsonAsync(HttpClient client, string id)
    {
        var res = await client.GetAsync($"/profiles/{id}/export");
        res.EnsureSuccessStatusCode();
        return await ReadJsonAsync(res.Content);
    }
}
