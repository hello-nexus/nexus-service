namespace Nexus.Service.Models.Lighting;

/// <summary>One stored custom effect as listed and returned by the custom-effects routes. The frag is served separately through the shaders route.</summary>
public sealed class CustomEffectResponse
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Recipe { get; set; } = "";
    public long UpdatedAt { get; set; }
    /// <summary>Short SHA-256 hex digest of the stored fragment shader; unchanged on name-only renames.</summary>
    public string FragHash { get; set; } = "";
    public bool Audio { get; set; }
    public string? MarketId { get; set; }
    public string? MarketAuthor { get; set; }
    public bool? Downloaded { get; set; }
}

/// <summary>PATCH body for /lighting/custom-effects/{id}: the new name, nothing else changes.</summary>
public sealed class CustomEffectRenameBody
{
    public string? Name { get; set; }
}

/// <summary>POST body for /lighting/custom-effects/{id}/preview-error: the effect preview's compile error for the stored source.</summary>
public sealed class CustomEffectPreviewErrorBody
{
    public string? Error { get; set; }
    /// <summary>The source the preview compiled; a report for source no longer stored is dropped.</summary>
    public string? Frag { get; set; }
}

/// <summary>PUT body for /lighting/custom-effects/{id}.</summary>
public sealed class CustomEffectPutBody
{
    public string? Name { get; set; }
    public string? Recipe { get; set; }
    public string? Frag { get; set; }
    public string? MarketId { get; set; }
    public string? MarketAuthor { get; set; }
    public bool? Downloaded { get; set; }
}
