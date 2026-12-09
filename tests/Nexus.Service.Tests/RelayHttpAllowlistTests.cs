using Nexus.Service.Relay;

namespace Nexus.Service.Tests;

/// <summary>
/// Unit coverage for the REST-over-relay path gate. Deny wins over allow; only
/// the panel / control REST surface is tunnelable; the socket / high-bandwidth
/// endpoints are rejected even though they sit under an allowed prefix.
/// </summary>
public class RelayHttpAllowlistTests
{
    [Theory]
    [InlineData("GET", "/panel/status")]
    [InlineData("GET", "/panel/phone/sessions")]
    [InlineData("POST", "/panel/host-name")]
    [InlineData("GET", "/cooling/status")]
    [InlineData("GET", "/devices/all")]
    [InlineData("GET", "/lighting/current")]
    [InlineData("POST", "/lighting/global-brightness")]
    [InlineData("GET", "/profiles")]
    [InlineData("GET", "/apps-api/installed")]
    [InlineData("GET", "/api/steam/status")]
    [InlineData("GET", "/ping")]
    [InlineData("GET", "/panel/status?foo=bar")] // query is ignored for matching
    [InlineData("POST", "/system/open-url")]      // deck open-url (relay-allowed)
    [InlineData("POST", "/system/power/lock")]    // deck power keys (relay-allowed)
    [InlineData("POST", "/system/power/sleep")]
    [InlineData("POST", "/system/power/shutdown")]
    [InlineData("POST", "/system/power/restart")]
    [InlineData("POST", "/system/power/logout")]
    [InlineData("GET", "/system/audio/devices")]
    [InlineData("GET", "/system/microphone")]    // not a /system/mic segment boundary, so the prefix deny does not match
    [InlineData("GET", "/system/mic-x")]
    [InlineData("GET", "/system/volume/target")]
    [InlineData("POST", "/system/volume/target")]
    [InlineData("POST", "/system/volume/target/mute")]
    [InlineData("GET", "/onboarding/panel-swipe")]
    [InlineData("POST", "/onboarding/panel-swipe/complete")]
    [InlineData("POST", "/onboarding/panel-swipe/immersive/complete")]
    [InlineData("GET", "/sentry")]
    [InlineData("POST", "/sentry/arm")]
    [InlineData("POST", "/sentry/disarm")]
    [InlineData("PUT", "/panel/phone/push")]
    [InlineData("DELETE", "/panel/phone/push")]
    public void Allows_PanelAndControlSurface(string method, string path)
        => Assert.True(RelayHttpAllowlist.IsAllowed(method, path));

    [Theory]
    [InlineData("GET", "/ws")]                       // multiplex socket upgrade
    [InlineData("GET", "/lighting/output")]          // 60fps binary stream
    [InlineData("GET", "/lighting/screen/monitors")] // screen-mirror sub-path
    [InlineData("POST", "/lighting/screen/effect")]  // screen-mirror sub-path
    [InlineData("GET", "/service/stop")]             // off-allowlist (localhost-only control)
    [InlineData("GET", "/pawnio")]                   // off-allowlist
    [InlineData("GET", "/")]                          // SPA shell
    [InlineData("GET", "/panelX")]                   // not a /panel segment boundary
    [InlineData("POST", "/system/launch-uri")]       // steam:// launch - desktop only
    [InlineData("POST", "/system/open-path")]        // opens arbitrary local files - LAN-only
    [InlineData("POST", "/system/input/keys")]       // raw keystroke injection - desktop only
    [InlineData("POST", "/system/input/text")]
    [InlineData("POST", "/system/audio/play")]       // plays an arbitrary local file - desktop only
    [InlineData("GET", "/panel/phone/pair-qr")]      // mints pair tokens - desktop only
    [InlineData("POST", "/system/pick-path")]        // opens a native OS dialog on the host - desktop-only
    [InlineData("GET", "/system/radios")]            // panel control center only
    [InlineData("POST", "/system/radios")]
    [InlineData("GET", "/system/mic")]
    [InlineData("POST", "/system/mic")]
    [InlineData("POST", "/system/mic/mute")]
    [InlineData("POST", "/system/radios/extra")]     // denied by prefix
    [InlineData("GET", "/system/mic/extra")]
    [InlineData("POST", "/devices/firmware/flash")]  // irreversible flash - brick risk over a lossy tunnel
    [InlineData("POST", "/devices/firmware/flash/")] // trailing slash still routes to the flash handler
    [InlineData("POST", "/Devices/Firmware/Flash")]  // deny is case-insensitive
    [InlineData("POST", "/devices/firmware/flash//")] // repeated trailing slash
    [InlineData("POST", "/system/pick-path/")]
    [InlineData("POST", "/devices\\firmware\\flash")]  // backslash separator must not slip the deny
    [InlineData("POST", "/devices/firmware/flash\\")]  // trailing backslash
    [InlineData("PUT", "/profiles/p1/assignment")]   // admin-only edit, no per-request identity over the relay
    [InlineData("DELETE", "/profiles/p1/assignment")]
    [InlineData("PUT", "/Profiles/p1/Assignment/")]
    [InlineData("GET", "/session/user")]             // not on the allowlist
    [InlineData("GET", "/session/accounts")]
    [InlineData("GET", "/onboarding")]                // dashboard-only first-run flags
    [InlineData("POST", "/onboarding/reset")]
    [InlineData("GET", "/onboarding/panel-swipeX")]  // not a segment boundary
    public void Rejects_SocketHighBandwidthAndOffAllowlist(string method, string path)
        => Assert.False(RelayHttpAllowlist.IsAllowed(method, path));

#if DEV_TOOLS
    [Theory]
    [InlineData("POST", "/devices/firmware/flash-local")] // installs a file from the host's disk
    [InlineData("POST", "/devices/firmware/flash-local/")]
    [InlineData("POST", "/Devices/Firmware/Flash-Local")]
    public void Rejects_DevLocalApkFlash(string method, string path)
        => Assert.False(RelayHttpAllowlist.IsAllowed(method, path));
#endif

    [Theory]
    [InlineData("GET", "/devices/firmware/status")] // firmware READ stays tunnelable (only the flash is denied)
    [InlineData("GET", "/devices/all")]
    [InlineData("POST", "/profiles/p1/switch")]
    public void Allows_DeviceReadsAlongsideFirmwareFlashDeny(string method, string path)
        => Assert.True(RelayHttpAllowlist.IsAllowed(method, path));

    [Theory]
    [InlineData("CONNECT", "/panel/status")]
    [InlineData("TRACE", "/panel/status")]
    [InlineData("HEAD", "/panel/status")]
    public void Rejects_DisallowedMethods(string method, string path)
        => Assert.False(RelayHttpAllowlist.IsAllowed(method, path));

    [Fact]
    public void Rejects_EmptyOrRelativePath()
    {
        Assert.False(RelayHttpAllowlist.IsAllowed("GET", ""));
        Assert.False(RelayHttpAllowlist.IsAllowed("GET", "panel/status"));
        Assert.False(RelayHttpAllowlist.IsAllowed("GET", null));
    }
}
