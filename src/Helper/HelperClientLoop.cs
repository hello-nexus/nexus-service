#if WINDOWS
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Serialization;

namespace Nexus.Service.Helper;

/// <summary>
/// Helper-side pipe client: connect to <c>\\.\pipe\Nexus.Helper</c>, send the
/// hello envelope, then read envelopes and route them through
/// <see cref="HelperHandlerRegistry"/>. Reconnects with exponential backoff
/// when the pipe drops (service restart, transient close), so the helper
/// stays a long-lived companion regardless of service lifetime.
///
/// One instance lives for the lifetime of the helper process. Cancel the
/// token to shut it down.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HelperClientLoop
{
    private const int ConnectTimeoutMs = 5000;
    private const string LocalSystemSid = "S-1-5-18";

    private readonly HelperHandlerRegistry _registry;
    private readonly HelperOutbound _outbound;
    private readonly Action? _onDisconnected;
    private readonly Action? _onConnected;
    private readonly string _pipeName;
    private readonly Func<NamedPipeClientStream, bool> _verifyServer;

    // onDisconnected fires each time an established pipe drops (service stop,
    // crash, transient close). The tray uses it to hide the icon while the
    // service is down; the service re-pushes visibility on the next connect.
    // onConnected fires once the pipe accepts outbound sends.
    public HelperClientLoop(HelperHandlerRegistry registry, HelperOutbound outbound, Action? onDisconnected = null, Action? onConnected = null)
        : this(registry, outbound, onDisconnected, onConnected, pipeName: null, verifyServer: null)
    {
    }

    internal HelperClientLoop(
        HelperHandlerRegistry registry,
        HelperOutbound outbound,
        Action? onDisconnected,
        Action? onConnected,
        string? pipeName,
        Func<NamedPipeClientStream, bool>? verifyServer)
    {
        _registry = registry;
        _outbound = outbound;
        _onDisconnected = onDisconnected;
        _onConnected = onConnected;
        _pipeName = string.IsNullOrEmpty(pipeName) ? HelperPipeServer.PipeName : pipeName;
        _verifyServer = verifyServer ?? VerifyLocalSystemServiceServer;
    }

    public async Task RunAsync(CancellationToken exit)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!exit.IsCancellationRequested)
        {
            try
            {
                // Identification level: the service can identify the helper
                // (GetNamedPipeClientProcessId / token SID) without being able
                // to impersonate the interactive user.
                using var pipe = new NamedPipeClientStream(
                    serverName: ".",
                    pipeName: _pipeName,
                    direction: PipeDirection.InOut,
                    options: PipeOptions.Asynchronous,
                    impersonationLevel: TokenImpersonationLevel.Identification);

                await pipe.ConnectAsync(ConnectTimeoutMs, exit).ConfigureAwait(false);

                if (!_verifyServer(pipe))
                {
                    Console.Error.WriteLine("[helper-client] pipe server failed LocalSystem NexusService verification; closing");
                    throw new UnauthorizedAccessException("Pipe server is not the LocalSystem NexusService.");
                }

                await SendHelloAsync(pipe, exit).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(1);

                _outbound.SetActivePipe(pipe);
                try { _onConnected?.Invoke(); } catch { /* best-effort */ }
                try
                {
                    await ReadLoopAsync(pipe, exit).ConfigureAwait(false);
                }
                finally
                {
                    // Drain pending sends before letting the using-block
                    // dispose the pipe, so HelperOutbound never tries to
                    // write to a disposed stream.
                    await _outbound.ClearActivePipeAsync().ConfigureAwait(false);
                    // Only fires for an established connection (SetActivePipe
                    // ran above); a failed connect attempt never enters here.
                    try { _onDisconnected?.Invoke(); } catch { /* best-effort */ }
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[helper-client] pipe error: {ex.Message}");
                await _outbound.ClearActivePipeAsync().ConfigureAwait(false);
            }

            try { await Task.Delay(backoff, exit).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
        }
    }

    private static async Task SendHelloAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        var hello = new HelperHello
        {
            SessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId,
            Pid = Environment.ProcessId,
            Version = BuildInfo.Version,
            DownloadsDir = ResolveDownloadsDir(),
            SessionShuttingDown = OsShutdownGuard.SessionIsShuttingDown(),
        };
        var env = new HelperEnvelope
        {
            Type = "hello",
            Payload = JsonSerializer.SerializeToElement(hello, AppJsonContext.Default.HelperHello),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(env, AppJsonContext.Default.HelperEnvelope);
        // Direct write is safe here - the read loop hasn't started yet and
        // no helper-side provider can have a reference to the pipe.
        await Framing.WriteFrameAsync(pipe, bytes, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// SHGetKnownFolderPath rather than UserProfile + "Downloads" - the
    /// Downloads folder can be relocated via folder Properties → Location.
    /// </summary>
    private static string ResolveDownloadsDir()
    {
        try
        {
            var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B"); // FOLDERID_Downloads
            if (SHGetKnownFolderPath(in downloads, 0, IntPtr.Zero, out var raw) == 0 && raw != IntPtr.Zero)
            {
                try
                {
                    return System.Runtime.InteropServices.Marshal.PtrToStringUni(raw) ?? "";
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.FreeCoTaskMem(raw);
                }
            }
        }
        catch { }
        return "";
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && pipe.IsConnected)
        {
            var env = await ReadEnvelopeAsync(pipe, ct).ConfigureAwait(false);
            if (env is null) return;
            _ = HandleAsync(pipe, env, ct);
        }
    }

    private async Task HandleAsync(NamedPipeClientStream pipe, HelperEnvelope env, CancellationToken ct)
    {
        try
        {
            var result = await _registry.DispatchAsync(env, ct).ConfigureAwait(false);
            if (env.Id is null) return; // fire-and-forget; no reply expected

            var reply = new HelperEnvelope
            {
                Type = "result",
                Id = env.Id,
                Payload = JsonSerializer.SerializeToElement(result, AppJsonContext.Default.HelperResult),
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, AppJsonContext.Default.HelperEnvelope);
            // Never write the pipe directly: replies run concurrently with each other and telemetry.
            await _outbound.WriteReplyAsync(pipe, bytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[helper-client] handle failed for type={env.Type}: {Nexus.Service.Platform.ServiceLog.RedactableException(ex)}");
        }
    }

    private static async Task<HelperEnvelope?> ReadEnvelopeAsync(PipeStream pipe, CancellationToken ct)
    {
        var payload = await Framing.ReadFrameAsync(pipe, ct).ConfigureAwait(false);
        if (payload is null) return null;
        return JsonSerializer.Deserialize(payload, AppJsonContext.Default.HelperEnvelope);
    }

    /// <summary>
    /// Verifies that the connected named-pipe server is the live LocalSystem
    /// <c>NexusService</c> process:
    ///   1. Pipe object owner SID is <c>S-1-5-18</c> (LocalSystem) via READ_CONTROL.
    ///   2. Kernel server PID (<c>GetNamedPipeServerProcessId</c>) matches the live
    ///      SCM PID of <c>NexusService</c>.
    /// Both checks work for a standard (non-admin) interactive user without
    /// requiring <c>OpenProcessToken</c> on LocalSystem.
    /// </summary>
    internal static bool VerifyLocalSystemServiceServer(NamedPipeClientStream pipe)
    {
        try
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid) || serverPid == 0)
            {
                return false;
            }
            var ownerSid = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))?.Value;
            if (!WindowsServiceInstaller.TryQueryServiceProcessId(WindowsServiceInstaller.ServiceName, out var servicePid))
            {
                return false;
            }
            return IsTrustedServerIdentity(serverPid, ownerSid, servicePid);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsTrustedServerIdentity(uint serverPid, string? pipeOwnerSid, uint servicePid)
        => serverPid != 0
            && servicePid != 0
            && serverPid == servicePid
            && string.Equals(pipeOwnerSid, LocalSystemSid, StringComparison.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);
}
#endif
