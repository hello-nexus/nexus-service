using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;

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

    // R2-H2: POST /profiles/{id}/switch stays Change, redacts Prefs & AssignedTo, and never applies Never-class settings.
    [Fact]
    public async Task R2_H2_profile_switch_redacts_response_and_skips_never_class_settings()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        var pm = _factory.Services.GetRequiredService<ProfileManager>();

        var originalActiveId = pm.GetManifest().ActiveProfileId;
        var baseEntry = pm.CreateProfile("R2SwitchBase-" + Guid.NewGuid().ToString("N")[..8]);
        var targetEntry = pm.CreateProfile("R2SwitchTarget-" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            // Ensure device and dashboard are per-profile so a normal switch would copy them.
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

            // Now switch via real pipeline as a support session with write grant.
            _manager.ActivateViewOnly(TestPrincipal.SessionId);
            var epoch = _manager.GrantWrite(TestPrincipal.SessionId);

            var ctx = await SendSupportAsync("POST", $"/profiles/{targetEntry.Id}/switch", "{}", epoch);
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

            // Change-class Lighting WAS switched, while Never-class Device/Dashboard were NOT applied.
            var live = store.Load();
            Assert.Equal(0.42f, live.Lighting.GlobalBrightness);
            Assert.False(live.Keeb.GameMode.AltF4);
            Assert.Equal("orig-rotary", live.Keeb.RotaryLeft);
            Assert.DoesNotContain("deck-secret", live.StreamDeck.Decks.Keys);
            Assert.Contains("deck-orig", live.StreamDeck.Decks.Keys);
            Assert.Equal(1, live.Panel.DashboardLayout?.LayoutSchemaVersion);
            Assert.False(live.Ui.AutoKillConflictsAtStartup);
            Assert.True(pm.LastSwitchSkippedNeverClass);

            // Also verify SupportResponseRedactor strips OS user SID and DisplayName on 403 AssignedTo.
            var supportHttpCtx = new DefaultHttpContext();
            SupportSessionContext.AttachPrincipal(supportHttpCtx, TestPrincipal);
            var redacted403 = SupportResponseRedactor.Redact(supportHttpCtx, new ProfileAssignedToOtherResponse
            {
                Error = true,
                Msg = "profile_assigned_to_other",
                AssignedTo = new AssignedToDto { UserId = "S-1-5-21-123456", DisplayName = "Alice" },
            });
            Assert.Null(redacted403.AssignedTo);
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

    // R2-M4: Profile reset rejects Never-class categories (device/dashboard) and excludes them from full reset.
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

            // Direct reset of device or dashboard is forbidden (403).
            var deviceResetCtx = await SendSupportAsync("POST", $"/profiles/{targetEntry.Id}/reset/device", "{}", epoch);
            Assert.Equal(StatusCodes.Status403Forbidden, deviceResetCtx.Response.StatusCode);

            var dashboardResetCtx = await SendSupportAsync("POST", $"/profiles/{targetEntry.Id}/reset/dashboard", "{}", epoch);
            Assert.Equal(StatusCodes.Status403Forbidden, dashboardResetCtx.Response.StatusCode);

            // Full profile reset succeeds for Change categories (Lighting) while preserving Device and Dashboard.
            var fullResetCtx = await SendSupportAsync("POST", $"/profiles/{targetEntry.Id}/reset", "{}", epoch);
            Assert.Equal(StatusCodes.Status200OK, fullResetCtx.Response.StatusCode);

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

    private Task<HttpContext> SendSupportAsync(
        string method,
        string path,
        string? jsonBody = null,
        uint grantEpoch = 0,
        string? query = null,
        Action<HttpContext>? extraHeaders = null)
    {
        var principal = grantEpoch > 0 ? TestPrincipal with { GrantEpoch = grantEpoch } : TestPrincipal;
        return _factory.Server.SendAsync(c =>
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
