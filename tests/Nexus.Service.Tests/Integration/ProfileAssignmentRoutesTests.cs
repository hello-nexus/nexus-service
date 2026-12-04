using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles.Sessions;
using Nexus.Service.Tests.Profiles.Sessions;

namespace Nexus.Service.Tests.Integration;

/// <summary>Assignment routes over the real pipeline, with a fake console user and account directory swapped in for the platform ones.</summary>
public sealed class ProfileAssignmentRoutesTests : IDisposable
{
    private const string AdminSid = "S-1-5-21-1-1000";
    private const string StdSid = "S-1-5-21-1-1001";
    private const string OtherSid = "S-1-5-21-1-1002";

    private readonly NexusAppFactory _baseFactory = new();
    private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _factory;
    private readonly FakeSessionSource _source = new();
    private readonly FakeAccountDirectory _directory = new();

    public ProfileAssignmentRoutesTests(bool supported = true)
    {
        _source.Supported = supported;
        _directory.Accounts.Add(new AccountInfo(AdminSid, "PC\\admin", "admin", true));
        _directory.Accounts.Add(new AccountInfo(StdSid, "PC\\std", "std", false));
        _directory.Accounts.Add(new AccountInfo(OtherSid, "PC\\other", "other", false));
        _factory = _baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IActiveSessionUserSource>();
            s.RemoveAll<IAccountDirectory>();
            s.AddSingleton<IActiveSessionUserSource>(_source);
            s.AddSingleton<IAccountDirectory>(_directory);
        }));
        _factory.Services.GetRequiredService<ProfileManager>().Initialize();
    }

    public void Dispose()
    {
        _factory.Dispose();
        _baseFactory.Dispose();
    }

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    private ProfileManager Profiles => _factory.Services.GetRequiredService<ProfileManager>();

    private static async Task<JsonElement> Json(HttpResponseMessage res) => await res.Content.ReadFromJsonAsync<JsonElement>();

    private string FirstProfile() => Profiles.GetManifest().Profiles[0].Id;

    [Fact]
    public async Task Profiles_list_carries_assignments_and_the_session()
    {
        _source.SignIn(FakeSessionSource.Std());
        var second = Profiles.CreateProfile("Second").Id;
        _factory.Services.GetRequiredService<IConfigStore>().Update(s =>
            s.ProfileAssignments.Add(new ProfileAssignment { UserId = StdSid, ProfileId = second, DisplayName = "std" }));

        var body = await Json(await Client().GetAsync("/profiles"));

        var a = body.GetProperty("assignments").EnumerateArray().Single();
        Assert.Equal(second, a.GetProperty("profileId").GetString());
        Assert.Equal(StdSid, a.GetProperty("userId").GetString());
        Assert.Equal("std", a.GetProperty("displayName").GetString());
        Assert.True(a.GetProperty("accountAvailable").GetBoolean());
        var session = body.GetProperty("session");
        Assert.True(session.GetProperty("supported").GetBoolean());
        Assert.Equal(StdSid, session.GetProperty("userId").GetString());
        Assert.False(session.GetProperty("isAdmin").GetBoolean());
        Assert.Equal(second, session.GetProperty("assignedProfileId").GetString());
    }

    [Fact]
    public async Task An_assignment_whose_login_no_longer_resolves_reports_the_cached_label()
    {
        _source.SignIn(FakeSessionSource.Admin());
        _factory.Services.GetRequiredService<IConfigStore>().Update(s =>
            s.ProfileAssignments.Add(new ProfileAssignment { UserId = "S-1-5-21-1-9999", ProfileId = FirstProfile(), DisplayName = "gone" }));

        var a = (await Json(await Client().GetAsync("/profiles"))).GetProperty("assignments").EnumerateArray().Single();

        Assert.False(a.GetProperty("accountAvailable").GetBoolean());
        Assert.Equal("gone", a.GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task Session_user_has_a_null_assigned_profile_when_the_login_has_none()
    {
        _source.SignIn(FakeSessionSource.Admin());

        var body = await Json(await Client().GetAsync("/session/user"));

        Assert.True(body.GetProperty("isAdmin").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("assignedProfileId").ValueKind);
    }

    [Fact]
    public async Task Accounts_lists_for_an_admin_and_is_refused_for_a_standard_user()
    {
        _source.SignIn(FakeSessionSource.Admin());
        var ok = await Client().GetAsync("/session/accounts");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var first = (await Json(ok)).GetProperty("accounts").EnumerateArray().First();
        Assert.Equal(AdminSid, first.GetProperty("userId").GetString());
        Assert.Equal("PC\\admin", first.GetProperty("name").GetString());
        Assert.Equal("admin", first.GetProperty("displayName").GetString());
        Assert.True(first.GetProperty("isAdmin").GetBoolean());

        _source.SignIn(FakeSessionSource.Std());
        var denied = await Client().GetAsync("/session/accounts");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("admin_required", (await Json(denied)).GetProperty("msg").GetString());
    }

    [Fact]
    public async Task Put_assigns_and_delete_clears_idempotently()
    {
        _source.SignIn(FakeSessionSource.Admin());
        var id = FirstProfile();

        var put = await Client().PutAsJsonAsync($"/profiles/{id}/assignment", new { userId = StdSid });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Single(_factory.Services.GetRequiredService<IConfigStore>().Load().ProfileAssignments);

        Assert.Equal(HttpStatusCode.OK, (await Client().DeleteAsync($"/profiles/{id}/assignment")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Client().DeleteAsync($"/profiles/{id}/assignment")).StatusCode);
        Assert.Empty(_factory.Services.GetRequiredService<IConfigStore>().Load().ProfileAssignments);
    }

    [Fact]
    public async Task Put_with_an_unknown_account_is_404_account_not_found_and_unknown_profile_is_404()
    {
        _source.SignIn(FakeSessionSource.Admin());

        var account = await Client().PutAsJsonAsync($"/profiles/{FirstProfile()}/assignment", new { userId = "S-1-5-21-1-4242" });
        Assert.Equal(HttpStatusCode.NotFound, account.StatusCode);
        Assert.Equal("account_not_found", (await Json(account)).GetProperty("msg").GetString());

        var profile = await Client().PutAsJsonAsync("/profiles/nope/assignment", new { userId = StdSid });
        Assert.Equal(HttpStatusCode.NotFound, profile.StatusCode);
    }

    [Fact]
    public async Task Put_for_a_login_that_holds_another_profile_is_409_with_the_holder()
    {
        _source.SignIn(FakeSessionSource.Admin());
        var first = FirstProfile();
        var second = Profiles.CreateProfile("Second").Id;
        await Client().PutAsJsonAsync($"/profiles/{first}/assignment", new { userId = StdSid });

        var res = await Client().PutAsJsonAsync($"/profiles/{second}/assignment", new { userId = StdSid });

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        var body = await Json(res);
        Assert.Equal("user_already_assigned", body.GetProperty("msg").GetString());
        Assert.Equal(first, body.GetProperty("profileId").GetString());
    }

    [Fact]
    public async Task Put_with_move_clears_the_old_assignment_atomically()
    {
        _source.SignIn(FakeSessionSource.Admin());
        var first = FirstProfile();
        var second = Profiles.CreateProfile("Second").Id;
        await Client().PutAsJsonAsync($"/profiles/{first}/assignment", new { userId = StdSid });

        var res = await Client().PutAsJsonAsync($"/profiles/{second}/assignment", new { userId = StdSid, move = true });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var only = _factory.Services.GetRequiredService<IConfigStore>().Load().ProfileAssignments.Single();
        Assert.Equal(second, only.ProfileId);
    }

    [Fact]
    public async Task Switch_to_an_assigned_profile_with_nobody_at_the_console_is_403()
    {
        var owned = Profiles.CreateProfile("Owned").Id;
        Profiles.SwitchProfile(FirstProfile());
        _factory.Services.GetRequiredService<IConfigStore>().Update(s =>
            s.ProfileAssignments.Add(new ProfileAssignment { UserId = StdSid, ProfileId = owned, DisplayName = "std" }));
        _source.SignIn(null);

        var res = await Client().PostAsync($"/profiles/{owned}/switch", null);

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal("profile_assigned_to_other", (await Json(res)).GetProperty("msg").GetString());
    }

    [Fact]
    public async Task Non_admin_cannot_edit_assignments()
    {
        _source.SignIn(FakeSessionSource.Std());
        var id = FirstProfile();

        var put = await Client().PutAsJsonAsync($"/profiles/{id}/assignment", new { userId = StdSid });
        var del = await Client().DeleteAsync($"/profiles/{id}/assignment");

        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.Equal("admin_required", (await Json(put)).GetProperty("msg").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, del.StatusCode);
    }

    [Fact]
    public async Task Switch_to_a_profile_assigned_to_someone_else_is_403_with_the_owner()
    {
        var first = FirstProfile();
        var owned = Profiles.CreateProfile("Owned").Id;
        Profiles.SwitchProfile(first);
        _factory.Services.GetRequiredService<IConfigStore>().Update(s =>
            s.ProfileAssignments.Add(new ProfileAssignment { UserId = StdSid, ProfileId = owned, DisplayName = "std" }));
        _source.SignIn(FakeSessionSource.Std(OtherSid));

        var res = await Client().PostAsync($"/profiles/{owned}/switch", null);

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        var body = await Json(res);
        Assert.True(body.GetProperty("error").GetBoolean());
        Assert.Equal("profile_assigned_to_other", body.GetProperty("msg").GetString());
        Assert.Equal(StdSid, body.GetProperty("assignedTo").GetProperty("userId").GetString());
        Assert.Equal("std", body.GetProperty("assignedTo").GetProperty("displayName").GetString());
        Assert.Equal(first, Profiles.GetManifest().ActiveProfileId);
    }

    [Fact]
    public async Task Admin_and_owner_switch_still_returns_switched_and_prefs()
    {
        var first = FirstProfile();
        var owned = Profiles.CreateProfile("Owned").Id;
        Profiles.SwitchProfile(first);
        _factory.Services.GetRequiredService<IConfigStore>().Update(s =>
            s.ProfileAssignments.Add(new ProfileAssignment { UserId = StdSid, ProfileId = owned, DisplayName = "std" }));

        _source.SignIn(FakeSessionSource.Admin());
        var body = await Json(await Client().PostAsync($"/profiles/{owned}/switch", null));

        Assert.Equal(owned, body.GetProperty("switched").GetString());
        Assert.Equal(JsonValueKind.Object, body.GetProperty("prefs").ValueKind);

        Profiles.SwitchProfile(first);
        _source.SignIn(FakeSessionSource.Std());
        var ownerRes = await Client().PostAsync($"/profiles/{owned}/switch", null);
        Assert.Equal(HttpStatusCode.OK, ownerRes.StatusCode);
    }

    [Fact]
    public async Task Switch_with_no_assignments_is_unchanged()
    {
        _source.SignIn(FakeSessionSource.Std());
        var res = await Client().PostAsync($"/profiles/{FirstProfile()}/switch", null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }
}

/// <summary>Platforms without a session source: assignment calls are 501 and switching is unaffected.</summary>
public sealed class ProfileAssignmentUnsupportedRoutesTests : IDisposable
{
    private readonly NexusAppFactory _factory = new();

    public ProfileAssignmentUnsupportedRoutesTests()
    {
        _factory.Services.GetRequiredService<ProfileManager>().Initialize();
    }

    public void Dispose() => _factory.Dispose();

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    [Fact]
    public async Task Assignment_and_account_calls_are_501_session_unsupported()
    {
        var id = _factory.Services.GetRequiredService<ProfileManager>().GetManifest().ActiveProfileId;
        var responses = new[]
        {
            await Client().GetAsync("/session/accounts"),
            await Client().PutAsJsonAsync($"/profiles/{id}/assignment", new { userId = "S-1" }),
            await Client().DeleteAsync($"/profiles/{id}/assignment"),
        };

        foreach (var res in responses)
        {
            Assert.Equal(HttpStatusCode.NotImplemented, res.StatusCode);
            Assert.Equal("session_unsupported", (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("msg").GetString());
        }
    }

    [Fact]
    public async Task Session_user_reports_unsupported_and_the_list_still_works()
    {
        var session = await Client().GetFromJsonAsync<JsonElement>("/session/user");
        Assert.False(session.GetProperty("supported").GetBoolean());

        var list = await Client().GetFromJsonAsync<JsonElement>("/profiles");
        Assert.False(list.GetProperty("session").GetProperty("supported").GetBoolean());
        Assert.Empty(list.GetProperty("assignments").EnumerateArray());
    }
}
