using System.Collections.Generic;

namespace Nexus.Service.Models.Widgets;

public sealed class AppDeveloperModeRequest
{
    public bool Enabled { get; set; }
}

/// <summary>An installed app the registry knows but does not load, so a placement of it can render a placeholder.</summary>
public sealed class AppOffListing
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";

    /// <summary>"user" or "local".</summary>
    public string Source { get; set; } = "";

    /// <summary>"developer_mode_off" or "unverified"; "id_collision" in the refused list.</summary>
    public string Reason { get; set; } = "";
}

/// <summary>Capability approval state of one app that is not first party.</summary>
public sealed class AppConsentItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Origin { get; set; } = "";
    public List<string> Requested { get; set; } = new();
    public List<string> Missing { get; set; } = new();
    public bool Pending { get; set; }
}

public sealed class AppConsentListResponse
{
    public List<AppConsentItem> Apps { get; set; } = new();
}

public sealed class AppConsentApproveRequest
{
    /// <summary>Every grant the app asks for, as listed in <see cref="AppConsentItem.Requested"/>.</summary>
    public List<string> ApprovedCapabilities { get; set; } = new();
}
