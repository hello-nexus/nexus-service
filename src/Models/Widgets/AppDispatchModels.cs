using System.Collections.Generic;
using System.Text.Json;

namespace Nexus.Service.Models.Widgets;

/// <summary>
/// Body of <c>POST /apps-api/dispatch</c>. The host-action registry
/// validates <see cref="Action"/> against the widget manifest's
/// <c>capabilities.dispatch</c> allowlist before invoking the
/// registered handler.
/// </summary>
public sealed class AppDispatchRequest
{
    public string AppId { get; set; } = "";
    public string Action { get; set; } = "";
    /// <summary>Action-specific argument bag. Each handler narrows it.</summary>
    public Dictionary<string, JsonElement>? Args { get; set; }
    /// <summary>Set by a widget render page: the capture this call belongs to, so actions that change a device do not run.</summary>
    public string? RenderCapture { get; set; }
    /// <summary>Stamped by the web host on calls it orders per target: which page load sent it, and its position among
    /// that page's calls to the target. Lets the service ignore a drag step that arrives after a later commit.</summary>
    public string? Epoch { get; set; }
    public long? Seq { get; set; }
}

public sealed class AppDispatchResponse
{
    public bool Ok { get; set; }
    /// <summary>Result body, action-specific shape. Null on error.</summary>
    public JsonElement? Result { get; set; }
    public string? Error { get; set; }
}
