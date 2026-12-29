namespace Nexus.Service.Models;

public record PairResponse(string Token);

/// <summary>403 body from /pair when the calling program is not a supported browser or Nexus client.</summary>
public sealed class PairUnsupportedClientResponse : ApiResponse
{
    public string Code { get; set; } = "unsupported_browser";
    public string[] SupportedBrowsers { get; set; } = [];
}
