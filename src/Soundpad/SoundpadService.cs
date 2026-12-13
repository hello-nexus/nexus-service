using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Platform;

namespace Nexus.Service.Soundpad;

/// <summary>GET /system/soundpad/sounds. State: unsupported | noSession | notRunning | ready | error.</summary>
public sealed class SoundpadListResult
{
    public string State { get; set; } = "";
    public List<SoundpadSound> Sounds { get; set; } = new();
}

/// <summary>POST /system/soundpad/play body.</summary>
public sealed class SoundpadPlayBody
{
    public int Index { get; set; }
    public string? Path { get; set; }
}

/// <summary>Soundpad (Windows only) driven through its remote-control pipe.</summary>
public class SoundpadService
{
    private readonly IServiceProvider? _sp;

    public SoundpadService(IServiceProvider? sp) => _sp = sp;

    /// <summary>One remote-control round trip: (state, reply text). State is ready on a reply.</summary>
    protected virtual async Task<(string State, string? Text)> SendAsync(string command, CancellationToken ct)
    {
#if WINDOWS
        if (_sp?.GetService(typeof(Nexus.Service.Helper.HelperRegistry)) is not Nexus.Service.Helper.HelperRegistry registry)
        {
            return ("noSession", null);
        }
        var reply = await Nexus.Service.Helper.Domains.SoundpadCommands.SendAsync(registry, command, ct).ConfigureAwait(false);
        return reply?.Status switch
        {
            null => ("noSession", null),
            "ok" => ("ready", reply.Text),
            "notRunning" => ("notRunning", null),
            _ => ("error", reply.Text),
        };
#else
        await Task.CompletedTask.ConfigureAwait(false);
        return ("unsupported", null);
#endif
    }

    public async Task<SoundpadListResult> ListAsync(CancellationToken ct)
    {
        var (state, text) = await SendAsync(SoundpadProtocol.SoundlistCommand, ct).ConfigureAwait(false);
        if (state != "ready")
        {
            return new SoundpadListResult { State = state };
        }
        var sounds = SoundpadProtocol.ParseSoundlist(text);
        if (sounds is null)
        {
            ServiceLog.Warn($"[soundpad] GetSoundlist unreadable reply: {Truncate(text)}");
            return new SoundpadListResult { State = "error" };
        }
        return new SoundpadListResult { State = "ready", Sounds = sounds };
    }

    /// <summary>ok | notFound (the bound file is no longer in Soundpad) | a non-ready send state | failed.</summary>
    public async Task<string> PlayAsync(int index, string? path, CancellationToken ct)
    {
        if (index < 1)
        {
            return "notFound";
        }
        var target = (int?)index;
        if (!string.IsNullOrEmpty(path))
        {
            var (state, text) = await SendAsync(SoundpadProtocol.SoundAtCommand(index), ct).ConfigureAwait(false);
            if (state != "ready")
            {
                return state;
            }
            var at = SoundpadProtocol.ParseSoundlist(text) ?? new List<SoundpadSound>();
            target = SoundpadProtocol.Resolve(index, path, at);
            if (target is null)
            {
                var all = await ListAsync(ct).ConfigureAwait(false);
                if (all.State != "ready")
                {
                    return all.State;
                }
                target = SoundpadProtocol.Resolve(index, path, all.Sounds);
            }
            if (target is null)
            {
                return "notFound";
            }
        }
        return await RunAsync(SoundpadProtocol.PlayCommand(target.Value), ct).ConfigureAwait(false);
    }

    public Task<string> StopAsync(CancellationToken ct) => RunAsync(SoundpadProtocol.StopCommand, ct);

    private async Task<string> RunAsync(string command, CancellationToken ct)
    {
        var (state, text) = await SendAsync(command, ct).ConfigureAwait(false);
        if (state != "ready")
        {
            return state;
        }
        if (!SoundpadProtocol.IsSuccess(text))
        {
            ServiceLog.Warn($"[soundpad] {command} -> {Truncate(text)}");
            return "failed";
        }
        return "ok";
    }

    private static string Truncate(string? s) => s is null ? "(none)" : s.Length <= 120 ? s : s[..120];
}
