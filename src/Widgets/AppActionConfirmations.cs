using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace Nexus.Service.Widgets;

/// <summary>
/// One-time confirmations for the host actions that act on the user's machine (power, launching, key presses). The Nexus
/// window shows the user a dialog naming the app and the exact action, and only on a yes asks for a token here; the
/// dispatch gate then runs the action only when it carries that token. The token is bound to the app, the action and the
/// arguments, is used once and expires, so a widget or a direct request cannot run the action without the dialog having
/// been answered for exactly that call.
/// </summary>
public sealed class AppActionConfirmations
{
    /// <summary>How long a confirmed call may wait before it is sent; the dialog and the dispatch are one gesture.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    // A host asks once per user click, so this only bounds a caller that mints and never spends.
    public const int MaxOutstanding = 64;

    private sealed record Pending(string AppId, string Action, string ArgsKey, DateTimeOffset Expires);

    // One lock over the whole table: the cap is a count, so the sweep, the count and the add must be one step.
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public AppActionConfirmations(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Issues a token for exactly this call, or null when too many are outstanding.</summary>
    public string? Issue(string appId, string action, Dictionary<string, JsonElement>? args)
    {
        var now = _time.GetUtcNow();
        var argsKey = ArgsKey(args);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        lock (_gate)
        {
            foreach (var key in _pending.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToList())
            {
                _pending.Remove(key);
            }
            if (_pending.Count >= MaxOutstanding) return null;
            _pending[token] = new Pending(appId, action, argsKey, now + Lifetime);
        }
        return token;
    }

    /// <summary>
    /// True once, for the call the token was issued for. A token that is presented is spent whether or not it matches, so
    /// a wrong guess never leaves a usable one behind.
    /// </summary>
    public bool TryConsume(string? token, string appId, string action, Dictionary<string, JsonElement>? args)
    {
        if (string.IsNullOrEmpty(token)) return false;
        Pending? pending;
        lock (_gate)
        {
            if (!_pending.Remove(token, out pending)) return false;
        }
        return pending.Expires > _time.GetUtcNow()
            && string.Equals(pending.AppId, appId, StringComparison.Ordinal)
            && string.Equals(pending.Action, action, StringComparison.Ordinal)
            && string.Equals(pending.ArgsKey, ArgsKey(args), StringComparison.Ordinal);
    }

    /// <summary>The arguments the caller chose, as one canonical string: the host's own <c>__appId</c> is not one of them and key order does not matter.</summary>
    internal static string ArgsKey(Dictionary<string, JsonElement>? args)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in (args ?? new Dictionary<string, JsonElement>()).Where(a => a.Key != "__appId").OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(name);
                Write(writer, value);
            }
            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) Write(writer, item);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
