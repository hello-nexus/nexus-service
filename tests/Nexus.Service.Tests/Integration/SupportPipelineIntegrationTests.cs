using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles.Sessions;
using Nexus.Service.Tests.Profiles.Sessions;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// End-to-end integration tests through the real Program.cs ASP.NET pipeline
/// (Host header gate, static files, routing, CORS, UseNexusPathAuth, and real
/// route handlers) proving each Critical, High, Medium, and Low security review
/// finding is closed.
/// </summary>
public sealed class SupportPipelineIntegrationTests : IClassFixture<NexusAppFactory>, IDisposable
{
    private readonly NexusAppFactory _factory;
    private readonly SupportSessionManager _manager;
    private static readonly SupportSessionPrincipal TestPrincipal =
        new("support-pipe-1", "ibuypower", "rep-99");

    public SupportPipelineIntegrationTests(NexusAppFactory factory)
    {
        _factory = factory;
        _manager = _factory.Services.GetRequiredService<SupportSessionManager>();
        _manager.ResetToOff();
    }

    public void Dispose()
    {
        _manager.ResetToOff();
    }

    // C1: Privileged Deck action injection via Change layout routes is blocked.
    [Theory]
    [InlineData("POST", "/preferences", "{\"panel\":{\"dashboardLayout\":{\"pages\":[]}}}")]
    [InlineData("POST", "/dashboard/presets/seed", "{\"presets\":[]}")]
    [InlineData("POST", "/panel/devices/test-panel", "{\"layout\":{\"pages\":[]}}")]
    public async Task C1_deck_layout_injection_routes_return_403_even_with_write_grant(
        string method, string path, string body)
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);
        var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

        var ctx = await SendSupportAsync(method, path, body, epoch);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // C2: POST /preferences cannot toggle updates, auto-kill, or auto-launch.
    [Fact]
    public async Task C2_preferences_update_and_autokill_mutation_returns_403_even_with_write_grant()
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);
        var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

        const string payload = """
            {
              "update": { "updateMode": "always", "updateChannel": "beta" },
              "ui": { "autoKillConflictsAtStartup": true, "endConflictsOnLaunch": true },
              "panel": { "autoLaunch": true },
              "startupDelaySeconds": 0
            }
            """;

        var ctx = await SendSupportAsync("POST", "/preferences", payload, epoch);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // C3: Live/historical process names + executable paths in /monitoring/events are blocked.
    [Fact]
    public async Task C3_monitoring_events_returns_403_in_view_session()
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);

        var ctx = await SendSupportAsync("GET", "/monitoring/events", query: "?from=0");

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // H1: Cooling safety floor bypasses and MCU/EEPROM firmware writes are blocked.
    [Theory]
    [InlineData("POST", "/cooling/guard/config", "{\"enabled\":false}")]
    [InlineData("POST", "/cooling/guard/restore", "{}")]
    [InlineData("PUT", "/devices/qseries/control-mode", "{\"mode\":3}")]
    [InlineData("PUT", "/devices/qseries/firmware-curve", "{\"pump\":[],\"fan\":[]}")]
    [InlineData("PUT", "/devices/qseries/turbo", "{\"on\":true}")]
    [InlineData("PUT", "/devices/qseries/firmware-animation", "{\"animation\":1,\"r\":0,\"g\":0,\"b\":0,\"brightness\":50}")]
    [InlineData("PUT", "/devices/np50/firmware-defaults", "{\"defaultMode\":0,\"staticFanPercent\":0}")]
    [InlineData("PUT", "/devices/np50/cooling-mode", "{\"mode\":3}")]
    [InlineData("PUT", "/devices/np50/firmware-control", "{}")]
    [InlineData("PUT", "/devices/smarthub/fw-setting", "{\"animation\":1,\"r\":0,\"g\":0,\"b\":0,\"brightness\":50,\"fanPercent\":0}")]
    [InlineData("PUT", "/devices/minihub/cooling-mode", "{\"mode\":1}")]
    [InlineData("PUT", "/devices/asiahorse-umbra/fan", "{\"syncMb\":true}")]
    public async Task H1_cooling_floor_bypass_and_mcu_routes_return_403_even_with_write_grant(
        string method, string path, string body)
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);
        var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

        var ctx = await SendSupportAsync(method, path, body, epoch);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // H2: Cloud account mutation, file upload, keeb firmware lighting & layer reads are blocked.
    [Theory]
    [InlineData("GET", "/system/report", null)]
    [InlineData("PUT", "/system/report", "{\"report\":false}")]
    [InlineData("PUT", "/system/preview", "")]
    [InlineData("POST", "/devices/settings/keeb/brightness", "{\"value\":50}")]
    [InlineData("GET", "/keeb/state", null)]
    [InlineData("POST", "/devices/lighting-devices/save-to-device", "{\"id\":\"galleon\",\"enabled\":true}")]
    public async Task H2_cloud_upload_and_keeb_firmware_routes_return_403_even_with_write_grant(
        string method, string path, string? body)
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);
        var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

        var ctx = await SendSupportAsync(method, path, body, epoch);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // H3 (part 1): View routes leaking user paths, LAN IPs, macros, conflict PIDs are blocked.
    [Theory]
    [InlineData("GET", "/devices/openrgb/manual-devices")]
    [InlineData("GET", "/diagnostics/incidents")]
    [InlineData("GET", "/conflicts")]
    [InlineData("GET", "/conflicts/autostart")]
    [InlineData("GET", "/panel/devices")]
    [InlineData("GET", "/panel/devices/test-panel")]
    [InlineData("GET", "/preferences")]
    [InlineData("GET", "/dashboard/presets")]
    [InlineData("GET", "/system/load-problems")]
    [InlineData("GET", "/defaults/snapshot")]
    [InlineData("GET", "/devices/lighting-devices/layout-presets")]
    public async Task H3_sensitive_view_routes_return_403(string method, string path)
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);

        var ctx = await SendSupportAsync(method, path);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // H3 (part 2): /diagnostics/report.pdf stays View, redacts hostname in filename + body, and enforces 2-report cap.
    [Fact]
    public async Task H3_diagnostics_report_pdf_redacts_machine_name_and_enforces_cap()
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);
        var machineName = Environment.MachineName;

        for (int i = 0; i < ISupportSessionState.MaxReportsPerSession; i++)
        {
            var ctx = await SendSupportAsync("GET", "/diagnostics/report.pdf");
            Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);

            var contentDisposition = ctx.Response.Headers.ContentDisposition.ToString();
            if (!string.IsNullOrWhiteSpace(machineName) && machineName.Length >= 3)
            {
                Assert.DoesNotContain(machineName, contentDisposition, StringComparison.OrdinalIgnoreCase);
            }

            var pdfBytes = ReadResponseBytes(ctx);
            Assert.True(pdfBytes.Length > 100);
            var pdfAscii = Encoding.Latin1.GetString(pdfBytes);
            Assert.StartsWith("%PDF-", pdfAscii, StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(machineName) && machineName.Length >= 3)
            {
                Assert.DoesNotContain(machineName, pdfAscii, StringComparison.OrdinalIgnoreCase);
            }
        }

        var third = await SendSupportAsync("GET", "/diagnostics/report.pdf");
        Assert.Equal(StatusCodes.Status429TooManyRequests, third.Response.StatusCode);
    }

    // H3 (part 3): /system/specs and /ping redact hostnames in the support lane.
    [Fact]
    public async Task H3_system_specs_and_ping_redact_hostname_for_support_sessions()
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);

        var specsCtx = await SendSupportAsync("GET", "/system/specs");
        Assert.Equal(StatusCodes.Status200OK, specsCtx.Response.StatusCode);
        using (var doc = JsonDocument.Parse(ReadResponseString(specsCtx)))
        {
            Assert.Equal("<pc>", doc.RootElement.GetProperty("pcName").GetString());
        }

        var pingCtx = await SendSupportAsync("GET", "/ping");
        Assert.Equal(StatusCodes.Status200OK, pingCtx.Response.StatusCode);
        using (var doc = JsonDocument.Parse(ReadResponseString(pingCtx)))
        {
            if (doc.RootElement.TryGetProperty("machineName", out var mn))
            {
                Assert.Equal(JsonValueKind.Null, mn.ValueKind);
            }
        }
    }

    // M1: Static files and OPTIONS cannot bypass the support auth lane.
    [Theory]
    [InlineData("GET", "/index.html")]
    [InlineData("GET", "/.well-known/apple-app-site-association")]
    [InlineData("GET", "/assets/nonexistent.js")]
    [InlineData("OPTIONS", "/cooling/status")]
    [InlineData("OPTIONS", "/ping")]
    public async Task M1_static_files_and_options_are_gated_by_support_lane(string method, string path)
    {
        // Even when session is Off (and with CORS preflight headers), must return 403.
        var offCtx = await SendSupportAsync(method, path, extraHeaders: ctx =>
        {
            ctx.Request.Headers.Origin = "https://my.hellonexus.com";
            ctx.Request.Headers["Access-Control-Request-Method"] = "GET";
        });
        Assert.Equal(StatusCodes.Status403Forbidden, offCtx.Response.StatusCode);

        // Even when session is ActiveViewOnly, unmatched static/OPTIONS routes return 403.
        _manager.ActivateViewOnly(TestPrincipal.SessionId);
        var activeCtx = await SendSupportAsync(method, path, extraHeaders: ctx =>
        {
            ctx.Request.Headers.Origin = "https://my.hellonexus.com";
            ctx.Request.Headers["Access-Control-Request-Method"] = "GET";
        });
        Assert.Equal(StatusCodes.Status403Forbidden, activeCtx.Response.StatusCode);
    }

    // M1 non-regression: Desktop/LAN OPTIONS preflight still works normally without support marker.
    [Fact]
    public async Task M1_non_support_options_preflight_behavior_is_unchanged()
    {
        var ctx = await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = "OPTIONS";
            c.Request.Path = "/ping";
            c.Request.Host = new HostString("localhost", 9400);
            c.Request.Headers.Origin = "https://my.hellonexus.com";
            c.Request.Headers["Access-Control-Request-Method"] = "GET";
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
        });

        Assert.NotEqual(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // L1: Partial dispatch marker (TrustedDispatchMarker without valid PrincipalItem) returns 403.
    [Fact]
    public async Task L1_partial_support_dispatch_marker_returns_403_through_real_pipeline()
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);

        var ctx = await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/ping";
            c.Request.Host = new HostString("localhost", 9400);
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
            c.Items[SupportSessionContext.DispatchMarkerItem] = SupportSessionContext.TrustedDispatchMarker;
        });

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // L2: Panel reset and Logitech speaker volume return 403 even with write grant.
    [Theory]
    [InlineData("POST", "/panel/devices/test-panel/reset", "{}")]
    [InlineData("POST", "/devices/logitech-speaker/volume", "{\"level\":50}")]
    public async Task L2_panel_reset_and_speaker_volume_return_403(string method, string path, string body)
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);
        var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

        var ctx = await SendSupportAsync(method, path, body, epoch);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // M3: /ws endpoint obeys support session state in the real pipeline.
    [Fact]
    public async Task M3_ws_endpoint_is_denied_when_support_session_inactive_and_gated_when_active()
    {
        // When Off, /ws returns 403 (blocked before WebSocket upgrade check).
        var offCtx = await SendSupportAsync("GET", "/ws");
        Assert.Equal(StatusCodes.Status403Forbidden, offCtx.Response.StatusCode);

        // When ActiveViewOnly, /ws passes auth and reaches the route handler (400 WebSocket expected for plain HTTP).
        _manager.ActivateViewOnly(TestPrincipal.SessionId);
        var activeCtx = await SendSupportAsync("GET", "/ws");
        Assert.Equal(StatusCodes.Status400BadRequest, activeCtx.Response.StatusCode);
    }

    // R2-H1: POST /astral/settings reaches automatic force-shutdown config, so it is Never.
    [Fact]
    public async Task R2_H1_astral_settings_returns_403_even_with_write_grant()
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);
        var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

        var ctx = await SendSupportAsync(
            "POST",
            "/astral/settings",
            "{\"overcurrentShutdown\":true,\"criticalShutdown\":true,\"countdownSeconds\":5}",
            epoch);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // R2-H2: POST /profiles/{id}/switch performs a normal full switch (restoring customer's saved profile) while redacting Prefs in the support response.
    [Fact]
    public async Task R2_H2_profile_switch_restores_full_profile_and_redacts_response()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        var pm = _factory.Services.GetRequiredService<ProfileManager>();

        var originalActiveId = pm.GetManifest().ActiveProfileId;
        var baseEntry = pm.CreateProfile("R2SwitchBase-" + Guid.NewGuid().ToString("N")[..8]);
        var targetEntry = pm.CreateProfile("R2SwitchTarget-" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            // Ensure device and dashboard are per-profile so a normal switch copies them.
            store.Update(s =>
            {
                s.SharedCategories.Remove(ProfileSharing.Device);
                s.SharedCategories.Remove(ProfileSharing.Dashboard);
            });

            // Switch normally to target and seed distinct Change + Never settings on it.
            pm.SwitchProfile(targetEntry.Id, "test-seed");
            store.Update(s =>
            {
                s.Lighting.GlobalBrightness = 0.42f;
                s.Keeb.GameMode.AltF4 = true;
                s.Keeb.RotaryLeft = "secret-macro";
                s.StreamDeck.Decks["deck-secret"] = new PhysicalDeckSettings { Brightness = 11 };
                s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 99 };
                s.Ui.AutoKillConflictsAtStartup = true;
            });

            // Switch back normally to base and set distinct base values.
            pm.SwitchProfile(baseEntry.Id, "test-seed");
            store.Update(s =>
            {
                s.Lighting.GlobalBrightness = 0.88f;
                s.Keeb.GameMode.AltF4 = false;
                s.Keeb.RotaryLeft = "orig-rotary";
                s.StreamDeck.Decks.Remove("deck-secret");
                s.StreamDeck.Decks["deck-orig"] = new PhysicalDeckSettings { Brightness = 77 };
                s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 1 };
                s.Ui.AutoKillConflictsAtStartup = false;
            });

            // Switch via real pipeline as a support session with write grant.
            _manager.ActivateViewOnly(TestPrincipal.SessionId);
            var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

            var switchedFired = false;
            void CaptureSwitch() => switchedFired = true;
            pm.OnProfileSwitched += CaptureSwitch;
            HttpContext ctx;
            try
            {
                ctx = await SendSupportAsync("POST", $"/profiles/{targetEntry.Id}/switch", "{}", epoch);
            }
            finally
            {
                pm.OnProfileSwitched -= CaptureSwitch;
            }
            Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);

            var body = ReadResponseString(ctx);
            Assert.DoesNotContain("deck-secret", body, StringComparison.Ordinal);
            Assert.DoesNotContain("deck-orig", body, StringComparison.Ordinal);
            Assert.DoesNotContain("dashboardLayout", body, StringComparison.OrdinalIgnoreCase);

            using (var doc = JsonDocument.Parse(body))
            {
                Assert.Equal(targetEntry.Id, doc.RootElement.GetProperty("switched").GetString());
                if (doc.RootElement.TryGetProperty("prefs", out var prefsEl))
                {
                    Assert.Equal(JsonValueKind.Null, prefsEl.ValueKind);
                }
            }

            // Full switch: live settings equal the customer's saved target profile.
            var live = store.Load();
            Assert.Equal(0.42f, live.Lighting.GlobalBrightness);
            Assert.True(live.Keeb.GameMode.AltF4);
            Assert.Equal("secret-macro", live.Keeb.RotaryLeft);
            Assert.Contains("deck-secret", live.StreamDeck.Decks.Keys);
            Assert.DoesNotContain("deck-orig", live.StreamDeck.Decks.Keys);
            Assert.Equal(99, live.Panel.DashboardLayout?.LayoutSchemaVersion);
            Assert.True(live.Ui.AutoKillConflictsAtStartup);
            Assert.True(switchedFired);
        }
        finally
        {
            if (!string.IsNullOrEmpty(originalActiveId) && pm.GetManifest().Profiles.Any(p => p.Id == originalActiveId))
            {
                pm.SwitchProfile(originalActiveId, "test-cleanup");
                pm.DeleteProfile(baseEntry.Id);
                pm.DeleteProfile(targetEntry.Id);
            }
            else
            {
                pm.SwitchProfile(baseEntry.Id, "test-cleanup");
                pm.DeleteProfile(targetEntry.Id);
            }
        }
    }

    // R2-M3: Brightness schedule never leaks lat/lon in View or Change and rejects location writes.
    [Fact]
    public async Task R2_M3_brightness_schedule_strips_location_and_rejects_location_writes()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        var savedBefore = store.Load().Lighting.BrightnessSchedule;

        try
        {
            store.Update(s =>
            {
                s.Lighting.BrightnessSchedule = new BrightnessSchedule
                {
                    Enabled = true,
                    SunShift = true,
                    SunLocation = new WeatherSavedLocation
                    {
                        Lat = 37.7749,
                        Lon = -122.4194,
                        Label = "123 Secret St",
                        Cc = "US",
                    },
                    Points = new List<BrightnessSchedulePoint>
                    {
                        new() { Hour = 8, Brightness = 100 },
                        new() { Hour = 22, Brightness = 30 },
                    },
                };
            });

            _manager.ActivateViewOnly(TestPrincipal.SessionId);
            var getCtx = await SendSupportAsync("GET", "/lighting/brightness-schedule");
            Assert.Equal(StatusCodes.Status200OK, getCtx.Response.StatusCode);

            var getBody = ReadResponseString(getCtx);
            Assert.DoesNotContain("37.7749", getBody, StringComparison.Ordinal);
            Assert.DoesNotContain("-122.4194", getBody, StringComparison.Ordinal);
            Assert.DoesNotContain("123 Secret St", getBody, StringComparison.Ordinal);
            using (var doc = JsonDocument.Parse(getBody))
            {
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("location").ValueKind);
                var sun = doc.RootElement.GetProperty("sun");
                Assert.Equal(JsonValueKind.Null, sun.GetProperty("resolvedLocation").ValueKind);
                Assert.Equal(JsonValueKind.Null, sun.GetProperty("autoLocation").ValueKind);
            }

            var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

            // LocationSpecified write must be rejected with 403.
            const string writeWithLocation = """
                {
                  "enabled": true,
                  "points": [
                    { "hour": 8, "brightness": 90 },
                    { "hour": 22, "brightness": 25 }
                  ],
                  "location": { "lat": 40.7128, "lon": -74.0060, "label": "NYC", "cc": "US" }
                }
                """;
            var rejectedCtx = await SendSupportAsync("POST", "/lighting/brightness-schedule", writeWithLocation, epoch);
            Assert.True(
                rejectedCtx.Response.StatusCode == StatusCodes.Status403Forbidden,
                $"Expected 403, got {rejectedCtx.Response.StatusCode}: {ReadResponseString(rejectedCtx)}");
            Assert.Equal(37.7749, store.Load().Lighting.BrightnessSchedule.SunLocation?.Lat);

            // Non-location write succeeds and response still omits location.
            const string writeWithoutLocation = """
                {
                  "enabled": true,
                  "points": [
                    { "hour": 8, "brightness": 85 },
                    { "hour": 22, "brightness": 20 }
                  ]
                }
                """;
            var okCtx = await SendSupportAsync("POST", "/lighting/brightness-schedule", writeWithoutLocation, epoch);
            Assert.Equal(StatusCodes.Status200OK, okCtx.Response.StatusCode);

            var okBody = ReadResponseString(okCtx);
            Assert.DoesNotContain("37.7749", okBody, StringComparison.Ordinal);
            Assert.DoesNotContain("-122.4194", okBody, StringComparison.Ordinal);
            Assert.DoesNotContain("123 Secret St", okBody, StringComparison.Ordinal);
            // Stored location preserved untouched.
            Assert.Equal(37.7749, store.Load().Lighting.BrightnessSchedule.SunLocation?.Lat);
        }
        finally
        {
            store.Update(s => s.Lighting.BrightnessSchedule = savedBefore);
        }
    }

    // R2-M4: Full profile reset is Never for support; per-category reset rejects Never-class categories (device/dashboard) and allows Change-class categories.
    [Fact]
    public async Task R2_M4_profile_reset_protects_never_class_device_and_dashboard_settings()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        var pm = _factory.Services.GetRequiredService<ProfileManager>();

        var originalActiveId = pm.GetManifest().ActiveProfileId!;
        var targetName = "R2ResetTarget-" + Guid.NewGuid().ToString("N")[..8];
        var targetEntry = pm.CreateProfile(targetName);

        try
        {
            store.Update(s =>
            {
                s.SharedCategories.Remove(ProfileSharing.Device);
                s.SharedCategories.Remove(ProfileSharing.Dashboard);
                s.SharedCategories.Remove(ProfileSharing.Lighting);
            });

            pm.SwitchProfile(targetEntry.Id, "test-seed");
            store.Update(s =>
            {
                s.Lighting.GlobalBrightness = 0.33f;
                s.Keeb.GameMode.AltF4 = true;
                s.StreamDeck.Decks["deck-keep"] = new PhysicalDeckSettings { Brightness = 64 };
                s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 7 };
            });

            _manager.ActivateViewOnly(TestPrincipal.SessionId);
            var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

            // Full profile reset is Never (403) so it can never destroy Never-class customer data.
            var fullResetCtx = await SendSupportAsync("POST", $"/profiles/{targetEntry.Id}/reset", "{}", epoch);
            Assert.Equal(StatusCodes.Status403Forbidden, fullResetCtx.Response.StatusCode);

            // Direct reset of device or dashboard is forbidden (403).
            var deviceResetCtx = await SendSupportAsync("POST", $"/profiles/{targetEntry.Id}/reset/device", "{}", epoch);
            Assert.Equal(StatusCodes.Status403Forbidden, deviceResetCtx.Response.StatusCode);

            var dashboardResetCtx = await SendSupportAsync("POST", $"/profiles/{targetEntry.Id}/reset/dashboard", "{}", epoch);
            Assert.Equal(StatusCodes.Status403Forbidden, dashboardResetCtx.Response.StatusCode);

            // Single-category reset of Change-class Lighting succeeds while preserving Device and Dashboard.
            var lightingResetCtx = await SendSupportAsync("POST", $"/profiles/{targetEntry.Id}/reset/lighting", "{}", epoch);
            Assert.Equal(StatusCodes.Status200OK, lightingResetCtx.Response.StatusCode);

            var live = store.Load();
            Assert.Equal(1.0f, live.Lighting.GlobalBrightness);
            Assert.True(live.Keeb.GameMode.AltF4);
            Assert.Contains("deck-keep", live.StreamDeck.Decks.Keys);
            Assert.Equal(7, live.Panel.DashboardLayout?.LayoutSchemaVersion);
        }
        finally
        {
            if (!string.IsNullOrEmpty(originalActiveId) && pm.GetManifest().Profiles.Any(p => p.Id == originalActiveId))
            {
                pm.SwitchProfile(originalActiveId, "test-cleanup");
                pm.DeleteProfile(targetEntry.Id);
            }
        }
    }

    // R2-L5: Custom shader source and custom-effects listing are blocked in View, while built-in shaders stay accessible.
    [Fact]
    public async Task R2_L5_custom_shaders_are_blocked_in_support_view_while_builtin_allowed()
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);

        var listCtx = await SendSupportAsync("GET", "/lighting/custom-effects");
        Assert.Equal(StatusCodes.Status403Forbidden, listCtx.Response.StatusCode);

        var customShaderCtx = await SendSupportAsync("GET", "/lighting/shaders/custom:user-secret");
        Assert.Equal(StatusCodes.Status403Forbidden, customShaderCtx.Response.StatusCode);

        var builtinKey = ShaderLibrary.AllEffectKeys.First();
        var builtinCtx = await SendSupportAsync("GET", $"/lighting/shaders/{builtinKey}");
        Assert.Equal(StatusCodes.Status200OK, builtinCtx.Response.StatusCode);
    }

    // R2-L6: ServiceToken-gated display routes are marked Never (403, not 401) in support sessions.
    [Theory]
    [InlineData("GET", "/displays/assignments", null)]
    [InlineData("POST", "/displays/disp-1/panel", "{}")]
    [InlineData("DELETE", "/displays/disp-1/panel", null)]
    [InlineData("POST", "/displays/disp-1/rotation", "{\"orientation\":\"landscape\"}")]
    [InlineData("POST", "/displays/touch-routing", "{\"displayId\":\"disp-1\",\"state\":\"active\"}")]
    public async Task R2_L6_service_token_display_routes_return_403_in_support_lane(
        string method, string path, string? body)
    {
        _manager.ActivateViewOnly(TestPrincipal.SessionId);
        var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

        var ctx = await SendSupportAsync(method, path, body, epoch);

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    // R2-F1: PUT /profiles/sharing/categories blocks Never-class Device and Dashboard in support sessions
    // while allowing Change-class categories (Lighting) without applying device hardware.
    [Fact]
    public async Task R2_F1_profile_sharing_categories_blocks_never_class_and_allows_change_class()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        var pm = _factory.Services.GetRequiredService<ProfileManager>();

        var originalActiveId = pm.GetManifest().ActiveProfileId!;
        var originalPrimaryId = store.Load().PrimaryProfileId;
        var originalShared = new List<string>(store.Load().SharedCategories);
        var primaryEntry = pm.CreateProfile("R2SharePrimary-" + Guid.NewGuid().ToString("N")[..8]);
        var secondaryEntry = pm.CreateProfile("R2ShareSecondary-" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            store.Update(s =>
            {
                s.SharedCategories.Remove(ProfileSharing.Device);
                s.SharedCategories.Remove(ProfileSharing.Dashboard);
                s.SharedCategories.Remove(ProfileSharing.Lighting);
            });
            pm.SetPrimary(primaryEntry.Id);

            pm.SwitchProfile(primaryEntry.Id, "test-seed");
            store.Update(s =>
            {
                s.Lighting.GlobalBrightness = 0.25f;
                s.Keeb.RotaryLeft = "primary-rotary";
                s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 10 };
            });

            pm.SwitchProfile(secondaryEntry.Id, "test-seed");
            store.Update(s =>
            {
                s.Lighting.GlobalBrightness = 0.75f;
                s.Keeb.RotaryLeft = "secondary-rotary";
                s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 20 };
            });
            pm.SaveActiveProfile();

            _manager.ActivateViewOnly(TestPrincipal.SessionId);
            var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

            // Never-class categories (including mixed case / whitespace) must be rejected with 403.
            foreach (var payload in new[]
            {
                "{\"category\":\"device\",\"shared\":true}",
                "{\"category\":\"device\",\"shared\":false}",
                "{\"category\":\" Device \",\"shared\":true}",
                "{\"category\":\"dashboard\",\"shared\":true}",
                "{\"category\":\"dashboard\",\"shared\":false}",
            })
            {
                var denied = await SendSupportAsync("PUT", "/profiles/sharing/categories", payload, epoch);
                Assert.Equal(StatusCodes.Status403Forbidden, denied.Response.StatusCode);
            }

            // Secondary's Device and Dashboard data are untouched on disk and in live settings.
            var liveAfterDenied = store.Load();
            Assert.DoesNotContain(ProfileSharing.Device, liveAfterDenied.SharedCategories);
            Assert.DoesNotContain(ProfileSharing.Dashboard, liveAfterDenied.SharedCategories);
            Assert.Equal("secondary-rotary", liveAfterDenied.Keeb.RotaryLeft);
            Assert.Equal(20, liveAfterDenied.Panel.DashboardLayout?.LayoutSchemaVersion);

            var exportedSecondary = pm.ExportProfile(secondaryEntry.Id);
            Assert.NotNull(exportedSecondary);
            Assert.Equal("secondary-rotary", exportedSecondary!.Keeb.RotaryLeft);
            Assert.Equal(20, exportedSecondary.Panel.DashboardLayout?.LayoutSchemaVersion);

            // Change-class Lighting sharing succeeds without disturbing Device or Dashboard.
            var switchedFired = false;
            void Capture() => switchedFired = true;
            pm.OnProfileSwitched += Capture;
            HttpContext okCtx;
            try
            {
                okCtx = await SendSupportAsync(
                    "PUT",
                    "/profiles/sharing/categories",
                    "{\"category\":\"lighting\",\"shared\":true}",
                    epoch);
            }
            finally
            {
                pm.OnProfileSwitched -= Capture;
            }
            Assert.Equal(StatusCodes.Status200OK, okCtx.Response.StatusCode);
            Assert.True(switchedFired);
            Assert.Contains(ProfileSharing.Lighting, store.Load().SharedCategories);
            Assert.Equal(0.25f, store.Load().Lighting.GlobalBrightness);
            Assert.Equal("secondary-rotary", store.Load().Keeb.RotaryLeft);
        }
        finally
        {
            store.Update(s =>
            {
                s.SharedCategories = originalShared;
                s.PrimaryProfileId = !string.IsNullOrEmpty(originalPrimaryId)
                    && pm.GetManifest().Profiles.Any(p => p.Id == originalPrimaryId)
                    ? originalPrimaryId
                    : originalActiveId;
            });
            if (!string.IsNullOrEmpty(originalActiveId) && pm.GetManifest().Profiles.Any(p => p.Id == originalActiveId))
            {
                pm.SwitchProfile(originalActiveId, "test-cleanup");
                pm.DeleteProfile(primaryEntry.Id);
                pm.DeleteProfile(secondaryEntry.Id);
            }
            else
            {
                pm.SwitchProfile(secondaryEntry.Id, "test-cleanup");
                store.Update(s => s.PrimaryProfileId = secondaryEntry.Id);
                pm.DeleteProfile(primaryEntry.Id);
            }
        }
    }

    // R2-F2 (part 1): A normal-user save after a support switch persists Device and Dashboard categories.
    [Fact]
    public async Task R2_F2_normal_user_save_after_support_switch_persists_never_class_categories()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        var pm = _factory.Services.GetRequiredService<ProfileManager>();

        var originalActiveId = pm.GetManifest().ActiveProfileId!;
        var originalShared = new List<string>(store.Load().SharedCategories);
        var baseEntry = pm.CreateProfile("R2PersistBase-" + Guid.NewGuid().ToString("N")[..8]);
        var targetEntry = pm.CreateProfile("R2PersistTarget-" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            store.Update(s =>
            {
                s.SharedCategories.Remove(ProfileSharing.Device);
                s.SharedCategories.Remove(ProfileSharing.Dashboard);
            });

            pm.SwitchProfile(targetEntry.Id, "test-seed");
            store.Update(s =>
            {
                s.Keeb.RotaryLeft = "target-initial";
                s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 5 };
            });

            pm.SwitchProfile(baseEntry.Id, "test-seed");
            store.Update(s =>
            {
                s.Keeb.RotaryLeft = "base-initial";
                s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 1 };
            });

            // Perform a support switch to target.
            _manager.ActivateViewOnly(TestPrincipal.SessionId);
            var epoch = _manager.GrantWrite(TestPrincipal.SessionId);
            var switchCtx = await SendSupportAsync("POST", $"/profiles/{targetEntry.Id}/switch", "{}", epoch);
            Assert.Equal(StatusCodes.Status200OK, switchCtx.Response.StatusCode);

            // End support session; normal user edits Device and Dashboard and saves.
            _manager.ResetToOff();
            store.Update(s =>
            {
                s.Keeb.RotaryLeft = "user-updated-rotary";
                s.StreamDeck.Decks["user-deck"] = new PhysicalDeckSettings { Brightness = 55 };
                s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 42 };
                s.Ui.AutoKillConflictsAtStartup = true;
            });
            pm.SaveActiveProfile();

            // Switch away normally and back normally to prove the values were written to target's file on disk.
            pm.SwitchProfile(baseEntry.Id, "test-verify");
            pm.SwitchProfile(targetEntry.Id, "test-verify");

            var reloaded = store.Load();
            Assert.Equal("user-updated-rotary", reloaded.Keeb.RotaryLeft);
            Assert.Contains("user-deck", reloaded.StreamDeck.Decks.Keys);
            Assert.Equal(42, reloaded.Panel.DashboardLayout?.LayoutSchemaVersion);
            Assert.True(reloaded.Ui.AutoKillConflictsAtStartup);
        }
        finally
        {
            store.Update(s => s.SharedCategories = originalShared);
            if (!string.IsNullOrEmpty(originalActiveId) && pm.GetManifest().Profiles.Any(p => p.Id == originalActiveId))
            {
                pm.SwitchProfile(originalActiveId, "test-cleanup");
                pm.DeleteProfile(baseEntry.Id);
                pm.DeleteProfile(targetEntry.Id);
            }
        }
    }

    // R2-F2 (part 2): A profile switch running concurrently with a normal save never drops the normal save.
    [Fact]
    public async Task R2_F2_support_switch_during_concurrent_normal_save_does_not_drop_normal_save()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-support-race-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            using var store = new JsonConfigStore(Path.Combine(dir, "settings.json"));
            using var pm = new ProfileManager(store, autosave: false);
            pm.Initialize();

            store.Update(s =>
            {
                s.SharedCategories.Remove(ProfileSharing.Device);
                s.SharedCategories.Remove(ProfileSharing.Dashboard);
            });

            var profileA = pm.GetManifest().ActiveProfileId!;
            var profileB = pm.CreateProfile("RaceB").Id;
            pm.SwitchProfile(profileA, "test-seed");

            var switchCount = 0;
            pm.OnProfileSwitched += () => Interlocked.Increment(ref switchCount);

            const int rounds = 12;
            for (var i = 0; i < rounds; i++)
            {
                var target = pm.ActiveProfileId == profileA ? profileB : profileA;
                var expectedRotary = $"normal-rotary-{i}";
                var expectedLayoutVersion = 100 + i;

                store.Update(s =>
                {
                    s.Keeb.RotaryLeft = expectedRotary;
                    s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = expectedLayoutVersion };
                });

                using var barrier = new Barrier(2);
                var normalSaveTask = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    pm.SaveActiveProfile();
                });
                var switchTask = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    pm.SwitchProfile(target, "route");
                });

                await Task.WhenAll(normalSaveTask, switchTask);

                // Whichever order the lock was acquired, the profile saved by normalSaveTask
                // must hold expectedRotary and expectedLayoutVersion on disk.
                var savedA = pm.ExportProfile(profileA);
                var savedB = pm.ExportProfile(profileB);
                var persisted = (savedA?.Keeb.RotaryLeft == expectedRotary && savedA.Panel.DashboardLayout?.LayoutSchemaVersion == expectedLayoutVersion)
                    || (savedB?.Keeb.RotaryLeft == expectedRotary && savedB.Panel.DashboardLayout?.LayoutSchemaVersion == expectedLayoutVersion);
                Assert.True(persisted, $"Round {i}: normal save was dropped during concurrent switch.");
            }

            Assert.Equal(rounds, switchCount);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // End-to-end invariant: support switch to B, lighting edit, FlushIfDirty, Dispose, normal switch back to A
    // leaves both A's and B's saved Device and Dashboard sections on disk byte-identical to before.
    [Fact]
    public async Task Support_switch_lighting_edit_flush_dispose_and_switch_back_preserves_device_and_dashboard_byte_identically()
    {
        using var factory = new NexusAppFactory();
        var store = factory.Services.GetRequiredService<IConfigStore>();
        var pm = factory.Services.GetRequiredService<ProfileManager>();
        var manager = factory.Services.GetRequiredService<SupportSessionManager>();
        pm.Initialize();
        manager.ResetToOff();

        store.Update(s =>
        {
            s.SharedCategories.Remove(ProfileSharing.Device);
            s.SharedCategories.Remove(ProfileSharing.Dashboard);
            s.SharedCategories.Remove(ProfileSharing.Lighting);
        });

        var profileA = pm.CreateProfile("InvariantA").Id;
        var profileB = pm.CreateProfile("InvariantB").Id;

        // Seed profile B with distinct Device, Dashboard, and Lighting data.
        pm.SwitchProfile(profileB, "test-seed");
        store.Update(s =>
        {
            s.Lighting.GlobalBrightness = 0.40f;
            s.Keeb.RotaryLeft = "b-rotary-left";
            s.Keeb.GameMode.AltF4 = true;
            s.Keeb.FirmwareLighting.Brightness = 44;
            s.StreamDeck.Decks["deck-b"] = new PhysicalDeckSettings { Brightness = 22 };
            s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 222 };
            s.Ui.AutoKillConflictsAtStartup = true;
            s.Cooling.FanChannelOrder = new List<string> { "b-fan-1", "b-fan-2" };
            s.Cooling.PreferredCpuTempSensorId = "b-cpu-sensor";
        });
        pm.SaveActiveProfile();

        // Seed profile A with distinct Device, Dashboard, and Lighting data and leave A active.
        pm.SwitchProfile(profileA, "test-seed");
        store.Update(s =>
        {
            s.Lighting.GlobalBrightness = 0.85f;
            s.Keeb.RotaryLeft = "a-rotary-left";
            s.Keeb.GameMode.AltF4 = false;
            s.Keeb.FirmwareLighting.Brightness = 88;
            s.StreamDeck.Decks.Clear();
            s.StreamDeck.Decks["deck-a"] = new PhysicalDeckSettings { Brightness = 77 };
            s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 111 };
            s.Ui.AutoKillConflictsAtStartup = false;
            s.Cooling.FanChannelOrder = new List<string> { "a-fan-1" };
            s.Cooling.PreferredCpuTempSensorId = "a-cpu-sensor";
        });
        pm.SaveActiveProfile();

        var pathA = Path.Combine(factory.ConfigDir, $"profile-{profileA}.json");
        var pathB = Path.Combine(factory.ConfigDir, $"profile-{profileB}.json");
        var beforeA = ExtractDeviceAndDashboardBytes(pathA);
        var beforeB = ExtractDeviceAndDashboardBytes(pathB);

        // Support session: switch to B, edit lighting, FlushIfDirty, Dispose.
        manager.ActivateViewOnly(TestPrincipal.SessionId);
        var epoch = manager.GrantWrite(TestPrincipal.SessionId);

        var switchCtx = await SendSupportAsync(factory.Server, "POST", $"/profiles/{profileB}/switch", "{}", epoch);
        Assert.Equal(StatusCodes.Status200OK, switchCtx.Response.StatusCode);

        var lightCtx = await SendSupportAsync(
            factory.Server,
            "POST",
            "/lighting/global-brightness",
            "{\"value\":0.61}",
            epoch);
        Assert.Equal(StatusCodes.Status200OK, lightCtx.Response.StatusCode);

        pm.FlushIfDirty();
        pm.Dispose();

        // Verify disk files immediately after FlushIfDirty + Dispose.
        Assert.Equal(beforeA, ExtractDeviceAndDashboardBytes(pathA));
        Assert.Equal(beforeB, ExtractDeviceAndDashboardBytes(pathB));

        // Simulate restart and normal switch back to A.
        using var pmAfterRestart = new ProfileManager(store, autosave: false);
        pmAfterRestart.Initialize();
        Assert.Equal(profileB, pmAfterRestart.ActiveProfileId);
        Assert.Equal(0.61f, store.Load().Lighting.GlobalBrightness, 3);

        pmAfterRestart.SwitchProfile(profileA, "normal-switch-back");
        pmAfterRestart.SaveActiveProfile();

        // Both A's and B's saved Device and Dashboard sections on disk are byte-identical to before.
        Assert.Equal(beforeA, ExtractDeviceAndDashboardBytes(pathA));
        Assert.Equal(beforeB, ExtractDeviceAndDashboardBytes(pathB));
        Assert.Equal(0.85f, store.Load().Lighting.GlobalBrightness, 3);
    }

    // Table-driven write-side audit: no support session route can write Never-class content into any profile or live setting.
    [Theory]
    [InlineData("POST", "/profiles/{id}/reset", "{}")]
    [InlineData("POST", "/profiles/{id}/reset/device", "{}")]
    [InlineData("POST", "/profiles/{id}/reset/dashboard", "{}")]
    [InlineData("PUT", "/profiles/sharing/categories", "{\"category\":\"device\",\"shared\":true}")]
    [InlineData("PUT", "/profiles/sharing/categories", "{\"category\":\"dashboard\",\"shared\":true}")]
    [InlineData("DELETE", "/profiles/{id}", null)]
    [InlineData("POST", "/profiles/import", "{\"name\":\"Injected\",\"settings\":{}}")]
    [InlineData("POST", "/profiles/import/inspect", "{\"name\":\"Injected\",\"settings\":{}}")]
    [InlineData("PUT", "/profiles/{id}/assignment", "{\"userId\":\"S-1-5-21-1\",\"displayName\":\"Attacker\"}")]
    [InlineData("DELETE", "/profiles/{id}/assignment", null)]
    [InlineData("POST", "/preferences", "{\"ui\":{\"autoKillConflictsAtStartup\":true},\"panel\":{\"autoLaunch\":true},\"update\":{\"updateMode\":\"always\"}}")]
    [InlineData("POST", "/keeb/game-mode", "{\"altF4\":true,\"altTab\":true,\"shiftTab\":true,\"windowsKey\":true}")]
    [InlineData("POST", "/keeb/firmware/lighting", "{\"animationMode\":1,\"brightness\":100}")]
    [InlineData("POST", "/keeb/rotary", "{\"left\":\"volume\",\"right\":\"scroll\"}")]
    [InlineData("POST", "/keeb/macro/0", "{\"keys\":[]}")]
    [InlineData("POST", "/keeb/layer/0/key", "{\"keyIndex\":0,\"action\":\"macro\"}")]
    [InlineData("POST", "/keeb/layer/0/reset", "{}")]
    [InlineData("POST", "/deck/presets", "{\"name\":\"InjectedDeck\"}")]
    [InlineData("POST", "/dashboard/presets", "{\"name\":\"InjectedDash\"}")]
    [InlineData("POST", "/panel/devices", "{\"displayName\":\"InjectedPanel\"}")]
    [InlineData("POST", "/panel/devices/test-panel", "{\"layout\":{\"pages\":[]}}")]
    [InlineData("POST", "/panel/devices/test-panel/reset", "{}")]
    [InlineData("POST", "/conflicts/whitelist", "{\"appId\":\"evil\"}")]
    [InlineData("POST", "/system/power/shutdown", "{}")]
    [InlineData("POST", "/update/check", "{}")]
    public async Task Support_session_cannot_write_never_class_content_by_any_audited_route(
        string method, string pathTemplate, string? body)
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        var pm = _factory.Services.GetRequiredService<ProfileManager>();
        var originalActiveId = pm.GetManifest().ActiveProfileId;
        var createdEntry = string.IsNullOrEmpty(originalActiveId)
            ? pm.CreateProfile("AuditProfile-" + Guid.NewGuid().ToString("N")[..8])
            : null;
        var activeId = createdEntry?.Id ?? originalActiveId!;

        try
        {
            store.Update(s =>
            {
                s.Keeb.RotaryLeft = "audit-rotary";
                s.Keeb.GameMode.AltF4 = false;
                s.StreamDeck.Decks["audit-deck"] = new PhysicalDeckSettings { Brightness = 50 };
                s.Panel.DashboardLayout = new PanelLayoutDto { LayoutSchemaVersion = 33 };
                s.Ui.AutoKillConflictsAtStartup = false;
            });
            pm.SaveActiveProfile();

            var profilePath = Path.Combine(_factory.ConfigDir, $"profile-{activeId}.json");
            var beforeBytes = ExtractDeviceAndDashboardBytes(profilePath);

            _manager.ActivateViewOnly(TestPrincipal.SessionId);
            var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

            var path = pathTemplate.Replace("{id}", activeId, StringComparison.Ordinal);
            var ctx = await SendSupportAsync(method, path, body, epoch);

            Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);

            pm.SaveActiveProfile();
            Assert.Equal(beforeBytes, ExtractDeviceAndDashboardBytes(profilePath));

            var live = store.Load();
            Assert.Equal("audit-rotary", live.Keeb.RotaryLeft);
            Assert.False(live.Keeb.GameMode.AltF4);
            Assert.Contains("audit-deck", live.StreamDeck.Decks.Keys);
            Assert.Equal(33, live.Panel.DashboardLayout?.LayoutSchemaVersion);
            Assert.False(live.Ui.AutoKillConflictsAtStartup);
        }
        finally
        {
            if (createdEntry is not null && !string.IsNullOrEmpty(originalActiveId) && pm.GetManifest().Profiles.Any(p => p.Id == originalActiveId))
            {
                pm.SwitchProfile(originalActiveId, "test-cleanup");
                pm.DeleteProfile(createdEntry.Id);
            }
        }
    }

    private static byte[] ExtractDeviceAndDashboardBytes(string profileFilePath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(profileFilePath));
        var root = doc.RootElement;
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var prop in new[] { "streamDeck", "keeb", "monitoring", "overlay", "ui" })
            {
                if (root.TryGetProperty(prop, out var el))
                {
                    writer.WritePropertyName(prop);
                    el.WriteTo(writer);
                }
            }
            if (root.TryGetProperty("panel", out var panel))
            {
                writer.WritePropertyName("panelDashboard");
                writer.WriteStartObject();
                foreach (var pProp in new[] { "dashboardLayout", "dashboardPresets", "dashboardActivePresetId", "dashboardGaugeGradient" })
                {
                    if (panel.TryGetProperty(pProp, out var el))
                    {
                        writer.WritePropertyName(pProp);
                        el.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            if (root.TryGetProperty("cooling", out var cooling))
            {
                writer.WritePropertyName("coolingDashboard");
                writer.WriteStartObject();
                foreach (var cProp in new[] { "fanChannelOrder", "preferredCpuTempSensorId", "preferredGpuTempSensorId", "preferredGpuId" })
                {
                    if (cooling.TryGetProperty(cProp, out var el))
                    {
                        writer.WritePropertyName(cProp);
                        el.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    // R2-F3: 403 AssignedTo redaction exercised end-to-end through the real HTTP pipeline (SendSupportAsync).
    [Fact]
    public async Task R2_F3_profile_switch_403_assigned_to_redacts_owner_through_real_pipeline()
    {
        var fakeSource = new FakeSessionSource { Supported = true };
        fakeSource.SignIn(new SessionUser("S-1-5-21-999", "Bob", IsAdmin: false));

        using var assignedFactory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IActiveSessionUserSource>();
                services.AddSingleton<IActiveSessionUserSource>(fakeSource);
            }));

        var store = assignedFactory.Services.GetRequiredService<IConfigStore>();
        var pm = assignedFactory.Services.GetRequiredService<ProfileManager>();
        var manager = assignedFactory.Services.GetRequiredService<SupportSessionManager>();
        var tokens = assignedFactory.Services.GetRequiredService<TokenService>();
        manager.ResetToOff();

        var baseEntry = pm.CreateProfile("R2AssignedBase-" + Guid.NewGuid().ToString("N")[..8]);
        var targetEntry = pm.CreateProfile("R2AssignedTarget-" + Guid.NewGuid().ToString("N")[..8]);
        pm.SwitchProfile(baseEntry.Id, "test-seed");

        try
        {
            store.Update(s =>
            {
                s.ProfileAssignments = new List<ProfileAssignment>
                {
                    new()
                    {
                        ProfileId = targetEntry.Id,
                        UserId = "S-1-5-21-123456",
                        DisplayName = "Alice",
                    },
                };
            });

            manager.ActivateViewOnly(TestPrincipal.SessionId);
            var epoch = manager.GrantWrite(TestPrincipal.SessionId);

            // Support caller receives 403 with AssignedTo stripped (no SID or DisplayName leaked).
            var supportCtx = await SendSupportAsync(
                assignedFactory.Server,
                "POST",
                $"/profiles/{targetEntry.Id}/switch",
                "{}",
                epoch);
            Assert.Equal(StatusCodes.Status403Forbidden, supportCtx.Response.StatusCode);

            var supportBody = ReadResponseString(supportCtx);
            Assert.DoesNotContain("S-1-5-21-123456", supportBody, StringComparison.Ordinal);
            Assert.DoesNotContain("Alice", supportBody, StringComparison.Ordinal);
            using (var doc = JsonDocument.Parse(supportBody))
            {
                Assert.True(doc.RootElement.GetProperty("error").GetBoolean());
                Assert.Equal("profile_assigned_to_other", doc.RootElement.GetProperty("msg").GetString());
                if (doc.RootElement.TryGetProperty("assignedTo", out var assignedEl))
                {
                    Assert.Equal(JsonValueKind.Null, assignedEl.ValueKind);
                }
            }

            // Non-regression: normal desktop caller still receives AssignedTo owner metadata on 403.
            var normalCtx = await assignedFactory.Server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = $"/profiles/{targetEntry.Id}/switch";
                c.Request.Host = new HostString("localhost", 9400);
                c.Connection.RemoteIpAddress = IPAddress.Loopback;
                c.Request.Headers.Authorization = $"Bearer {tokens.Token}";
            });
            Assert.Equal(StatusCodes.Status403Forbidden, normalCtx.Response.StatusCode);
            using (var doc = JsonDocument.Parse(ReadResponseString(normalCtx)))
            {
                var assignedEl = doc.RootElement.GetProperty("assignedTo");
                Assert.Equal("S-1-5-21-123456", assignedEl.GetProperty("userId").GetString());
                Assert.Equal("Alice", assignedEl.GetProperty("displayName").GetString());
            }
        }
        finally
        {
            manager.ResetToOff();
            store.Update(s => s.ProfileAssignments = new List<ProfileAssignment>());
            pm.SwitchProfile(baseEntry.Id, "test-cleanup");
            pm.DeleteProfile(targetEntry.Id);
        }
    }

    private Task<HttpContext> SendSupportAsync(
        string method,
        string path,
        string? jsonBody = null,
        uint grantEpoch = 0,
        string? query = null,
        Action<HttpContext>? extraHeaders = null)
        => SendSupportAsync(_factory.Server, method, path, jsonBody, grantEpoch, query, extraHeaders);

    private static Task<HttpContext> SendSupportAsync(
        TestServer server,
        string method,
        string path,
        string? jsonBody = null,
        uint grantEpoch = 0,
        string? query = null,
        Action<HttpContext>? extraHeaders = null)
    {
        var principal = grantEpoch > 0 ? TestPrincipal with { GrantEpoch = grantEpoch } : TestPrincipal;
        return server.SendAsync(c =>
        {
            c.Request.Method = method;
            c.Request.Path = path;
            if (!string.IsNullOrEmpty(query))
                c.Request.QueryString = new QueryString(query);
            c.Request.Host = new HostString("localhost", 9400);
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
            if (jsonBody is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(jsonBody);
                var ms = new MemoryStream(bytes);
                c.Request.Body = ms;
                c.Features.Set<IRequestBodyPipeFeature>(new StreamBodyPipeFeature(ms));
                c.Features.Set<IHttpRequestBodyDetectionFeature>(new TestBodyDetectionFeature());
                c.Request.ContentType = "application/json";
                c.Request.ContentLength = bytes.Length;
            }
            extraHeaders?.Invoke(c);
            SupportSessionContext.AttachPrincipal(c, principal);
        });
    }

    private static byte[] ReadResponseBytes(HttpContext ctx)
    {
        if (ctx.Response.Body.CanSeek)
            ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        using var ms = new MemoryStream();
        ctx.Response.Body.CopyTo(ms);
        return ms.ToArray();
    }

    private static string ReadResponseString(HttpContext ctx)
        => Encoding.UTF8.GetString(ReadResponseBytes(ctx));

    private sealed class StreamBodyPipeFeature(Stream stream) : IRequestBodyPipeFeature
    {
        public PipeReader Reader { get; } = PipeReader.Create(stream);
    }

    private sealed class TestBodyDetectionFeature : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }
}
