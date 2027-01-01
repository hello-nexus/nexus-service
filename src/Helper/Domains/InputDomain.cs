#if WINDOWS
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Peripherals.Keeb;
using Nexus.Service.Serialization;

namespace Nexus.Service.Helper.Domains;

public sealed class NumLockRequest { }

/// <summary>The helper's Num Lock reading; On is null when the helper could not read it.</summary>
public sealed class NumLockResult
{
    public bool? On { get; set; }
}

/// <summary>
/// Service-to-helper keystroke injection. The service runs LocalSystem in
/// Session 0, where SendInput has no interactive desktop to inject into, so
/// the user-session helper injects the strokes itself, in its own session.
/// Reuses <see cref="InputterBody"/> unchanged as the wire payload, the same
/// chord representation <see cref="Nexus.Service.Peripherals.Keeb.IInputterProvider"/>
/// consumes locally.
/// </summary>
public static class InputCommands
{
    public const string SendKeysType = "input.sendKeys";
    public const string InjectTouchType = "input.touch";
    public const string NumLockType = "input.numLock";

    /// <summary>One helper's Num Lock toggle; Unsupported when that helper is older than this command.</summary>
    public static async Task<(bool? On, bool Unsupported)> ReadNumLockAsync(HelperConnection conn, CancellationToken ct = default)
    {
        var result = await conn.SendCommandAsync(
            NumLockType,
            new NumLockRequest(),
            AppJsonContext.Default.NumLockRequest,
            timeoutMs: 1000,
            ct: ct).ConfigureAwait(false);
        if (!result.Ok || result.Payload is null)
        {
            return (null, result.Error?.StartsWith(HelperHandlerRegistry.UnknownTypeError, System.StringComparison.Ordinal) == true);
        }
        try
        {
            return (JsonSerializer.Deserialize(result.Payload.Value, AppJsonContext.Default.NumLockResult)?.On, false);
        }
        catch (JsonException)
        {
            return (null, false);
        }
    }

    /// <summary>
    /// Blocks until the helper has injected, so contacts reach Windows in order. Goes to the
    /// console session's helper: the monitor belongs to the desktop on the console.
    /// </summary>
    public static bool InjectTouch(HelperRegistry registry, Nexus.Service.Models.Panel.TouchInjectBody body)
    {
        var conn = registry.GetForConsoleOrAny();
        if (conn is null)
        {
            return false;
        }
        var result = conn.SendCommandAsync(
            InjectTouchType,
            body,
            AppJsonContext.Default.TouchInjectBody,
            timeoutMs: 1000).GetAwaiter().GetResult();
        return result.Ok;
    }

    /// <summary>Injects through the caller's own helper when caller identity is present, else the console session's helper.</summary>
    public static async Task<bool> SendKeysAsync(HelperRegistry registry, InputterBody body, CancellationToken ct = default, Nexus.Service.Auth.LoopbackPeerInfo? caller = null)
    {
        var conn = SystemCommands.ResolveTarget(registry, caller, preferConsole: true);
        if (conn is null)
        {
            return false;
        }
        var result = await conn.SendCommandAsync(
            SendKeysType,
            body,
            AppJsonContext.Default.InputterBody,
            timeoutMs: 5000,
            ct: ct).ConfigureAwait(false);
        if (!result.Ok)
        {
            Nexus.Service.Platform.ServiceLog.Warn($"[input-win] helper keystroke send failed: {result.Error}");
        }
        return result.Ok;
    }
}

/// <summary>The deck's Num Lock reader on Windows: the console session's helper, remembering one too old to answer until a new helper connects.</summary>
public sealed class HelperNumLockReader
{
    private readonly HelperRegistry? _registry;
    private HelperConnection? _unsupported;

    public HelperNumLockReader(HelperRegistry? registry) { _registry = registry; }

    public async Task<bool?> ReadAsync(CancellationToken ct)
    {
        var conn = _registry?.GetForConsoleOrAny();
        if (conn is null)
        {
            // An interactive (non-service) run shares the user's session.
            return System.Environment.UserInteractive ? Nexus.Service.Platform.Windows.NumLockKey.IsOn() : null;
        }
        if (ReferenceEquals(conn, Volatile.Read(ref _unsupported)))
        {
            return null;
        }
        var (on, unsupported) = await InputCommands.ReadNumLockAsync(conn, ct).ConfigureAwait(false);
        if (unsupported)
        {
            Volatile.Write(ref _unsupported, conn);
        }
        return on;
    }
}

[SupportedOSPlatform("windows")]
public sealed class InputHandler
{
    public void Register(HelperHandlerRegistry registry)
    {
        registry.Register(InputCommands.SendKeysType, (env, _) =>
        {
            var ok = false;
            if (env.Payload is not null)
            {
                var body = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.InputterBody);
                if (body is not null)
                {
                    new Nexus.Service.Peripherals.Keeb.WindowsInputter().Send(body);
                    ok = true;
                }
            }
            return Task.FromResult(ok ? env.Ok() : HelperResult.Fail(env.Id, "send keys failed"));
        });
        registry.Register(InputCommands.NumLockType, (env, _) => Task.FromResult(new HelperResult
        {
            Id = env.Id ?? "",
            Ok = true,
            Payload = JsonSerializer.SerializeToElement(new NumLockResult { On = Nexus.Service.Platform.Windows.NumLockKey.IsOn() }, AppJsonContext.Default.NumLockResult),
        }));
        registry.Register(InputCommands.InjectTouchType, (env, _) =>
        {
            var body = env.Payload is null
                ? null
                : JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.TouchInjectBody);
            var ok = body is not null && TouchInjector.Inject(body);
            return Task.FromResult(ok ? env.Ok() : HelperResult.Fail(env.Id, "touch injection failed"));
        });
    }
}
#endif
