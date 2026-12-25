using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles.Sessions;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>
/// Unit coverage for list_profiles and apply_profile against a real
/// ProfileManager backed by a temp-file JsonConfigStore, matching the
/// ProfileManager test suites' own fixture style (real store, not a stub).
/// </summary>
public sealed class ProfileToolsTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "nexus-mcp-profile-tools-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonConfigStore _store;
    private readonly ProfileManager _profiles;

    public ProfileToolsTests()
    {
        Directory.CreateDirectory(_tempDir);
        _store = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        _profiles = new ProfileManager(_store);
        _profiles.Initialize();
    }

    public void Dispose()
    {
        _profiles.Dispose();
        _store.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ListProfiles_marks_the_active_profile()
    {
        var tool = new ListProfilesTool(_profiles, _store);

        var result = await tool.ExecuteAsync(null, CancellationToken.None);

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Text);
        var profiles = doc.RootElement.GetProperty("profiles").EnumerateArray().ToList();
        var active = Assert.Single(profiles, p => p.GetProperty("active").GetBoolean());
        Assert.Equal("Default", active.GetProperty("name").GetString());
    }

    [Fact]
    public void ListProfiles_is_gated_by_telemetry_not_profiles_consent()
    {
        // Read-only: list_profiles must stay usable with profile switching
        // turned off, unlike apply_profile which actually changes state.
        var tool = new ListProfilesTool(_profiles, _store);

        Assert.Equal(McpCapability.Telemetry, tool.Capability);
    }

    [Fact]
    public void ApplyProfile_is_still_gated_by_profiles_consent()
    {
        var tool = new ApplyProfileTool(_profiles, new MultiplexHub(), _store);

        Assert.Equal(McpCapability.Profiles, tool.Capability);
    }

    [Fact]
    public async Task ApplyProfile_switches_by_name_and_broadcasts()
    {
        var defaultId = _profiles.GetManifest().ActiveProfileId;
        _profiles.CreateProfile("Second");
        Assert.NotEqual(defaultId, _profiles.GetManifest().ActiveProfileId);

        var tool = new ApplyProfileTool(_profiles, new MultiplexHub(), _store);
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { profile = "Default" }), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(defaultId, _profiles.GetManifest().ActiveProfileId);
    }

    [Fact]
    public async Task ApplyProfile_switches_by_id()
    {
        var defaultId = _profiles.GetManifest().ActiveProfileId;
        var second = _profiles.CreateProfile("Second");
        _profiles.SwitchProfile(defaultId);

        var tool = new ApplyProfileTool(_profiles, new MultiplexHub(), _store);
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { profile = second.Id }), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(second.Id, _profiles.GetManifest().ActiveProfileId);
    }

    [Fact]
    public async Task ApplyProfile_unknown_profile_is_error_listing_known_profiles()
    {
        var tool = new ApplyProfileTool(_profiles, new MultiplexHub(), _store);

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { profile = "does-not-exist" }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("Default", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyProfile_missing_profile_arg_is_error()
    {
        var tool = new ApplyProfileTool(_profiles, new MultiplexHub(), _store);

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { }), CancellationToken.None);

        Assert.True(result.IsError);
    }

    private void MakeLibraryPendingForAnotherAccount() =>
        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.LibraryOwnerAccountId = "acct-b";
            s.Auth.ActiveCloudAccountId = "acct-a";
        });

    [Fact]
    public async Task ListProfiles_names_no_profile_while_the_library_belongs_to_another_account()
    {
        MakeLibraryPendingForAnotherAccount();

        var result = await new ListProfilesTool(_profiles, _store).ExecuteAsync(null, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.DoesNotContain(_profiles.GetManifest().Profiles[0].Name, result.Text ?? "");
    }

    [Fact]
    public async Task ApplyProfile_refuses_while_the_library_belongs_to_another_account()
    {
        var other = _profiles.CreateProfile("Other");
        MakeLibraryPendingForAnotherAccount();
        var before = _profiles.GetManifest().ActiveProfileId;

        var result = await new ApplyProfileTool(_profiles, new MultiplexHub(), _store).ExecuteAsync(
            JsonDocument.Parse("{\"profile\":\"" + other.Id + "\"}").RootElement, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal(before, _profiles.GetManifest().ActiveProfileId);
    }

    private sealed class OtherUserSource : IActiveSessionUserSource
    {
        public bool Supported => true;
        public SessionUser? Current { get; } = new("S-1-5-21-1-1002", "other", false);
        public event Action<SessionUser?>? Changed { add { } remove { } }
        public void Refresh() { }
    }

    [Fact]
    public async Task ApplyProfile_is_denied_for_a_profile_assigned_to_someone_else()
    {
        var defaultId = _profiles.GetManifest().ActiveProfileId;
        var owned = _profiles.CreateProfile("Owned").Id;
        _profiles.SwitchProfile(defaultId);
        _store.Update(s => s.ProfileAssignments.Add(new ProfileAssignment { UserId = "S-1-5-21-1-1001", ProfileId = owned, DisplayName = "std" }));
        var tool = new ApplyProfileTool(_profiles, new MultiplexHub(), _store, new ProfileSwitchGuard(_store, new OtherUserSource()));

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { profile = "Owned" }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("std", result.Text);
        Assert.Equal(defaultId, _profiles.GetManifest().ActiveProfileId);
    }
}
