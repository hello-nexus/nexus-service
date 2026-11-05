using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;

namespace Nexus.Service.Lighting.CustomEffects;

public sealed record StudioAuthorResult(bool Ok, string? Id, string? Name, bool Applied, IReadOnlyList<string> Errors);

/// <summary>
/// Saves a model-authored Studio recipe through the same steps the dashboard's save takes: the
/// store's validation, the GL compile, the write, then the source registration and lighting broadcast.
/// The dashboard supplies the shader because the recipe compiler lives in the web build.
/// </summary>
public sealed class StudioEffectAuthor
{
    /// <summary>Ids this author mints start with this, which is also what limits an update to effects it made.</summary>
    public const string IdPrefix = "ai";

    private readonly CustomEffectStore _store;
    private readonly CustomFragCompiler _compile;
    private readonly ILightingProvider _lighting;
    private readonly MultiplexHub _hub;
    private readonly StudioCompileBroker _broker;

    public StudioEffectAuthor(CustomEffectStore store, CustomFragCompiler compile, ILightingProvider lighting, MultiplexHub hub, StudioCompileBroker broker)
    {
        _store = store;
        _compile = compile;
        _lighting = lighting;
        _hub = hub;
        _broker = broker;
    }

    private static StudioAuthorResult Fail(params string[] errors) => new(false, null, null, false, errors);

    public async Task<StudioAuthorResult> SaveAsync(string? name, string? recipeJson, string? effectId, bool apply, CancellationToken ct)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length is 0 or > CustomEffectStore.MaxNameLength)
        {
            return Fail($"name must be 1 to {CustomEffectStore.MaxNameLength} characters");
        }
        var rule = StudioRecipeRules.Validate(recipeJson);
        if (rule is not null)
        {
            return Fail(rule);
        }
        if (!_store.EnsureAvailable())
        {
            return Fail(CustomEffectStore.UnavailableMessage);
        }
        string id;
        if (string.IsNullOrEmpty(effectId))
        {
            id = NewId();
        }
        else
        {
            id = effectId;
            if (!id.StartsWith(IdPrefix, StringComparison.Ordinal) || _store.Get(id) is null)
            {
                return Fail($"effectId '{effectId}' is not an effect created through this tool; omit effectId to create a new one");
            }
        }

        var (reply, error) = await _broker.RequestAsync(StudioCompileBroker.KindCompile, recipeJson, ct).ConfigureAwait(false);
        if (reply is null)
        {
            return Fail(error ?? "no reply");
        }
        if (reply.Errors is { Count: > 0 })
        {
            return new StudioAuthorResult(false, null, null, false, reply.Errors);
        }
        if (string.IsNullOrEmpty(reply.Frag))
        {
            return Fail("the dashboard returned no shader");
        }
        var storedRecipe = reply.Recipe is { } r ? r.GetRawText() : recipeJson!;

        var problem = CustomEffectStore.Validate(id, trimmed, storedRecipe, reply.Frag);
        if (problem is not null)
        {
            return Fail(problem);
        }
        var compileError = _compile(reply.Frag);
        if (compileError is not null)
        {
            return Fail(compileError);
        }
        var (entry, putError) = _store.Put(id, trimmed, storedRecipe, reply.Frag);
        if (entry is null)
        {
            return Fail(putError ?? "rejected");
        }
        var key = ShaderLibrary.CustomPrefix + id;
        _lighting.ReloadCustomEffect(key);
        PanelTopics.BroadcastLighting(_hub);
        await _broker.AnnounceSaved(id).ConfigureAwait(false);

        if (apply)
        {
            Apply(key, storedRecipe);
        }
        return new StudioAuthorResult(true, id, entry.Name, apply, Array.Empty<string>());
    }

    // The recipe's own speed and wheel range become the running look; the baked shader reads the wheel from them.
    private void Apply(string key, string recipeJson)
    {
        var look = new AnimateEffectState();
        using var doc = JsonDocument.Parse(recipeJson);
        var root = doc.RootElement;
        _lighting.StartAnimate(new AnimateHeadlessStart
        {
            Effect = key,
            Intensity = look.Intensity,
            Speed = (int)Math.Round(Num(root, "speed", look.Speed)),
            Hue = (float)Num(root, "hue", look.Hue),
            Colorize = (float)Num(root, "colorize", look.Colorize),
            Saturation = (float)Num(root, "saturation", look.Saturation),
            Contrast = (float)Num(root, "contrast", look.Contrast),
            Persist = true,
        });
        PanelTopics.BroadcastLighting(_hub);
    }

    private static double Num(JsonElement root, string name, double fallback) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : fallback;

    private static string Base36(long value)
    {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        var chars = new System.Text.StringBuilder();
        do
        {
            chars.Insert(0, digits[(int)(value % 36)]);
            value /= 36;
        }
        while (value > 0);
        return chars.ToString();
    }

    private string NewId()
    {
        var stamp = IdPrefix + Base36(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var id = stamp;
        for (var n = 2; _store.Get(id) is not null; n++)
        {
            id = stamp + n;
        }
        return id;
    }
}
