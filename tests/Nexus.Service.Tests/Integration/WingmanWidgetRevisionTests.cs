#if WINGMAN
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Sockets;
using Nexus.Service.Tests.Widgets.Wingman;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;

namespace Nexus.Service.Tests.Integration;

public sealed class WingmanWidgetRevisionTests
{
    [Fact]
    public async Task Only_the_listed_revision_is_served_and_delete_undo_is_bound_to_it()
    {
        using var app = new NexusAppFactory();
        var root = Path.Combine(app.ConfigDir, "test-widgets");
        using var factory = app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AppRegistry>();
            services.AddSingleton(new AppRegistry(() => [new AppInstallPaths.Root(root, AppInstallPaths.Source.Wingman)]));
            services.RemoveAll<WingmanWidgetStore>();
            services.AddSingleton(sp => new WingmanWidgetStore(sp.GetRequiredService<AppRegistry>(),
                sp.GetRequiredService<WingmanWidgetApprovals>(), new WingmanWidgetErrors(), sp.GetRequiredService<MultiplexHub>(),
                rootOverride: () => root, placer: sp.GetRequiredService<WingmanWidgetPlacer>()));
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<TokenService>().Token);
        var store = factory.Services.GetRequiredService<WingmanWidgetStore>();
        var id = store.Create(null, WingmanWidgetValidatorTests.Good()).Id!;
        var listed = await client.GetFromJsonAsync<JsonElement>($"/apps-api/installed/{id}");
        var first = listed.GetProperty("contentHash").GetString();
        Assert.False(string.IsNullOrEmpty(first));
        var widget = $"/wingman/widgets/{id}";
        var code = "/apps-api/code/" + factory.Services.GetRequiredService<AppCodeSessionService>().Create(id) + "/widget.mjs?revision=";
        Assert.Equal(WingmanWidgetValidatorTests.GoodCode, await client.GetStringAsync(code + first));
        Assert.True(store.Update(id, new WingmanWidgetSpec { Code = WingmanWidgetValidatorTests.GoodCode + "// edit" }).Ok);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(code + first)).StatusCode);
        var row = (await client.GetFromJsonAsync<JsonElement>("/wingman/widgets")).GetProperty("widgets")[0];
        Assert.True(row.GetProperty("canUndo").GetBoolean());
        var edited = row.GetProperty("revision").GetString();
        Assert.NotEqual(first, edited);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(widget + "/working?revision=" + first, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync(widget + "/working?revision=" + edited, null)).StatusCode);
        Assert.True(WingmanWidgetRevisions.Verified(store.Entries().Single()));
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync(widget + "?revision=" + first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync(widget + "?revision=" + edited)).StatusCode);
        var deleted = (await client.GetFromJsonAsync<JsonElement>("/wingman/widgets")).GetProperty("lastDeleted");
        Assert.Equal(edited, deleted.GetProperty("revision").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(widget + "/undo?revision=" + first, null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(widget + "/undo?revision=" + edited, null)).StatusCode);
        var back = store.Entries().Single();
        Assert.NotEqual(edited, back.ContentHash);
        Assert.EndsWith("// edit", await client.GetStringAsync(code + back.ContentHash));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(widget + "/undo?revision=" + back.ContentHash, null)).StatusCode);
        Assert.Equal(WingmanWidgetValidatorTests.GoodCode, store.ReadCode(store.Entries().Single()));
    }
}
#endif
