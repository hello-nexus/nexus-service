using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Widgets;
using Xunit;

namespace Nexus.Service.Tests.Widgets.AppActions;

internal static class AppActionTestSupport
{
    public static async Task<JsonElement?> Call(AppActionRegistry registry, IServiceProvider services, string action, string? argsJson = null)
    {
        Assert.True(registry.TryGet(action, out var handler));
        Dictionary<string, JsonElement>? args = null;
        if (argsJson is not null)
        {
            args = new Dictionary<string, JsonElement>();
            foreach (var p in JsonDocument.Parse(argsJson).RootElement.EnumerateObject())
            {
                args[p.Name] = p.Value.Clone();
            }
        }
        return await handler(services, args, CancellationToken.None);
    }
}
