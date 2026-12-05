using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// NEX-740 over the real request pipeline: while the library belongs to an account other than
/// the active one, every /profiles route a client could use to list, switch, edit, export or
/// import local profiles refuses, and GET /profiles names none of them, so no client (dashboard,
/// phone panel, command palette) can show another account's profiles.
/// </summary>
public sealed class LibraryDecisionRoutesTests : IDisposable
{
    private readonly NexusAppFactory _factory = new();

    public LibraryDecisionRoutesTests()
    {
        _factory.Services.GetRequiredService<ProfileManager>().Initialize();
    }

    public void Dispose() => _factory.Dispose();

    private HttpClient AuthedClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    private void SetOwnerAndActive(string? owner, string? active) =>
        _factory.Services.GetRequiredService<IConfigStore>().Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.LibraryOwnerAccountId = owner;
            s.Auth.ActiveCloudAccountId = active;
        });

    [Fact]
    public async Task Listing_names_no_profile_and_reports_the_pending_account_while_the_library_is_another_accounts()
    {
        SetOwnerAndActive("acct-b", "acct-a");

        var list = await AuthedClient().GetFromJsonAsync<JsonElement>("/profiles");

        Assert.Equal(0, list.GetProperty("profiles").GetArrayLength());
        Assert.Equal("", list.GetProperty("activeId").GetString());
        Assert.Equal("acct-a", list.GetProperty("libraryDecisionAccountId").GetString());
    }

    [Fact]
    public async Task Every_route_that_could_change_or_reveal_a_local_profile_is_refused_while_pending()
    {
        var client = AuthedClient();
        var id = (await client.GetFromJsonAsync<JsonElement>("/profiles")).GetProperty("profiles")[0].GetProperty("id").GetString()!;
        SetOwnerAndActive("acct-b", "acct-a");

        var responses = new[]
        {
            await client.PostAsJsonAsync("/profiles/create", new { name = "New" }),
            await client.PostAsync($"/profiles/{id}/switch", null),
            await client.PostAsJsonAsync($"/profiles/{id}/rename", new { name = "Renamed" }),
            await client.DeleteAsync($"/profiles/{id}"),
            await client.GetAsync($"/profiles/{id}/export"),
            await client.PostAsync($"/profiles/{id}/reset", null),
            await client.GetAsync("/profiles/sharing"),
            await client.PutAsJsonAsync("/profiles/sharing/primary", new { profileId = id }),
            await client.PutAsJsonAsync("/profiles/sharing/categories", new { category = "lighting", shared = true }),
            await client.PostAsync($"/profiles/{id}/reset/lighting", null),
        };

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
    }

    public class CallRecorder : System.Reflection.DispatchProxy
    {
        public List<string> Calls { get; } = new();

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            return targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void) ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }

    [Fact]
    public async Task A_refused_reset_leaves_the_lighting_engine_running()
    {
        var lighting = System.Reflection.DispatchProxy.Create<Nexus.Service.Lighting.ILightingProvider, CallRecorder>();
        using var factory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddSingleton(lighting)));
        factory.Services.GetRequiredService<ProfileManager>().Initialize();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<TokenService>().Token);
        var id = (await client.GetFromJsonAsync<JsonElement>("/profiles")).GetProperty("activeId").GetString()!;
        factory.Services.GetRequiredService<IConfigStore>().Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.LibraryOwnerAccountId = "acct-b";
            s.Auth.ActiveCloudAccountId = "acct-a";
        });

        var whole = await client.PostAsync($"/profiles/{id}/reset", null);
        var category = await client.PostAsync($"/profiles/{id}/reset/lighting", null);

        Assert.Equal(HttpStatusCode.Conflict, whole.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, category.StatusCode);
        Assert.DoesNotContain("StopAll", ((CallRecorder)(object)lighting).Calls);
    }

    [Fact]
    public async Task A_stuck_restore_answers_library_restore_pending_while_nothing_is_pending()
    {
        var client = AuthedClient();
        var id = (await client.GetFromJsonAsync<JsonElement>("/profiles")).GetProperty("profiles")[0].GetProperty("id").GetString()!;
        _factory.Services.GetRequiredService<ProfileManager>().BeginHold("acct-gone");

        var res = await client.PostAsJsonAsync("/profiles/create", new { name = "New" });

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal("library_restore_pending", (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("msg").GetString());
        Assert.NotNull(id);
    }

    [Fact]
    public async Task A_single_account_user_sees_the_same_routes_and_tools_as_before()
    {
        var client = AuthedClient();
        SetOwnerAndActive("acct-a", "acct-a");

        var list = await client.GetFromJsonAsync<JsonElement>("/profiles");
        var id = list.GetProperty("profiles")[0].GetProperty("id").GetString()!;
        var appRead = await client.GetAsync("/apps-api/data/some.app/key");
        var appWrite = await client.PutAsJsonAsync("/apps-api/data/some.app/key", new { data = new { a = 1 } });
        var sharing = await client.GetAsync("/profiles/sharing");
        var export = await client.GetAsync($"/profiles/{id}/export");
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        var tool = new Nexus.Service.Mcp.Tools.ListProfilesTool(_factory.Services.GetRequiredService<ProfileManager>(), store);
        var mcp = await tool.ExecuteAsync(null, CancellationToken.None);

        Assert.Equal("acct-a", list.GetProperty("forAccountId").GetString());
        Assert.Equal(JsonValueKind.Null, list.GetProperty("libraryDecisionAccountId").ValueKind);
        Assert.NotEqual(HttpStatusCode.Conflict, appRead.StatusCode);
        Assert.NotEqual(HttpStatusCode.Conflict, appWrite.StatusCode);
        Assert.Equal(HttpStatusCode.OK, sharing.StatusCode);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.False(mcp.IsError);
        Assert.Null(_factory.Services.GetRequiredService<ProfileManager>().HeldFor);
        Assert.Null(store.Load().Auth!.LibraryHeldFor);
    }

    [Fact]
    public async Task Listing_says_the_restore_is_pending_only_while_a_swap_has_not_finished()
    {
        var client = AuthedClient();
        var store = _factory.Services.GetRequiredService<IConfigStore>();

        var normal = await client.GetFromJsonAsync<JsonElement>("/profiles");
        store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.LibrarySwapPending = ProfileManager.StagingDirName;
        });
        var stuck = await client.GetFromJsonAsync<JsonElement>("/profiles");
        store.Update(s => s.Auth!.LibrarySwapPending = null);
        var after = await client.GetFromJsonAsync<JsonElement>("/profiles");

        Assert.False(normal.GetProperty("libraryRestorePending").GetBoolean());
        Assert.True(stuck.GetProperty("libraryRestorePending").GetBoolean());
        Assert.Equal(0, stuck.GetProperty("profiles").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, stuck.GetProperty("libraryDecisionAccountId").ValueKind);
        Assert.False(after.GetProperty("libraryRestorePending").GetBoolean());
        Assert.True(after.GetProperty("profiles").GetArrayLength() > 0);
    }

    [Fact]
    public async Task A_hidden_library_lists_no_assignment_naming_its_profiles()
    {
        var client = AuthedClient();
        var id = (await client.GetFromJsonAsync<JsonElement>("/profiles")).GetProperty("profiles")[0].GetProperty("id").GetString()!;
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        store.Update(s => s.ProfileAssignments.Add(new ProfileAssignment { UserId = "S-1-5-21-1-1001", ProfileId = id, DisplayName = "std" }));
        var visible = await client.GetFromJsonAsync<JsonElement>("/profiles");
        SetOwnerAndActive("acct-b", "acct-a");

        var hidden = await client.GetFromJsonAsync<JsonElement>("/profiles");

        Assert.Equal(1, visible.GetProperty("assignments").GetArrayLength());
        Assert.False(hidden.TryGetProperty("assignments", out var a) && a.ValueKind == JsonValueKind.Array && a.GetArrayLength() > 0);
        Assert.Equal(0, hidden.GetProperty("profiles").GetArrayLength());
        Assert.DoesNotContain(id, hidden.ToString());
    }

    private sealed class OtherUserSource : Nexus.Service.Profiles.Sessions.IActiveSessionUserSource
    {
        public bool Supported => true;
        public Nexus.Service.Profiles.Sessions.SessionUser? Current { get; } = new("S-1-5-21-1-1002", "other", false);
        public event Action<Nexus.Service.Profiles.Sessions.SessionUser?>? Changed { add { } remove { } }
        public void Refresh() { }
    }

    [Fact]
    public async Task A_switch_to_an_assigned_profile_names_no_owner_while_the_library_is_hidden()
    {
        using var factory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddSingleton<Nexus.Service.Profiles.Sessions.IActiveSessionUserSource>(new OtherUserSource())));
        factory.Services.GetRequiredService<ProfileManager>().Initialize();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<TokenService>().Token);
        var store = factory.Services.GetRequiredService<IConfigStore>();
        var other = factory.Services.GetRequiredService<ProfileManager>().CreateProfile("Owned").Id;
        store.Update(s => s.ProfileAssignments.Add(new ProfileAssignment { UserId = "S-1-5-21-1-1001", ProfileId = other, DisplayName = "std-owner" }));
        var visible = await client.PostAsync($"/profiles/{other}/switch", null);
        store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.LibraryOwnerAccountId = "acct-b";
            s.Auth.ActiveCloudAccountId = "acct-a";
        });

        var hidden = await client.PostAsync($"/profiles/{other}/switch", null);

        Assert.Equal(HttpStatusCode.Forbidden, visible.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, hidden.StatusCode);
        Assert.DoesNotContain("std-owner", await hidden.Content.ReadAsStringAsync());
        Assert.DoesNotContain("S-1-5-21-1-1001", await hidden.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_library_is_listed_again_once_the_active_account_owns_it()
    {
        var client = AuthedClient();
        SetOwnerAndActive("acct-b", "acct-a");
        SetOwnerAndActive("acct-a", "acct-a");

        var list = await client.GetFromJsonAsync<JsonElement>("/profiles");

        Assert.True(list.GetProperty("profiles").GetArrayLength() > 0);
        Assert.Equal(JsonValueKind.Null, list.GetProperty("libraryDecisionAccountId").ValueKind);
    }

    [Fact]
    public async Task A_signed_out_machine_still_lists_the_library_it_holds()
    {
        SetOwnerAndActive("acct-b", null);

        var list = await AuthedClient().GetFromJsonAsync<JsonElement>("/profiles");

        Assert.True(list.GetProperty("profiles").GetArrayLength() > 0);
    }

    [Fact]
    public async Task App_data_writes_are_refused_while_pending_but_preferences_still_save()
    {
        var client = AuthedClient();
        SetOwnerAndActive("acct-b", "acct-a");

        var read = await client.GetAsync("/preferences");
        var write = await client.PostAsJsonAsync("/preferences", new { theme = new { accentColor = "#ff0000" } });
        var appWrite = await client.PutAsJsonAsync("/apps-api/data/some.app/key", new { data = new { a = 1 } });

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(HttpStatusCode.OK, write.StatusCode);
        Assert.Equal("#ff0000", (await client.GetFromJsonAsync<JsonElement>("/preferences")).GetProperty("theme").GetProperty("accentColor").GetString());
        Assert.Equal(HttpStatusCode.Conflict, appWrite.StatusCode);
    }

    [Fact]
    public async Task Back_up_and_cloud_import_are_refused_over_http_while_pending()
    {
        var client = AuthedClient();
        SetOwnerAndActive("acct-b", "acct-a");

        var backUp = await client.PostAsJsonAsync("/cloud/sync/now", new { });
        var import = await client.PostAsJsonAsync("/cloud/profiles/import", new { installId = "i", profileId = "p" });

        Assert.Equal(HttpStatusCode.Conflict, backUp.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, import.StatusCode);
    }

    [Fact]
    public async Task The_decision_route_refuses_a_panel_session_a_missing_account_and_a_mismatched_account()
    {
        SetOwnerAndActive("acct-b", "acct-a");

        var fromPanel = await TestPhoneSession.CreateClient(_factory).PostAsJsonAsync("/cloud/sync/library-decision", new { keep = true, accountId = "acct-a" });
        var missing = await AuthedClient().PostAsJsonAsync("/cloud/sync/library-decision", new { keep = true });
        var mismatched = await AuthedClient().PostAsJsonAsync("/cloud/sync/library-decision", new { keep = true, accountId = "acct-someone-else" });

        Assert.False(fromPanel.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, mismatched.StatusCode);
        Assert.Equal("acct-b", _factory.Services.GetRequiredService<IConfigStore>().Load().Auth!.LibraryOwnerAccountId);
    }

    [Fact]
    public async Task The_decision_route_keeps_the_library_for_the_account_it_was_asked_for()
    {
        SetOwnerAndActive("acct-b", "acct-a");

        var res = await AuthedClient().PostAsJsonAsync("/cloud/sync/library-decision", new { keep = true, accountId = "acct-a" });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("acct-a", _factory.Services.GetRequiredService<IConfigStore>().Load().Auth!.LibraryOwnerAccountId);
    }

    [Fact]
    public async Task Mcp_tools_that_touch_machine_data_still_run_while_pending()
    {
        SetOwnerAndActive("acct-b", "acct-a");
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        var tool = new WriteTool();
        var registry = new Nexus.Service.Mcp.McpToolRegistry(new Nexus.Service.Mcp.IMcpTool[] { tool }, store, new Nexus.Service.Mcp.LoggingMcpAuditSink());

        var result = await registry.CallAsync(tool, null, CancellationToken.None);

        Assert.False(result.IsError);
        Assert.True(tool.Ran);
    }

    [Fact]
    public async Task The_keep_answer_makes_open_widgets_reread_their_app_data()
    {
        SetOwnerAndActive("acct-b", "acct-a");
        var resets = 0;
        _factory.Services.GetRequiredService<Nexus.Service.Widgets.AppDataStore>().ResetRequested += _ => Interlocked.Increment(ref resets);

        var res = await AuthedClient().PostAsJsonAsync("/cloud/sync/library-decision", new { keep = true, accountId = "acct-a" });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(Volatile.Read(ref resets) > 0);
    }

    [Fact]
    public async Task Profile_create_delete_and_switch_answer_409_when_only_the_manager_still_holds()
    {
        var client = AuthedClient();
        var id = (await client.GetFromJsonAsync<JsonElement>("/profiles")).GetProperty("profiles")[0].GetProperty("id").GetString()!;
        // The store is not pending (the middleware lets the call through) but the manager's hold is still set: the race the manager guards.
        _factory.Services.GetRequiredService<ProfileManager>().BeginHold("acct-held");

        var responses = new[]
        {
            await client.PostAsJsonAsync("/profiles/create", new { name = "New" }),
            await client.DeleteAsync($"/profiles/{id}"),
            await client.PostAsync($"/profiles/{id}/switch", null),
        };

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
    }

    private sealed class WriteTool : Nexus.Service.Mcp.IMcpTool
    {
        public bool Ran { get; private set; }
        public string Name => "write_something";
        public string Title => "Write";
        public string Description => "writes";
        public Nexus.Service.Mcp.McpCapability Capability => Nexus.Service.Mcp.McpCapability.Telemetry;
        public bool ReadOnly => false;
        public string InputSchemaJson => "{\"type\":\"object\"}";
        public Task<Nexus.Service.Mcp.McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
        {
            Ran = true;
            return Task.FromResult(Nexus.Service.Mcp.McpToolExecutionResult.Ok("ok"));
        }
    }
}
