using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Assist.Session;
using Nexus.Service.FocusModes;
using Nexus.Service.Platform;

namespace Nexus.Service.Assist.Directory;

/// <summary>
/// Fetches the offline-signed K_dir brand directory envelope over HTTPS and applies it
/// to <see cref="IBrandDirectoryService"/> (Spec Section 6.1).
/// </summary>
public interface IBrandDirectoryFetcher
{
    bool IsConfigured { get; }
    Task<BrandDirectoryUpdateResult> FetchAndApplyAsync(CancellationToken ct = default);
}

/// <summary>
/// Bounded HTTPS fetcher for the K_dir-signed brand directory envelope.
/// Enforces https:// only, disables HTTP redirects, sends Cache-Control: no-store,
/// and fails closed with zero network traffic when unprovisioned (empty K_dir or no URL).
/// </summary>
public sealed class HttpBrandDirectoryFetcher : IBrandDirectoryFetcher, IDisposable
{
    public const int MaxDirectoryBytes = 128 * 1024; // 128 KiB hard cap (envelope payload max is 65000 B)

    private readonly IBrandDirectoryService _directoryService;
    private readonly IAssistClock _clock;
    private readonly Uri? _directoryUri;
    private readonly HttpClient? _http;
    private readonly bool _ownsHttp;
    private readonly Action<string> _log;

    public bool IsConfigured => _directoryUri is not null && _directoryService.HasPinnedRootKeys;

    public HttpBrandDirectoryFetcher(
        IBrandDirectoryService directoryService,
        string? directoryUrl,
        IAssistClock? clock = null,
        HttpClient? httpClient = null,
        Action<string>? log = null)
    {
        _directoryService = directoryService ?? throw new ArgumentNullException(nameof(directoryService));
        _clock = clock ?? SystemAssistClock.Instance;
        _log = log ?? (msg => ServiceLog.Warn(msg));

        if (!string.IsNullOrWhiteSpace(directoryUrl)
            && Uri.TryCreate(directoryUrl.Trim(), UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(uri.UserInfo))
        {
            _directoryUri = uri;
            if (httpClient is not null)
            {
                _http = httpClient;
                _ownsHttp = false;
            }
            else
            {
                var handler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromSeconds(10),
                };
                _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
                _ownsHttp = true;
            }
        }
    }

    public async Task<BrandDirectoryUpdateResult> FetchAndApplyAsync(CancellationToken ct = default)
    {
        if (!_directoryService.HasPinnedRootKeys)
        {
            return BrandDirectoryUpdateResult.Fail(
                BrandDirectoryFailure.InvalidEnvelope,
                "Brand directory root keys are not provisioned (fail closed).");
        }

        if (_directoryUri is null || _http is null)
        {
            return BrandDirectoryUpdateResult.Fail(
                BrandDirectoryFailure.MissingDirectory,
                "Brand directory URL is not configured (fail closed).");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _directoryUri);
            req.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return BrandDirectoryUpdateResult.Fail(
                    BrandDirectoryFailure.MissingDirectory,
                    $"Brand directory fetch failed with HTTP {(int)resp.StatusCode}.");
            }

            if (resp.Content.Headers.ContentLength is > MaxDirectoryBytes)
            {
                return BrandDirectoryUpdateResult.Fail(
                    BrandDirectoryFailure.InvalidEnvelope,
                    $"Brand directory response exceeded maximum allowed size ({MaxDirectoryBytes} bytes).");
            }

            var bytes = await ReadBoundedAsync(resp.Content, ct).ConfigureAwait(false);
            if (bytes is null)
            {
                return BrandDirectoryUpdateResult.Fail(
                    BrandDirectoryFailure.InvalidEnvelope,
                    $"Brand directory response exceeded maximum allowed size ({MaxDirectoryBytes} bytes).");
            }

            return _directoryService.ApplySignedDirectory(bytes, _clock.UtcNowUnixSeconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log($"[assist] brand directory fetch failed: {ex.GetType().Name}: {ex.Message}");
            return BrandDirectoryUpdateResult.Fail(
                BrandDirectoryFailure.MissingDirectory,
                $"Brand directory fetch error: {ex.GetType().Name}");
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            if (ms.Length + read > MaxDirectoryBytes)
                return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http?.Dispose();
    }
}

/// <summary>
/// Background 6-hour poller for the K_dir-signed brand directory (Spec Section 6.1).
/// Strictly inert unless provisioned (non-empty K_dir, configured HTTPS URL, and at least one
/// Marketplace-installed app with approved support.assist capability).
/// Re-evaluates active offers/sessions whenever a directory poll completes.
/// </summary>
public sealed class BrandDirectoryPoller : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);

    private readonly IBrandDirectoryService _directoryService;
    private readonly IBrandDirectoryFetcher _fetcher;
    private readonly Func<bool> _hasInstalledSupportAssistApp;
    private readonly Func<Task>? _onDirectoryEvaluated;
    private readonly Action<string> _log;

    public BrandDirectoryPoller(
        IBrandDirectoryService directoryService,
        IBrandDirectoryFetcher fetcher,
        Func<bool> hasInstalledSupportAssistApp,
        Func<Task>? onDirectoryEvaluated = null,
        Action<string>? log = null)
    {
        _directoryService = directoryService ?? throw new ArgumentNullException(nameof(directoryService));
        _fetcher = fetcher ?? throw new ArgumentNullException(nameof(fetcher));
        _hasInstalledSupportAssistApp = hasInstalledSupportAssistApp ?? throw new ArgumentNullException(nameof(hasInstalledSupportAssistApp));
        _onDirectoryEvaluated = onDirectoryEvaluated;
        _log = log ?? (msg => ServiceLog.Warn(msg));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            await Task.Delay(InitialDelay, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            try
            {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log($"[assist] brand directory poll failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Runs one poll cycle. Returns true if an HTTP fetch was attempted; false if skipped (inert/focus-held).
    /// </summary>
    public async Task<bool> PollOnceAsync(CancellationToken ct = default)
    {
        // Inert unless provisioned and an app with approved support.assist is installed.
        if (!_directoryService.HasPinnedRootKeys || !_fetcher.IsConfigured)
            return false;

        if (!_hasInstalledSupportAssistApp())
            return false;

        if (FocusNetworkGate.IsHeld)
            return false;

        _ = await _fetcher.FetchAndApplyAsync(ct).ConfigureAwait(false);

        if (_onDirectoryEvaluated is not null)
        {
            await _onDirectoryEvaluated().ConfigureAwait(false);
        }

        return true;
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
