#if WINDOWS
using System;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Nexus.Service.Helper;

/// <summary>
/// Named-pipe accept loop. One server instance at a time; on
/// WaitForConnectionAsync it hands the pipe off to HelperConnection.RunAsync
/// and immediately re-arms by creating the next server instance. The pipe
/// is created with a DACL granting access only to LocalSystem and the
/// interactive user; that replaces any bearer-token handshake.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HelperPipeServer : BackgroundService
{
    public const string PipeName = "Nexus.Helper";

    private readonly HelperRegistry _registry;
    private int _activeServerInstances;

    public HelperPipeServer(HelperRegistry registry)
    {
        _registry = registry;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        bool runningAsSystem;
        using (var identity = WindowsIdentity.GetCurrent())
            runningAsSystem = identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
        var sec = BuildSecurity(ownedBySystem: runningAsSystem);
        while (!ct.IsCancellationRequested)
        {
            var isFirstInstance = Volatile.Read(ref _activeServerInstances) == 0;
            NamedPipeServerStream server;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    pipeName: PipeName,
                    direction: PipeDirection.InOut,
                    maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
                    transmissionMode: PipeTransmissionMode.Byte,
                    options: BuildPipeOptions(isFirstInstance),
                    inBufferSize: 64 * 1024,
                    outBufferSize: 64 * 1024,
                    pipeSecurity: sec);
                Interlocked.Increment(ref _activeServerInstances);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[helper-pipe] create failed: {ex.Message}");
                await Task.Delay(2000, ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { server.Dispose(); } catch { }
                Interlocked.Decrement(ref _activeServerInstances);
                return;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[helper-pipe] wait failed: {ex.Message}");
                try { server.Dispose(); } catch { }
                Interlocked.Decrement(ref _activeServerInstances);
                continue;
            }

            // Hand off; the next iteration immediately accepts the next helper.
            // RunAsync owns the server pipe lifetime from here.
            _ = HelperConnection.RunAsync(server, _registry, ct, () => Interlocked.Decrement(ref _activeServerInstances));
        }
    }

    internal static PipeOptions BuildPipeOptions(bool isFirstInstance)
        => isFirstInstance
            ? PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance
            : PipeOptions.Asynchronous;

    internal static PipeSecurity BuildSecurity(bool ownedBySystem)
    {
        var sec = new PipeSecurity();
        // A LocalSystem token's default owner is BUILTIN\Administrators, and
        // HelperClientLoop refuses any pipe not owned by S-1-5-18. Only a
        // SYSTEM token may name S-1-5-18 as owner (ERROR_INVALID_OWNER otherwise).
        if (ownedBySystem)
            sec.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        sec.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        // INTERACTIVE (S-1-5-4): users currently logged on at the console or
        // RDP-attached. Helper process is launched into this group via the
        // schtasks /RU <username> /IT hop, so it carries this SID.
        // Deliberately omit CreateNewInstance so no interactive process can
        // attach a rogue server instance to the pipe.
        sec.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        return sec;
    }
}
#endif
