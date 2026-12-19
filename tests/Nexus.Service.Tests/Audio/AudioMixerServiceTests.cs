using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Activity;
using Nexus.Service.Audio;
using Nexus.Service.Models.Activity;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Audio;

/// <summary>
/// Covers the two things the mixer adds over the OS volume mixer: a level that
/// survives the app restarting, and a preset that applies to apps which are not
/// even running. The Core Audio session walk itself is faked here - it lives in
/// the user-session helper and has no headless oracle (see
/// WindowsAudioSessionEnumerator).
/// </summary>
public sealed class AudioMixerServiceTests
{
    [Fact]
    public void MidDragVolumeMovesTheLevelButRemembersNothing()
    {
        var (mixer, sessions, store) = Build(Strip("spotify", 0.8));

        mixer.SetVolume("spotify", 0.3, commit: false, "mixer");

        Assert.Equal(new List<(string, double)> { ("spotify", 0.3) }, sessions.VolumeWrites);
        Assert.Empty(store.Load().AudioMixer.Levels);
    }

    [Fact]
    public void ReleasingTheSliderRemembersTheLevel()
    {
        var (mixer, _, store) = Build(Strip("spotify", 0.8, name: "Spotify"));

        mixer.SetVolume("spotify", 0.3, commit: true, "mixer");

        var level = store.Load().AudioMixer.Levels["spotify"];
        Assert.Equal(0.3, level.Volume);
        Assert.Equal("Spotify", level.Name);
    }

    [Fact]
    public void MuteIsAlwaysRemembered()
    {
        var (mixer, _, store) = Build(Strip("discord", 1.0));

        mixer.SetMuted("discord", true, "mixer");

        Assert.True(store.Load().AudioMixer.Levels["discord"].Muted);
    }

    [Fact]
    public void MutingANewAppSavesWithFullVolume()
    {
        var (mixer, _, store) = Build(Strip("discord", 0.4, name: "Discord"));

        mixer.SetMuted("discord", true, "mixer");

        var level = store.Load().AudioMixer.Levels["discord"];
        Assert.True(level.Muted);
        Assert.Equal(1.0, level.Volume);
        Assert.Equal("Discord", level.Name);
    }

