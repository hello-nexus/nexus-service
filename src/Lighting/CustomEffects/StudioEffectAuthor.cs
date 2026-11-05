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

public sealed record StudioAuthorResult(bool Ok, string? Id, string? Name, bool Applied, IReadOnlyList<string> Errors, string? Note = null);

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

    // UpdatedAt of this author's own last write per effect. Any later save (a Studio edit) moves the
    // stored UpdatedAt past it, so a mismatch means the user touched the effect and it is no longer ours to replace.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _lastWritten = new(StringComparer.Ordinal);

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
        string? note = null;
        var id = "";
        if (!string.IsNullOrEmpty(effectId))
        {
            if (!effectId.StartsWith(IdPrefix, StringComparison.Ordinal) || _store.Get(effectId) is null)
            {
                return Fail($"effectId '{effectId}' is not an effect created through this tool; omit effectId to create a new one");
            }
            if (OwnsUnchanged(effectId))
            {
                id = effectId;
            }
            else
            {
                note = "The effect was edited since it was created here (or the service restarted), so it was left alone and this was saved as a new effect.";
            }
        }
        if (id.Length == 0)
        {
            id = NewId();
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
        // The stored recipe is the dashboard's, not the caller's: hold it to the same rule.
        var storedRule = StudioRecipeRules.Validate(storedRecipe);
        if (storedRule is not null)
        {
            return Fail("the dashboard returned a recipe that breaks the color rule: " + storedRule);
        }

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
        // Re-checked after the dashboard round trip: a Studio save during it also ends our claim.
        if (id == effectId && !OwnsUnchanged(id))
        {
            return Fail("the effect was edited while this was compiling; call again without effectId to save a new effect");
        }
        var (entry, putError) = _store.Put(id, trimmed, storedRecipe, reply.Frag);
        if (entry is null)
        {
            return Fail(putError ?? "rejected");
        }
        _lastWritten[id] = entry.UpdatedAt;
        var key = ShaderLibrary.CustomPrefix + id;
        _lighting.ReloadCustomEffect(key);
        PanelTopics.BroadcastLighting(_hub);
        await _broker.AnnounceSaved(id).ConfigureAwait(false);

        if (apply)
        {
            Apply(key, storedRecipe);
        }
        return new StudioAuthorResult(true, id, entry.Name, apply, Array.Empty<string>(), note);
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
            Speed = (int)Math.Round(Num(root, "speed", look.Speed, -MaxSpeed, MaxSpeed)),
            Hue = (float)Num(root, "hue", look.Hue, 0, 1),
            Colorize = (float)Num(root, "colorize", look.Colorize, 0, 1),
            Saturation = (float)Num(root, "saturation", look.Saturation, 0, MaxGain),
            Contrast = (float)Num(root, "contrast", look.Contrast, 0, MaxGain),
            Persist = true,
        });
        PanelTopics.BroadcastLighting(_hub);
    }

    // The stored recipe is the caller's raw JSON, so the running look clamps before any int or float cast.
    private const int MaxSpeed = 100;
    private const double MaxGain = 2;

    private static double Num(JsonElement root, string name, double fallback, double min, double max) =>
        Math.Clamp(
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : fallback,
            min, max);

    private bool OwnsUnchanged(string id) =>
        _lastWritten.TryGetValue(id, out var stamp) && _store.Get(id) is { } e && e.UpdatedAt == stamp;

    // Random, so two creates in the same instant cannot mint the same id.
    private static string NewId() => IdPrefix + Guid.NewGuid().ToString("N")[..12];
}
