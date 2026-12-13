using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Soundpad;
using Xunit;

namespace Nexus.Service.Tests.Soundpad;

/// <summary>Answers like Soundpad's pipe over a fixed "All sounds" list.</summary>
internal sealed class FakeSoundpad : SoundpadService
{
    public bool Running { get; set; }
    public List<SoundpadSound> Sounds { get; } = new();
    public List<string> Sent { get; } = new();

    public FakeSoundpad() : base(null) { }

    protected override Task<(string State, string? Text)> SendAsync(string command, CancellationToken ct)
    {
        Sent.Add(command);
        if (!Running)
        {
            return Task.FromResult<(string, string?)>(("notRunning", null));
        }
        if (command == "GetSoundlist()")
        {
            return Task.FromResult<(string, string?)>(("ready", Xml(Sounds)));
        }
        if (command.StartsWith("GetSoundlist("))
        {
            var index = int.Parse(command["GetSoundlist(".Length..command.IndexOf(',')]);
            var hit = Sounds.Where(s => s.Index == index).ToList();
            return Task.FromResult<(string, string?)>(("ready", hit.Count == 0 ? "R-404: no sound" : Xml(hit)));
        }
        return Task.FromResult<(string, string?)>(("ready", "R-200"));
    }

    private static string Xml(IEnumerable<SoundpadSound> sounds) =>
        "<Soundlist>" + string.Concat(sounds.Select(s => $"<Sound index=\"{s.Index}\" url=\"{s.Url}\" artist=\"\" title=\"{s.Title}\" duration=\"0:02\"/>")) + "</Soundlist>";
}

public class SoundpadServiceTests
{
    [Fact]
    public void ParseSoundlist_ReadsIndexTitleUrlAndFallsBackToFileName()
    {
        var sounds = SoundpadProtocol.ParseSoundlist(
            "<?xml version=\"1.0\"?><Soundlist><Sound index=\"1\" url=\"C:\\s\\airhorn.mp3\" artist=\"\" title=\"Air horn\" duration=\"0:03\"/>" +
            "<Sound index=\"2\" url=\"C:\\s\\bruh.wav\" title=\"\"/></Soundlist>");

        Assert.NotNull(sounds);
        Assert.Equal(2, sounds!.Count);
        Assert.Equal((1, "Air horn", @"C:\s\airhorn.mp3", "0:03"), (sounds[0].Index, sounds[0].Title, sounds[0].Url, sounds[0].Duration));
        Assert.Equal("bruh", sounds[1].Title);
    }

    [Theory]
    [InlineData("R-404: Command not found.")]
    [InlineData("")]
    [InlineData("<NotSoundlist/>")]
    [InlineData("<Soundlist><Sound")]
    public void ParseSoundlist_RejectsStatusCodesAndOtherReplies(string reply)
    {
        Assert.Null(SoundpadProtocol.ParseSoundlist(reply));
    }

    [Fact]
    public void ParseSoundlist_EmptyListIsAnEmptyList()
    {
        Assert.Empty(SoundpadProtocol.ParseSoundlist("<Soundlist></Soundlist>")!);
    }

    [Fact]
    public async Task Play_StoredIndexStillHoldingTheFile_PlaysIt()
    {
        var sp = new FakeSoundpad { Running = true };
        sp.Sounds.Add(new SoundpadSound { Index = 2, Url = @"C:\s\a.mp3", Title = "a" });

        Assert.Equal("ok", await sp.PlayAsync(2, @"C:\s\a.mp3", CancellationToken.None));
        Assert.Equal("DoPlaySound(2, true, true)", sp.Sent.Last());
        Assert.DoesNotContain("GetSoundlist()", sp.Sent);
    }

    [Fact]
    public async Task Play_FileMovedToAnotherIndex_PlaysItsNewIndex()
    {
        var sp = new FakeSoundpad { Running = true };
        sp.Sounds.Add(new SoundpadSound { Index = 2, Url = @"C:\s\other.mp3", Title = "other" });
        sp.Sounds.Add(new SoundpadSound { Index = 5, Url = @"C:\s\a.mp3", Title = "a" });

        Assert.Equal("ok", await sp.PlayAsync(2, @"C:\s\a.mp3", CancellationToken.None));
        Assert.Equal("DoPlaySound(5, true, true)", sp.Sent.Last());
    }

    [Fact]
    public async Task Play_FileRemovedFromSoundpad_IsNotFoundAndPlaysNothing()
    {
        var sp = new FakeSoundpad { Running = true };
        sp.Sounds.Add(new SoundpadSound { Index = 1, Url = @"C:\s\other.mp3", Title = "other" });

        Assert.Equal("notFound", await sp.PlayAsync(1, @"C:\s\gone.mp3", CancellationToken.None));
        Assert.DoesNotContain(sp.Sent, c => c.StartsWith("DoPlaySound"));
    }

    [Fact]
    public async Task List_WhenSoundpadIsNotRunning_ReportsNotRunning()
    {
        var result = await new FakeSoundpad { Running = false }.ListAsync(CancellationToken.None);

        Assert.Equal("notRunning", result.State);
        Assert.Empty(result.Sounds);
    }

    [Fact]
    public async Task UnconfiguredService_ReportsWithoutThrowing()
    {
        var result = await new SoundpadService(null).ListAsync(CancellationToken.None);

        Assert.Contains(result.State, new[] { "unsupported", "noSession" });
    }
}
