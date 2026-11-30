using System.Collections.Generic;
using System.Text.Json;

namespace Nexus.Service.Models.Lighting;

/// <summary>Multiplex frame on the studio/compile topic. Kind "compile" and "catalog" are requests a dashboard answers; "saved" tells dashboards an effect changed.</summary>
public sealed class StudioCompileFrame
{
    public string Kind { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string? Recipe { get; set; }
    public string? EffectId { get; set; }
}

/// <summary>A dashboard's answer to a request: the baked shader with the normalized recipe, the block catalog, or the reasons it could not.</summary>
public sealed class StudioCompileReplyBody
{
    public string? Frag { get; set; }
    public JsonElement? Recipe { get; set; }
    public JsonElement? Catalog { get; set; }
    public List<string>? Errors { get; set; }
}
