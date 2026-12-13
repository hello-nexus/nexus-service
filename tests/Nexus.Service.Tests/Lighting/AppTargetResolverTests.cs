using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Service.Games;
using Nexus.Service.Lighting;
using Xunit;

namespace Nexus.Service.Tests.Lighting;

public sealed class AppTargetResolverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-app-target-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private GameCatalog CatalogWith(params string[] exeNames)
    {
        var dir = Path.Combine(_root, "Hades");
        Directory.CreateDirectory(dir);
        foreach (var exe in exeNames)
        {
            File.WriteAllText(Path.Combine(dir, exe), exe);
        }
        return new GameCatalog(NullLogger<GameCatalog>.Instance, new List<(string, GameIdentity)>
        {
            (dir, new GameIdentity("steam:1145360", "Hades", "steam", "1145360")),
        });
    }

    private static AppTargetResolver Resolver(GameCatalog? games, string[] running, string? path = null) =>
        new(games, () => running, _ => path);

    [Fact]
    public void A_game_key_resolves_to_its_executable_name()
    {
        var result = Resolver(CatalogWith("Hades.exe"), Array.Empty<string>()).Resolve("steam:1145360");

        Assert.Null(result.Problem);
        Assert.Equal("hades", result.Target!.ProcessName);
        Assert.Equal("Hades", result.Target.DisplayName);
        Assert.Equal("steam:1145360", result.Target.GameKey);
    }

    [Fact]
    public void A_running_game_process_wins_over_the_largest_executable()
    {
        var catalog = CatalogWith("Hades.exe", "HadesLauncher.exe");

        var result = Resolver(catalog, new[] { "HadesLauncher" }).Resolve("steam:1145360");

        Assert.Equal("hadeslauncher", result.Target!.ProcessName);
    }

    [Fact]
    public void Several_running_game_processes_are_reported_as_ambiguous()
    {
        var catalog = CatalogWith("Hades.exe", "HadesLauncher.exe");

        var result = Resolver(catalog, new[] { "Hades", "HadesLauncher" }).Resolve("steam:1145360");

        Assert.Null(result.Target);
        Assert.Contains("several running processes", result.Problem);
    }

    [Fact]
    public void A_running_process_name_resolves_without_a_catalog_match()
    {
        var result = Resolver(null, new[] { "Chrome" }).Resolve("chrome.exe");

        Assert.Equal("chrome", result.Target!.ProcessName);
        Assert.Null(result.Target.GameKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nothing-like-this")]
    public void An_unknown_or_empty_app_is_a_problem(string app)
    {
        var result = Resolver(null, Array.Empty<string>()).Resolve(app);

        Assert.Null(result.Target);
        Assert.False(string.IsNullOrEmpty(result.Problem));
    }
}
