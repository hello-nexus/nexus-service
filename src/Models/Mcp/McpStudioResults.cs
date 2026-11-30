using System.Collections.Generic;
using System.Text.Json;

namespace Nexus.Service.Models.Mcp;

/// <summary>Payload for the create_studio_effect MCP tool.</summary>
public sealed class McpCreateStudioEffectResult
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Applied { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>One saved custom effect offered as a reference by get_studio_authoring_guide.</summary>
public sealed class McpStudioEffectRef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>True when create_studio_effect made it, so it can be updated with effectId.</summary>
    public bool Updatable { get; set; }
}

/// <summary>Payload for the get_studio_authoring_guide MCP tool.</summary>
public sealed class McpStudioGuideResult
{
    public string Guide { get; set; } = "";
    public JsonElement? Example { get; set; }
    public JsonElement? Catalog { get; set; }
    public List<McpStudioEffectRef> Effects { get; set; } = new();
    /// <summary>The recipe of the effect named by the effectId argument, when one was asked for.</summary>
    public JsonElement? Recipe { get; set; }
}
