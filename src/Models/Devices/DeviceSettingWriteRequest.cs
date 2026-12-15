using System.Text.Json;

namespace Nexus.Service.Models.Devices;

/// <summary>Body of POST /devices/settings/{deviceId}/{field}: a number, true/false or one of the field's options.</summary>
public sealed class DeviceSettingWriteRequest
{
    public JsonElement Value { get; set; }
}
