using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Models.Clipboard;
using Nexus.Service.Platform.Clipboard.History;
using Nexus.Service.Routes;
using Xunit;

namespace Nexus.Service.Tests.Clipboard;

public sealed class ClipboardHistoryRoutesTests
{
    private static async Task<(int Status, JsonElement Body)> Run(IResult result)
    {
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        ctx.Response.Body = new MemoryStream();
        await result.ExecuteAsync(ctx);
        var json = Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
        return (ctx.Response.StatusCode, JsonDocument.Parse(json).RootElement.Clone());
    }

    private static async Task<(LocalClipboardHistory History, FakeClipboardSurface Surface)> Seeded()
    {
        var surface = new FakeClipboardSurface();
        var history = new LocalClipboardHistory(
            surface,
            new ClipboardHistoryStore(clock: () => new DateTimeOffset(2026, 3, 4, 5, 6, 7, 89, TimeSpan.Zero)),
            pathExists: p => p == "/data/a.txt");
        history.Start();
        surface.CopyExternally(Content.Text("hello"));
        surface.CopyExternally(Content.Files("/data/a.txt", "/data/b.txt"));
        surface.CopyExternally(Content.Image("img"));
        await Task.CompletedTask;
        return (history, surface);
    }

    [Fact]
    public async Task Payload_HasTheContractedShape()
    {
        var (history, _) = await Seeded();

        var (status, body) = await Run(ClipboardHistoryRoutes.ToResult(new ClipboardHistoryOutcome(await history.GetAsync())));

        Assert.Equal(200, status);
        Assert.True(body.GetProperty("supported").GetBoolean());
        Assert.False(body.GetProperty("paused").GetBoolean());
        var items = body.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(new[] { "image", "files", "text" }, items.Select(i => i.GetProperty("kind").GetString()).ToArray());

        var image = items[0];
        Assert.Equal("2026-03-04T05:06:07.089Z", image.GetProperty("copiedAt").GetString());
        Assert.Equal(8, image.GetProperty("image").GetProperty("width").GetInt32());
        Assert.False(image.GetProperty("image").GetProperty("tooLarge").GetBoolean());
        Assert.True(image.GetProperty("available").GetBoolean());
        Assert.False(image.TryGetProperty("text", out _));

        var files = items[1].GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal("a.txt", files[0].GetProperty("name").GetString());
        Assert.Equal("/data/a.txt", files[0].GetProperty("path").GetString());
        Assert.True(files[0].GetProperty("exists").GetBoolean());
        Assert.False(files[1].GetProperty("exists").GetBoolean());

        var text = items[2];
        Assert.Equal("hello", text.GetProperty("text").GetString());
        Assert.Equal(5, text.GetProperty("charCount").GetInt32());
        Assert.False(text.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Failure_ReturnsErrorCodeAndMessageWithTheOutcomeStatus()
    {
        var (history, _) = await Seeded();

        var (status, body) = await Run(ClipboardHistoryRoutes.ToResult(await history.CopyAsync("missing")));

        Assert.Equal(404, status);
        Assert.Equal(ClipboardHistoryErrors.NotFound, body.GetProperty("error").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("msg").GetString()));
    }

    [Fact]
    public async Task MutatingOperations_ReturnTheUpdatedPayload()
    {
        var (history, _) = await Seeded();
        var first = (await history.GetAsync()).Items[2];

        var (copyStatus, copyBody) = await Run(ClipboardHistoryRoutes.ToResult(await history.CopyAsync(first.Id)));
        var (pauseStatus, pauseBody) = await Run(ClipboardHistoryRoutes.ToResult(await history.SetPausedAsync(true)));
        var (clearStatus, clearBody) = await Run(ClipboardHistoryRoutes.ToResult(await history.ClearAsync()));

        Assert.Equal(200, copyStatus);
        Assert.Equal(first.Id, copyBody.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal(200, pauseStatus);
        Assert.True(pauseBody.GetProperty("paused").GetBoolean());
        Assert.Equal(200, clearStatus);
        Assert.Equal(0, clearBody.GetProperty("items").GetArrayLength());
    }

    private sealed class FakeClipboardProvider(bool ok) : Nexus.Service.Platform.Clipboard.IClipboardProvider
    {
        public List<string> Set { get; } = new();

        public bool SetText(string text)
        {
            Set.Add(text);
            return ok;
        }
    }

    [Fact]
    public async Task SetText_WritesTheTextToThePcClipboard()
    {
        var clipboard = new FakeClipboardProvider(ok: true);

        var (status, body) = await Run(ClipboardHistoryRoutes.SetText("-1234.5", clipboard));

        Assert.Equal(200, status);
        Assert.False(body.GetProperty("error").GetBoolean());
        Assert.Equal(new[] { "-1234.5" }, clipboard.Set);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task SetText_RefusesEmptyText(string? text)
    {
        var clipboard = new FakeClipboardProvider(ok: true);

        var (status, body) = await Run(ClipboardHistoryRoutes.SetText(text, clipboard));

        Assert.Equal(400, status);
        Assert.True(body.GetProperty("error").GetBoolean());
        Assert.Empty(clipboard.Set);
    }

    [Fact]
    public async Task SetText_RefusesTextOverTheCap()
    {
        var clipboard = new FakeClipboardProvider(ok: true);

        var (status, _) = await Run(ClipboardHistoryRoutes.SetText(new string('1', ClipboardHistoryRoutes.MaxTextChars + 1), clipboard));

        Assert.Equal(400, status);
        Assert.Empty(clipboard.Set);
    }

    [Fact]
    public async Task SetText_ReportsAnUnavailableClipboard()
    {
        var (status, body) = await Run(ClipboardHistoryRoutes.SetText("1", new FakeClipboardProvider(ok: false)));

        Assert.Equal(503, status);
        Assert.True(body.GetProperty("error").GetBoolean());
    }
}
