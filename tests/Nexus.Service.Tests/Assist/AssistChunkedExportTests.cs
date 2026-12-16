using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Enrollment;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Identity;
using Nexus.Service.Assist.Session;
using Nexus.Service.Auth;
using Nexus.Service.Diagnostics;
using Nexus.Service.Diagnostics.EventLog;
using Nexus.Service.Models.Panel;
using Nexus.Service.Routes;
using Xunit;

namespace Nexus.Service.Tests.Assist;

public sealed class AssistChunkedExportTests
{
    private const long BaseUnixNow = 1_790_000_000L;
    private const string ValidWebCommit = "0123456789abcdef0123456789abcdef01234567";
    private const string ValidRelayUrl = "wss://relay.hellonexus.com:443/ws/support";

    private static readonly Regex StandardBase64Regex = new(@"^[A-Za-z0-9+/]*={0,2}$", RegexOptions.CultureInvariant);
    private static readonly Regex LowerHex64Regex = new(@"^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    [Fact]
    public async Task RawChunkBoundary_184320_IsOneChunk_And_184321_IsTwoChunks()
    {
        byte[] payload184320 = CreateDeterministicBytes(SupportHttpDispatcher.MaxExportChunkRawBytes);
        byte[] payload184321 = CreateDeterministicBytes(SupportHttpDispatcher.MaxExportChunkRawBytes + 1);
        byte[] currentPayload = payload184320;

        await using var host = await ExportDispatcherHost.CreateAsync(app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(currentPayload, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });

        // Exactly 184,320 raw bytes -> 1 export_start + 1 export_chunk
        var frames1 = new List<byte[]>();
        var out1 = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 1, Method = "GET", Path = "/diagnostics/support-bundle/download" },
            host.Principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxSupportBundleBytes,
            sendFrameAsync: (f, _) => { frames1.Add(f); return Task.FromResult(true); });

        Assert.Equal(SupportExportOutcomeStatus.Completed, out1.Status);
        Assert.Equal(1u, out1.TotalChunks);
        Assert.Equal(2, frames1.Count); // export_start + 1 chunk
        var assembled1 = VerifyWithWebReceiverRules(frames1, "support_bundle", SupportHttpDispatcher.MaxSupportBundleBytes);
        Assert.Equal(payload184320, assembled1);