    [Fact]
    public void SystemSoundsIsNeverRestoredEvenWhenASavedLevelExists()
    {
        var fake = new FakeSessions();
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.AudioMixer.Levels[AudioMixerIds.SystemSounds] = new AudioMixerLevelDto { Name = "System Sounds", Volume = 0.0 };
            s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.3 };
        });
        _ = new AudioMixerService(fake, new FakeVolume(), new FakeDevices(), store, new MultiplexHub());

        fake.Replace(Strip(AudioMixerIds.SystemSounds, 1.0, "System Sounds"), Strip("spotify", 1.0, "Spotify"));

        Assert.Equal(new List<(string, double)> { ("spotify", 0.3) }, fake.VolumeWrites);

        fake.VolumeWrites.Clear();
        fake.Replace();
        fake.Replace(Strip(AudioMixerIds.SystemSounds, 1.0, "System Sounds"), Strip("spotify", 1.0, "Spotify"));

        Assert.Equal(new List<(string, double)> { ("spotify", 0.3) }, fake.VolumeWrites);
    }

    [Fact]
    public void SystemSoundsVolumeAndMuteApplyLiveWithoutSavingOrPresetCapture()
    {
        var logs = new List<string>();
        var fake = new FakeSessions();
        var store = new InMemoryConfigStore();
        var mixer = new AudioMixerService(fake, new FakeVolume(), new FakeDevices(), store, new MultiplexHub(), logs.Add);
        fake.Replace(Strip(AudioMixerIds.SystemSounds, 0.8, "System Sounds"), Strip("game", 0.7, "Game"));

        mixer.SetVolume(AudioMixerIds.SystemSounds, 0.4, commit: true, "mixer");
        mixer.SetMuted(AudioMixerIds.SystemSounds, true, "mixer");
        mixer.LogLevelSaved(AudioMixerIds.SystemSounds, 0.4, "deck");
        mixer.SetVolume("game", 0.7, commit: true, "mixer");

        Assert.Contains((AudioMixerIds.SystemSounds, 0.4), fake.VolumeWrites);
        Assert.Contains((AudioMixerIds.SystemSounds, true), fake.MuteWrites);
        Assert.False(store.Load().AudioMixer.Levels.ContainsKey(AudioMixerIds.SystemSounds));
        Assert.Equal(0.7, store.Load().AudioMixer.Levels["game"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved game volume 0.70 source=mixer" }, logs);

        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Live" }).Preset!;
        Assert.Equal("game", Assert.Single(preset.Apps).Id);
    }

    [Fact]
    public void ApplyingAPresetAppliesSystemSoundsLiveWithoutSavingOrLoggingIt()
    {
        var logs = new List<string>();
        var fake = new FakeSessions();
        var store = new InMemoryConfigStore();
        var mixer = new AudioMixerService(fake, new FakeVolume(), new FakeDevices(), store, new MultiplexHub(), logs.Add);
        fake.Replace(Strip(AudioMixerIds.SystemSounds, 1.0, "System Sounds"), Strip("game", 1.0, "Game"));

        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody
        {
            Name = "Quiet",
            Apps = new List<AudioMixerPresetEntryDto>
            {
                new() { Id = AudioMixerIds.SystemSounds, Name = "System Sounds", Volume = 0.25, Muted = true },
                new() { Id = "game", Name = "Game", Volume = 0.6, Muted = false },
            },
        }).Preset!;
        fake.VolumeWrites.Clear();
        fake.MuteWrites.Clear();
        logs.Clear();

        Assert.True(mixer.ApplyPreset(preset.Id));

        Assert.Contains((AudioMixerIds.SystemSounds, 0.25), fake.VolumeWrites);
        Assert.Contains((AudioMixerIds.SystemSounds, true), fake.MuteWrites);
        Assert.Contains(("game", 0.6), fake.VolumeWrites);
        Assert.Contains(("game", false), fake.MuteWrites);
        Assert.False(store.Load().AudioMixer.Levels.ContainsKey(AudioMixerIds.SystemSounds));
        Assert.Equal(0.6, store.Load().AudioMixer.Levels["game"].Volume);
        Assert.Equal(
            new[] { $"[audio-mixer] preset applied Quiet ({preset.Id}): game volume 0.60 source=preset" },
            logs);
    }

    [Fact]
    public void ARememberedLevelIsAppliedWhenTheAppComesBack()
    {
        var (mixer, sessions, store) = Build(Strip("game", 1.0));
        mixer.SetVolume("game", 0.25, commit: true, "mixer");
        sessions.VolumeWrites.Clear();

        // The app exits and relaunches: Windows opens the new session at its own
        // level, which is the whole failure this feature exists to cover.
        sessions.Replace();
        sessions.Replace(Strip("game", 1.0));

        Assert.Contains(("game", 0.25), sessions.VolumeWrites);
        Assert.True(store.Load().AudioMixer.StickyLevels);
    }

    [Fact]
    public void ARememberedLevelIsAppliedOnceNotEveryFrame()
    {
        var (mixer, sessions, _) = Build(Strip("game", 1.0));
        mixer.SetVolume("game", 0.25, commit: true, "mixer");
        sessions.VolumeWrites.Clear();

        // Meter-rate snapshots of a strip that never left must not keep
        // re-asserting the level over a user who has since moved it.
        sessions.Replace(Strip("game", 0.25));
        sessions.Replace(Strip("game", 0.25));
        sessions.Replace(Strip("game", 0.25));

        Assert.Empty(sessions.VolumeWrites);
    }

    [Fact]
    public void FirstSnapshotRestoresAlreadyRunningApps()
    {
        // Service start is an absent-to-present edge for everything, on purpose:
        // the apps were launched while Nexus was down, so their levels are
        // whatever Windows felt like and the remembered ones should win.
        var fake = new FakeSessions();
        var store = new InMemoryConfigStore();
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Volume = 0.2 });
        _ = new AudioMixerService(fake, new FakeVolume(), new FakeDevices(), store, new MultiplexHub());

        fake.Replace(Strip("spotify", 1.0));

        Assert.Contains(("spotify", 0.2), fake.VolumeWrites);
    }

    [Fact]
    public void StickyOffLeavesANewSessionAlone()
    {
        var (mixer, sessions, _) = Build(Strip("game", 1.0));
        mixer.SetVolume("game", 0.25, commit: true, "mixer");
        mixer.SetSticky(false);
        sessions.VolumeWrites.Clear();

        sessions.Replace();
        sessions.Replace(Strip("game", 1.0));

        Assert.Empty(sessions.VolumeWrites);
    }

    [Fact]
    public void SavingAPresetCapturesEverySavedRunningStripAndTheMaster()
    {
        var (mixer, _, store) = Build(Strip("game", 0.7, name: "Game"), Strip("discord", 0.4, name: "Discord"));
        SeedLevels(store, "game", "discord");

        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Chatting" }).Preset!;

        Assert.Equal("Chatting", preset.Name);
        Assert.Equal(0.5, preset.MasterVolume);
        Assert.Equal(2, preset.Apps.Count);
        Assert.Contains(preset.Apps, a => a.Id == "game" && a.Volume == 0.7 && a.Name == "Game");
    }

    [Fact]
    public void SavingAPresetSkipsAStripThatIsNotOnTheDefaultOutput()
    {
        var offDefault = Strip("recorder", 0.5, name: "Recorder");
        offDefault.OnDefault = false;
        var (mixer, _, store) = Build(Strip("game", 0.7, name: "Game"), offDefault);
        SeedLevels(store, "game", "recorder");

        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Chatting" }).Preset!;

        Assert.Equal("game", Assert.Single(preset.Apps).Id);
    }

    [Fact]
    public void SavingAPresetSkipsARunningAppWithNoSavedLevel()
    {
        var (mixer, _, store) = Build(Strip("game", 0.7, name: "Game"), Strip("nvcontainer", 0.0, name: "NVIDIA"));
        SeedLevels(store, "game");

        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Chatting" }).Preset!;

        Assert.Equal("game", Assert.Single(preset.Apps).Id);
        Assert.Equal(0.5, preset.MasterVolume);
    }

    [Fact]
    public void APresetCanLeaveTheMasterAlone()
    {
        var (mixer, _, _) = Build(Strip("game", 0.7));

        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Apps only", IncludeMaster = false }).Preset!;

        Assert.Null(preset.MasterVolume);
    }

    [Fact]
    public void ApplyingAPresetWritesTheLiveStripsAndTheMaster()
    {
        var (mixer, sessions, _) = Build(Strip("game", 1.0), Strip("discord", 1.0));
        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody
        {
            Name = "Gaming",
            Apps = new List<AudioMixerPresetEntryDto>
            {
                new() { Id = "game", Name = "Game", Volume = 0.9 },
                new() { Id = "discord", Name = "Discord", Volume = 0.5, Muted = true },
            },
        }).Preset!;
        sessions.VolumeWrites.Clear();

        Assert.True(mixer.ApplyPreset(preset.Id));

        Assert.Contains(("game", 0.9), sessions.VolumeWrites);
        Assert.Contains(("discord", 0.5), sessions.VolumeWrites);
        Assert.Contains(("discord", true), sessions.MuteWrites);
    }

    [Fact]
    public void ApplyingAPresetAlsoRemembersItSoAClosedAppComesBackRight()
    {
        // The scene is picked before the game launches - which is the normal
        // order - so a live-only apply would miss the app that matters most.
        var (mixer, sessions, store) = Build();
        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody
        {
            Name = "Gaming",
            Apps = new List<AudioMixerPresetEntryDto> { new() { Id = "game", Name = "Game", Volume = 0.9 } },
        }).Preset!;

        mixer.ApplyPreset(preset.Id);
        Assert.Equal(0.9, store.Load().AudioMixer.Levels["game"].Volume);

        sessions.VolumeWrites.Clear();
        sessions.Replace(Strip("game", 1.0));
        Assert.Contains(("game", 0.9), sessions.VolumeWrites);
    }

    [Fact]
    public void APresetCapturesTheOutputAndInputItWasSavedWith()
    {
        var (mixer, _, _) = Build(Strip("game", 0.7));

        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Gaming" }).Preset!;

        Assert.Equal("out-a", preset.OutputDeviceId);
        Assert.Equal("Headset", preset.OutputDeviceName);
        Assert.Equal("in-a", preset.InputDeviceId);
    }

    [Fact]
    public void ApplyingAPresetSwitchesBackToItsDevices()
    {
        var fake = new FakeSessions();
        var devices = new FakeDevices();
        var store = new InMemoryConfigStore();
        var mixer = new AudioMixerService(fake, new FakeVolume(), devices, store, new MultiplexHub());
        fake.Replace(Strip("game", 0.7));
        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Gaming" }).Preset!;

        devices.SetDefaultOutput("out-b");
        Assert.True(mixer.ApplyPreset(preset.Id));

        Assert.Equal("out-a", devices.DefaultOutput);
    }

    [Fact]
    public void APresetCanLeaveTheDevicesAlone()
    {
        var (mixer, _, _) = Build(Strip("game", 0.7));

        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "No dev", IncludeDevices = false }).Preset!;

        Assert.Equal("", preset.OutputDeviceId);
        Assert.Equal("", preset.InputDeviceId);
    }

    [Fact]
    public void PresetNamesAreCappedAndRenamedInPlace()
    {
        var (mixer, _, store) = Build(Strip("game", 0.7));
        SeedLevels(store, "game");
        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "A very long preset name" }).Preset!;
        Assert.Equal(AudioMixerService.MaxPresetNameLength, preset.Name.Length);

        Assert.Equal("", mixer.RenamePreset(preset.Id, "Chatting"));

        var stored = Assert.Single(store.Load().AudioMixer.Presets);
        Assert.Equal("Chatting", stored.Name);
        // A rename must not re-capture: the levels stay as they were saved.
        Assert.Equal("game", Assert.Single(stored.Apps).Id);
    }

    [Fact]
    public void TheEleventhPresetIsRefused()
    {
        var (mixer, _, store) = Build(Strip("game", 0.7));
        for (var i = 0; i < AudioMixerService.MaxPresets; i++)
        {
            Assert.NotNull(mixer.SavePreset(new SaveAudioMixerPresetBody { Name = $"P{i}" }).Preset);
        }

        var refused = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "over" });
        Assert.Null(refused.Preset);
        Assert.Equal(AudioMixerService.ErrorLimitReached, refused.Error);
        Assert.Equal(AudioMixerService.MaxPresets, store.Load().AudioMixer.Presets.Count);
    }

    [Fact]
    public void ControlCharactersAreStrippedFromAName()
    {
        // The tile's pager joins names with a newline to key its width cache; one
        // embedded in a name would desync that split from the list.
        var (mixer, _, _) = Build(Strip("game", 0.7));

        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Ga\nming" }).Preset!;

        Assert.Equal("Gaming", preset.Name);
    }

    [Fact]
    public void TwoPresetsCannotShareAName()
    {
        // The tile picks a preset by its name, so a duplicate is unpickable.
        var (mixer, _, store) = Build(Strip("game", 0.7));
        mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Gaming" });

        // Case is not what distinguishes them either.
        var refused = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "gaming" });

        Assert.Null(refused.Preset);
        Assert.Equal(AudioMixerService.ErrorDuplicateName, refused.Error);
        Assert.Single(store.Load().AudioMixer.Presets);
    }

    [Fact]
    public void OverwritingAPresetKeepsItsOwnName()
    {
        // The duplicate check must skip the preset being written, or re-saving
        // one under its existing name would refuse itself.
        var (mixer, _, _) = Build(Strip("game", 0.7));
        var first = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Gaming" }).Preset!;

        var again = mixer.SavePreset(new SaveAudioMixerPresetBody { Id = first.Id, Name = "Gaming" });

        Assert.NotNull(again.Preset);
    }

    [Fact]
    public void RenamingOntoAnotherPresetsNameIsRefused()
    {
        var (mixer, _, store) = Build(Strip("game", 0.7));
        mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Gaming" });
        var chat = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Chatting" }).Preset!;

        Assert.Equal(AudioMixerService.ErrorDuplicateName, mixer.RenamePreset(chat.Id, "GAMING"));

        Assert.Contains(store.Load().AudioMixer.Presets, p => p.Name == "Chatting");
    }

    [Fact]
    public void RenamingAPresetToItsOwnNameIsAllowed()
    {
        var (mixer, _, _) = Build(Strip("game", 0.7));
        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Gaming" }).Preset!;

        Assert.Equal("", mixer.RenamePreset(preset.Id, "Gaming"));
    }

    [Fact]
    public void ANameThatOnlyCollidesAfterTheLengthCapIsRefused()
    {
        // Both clamp to "Streaming", so the stored names would be identical
        // even though what was typed was not.
        var (mixer, _, _) = Build(Strip("game", 0.7));
        mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Streaming solo" });

        var refused = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Streaming duo" });

        Assert.Equal(AudioMixerService.ErrorDuplicateName, refused.Error);
    }

    [Fact]
    public void ApplyingAnUnknownPresetReportsFailure()
    {
        var (mixer, _, _) = Build();
        Assert.False(mixer.ApplyPreset("nope"));
        Assert.False(mixer.DeletePreset("nope"));
    }

    [Fact]
    public void SavingWithAnExistingIdOverwritesInPlace()
    {
        var (mixer, _, store) = Build(Strip("game", 0.7));
        var first = mixer.SavePreset(new SaveAudioMixerPresetBody { Name = "Gaming" }).Preset!;

        mixer.SavePreset(new SaveAudioMixerPresetBody { Id = first.Id, Name = "Gaming v2" });

        var presets = store.Load().AudioMixer.Presets;
        Assert.Single(presets);
        Assert.Equal("Gaming v2", presets[0].Name);
    }

    [Fact]
    public void ClearingLevelsDropsTheMemoryWithoutTouchingLiveStrips()
    {
        var (mixer, sessions, store) = Build(Strip("game", 1.0));
        mixer.SetVolume("game", 0.25, commit: true, "mixer");
        sessions.VolumeWrites.Clear();

        mixer.ClearLevels();

        Assert.Empty(store.Load().AudioMixer.Levels);
        Assert.Empty(sessions.VolumeWrites);
    }

    [Fact]
    public void StateReportsWhetherAReaderIsAttached()
    {
        var (mixer, sessions, _) = Build(Strip("game", 1.0));
        Assert.True(mixer.GetState().Supported);

        sessions.Supported = false;
        Assert.False(mixer.GetState().Supported);
    }

    [Fact]
    public void StateHidesAStripThatIsNotOnTheDefaultOutput()
    {
        var onDefault = Strip("game", 0.7);
        var offDefault = Strip("recorder", 0.5);
        offDefault.OnDefault = false;
        var (mixer, _, _) = Build(onDefault, offDefault);

        var state = mixer.GetState();

        Assert.Equal("game", Assert.Single(state.Sessions).Id);
    }

    [Fact]
    public void StickyLevelsIgnoreAStripThatIsNotOnTheDefaultOutput()
    {
        var (mixer, sessions, _) = Build(Strip("recorder", 1.0));
        mixer.SetVolume("recorder", 0.25, commit: true, "mixer");
        mixer.SetSticky(true);
        sessions.VolumeWrites.Clear();

        // The recorder app relaunches rendering to a non-default output; the
        // default-output-filtered presence tracking must never reapply its
        // remembered level for a strip it never considered present.
        var offDefault = Strip("recorder", 1.0);
        offDefault.OnDefault = false;
        sessions.Replace();
        sessions.Replace(offDefault);

        Assert.DoesNotContain(("recorder", 0.25), sessions.VolumeWrites);
    }

    [Fact]
    public void StickyRestoreNeverReappliesAMute()
    {
        var (mixer, sessions, store) = Build(Strip("discord", 1.0));
        mixer.SetVolume("discord", 0.6, commit: true, "mixer");
        mixer.SetMuted("discord", true, "mixer");
        sessions.VolumeWrites.Clear();
        sessions.MuteWrites.Clear();

        sessions.Replace();
        sessions.Replace(Strip("discord", 1.0));

        Assert.Contains(("discord", 0.6), sessions.VolumeWrites);
        Assert.Empty(sessions.MuteWrites);
        Assert.True(store.Load().AudioMixer.Levels["discord"].Muted);
    }

    [Fact]
    public void StickyRestoreTargetsOnlyTheDefaultOutput()
    {
        var (mixer, sessions, _) = Build(Strip("game", 1.0));
        mixer.SetVolume("game", 0.25, commit: true, "mixer");
        sessions.VolumeWrites.Clear();
        sessions.DefaultOnlyFlags.Clear();

        sessions.Replace();
        sessions.Replace(Strip("game", 1.0));

        Assert.True(Assert.Single(sessions.DefaultOnlyFlags));
    }

    [Fact]
    public void ExplicitVolumeWritesStillCoverEveryOutput()
    {
        var (mixer, sessions, _) = Build(Strip("game", 1.0));

        mixer.SetVolume("game", 0.4, commit: true, "mixer");

        Assert.False(Assert.Single(sessions.DefaultOnlyFlags));
    }

    [Fact]
    public void ALegacyMutedLevelLoadsAndOnlyItsVolumeIsRestored()
    {
        var fake = new FakeSessions();
        var store = new InMemoryConfigStore();
        store.Update(s => s.AudioMixer.Levels["discord"] = new AudioMixerLevelDto { Volume = 0.5, Muted = true });
        _ = new AudioMixerService(fake, new FakeVolume(), new FakeDevices(), store, new MultiplexHub());

        fake.Replace(Strip("discord", 1.0));

        Assert.Contains(("discord", 0.5), fake.VolumeWrites);
        Assert.Empty(fake.MuteWrites);
    }

    [Fact]
    public void ApplyingAPresetMutesOnceButLeavesTheSavedMuteAlone()
    {
        var (mixer, sessions, store) = Build(Strip("discord", 1.0));
        mixer.SetVolume("discord", 0.8, commit: true, "mixer");
        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody
        {
            Name = "Quiet",
            Apps = new List<AudioMixerPresetEntryDto>
            {
                new() { Id = "discord", Name = "Discord", Volume = 0.5, Muted = true },
                new() { Id = "game", Name = "Game", Volume = 0.9, Muted = true },
            },
        }).Preset!;
        sessions.MuteWrites.Clear();

        mixer.ApplyPreset(preset.Id);

        Assert.Contains(("discord", true), sessions.MuteWrites);
        var levels = store.Load().AudioMixer.Levels;
        Assert.False(levels["discord"].Muted);
        Assert.Equal(0.5, levels["discord"].Volume);
        Assert.False(levels["game"].Muted);
    }

    [Fact]
    public void PersistedWritesAndPresetApplyLogTheirSourceAndMidDragDoesNot()
    {
        var logs = new List<string>();
        var fake = new FakeSessions();
        var store = new InMemoryConfigStore();
        var mixer = new AudioMixerService(fake, new FakeVolume(), new FakeDevices(), store, new MultiplexHub(), logs.Add);
        fake.Replace(Strip("spotify", 1.0), Strip("discord", 1.0));

        mixer.SetVolume("spotify", 0.2, commit: false, "mixer");
        mixer.SetVolume("spotify\r\nforged", 0.35, commit: true, "volume-target");
        mixer.SetMuted("discord\nfake", true, "deck");
        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody
        {
            Name = "Stream",
            Apps = new List<AudioMixerPresetEntryDto>
            {
                new() { Id = "", Name = "Skipped", Volume = 0.1, Muted = true },
                new() { Id = "game", Name = "Game", Volume = 0.4, Muted = true },
            },
        }).Preset!;
        mixer.ApplyPreset(preset.Id);

        Assert.Equal(
            new[]
            {
                "[audio-mixer] level saved spotifyforged volume 0.35 source=volume-target",
                "[audio-mixer] mute saved discordfake muted=true source=deck",
                $"[audio-mixer] preset applied Stream ({preset.Id}): game volume 0.40 source=preset",
            },
            logs);
    }

    private static void SeedLevels(InMemoryConfigStore store, params string[] ids) =>
        store.Update(s =>
        {
            foreach (var id in ids) s.AudioMixer.Levels[id] = new AudioMixerLevelDto { Volume = 1 };
        });

    private static AudioSessionDto Strip(string id, double volume, string? name = null) => new()
    {
        Id = id,
        Name = name ?? id,
        Volume = volume,
        Active = true,
    };

    [Fact]
    public void SavedOrderRoundTripsThroughTheDeviceList()
    {
        var (mixer, _, store) = Build();

        Assert.Equal("", mixer.SetOrder("output", new[] { "out-b", "out-a" }));
        Assert.Equal("", mixer.SetOrder("input", new[] { "in-a" }));

        var list = mixer.ListDevices();
        Assert.Equal(new[] { "out-b", "out-a" }, list.OutputOrder);
        Assert.Equal(new[] { "in-a" }, list.InputOrder);
        Assert.Equal(new[] { "out-b", "out-a" }, store.Load().AudioMixer.OutputOrder);
    }

    [Fact]
    public void OrderKeepsUndetectedIdsAndDropsBlanksAndRepeats()
    {
        var (mixer, _, _) = Build();

        mixer.SetOrder("output", new[] { "gone-1", "", "out-a", "gone-1", "  " });

        Assert.Equal(new[] { "gone-1", "out-a" }, mixer.ListDevices().OutputOrder);
    }

    [Fact]
    public void SavedDevicesComeFirstInSavedOrderAndUndetectedOnesAreHidden()
    {
        var (mixer, _, _) = Build();

        mixer.SetOrder("output", new[] { "gone", "out-b" });

        var ids = mixer.ListDevices().Outputs.ConvertAll(d => d.Id);
        Assert.Equal(new[] { "out-b", "out-a" }, ids);
        Assert.Equal(new[] { "gone", "out-b" }, mixer.ListDevices().OutputOrder);
    }

    [Fact]
    public void WithNoSavedOrderTheProviderOrderIsUntouched()
    {
        var (mixer, _, _) = Build();

        Assert.Equal(new[] { "out-a", "out-b" }, mixer.ListDevices().Outputs.ConvertAll(d => d.Id));
    }

    [Fact]
    public void TheCapKeepsDetectedIdsAndCutsStaleOnesFromTheTail()
    {
        var (mixer, _, _) = Build();
        var ids = new List<string>();
        for (var i = 0; i < 100; i++) ids.Add("stale-" + i);
        ids.Add("out-b");
        ids.Add("out-a");

        mixer.SetOrder("output", ids);

        var saved = mixer.ListDevices().OutputOrder;
        Assert.Equal(AudioMixerService.MaxOrdered, saved.Count);
        Assert.Equal(new[] { "stale-61", "out-b", "out-a" }, saved.GetRange(61, 3));
        Assert.Equal("out-b", mixer.ListDevices().Outputs[0].Id);
    }

    [Fact]
    public void OverTheCapStillTrimsWhenOnlyOneDirectionHasNoDevices()
    {
        var devices = new FakeDevices { NoInputs = true };
        var mixer = new AudioMixerService(new FakeSessions(), new FakeVolume(), devices, new InMemoryConfigStore(), new MultiplexHub());
        var ids = new List<string>();
        for (var i = 0; i < 100; i++) ids.Add("mic-" + i);

        Assert.Equal("", mixer.SetOrder("input", ids));

        Assert.Equal(AudioMixerService.MaxOrdered, mixer.ListDevices().InputOrder.Count);
    }

    [Fact]
    public void OverTheCapWithNothingDetectedRefusesAndKeepsTheSavedOrder()
    {
        var devices = new FakeDevices();
        var store = new InMemoryConfigStore();
        var mixer = new AudioMixerService(new FakeSessions(), new FakeVolume(), devices, store, new MultiplexHub());
        mixer.SetOrder("output", new[] { "out-a" });
        devices.Empty = true;
        var ids = new List<string>();
        for (var i = 0; i < 100; i++) ids.Add("id-" + i);

        var error = mixer.SetOrder("output", ids);

        Assert.Equal(AudioMixerService.ErrorDevicesUnavailable, error);
        Assert.Equal(new[] { "out-a" }, store.Load().AudioMixer.OutputOrder);
    }

    [Fact]
    public void AnUnknownOrderDirectionIsRefusedAndChangesNothing()
    {
        var (mixer, _, _) = Build();
        mixer.SetOrder("output", new[] { "out-a" });

        Assert.Equal(AudioMixerService.ErrorUnknownDirection, mixer.SetOrder("sideways", new[] { "x" }));

        Assert.Equal(new[] { "out-a" }, mixer.ListDevices().OutputOrder);
    }

    [Fact]
    public void FollowSavesRememberedAppAfterDebounceAndRestoresNewLevelOnReconnect()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40, Muted = true });

        // Drag in Windows Volume Mixer: intermediate value coalesces into final settled value.
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.55, name: "Spotify"));
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);

        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.75, name: "Spotify"));
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        var saved = store.Load().AudioMixer.Levels["spotify"];
        Assert.Equal(0.75, saved.Volume);
        Assert.True(saved.Muted);
        Assert.Equal("Spotify", saved.Name);
        Assert.Equal(new[] { "[audio-mixer] level saved spotify volume 0.75 source=windows" }, logs);

        // Later disconnect/reconnect restores the updated 0.75 level.
        sessions.VolumeWrites.Clear();
        sessions.ReplaceWithEndpoint("");
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 1.00, name: "Spotify"));

        Assert.Equal(new List<(string, double)> { ("spotify", 0.75) }, sessions.VolumeWrites);
        mixer.Dispose();
    }

    [Fact]
    public void FollowNeverAddsUnrememberedApps()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("chrome", 0.50, name: "Chrome"));

        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("chrome", 0.80, name: "Chrome"));
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Empty(store.Load().AudioMixer.Levels);
        Assert.Empty(logs);
        mixer.Dispose();
    }

    [Fact]
    public void FollowNeverTracksSystemSounds()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault(AudioMixerIds.SystemSounds, 0.50, name: "System Sounds"));
        store.Update(s => s.AudioMixer.Levels[AudioMixerIds.SystemSounds] = new AudioMixerLevelDto { Name = "System Sounds", Volume = 0.50 });

        sessions.ReplaceWithEndpoint("out-a", StripWithDefault(AudioMixerIds.SystemSounds, 0.80, name: "System Sounds"));
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(0.50, store.Load().AudioMixer.Levels[AudioMixerIds.SystemSounds].Volume);
        Assert.Empty(logs);
        mixer.Dispose();
    }

    [Fact]
    public void FollowIsDisabledWhenStickyLevelsIsFalse()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        store.Update(s =>
        {
            s.AudioMixer.StickyLevels = false;
            s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40 };
        });

        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.75, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);
        mixer.Dispose();
    }

    [Fact]
    public void AbsentToPresentRestoresSavedLevelAndKeepsSavedValue()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a");
        store.Update(s => s.AudioMixer.Levels["game"] = new AudioMixerLevelDto { Name = "Game", Volume = 0.40 });

        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("game", 1.00, name: "Game"));
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(new List<(string, double)> { ("game", 0.40) }, sessions.VolumeWrites);
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["game"].Volume);
        Assert.Empty(logs);
        mixer.Dispose();
    }

    [Fact]
    public void EchoSuppressionIgnoresStaleSnapshotAndMidDragWrites()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.80, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.80 });

        // Nexus writes 0.30, then an in-flight stale snapshot carrying 0.80 arrives.
        mixer.SetVolume("spotify", 0.30, commit: true, "mixer");
        logs.Clear();
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.80, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.30, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);

        // Confirming snapshot arrives at 0.30 and clears suppression without following.
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.30, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.30, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);

        // Mid-drag commit:false is never followed even when the snapshot reflects the dragged level.
        mixer.SetVolume("spotify", 0.60, commit: false, "mixer");
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.60, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(0.30, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);

        // After echo window expires, a real Windows mixer change is followed.
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.90, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.90, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved spotify volume 0.90 source=windows" }, logs);
        mixer.Dispose();
    }

    [Fact]
    public void EchoSuppressionAlsoCoversPresetApplyAndWindowExpiry()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("game", 0.90, name: "Game"));
        var preset = mixer.SavePreset(new SaveAudioMixerPresetBody
        {
            Name = "Quiet",
            IncludeDevices = false,
            IncludeMaster = false,
            Apps = new List<AudioMixerPresetEntryDto> { new() { Id = "game", Name = "Game", Volume = 0.25 } },
        }).Preset!;

        mixer.ApplyPreset(preset.Id);
        logs.Clear();

        // Stale snapshot from before ApplyPreset must not overwrite the preset level.
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("game", 0.90, name: "Game"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.25, store.Load().AudioMixer.Levels["game"].Volume);
        Assert.Empty(logs);

        // Once the echo window expires, a Windows change is followed.
        clock.Advance(TimeSpan.FromMilliseconds(600));
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("game", 0.50, name: "Game"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.50, store.Load().AudioMixer.Levels["game"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved game volume 0.50 source=windows" }, logs);
        mixer.Dispose();
    }

    [Fact]
    public void GraceWindowIgnoresChangesSoonAfterRestoreAndFollowsAfterWindow()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a");
        store.Update(s => s.AudioMixer.Levels["game"] = new AudioMixerLevelDto { Name = "Game", Volume = 0.40 });

        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("game", 1.00, name: "Game"));
        Assert.Equal(new List<(string, double)> { ("game", 0.40) }, sessions.VolumeWrites);

        // Restore confirms, then the game resets itself inside the grace window.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("game", 0.40, name: "Game"));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("game", 1.00, name: "Game"));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["game"].Volume);
        Assert.Empty(logs);

        // Once the grace window has elapsed, a Windows change is followed.
        clock.Advance(TimeSpan.FromSeconds(1));
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("game", 0.65, name: "Game"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.65, store.Load().AudioMixer.Levels["game"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved game volume 0.65 source=windows" }, logs);
        mixer.Dispose();
    }

    [Fact]
    public void OutputSwitchRebaselinesWithoutFollowingAndEnforcesGraceWindow()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40 });

        sessions.ReplaceWithEndpoint("out-b", StripWithDefault("spotify", 1.00, name: "Spotify"));
        clock.Advance(TimeSpan.FromMilliseconds(500));
        sessions.ReplaceWithEndpoint("out-b", StripWithDefault("spotify", 0.85, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);

        // Once the endpoint grace window has elapsed, a Windows change is followed.
        clock.Advance(TimeSpan.FromSeconds(1));
        sessions.ReplaceWithEndpoint("out-b", StripWithDefault("spotify", 0.55, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.55, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved spotify volume 0.55 source=windows" }, logs);
        mixer.Dispose();
    }

    [Fact]
    public void PendingFollowIsSavedWhenAppExitsDuringDebounce()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40 });

        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.72, name: "Spotify"));
        clock.Advance(TimeSpan.FromMilliseconds(300));
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);

        // App closes before the debounce expires: the observed value must be persisted.
        sessions.ReplaceWithEndpoint("out-a");

        Assert.Equal(0.72, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved spotify volume 0.72 source=windows" }, logs);

        sessions.VolumeWrites.Clear();
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 1.00, name: "Spotify"));
        Assert.Equal(new List<(string, double)> { ("spotify", 0.72) }, sessions.VolumeWrites);
        mixer.Dispose();
    }

    [Fact]
    public void PendingFollowIsSavedOnHelperDisconnectWithoutTreatingEmptyAsLevel()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock(
            "out-a",
            StripWithDefault("spotify", 0.40, name: "Spotify"),
            StripWithDefault("discord", 0.60, name: "Discord"));
        store.Update(s =>
        {
            s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40 };
            s.AudioMixer.Levels["discord"] = new AudioMixerLevelDto { Name = "Discord", Volume = 0.60 };
        });

        sessions.ReplaceWithEndpoint(
            "out-a",
            StripWithDefault("spotify", 0.80, name: "Spotify"),
            StripWithDefault("discord", 0.60, name: "Discord"));
        clock.Advance(TimeSpan.FromMilliseconds(200));

        // Helper disconnects and pushes an empty snapshot: only spotify's pending follow saves.
        sessions.ReplaceWithEndpoint("");

        Assert.Equal(0.80, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Equal(0.60, store.Load().AudioMixer.Levels["discord"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved spotify volume 0.80 source=windows" }, logs);
        mixer.Dispose();
    }

    [Fact]
    public void PendingFollowIsSavedOnDispose()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40 });

        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.70, name: "Spotify"));
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);

        mixer.Dispose();

        Assert.Equal(0.70, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved spotify volume 0.70 source=windows" }, logs);
    }

    [Fact]
    public void WindowsChangeInsideEchoWindowIsFollowedAfterWindowExpires()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40 });

        mixer.SetVolume("spotify", 0.30, commit: true, "mixer");
        logs.Clear();

        // User moves Windows mixer during the echo window and no further snapshots arrive.
        clock.Advance(TimeSpan.FromMilliseconds(200));
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.70, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.30, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);

        // Once the echo window expires and the follow debounce settles, the level is saved.
        clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(0.30, store.Load().AudioMixer.Levels["spotify"].Volume);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.70, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved spotify volume 0.70 source=windows" }, logs);
        mixer.Dispose();
    }

    [Fact]
    public void StalePreWriteSnapshotInsideEchoWindowIsNotFollowedOnExpiryOrAppExit()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.80, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.80 });

        mixer.SetVolume("spotify", 0.30, commit: true, "mixer");
        logs.Clear();

        // Stale pre-write sample arrives inside the echo window; confirming snapshot arrives only after expiry.
        clock.Advance(TimeSpan.FromMilliseconds(200));
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.80, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(2));
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.30, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(0.30, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);
        mixer.Dispose();

        // Same stale pre-write sample, followed by app exit after expiry before any late confirmation.
        var (mixer2, sessions2, store2, clock2, logs2) = BuildWithClock("out-a", StripWithDefault("spotify", 0.80, name: "Spotify"));
        store2.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.80 });

        mixer2.SetVolume("spotify", 0.30, commit: true, "mixer");
        logs2.Clear();

        clock2.Advance(TimeSpan.FromMilliseconds(200));
        sessions2.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.80, name: "Spotify"));
        clock2.Advance(TimeSpan.FromSeconds(2));
        sessions2.ReplaceWithEndpoint("out-a");

        Assert.Equal(0.30, store2.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs2);
        mixer2.Dispose();
    }

    [Fact]
    public void FollowDetectsSinglePercentFloat32Step()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.50f, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.50 });

        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.51f, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal((double)0.51f, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved spotify volume 0.51 source=windows" }, logs);
        mixer.Dispose();
    }

    [Fact]
    public void PerDeviceReadingUsesDefaultVolumeOnlyAndIgnoresSecondaryEndpoint()
    {
        // App has a headset session at 1.00 (cross-endpoint Volume = 1.00) and a default-endpoint session at 0.30.
        var initial = StripWithDefault("discord", volume: 1.00, defaultVolume: 0.30, name: "Discord");
        initial.DeviceIds.AddRange(new[] { "out-a", "headset" });
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", initial);
        store.Update(s => s.AudioMixer.Levels["discord"] = new AudioMixerLevelDto { Name = "Discord", Volume = 0.30 });

        // Closing the headset session drops Volume from 1.00 to 0.30 while DefaultVolume stays 0.30: no follow.
        var defaultOnly = StripWithDefault("discord", volume: 0.30, defaultVolume: 0.30, name: "Discord");
        defaultOnly.DeviceIds.Add("out-a");
        sessions.ReplaceWithEndpoint("out-a", defaultOnly);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(0.30, store.Load().AudioMixer.Levels["discord"].Volume);
        Assert.Empty(logs);

        // With headset back at 1.00 masking Volume, changing DefaultVolume from 0.30 to 0.60 still follows.
        var changedDefault = StripWithDefault("discord", volume: 1.00, defaultVolume: 0.60, name: "Discord");
        changedDefault.DeviceIds.AddRange(new[] { "out-a", "headset" });
        sessions.ReplaceWithEndpoint("out-a", changedDefault);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0.60, store.Load().AudioMixer.Levels["discord"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved discord volume 0.60 source=windows" }, logs);
        mixer.Dispose();
    }

    [Fact]
    public void OldHelperSnapshotWithoutPerDeviceFieldsNeverFollows()
    {
        // Old helper omits DefaultVolume (null) and DefaultEndpointId ("").
        var (mixer, sessions, store, clock, logs) = BuildWithClock("", Strip("spotify", 0.40, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40 });

        sessions.ReplaceWithEndpoint("", Strip("spotify", 0.85, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);
        mixer.Dispose();
    }

    [Fact]
    public void RestoreBehaviorIsUnchangedWithPerDeviceSnapshots()
    {
        var (mixer, sessions, store, clock, _) = BuildWithClock("out-a", StripWithDefault("discord", 0.40, name: "Discord"));

        // SetMuted on a new entry still saves volume 1.0 and muted true.
        mixer.SetMuted("discord", true, "mixer");
        var level = store.Load().AudioMixer.Levels["discord"];
        Assert.Equal(1.0, level.Volume);
        Assert.True(level.Muted);

        // Relaunch restores volume 1.0 only (no mute write) on default output only, once.
        sessions.VolumeWrites.Clear();
        sessions.MuteWrites.Clear();
        sessions.DefaultOnlyFlags.Clear();
        sessions.ReplaceWithEndpoint("out-a");
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("discord", 0.50, name: "Discord"));
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("discord", 0.50, name: "Discord"));

        Assert.Equal(new List<(string, double)> { ("discord", 1.0) }, sessions.VolumeWrites);
        Assert.Empty(sessions.MuteWrites);
        Assert.True(Assert.Single(sessions.DefaultOnlyFlags));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(1.0, store.Load().AudioMixer.Levels["discord"].Volume);
        mixer.Dispose();
    }

    [Fact]
    public void WindowsResetWhileAppIsClosedRestoresSavedLevelWithoutFollowing()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 1.00, name: "Spotify"));
        mixer.SetVolume("spotify", 0.40, commit: true, "mixer");
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(3));
        sessions.VolumeWrites.Clear();
        sessions.DefaultOnlyFlags.Clear();
        logs.Clear();

        sessions.ReplaceWithEndpoint("out-a");
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 1.00, name: "Spotify"));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(3));

        Assert.Equal(new List<(string, double)> { ("spotify", 0.40) }, sessions.VolumeWrites);
        Assert.True(Assert.Single(sessions.DefaultOnlyFlags));
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);
        mixer.Dispose();
    }

    [Fact]
    public void OutputSwitchWhileAppStaysPresentDoesNotRestoreOrFollow()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40 });

        sessions.ReplaceWithEndpoint("out-b", StripWithDefault("spotify", 1.00, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(3));

        Assert.Empty(sessions.VolumeWrites);
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);
        mixer.Dispose();
    }

    [Fact]
    public void OutputSwitchWhenAppReappearsOnNewEndpointRestoresSavedLevel()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40 });

        sessions.ReplaceWithEndpoint("out-b");
        sessions.ReplaceWithEndpoint("out-b", StripWithDefault("spotify", 1.00, name: "Spotify"));
        clock.Advance(TimeSpan.FromSeconds(3));

        Assert.Equal(new List<(string, double)> { ("spotify", 0.40) }, sessions.VolumeWrites);
        Assert.True(Assert.Single(sessions.DefaultOnlyFlags));
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Empty(logs);
        mixer.Dispose();
    }

    [Fact]
    public void AppUpdateIntoNewFolderRestoresSavedLevelWithoutFollowing()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("discord", 0.40, name: "Discord"));
        store.Update(s => s.AudioMixer.Levels["discord"] = new AudioMixerLevelDto { Name = "Discord", Volume = 0.40 });

        // Strip IDs are keyed by process name, so a relaunch from a new folder
        // arrives as an absent-to-present edge under the same ID at Windows' default 100%.
        sessions.ReplaceWithEndpoint("out-a");
        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("discord", 1.00, name: "Discord"));
        clock.Advance(TimeSpan.FromSeconds(3));

        Assert.Equal(new List<(string, double)> { ("discord", 0.40) }, sessions.VolumeWrites);
        Assert.True(Assert.Single(sessions.DefaultOnlyFlags));
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["discord"].Volume);
        Assert.Empty(logs);
        mixer.Dispose();
    }

    [Fact]
    public void WindowsResetWhileAppIsPlayingIsFollowedAfterDebounce()
    {
        var (mixer, sessions, store, clock, logs) = BuildWithClock("out-a", StripWithDefault("spotify", 0.40, name: "Spotify"));
        store.Update(s => s.AudioMixer.Levels["spotify"] = new AudioMixerLevelDto { Name = "Spotify", Volume = 0.40 });

        sessions.ReplaceWithEndpoint("out-a", StripWithDefault("spotify", 1.00, name: "Spotify"));
        Assert.Empty(sessions.VolumeWrites);
        Assert.Equal(0.40, store.Load().AudioMixer.Levels["spotify"].Volume);

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Empty(sessions.VolumeWrites);
        Assert.Equal(1.00, store.Load().AudioMixer.Levels["spotify"].Volume);
        Assert.Equal(new[] { "[audio-mixer] level saved spotify volume 1.00 source=windows" }, logs);
        mixer.Dispose();
    }

    private static AudioSessionDto StripWithDefault(string id, double volume, double? defaultVolume = null, string? name = null) => new()
    {
        Id = id,
        Name = name ?? id,
        Volume = volume,
        DefaultVolume = defaultVolume ?? volume,
        OnDefault = true,
        Active = true,
    };

    private static (AudioMixerService Mixer, FakeSessions Sessions, InMemoryConfigStore Store, TestClock Clock, List<string> Logs) BuildWithClock(
        string defaultEndpointId,
        params AudioSessionDto[] sessions)
    {
        var fake = new FakeSessions();
        var store = new InMemoryConfigStore();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var logs = new List<string>();
        var mixer = new AudioMixerService(fake, new FakeVolume(), new FakeDevices(), store, new MultiplexHub(), logs.Add, clock);
        fake.ReplaceWithEndpoint(defaultEndpointId, sessions);
        fake.VolumeWrites.Clear();
        fake.MuteWrites.Clear();
        fake.DefaultOnlyFlags.Clear();
        logs.Clear();
        return (mixer, fake, store, clock, logs);
    }

    private static (AudioMixerService Mixer, FakeSessions Sessions, InMemoryConfigStore Store) Build(
        params AudioSessionDto[] sessions)
    {
        var fake = new FakeSessions();
        var store = new InMemoryConfigStore();
        var mixer = new AudioMixerService(fake, new FakeVolume(), new FakeDevices(), store, new MultiplexHub());
        // Prime presence with one snapshot, so tests start from the steady state
        // rather than from service boot. FirstSnapshotRestoresAlreadyRunningApps
        // covers the boot edge on its own.
        fake.Replace(sessions);
        fake.VolumeWrites.Clear();
        fake.MuteWrites.Clear();
        return (mixer, fake, store);
    }

    private sealed class FakeSessions : IAudioSessionProvider
    {
        private List<AudioSessionDto> _sessions = new();
        private string _defaultEndpointId = "";

        public bool Supported { get; set; } = true;
        public List<(string Id, double Volume)> VolumeWrites { get; } = new();
        public List<(string Id, bool Muted)> MuteWrites { get; } = new();

        public event Action? SessionsChanged;

        /// <summary>Stands in for a helper snapshot arriving.</summary>
        public void Replace(params AudioSessionDto[] sessions)
        {
            _sessions = new List<AudioSessionDto>(sessions);
            _defaultEndpointId = "";
            SessionsChanged?.Invoke();
        }

        public void ReplaceWithEndpoint(string defaultEndpointId, params AudioSessionDto[] sessions)
        {
            _sessions = new List<AudioSessionDto>(sessions);
            _defaultEndpointId = defaultEndpointId;
            SessionsChanged?.Invoke();
        }

        public IReadOnlyList<AudioSessionDto> GetSessions() => _sessions;
        public AudioSessionSnapshot GetSnapshot() => new(_sessions, _defaultEndpointId);
        public List<bool> DefaultOnlyFlags { get; } = new();
        public void SetVolume(string id, double volume, bool defaultOnly = false)
        {
            VolumeWrites.Add((id, volume));
            DefaultOnlyFlags.Add(defaultOnly);
        }
        public void SetMuted(string id, bool muted) => MuteWrites.Add((id, muted));
        public void StartStreaming() { }
        public void StopStreaming() { }
    }

    private sealed class TestClock : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now;
        private readonly List<TimerEntry> _timers = new();

        public TestClock(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() { lock (_gate) { return _now; } }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var entry = new TimerEntry(this, callback, state);
            entry.Change(dueTime, period);
            lock (_gate) { _timers.Add(entry); }
            return entry;
        }

        public void Advance(TimeSpan delta)
        {
            List<TimerEntry> due;
            lock (_gate)
            {
                _now += delta;
                due = _timers.Where(t => !t.Disposed && t.DueAt is { } at && at <= _now).ToList();
                foreach (var t in due) t.DueAt = null;
            }
            foreach (var t in due) t.Fire();
        }

        private sealed class TimerEntry(TestClock owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAt;
            public bool Disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    if (Disposed) return false;
                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                    return true;
                }
            }

            public void Fire() => callback(state);
            public void Dispose() { lock (owner._gate) { Disposed = true; DueAt = null; } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class FakeDevices : IAudioDeviceProvider
    {
        public string DefaultOutput { get; private set; } = "out-a";
        public string DefaultInput { get; private set; } = "in-a";

        public bool Empty { get; set; }
        public bool NoInputs { get; set; }

        public AudioDeviceList ListDevices()
        {
            var list = new AudioDeviceList();
            if (Empty) return list;
            list.Outputs.Add(new AudioDevice { Id = "out-a", Name = "Headset", IsDefault = DefaultOutput == "out-a", Direction = "output" });
            list.Outputs.Add(new AudioDevice { Id = "out-b", Name = "Speakers", IsDefault = DefaultOutput == "out-b", Direction = "output" });
            if (!NoInputs) list.Inputs.Add(new AudioDevice { Id = "in-a", Name = "Mic", IsDefault = DefaultInput == "in-a", Direction = "input" });
            return list;
        }

        public bool SetDefaultOutput(string deviceId) { DefaultOutput = deviceId; return true; }
        public bool SetDefaultInput(string deviceId) { DefaultInput = deviceId; return true; }
        public bool SetSpatial(string deviceId, string formatId) => false;
    }

    private sealed class FakeVolume : IVolumeProvider
    {
        private double _volume = 0.5;

        public VolumeState GetState() => new() { Supported = true, Volume = _volume };
        public void SetVolume(double volume) => _volume = volume;
        public void SetMuted(bool muted) { }
    }

    private sealed class InMemoryConfigStore : IConfigStore
    {
        private readonly NexusSettings _settings = new();

        public string SettingsPath => ":memory:";
        public NexusSettings Load() => _settings;
        public void Update(Action<NexusSettings> mutator) { mutator(_settings); OnChanged?.Invoke(); }
        public void Reload() { }
        public void FlushNow() { }
        public event Action? OnChanged;
    }
}
