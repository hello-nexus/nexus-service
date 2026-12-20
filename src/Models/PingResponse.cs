using System.Text.Json.Serialization;

namespace Nexus.Service.Models;

public record PingResponse
{
    public string Service { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; init; }
    public bool Initialized { get; init; }
    /// <summary>"macos", "windows", or "linux" - lets the web UI conditionally render platform-specific settings.</summary>
    public string Platform { get; init; } = "";
    /// <summary>OS-reported computer name (Environment.MachineName). Surfaced to loopback callers; omitted for non-loopback callers (paired phones read the authenticated /panel/phone/service-info route).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MachineName { get; init; }
}
