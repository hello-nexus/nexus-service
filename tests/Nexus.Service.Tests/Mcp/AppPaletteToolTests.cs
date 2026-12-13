using System;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Nexus.Service.Activity;
using Nexus.Service.Games;
using Nexus.Service.Lighting;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Wingman;
using SkiaSharp;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

public sealed class AppPaletteToolTests
{
    private sealed class FakeArt(byte[] icon) : IGameArtResolver
    {
        public Task<GameArt> ResolveAsync(string gameKey, CancellationToken ct) => Task.FromResult(GameArt.None);
        public GameArt ResolveIcon(string gameKey) => icon.Length == 0 ? GameArt.None : new GameArt("", icon);
    }

    private sealed class FakeIcons(byte[]? icon) : IProcessIconProvider
    {
        public string? AskedFor { get; private set; }
        public byte[]? GetIcon(string exePath)
        {
            AskedFor = exePath;
            return icon;
        }
    }

    private static byte[] RedIcon()
    {
        using var bitmap = new SKBitmap(16, 16);
        bitmap.Erase(new SKColor(230, 30, 30));
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static AppTargetResolver Running(string name, string path) =>
        new(null, () => new[] { name }, _ => path);

    private static JsonElement Args(string key, string value) =>
        JsonSerializer.SerializeToElement(new System.Collections.Generic.Dictionary<string, string> { [key] = value });

    [Fact]
    public async Task A_running_process_reads_its_icon_and_returns_colors_and_looks()
    {
        var icons = new FakeIcons(RedIcon());
        var tool = new GetAppPaletteTool(Running("Game", "/games/Game.exe"), new FakeArt(Array.Empty<byte>()), icons);

        var result = await tool.ExecuteAsync(Args("process", "Game"), CancellationToken.None);

        Assert.False(result.IsError, result.Text);
        Assert.Equal("/games/Game.exe", icons.AskedFor);
        using var doc = JsonDocument.Parse(result.Text);
        var colors = doc.RootElement.GetProperty("colors");
        Assert.Equal("#e61e1e", colors[0].GetProperty("hex").GetString());
        Assert.Equal("gradientlinear", doc.RootElement.GetProperty("looks")[0].GetProperty("effect").GetString());
    }

    [Fact]
    public async Task No_icon_is_a_clear_error()
    {
        var tool = new GetAppPaletteTool(Running("Game", "/games/Game.exe"), new FakeArt(Array.Empty<byte>()), new FakeIcons(Array.Empty<byte>()));

        var result = await tool.ExecuteAsync(Args("process", "Game"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("No icon found", result.Text);
    }

    [Fact]
    public async Task An_unknown_app_is_an_error_and_no_args_is_an_error()
    {
        var tool = new GetAppPaletteTool(Running("Game", "/g.exe"), new FakeArt(Array.Empty<byte>()), new FakeIcons(null));

        Assert.True((await tool.ExecuteAsync(Args("process", "Other"), CancellationToken.None)).IsError);
        Assert.True((await tool.ExecuteAsync(null, CancellationToken.None)).IsError);
    }

    [Fact]
    public void Wingman_advertises_both_tools_under_the_lighting_capability_and_the_prompt_names_them()
    {
        Assert.Contains("get_app_palette", WingmanToolScope.Names);
        Assert.Contains("create_app_lighting_preset", WingmanToolScope.Names);
        Assert.Contains("get_app_palette", WingmanPrompt.System);
        Assert.Contains("create_app_lighting_preset", WingmanPrompt.System);
        Assert.True(WingmanPrompt.System.Length <= WingmanPrompt.MaxSystemPromptChars, $"{WingmanPrompt.System.Length} chars");
    }
}
