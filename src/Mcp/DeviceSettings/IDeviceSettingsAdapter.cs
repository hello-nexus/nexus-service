using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Mcp;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>
/// Thin per-family bridge between the generic device-settings MCP tools and the service path the
/// dashboard's device page already uses. <see cref="Describe"/> lists what a family can change right now;
/// <see cref="ApplyAsync"/> receives a value the tool already validated against that description.
/// </summary>
public interface IDeviceSettingsAdapter
{
    /// <summary>Stable family key, e.g. "keeb".</summary>
    string Family { get; }

    /// <summary>True when this family owns the id. Cheap and free of device I/O for most families (the display
    /// family enumerates displays). Runs under a time budget and the single-flight rule of
    /// <c>DeviceSettingsAdapterCalls</c>, so the set tool can pick one adapter before any device is described.</summary>
    bool Owns(string deviceId);

    /// <summary>Devices of this family that are present and settable, with current values. Empty when none.</summary>
    IReadOnlyList<McpDeviceSettingsDevice> Describe();

    /// <summary>Applies one field through the dashboard's write path. Returns null on success, or an
    /// error message for the caller. <paramref name="value"/> is the canonical text form.</summary>
    Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct);
}
