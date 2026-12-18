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
    // Far above the elapsed bound below: a connect attempt on a missing pipe would wait it out and fail the test.
    private const int LongConnectTimeoutMs = 60_000;

    private static string UniquePipeName() => "nexus-test-soundpad-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task MissingPipe_ReportsNotRunningWithoutWaitingOutTheConnectTimeout()
    {
        var sw = Stopwatch.StartNew();
        var reply = await SoundpadPipe.SendAsync("GetVersion()", UniquePipeName(), LongConnectTimeoutMs, CancellationToken.None);

        Assert.Equal("notRunning", reply.Status);
        Assert.True(sw.ElapsedMilliseconds < 10_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ListeningPipe_IsConnectedAndAnswered()
    {
        var name = UniquePipeName();
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serve = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(cts.Token);
            var buffer = new byte[256];
            var n = await server.ReadAsync(buffer, cts.Token);
            var request = Encoding.UTF8.GetString(buffer, 0, n);
            await server.WriteAsync(Encoding.UTF8.GetBytes(request == "DoStopSound()" ? "R-200" : "R-400"), cts.Token);
            await server.FlushAsync(cts.Token);
        }, cts.Token);

        var reply = await SoundpadPipe.SendAsync("DoStopSound()", name, LongConnectTimeoutMs, cts.Token);
        await serve;

        Assert.Equal("ok", reply.Status);
        Assert.Equal("R-200", reply.Text);
    }
}
#endif
