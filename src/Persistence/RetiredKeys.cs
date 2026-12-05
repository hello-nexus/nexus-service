using System.Collections.Generic;
using System.Text.Json;

namespace Nexus.Service.Persistence;

/// <summary>
/// Unknown fields are kept so a downgrade does not erase a newer build's settings. A field this build removed on purpose
/// is the one exception: the owning class lists its key in its <c>OnDeserialized</c> so the key is not kept forever.
/// </summary>
internal static class RetiredKeys
{
    public static void Drop(Dictionary<string, JsonElement>? extensionData, params string[] keys)
    {
        if (extensionData is null)
        {
            return;
        }
        foreach (var key in keys)
        {
            extensionData.Remove(key);
        }
    }
}
