using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Formats.Tar;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.Assistant;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Mcp.Assistant;

/// <summary>
/// OllamaRuntimeManager's state machine against a fake GitHub-shaped HTTP
/// handler and a fake process host: download + SHA-256 verify + extract +
/// launch + readiness poll, system-Ollama detection short-circuiting the
/// download, single-flight, and remove-with-retry.
/// </summary>
public sealed class OllamaRuntimeManagerTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-ollama-mgr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private TestableConfigStore NewStore(string dataDir) => new(Path.Combine(dataDir, "settings.json"));

    [Fact]
    public async Task InstallRuntimeAsync_downloads_verifies_extracts_and_reaches_running()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            return; // zstd (Linux) extraction is not implemented; see the NotSupported test below.
        }

        var dataDir = NewTempDir();
        var assetName = OllamaRuntimeManager.ResolveAssetName();
        var binaryName = OperatingSystem.IsWindows() ? "ollama.exe" : "ollama";
        var payload = Encoding.UTF8.GetBytes("fake ollama binary contents");
        var archiveBytes = BuildArchive(assetName, binaryName, payload);
        var sha = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();

        var http = new HttpClient(new RouteHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com"))
            {
                return JsonResponse(
                    "{\"tag_name\":\"v0.32.1\",\"assets\":[" +
                    $"{{\"name\":\"{assetName}\",\"browser_download_url\":\"https://example.test/{assetName}\",\"size\":{archiveBytes.Length}}}," +
                    "{\"name\":\"sha256sum.txt\",\"browser_download_url\":\"https://example.test/sha256sum.txt\"}]}");
            }
            if (url.EndsWith("sha256sum.txt", StringComparison.Ordinal))
            {
                return TextResponse($"{sha}  {assetName}\n");
            }
            if (url.EndsWith(assetName, StringComparison.Ordinal))
            {
                return BytesResponse(archiveBytes);
            }
            throw new InvalidOperationException($"unexpected request: {url}");
        }));

        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort);
        var processHost = new FakeProcessHost { OnStart = () => client.Ready = true };
        var hub = new MultiplexHub();
        var broadcasts = new List<string>();
        hub.OnBroadcastForTest += (topic, _) => broadcasts.Add(topic);
        using var sub = hub.AddTestSubscription(PanelTopics.AiAssistant);

        var manager = new OllamaRuntimeManager(http, processHost, _ => client, NewStore(dataDir), hub, dataDir);

        await manager.InstallRuntimeAsync(CancellationToken.None);

        Assert.Equal(AssistantRuntimeState.Running, manager.State);
        Assert.Equal(1, processHost.StartCount);
        Assert.True(File.Exists(Path.Combine(dataDir, "runtime", "bin", binaryName)));
        Assert.Contains(PanelTopics.AiAssistant, broadcasts);
    }

    [Fact]
    public async Task InstallRuntimeAsync_rejects_a_sha256_mismatch_and_leaves_no_partial_file()
    {
        var dataDir = NewTempDir();
        var assetName = OllamaRuntimeManager.ResolveAssetName();
        var payload = Encoding.UTF8.GetBytes("some bytes");

        var http = new HttpClient(new RouteHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com"))
            {
                return JsonResponse(
                    "{\"tag_name\":\"v0.32.1\",\"assets\":[" +
                    $"{{\"name\":\"{assetName}\",\"browser_download_url\":\"https://example.test/{assetName}\",\"size\":{payload.Length}}}," +
                    "{\"name\":\"sha256sum.txt\",\"browser_download_url\":\"https://example.test/sha256sum.txt\"}]}");
            }
            if (url.EndsWith("sha256sum.txt", StringComparison.Ordinal))
            {
                return TextResponse($"{new string('0', 64)}  {assetName}\n"); // deliberately wrong hash
            }
            if (url.EndsWith(assetName, StringComparison.Ordinal))
            {
                return BytesResponse(payload);
            }
            throw new InvalidOperationException($"unexpected request: {url}");
        }));

        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort);
        var processHost = new FakeProcessHost();
        var manager = new OllamaRuntimeManager(http, processHost, _ => client, NewStore(dataDir), new MultiplexHub(), dataDir);

        await manager.InstallRuntimeAsync(CancellationToken.None);

        Assert.Equal(AssistantRuntimeState.Error, manager.State);
        Assert.Contains("SHA-256 mismatch", manager.LastError, StringComparison.Ordinal);
        Assert.Equal(0, processHost.StartCount);
        Assert.False(File.Exists(Path.Combine(dataDir, "runtime", assetName + ".tmp")));
    }

    [Fact]
    public async Task InstallRuntimeAsync_converts_an_internal_timeout_into_error_state_not_a_stuck_downloading_state()
    {
        // A client-side timeout throws TaskCanceledException (an
        // OperationCanceledException) with CancellationToken.None, which never
        // reports IsCancellationRequested - the exact shape a real HttpClient
        // timeout takes. This must resolve to Error, not silently propagate
        // and leave State stuck at Downloading with the busy flag cleared.
        var dataDir = NewTempDir();
        var http = new HttpClient(new RouteHandler(_ => throw new TaskCanceledException("simulated timeout")));
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort);
        var manager = new OllamaRuntimeManager(http, new FakeProcessHost(), _ => client, NewStore(dataDir), new MultiplexHub(), dataDir);

        await manager.InstallRuntimeAsync(CancellationToken.None);

        Assert.Equal(AssistantRuntimeState.Error, manager.State);
        Assert.NotNull(manager.LastError);
        Assert.Null(manager.BusyKind);
    }

    [Fact]
    public async Task InstallRuntimeAsync_is_single_flight_a_concurrent_call_is_a_no_op()
    {
        var dataDir = NewTempDir();
        var assetName = OllamaRuntimeManager.ResolveAssetName();
        var binaryName = OperatingSystem.IsWindows() ? "ollama.exe" : "ollama";
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            return;
        }
        var payload = Encoding.UTF8.GetBytes("fake ollama binary");
        var archiveBytes = BuildArchive(assetName, binaryName, payload);
        var sha = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();
        var manifestCalls = 0;

        var http = new HttpClient(new RouteHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com"))
            {
                Interlocked.Increment(ref manifestCalls);
                Thread.Sleep(75); // widen the race window between the two concurrent calls
                return JsonResponse(
                    "{\"tag_name\":\"v0.32.1\",\"assets\":[" +
                    $"{{\"name\":\"{assetName}\",\"browser_download_url\":\"https://example.test/{assetName}\",\"size\":{archiveBytes.Length}}}," +
                    "{\"name\":\"sha256sum.txt\",\"browser_download_url\":\"https://example.test/sha256sum.txt\"}]}");
            }
            if (url.EndsWith("sha256sum.txt", StringComparison.Ordinal))
            {
                return TextResponse($"{sha}  {assetName}\n");
            }
            if (url.EndsWith(assetName, StringComparison.Ordinal))
            {
                return BytesResponse(archiveBytes);
            }
            throw new InvalidOperationException($"unexpected request: {url}");
        }));

        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort);
        var processHost = new FakeProcessHost { OnStart = () => client.Ready = true };
        var manager = new OllamaRuntimeManager(http, processHost, _ => client, NewStore(dataDir), new MultiplexHub(), dataDir);

        await Task.WhenAll(
            manager.InstallRuntimeAsync(CancellationToken.None),
            manager.InstallRuntimeAsync(CancellationToken.None));

        Assert.Equal(AssistantRuntimeState.Running, manager.State);
        Assert.Equal(1, processHost.StartCount);
        Assert.Equal(1, manifestCalls);
    }

    [Fact]
    public async Task RemoveRuntimeAsync_waits_for_the_child_to_exit_before_deleting_the_runtime_dir()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            return; // needs a real install first; zstd (Linux) extraction is unimplemented.
        }

        var dataDir = NewTempDir();
        var assetName = OllamaRuntimeManager.ResolveAssetName();
        var binaryName = OperatingSystem.IsWindows() ? "ollama.exe" : "ollama";
        var archiveBytes = BuildArchive(assetName, binaryName, Encoding.UTF8.GetBytes("fake binary"));
        var sha = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();
        var http = new HttpClient(new RouteHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com"))
            {
                return JsonResponse(
                    "{\"tag_name\":\"v0.32.1\",\"assets\":[" +
                    $"{{\"name\":\"{assetName}\",\"browser_download_url\":\"https://example.test/{assetName}\",\"size\":{archiveBytes.Length}}}," +
                    "{\"name\":\"sha256sum.txt\",\"browser_download_url\":\"https://example.test/sha256sum.txt\"}]}");
            }
            if (url.EndsWith("sha256sum.txt", StringComparison.Ordinal))
            {
                return TextResponse($"{sha}  {assetName}\n");
            }
            return BytesResponse(archiveBytes);
        }));

        var order = new List<string>();
        var handle = new OrderTrackingHandle(order);
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort);
        var processHost = new FakeProcessHost { HandleToReturn = handle, OnStart = () => client.Ready = true };
        var manager = new OllamaRuntimeManager(http, processHost, _ => client, NewStore(dataDir), new MultiplexHub(), dataDir);
        await manager.InstallRuntimeAsync(CancellationToken.None);
        Assert.Equal(AssistantRuntimeState.Running, manager.State);

        await manager.RemoveRuntimeAsync(deleteModels: false, CancellationToken.None);

        Assert.Equal(new[] { "killed", "waited" }, order);
        Assert.False(Directory.Exists(Path.Combine(dataDir, "runtime", "bin")));
        Assert.Equal(AssistantRuntimeState.NotInstalled, manager.State);
    }

    [Fact]
    public async Task RemoveRuntimeAsync_retries_past_a_transiently_locked_file_on_windows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the locked-handle race this guards is Windows-specific (see failure log 2026-06-20).
        }

        var dataDir = NewTempDir();
        var binDir = Path.Combine(dataDir, "runtime", "bin");
        Directory.CreateDirectory(binDir);
        var lockedFile = Path.Combine(binDir, "ollama.exe");
        File.WriteAllText(lockedFile, "data");

        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort);
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), new FakeProcessHost(), _ => client,
            NewStore(dataDir), new MultiplexHub(), dataDir);

        var lockHandle = new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Delay(400).ContinueWith(_ => lockHandle.Dispose());

        await manager.RemoveRuntimeAsync(deleteModels: false, CancellationToken.None);

        Assert.False(Directory.Exists(binDir));
        await release;
    }

    [Fact]
    public async Task PullModelAsync_broadcasts_progress_and_is_single_flight_per_manager()
    {
        var dataDir = NewTempDir();
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort) { Ready = true };
        var hub = new MultiplexHub();
        var pulls = new List<string>();
        hub.OnBroadcastForTest += (topic, _) => pulls.Add(topic);
        using var sub = hub.AddTestSubscription(PanelTopics.AiAssistant);
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), new FakeProcessHost(), _ => client,
            NewStore(dataDir), hub, dataDir);
        manager.AttachRunningClientForTest(client);

        var gate = new SemaphoreSlim(0, 1);
        client.PullBehavior = async (model, onProgress, ct) =>
        {
            onProgress(new OllamaPullStatus { Status = "downloading", Total = 100, Completed = 10 });
            await gate.WaitAsync(ct);
        };

        var first = manager.PullModelAsync("qwen3.5:0.8b", CancellationToken.None);
        await Task.Delay(50); // let the first pull acquire the gate and report progress
        var second = await manager.PullModelAsync("qwen3.5:2b", CancellationToken.None);

        Assert.False(second); // busy: a pull is already in flight
        gate.Release();
        Assert.True(await first);
        Assert.Contains(PanelTopics.AiAssistant, pulls);
    }

    [Fact]
    public async Task PullModelAsync_broadcasts_a_cleared_pull_frame_when_the_pull_fails()
    {
        var dataDir = NewTempDir();
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort) { Ready = true };
        var hub = new MultiplexHub();
        JsonElement? lastFrame = null;
        hub.OnBroadcastForTest += (topic, env) =>
        {
            if (topic != PanelTopics.AiAssistant)
            {
                return;
            }
            using var doc = JsonDocument.Parse(env.ToArray());
            lastFrame = doc.RootElement.GetProperty("d").Clone();
        };
        using var sub = hub.AddTestSubscription(PanelTopics.AiAssistant);
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), new FakeProcessHost(), _ => client,
            NewStore(dataDir), hub, dataDir);
        manager.AttachRunningClientForTest(client);

        client.PullBehavior = (model, onProgress, ct) =>
        {
            onProgress(new OllamaPullStatus { Status = "downloading", Total = 100, Completed = 40 });
            throw new InvalidOperationException($"Pulling {model} failed: disk full");
        };

        var pulled = await manager.PullModelAsync("qwen3.5:4b", CancellationToken.None);

        Assert.False(pulled);
        Assert.NotNull(lastFrame);
        Assert.False(lastFrame!.Value.TryGetProperty("pull", out _));
    }

    [Fact]
    public async Task RemoveModelAsync_returns_false_instead_of_throwing_when_the_delete_call_fails()
    {
        var dataDir = NewTempDir();
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort) { Ready = true };
        client.DeleteBehavior = (_, _) => throw new HttpRequestException("connection reset");
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), new FakeProcessHost(), _ => client,
            NewStore(dataDir), new MultiplexHub(), dataDir);
        await manager.InstallRuntimeAsync(CancellationToken.None);

        var removed = await manager.RemoveModelAsync("qwen3.5:4b", CancellationToken.None);

        Assert.False(removed);
        Assert.Null(manager.BusyKind); // EndBusy still ran despite the throw
    }

    [Fact]
    public async Task An_unexpected_child_exit_after_running_downgrades_state_and_broadcasts_a_terminal_frame()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            return; // zstd (Linux) extraction is not implemented; see the archive-based install tests above.
        }

        var dataDir = NewTempDir();
        var assetName = OllamaRuntimeManager.ResolveAssetName();
        var binaryName = OperatingSystem.IsWindows() ? "ollama.exe" : "ollama";
        var archiveBytes = BuildArchive(assetName, binaryName, Encoding.UTF8.GetBytes("fake binary"));
        var sha = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();
        var http = new HttpClient(new RouteHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com"))
            {
                return JsonResponse(
                    "{\"tag_name\":\"v0.32.1\",\"assets\":[" +
                    $"{{\"name\":\"{assetName}\",\"browser_download_url\":\"https://example.test/{assetName}\",\"size\":{archiveBytes.Length}}}," +
                    "{\"name\":\"sha256sum.txt\",\"browser_download_url\":\"https://example.test/sha256sum.txt\"}]}");
            }
            if (url.EndsWith("sha256sum.txt", StringComparison.Ordinal))
            {
                return TextResponse($"{sha}  {assetName}\n");
            }
            return BytesResponse(archiveBytes);
        }));

        var handle = new CrashableHandle();
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort);
        var processHost = new FakeProcessHost { HandleToReturn = handle, OnStart = () => client.Ready = true };
        var hub = new MultiplexHub();
        var terminalFrame = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.OnBroadcastForTest += (topic, env) =>
        {
            if (topic != PanelTopics.AiAssistant)
            {
                return;
            }
            using var doc = JsonDocument.Parse(env.ToArray());
            var data = doc.RootElement.GetProperty("d");
            if (data.GetProperty("runtimeState").GetString() == "error")
            {
                terminalFrame.TrySetResult(data.Clone());
            }
        };
        using var sub = hub.AddTestSubscription(PanelTopics.AiAssistant);

        var manager = new OllamaRuntimeManager(http, processHost, _ => client, NewStore(dataDir), hub, dataDir);
        await manager.InstallRuntimeAsync(CancellationToken.None);
        Assert.Equal(AssistantRuntimeState.Running, manager.State);

        handle.SimulateCrash();
        var frame = await terminalFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(AssistantRuntimeState.Error, manager.State);
        Assert.Null(manager.Client);
        Assert.Equal("The Ollama runtime stopped unexpectedly.", manager.LastError);
        Assert.False(frame.TryGetProperty("pull", out _)); // no pull row is left wedged by the crash
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static byte[] BuildArchive(string assetName, string binaryName, byte[] content)
    {
        var srcDir = Path.Combine(Path.GetTempPath(), "nexus-ollama-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(srcDir);
        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, binaryName), content);
            var outPath = Path.Combine(Path.GetTempPath(), "nexus-ollama-archive-" + Guid.NewGuid().ToString("N"));
            try
            {
                if (assetName.EndsWith(".zip", StringComparison.Ordinal))
                {
                    ZipFile.CreateFromDirectory(srcDir, outPath);
                }
                else
                {
                    var tarPath = outPath + ".tar";
                    TarFile.CreateFromDirectory(srcDir, tarPath, includeBaseDirectory: false);
                    using (var tarStream = File.OpenRead(tarPath))
                    using (var outStream = File.Create(outPath))
                    using (var gz = new GZipStream(outStream, CompressionLevel.Fastest))
                    {
                        tarStream.CopyTo(gz);
                    }
                    File.Delete(tarPath);
                }
                return File.ReadAllBytes(outPath);
            }
            finally
            {
                if (File.Exists(outPath)) File.Delete(outPath);
            }
        }
        finally
        {
            Directory.Delete(srcDir, recursive: true);
        }
    }

    private static HttpResponseMessage JsonResponse(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage TextResponse(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };

    private static async Task WaitForPullToSettleAsync(OllamaRuntimeManager manager)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (manager.QueuedPullModel is not null || manager.State == AssistantRuntimeState.Downloading)
        {
            Assert.True(DateTime.UtcNow < deadline, "pull never settled");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task StartPull_is_visible_as_queued_immediately_and_reports_progress_then_clears()
    {
        var dataDir = NewTempDir();
        var gate = new TaskCompletionSource();
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort)
        {
            Ready = true,
            PullBehavior = async (model, progress, ct) =>
            {
                progress(new OllamaPullStatus { Status = "pulling", Completed = 42, Total = 100 });
                await gate.Task;
            },
        };
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), new FakeProcessHost(), _ => client,
            NewStore(dataDir), new MultiplexHub(), dataDir);
        manager.AttachRunningClientForTest(client);

        Assert.Null(manager.StartPull("qwen3.5:4b"));
        Assert.Equal("qwen3.5:4b", manager.QueuedPullModel);
        Assert.NotNull(manager.StartPull("qwen3.5:2b")); // second pull refused while one is queued
        while (manager.PullProgress is null)
        {
            await Task.Delay(10);
        }
        Assert.Equal(42, manager.PullProgress!.Received);
        Assert.Equal(100, manager.PullProgress.Total);
        Assert.Equal(OllamaRuntimeManager.BusyKindPullingModel, manager.BusyKind);

        gate.SetResult();
        await WaitForPullToSettleAsync(manager);
        Assert.Null(manager.PullError);
        Assert.Null(manager.PullProgress);
    }

    [Theory]
    [InlineData("", "", "", true)]
    [InlineData("", "", "qwen3.5:2b", true)]
    [InlineData("ollama", "qwen3.5:2b", "qwen3.5:2b", false)]
    [InlineData("", "qwen3.5:2b", "", false)]
    [InlineData("claude-cli", "", "", false)]
    public async Task A_finished_pull_selects_the_model_only_when_no_usable_local_choice_exists(
        string provider, string wingmanModel, string activeModel, bool expectSelected)
    {
        var dataDir = NewTempDir();
        var store = NewStore(dataDir);
        store.Update(s =>
        {
            s.AiIntegration.WingmanProvider = provider;
            s.AiIntegration.WingmanModel = wingmanModel;
            s.AiIntegration.AssistantActiveModel = activeModel;
        });
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort) { Ready = true };
        // The valid-choice rows have that model installed; the stale-choice row does not.
        if (wingmanModel.Length > 0)
        {
            client.Installed.Add(wingmanModel);
        }
        if (activeModel.Length > 0 && !expectSelected)
        {
            client.Installed.Add(activeModel);
        }
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), new FakeProcessHost(), _ => client,
            store, new MultiplexHub(), dataDir);
        manager.AttachRunningClientForTest(client);

        Assert.Null(manager.StartPull("qwen3.5:4b"));
        await WaitForPullToSettleAsync(manager);

        var ai = store.Load().AiIntegration;
        if (expectSelected)
        {
            Assert.Equal("ollama", ai.WingmanProvider);
            Assert.Equal("qwen3.5:4b", ai.WingmanModel);
            Assert.Equal("qwen3.5:4b", ai.AssistantActiveModel);
        }
        else
        {
            Assert.Equal(provider, ai.WingmanProvider);
            Assert.Equal(wingmanModel, ai.WingmanModel);
            Assert.Equal(activeModel, ai.AssistantActiveModel);
        }
    }

    [Fact]
    public async Task A_failing_pull_exposes_the_reason_and_frees_the_manager()
    {
        var dataDir = NewTempDir();
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort)
        {
            Ready = true,
            PullBehavior = (_, _, _) => throw new HttpRequestException("registry unreachable"),
        };
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), new FakeProcessHost(), _ => client,
            NewStore(dataDir), new MultiplexHub(), dataDir);
        manager.AttachRunningClientForTest(client);

        Assert.Null(manager.StartPull("qwen3.5:4b"));
        await WaitForPullToSettleAsync(manager);

        Assert.Contains("registry unreachable", manager.PullError);
        Assert.Null(manager.BusyKind);
        Assert.Null(manager.StartPull("qwen3.5:4b")); // retry accepted, error cleared on start
    }

    [Fact]
    public async Task StartPull_without_a_runtime_installs_it_first_and_surfaces_an_install_failure()
    {
        var dataDir = NewTempDir();
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort) { Ready = false };
        var manager = new OllamaRuntimeManager(
            new HttpClient(new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))),
            new FakeProcessHost(), _ => client, NewStore(dataDir), new MultiplexHub(), dataDir);

        Assert.Null(manager.StartPull("qwen3.5:4b"));
        await WaitForPullToSettleAsync(manager);

        Assert.Equal(AssistantRuntimeState.Error, manager.State);
        Assert.Contains("runtime could not be installed", manager.PullError);
        Assert.Null(manager.QueuedPullModel);
    }

    [Fact]
    public async Task The_child_binds_a_free_port_never_the_system_ollama_port_and_the_client_uses_it()
    {
        var dataDir = NewTempDir();
        PlaceInstalledExecutable(dataDir);
        var store = NewStore(dataDir);
        store.Update(s => s.AiIntegration.Enabled = true);
        var client = new ToggleableClient(0) { Ready = true };
        var processHost = new FakeProcessHost();
        var factoryPorts = new List<int>();
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), processHost, p => { factoryPorts.Add(p); return client; },
            store, new MultiplexHub(), dataDir);

        await manager.AutoStartInstalledRuntimeAsync(CancellationToken.None);

        var port = Assert.Single(factoryPorts);
        Assert.NotEqual(OllamaRuntimeManager.DefaultPort, port);
        Assert.Equal($"127.0.0.1:{port}", processHost.LastEnvironment!["OLLAMA_HOST"]);
        Assert.Equal(port, manager.EffectivePort);
        Assert.Equal(AssistantRuntimeState.Running, manager.State);
    }

    [Fact]
    public async Task A_configured_port_that_is_taken_is_refused_without_starting_a_child()
    {
        var dataDir = NewTempDir();
        PlaceInstalledExecutable(dataDir);
        var store = NewStore(dataDir);
        store.Update(s =>
        {
            s.AiIntegration.Enabled = true;
            s.AiIntegration.AssistantRuntimePort = OllamaRuntimeManager.DefaultPort;
        });
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort) { Ready = true }; // a foreign server answers
        var processHost = new FakeProcessHost();
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), processHost, _ => client, store, new MultiplexHub(), dataDir,
            isPortFree: _ => false);

        await manager.AutoStartInstalledRuntimeAsync(CancellationToken.None);

        Assert.Equal(0, processHost.StartCount);
        Assert.Equal(AssistantRuntimeState.Error, manager.State);
        Assert.Contains("already in use", manager.LastError);
        Assert.Null(manager.Client);
    }

    [Fact]
    public async Task Removes_are_refused_while_a_pull_is_queued()
    {
        var dataDir = NewTempDir();
        var release = new TaskCompletionSource();
        var deletes = 0;
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort)
        {
            Ready = true,
            PullBehavior = async (_, _, _) => await release.Task,
            DeleteBehavior = (_, _) => { deletes++; return Task.FromResult(true); },
        };
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), new FakeProcessHost(), _ => client,
            NewStore(dataDir), new MultiplexHub(), dataDir);
        manager.AttachRunningClientForTest(client);

        Assert.Null(manager.StartPull("qwen3.5:4b"));

        Assert.False(await manager.RemoveModelAsync("qwen3.5:2b", CancellationToken.None));
        await manager.RemoveRuntimeAsync(deleteModels: true, CancellationToken.None);
        Assert.Equal(0, deletes);
        Assert.Equal(AssistantRuntimeState.Running, manager.State);

        release.SetResult();
        await WaitForPullToSettleAsync(manager);
        Assert.True(await manager.RemoveModelAsync("qwen3.5:2b", CancellationToken.None));
        Assert.Equal(1, deletes);
    }

    [Fact]
    public async Task AutoStart_waits_for_the_gpu_inventory_so_an_integrated_gpu_enables_igpu()
    {
        var dataDir = NewTempDir();
        PlaceInstalledExecutable(dataDir);
        var store = NewStore(dataDir);
        store.Update(s => s.AiIntegration.Enabled = true);
        var probe = new LateGpuProbe(emptyCalls: 3);
        var processHost = new FakeProcessHost();
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), processHost, _ => new ToggleableClient(0) { Ready = true },
            store, new MultiplexHub(), dataDir, gpuProbe: probe);

        await manager.AutoStartInstalledRuntimeAsync(CancellationToken.None);

        Assert.Equal(1, processHost.StartCount);
        Assert.Equal("1", processHost.LastEnvironment!["OLLAMA_IGPU_ENABLE"]);
    }

    private sealed class LateGpuProbe : IGpuMemoryProbe
    {
        private int _empty;
        public LateGpuProbe(int emptyCalls) => _empty = emptyCalls;
        public double? LargestGpuMemoryGb() => _empty-- > 0 ? null : 96.0;
        public bool LargestGpuIsIntegrated() => _empty < 0;
    }

    private static void PlaceInstalledExecutable(string dataDir)
    {
        var bin = Path.Combine(dataDir, "runtime", "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "ollama.exe" : "ollama"), "fake");
    }

    [Theory]
    [InlineData(true, "", true)]
    [InlineData(true, "ollama", true)]
    [InlineData(true, "claude-cli", false)]
    [InlineData(false, "", false)]
    public async Task AutoStart_restarts_an_installed_runtime_only_when_wingman_uses_ollama(bool enabled, string provider, bool expectStart)
    {
        var dataDir = NewTempDir();
        PlaceInstalledExecutable(dataDir);
        var store = NewStore(dataDir);
        store.Update(s =>
        {
            s.AiIntegration.Enabled = enabled;
            s.AiIntegration.WingmanProvider = provider;
        });
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort) { Ready = true };
        var processHost = new FakeProcessHost();
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), processHost, _ => client, store, new MultiplexHub(), dataDir);

        await manager.AutoStartInstalledRuntimeAsync(CancellationToken.None);

        Assert.Equal(expectStart ? 1 : 0, processHost.StartCount);
        Assert.Equal(expectStart ? AssistantRuntimeState.Running : AssistantRuntimeState.NotInstalled, manager.State);
        Assert.Null(manager.BusyKind);
    }

    private sealed class FakeGpuProbe : IGpuMemoryProbe
    {
        public bool Integrated { get; init; }
        public double? LargestGpuMemoryGb() => 96.0;
        public bool LargestGpuIsIntegrated() => Integrated;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Child_gets_igpu_enable_only_when_the_chosen_gpu_is_integrated(bool integrated, bool expectVar)
    {
        var dataDir = NewTempDir();
        PlaceInstalledExecutable(dataDir);
        var store = NewStore(dataDir);
        store.Update(s => s.AiIntegration.Enabled = true);
        var client = new ToggleableClient(OllamaRuntimeManager.DefaultPort) { Ready = true };
        var processHost = new FakeProcessHost();
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), processHost, _ => client, store, new MultiplexHub(), dataDir,
            gpuProbe: new FakeGpuProbe { Integrated = integrated });

        await manager.AutoStartInstalledRuntimeAsync(CancellationToken.None);

        Assert.Equal(1, processHost.StartCount);
        Assert.Equal(expectVar, processHost.LastEnvironment!.ContainsKey("OLLAMA_IGPU_ENABLE"));
        if (expectVar)
        {
            Assert.Equal("1", processHost.LastEnvironment["OLLAMA_IGPU_ENABLE"]);
        }
    }

    [Fact]
    public async Task AutoStart_does_nothing_without_an_installed_executable()
    {
        var dataDir = NewTempDir();
        var store = NewStore(dataDir);
        store.Update(s => s.AiIntegration.Enabled = true);
        var processHost = new FakeProcessHost();
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), processHost, _ => new ToggleableClient(1) { Ready = true }, store, new MultiplexHub(), dataDir);

        await manager.AutoStartInstalledRuntimeAsync(CancellationToken.None);

        Assert.Equal(0, processHost.StartCount);
        Assert.Equal(AssistantRuntimeState.NotInstalled, manager.State);
    }

    [Fact]
    public async Task StartPull_is_refused_under_a_test_host()
    {
        var dataDir = NewTempDir();
        var manager = new OllamaRuntimeManager(
            new HttpClient(new NeverCalledHandler()), new FakeProcessHost(), _ => new ToggleableClient(1),
            NewStore(dataDir), new MultiplexHub(), dataDir, testHost: true);

        Assert.NotNull(manager.StartPull("qwen3.5:4b"));
    }

    private static HttpResponseMessage BytesResponse(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class RouteHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }

    private sealed class NeverCalledHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"unexpected HTTP request: {request.RequestUri}");
    }

    private sealed class ToggleableClient : IOllamaClient
    {
        public ToggleableClient(int port) => Port = port;
        public bool Ready { get; set; }
        public Func<string, Action<OllamaPullStatus>, CancellationToken, Task>? PullBehavior { get; set; }
        public Func<string, CancellationToken, Task<bool>>? DeleteBehavior { get; set; }
        public int Port { get; }

        public int VersionProbes { get; private set; }
        public Task<string?> TryGetVersionAsync(CancellationToken ct)
        {
            VersionProbes++;
            return Task.FromResult(Ready ? "0.32.1" : null);
        }
        public List<string> Installed { get; } = new();
        public Task<IReadOnlyList<OllamaModelInfo>> ListModelsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OllamaModelInfo>>(
                Installed.ConvertAll(id => new OllamaModelInfo { Name = id, Model = id }));
        public Task<IReadOnlyList<OllamaModelInfo>> ListLoadedModelsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OllamaModelInfo>>(Array.Empty<OllamaModelInfo>());
        public Task PullModelAsync(string model, Action<OllamaPullStatus> onProgress, CancellationToken ct) =>
            PullBehavior?.Invoke(model, onProgress, ct) ?? Task.CompletedTask;
        public Task<bool> DeleteModelAsync(string model, CancellationToken ct) =>
            DeleteBehavior?.Invoke(model, ct) ?? Task.FromResult(true);
        public Task LoadModelAsync(string model, CancellationToken ct) => Task.CompletedTask;
        public Task UnloadModelAsync(string model, CancellationToken ct) => Task.CompletedTask;
        public Task<OllamaChatResponse> ChatAsync(string model, IReadOnlyList<OllamaChatMessage> messages, IReadOnlyList<OllamaToolDef>? tools, CancellationToken ct) =>
            throw new NotSupportedException("Not exercised by manager tests.");
    }

    private sealed class FakeProcessHost : IOllamaProcessHost
    {
        public Action? OnStart { get; set; }
        public IOllamaProcessHandle? HandleToReturn { get; set; }
        public int StartCount { get; private set; }
        public IReadOnlyDictionary<string, string>? LastEnvironment { get; private set; }

        public IOllamaProcessHandle Start(string exePath, string workingDirectory, IReadOnlyDictionary<string, string> environment)
        {
            StartCount++;
            LastEnvironment = environment;
            OnStart?.Invoke();
            return HandleToReturn ?? new FakeHandle();
        }

        private sealed class FakeHandle : IOllamaProcessHandle
        {
            public bool HasExited => false;
            public Task WaitForExitAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
            public void Kill()
            {
            }
        }
    }

    /// <summary>
    /// Backed by a real completion signal (not "complete on first call") so it
    /// supports the two independent concurrent waiters production code now has:
    /// the child-exit watcher started right after StartChildAsync succeeds, and
    /// StopChildAsync's own wait after Kill. "waited" is logged once regardless
    /// of how many callers observe the same exit.
    /// </summary>
    private sealed class OrderTrackingHandle : IOllamaProcessHandle
    {
        private readonly List<string> _order;
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waitedLogged;
        public OrderTrackingHandle(List<string> order) => _order = order;
        public bool HasExited => _exited.Task.IsCompleted;

        public async Task WaitForExitAsync(CancellationToken ct)
        {
            await _exited.Task.WaitAsync(ct).ConfigureAwait(false);
            if (Interlocked.Exchange(ref _waitedLogged, 1) == 0)
            {
                _order.Add("waited");
            }
        }

        public void Kill()
        {
            _order.Add("killed");
            _exited.TrySetResult();
        }
    }

    /// <summary>Simulates the child dying on its own (crash), independent of a
    /// deliberate Kill call, for exercising the unexpected-exit watcher.</summary>
    private sealed class CrashableHandle : IOllamaProcessHandle
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasExited => _exited.Task.IsCompleted;
        public Task WaitForExitAsync(CancellationToken ct) => _exited.Task.WaitAsync(ct);
        public void Kill() => _exited.TrySetResult();
        public void SimulateCrash() => _exited.TrySetResult();
    }
}
