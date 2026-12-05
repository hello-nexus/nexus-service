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
    /// <summary>The one-time token <c>POST /apps-api/confirm</c> issued once the user confirmed this exact call; required by the actions that act on the user's machine.</summary>
    public string? ConfirmToken { get; set; }
}

/// <summary>Body of <c>POST /apps-api/confirm</c>: the call the user just confirmed in the Nexus window.</summary>
public sealed class AppConfirmRequest
{
    public string AppId { get; set; } = "";
    public string Action { get; set; } = "";
    public Dictionary<string, JsonElement>? Args { get; set; }
}

public sealed class AppConfirmResponse
{
    public bool Ok { get; set; }
    public string? Token { get; set; }
    public string? Error { get; set; }
}

public sealed class AppDispatchResponse
{
    public bool Ok { get; set; }
    /// <summary>Result body, action-specific shape. Null on error.</summary>
    public JsonElement? Result { get; set; }
    public string? Error { get; set; }
}
