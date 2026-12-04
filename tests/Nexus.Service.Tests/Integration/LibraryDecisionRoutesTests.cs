using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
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
        };

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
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
}
