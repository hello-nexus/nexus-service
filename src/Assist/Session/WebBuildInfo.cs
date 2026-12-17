using System;
using System.IO;
using System.Text.Json;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// Reads the commit of the web bundle this service actually serves. The web build writes
/// <c>build-info.json</c> (<c>{"webCommit":"&lt;40 lowercase hex&gt;"}</c>) next to its index, so the commit bound into the
/// handshake and the rep credential check always matches the shipped files.
/// </summary>
public static class WebBuildInfo
{
    public const string FileName = "build-info.json";

    /// <summary>Placeholder used when the bundle carries no commit; no directory entry can allow it, so Remote Assist fails closed.</summary>
    public const string MissingCommit = "0000000000000000000000000000000000000000";

    private const int MaxFileBytes = 4096;

    public static string ResolveWebCommit(string? webRootPath, Action<string>? log = null)
    {
        if (!string.IsNullOrWhiteSpace(webRootPath) && TryReadWebCommit(Path.Combine(webRootPath, FileName), out var commit))
            return commit;

        (log ?? Console.Error.WriteLine)("[assist] web build commit unavailable (build-info.json missing or invalid); Remote Assist cannot match an allowed bundle.");
        return MissingCommit;
    }

    public static bool TryReadWebCommit(string path, out string commit)
    {
        commit = MissingCommit;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is 0 or > MaxFileBytes)
                return false;
            var bytes = File.ReadAllBytes(path);
            if (!StrictJsonReader.ValidateStructure(bytes, out _))
                return false;
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("webCommit", out var el)
                || el.ValueKind != JsonValueKind.String
                || el.GetString() is not { } value
                || !StrictJsonReader.IsLowercaseHex(value, 40))
            {
                return false;
            }
            commit = value;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}
