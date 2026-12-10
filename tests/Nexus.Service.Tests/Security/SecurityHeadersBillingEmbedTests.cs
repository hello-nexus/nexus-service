using Nexus.Service.Cloud;
using Nexus.Service.Security;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.Security;

/// <summary>The page policy with and without the billing checkout frame, per build flavor.</summary>
public sealed class SecurityHeadersBillingEmbedTests : IClassFixture<NexusAppFactory>
{
    /// <summary>The policy a build with neither DEV_TOOLS nor INTERNAL_ALPHA sends, byte for byte.</summary>
    private const string ReleasePolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval' blob:; worker-src 'self' blob:; child-src 'self' blob:; " +
        "frame-src 'self' blob: https://www.youtube.com/embed/ https://www.youtube-nocookie.com/embed/ https://build.hellonexus.com; " +
        "style-src 'self' 'unsafe-inline'; font-src 'self' data:; " +
        "img-src 'self' data: blob: https://*.steamstatic.com https://media.steampowered.com https://cdn.discordapp.com https://media.discordapp.net https://usercontent.hellonexus.com; " +
        "media-src 'self' data: blob:; " +
        "connect-src 'self' ws: wss: blob: https://api.hellonexus.com https://*.steamstatic.com https://media.steampowered.com https://cdn.discordapp.com https://media.discordapp.net https://usercontent.hellonexus.com; " +
        "frame-ancestors 'self'; base-uri 'self'; object-src 'none'";

    private const string ReleaseFrameSrc =
        "frame-src 'self' blob: https://www.youtube.com/embed/ https://www.youtube-nocookie.com/embed/ https://build.hellonexus.com";

    private readonly NexusAppFactory _factory;

    public SecurityHeadersBillingEmbedTests(NexusAppFactory factory) => _factory = factory;

    private async Task<string> SentPolicyAsync(string path)
    {
        var res = await _factory.CreateClient().GetAsync(path);
        return Assert.Single(res.Headers.GetValues("Content-Security-Policy"));
    }

    private static string FrameSrc(string policy) =>
        policy.Split(';').Select(d => d.Trim()).Single(d => d.StartsWith("frame-src ", StringComparison.Ordinal));

#if DEV_TOOLS || INTERNAL_ALPHA
    [Theory]
    [InlineData("/")]
    [InlineData("/panel/phone")]
    public async Task This_flavor_may_frame_the_cloud_api_and_changes_nothing_else(string path)
    {
        var origin = new Uri(CloudApiEndpoint.BaseUrl).GetLeftPart(UriPartial.Authority);

        var sent = await SentPolicyAsync(path);

        Assert.Equal(ReleaseFrameSrc + " " + origin, FrameSrc(sent));
        Assert.Equal(ReleasePolicy.Replace(ReleaseFrameSrc, ReleaseFrameSrc + " " + origin), sent);
        Assert.Equal(sent, SecurityHeadersMiddleware.Policy);
    }

#if !DEV_TOOLS
    [Fact]
    public void An_internal_alpha_frames_the_production_api_whatever_the_environment_says()
    {
        Assert.Equal(ReleaseFrameSrc + " https://api.hellonexus.com", FrameSrc(SecurityHeadersMiddleware.Policy));
    }
#endif
#else
    [Theory]
    [InlineData("/")]
    [InlineData("/panel/phone")]
    public async Task A_release_build_sends_the_policy_unchanged_byte_for_byte(string path)
    {
        var sent = await SentPolicyAsync(path);

        Assert.Equal(ReleasePolicy, sent);
        Assert.Equal(ReleasePolicy, SecurityHeadersMiddleware.Policy);
        Assert.DoesNotContain("https://api.hellonexus.com", FrameSrc(sent));
    }
#endif

    [Theory]
    [InlineData("https://api.hellonexus.com", "https://api.hellonexus.com")]
    [InlineData("https://api.hellonexus.com/", "https://api.hellonexus.com")]
    [InlineData("https://api.hellonexus.com/v2/base", "https://api.hellonexus.com")]
    [InlineData("http://127.0.0.1:3000", "http://127.0.0.1:3000")]
    [InlineData("http://localhost:3000/", "http://localhost:3000")]
    [InlineData("HTTPS://API.HelloNexus.com", "https://api.hellonexus.com")]
    public void The_cloud_apis_origin_is_added_to_frame_src_only(string apiBase, string origin)
    {
        var policy = SecurityHeadersMiddleware.WithBillingEmbed(ReleasePolicy, apiBase);

        Assert.Equal(ReleaseFrameSrc + " " + origin, FrameSrc(policy));
        Assert.Equal(ReleasePolicy.Replace(ReleaseFrameSrc, ReleaseFrameSrc + " " + origin), policy);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("api.hellonexus.com")]
    [InlineData("ftp://api.hellonexus.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("not a url; script-src *")]
    public void A_base_that_is_not_an_http_url_adds_nothing(string? apiBase)
    {
        Assert.Equal(ReleasePolicy, SecurityHeadersMiddleware.WithBillingEmbed(ReleasePolicy, apiBase));
    }

    [Fact]
    public void A_policy_without_frame_src_is_left_alone()
    {
        Assert.Equal("default-src 'self'", SecurityHeadersMiddleware.WithBillingEmbed("default-src 'self'", "https://api.hellonexus.com"));
    }
}
