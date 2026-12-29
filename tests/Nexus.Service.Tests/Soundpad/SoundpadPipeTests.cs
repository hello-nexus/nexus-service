#if WINDOWS
using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Helper.Domains;
using Xunit;

namespace Nexus.Service.Tests.Soundpad;

/// <summary>SoundpadPipe against a uniquely named pipe, so a real Soundpad on the test machine is never reached.</summary>
public class SoundpadPipeTests
{
    // Far above the elapsed bound below: a connect on a missing pipe that waited it out would fail the test.
    private const int LongConnectTimeoutMs = 60_000;
    private const int ShortGraceMs = 250;

    private static string UniquePipeName() => "nexus-test-soundpad-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task MissingPipe_ReportsNotRunningWithoutWaitingOutTheConnectTimeout()
    {
        var sw = Stopwatch.StartNew();
        var reply = await SoundpadPipe.SendAsync("GetVersion()", UniquePipeName(), LongConnectTimeoutMs, ShortGraceMs, CancellationToken.None);

        Assert.Equal("notRunning", reply.Status);
        Assert.True(sw.ElapsedMilliseconds < 10_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ListeningPipe_IsConnectedAndAnswered()
    {
        var name = UniquePipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = NewServer(name);
        var serve = AnswerOnceAsync(server, cts.Token);

        var reply = await SoundpadPipe.SendAsync("DoStopSound()", name, LongConnectTimeoutMs, ShortGraceMs, cts.Token);
        await serve;

        Assert.Equal("ok", reply.Status);
        Assert.Equal("R-200", reply.Text);
    }

    [Fact]
    public async Task PipeCreatedWithinTheGrace_IsStillConnected()
    {
        var name = UniquePipeName();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serve = Task.Run(async () =>
        {
            await Task.Delay(200, cts.Token);
            await using var server = NewServer(name);
            await AnswerOnceAsync(server, cts.Token);
        }, cts.Token);

        var reply = await SoundpadPipe.SendAsync("DoStopSound()", name, LongConnectTimeoutMs, 10_000, cts.Token);
        await serve;

        Assert.Equal("ok", reply.Status);
    }

    private static NamedPipeServerStream NewServer(string name) =>
        new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous);

    private static async Task AnswerOnceAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        await server.WaitForConnectionAsync(ct);
        var buffer = new byte[256];
        var n = await server.ReadAsync(buffer, ct);
        var request = Encoding.UTF8.GetString(buffer, 0, n);
        await server.WriteAsync(Encoding.UTF8.GetBytes(request == "DoStopSound()" ? "R-200" : "R-400"), ct);
        await server.FlushAsync(ct);
    }
}
#endif
