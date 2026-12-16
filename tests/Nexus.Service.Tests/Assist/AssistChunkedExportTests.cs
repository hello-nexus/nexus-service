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
            onExportStarted: null,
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
            onExportStarted: null,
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
        await WaitUntilAsync(() =>
        {
            var snap = env.Coordinator.GetHostStatusSnapshot();
            return snap.ActiveExport is null && snap.CompletedExports is { Count: 1 };
        });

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

        // Verify durable checkpointed Download audit entry (kind, export_id, total_bytes, sha256; no content)
        var receipt = env.AuditStore.LoadSession(localSessionId);
        Assert.NotNull(receipt);
        var downloadEntries = receipt!.Entries.Where(e => e.EventType == AuditEventTypes.Download).ToList();
        Assert.Single(downloadEntries);
        var dlEntry = downloadEntries[0];
        Assert.Equal(AuditRouteClasses.View, dlEntry.RouteClass);
        Assert.Equal(200, dlEntry.ResultCode);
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

        await WaitUntilAsync(() => env.Coordinator.GetHostStatusSnapshot().CompletedExports is { Count: 2 });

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

        await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);

        // Verify no Download completion audit entry was written (no partial success)
        var receipt = env.AuditStore.LoadSession(localSessionId);
        Assert.NotNull(receipt);
        Assert.DoesNotContain(receipt!.Entries, e => e.EventType == AuditEventTypes.Download);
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

        // Push signed revocation notice from relay mid-export
        var revokeNotice = env.Api.MintRevocationNotice(sessionId, "rep_suspended", env.Clock.UtcNowUnixSeconds);
        await env.Relay.PushRevocationToHostAsync(sessionId, revokeNotice);
        secondFrameGate.TrySetResult();

        await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.Ended);
        var receipt = env.AuditStore.LoadSession(localSessionId);
        Assert.NotNull(receipt);
        Assert.DoesNotContain(receipt!.Entries, e => e.EventType == AuditEventTypes.Download);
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
        await WaitUntilAsync(() => env.Coordinator.State == AssistProtocolState.AwaitingIdentityApproval);
        Assert.NotNull(env.NativeApproval.LastPrompt);

        var approved = await env.Coordinator.SubmitIdentityDecisionAsync(env.NativeApproval.LastPrompt!.ApprovalId, allowed: true);
        Assert.True(approved);
        Assert.Equal(AssistProtocolState.ActiveConnected, env.Coordinator.State);

        // Drain identity_decision and initial liveness_challenge
        using var idDoc = await console.ReadNextSealedJsonAsync();
        Assert.Equal("identity_decision", idDoc.RootElement.GetProperty("t").GetString());
        using var liveDoc = await console.ReadNextSealedJsonAsync();
        Assert.Equal("liveness_challenge", liveDoc.RootElement.GetProperty("t").GetString());
        await console.SendLivenessResponseAsync(
            liveDoc.RootElement.GetProperty("epoch").GetUInt32(),
            liveDoc.RootElement.GetProperty("challenge_id").GetString()!,
            liveDoc.RootElement.GetProperty("nonce").GetString()!);

        return (console, offerRes.LocalSessionId!, offerRes.Code.SessionId);
    }

    [Fact]
    public void R1_SupportSessionBundle_StripsNonCrashAppGameProcessNames_WhileLocalBundlePreservesThem()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "nexus-r1-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            var serviceLogPath = Path.Combine(tmpDir, "nexus-service.log");
            var logLines = string.Join('\n', new[]
            {
                "2026-12-16T11:55:00Z INFO [game-reports] saved Elden Ring Nightreign (342 s)",
                "2026-12-16T11:55:01Z WARN [process-monitor] meta resolve failed for SecretTaxApp.exe: access denied",
                "2026-12-16T11:55:02Z INFO [process-actions] kill requested name=PrivateBankingApp.exe killed=1 failed=0",
                "2026-12-16T11:55:03Z WARN [process-info] resolve failed for MyPasswordVault.exe: locked",
                "2026-12-16T11:55:04Z WARN [media-pusher] session Spotify.exe skipped: timeout",
                "2026-12-16T11:55:05Z WARN [media] seek on TidalPlayer failed: unsupported",
                "2026-12-16T11:55:06Z WARN [media-linux] player vlc.instance123 skipped: dbus error",
                "2026-12-16T11:55:07Z WARN [media-linux] Seek on firefox.instance9 skipped: mpris:trackid is not an object path",
                "2026-12-16T11:55:08Z WARN [media-mac] seek on AppleMusic was not accepted",
                "2026-12-16T11:55:09Z INFO [browser] opened https://private.example.com/doc via /usr/bin/brave-browser",
                "2026-12-16T11:55:10Z INFO [profiles] console user changed to Jane Doe (admin=False)",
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

            // 1. Session download (IsSupportSession = true) -> strips all 11 non-crash sources, keeps crash entry
            var sessionZip = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
            {
                LogsDirectory = tmpDir,
                Incidents = incidents,
                NowUtc = now,
                IsSupportSession = true,
            });
            var sessionLog = ReadZipEntry(sessionZip, SupportBundleBuilder.ServiceLogEntry);
            var sessionIncidents = ReadZipEntry(sessionZip, "diagnostics/incidents.json");

            Assert.DoesNotContain("Elden Ring Nightreign", sessionLog);
            Assert.Contains("[game-reports] saved <redacted-game> (342 s)", sessionLog);
            Assert.DoesNotContain("SecretTaxApp.exe", sessionLog);
            Assert.DoesNotContain("PrivateBankingApp.exe", sessionLog);
            Assert.DoesNotContain("MyPasswordVault.exe", sessionLog);
            Assert.DoesNotContain("Spotify.exe", sessionLog);
            Assert.DoesNotContain("TidalPlayer", sessionLog);
            Assert.DoesNotContain("vlc.instance123", sessionLog);
            Assert.DoesNotContain("firefox.instance9", sessionLog);
            Assert.DoesNotContain("AppleMusic", sessionLog);
            Assert.DoesNotContain("private.example.com", sessionLog);
            Assert.DoesNotContain("brave-browser", sessionLog);
            Assert.DoesNotContain("Jane Doe", sessionLog);
            Assert.Contains("[profiles] console user changed to <user> (admin=False)", sessionLog);
            Assert.Contains("Nexus.exe", sessionIncidents);

            // 2. Local user-saved bundle (IsSupportSession = false) -> preserves all 11 lines
            var localZip = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
            {
                LogsDirectory = tmpDir,
                Incidents = incidents,
                NowUtc = now,
                IsSupportSession = false,
            });
            var localLog = ReadZipEntry(localZip, SupportBundleBuilder.ServiceLogEntry);
            Assert.Contains("Elden Ring Nightreign", localLog);
            Assert.Contains("SecretTaxApp.exe", localLog);
            Assert.Contains("PrivateBankingApp.exe", localLog);
            Assert.Contains("MyPasswordVault.exe", localLog);
            Assert.Contains("Spotify.exe", localLog);
            Assert.Contains("Jane Doe", localLog);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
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

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
                return;
            await Task.Delay(15);
        }
        Assert.True(predicate(), $"Timed out after {timeoutMs}ms waiting for condition.");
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
