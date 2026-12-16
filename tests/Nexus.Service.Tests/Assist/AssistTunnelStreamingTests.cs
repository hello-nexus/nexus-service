using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Assist.Session;
using Nexus.Service.Models.Panel;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistTunnelStreamingTests
{
    private const int Chunk = SupportTunnelWire.ChunkMaxRawBytes;

    [Fact]
    public void Wire_parses_req_chunk_credit_end_and_cancel_and_rejects_malformed_frames()
    {
        var req = TunnelTestWire.Req(new RelayHttpRequest { Id = 7, Method = "POST", Path = "/x?y=1", Body = "{}", ContentType = "application/json" });
        Assert.True(SupportTunnelWire.TryParse(req, out var f));
        Assert.Equal((SupportTunnelTypes.Req, 7, "POST", "/x?y=1", "application/json"), (f!.Type, f.Id, f.Method, f.Path, f.ContentType));
        Assert.Equal("{}", Encoding.UTF8.GetString(f.Body!));

        Assert.True(SupportTunnelWire.TryParse(TunnelTestWire.Chunk(7, 3, [1, 2, 3]), out var chunk));
        Assert.Equal(3u, chunk!.Seq);
        Assert.Equal(new byte[] { 1, 2, 3 }, chunk.Body);

        Assert.True(SupportTunnelWire.TryParse(TunnelTestWire.Credit(7, 4), out var credit));
        Assert.Equal(4, credit!.Credit);
        Assert.True(SupportTunnelWire.TryParse(TunnelTestWire.End(7), out var end));
        Assert.Equal(SupportTunnelTypes.End, end!.Type);
        Assert.True(SupportTunnelWire.TryParse(TunnelTestWire.Cancel(7), out var cancel));
        Assert.Equal(SupportTunnelTypes.Cancel, cancel!.Type);

        Assert.False(SupportTunnelWire.TryParse(Encoding.UTF8.GetBytes("{\"t\":\"credit\",\"id\":1,\"n\":0}"), out _));
        Assert.False(SupportTunnelWire.TryParse(Encoding.UTF8.GetBytes("{\"t\":\"chunk\",\"id\":1,\"seq\":0,\"data\":\"!!\"}"), out _));
        Assert.False(SupportTunnelWire.TryParse(Encoding.UTF8.GetBytes("{\"t\":\"req\",\"id\":1,\"method\":\"GET\"}"), out _));
        Assert.False(SupportTunnelWire.TryParse(Encoding.UTF8.GetBytes("{\"t\":\"session_end\"}"), out _));
        Assert.False(SupportTunnelWire.TryParse(Encoding.UTF8.GetBytes("{\"t\":\"req\",\"id\":1,\"method\":\"POST\",\"path\":\"/x\",\"body\":\"AA==\",\"bodyLen\":5}"), out _));
    }

    [Fact]
    public async Task Chunked_upload_is_reassembled_before_dispatch_and_each_chunk_is_credited()
    {
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapPost("/e2e/upload-length", async (HttpContext ctx) =>
            {
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms);
                return Results.Text(ms.Length.ToString(), "text/plain");
            });
        });
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync();

        var total = Chunk * 2 + 5;
        await console.SendSealedAsync(TunnelTestWire.Req(new RelayHttpRequest { Id = 21, Method = "POST", Path = "/e2e/upload-length", ContentType = "application/octet-stream" }, bodyLen: total));
        uint seq = 0;
        for (var sent = 0; sent < total; sent += Chunk)
        {
            var len = Math.Min(Chunk, total - sent);
            await console.SendSealedAsync(TunnelTestWire.Chunk(21, seq++, new byte[len]));
        }
        await console.SendSealedAsync(TunnelTestWire.End(21));

        var (resp, _, types) = await TunnelTestWire.ReadResponseAsync(console.ReadNextSealedJsonAsync);
        Assert.Equal(200, resp.Status);
        Assert.Equal(total.ToString(), resp.Body);
        Assert.Equal(3, types.Count(t => t == SupportTunnelTypes.Credit));
    }

    [Fact]
    public async Task Response_stalls_without_credit_resumes_on_credit_and_stops_on_cancel()
    {
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/e2e/huge", () => Results.Bytes(new byte[Chunk * 20], "application/octet-stream"));
        });
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync();

        await console.SendSealedAsync(TunnelTestWire.Req(new RelayHttpRequest { Id = 31, Method = "GET", Path = "/e2e/huge" }));
        using (var head = await console.ReadNextSealedJsonAsync())
        {
            Assert.Equal(SupportTunnelTypes.Res, head.RootElement.GetProperty("t").GetString());
            Assert.False(head.RootElement.TryGetProperty("end", out _));
        }
        for (var i = 0; i < SupportTunnelWire.InitialCredit; i++)
        {
            using var chunk = await console.ReadNextSealedJsonAsync();
            Assert.Equal(SupportTunnelTypes.Chunk, chunk.RootElement.GetProperty("t").GetString());
            Assert.Equal((uint)i, chunk.RootElement.GetProperty("seq").GetUInt32());
        }

        var next = console.ReadNextSealedBytesAsync();
        Assert.NotSame(next, await Task.WhenAny(next, Task.Delay(400)));

        await console.SendSealedAsync(TunnelTestWire.Credit(31, 1));
        using (var ninth = JsonDocument.Parse(await next))
        {
            Assert.Equal(8u, ninth.RootElement.GetProperty("seq").GetUInt32());
        }

        await console.SendSealedAsync(TunnelTestWire.Cancel(31));
        await env.WaitForAsync(() => env.Coordinator.ActiveTunnelStreamsForTest == 0, "stream cancelled");
    }

    [Fact]
    public async Task Control_frames_go_ahead_of_a_stalled_bulk_stream()
    {
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/e2e/huge", () => Results.Bytes(new byte[Chunk * 20], "application/octet-stream"));
        });
        var (_, console) = await env.StartActiveSessionAsync();
        _ = await console.ReadNextSealedJsonAsync();

        await console.SendSealedAsync(TunnelTestWire.Req(new RelayHttpRequest { Id = 41, Method = "GET", Path = "/e2e/huge" }));
        for (var i = 0; i < SupportTunnelWire.InitialCredit + 1; i++)
            _ = await console.ReadNextSealedBytesAsync();

        var quick = await console.SendRestRequestAsyncWhileStalled(new RelayHttpRequest { Id = 42, Method = "GET", Path = "/e2e/view" });
        Assert.Equal(200, quick.Status);
    }
}
