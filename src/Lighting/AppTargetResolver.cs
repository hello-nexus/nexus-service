using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nexus.Service.Games;

namespace Nexus.Service.Lighting;

/// <summary>The app a lighting look is for: the process name the focus signal reports, how it is shown,
/// and what is known about its files.</summary>
/// <param name="GameKey">The game key when the app was named by one, else null.</param>
/// <param name="ExePath">The executable's path when it is known, else null.</param>
public sealed record AppTarget(string ProcessName, string DisplayName, string? GameKey, string? ExePath);

/// <summary>Either a target or the reason there is none, worded for the model to relay.</summary>
public readonly record struct AppTargetResult(AppTarget? Target, string? Problem);

/// <summary>Turns "a game key or a process name" into the process an app preset binds to.</summary>
public sealed class AppTargetResolver
{
    // Deep enough for <Project>/Binaries/Win64/, the same reach the game art resolver searches.
    private const int MaxSearchDepth = 3;

    private readonly GameCatalog? _games;
    private readonly Func<IReadOnlyList<string>> _runningNames;
    private readonly Func<string, string?> _executablePath;

    public AppTargetResolver(GameCatalog? games, Func<IReadOnlyList<string>> runningNames, Func<string, string?> executablePath)
    {
        _games = games;
        _runningNames = runningNames;
        _executablePath = executablePath;
    }

    public AppTargetResult Resolve(string? app)
    {
        var name = (app ?? "").Trim();
        if (name.Length == 0)
        {
            return new(null, "'app' is required: a gameKey from get_game_sessions or a process name from get_top_apps.");
        }
        if (_games is not null && _games.TryGetIdentity(name, out var game) && _games.TryGetInstallDir(name, out var installDir))
        {
            return ResolveGame(game, installDir);
        }

        var key = AppPresetMatching.ProcessKey(name);
        var path = key.Length > 0 ? _executablePath(key) : null;
        var running = key.Length > 0 && _runningNames().Any(n => AppPresetMatching.ProcessKey(n) == key);
        if (path is null && !running)
        {
            return new(null, $"'{name}' is neither an installed game key nor a running process. Use a gameKey from get_game_sessions or an exact process name from get_top_apps.");
        }
        var shown = Path.GetFileNameWithoutExtension(path ?? "");
        return new(new AppTarget(key, shown.Length > 0 ? shown : name, null, path), null);
    }

    private AppTargetResult ResolveGame(GameIdentity game, string installDir)
    {
        List<string> candidates;
        try
        {
            candidates = GameArtResolver.FindExecutables(installDir, MaxSearchDepth);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            candidates = new List<string>();
        }

        // A game running right now settles which of its executables the focus signal will report.
        var running = _runningNames();
        var live = candidates
            .Where(c => running.Any(n => AppPresetMatching.ProcessKey(n) == AppPresetMatching.ProcessKey(Path.GetFileNameWithoutExtension(c))))
            .GroupBy(c => AppPresetMatching.ProcessKey(Path.GetFileNameWithoutExtension(c)))
            .Select(g => g.First())
            .ToList();
        if (live.Count > 1)
        {
            var names = string.Join(", ", live.Select(Path.GetFileNameWithoutExtension));
            return new(null, $"'{game.Name}' has several running processes ({names}). Say which one the lighting should follow, as a process name.");
        }

        var exe = live.Count == 1 ? live[0] : GameArtResolver.PickGameExecutable(installDir);
        if (exe.Length == 0)
        {
            return new(null, $"Could not find '{game.Name}' executable to follow. Start the game and use its process name from get_top_apps.");
        }
        var processKey = AppPresetMatching.ProcessKey(Path.GetFileNameWithoutExtension(exe));
        return new(new AppTarget(processKey, game.Name, game.GameKey, exe), null);
    }
}