        // Exactly 184,321 raw bytes -> 1 export_start + 2 export_chunk frames (184,320 + 1)
        currentPayload = payload184321;
        var frames2 = new List<byte[]>();
        var out2 = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 2, Method = "GET", Path = "/diagnostics/support-bundle/download" },
            host.Principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxSupportBundleBytes,
            sendFrameAsync: (f, _) => { frames2.Add(f); return Task.FromResult(true); });

        Assert.Equal(SupportExportOutcomeStatus.Completed, out2.Status);
        Assert.Equal(2u, out2.TotalChunks);
        Assert.Equal(3, frames2.Count); // export_start + 2 chunks
        var assembled2 = VerifyWithWebReceiverRules(frames2, "support_bundle", SupportHttpDispatcher.MaxSupportBundleBytes);
        Assert.Equal(payload184321, assembled2);

        using var c0 = JsonDocument.Parse(frames2[1]);
        using var c1 = JsonDocument.Parse(frames2[2]);
        Assert.Equal(0u, c0.RootElement.GetProperty("chunk_seq").GetUInt32());
        Assert.Equal((uint)SupportHttpDispatcher.MaxExportChunkRawBytes, c0.RootElement.GetProperty("chunk_len").GetUInt32());
        Assert.Equal(1u, c1.RootElement.GetProperty("chunk_seq").GetUInt32());
        Assert.Equal(1u, c1.RootElement.GetProperty("chunk_len").GetUInt32());
    }

    [Fact]
    public async Task EnvelopeBoundary_262116_Succeeds_And_262117_Fails()
    {
        // Part 1: Ordinary non-export REST reply exact envelope boundary (262,116 passes, 262,117 returns 413 response_too_large)
        var emptySample = AssistControlMessages.SerializeRelayHttpResponse(new RelayHttpResponse
        {
            Id = 50,
            Status = 200,
            Body = string.Empty,
            ContentType = "text/plain",
        });
        int exactBodyLen = SupportHttpDispatcher.MaxPlaintextFrameBytes - emptySample.Length;
        string bodyToServe = new string('a', exactBodyLen);

        await using var host = await ExportDispatcherHost.CreateAsync(app =>
        {
            app.MapGet("/test/exact", () => Results.Text(bodyToServe, "text/plain")).SupportView();
            app.MapGet("/diagnostics/report.pdf", () => Results.Bytes(CreateDeterministicBytes(196_512), "application/pdf"))
                .LocalhostOnly()
                .SupportView();
        });

        var okOut = await host.Dispatcher.DispatchAsync(
            new RelayHttpRequest { Id = 50, Method = "GET", Path = "/test/exact" },
            host.Principal,
            CancellationToken.None);
        Assert.Equal(200, okOut.Response.Status);
        Assert.Equal(SupportHttpDispatcher.MaxPlaintextFrameBytes, okOut.SerializedPlaintextUtf8.Length);

        bodyToServe = new string('a', exactBodyLen + 1);
        var overOut = await host.Dispatcher.DispatchAsync(
            new RelayHttpRequest { Id = 50, Method = "GET", Path = "/test/exact" },
            host.Principal,
            CancellationToken.None);
        Assert.Equal(413, overOut.Response.Status);
        Assert.Equal("{\"error\":\"response_too_large\"}", overOut.Response.Body);
        Assert.DoesNotContain("export_start", Encoding.UTF8.GetString(overOut.SerializedPlaintextUtf8));

        // Part 2: export_chunk envelope boundary: compute exact chunk frame length and test exact limit vs limit - 1
        var probeChunk = AssistControlMessages.SerializeExportChunk(
            Guid.NewGuid().ToString("D"),
            chunkSeq: 0,
            chunkLen: 196_512,
            standardBase64Data: Convert.ToBase64String(new byte[196_512]));
        int exactChunkFrameLen = probeChunk.Length;

        var passFrames = new List<byte[]>();
        var passRes = await host.Dispatcher.DispatchChunkedExportCoreAsync(
            new RelayHttpRequest { Id = 51, Method = "GET", Path = "/diagnostics/report.pdf" },
            host.Principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxDiagnosticsReportBytes,
            sendFrameAsync: (f, _) => { passFrames.Add(f); return Task.FromResult(true); },
            onExportStartAsync: null,
            chunkRawByteLimit: 196_512,
            envelopeByteLimit: exactChunkFrameLen,
            ct: CancellationToken.None);
        Assert.Equal(SupportExportOutcomeStatus.Completed, passRes.Status);
        Assert.Equal(2, passFrames.Count);
        Assert.Equal(exactChunkFrameLen, passFrames[1].Length);

        // One byte tighter -> chunk exceeds envelope limit by 1 byte and aborts before sending that chunk
        var failFrames = new List<byte[]>();
        var failRes = await host.Dispatcher.DispatchChunkedExportCoreAsync(
            new RelayHttpRequest { Id = 52, Method = "GET", Path = "/diagnostics/report.pdf" },
            host.Principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxDiagnosticsReportBytes,
            sendFrameAsync: (f, _) => { failFrames.Add(f); return Task.FromResult(true); },
            onExportStartAsync: null,
            chunkRawByteLimit: 196_512,
            envelopeByteLimit: exactChunkFrameLen - 1,
            ct: CancellationToken.None);
        Assert.Equal(SupportExportOutcomeStatus.AbortedMidStream, failRes.Status);
        Assert.Equal("chunk_envelope_too_large", failRes.AbortReason);
        Assert.Single(failFrames); // only export_start was sent; oversized chunk was blocked
    }

    [Fact]
    public async Task EmptyExport_ReturnsBoundedError_NeverEmitsExportStart_DoesNotConsumeQuota_ReleasesSlot()
    {
        bool returnEmpty = true;
        await using var host = await ExportDispatcherHost.CreateAsync(app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () =>
                    Results.Bytes(returnEmpty ? Array.Empty<byte>() : CreateDeterministicBytes(1024), "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });

        var frames = new List<byte[]>();
        var emptyOut = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 1, Method = "GET", Path = "/diagnostics/support-bundle/download" },
            host.Principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxSupportBundleBytes,
            sendFrameAsync: (f, _) => { frames.Add(f); return Task.FromResult(true); });

        Assert.Equal(SupportExportOutcomeStatus.RejectedBeforeStart, emptyOut.Status);
        Assert.Empty(frames);
        Assert.NotNull(emptyOut.ErrorResponse);
        Assert.Equal(StatusCodes.Status502BadGateway, emptyOut.ErrorResponse!.Response.Status);
        Assert.Equal("{\"error\":\"empty_export\"}", emptyOut.ErrorResponse.Response.Body);

        // Slot must be released AND quota must NOT have been consumed -> 2 full bundles still succeed
        returnEmpty = false;
        for (int i = 0; i < ISupportSessionState.MaxBundlesPerSession; i++)
        {
            var okFrames = new List<byte[]>();
            var ok = await host.Dispatcher.DispatchChunkedExportAsync(
                new RelayHttpRequest { Id = 2 + i, Method = "GET", Path = "/diagnostics/support-bundle/download" },
                host.Principal,
                leaseMaxBytes: SupportHttpDispatcher.MaxSupportBundleBytes,
                sendFrameAsync: (f, _) => { okFrames.Add(f); return Task.FromResult(true); });
            Assert.Equal(SupportExportOutcomeStatus.Completed, ok.Status);
        }
    }

    [Fact]
    public async Task Quota_ThirdBundleAndThirdReportRefused_ConcurrentRefused_SlotReleasedAfterAbort()
    {
        var chunkGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chunk0Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool pauseOnFirstSend = true;
        bool failSecondSend = false;

        await using var host = await ExportDispatcherHost.CreateAsync(app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(CreateDeterministicBytes(200_000), "application/zip"))
                .LocalhostOnly()
                .SupportView();
            app.MapGet("/diagnostics/report.pdf", () => Results.Bytes(CreateDeterministicBytes(4096), "application/pdf"))
                .LocalhostOnly()
                .SupportView();
        });

        // 1. Start bundle #1 and pause while it is actively streaming
        int sendCount = 0;
        var firstTask = host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 1, Method = "GET", Path = "/diagnostics/support-bundle/download" },
            host.Principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxSupportBundleBytes,
            sendFrameAsync: async (_, _) =>
            {
                var n = Interlocked.Increment(ref sendCount);
                if (n == 1 && pauseOnFirstSend)
                {
                    chunk0Entered.TrySetResult();
                    await chunkGate.Task;
                }
                if (n == 2 && failSecondSend)
                    return false;
                return true;
            });

        await chunk0Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 2. While bundle #1 is in flight, a concurrent report pull MUST be refused with 409 export_already_in_progress
        var concurrentFrames = new List<byte[]>();
        var concurrentOut = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 2, Method = "GET", Path = "/diagnostics/report.pdf" },
            host.Principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxDiagnosticsReportBytes,
            sendFrameAsync: (f, _) => { concurrentFrames.Add(f); return Task.FromResult(true); });
        Assert.Equal(SupportExportOutcomeStatus.RejectedBeforeStart, concurrentOut.Status);
        Assert.Empty(concurrentFrames);
        Assert.Equal(StatusCodes.Status409Conflict, concurrentOut.ErrorResponse!.Response.Status);
        Assert.Equal("{\"error\":\"export_already_in_progress\"}", concurrentOut.ErrorResponse.Response.Body);

        // 3. Abort bundle #1 mid-stream -> slot MUST be released (and export_start already consumed 1 of 2 bundle slots)
        failSecondSend = true;
        chunkGate.TrySetResult();
        var firstOut = await firstTask;
        Assert.Equal(SupportExportOutcomeStatus.AbortedMidStream, firstOut.Status);

        pauseOnFirstSend = false;
        failSecondSend = false;

        // 4. Bundle #2 succeeds (slot was released after abort; quota now 2/2)
        var bundle2Out = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 3, Method = "GET", Path = "/diagnostics/support-bundle/download" },
            host.Principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxSupportBundleBytes,
            sendFrameAsync: (_, _) => Task.FromResult(true));
        Assert.Equal(SupportExportOutcomeStatus.Completed, bundle2Out.Status);

        // 5. Bundle #3 refused with 429 download_cap_exceeded
        var bundle3Frames = new List<byte[]>();
        var bundle3Out = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 4, Method = "GET", Path = "/diagnostics/support-bundle/download" },
            host.Principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxSupportBundleBytes,
            sendFrameAsync: (f, _) => { bundle3Frames.Add(f); return Task.FromResult(true); });
        Assert.Equal(SupportExportOutcomeStatus.RejectedBeforeStart, bundle3Out.Status);
        Assert.Empty(bundle3Frames);
        Assert.Equal(StatusCodes.Status429TooManyRequests, bundle3Out.ErrorResponse!.Response.Status);
        Assert.Equal("{\"error\":\"download_cap_exceeded\"}", bundle3Out.ErrorResponse.Response.Body);

        // 6. Reports have independent cap of 2: 2 succeed, 3rd refused
        for (int i = 0; i < ISupportSessionState.MaxReportsPerSession; i++)
        {
            var rOut = await host.Dispatcher.DispatchChunkedExportAsync(
                new RelayHttpRequest { Id = 10 + i, Method = "GET", Path = "/diagnostics/report.pdf" },
                host.Principal,
                leaseMaxBytes: SupportHttpDispatcher.MaxDiagnosticsReportBytes,
                sendFrameAsync: (_, _) => Task.FromResult(true));
            Assert.Equal(SupportExportOutcomeStatus.Completed, rOut.Status);
        }
        var report3Out = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 12, Method = "GET", Path = "/diagnostics/report.pdf" },
            host.Principal,
            leaseMaxBytes: SupportHttpDispatcher.MaxDiagnosticsReportBytes,
            sendFrameAsync: (_, _) => Task.FromResult(true));
        Assert.Equal(SupportExportOutcomeStatus.RejectedBeforeStart, report3Out.Status);
        Assert.Equal(StatusCodes.Status429TooManyRequests, report3Out.ErrorResponse!.Response.Status);
    }

    [Fact]
    public async Task WebReceiverInterop_MultiChunkBundleAndReport_DecodeWithExactSupportRestClientRules()
    {
        // 3 full chunks + partial 4th chunk (560,000 bytes) with arbitrary binary byte values (0x00..0xFF)
        byte[] bundleBytes = CreateDeterministicBytes(SupportHttpDispatcher.MaxExportChunkRawBytes * 3 + 7040);
        byte[] reportBytes = CreateDeterministicBytes(SupportHttpDispatcher.MaxExportChunkRawBytes + 12345);

        await using var host = await ExportDispatcherHost.CreateAsync(app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
            app.MapGet("/diagnostics/report.pdf", () => Results.Bytes(reportBytes, "application/pdf"))
                .LocalhostOnly()
                .SupportView();
        });

        var bundleFrames = new List<byte[]>();
        var bundleRes = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 1, Method = "GET", Path = "/diagnostics/support-bundle/download" },
            host.Principal,
            leaseMaxBytes: 100L * 1024 * 1024,
            sendFrameAsync: (f, _) => { bundleFrames.Add(f); return Task.FromResult(true); });
        Assert.Equal(SupportExportOutcomeStatus.Completed, bundleRes.Status);
        Assert.Equal(5, bundleFrames.Count); // start + 4 chunks
        var decodedBundle = VerifyWithWebReceiverRules(bundleFrames, "support_bundle", 100L * 1024 * 1024);
        Assert.Equal(bundleBytes, decodedBundle);

        var reportFrames = new List<byte[]>();
        var reportRes = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 2, Method = "GET", Path = "/diagnostics/report.pdf" },
            host.Principal,
            leaseMaxBytes: 100L * 1024 * 1024,
            sendFrameAsync: (f, _) => { reportFrames.Add(f); return Task.FromResult(true); });
        Assert.Equal(SupportExportOutcomeStatus.Completed, reportRes.Status);
        Assert.Equal(3, reportFrames.Count); // start + 2 chunks
        var decodedReport = VerifyWithWebReceiverRules(reportFrames, "diagnostics_report", 100L * 1024 * 1024);
        Assert.Equal(reportBytes, decodedReport);

        // Also verify oversize (> leaseMaxBytes) returns 413 export_too_large and never emits export_start
        var capFrames = new List<byte[]>();
        var capRes = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 3, Method = "GET", Path = "/diagnostics/report.pdf" },
            host.Principal,
            leaseMaxBytes: 10_000,
            sendFrameAsync: (f, _) => { capFrames.Add(f); return Task.FromResult(true); });
        Assert.Equal(SupportExportOutcomeStatus.RejectedBeforeStart, capRes.Status);
        Assert.Empty(capFrames);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, capRes.ErrorResponse!.Response.Status);
        Assert.Equal("{\"error\":\"export_too_large\"}", capRes.ErrorResponse.Response.Body);
    }

    [Fact]
    public async Task NonExportOversizedReply_NeverUsesExportStart_Returns413ResponseTooLarge()
    {
        var largeNonExport = new string('z', SupportHttpDispatcher.MaxPlaintextFrameBytes + 4096);
        await using var host = await ExportDispatcherHost.CreateAsync(app =>
        {
            app.MapGet("/diagnostics/health", () => Results.Text(largeNonExport, "application/json")).SupportView();
        });

        Assert.False(SupportHttpDispatcher.TryGetChunkedExportKind("GET", "/diagnostics/health", out _, out _));

        var outcome = await host.Dispatcher.DispatchAsync(
            new RelayHttpRequest { Id = 77, Method = "GET", Path = "/diagnostics/health" },
            host.Principal,
            CancellationToken.None);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, outcome.Response.Status);
        Assert.Equal("{\"error\":\"response_too_large\"}", outcome.Response.Body);
        Assert.True(outcome.SerializedPlaintextUtf8.Length <= SupportHttpDispatcher.MaxPlaintextFrameBytes);
        Assert.DoesNotContain("export_start", Encoding.UTF8.GetString(outcome.SerializedPlaintextUtf8));
    }

    [Fact]
    public async Task Coordinator_ChunkedExport_LiveIndicator_CheckpointedAudit_And_ThirdBundleRefused()
    {
        byte[] bundleBytes = CreateDeterministicBytes(SupportHttpDispatcher.MaxExportChunkRawBytes + 5000);
        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });
        var (console, localSessionId, _) = await EstablishActiveSessionAsync(env);

        // Pull bundle #1 over real AEAD channel
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));

        var startRaw = await console.ReadNextSealedBytesAsync();
        var chunk0Raw = await console.ReadNextSealedBytesAsync();
        var chunk1Raw = await console.ReadNextSealedBytesAsync();

        var decoded = VerifyWithWebReceiverRules(
            new[] { startRaw, chunk0Raw, chunk1Raw },
            "support_bundle",
            SupportHttpDispatcher.MaxSupportBundleBytes);
        Assert.Equal(bundleBytes, decoded);

        // Wait for coordinator to finish recording completed export + audit entry
        await env.WaitForAsync(() =>
        {
            var snap = env.Coordinator.GetHostStatusSnapshot();
            return snap.ActiveExport is null && snap.CompletedExports is { Count: 1 };
        }, "export #1 completed");

        var statusAfter1 = env.Coordinator.GetHostStatusSnapshot();
        Assert.Null(statusAfter1.ActiveExport);
        Assert.NotNull(statusAfter1.CompletedExports);
        Assert.Single(statusAfter1.CompletedExports!);
        var completed1 = statusAfter1.CompletedExports![0];
        Assert.Equal("support_bundle", completed1.Kind);
        Assert.Equal("completed", completed1.Status);
        Assert.Equal(bundleBytes.LongLength, completed1.TotalBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bundleBytes)), completed1.Sha256Digest);
        Assert.NotNull(completed1.CompletedAtUtcMs);

        // Verify durable checkpointed Download audit entries: status=started flushed before export_start, then status=completed (Spec 7.5)
        var receipt = env.AuditStore.LoadSession(localSessionId);
        Assert.NotNull(receipt);
        var downloadEntries = receipt!.Entries.Where(e => e.EventType == AuditEventTypes.Download).ToList();
        Assert.Equal(2, downloadEntries.Count);
        var startEntry = downloadEntries[0];
        var dlEntry = downloadEntries[1];
        Assert.Contains("status=started", startEntry.RedactedSummary);
        Assert.Contains($"export_id={completed1.ExportId}", startEntry.RedactedSummary);
        Assert.Contains($"total_bytes={bundleBytes.LongLength}", startEntry.RedactedSummary);
        Assert.Contains($"sha256={completed1.Sha256Digest}", startEntry.RedactedSummary);
        Assert.Contains(receipt.Checkpoints, cp => cp.EventSeq == startEntry.EventSeq && cp.EventType == AuditEventTypes.Download);

        Assert.Equal(AuditRouteClasses.None, dlEntry.RouteClass);
        Assert.Equal(0, dlEntry.ResultCode);
        Assert.Contains("status=completed", dlEntry.RedactedSummary);
        Assert.Contains("kind=support_bundle", dlEntry.RedactedSummary);
        Assert.Contains($"export_id={completed1.ExportId}", dlEntry.RedactedSummary);
        Assert.Contains($"total_bytes={bundleBytes.LongLength}", dlEntry.RedactedSummary);
        Assert.Contains($"sha256={completed1.Sha256Digest}", dlEntry.RedactedSummary);
        Assert.Contains(receipt.Checkpoints, cp => cp.EventSeq == dlEntry.EventSeq && cp.EventType == AuditEventTypes.Download);

        // Pull bundle #2 -> succeeds
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 2,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));
        _ = await console.ReadNextSealedBytesAsync();
        _ = await console.ReadNextSealedBytesAsync();
        _ = await console.ReadNextSealedBytesAsync();

        await env.WaitForAsync(() => env.Coordinator.GetHostStatusSnapshot().CompletedExports is { Count: 2 }, "export #2 completed");

        // Pull bundle #3 -> refused with sealed 429 download_cap_exceeded
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 3,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));
        var refusedBytes = await console.ReadNextSealedBytesAsync();
        using var refusedDoc = JsonDocument.Parse(refusedBytes);
        Assert.Equal(3, refusedDoc.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(429, refusedDoc.RootElement.GetProperty("status").GetInt32());
        Assert.Contains("download_cap_exceeded", refusedDoc.RootElement.GetProperty("body").GetString());
    }

    [Fact]
    public async Task Coordinator_MidExport_LeaseExpiry_AbortsCleanly_WithNoPartialSuccess()
    {
        byte[] bundleBytes = CreateDeterministicBytes(SupportHttpDispatcher.MaxExportChunkRawBytes * 3);
        var secondFrameGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sentFramesAfterExport = 0;
        bool exportStarted = false;

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });
        env.Relay.OnHostRestSendAsync = async () =>
        {
            if (!Volatile.Read(ref exportStarted))
                return;
            var n = Interlocked.Increment(ref sentFramesAfterExport);
            // Frame 1 = export_start, Frame 2 = chunk 0 -> pause after chunk 0 before chunk 1 is checked
            if (n == 2)
            {
                firstChunkSent.TrySetResult();
                await secondFrameGate.Task;
            }
        };

        var (console, localSessionId, _) = await EstablishActiveSessionAsync(env);
        Volatile.Write(ref exportStarted, true);

        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));

        // Wait until chunk 0 is being sent; verify live indicator shows ActiveExport in_progress
        await firstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var midSnap = env.Coordinator.GetHostStatusSnapshot();
        Assert.NotNull(midSnap.ActiveExport);
        Assert.Equal("in_progress", midSnap.ActiveExport!.Status);
        Assert.Equal("support_bundle", midSnap.ActiveExport.Kind);

        // Expire the lease BEFORE chunk 1 is checked/sent
        env.Clock.AdvanceSeconds(300);
        secondFrameGate.TrySetResult();

        await env.WaitForEndedAsync();

        // Verify status=started + status=aborted exist (M1: AsyncLocal did not bypass barrier) and NO status=completed
        var receipt = env.AuditStore.LoadSession(localSessionId);
        Assert.NotNull(receipt);
        var dlEntries = receipt!.Entries.Where(e => e.EventType == AuditEventTypes.Download).ToList();
        Assert.Contains(dlEntries, e => e.RedactedSummary.Contains("status=started", StringComparison.Ordinal));
        Assert.Contains(dlEntries, e => e.RedactedSummary.Contains("status=aborted", StringComparison.Ordinal));
        Assert.DoesNotContain(dlEntries, e => e.RedactedSummary.Contains("status=completed", StringComparison.Ordinal));
        Assert.Null(env.Coordinator.GetHostStatusSnapshot().ActiveExport);
        Assert.Null(env.Coordinator.GetHostStatusSnapshot().CompletedExports);
    }

    [Fact]
    public async Task Coordinator_MidExport_Revocation_AbortsCleanly_WithNoPartialSuccess()
    {
        byte[] bundleBytes = CreateDeterministicBytes(SupportHttpDispatcher.MaxExportChunkRawBytes * 3);
        var secondFrameGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sentFramesAfterExport = 0;
        bool exportStarted = false;

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });
        env.Relay.OnHostRestSendAsync = async () =>
        {
            if (!Volatile.Read(ref exportStarted))
                return;
            var n = Interlocked.Increment(ref sentFramesAfterExport);
            if (n == 2)
            {
                firstChunkSent.TrySetResult();
                await secondFrameGate.Task;
            }
        };

        var (console, localSessionId, sessionId) = await EstablishActiveSessionAsync(env);
        Volatile.Write(ref exportStarted, true);

        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));

        await firstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Push signed revocation notice from relay mid-export and wait for host to enter Ended before unblocking writer
        var revokeNotice = env.Api.MintRevocationNotice(sessionId, "rep_suspended", env.Clock.UtcNowUnixSeconds);
        await env.Relay.PushRevocationToHostAsync(sessionId, revokeNotice);
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.Ended, "entered Ended on mid-export revocation");
        secondFrameGate.TrySetResult();
        await env.WaitForEndedAsync();

        var receipt = env.AuditStore.LoadSession(localSessionId);
        Assert.NotNull(receipt);
        var dlEntries = receipt!.Entries.Where(e => e.EventType == AuditEventTypes.Download).ToList();
        Assert.Contains(dlEntries, e => e.RedactedSummary.Contains("status=started", StringComparison.Ordinal));
        Assert.DoesNotContain(dlEntries, e => e.RedactedSummary.Contains("status=completed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task H1_EndSessionBetweenLastChunkAndCompletionAudit_WaitsForAuditAppendBeforeFinalizeSession()
    {
        byte[] bundleBytes = CreateDeterministicBytes(4096);
        var enteredAuditHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAuditHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });
        env.Coordinator.OnBeforeExportCompletionAuditForTest = async () =>
        {
            enteredAuditHook.TrySetResult();
            await releaseAuditHook.Task;
        };

        var (console, localSessionId, _) = await EstablishActiveSessionAsync(env);
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));

        // Console receives 100% of the export
        var startRaw = await console.ReadNextSealedBytesAsync();
        var chunk0Raw = await console.ReadNextSealedBytesAsync();
        Assert.Equal(bundleBytes, VerifyWithWebReceiverRules(new[] { startRaw, chunk0Raw }, "support_bundle", SupportHttpDispatcher.MaxSupportBundleBytes));

        // Pause export right between last chunk and completion audit append, then customer ends session
        await enteredAuditHook.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var barrierReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Coordinator.OnExportAuditBarrierWaitForTest = () => barrierReached.TrySetResult();
        var endTask = env.Coordinator.EndSessionByCustomerAsync();
        await barrierReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseAuditHook.TrySetResult();
        await endTask;

        // Finalized receipt MUST contain both status=started and status=completed before session_end
        var receipt = env.AuditStore.LoadSession(localSessionId);
        Assert.NotNull(receipt);
        Assert.True(receipt!.IsClosed);
        var verify = AuditChainVerifier.VerifyChain(
            receipt.Entries,
            receipt.Checkpoints,
            env.DeviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true,
            requireTerminalEvent: true);
        Assert.True(verify.IsValid, verify.Error);
        var dlEntries = receipt.Entries.Where(e => e.EventType == AuditEventTypes.Download).ToList();
        Assert.Equal(2, dlEntries.Count);
        Assert.Contains("status=started", dlEntries[0].RedactedSummary);
        Assert.Contains("status=completed", dlEntries[1].RedactedSummary);
    }

    [Fact]
    public async Task H1_AuditFlushFailureBeforeExportStart_SendsNothing_AndEndsSession()
    {
        byte[] bundleBytes = CreateDeterministicBytes(4096);
        int hostFramesAfterExport = 0;
        bool exportRequested = false;

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(
            auditStoreFactory: (kp, root) => new FailingDownloadAuditStore(new LocalAuditChainStore(kp, protectedDataRoot: root)),
            mapExtraRoutes: app =>
            {
                app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                    .LocalhostOnly()
                    .SupportView();
            });
        env.Relay.OnHostRestSendAsync = () =>
        {
            if (Volatile.Read(ref exportRequested))
                Interlocked.Increment(ref hostFramesAfterExport);
            return Task.CompletedTask;
        };

        var (console, localSessionId, _) = await EstablishActiveSessionAsync(env);
        Volatile.Write(ref exportRequested, true);

        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));

        await env.WaitForEndedAsync();

        // Only possible frame sent is terminal session_end(audit_flush_failed); NEVER export_start or export_chunk
        var endDoc = await console.ReadNextSealedJsonAsync();
        Assert.Equal("session_end", endDoc.RootElement.GetProperty("t").GetString());
        Assert.Equal("audit_flush_failed", endDoc.RootElement.GetProperty("reason").GetString());

        var receipt = env.AuditStore.LoadSession(localSessionId);
        Assert.NotNull(receipt);
        Assert.DoesNotContain(receipt!.Entries, e => e.EventType == AuditEventTypes.Download);
    }

    [Fact]
    public async Task M1_MidExport_RevokedApiKid_And_LivenessDeadline_AbortCleanly()
    {
        // Part 1: Revoked K_api kid mid-export aborts and ends session
        byte[] bundleBytes = CreateDeterministicBytes(SupportHttpDispatcher.MaxExportChunkRawBytes * 3);
        var chunkGate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chunk0Sent1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sent1 = 0;
        bool started1 = false;

        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        }))
        {
            env.Relay.OnHostRestSendAsync = async () =>
            {
                if (!Volatile.Read(ref started1)) return;
                if (Interlocked.Increment(ref sent1) == 2)
                {
                    chunk0Sent1.TrySetResult();
                    await chunkGate1.Task;
                }
            };
            var (console, localSessionId, _) = await EstablishActiveSessionAsync(env);
            Volatile.Write(ref started1, true);

            await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
            {
                Id = 1,
                Method = "GET",
                Path = "/diagnostics/support-bundle/download",
            }));
            await chunk0Sent1.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Publish directory v2 revoking api-1 (without calling EvaluateDirectoryPolicyAsync yet, testing SendExportFrameGatedAsync directly)
            env.ApplyDirectoryUpdate(version: 2, revokedApiKids: ["api-1"]);
            chunkGate1.TrySetResult();

            await env.WaitForEndedAsync();
            var receipt = env.AuditStore.LoadSession(localSessionId);
            Assert.NotNull(receipt);
            var dlEntries1 = receipt!.Entries.Where(e => e.EventType == AuditEventTypes.Download).ToList();
            Assert.Contains(dlEntries1, e => e.RedactedSummary.Contains("status=started", StringComparison.Ordinal));
            Assert.Contains(dlEntries1, e => e.RedactedSummary.Contains("status=aborted", StringComparison.Ordinal));
            Assert.DoesNotContain(dlEntries1, e => e.RedactedSummary.Contains("status=completed", StringComparison.Ordinal));
        }

        // Part 2: Liveness deadline elapsed mid-export (while lease/idle/session remain valid) freezes session and aborts export
        var chunkGate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chunk0Sent2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sent2 = 0;
        bool started2 = false;

        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        }))
        {
            env.Relay.OnHostRestSendAsync = async () =>
            {
                if (!Volatile.Read(ref started2)) return;
                if (Interlocked.Increment(ref sent2) == 2)
                {
                    chunk0Sent2.TrySetResult();
                    await chunkGate2.Task;
                }
            };
            var (console, localSessionId, _) = await EstablishActiveSessionAsync(env);
            Volatile.Write(ref started2, true);

            await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
            {
                Id = 1,
                Method = "GET",
                Path = "/diagnostics/support-bundle/download",
            }));
            await chunk0Sent2.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Advance 35s: past 30s liveness deadline, but well within 180s lease and 600s idle timeout
            env.Clock.AdvanceSeconds(35);
            chunkGate2.TrySetResult();

            await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption, "frozen on liveness deadline mid-export");
            Assert.Null(env.Coordinator.GetHostStatusSnapshot().ActiveExport);
            var receipt = env.AuditStore.LoadSession(localSessionId);
            Assert.NotNull(receipt);
            Assert.DoesNotContain(receipt!.Entries, e => e.EventType == AuditEventTypes.Download && e.RedactedSummary.Contains("status=completed", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Section7_FreezeAndResumeMidExport_AbortsExport_ReleasesSlot_AndPreservesR4Quota()
    {
        byte[] bundleBytes = CreateDeterministicBytes(SupportHttpDispatcher.MaxExportChunkRawBytes * 2);
        var chunkGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chunk0Sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sent = 0;
        bool pauseFirstExport = true;
        bool started = false;

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });
        env.Relay.OnHostRestSendAsync = async () =>
        {
            if (!Volatile.Read(ref started) || !Volatile.Read(ref pauseFirstExport))
                return;
            if (Interlocked.Increment(ref sent) == 2)
            {
                chunk0Sent.TrySetResult();
                await chunkGate.Task;
            }
        };

        var (console, localSessionId, _) = await EstablishActiveSessionAsync(env);
        Volatile.Write(ref started, true);

        // Export #1 starts (consumes 1 of 2 bundle quota units on export_start), then relay drops mid-export
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));
        await chunk0Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await env.Relay.CloseRestHostFromRelayAsync(env.Api.LastRidRest!);
        chunkGate.TrySetResult();
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption, "frozen on relay drop mid-export");
        Assert.Null(env.Coordinator.GetHostStatusSnapshot().ActiveExport);

        // Resume into epoch 1 once host has reconnected on rid_rest
        Volatile.Write(ref pauseFirstExport, false);
        await env.WaitForAsync(() => env.Relay.HostConnectAttempts >= 2 && env.Relay.IsRestHostOpen(env.Api.LastRidRest!), "rest host reconnect");
        await console.ReconnectRestAsync(env.Relay);
        await console.CompleteResumptionAsync(epoch: 1);
        await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected, "active after resume");
        using var postResumeLiveness = await console.ReadNextSealedJsonAsync();
        Assert.Equal("liveness_challenge", postResumeLiveness.RootElement.GetProperty("t").GetString());

        // Export #2 succeeds after resumption (slot was released; quota now 2/2)
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 2,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));
        var s2 = await console.ReadNextSealedBytesAsync();
        var c20 = await console.ReadNextSealedBytesAsync();
        var c21 = await console.ReadNextSealedBytesAsync();
        Assert.Equal(bundleBytes, VerifyWithWebReceiverRules(new[] { s2, c20, c21 }, "support_bundle", SupportHttpDispatcher.MaxSupportBundleBytes));

        // Export #3 MUST be refused with 429 download_cap_exceeded (resumption did NOT reset R4 quota)
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 3,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));
        var refused = await console.ReadNextSealedJsonAsync();
        Assert.Equal(429, refused.RootElement.GetProperty("status").GetInt32());
        Assert.Contains("download_cap_exceeded", refused.RootElement.GetProperty("body").GetString());
    }

    [Fact]
    public async Task Section7_HardCaps_WorstCasePlusBase64_Non2xxError_AndStatusRouteJson()
    {
        bool failHandler = true;
        bool oversizeReport = false;
        byte[] plusDensePayload = new byte[SupportHttpDispatcher.MaxExportChunkRawBytes];
        Array.Fill(plusDensePayload, (byte)0xFB); // 0xFB repeated -> 100% '+' in standard Base64

        await using var host = await ExportDispatcherHost.CreateAsync(app =>
        {
            app.MapGet("/diagnostics/report.pdf", () =>
            {
                if (failHandler)
                    return Results.Problem("boom", statusCode: StatusCodes.Status500InternalServerError);
                if (oversizeReport)
                    return Results.Bytes(new byte[SupportHttpDispatcher.MaxDiagnosticsReportBytes + 1], "application/pdf");
                return Results.Bytes(plusDensePayload, "application/pdf");
            }).LocalhostOnly().SupportView();
        });

        // 1. Non-2xx handler error before export_start -> bounded 500, slot released, 0 quota consumed
        var errFrames = new List<byte[]>();
        var errOut = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 1, Method = "GET", Path = "/diagnostics/report.pdf" },
            host.Principal,
            leaseMaxBytes: 100L * 1024 * 1024,
            sendFrameAsync: (f, _) => { errFrames.Add(f); return Task.FromResult(true); });
        Assert.Equal(SupportExportOutcomeStatus.RejectedBeforeStart, errOut.Status);
        Assert.Empty(errFrames);
        Assert.Equal(500, errOut.ErrorResponse!.Response.Status);

        // 2. Hard 16 MiB report cap enforced even when leaseMaxBytes is 100 MiB (slot released, 0 quota consumed)
        failHandler = false;
        oversizeReport = true;
        var capFrames = new List<byte[]>();
        var capOut = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 2, Method = "GET", Path = "/diagnostics/report.pdf" },
            host.Principal,
            leaseMaxBytes: 100L * 1024 * 1024,
            sendFrameAsync: (f, _) => { capFrames.Add(f); return Task.FromResult(true); });
        Assert.Equal(SupportExportOutcomeStatus.RejectedBeforeStart, capOut.Status);
        Assert.Empty(capFrames);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, capOut.ErrorResponse!.Response.Status);
        Assert.Equal("{\"error\":\"export_too_large\"}", capOut.ErrorResponse.Response.Body);

        // 3. Worst-case '+'-dense Base64 (184,320 bytes of 0xFB) stays strictly <= 262,116 bytes and decodes cleanly
        oversizeReport = false;
        var denseFrames = new List<byte[]>();
        var denseOut = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 3, Method = "GET", Path = "/diagnostics/report.pdf" },
            host.Principal,
            leaseMaxBytes: 100L * 1024 * 1024,
            sendFrameAsync: (f, _) => { denseFrames.Add(f); return Task.FromResult(true); });
        Assert.Equal(SupportExportOutcomeStatus.Completed, denseOut.Status);
        Assert.Equal(2, denseFrames.Count);
        Assert.True(denseFrames[1].Length <= SupportHttpDispatcher.MaxPlaintextFrameBytes);
        Assert.Equal(plusDensePayload, VerifyWithWebReceiverRules(denseFrames, "diagnostics_report", 100L * 1024 * 1024));

        // 4. Max-value export_start envelope size is well within 262,116 bytes
        var maxStart = AssistControlMessages.SerializeExportStart(
            Guid.NewGuid().ToString("D"),
            "diagnostics_report",
            long.MaxValue,
            uint.MaxValue,
            new string('f', 64));
        Assert.True(maxStart.Length <= SupportHttpDispatcher.MaxPlaintextFrameBytes);

        // 5. GET /assist/status DTO AOT JSON serialization includes activeExport and completedExports
        var exportId = Guid.NewGuid().ToString("D");
        var statusDto = new AssistStatusResponse(
            State: "active_connected",
            LocalSessionId: Guid.NewGuid().ToString("D"),
            SessionId: Guid.NewGuid().ToString("D"),
            BrandId: "ibuypower",
            BrandName: "iBUYPOWER",
            DisplayCode: null,
            OfferRemainingSeconds: 0,
            RepDisplayName: "Jane D.",
            RepId: "rep-1",
            ElapsedSeconds: 42,
            RemainingSessionSeconds: 3558,
            Mode: "view_only",
            CanExtend: true,
            Extended: false,
            ActiveExport: new AssistExportActivityDto(exportId, "support_bundle", "in_progress", 12345, new string('a', 64), 1000, null),
            CompletedExports: new List<AssistExportActivityDto>
            {
                new(exportId, "diagnostics_report", "completed", 4096, new string('b', 64), 900, 950),
            });
        var json = JsonSerializer.Serialize(statusDto, AssistRouteJsonContext.Default.AssistStatusResponse);
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal("in_progress", parsed.RootElement.GetProperty("activeExport").GetProperty("status").GetString());
        Assert.Equal("support_bundle", parsed.RootElement.GetProperty("activeExport").GetProperty("kind").GetString());
        Assert.Equal("completed", parsed.RootElement.GetProperty("completedExports")[0].GetProperty("status").GetString());
        Assert.Equal(4096, parsed.RootElement.GetProperty("completedExports")[0].GetProperty("totalBytes").GetInt64());
    }

    [Fact]
    public async Task Section6_Hard64MiBBundleCap_And_SupportBundleCancellationToken()
    {
        // 1. Stream 64 MiB + 1 byte without allocating 64 MiB in the handler; verify 413 export_too_large and 0 quota consumed
        await using var host = await ExportDispatcherHost.CreateAsync(app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", async (HttpContext ctx) =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "application/zip";
                var block = new byte[64 * 1024];
                int remaining = SupportHttpDispatcher.MaxSupportBundleBytes + 1;
                while (remaining > 0)
                {
                    var take = Math.Min(block.Length, remaining);
                    await ctx.Response.Body.WriteAsync(block.AsMemory(0, take), ctx.RequestAborted);
                    remaining -= take;
                }
            }).LocalhostOnly().SupportView();
        });

        var frames = new List<byte[]>();
        var overRes = await host.Dispatcher.DispatchChunkedExportAsync(
            new RelayHttpRequest { Id = 1, Method = "GET", Path = "/diagnostics/support-bundle/download" },
            host.Principal,
            leaseMaxBytes: 128L * 1024 * 1024,
            sendFrameAsync: (f, _) => { frames.Add(f); return Task.FromResult(true); });
        Assert.Equal(SupportExportOutcomeStatus.RejectedBeforeStart, overRes.Status);
        Assert.Empty(frames);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, overRes.ErrorResponse!.Response.Status);
        Assert.Equal("{\"error\":\"export_too_large\"}", overRes.ErrorResponse.Response.Body);

        // 2. SupportBundleBuilder.Build honors CancellationToken
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            SupportBundleBuilder.Build(new SupportBundleBuilder.Sources(), cts.Token));
    }

    [Fact]
    public async Task H3_FreezeDuringBundleBuild_And_FreezeDuringStartFlush_LeaveSessionResumable()
    {
        // Part 1: Freeze during bundle build (before onExportStartAsync runs) leaves session FrozenForResumption (NOT Ended)
        var buildEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var buildRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool pauseBuild = true;
        byte[] bundleBytes = CreateDeterministicBytes(4096);

        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", async () =>
            {
                if (Volatile.Read(ref pauseBuild))
                {
                    buildEntered.TrySetResult();
                    await buildRelease.Task;
                }
                return Results.Bytes(bundleBytes, "application/zip");
            }).LocalhostOnly().SupportView();
        }))
        {
            var (console, _, _) = await EstablishActiveSessionAsync(env);
            await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
            {
                Id = 1,
                Method = "GET",
                Path = "/diagnostics/support-bundle/download",
            }));
            await buildEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Relay drops while bundle is building -> FrozenForResumption
            await env.Relay.CloseRestHostFromRelayAsync(env.Api.LastRidRest!);
            await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption, "frozen while bundle building");
            buildRelease.TrySetResult();
            await env.WaitForAsync(() => !env.Coordinator.HasActiveExportTasksForTest, "export task exited after freeze");

            // Must still be FrozenForResumption (NOT terminated with audit_flush_failed) and resumable
            Assert.Equal(AssistProtocolState.FrozenForResumption, env.Coordinator.State);
            Volatile.Write(ref pauseBuild, false);
            await env.WaitForAsync(() => env.Relay.HostConnectAttempts >= 2 && env.Relay.IsRestHostOpen(env.Api.LastRidRest!), "rest host reconnect");
            await console.ReconnectRestAsync(env.Relay);
            await console.CompleteResumptionAsync(epoch: 1);
            await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected, "active after resume");
        }

        // Part 2: Freeze during onExportStartAsync leaves session FrozenForResumption (NOT Ended)
        var startAuditEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startAuditRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool pauseStartAudit = true;

        await using (var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        }))
        {
            env.Coordinator.OnBeforeExportStartAuditForTest = async () =>
            {
                if (Volatile.Read(ref pauseStartAudit))
                {
                    startAuditEntered.TrySetResult();
                    await startAuditRelease.Task;
                }
            };
            var (console, _, _) = await EstablishActiveSessionAsync(env);
            await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
            {
                Id = 1,
                Method = "GET",
                Path = "/diagnostics/support-bundle/download",
            }));
            await startAuditEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await env.Relay.CloseRestHostFromRelayAsync(env.Api.LastRidRest!);
            await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.FrozenForResumption, "frozen during export start audit");
            startAuditRelease.TrySetResult();
            await env.WaitForAsync(() => !env.Coordinator.HasActiveExportTasksForTest, "export task exited after freeze");

            Assert.Equal(AssistProtocolState.FrozenForResumption, env.Coordinator.State);
            Volatile.Write(ref pauseStartAudit, false);
            await env.WaitForAsync(() => env.Relay.HostConnectAttempts >= 2 && env.Relay.IsRestHostOpen(env.Api.LastRidRest!), "rest host reconnect");
            await console.ReconnectRestAsync(env.Relay);
            await console.CompleteResumptionAsync(epoch: 1);
            await env.WaitForAsync(() => env.Coordinator.State == AssistProtocolState.ActiveConnected, "active after resume");
        }
    }

    [Fact]
    public async Task Section6_MidExport_GlobalKillSwitch_AbortsAndRecordsStatusAborted()
    {
        byte[] bundleBytes = CreateDeterministicBytes(SupportHttpDispatcher.MaxExportChunkRawBytes * 3);
        var chunkGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chunk0Sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sent = 0;
        bool started = false;

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });
        env.Relay.OnHostRestSendAsync = async () =>
        {
            if (!Volatile.Read(ref started)) return;
            if (Interlocked.Increment(ref sent) == 2)
            {
                chunk0Sent.TrySetResult();
                await chunkGate.Task;
            }
        };

        var (console, localSessionId, _) = await EstablishActiveSessionAsync(env);
        Volatile.Write(ref started, true);
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));
        await chunk0Sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        env.ApplyDirectoryUpdate(version: 2, globalKillSwitch: true);
        chunkGate.TrySetResult();

        await env.WaitForEndedAsync();
        var receipt = env.AuditStore.LoadSession(localSessionId);
        Assert.NotNull(receipt);
        var dlEntries = receipt!.Entries.Where(e => e.EventType == AuditEventTypes.Download).ToList();
        Assert.Contains(dlEntries, e => e.RedactedSummary.Contains("status=started", StringComparison.Ordinal));
        Assert.Contains(dlEntries, e => e.RedactedSummary.Contains("status=aborted", StringComparison.Ordinal));
        Assert.DoesNotContain(dlEntries, e => e.RedactedSummary.Contains("status=completed", StringComparison.Ordinal));
    }

    [Fact]
    public void H2_ErrorReporter_ScrubLog_And_WriteCrashFile_RedactMarkedValuesBeforeCapTail()
    {
        var exWithLeak = new UnauthorizedAccessException("Access to 'EldenRing.json'\nSecond line SecretApp.exe");
        var markedGame = Nexus.Service.Platform.ServiceLog.Redactable("game", "Elden Ring\nNightreign");
        var markedEx = Nexus.Service.Platform.ServiceLog.RedactableException(exWithLeak);
        var sampleLog = $"2026-12-16T12:00:00.000Z INF [game-reports] saved {markedGame} (100 s)\n"
            + $"2026-12-16T12:00:01.000Z WRN [process-info] resolve failed: {markedEx}\n";

        var scrubbed = Nexus.Service.Telemetry.ErrorReporter.ScrubLog(sampleLog, "MY-PC", "alice");
        Assert.DoesNotContain("«r1:", scrubbed);
        Assert.DoesNotContain("Elden Ring", scrubbed);
        Assert.DoesNotContain("Nightreign", scrubbed);
        Assert.DoesNotContain("EldenRing.json", scrubbed);
        Assert.DoesNotContain("SecretApp.exe", scrubbed);
        Assert.Contains("<redacted-game>", scrubbed);
        Assert.Contains("UnauthorizedAccessException (0x", scrubbed);

        // Also exercise WriteCrashFile end-to-end with ServiceLog.RecentLines()
        var crashFile = Path.Combine(Path.GetTempPath(), "nexus-crash-r1-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Nexus.Service.Platform.ServiceLog.Info($"[game-reports] saved {markedGame} (99 s)");
            Nexus.Service.Telemetry.ErrorReporter.WriteCrashFile(new InvalidOperationException($"boom {markedGame}"), crashFile);
            var json = File.ReadAllText(crashFile);
            Assert.DoesNotContain("«r1:", json);
            Assert.DoesNotContain("Elden Ring", json);
            Assert.DoesNotContain("Nightreign", json);
        }
        finally
        {
            try { File.Delete(crashFile); } catch { }
        }
    }

    private static async Task<(AssistSessionEndToEndTests.TestAssistConsole Console, string LocalSessionId, string SessionId)> EstablishActiveSessionAsync(
        AssistSessionEndToEndTests.TestHarness env)
    {
        var offerRes = await env.Coordinator.StartOfferAsync("com.ibuypower.control");
        Assert.True(offerRes.Succeeded, offerRes.FailureReason);
        Assert.NotNull(offerRes.Code);

        var digits = offerRes.Code!.DisplayCode.Replace(" ", "");
        var prs = digits[4..];
        var console = env.CreateConsole(offerRes.Code.SessionId, offerRes.Code.Locator4);

        await console.CompleteInitialHandshakeAsync(prs);
        await env.WaitForIdentityPromptAsync();
        Assert.NotNull(env.NativeApproval.LastPrompt);

        var approved = await env.Coordinator.SubmitIdentityDecisionAsync(env.NativeApproval.LastPrompt!.ApprovalId, allowed: true);
        Assert.True(approved);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        // Drain identity_decision and initial liveness_challenge
        using var idDoc = await console.ReadNextSealedJsonAsync();
        Assert.Equal("identity_decision", idDoc.RootElement.GetProperty("t").GetString());
        using var liveDoc = await console.ReadNextSealedJsonAsync();
        Assert.Equal("liveness_challenge", liveDoc.RootElement.GetProperty("t").GetString());
        var prevLivenessDeadline = env.Coordinator.LivenessDeadlineMonoSeconds;
        await console.SendLivenessResponseAsync(
            liveDoc.RootElement.GetProperty("epoch").GetUInt32(),
            liveDoc.RootElement.GetProperty("challenge_id").GetString()!,
            liveDoc.RootElement.GetProperty("nonce").GetString()!);
        await env.WaitForAsync(() => env.Coordinator.LivenessDeadlineMonoSeconds > prevLivenessDeadline, "initial liveness_response processed");

        return (console, offerRes.LocalSessionId!, offerRes.Code.SessionId);
    }

    [Fact]
    public void R1_SupportSessionBundle_DefaultDenyLogTagFilter_MultiLineMarkers_AndLocalPreservation()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "nexus-r1-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            var serviceLogPath = Path.Combine(tmpDir, "nexus-service.log");
            var multiLineEx = new UnauthorizedAccessException("Line1 'EldenRing.json'\r\nLine2 SecretApp.exe");
            var logLines = string.Join('\n', new[]
            {
                // Allowed hardware tag + continuation line -> KEPT in session downloads, with any Redactable marker redacted
                $"2026-12-16T11:55:00.000Z INF [cooling] fan curve active for {Nexus.Service.Platform.ServiceLog.Redactable("user.bad:kind!", "Multi\nLine»Val")}",
                "  cooling continuation line ok",
                // Allowed tag with multi-line RedactableException -> single-line on disk, reduced to type+HResult in session download
                $"2026-12-16T11:55:00.500Z WRN [lhm] read failed: {Nexus.Service.Platform.ServiceLog.RedactableException(multiLineEx)}",
                // Allowed tag with unterminated marker (e.g. crash-truncated line) -> defense-in-depth redacts to EOL
                "2026-12-16T11:55:00.700Z WRN [lhm] truncated «r1:app|TruncatedSecretApp",
                // Excluded tags + continuation lines -> DROPPED in session downloads, KEPT in local bundles
                $"2026-12-16T11:55:01.000Z INF [game-reports] saved {Nexus.Service.Platform.ServiceLog.Redactable("game", "Elden Ring Nightreign")} (342 s)",
                "  game-reports continuation leaking SecretLevelName",
                $"2026-12-16T11:55:02.000Z INF [process-actions] kill requested name={Nexus.Service.Platform.ServiceLog.Redactable("process", "League of Legends.exe")} killed=1 failed=0",
                "2026-12-16T11:55:03.000Z INF [recent-apps] launch C:\\Games\\SecretGame.exe failed",
                "2026-12-16T11:55:04.000Z INF [app-error] ThirdPartySdkApp: custom author text",
                "2026-12-16T11:55:05.000Z INF [wallpaper-mac] sips exit=1 for FamilyPhoto.jpg",
                "2026-12-16T11:55:06.000Z INF [browser] opened https://private.example.com/doc via /usr/bin/brave-browser",
                // Unknown / unclassified tag + continuation line -> DROPPED by default-deny in session downloads
                "2026-12-16T11:55:07.000Z INF [brand-new-unknown-tag] leaked SomeNewApp.exe",
                "  unknown tag continuation line",
                // Untagged entry + continuation line -> DROPPED by default-deny in session downloads
                "2026-12-16T11:55:08.000Z INF untagged message leaking UntaggedSecret.exe",
                "  untagged continuation line",
            });
            File.WriteAllText(serviceLogPath, logLines);

            var incidents = new IncidentsResponse
            {
                Supported = true,
                Incidents = new List<DiagnosticIncident>
                {
                    new()
                    {
                        Source = DiagnosticEventCatalog.SourceAppCrash,
                        App = new DiagnosticAppInfo { Name = "Nexus.exe", Path = @"C:\Program Files\Nexus\Nexus.exe" },
                    },
                },
            };

            // 1. Session download (IsSupportSession = true) -> default-deny drops excluded/unknown/untagged + continuations; redacts markers in allowed tags
            var sessionZip = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
            {
                LogsDirectory = tmpDir,
                Incidents = incidents,
                NowUtc = now,
                IsSupportSession = true,
            });
            var sessionLog = ReadZipEntry(sessionZip, SupportBundleBuilder.ServiceLogEntry);
            var sessionIncidents = ReadZipEntry(sessionZip, "diagnostics/incidents.json");

            Assert.Contains("[cooling] fan curve active for <redacted-userbadkind>", sessionLog);
            Assert.Contains("cooling continuation line ok", sessionLog);
            Assert.Contains("[lhm] read failed: UnauthorizedAccessException (0x", sessionLog);
            Assert.Contains("[lhm] truncated <redacted-app>", sessionLog);
            Assert.DoesNotContain("Multi", sessionLog);
            Assert.DoesNotContain("EldenRing.json", sessionLog);
            Assert.DoesNotContain("SecretApp.exe", sessionLog);
            Assert.DoesNotContain("TruncatedSecretApp", sessionLog);
            Assert.DoesNotContain("Elden Ring Nightreign", sessionLog);
            Assert.DoesNotContain("SecretLevelName", sessionLog);
            Assert.DoesNotContain("League of Legends.exe", sessionLog);
            Assert.DoesNotContain("SecretGame.exe", sessionLog);
            Assert.DoesNotContain("ThirdPartySdkApp", sessionLog);
            Assert.DoesNotContain("FamilyPhoto.jpg", sessionLog);
            Assert.DoesNotContain("private.example.com", sessionLog);
            Assert.DoesNotContain("SomeNewApp.exe", sessionLog);
            Assert.DoesNotContain("unknown tag continuation", sessionLog);
            Assert.DoesNotContain("UntaggedSecret.exe", sessionLog);
            Assert.DoesNotContain("untagged continuation", sessionLog);
            Assert.DoesNotContain("«r1:", sessionLog);
            Assert.Contains("Nexus.exe", sessionIncidents);

            // 2. Local user-saved bundle (IsSupportSession = false) -> keeps ALL tags & unwraps markers verbatim
            var localZip = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
            {
                LogsDirectory = tmpDir,
                Incidents = incidents,
                NowUtc = now,
                IsSupportSession = false,
            });
            var localLog = ReadZipEntry(localZip, SupportBundleBuilder.ServiceLogEntry);
            Assert.DoesNotContain("«r1:", localLog);
            Assert.Contains("[cooling] fan curve active for Multi Line>Val", localLog);
            Assert.Contains("Line1 'EldenRing.json' Line2 SecretApp.exe", localLog);
            Assert.Contains("[game-reports] saved Elden Ring Nightreign (342 s)", localLog);
            Assert.Contains("League of Legends.exe", localLog);
            Assert.Contains("SomeNewApp.exe", localLog);
            Assert.Contains("UntaggedSecret.exe", localLog);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void R1_AllLogTagsInSrcAreClassified_AndUntaggedCallsAreExcludedByDefault()
    {
        // 1. Allowed and Excluded sets must be strictly disjoint
        var overlap = SupportSessionLogTagPolicy.AllowedTags.Intersect(SupportSessionLogTagPolicy.ExcludedTags, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Empty(overlap);

        // 2. Scan ALL of src/**/*.cs for every ServiceLog (including Debug), Console.WriteLine,
        //    Console.Error.WriteLine, Console.Out.WriteLine, HelperLog, LogLineFormat.Line, and ILogger<T> category
        var repoRoot = FindRepoRoot();
        var srcDir = Path.Combine(repoRoot, "src");

        var callRegex = new Regex(
            @"(?:ServiceLog\.(?:Info|Warn|Error|Debug)|(?:System\.)?Console\.(?:(?:Error|Out)\.)?WriteLine|HelperLog\.(?:Info|Warn|Error|Debug)|Log(?:Information|Warning|Error|Debug|Trace|Critical))\s*\(",
            RegexOptions.CultureInvariant);
        var firstStringRegex = new Regex(@"(?:\$@|@\$|\$|@)?""((?:[^""\\]|\\.|"""")*)""", RegexOptions.CultureInvariant);
        var bracketTagRegex = new Regex(@"^\[([^\]]+)\]", RegexOptions.CultureInvariant);
        var logLineFormatRegex = new Regex(@"LogLineFormat\.Line\s*\([^,]+,[^,]+,\s*""([^""]+)""", RegexOptions.CultureInvariant);
        var iLoggerRegex = new Regex(@"ILogger<\s*([A-Za-z0-9_.]+)\s*>", RegexOptions.CultureInvariant);
        var constTagRegex = new Regex(@"\b(?:const|static\s+readonly)\s+string\s+\w+\s*=\s*""\[([A-Za-z0-9_./:-]+)\][^""]*""", RegexOptions.CultureInvariant);

        var discoveredTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var text = File.ReadAllText(file);

            foreach (Match m in logLineFormatRegex.Matches(text))
            {
                var tag = m.Groups[1].Value;
                discoveredTags.TryAdd(tag, rel);
            }

            foreach (Match m in iLoggerRegex.Matches(text))
            {
                var kebab = Nexus.Service.Platform.LogLineFormat.Kebab(m.Groups[1].Value);
                discoveredTags.TryAdd(kebab, $"{rel} (ILogger<{m.Groups[1].Value}>)");
            }

            foreach (Match m in constTagRegex.Matches(text))
            {
                discoveredTags.TryAdd(m.Groups[1].Value, $"{rel} (const tag)");
            }

            foreach (Match m in callRegex.Matches(text))
            {
                var startIdx = m.Index + m.Length;
                var takeLen = Math.Min(240, text.Length - startIdx);
                var snippet = text.Substring(startIdx, takeLen);
                var sm = firstStringRegex.Match(snippet);
                if (!sm.Success)
                    continue;

                var literal = sm.Groups[1].Value.TrimStart();
                if (literal.StartsWith('['))
                {
                    var tm = bracketTagRegex.Match(literal);
                    if (tm.Success && !tm.Groups[1].Value.Contains('{'))
                    {
                        discoveredTags.TryAdd(tm.Groups[1].Value, rel);
                    }
                }
                else if (literal.StartsWith('{') && literal.Contains("IntegrityLog", StringComparison.Ordinal))
                {
                    discoveredTags.TryAdd("install-integrity", rel);
                }
            }
        }

        var unclassified = discoveredTags
            .Where(kv => !SupportSessionLogTagPolicy.IsClassifiedTag(kv.Key))
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"[{kv.Key}] ({kv.Value})")
            .ToList();

        Assert.True(
            unclassified.Count == 0,
            "Unclassified log tags found in src/ (classify each as Allowed or Excluded in SupportSessionLogTagPolicy.cs):\n"
            + string.Join('\n', unclassified));

        // 3. Verify untagged and unknown lines are excluded by default
        Assert.False(SupportSessionLogTagPolicy.IsAllowedTag(string.Empty));
        Assert.False(SupportSessionLogTagPolicy.IsAllowedTag("never-classified-tag"));
    }

    [Fact]
    public void Integration_M1_M2_StartupSnapshot_FilteredInSessionDownloads_AndMarkedValuesRedacted()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"nexus-m1-m2-{Guid.NewGuid():N}");
        var logsDir = Path.Combine(tempRoot, "logs");
        Directory.CreateDirectory(logsDir);
        try
        {
            var markedPath = Nexus.Service.Platform.ServiceLog.Redactable("path", @"D:\Personal\alice-vacation.png");
            var markedHue = Nexus.Service.Platform.ServiceLog.Redactable("name", "Alice's Bedroom");
            var markedQmk = Nexus.Service.Platform.ServiceLog.Redactable("name", "Alice's Custom MacroPad");
            var markedEx = Nexus.Service.Platform.ServiceLog.RedactableException(new IOException("Access denied: https://private.example.com/secret"));

            var snapshot = string.Join("\n", new[]
            {
                "2026-12-16T00:00:01.000Z INF [startup-diagnostics] ===== Nexus startup snapshot =====",
                "2026-12-16T00:00:01.005Z INF [process-monitor] active window='Secret Tax Return.pdf'",
                "  continuation line of excluded process-monitor",
                "2026-12-16T00:00:01.010Z INF [store] installed appId=com.private.sdkapp path=/opt/secret",
                "2026-12-16T00:00:01.015Z INF [inputter-mac] keystroke SecretHotkey",
                "untagged stray line inside startup window",
                "2026-12-16T00:00:01.020Z INF [startup-diagnostics] CPU: Ryzen 9 9950X",
                $"2026-12-16T00:00:01.025Z WRN [nexus2-import] dock tile image not found: {markedPath}",
                $"2026-12-16T00:00:01.030Z INF [hue-entertainment] streaming '{markedHue}' (4 channels mapped)",
                $"2026-12-16T00:00:01.035Z WRN [helper-client] handle failed for type=open-url: {markedEx}",
                $"2026-12-16T00:00:01.040Z WRN [openrgb-proc] skipping QMK registration '{markedQmk}': usb_vid/usb_pid must be 16-bit hex",
                "2026-12-16T00:00:01.050Z INF [startup-diagnostics] ===== end snapshot =====",
            });

            SupportBundleBuilder.Sources MakeSources(bool isSupportSession) => new()
            {
                Info = new SupportInfo { Version = "1.0.0", Os = "macOS" },
                LogsDirectory = logsDir,
                OpenRgbConfigDirectory = Path.Combine(tempRoot, "openrgb"),
                UpdatesDirectory = Path.Combine(tempRoot, "updates"),
                StartupSnapshot = snapshot,
                UserNames = new[] { "alice" },
                MachineName = "TEST-PC",
                NowUtc = new DateTime(2026, 12, 16, 1, 0, 0, DateTimeKind.Utc),
                IsSupportSession = isSupportSession,
            };

            // Session download: filters excluded/untagged lines and redacts marked values
            var sessionZip = SupportBundleBuilder.Build(MakeSources(isSupportSession: true));
            using (var ms = new MemoryStream(sessionZip))
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read))
            {
                using var reader = new StreamReader(zip.GetEntry("system-profile.txt")!.Open());
                var content = reader.ReadToEnd();
                Assert.Contains("[startup-diagnostics] ===== Nexus startup snapshot =====", content);
                Assert.Contains("[startup-diagnostics] CPU: Ryzen 9 9950X", content);
                Assert.Contains("[startup-diagnostics] ===== end snapshot =====", content);
                Assert.DoesNotContain("Secret Tax Return.pdf", content);
                Assert.DoesNotContain("continuation line of excluded process-monitor", content);
                Assert.DoesNotContain("com.private.sdkapp", content);
                Assert.DoesNotContain("SecretHotkey", content);
                Assert.DoesNotContain("untagged stray line", content);
                Assert.Contains("<redacted-path>", content);
                Assert.DoesNotContain("alice-vacation.png", content);
                Assert.Contains("<redacted-name>", content);
                Assert.DoesNotContain("Alice's Bedroom", content);
                Assert.DoesNotContain("Alice's Custom MacroPad", content);
                Assert.Contains("IOException (0x", content);
                Assert.DoesNotContain("Access denied", content);
                Assert.DoesNotContain("private.example.com", content);
            }

            // Local bundle: preserves all snapshot lines and unwraps markers verbatim
            var localZip = SupportBundleBuilder.Build(MakeSources(isSupportSession: false));
            using (var ms = new MemoryStream(localZip))
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read))
            {
                using var reader = new StreamReader(zip.GetEntry("system-profile.txt")!.Open());
                var content = reader.ReadToEnd();
                Assert.Contains("Secret Tax Return.pdf", content);
                Assert.Contains("com.private.sdkapp", content);
                Assert.Contains("SecretHotkey", content);
                Assert.Contains("alice-vacation.png", content);
                Assert.Contains("Alice's Bedroom", content);
                Assert.Contains("Alice's Custom MacroPad", content);
                Assert.Contains("private.example.com", content);
                Assert.DoesNotContain("«r1:", content);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Integration_M3_ConcurrentExtendAndExport_AuditOrderStaysMonotonicAndSessionSurvives()
    {
        var bundleBytes = new byte[64 * 1024];
        for (int i = 0; i < bundleBytes.Length; i++)
            bundleBytes[i] = (byte)((i * 31 + 0x33) & 0xFF);
        var exportEnteredStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exportReleaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var env = await AssistSessionEndToEndTests.TestHarness.CreateAsync(mapExtraRoutes: app =>
        {
            app.MapGet("/diagnostics/support-bundle/download", () => Results.Bytes(bundleBytes, "application/zip"))
                .LocalhostOnly()
                .SupportView();
        });

        var (console, localSessionId, _) = await EstablishActiveSessionAsync(env);
        env.Coordinator.OnBeforeExportStartAuditForTest = async () =>
        {
            exportEnteredStart.TrySetResult();
            await exportReleaseStart.Task;
        };

        // Start a diagnostics bundle export and pause right before its start-audit append.
        await console.SendSealedAsync(AssistControlMessages.SerializeRelayHttpRequest(new RelayHttpRequest
        {
            Id = 1,
            Method = "GET",
            Path = "/diagnostics/support-bundle/download",
        }));
        await exportEnteredStart.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Concurrently run ExtendSessionByCustomerAsync while releasing the export start-audit append
        // and advancing the clock so any unsynchronized monotonic timestamp sampling would collide.
        var extendTask = Task.Run(() => env.Coordinator.ExtendSessionByCustomerAsync());
        exportReleaseStart.TrySetResult();
        env.Clock.AdvanceSeconds(1);

        var extendResult = await extendTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(extendResult.Succeeded, extendResult.FailureReason ?? "Extension failed");

        // Drain interleaved extension_approved (if emitted alongside export frames) and collect export_start + export_chunk.
        var exportFrames = new List<byte[]>();
        while (exportFrames.Count < 2)
        {
            var raw = await console.ReadNextSealedBytesAsync();
            using var doc = JsonDocument.Parse(raw);
            var t = doc.RootElement.GetProperty("t").GetString();
            if (t is "export_start" or "export_chunk")
                exportFrames.Add(raw);
        }
        var decoded = VerifyWithWebReceiverRules(
            exportFrames,
            "support_bundle",
            SupportHttpDispatcher.MaxSupportBundleBytes);
        Assert.Equal(bundleBytes, decoded);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        await env.WaitForAsync(() =>
        {
            var snap = env.Coordinator.GetHostStatusSnapshot();
            return snap.ActiveExport is null && snap.CompletedExports is { Count: 1 };
        }, "export completed");

        await env.Coordinator.EndSessionByCustomerAsync();
        await env.WaitForEndedAsync();

        var receipt = env.AuditStore.LoadSession(localSessionId);
        Assert.NotNull(receipt);
        Assert.True(receipt!.IsClosed);
        var verify = AuditChainVerifier.VerifyChain(
            receipt.Entries,
            receipt.Checkpoints,
            env.DeviceKey.PublicKeySpkiDer.Span,
            requireFinalCheckpoint: true,
            requireTerminalEvent: true);
        Assert.True(verify.IsValid, verify.Error);
        Assert.Contains(receipt.Entries, e => e.EventType == AuditEventTypes.SessionExtended);
        Assert.Contains(receipt.Entries, e => e.EventType == AuditEventTypes.Download && e.RedactedSummary.Contains("status=started", StringComparison.Ordinal));
        Assert.Contains(receipt.Entries, e => e.EventType == AuditEventTypes.Download && e.RedactedSummary.Contains("status=completed", StringComparison.Ordinal));

        for (int i = 1; i < receipt.Entries.Count; i++)
        {
            Assert.True(
                receipt.Entries[i].TimestampMonoMs >= receipt.Entries[i - 1].TimestampMonoMs,
                $"Non-monotonic audit timestamps at index {i}: {receipt.Entries[i].TimestampMonoMs} < {receipt.Entries[i - 1].TimestampMonoMs}");
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Nexus.Service.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate Nexus.Service.csproj from test base directory.");
    }

    private sealed class FailingDownloadAuditStore : ILocalAuditChainStore
    {
        private readonly ILocalAuditChainStore _inner;
        public FailingDownloadAuditStore(ILocalAuditChainStore inner) => _inner = inner;
        public string AuditDirectoryPath => _inner.AuditDirectoryPath;
        public bool IsChainIntegrityCompromised => _inner.IsChainIntegrityCompromised;
        public IReadOnlyList<string> CompromisedSessionFiles => _inner.CompromisedSessionFiles;
        public AuditSessionReceipt StartSession(string localSessionId, AuditEntryInput initialEntry) => _inner.StartSession(localSessionId, initialEntry);
        public AuditEntry Append(string localSessionId, AuditEntryInput entry, bool forceCheckpoint = false)
        {
            if (string.Equals(entry.EventType, AuditEventTypes.Download, StringComparison.Ordinal))
                throw new IOException("Simulated disk-full audit flush failure.");
            return _inner.Append(localSessionId, entry, forceCheckpoint);
        }
        public AuditSessionReceipt FinalizeSession(string localSessionId, ulong timestampMonoMs, ulong timestampUtcMs, string sessionId, byte[]? transcriptHash, string endReason, uint grantEpoch = 0)
            => _inner.FinalizeSession(localSessionId, timestampMonoMs, timestampUtcMs, sessionId, transcriptHash, endReason, grantEpoch);
        public AuditSessionReceipt? LoadSession(string localSessionId) => _inner.LoadSession(localSessionId);
        public IReadOnlyList<AuditSessionReceipt> ListSessions() => _inner.ListSessions();
        public byte[] ExportReceiptJson(string localSessionId) => _inner.ExportReceiptJson(localSessionId);
        public IReadOnlyList<string> RecoverUnclosedSessions(ulong timestampMonoMs, ulong timestampUtcMs) => _inner.RecoverUnclosedSessions(timestampMonoMs, timestampUtcMs);
    }

    /// <summary>
    /// Exact C# mirror of nexus-web's SupportRestClient.handleExportStart + handleExportChunk
    /// (src/assist/console/supportRestClient.ts) for byte-level protocol interoperability verification.
    /// </summary>
    private static byte[] VerifyWithWebReceiverRules(
        IReadOnlyList<byte[]> plaintextFrames,
        string expectedKind,
        long leaseMaxBytes)
    {
        Assert.True(plaintextFrames.Count >= 2, "Expected export_start plus at least one export_chunk.");

        // 1. Validate export_start
        var startFrame = plaintextFrames[0];
        Assert.True(startFrame.Length <= SupportHttpDispatcher.MaxPlaintextFrameBytes);
        using var startDoc = JsonDocument.Parse(startFrame);
        var start = startDoc.RootElement;
        Assert.Equal("export_start", start.GetProperty("t").GetString());

        var exportId = start.GetProperty("export_id").GetString();
        Assert.True(StrictJsonReader.IsCanonicalUuid(exportId), $"export_id '{exportId}' must be canonical UUID.");

        var kind = start.GetProperty("kind").GetString();
        Assert.Equal(expectedKind, kind);

        long totalBytes = start.GetProperty("total_bytes").GetInt64();
        uint totalChunks = start.GetProperty("total_chunks").GetUInt32();
        var sha256Digest = start.GetProperty("sha256_digest").GetString();
        Assert.NotNull(sha256Digest);
        Assert.Matches(LowerHex64Regex, sha256Digest!);

        long kindCap = kind == "support_bundle"
            ? SupportHttpDispatcher.MaxSupportBundleBytes
            : SupportHttpDispatcher.MaxDiagnosticsReportBytes;
        long effectiveCap = Math.Min(kindCap, leaseMaxBytes);
        Assert.InRange(totalBytes, 1L, effectiveCap);

        long minChunks = (totalBytes + SupportHttpDispatcher.MaxExportChunkRawBytes - 1) / SupportHttpDispatcher.MaxExportChunkRawBytes;
        Assert.InRange((long)totalChunks, minChunks, totalBytes);
        Assert.Equal((int)totalChunks, plaintextFrames.Count - 1);

        // 2. Validate sequential export_chunk frames
        var assembled = new byte[totalBytes];
        int offset = 0;
        for (uint expectedSeq = 0; expectedSeq < totalChunks; expectedSeq++)
        {
            var chunkFrame = plaintextFrames[(int)expectedSeq + 1];
            Assert.True(
                chunkFrame.Length <= SupportHttpDispatcher.MaxPlaintextFrameBytes,
                $"Chunk {expectedSeq} frame length {chunkFrame.Length} exceeds {SupportHttpDispatcher.MaxPlaintextFrameBytes}.");

            using var chunkDoc = JsonDocument.Parse(chunkFrame);
            var chunk = chunkDoc.RootElement;
            Assert.Equal("export_chunk", chunk.GetProperty("t").GetString());
            Assert.Equal(exportId, chunk.GetProperty("export_id").GetString());
            Assert.Equal(expectedSeq, chunk.GetProperty("chunk_seq").GetUInt32());

            uint chunkLen = chunk.GetProperty("chunk_len").GetUInt32();
            Assert.InRange(chunkLen, 1u, (uint)SupportHttpDispatcher.MaxExportChunkRawBytes);

            var dataB64 = chunk.GetProperty("data").GetString();
            Assert.NotNull(dataB64);
            Assert.InRange(dataB64!.Length, 1, 250_000);
            Assert.Equal(0, dataB64.Length % 4);
            Assert.Matches(StandardBase64Regex, dataB64);

            var decoded = Convert.FromBase64String(dataB64);
            Assert.Equal((int)chunkLen, decoded.Length);
            Assert.True(offset + decoded.Length <= totalBytes);
            Buffer.BlockCopy(decoded, 0, assembled, offset, decoded.Length);
            offset += decoded.Length;
        }

        Assert.Equal(totalBytes, offset);
        var actualDigest = Convert.ToHexStringLower(SHA256.HashData(assembled));
        Assert.Equal(sha256Digest, actualDigest);
        return assembled;
    }

    private static byte[] CreateDeterministicBytes(int length)
    {
        var buf = new byte[length];
        for (int i = 0; i < length; i++)
            buf[i] = (byte)((i * 31 + 17) & 0xFF);
        return buf;
    }

    private static string ReadZipEntry(byte[] zipBytes, string entryName)
    {
        using var ms = new MemoryStream(zipBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = zip.GetEntry(entryName);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private sealed class ExportDispatcherHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public SupportSessionManager Manager { get; }
        public SupportHttpDispatcher Dispatcher { get; }
        public SupportSessionPrincipal Principal { get; }

        private ExportDispatcherHost(
            WebApplication app,
            SupportSessionManager manager,
            SupportHttpDispatcher dispatcher,
            SupportSessionPrincipal principal)
        {
            _app = app;
            Manager = manager;
            Dispatcher = dispatcher;
            Principal = principal;
        }

        public static async Task<ExportDispatcherHost> CreateAsync(Action<WebApplication> mapRoutes)
        {
            var manager = new SupportSessionManager();
            var sessionId = Guid.NewGuid().ToString("D");
            manager.ActivateViewOnly(sessionId);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(manager);
            builder.Services.AddSingleton<ISupportSessionState>(manager);
            builder.Services.AddSingleton<SupportHttpDispatcher>();
            var app = builder.Build();
            var dispatcher = app.Services.GetRequiredService<SupportHttpDispatcher>();

            app.Use(async (ctx, next) =>
            {
                if (!dispatcher.IsReady)
                    dispatcher.SetPipeline(c => next(c));
                await next(ctx);
            });
            app.UseRouting();
            app.UseNexusPathAuth();
            mapRoutes(app);

            await app.StartAsync();
            var primeCtx = new DefaultHttpContext { RequestServices = app.Services };
            primeCtx.Request.Method = "GET";
            primeCtx.Request.Path = "/__prime__";
            primeCtx.Response.Body = Stream.Null;
            SupportSessionContext.AttachPrincipal(primeCtx, new SupportSessionPrincipal("prime", "prime", "prime"));
            await ((IApplicationBuilder)app).Build()(primeCtx);

            var principal = new SupportSessionPrincipal(sessionId, "ibuypower", "rep-1", GrantEpoch: 0);
            return new ExportDispatcherHost(app, manager, dispatcher, principal);
        }

        public async ValueTask DisposeAsync()
        {
            try { await _app.StopAsync(); } catch { }
            await _app.DisposeAsync();
            Manager.Dispose();
        }
    }
}
