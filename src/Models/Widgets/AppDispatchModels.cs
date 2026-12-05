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
    /// <summary>The one-time token <c>POST /apps-api/confirm</c> issued once the user confirmed this exact call; required by the actions that act on the user's machine.</summary>
    public string? ConfirmToken { get; set; }
}

/// <summary>Body of <c>POST /apps-api/confirm</c>: the call the user just confirmed in the Nexus window.</summary>
public sealed class AppConfirmRequest
{
    public string AppId { get; set; } = "";
    public string Action { get; set; } = "";
    public Dictionary<string, JsonElement>? Args { get; set; }
    /// <summary>The user ticked "always allow" in the dialog. Honored only for key presses and typed text of a local app.</summary>
    public bool Remember { get; set; }
}

/// <summary>What the host learns before it asks the user: whether the call would be refused, and whether a standing grant already covers it.</summary>
public sealed class AppConfirmCheckResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    /// <summary>The user already allowed this app's key presses and typed text for good: dispatch needs no token and no dialog.</summary>
    public bool Standing { get; set; }
    /// <summary>The dialog may offer "always allow": a local app, and an action that can be allowed once.</summary>
    public bool CanRemember { get; set; }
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
