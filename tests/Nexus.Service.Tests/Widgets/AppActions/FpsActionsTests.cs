using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Fps;
using Nexus.Service.Games;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

public sealed class FpsActionsTests : IDisposable
{
    private sealed class Fps : IFpsProvider
    {
        public double? Reading;
        public int DemandCalls;
        public void SetDemand(string source, bool wanted) => DemandCalls++;
        public HardwareComponent GetComponent() => new() { Id = "fps", Name = "FPS" };
        public bool TryReadCurrentFps(out double fps)
        {
            fps = Reading ?? 0;
            return Reading is not null;
        }
        public void Dispose() { }
    }

    private static readonly long NowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-fps-actions-" + Guid.NewGuid().ToString("n"));
    private readonly BinaryFpsSessionStore _store;
    private readonly AppActionRegistry _registry = new();

    public FpsActionsTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new BinaryFpsSessionStore(_dir);
        FpsActions.RegisterAll(_registry);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private IServiceProvider Services(IFpsProvider provider) =>
        new ServiceCollection().AddSingleton(provider).AddSingleton(_store).BuildServiceProvider();

    [Fact]
    public async Task Current_reports_the_reading_and_never_asks_for_capture()
    {
        var fps = new Fps { Reading = 143.46 };

        var result = await Call(_registry, Services(fps), "fps.current");

        Assert.True(result!.Value.GetProperty("supported").GetBoolean());
        Assert.True(result.Value.GetProperty("active").GetBoolean());
        Assert.Equal(143.5, result.Value.GetProperty("fps").GetDouble());
        // Capture belongs to the fps socket topic's subscribers; a read must not start or hold it.
        Assert.Equal(0, fps.DemandCalls);
    }

    [Fact]
    public async Task Current_without_a_reading_is_active_false_with_no_fps()
    {
        var result = await Call(_registry, Services(new Fps()), "fps.current");

        Assert.True(result!.Value.GetProperty("supported").GetBoolean());
        Assert.False(result.Value.GetProperty("active").GetBoolean());
        Assert.False(result.Value.TryGetProperty("fps", out _));
    }

    [Fact]
    public async Task Current_on_a_platform_without_capture_is_unsupported()
    {
        var result = await Call(_registry, Services(new StubFpsProvider()), "fps.current");

        Assert.False(result!.Value.GetProperty("supported").GetBoolean());
        Assert.False(result.Value.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Sessions_lists_the_range_without_game_keys_or_store_names()
    {
        _store.Append(new FpsSessionRecord(
            Guid.NewGuid(), "steam:1", "Some Game", "steam", NowUtcMs - 600_000, NowUtcMs, 600, 590, 590 * 60,
            30, 144, new uint[FpsHistogram.BucketCount], 2560, 1440, 144, 2560, 1440, true, false, 0, 1UL, FpsUploadState.Pending));

        var result = await Call(_registry, Services(new Fps()), "fps.sessions", $"{{\"from\":{NowUtcMs - 3_600_000},\"to\":{NowUtcMs + 1000}}}");

        var session = Assert.Single(result!.Value.GetProperty("sessions").EnumerateArray());
        Assert.Equal("Some Game", session.GetProperty("name").GetString());
        Assert.Equal(60, session.GetProperty("avgFps").GetDouble());
        Assert.Equal(NowUtcMs, session.GetProperty("endedUtcMs").GetInt64());
        Assert.False(session.TryGetProperty("gameKey", out _));
        Assert.False(session.TryGetProperty("store", out _));
    }

    [Theory]
    [InlineData("{}", "from and to must be whole numbers of milliseconds since 1970")]
    [InlineData("{\"from\":1}", "from and to must be whole numbers of milliseconds since 1970")]
    [InlineData("{\"from\":\"1\",\"to\":2}", "from and to must be whole numbers of milliseconds since 1970")]
    [InlineData("{\"from\":1.5,\"to\":2}", "from and to must be whole numbers of milliseconds since 1970")]
    [InlineData("{\"from\":-1,\"to\":2}", "from and to must be whole numbers of milliseconds since 1970")]
    [InlineData("{\"from\":1,\"to\":1e999}", "from and to must be whole numbers of milliseconds since 1970")]
    [InlineData("{\"from\":5,\"to\":2}", "to must not be before from")]
    [InlineData("{\"from\":1,\"to\":2,\"limit\":0}", "limit must be a whole number from 1 to 500")]
    [InlineData("{\"from\":1,\"to\":2,\"limit\":501}", "limit must be a whole number from 1 to 500")]
    [InlineData("{\"from\":1,\"to\":2,\"limit\":\"5\"}", "limit must be a whole number from 1 to 500")]
    [InlineData("{\"from\":1,\"to\":2,\"limit\":2.5}", "limit must be a whole number from 1 to 500")]
    public async Task Sessions_rejects_bad_arguments(string args, string message)
    {
        var result = await Call(_registry, Services(new Fps()), "fps.sessions", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(message, result.Value.GetProperty("message").GetString());
    }
}
