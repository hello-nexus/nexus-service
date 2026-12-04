using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Persistence;
using Nexus.Service.Tests.Integration;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>Applies a preset through the real host container, so the shared layout-preset activation runs with its real collaborators.</summary>
public sealed class LightingPresetActionsTests : IDisposable
{
    private readonly StubDeviceHostFactory _factory = new();

    public LightingPresetActionsTests() => _ = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Apply_preset_activates_it_through_the_shared_activation()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        store.Update(s =>
        {
            s.Lighting.LayoutPresets.Clear();
            s.Lighting.LayoutPresets.Add(new LayoutPreset { Id = "gaming", Name = "Gaming" });
            s.Lighting.LayoutPresets.Add(new LayoutPreset { Id = "desk", Name = "Desk" });
            s.Lighting.ActiveLayoutPresetId = "desk";
        });
        var registry = _factory.Services.GetRequiredService<AppActionRegistry>();

        var result = await Call(registry, _factory.Services, "lighting.applyPreset", "{\"id\":\"gaming\"}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("gaming", store.Load().Lighting.ActiveLayoutPresetId);
    }
}
