using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Auth;
using Nexus.Service.Panel;
using Nexus.Service.Sockets;

namespace Nexus.Service.Tests;

/// <summary>
/// The approval prompt frame says how the phone asked and whether Find on
/// Wi-Fi is on, so the dashboard offers "turn off Find on Wi-Fi" only on a
/// Wi-Fi discovery request.
/// </summary>
public class PairPromptSourceTests
{
    private const string Ua = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148";

    private static (PanelPhonePairingService Service, MultiplexHub Hub, List<string> Frames, IDisposable Sub) NewService(string broadcast)
    {
        var hub = new MultiplexHub();
        var service = new PanelPhonePairingService(new InMemoryConfigStore(), hub)
        {
            PublicLinkHost = "",
            SpkiFingerprint = "fp-source-test",
        };
        service.SetPairBroadcast(broadcast, broadcast == "until" ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600 : 0);
        var sub = hub.AddTestSubscription(PanelTopics.PairCodeRequest);
        var frames = new List<string>();
        hub.OnBroadcastForTest += (topic, payload) =>
        {
            if (topic == PanelTopics.PairCodeRequest)
                frames.Add(Encoding.UTF8.GetString(payload.Span));
        };
        return (service, hub, frames, sub);
    }

    private static DefaultHttpContext Lan(string ip = "192.168.1.98")
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        ctx.Request.Host = new HostString("192.168.1.10:9443");
        ctx.Request.Scheme = "https";
        ctx.Request.Headers["User-Agent"] = Ua;
        return ctx;
    }

    private static string QrToken(PanelPhonePairingService service)
    {
        var query = new Uri(service.CreatePairQr().Url).Query.TrimStart('?');
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split('=', 2);
            if (pieces.Length == 2 && pieces[0] == "pair")
                return Uri.UnescapeDataString(pieces[1]);
        }
        throw new InvalidOperationException("no pair token");
    }

    private static string Snapshot(MultiplexHub hub)
    {
        Assert.True(hub.TryGetTopicSnapshot(PanelTopics.PairCodeRequest, out var env));
        return Encoding.UTF8.GetString(env.Span);
    }

    [Theory]
    [InlineData("always")]
    [InlineData("until")]
    public void WifiDiscoveryRequest_CarriesWifiSourceAndDiscoveryOn(string broadcast)
    {
        var (service, hub, frames, sub) = NewService(broadcast);
        using var _ = sub;

        var ok = service.InitiatePairWifi("User iPhone", Lan());

        Assert.True(ok.Accepted);
        var request = Assert.Single(frames, f => f.Contains("\"kind\":\"request\""));
        Assert.Contains("\"source\":\"wifi\"", request);
        Assert.Contains("\"wifiDiscoveryOn\":true", request);
        // A dashboard that connects mid-request gets the same fields.
        var snapshot = Snapshot(hub);
        Assert.Contains("\"source\":\"wifi\"", snapshot);
        Assert.Contains("\"wifiDiscoveryOn\":true", snapshot);
    }

    [Fact]
    public void WifiRequestWhileFindOnWifiIsNever_ReportsDiscoveryOff()
    {
        // Pair remote open arms Wi-Fi pairing even with Find on Wi-Fi "never".
        var (service, _, frames, sub) = NewService("never");
        using var _s = sub;
        service.ArmWifiPairing(60, "dialog-1");

        Assert.True(service.InitiatePairWifi("User iPhone", Lan()).Accepted);

        var request = Assert.Single(frames, f => f.Contains("\"kind\":\"request\""));
        Assert.Contains("\"source\":\"wifi\"", request);
        Assert.Contains("\"wifiDiscoveryOn\":false", request);
    }

    [Fact]
    public void CodeRequest_CarriesCodeSource()
    {
        var (service, hub, frames, sub) = NewService("always");
        using var _ = sub;
        var code = service.StartPairCode().Code;

        Assert.True(service.SubmitPairCode(code, Lan()).Accepted);

        var request = Assert.Single(frames, f => f.Contains("\"kind\":\"request\""));
        Assert.Contains("\"source\":\"code\"", request);
        Assert.Contains("\"source\":\"code\"", Snapshot(hub));
    }

    [Fact]
    public void QrClaim_CarriesQrSource()
    {
        var (service, hub, frames, sub) = NewService("always");
        using var _ = sub;

        var claim = service.Claim(QrToken(service), "dev-qr", "Phone", Lan(), supportsSasApproval: true);

        Assert.True(claim.NeedsApproval);
        var request = Assert.Single(frames, f => f.Contains("\"kind\":\"request\""));
        Assert.Contains("\"source\":\"qr\"", request);
        Assert.Contains("\"source\":\"qr\"", Snapshot(hub));
    }

    [Fact]
    public void WiredUsbTunnelRequest_CarriesUsbSource()
    {
        var (service, _, frames, sub) = NewService("always");
        using var _s = sub;
        var usb = Lan(PhoneTunnelPorts.PhoneRemote.ToString());
        usb.Request.Host = new HostString("127.0.0.1:9443");
        usb.Items[PhoneTunnelPorts.ItemKey] = true;

        Assert.True(service.InitiatePairWifi("Pixel 9", usb).Accepted);

        var request = Assert.Single(frames, f => f.Contains("\"kind\":\"request\""));
        Assert.Contains("\"source\":\"usb\"", request);
    }

    [Theory]
    [InlineData(true, "approved")]
    [InlineData(false, "denied")]
    public void TurningOffFindOnWifiMidRequest_StopsNewWifiRequests_AndThePendingOneStillDecides(bool approve, string status)
    {
        var (service, hub, _, sub) = NewService("always");
        using var _s = sub;
        var phone = Lan();
        var ok = service.InitiatePairWifi("User iPhone", phone);
        Assert.True(ok.Accepted);

        // The prompt's checkbox posts the same pair-broadcast write the settings control does.
        service.SetPairBroadcast("never", 0);

        Assert.False(service.IsWifiDiscoveryOn());
        Assert.False(service.IsWifiPairingArmed());
        Assert.Contains("\"wifiDiscoveryOn\":false", Snapshot(hub));

        Assert.Equal(approve ? "approved" : "denied", service.HostDecisionPairCode(ok.RequestId!, approve).Status);
        Assert.Equal(status, service.ConfirmPairCode(ok.RequestId!, true, phone).Status);

        var stranger = service.InitiatePairWifi("Stranger", Lan("192.168.1.77"));
        Assert.False(stranger.Accepted);
        Assert.Equal("pairing-not-armed", stranger.Error);
    }

    [Fact]
    public void FindOnWifiWrite_IsPublishedToEveryOpenSurface()
    {
        var (service, hub, _, sub) = NewService("always");
        using var _s = sub;
        using var broadcastSub = hub.AddTestSubscription(PanelTopics.PairBroadcast);
        var frames = new List<string>();
        hub.OnBroadcastForTest += (topic, payload) =>
        {
            if (topic == PanelTopics.PairBroadcast)
                frames.Add(Encoding.UTF8.GetString(payload.Span));
        };

        service.SetPairBroadcast("never", 0);

        var frame = Assert.Single(frames);
        Assert.Contains("\"mode\":\"never\"", frame);
        Assert.Contains("\"untilUnixSeconds\":0", frame);
    }
}
