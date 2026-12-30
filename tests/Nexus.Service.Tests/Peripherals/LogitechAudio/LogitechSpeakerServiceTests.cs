using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Peripherals.LogitechAudio;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.LogitechAudio;

public class LogitechSpeakerServiceTests
{
    private const string EndpointId = "{0.0.0.00000000}.{0a97e697-f9f4-4c5f-bf45-682666fe96b2}";

    private sealed class FakeApo : ILogitechSpeakerApo, ILogitechSpeakerSimulation
    {
        public bool Active { get; set; }
        public List<LogitechSpeakerEndpoint> Endpoints { get; } = new() { new(EndpointId, "Logitech G560 Gaming Speaker", "G560") };
        public int? SelectedEq { get; set; } = 1;
        public float[]? Bands { get; set; } = { 4, 3, 2, 0, -4, -3, -3, 1, 2, 4 };
        public int? SelectedSurround { get; set; } = 2;
        public bool? DtsOn { get; set; } = false;
        public int? DtsRoom { get; set; } = 1;
        public float[]? Gains { get; set; }
        public List<LogitechSpeakerApoChange> Writes { get; } = new();
        public float Volume { get; set; } = 0.7f;
        public List<int> Tests { get; } = new();

        public int FindCalls { get; set; }
        public Action? OnFind { get; set; }

        public IReadOnlyList<LogitechSpeakerEndpoint> FindEndpoints()
        {
            FindCalls++;
            var snapshot = Endpoints.ToList();
            var hook = OnFind;
            OnFind = null;
            hook?.Invoke();
            return snapshot;
        }

        public LogitechSpeakerApoValues Read(string endpointId) => new()
        {
            SelectedEq = SelectedEq,
            AdvancedBands = Bands?.ToArray(),
            SelectedSurround = SelectedSurround,
            DtsOn = DtsOn,
            DtsRoom = DtsRoom,
            ChannelGains = Gains?.ToArray(),
        };

        public bool Write(string endpointId, LogitechSpeakerApoChange change)
        {
            Assert.Equal(EndpointId, endpointId);
            Writes.Add(change);
            SelectedEq = change.SelectedEq ?? SelectedEq;
            Bands = change.AdvancedBands ?? Bands;
            SelectedSurround = change.SelectedSurround ?? SelectedSurround;
            DtsOn = change.DtsOn ?? DtsOn;
            DtsRoom = change.DtsRoom ?? DtsRoom;
            Gains = change.ChannelGains ?? Gains;
            return true;
        }

        public float? GetVolume(string endpointId) => Volume;

        public bool SetVolume(string endpointId, float level)
        {
            Volume = level;
            return true;
        }

        public bool PlayTestSound(string endpointId, int channel)
        {
            Tests.Add(channel);
            return true;
        }
    }

    private sealed class FakeBass : ILogitechSpeakerBass
    {
        public bool Present { get; set; } = true;
        public int Generation { get; set; } = 1;
        public int Level { get; set; } = 85;
        public List<int> Sets { get; } = new();

        public bool IsPresent() => Present;
        public int? GetLevel() => Present ? Level : null;

        public bool SetLevel(int level)
        {
            Sets.Add(level);
            Level = level;
            return Present;
        }
    }

    private sealed class Store : IConfigStore
    {
        public NexusSettings Settings { get; } = new();
        public string SettingsPath => ":memory:";
        public NexusSettings Load() => Settings;
        public void Update(Action<NexusSettings> mutator) { mutator(Settings); OnChanged?.Invoke(); }
        public void Reload() { }
        public void FlushNow() { }
        public event Action? OnChanged;
    }

    private readonly FakeApo _apo = new();
    private readonly FakeBass _bass = new();
    private readonly Store _store = new();

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);
    }

    private LogitechSpeakerService Service() => new(_apo, _bass, _store, new FixedTime());

    [Fact]
    public void PresentModel_IsTheSpeakerWithTheEffect_OrNull()
    {
        Assert.Equal("G560", Service().PresentModel());

        _apo.Endpoints.Clear();
        Assert.Null(new LogitechSpeakerService(_apo, _bass, _store, TimeProvider.System).PresentModel());
    }

    [Fact]
    public void Handler_ListsTheSpeakerUnderItsModel_WithAPageAndNoSwitch()
    {
        IDeviceHandler handler = new LogitechSpeakerHandler(Service());

        Assert.Equal("logitech-speaker", handler.Id);
        Assert.Equal("Logitech G560", handler.Name);
        Assert.Equal("speaker", handler.Category);
        Assert.Empty(handler.Identifiers);
        Assert.True(handler.IsConnected(Array.Empty<UsbDeviceEntry>()));
        Assert.True(handler.HasPage);
        Assert.False(handler.SupportsNexusControl);
    }

    [Fact]
    public void Handler_IsAbsent_WithoutTheEffect_OrWithoutTheService()
    {
        _apo.Endpoints.Clear();
        Assert.False(new LogitechSpeakerHandler(Service()).IsConnected(Array.Empty<UsbDeviceEntry>()));

        IDeviceHandler elsewhere = new LogitechSpeakerHandler();
        Assert.False(elsewhere.IsConnected(Array.Empty<UsbDeviceEntry>()));
        Assert.Equal("Logitech G560", elsewhere.Name);
    }

    [Fact]
    public void State_ReadsTheEffectAndTheSpeaker()
    {
        _apo.DtsOn = true;
        _apo.DtsRoom = 2;

        var state = Service().GetState();

        Assert.True(state.Present);
        Assert.Equal("G560", state.Model);
        Assert.True(state.EqEnabled);
        Assert.Equal(new[] { 4f, 3f, 2f, 0f, -4f, -3f, -3f, 1f, 2f, 4f }, state.Bands);
        Assert.True(state.SurroundEnabled);
        Assert.Equal("movie", state.Room);
        Assert.Equal(Enumerable.Repeat(1f, 8), state.ChannelGains);
        Assert.Equal(85, state.SubwooferLevel);
        Assert.Equal(0.7f, state.Volume);
        Assert.Contains(state.Presets, p => p.Name == "Bass Boost" && p.BuiltIn);
    }

    [Fact]
    public void State_WithoutASpeaker_IsNotPresent()
    {
        _apo.Endpoints.Clear();

        var state = Service().GetState();

        Assert.False(state.Present);
        Assert.Equal(10, state.Bands.Count);
        Assert.Empty(_apo.Writes);
    }

    [Fact]
    public void Preset_WritesItsBandsTurnsTheEqOnAndIsRemembered()
    {
        _apo.SelectedEq = 0;
        var service = Service();

        Assert.True(service.SetEq(null, null, "bass boost").Ok);

        var write = Assert.Single(_apo.Writes);
        Assert.Equal(LogitechSpeakerProtocol.EqAdvanced, write.SelectedEq);
        Assert.Equal(LogitechSpeakerProtocol.BuiltInPresets.First(p => p.Name == "Bass Boost").Bands, write.AdvancedBands);
        Assert.Equal("Bass Boost", _store.Settings.LogitechSpeaker.EqPreset);
    }

    private static float[] Flat(float v) => Enumerable.Repeat(v, 10).ToArray();

    [Fact]
    public void Import_FromManual_SavesTheManualBandsFirst()
    {
        var manual = _apo.Bands!.ToArray();
        var service = Service();
        Assert.Null(service.GetState().Preset);

        Assert.True(service.ImportPreset("Imported", Flat(2), "Mine").Ok);

        var state = service.GetState();
        Assert.Equal(manual, state.Presets.Single(p => p.Name == "Mine").Bands);
        Assert.Equal("Imported", state.Preset);
        Assert.Equal(Flat(2), _apo.Bands);
    }

    [Fact]
    public void Import_WithAPresetSelected_SavesNothingExtra()
    {
        var service = Service();
        Assert.True(service.SetEq(null, null, "Cinematic").Ok);

        Assert.True(service.ImportPreset("Imported", Flat(2), "Mine").Ok);

        Assert.Equal(new[] { "Imported" }, service.GetState().Presets.Where(p => !p.BuiltIn).Select(p => p.Name));
    }

    [Theory]
    [InlineData("B", "C")]
    [InlineData("C", "B")]
    public void DeletePreset_Selected_SelectsTheNextThenThePrevious(string deleted, string expected)
    {
        var service = Service();
        Assert.True(service.SavePreset("A", Flat(1)).Ok);
        Assert.True(service.SavePreset("B", Flat(2)).Ok);
        Assert.True(service.SavePreset("C", Flat(3)).Ok);
        Assert.True(service.SetEq(null, null, deleted).Ok);

        Assert.True(service.DeletePreset(deleted).Ok);

        Assert.Equal(expected, service.GetState().Preset);
        Assert.Equal(Flat(expected == "B" ? 2 : 3), _apo.Bands);
    }

    [Fact]
    public void DeletePreset_SelectedWithNoSpeaker_SelectsTheNextStoredPreset()
    {
        _apo.Endpoints.Clear();
        var service = Service();
        Assert.True(service.SavePreset("A", Flat(1)).Ok);
        Assert.True(service.SavePreset("B", Flat(2)).Ok);
        _store.Settings.LogitechSpeaker.EqPreset = "A";

        Assert.True(service.DeletePreset("A").Ok);

        Assert.Equal("B", _store.Settings.LogitechSpeaker.EqPreset);
    }

    [Fact]
    public void Import_FromManual_WithALiveNameTakenByABuiltIn_StillSavesTheManualBands()
    {
        var manual = _apo.Bands!.ToArray();
        var builtIn = LogitechSpeakerProtocol.BuiltInPresets[0].Name;
        var service = Service();

        Assert.True(service.ImportPreset("Imported", Flat(2), builtIn).Ok);

        var saved = service.GetState().Presets.Where(p => !p.BuiltIn && p.Name != "Imported").ToList();
        Assert.Equal(manual, Assert.Single(saved).Bands);
    }

    [Fact]
    public void DeletePreset_TheOnlySelectedOne_LeavesManualWithItsBands()
    {
        var service = Service();
        Assert.True(service.SavePreset("Only", Flat(4)).Ok);
        Assert.True(service.SetEq(null, null, "Only").Ok);

        Assert.True(service.DeletePreset("Only").Ok);

        Assert.Null(service.GetState().Preset);
        Assert.Equal(Flat(4), _apo.Bands);
    }

    [Fact]
    public void BandsMovedByHand_ClearThePresetName()
    {
        _store.Settings.LogitechSpeaker.EqPreset = "Flat";

        Assert.True(Service().SetEq(null, new float[] { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 }, null).Ok);

        Assert.Null(_store.Settings.LogitechSpeaker.EqPreset);
    }

    [Fact]
    public void State_NamesThePreset_OnlyWhileTheEffectStillHoldItsBands()
    {
        var service = Service();
        Assert.True(service.SetEq(null, null, "Cinematic").Ok);
        Assert.Equal("Cinematic", service.GetState().Preset);

        _apo.Bands = new float[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

        Assert.Null(service.GetState().Preset);
    }

    [Fact]
    public void SeveralOutputs_PreferTheDefaultOne()
    {
        _apo.Endpoints.Clear();
        _apo.Endpoints.Add(new("a", "First", "G560"));
        _apo.Endpoints.Add(new("b", "Second", "G560X", true));

        Assert.Equal("G560X", Service().PresentModel());
    }

    [Fact]
    public void Failures_NameWhyTheChangeWasRefused()
    {
        var service = Service();

        Assert.Equal(SpeakerStatus.Invalid, service.SetEq(null, new float[] { 1 }, null).Status);
        Assert.Equal(SpeakerStatus.NotFound, service.SetEq(null, null, "nope").Status);
        Assert.Equal(SpeakerStatus.Invalid, service.SetSurround(null, "attic").Status);
        Assert.Equal(SpeakerStatus.Invalid, service.SetChannelGain(8, 1).Status);
        Assert.Equal(SpeakerStatus.Invalid, service.TestChannel(-1).Status);
        Assert.Equal(SpeakerStatus.NotFound, service.DeletePreset("nope").Status);
        Assert.Equal(SpeakerStatus.Invalid, service.SavePreset("Flat", new float[10]).Status);

        _bass.Present = false;
        Assert.Equal(SpeakerStatus.NotFound, service.SetSubwoofer(5).Status);
        _apo.Endpoints.Clear();
        Assert.Equal(SpeakerStatus.NotFound, service.SetVolume(0.5f).Status);
    }

    [Fact]
    public void Simulation_KeepsItsSettingsOutOfTheSaved_AndAReconnectAfterStopResendsTheSavedLevel()
    {
        _store.Settings.LogitechSpeaker.SubwooferLevel = 40;
        var service = Service();
        service.Tick();
        _bass.Sets.Clear();

        _apo.Active = true;
        Assert.True(service.SetSubwoofer(90).Ok);
        Assert.True(service.SavePreset("Sim", new float[10]).Ok);
        Assert.Equal(40, _store.Settings.LogitechSpeaker.SubwooferLevel);
        Assert.Empty(_store.Settings.LogitechSpeaker.CustomPresets);
        Assert.True(service.GetState().Simulated);
        Assert.Contains(service.GetState().Presets, p => p.Name == "Sim");

        _apo.Active = false;
        _bass.Generation++;
        service.Tick();

        Assert.Equal(new[] { 90, 40 }, _bass.Sets);
        Assert.DoesNotContain(service.GetState().Presets, p => p.Name == "Sim");
        Assert.False(service.GetState().Simulated);
    }

    [Fact]
    public void Presets_AreHostSideData_AndWorkWithoutASpeaker()
    {
        _apo.Endpoints.Clear();
        var service = Service();

        Assert.True(service.SavePreset("Mine", new float[10]).Ok);
        Assert.Contains(service.GetState().Presets, p => p.Name == "Mine");
        Assert.True(service.DeletePreset("Mine").Ok);
    }

    [Fact]
    public void AnInvalidationDuringAScan_DiscardsThatScan()
    {
        var service = Service();
        _apo.OnFind = () =>
        {
            _apo.Endpoints.Clear();
            _apo.Endpoints.Add(new("b", "Second", "G560X"));
            service.ForgetEndpoints();
        };

        Assert.Equal("G560X", service.PresentModel());
        Assert.Equal(2, _apo.FindCalls);
        Assert.Equal("G560X", service.PresentModel());
        Assert.Equal(2, _apo.FindCalls);
    }

    [Fact]
    public void ASimulatorStartingDuringAScan_NeverLeavesTheRealOutputInTheCache()
    {
        var service = Service();
        _apo.OnFind = () =>
        {
            _apo.Active = true;
            _apo.Endpoints.Clear();
            _apo.Endpoints.Add(new("sim", "Simulated", "SIM"));
        };

        Assert.Equal("SIM", service.PresentModel());
        Assert.Equal("SIM", service.PresentModel());
        Assert.Equal(2, _apo.FindCalls);
    }

    [Theory]
    [InlineData("Rock")]
    [InlineData("rock")]
    [InlineData("Treble booster")]
    [InlineData("Flat")]
    public void CustomPreset_CannotTakeABuiltInName(string name)
    {
        Assert.Equal(SpeakerStatus.Invalid, Service().SavePreset(name, new float[10]).Status);
    }

    [Fact]
    public void StockPreset_AppliesThroughTheSameNamePath()
    {
        Assert.True(Service().SetEq(null, null, "jazz").Ok);

        Assert.Equal(LogitechSpeakerProtocol.BuiltInPresets.First(p => p.Name == "Jazz").Bands, Assert.Single(_apo.Writes).AdvancedBands);
        Assert.Equal("Jazz", _store.Settings.LogitechSpeaker.EqPreset);
        Assert.Equal("Jazz", Service().GetState().Preset);
    }

    [Fact]
    public void StoredOldCasedPresetName_IsReportedAsTheCanonicalName()
    {
        _apo.Bands = LogitechSpeakerProtocol.BuiltInPresets.First(p => p.Name == "Bass Reducer").Bands.ToArray();
        _store.Settings.LogitechSpeaker.EqPreset = "bass reducer";

        Assert.Equal("Bass Reducer", Service().GetState().Preset);
    }

    [Fact]
    public void CustomPresetsClashingWithBuiltIns_AreRenamedOnce_KeepingTheirBands()
    {
        var bands = new List<float> { 1, 2, 3, 4, 5, 6, 5, 4, 3, 2 };
        var custom = _store.Settings.LogitechSpeaker.CustomPresets;
        custom.Add(new LogitechEqPreset { Name = "jazz", Bands = bands });
        custom.Add(new LogitechEqPreset { Name = "Flat", Bands = new List<float>(new float[10]) });
        custom.Add(new LogitechEqPreset { Name = "Flat 2", Bands = new List<float>(new float[10]) });
        var service = Service();

        var presets = service.GetState().Presets;

        Assert.Equal(presets.Count, presets.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(new[] { "jazz 2", "Flat 3", "Flat 2" }, custom.Select(p => p.Name));
        Assert.Equal(bands, custom[0].Bands);
        Assert.Equal(bands.ToArray(), presets.First(p => p.Name == "jazz 2").Bands);
        Assert.True(service.SetEq(null, null, "jazz 2").Ok);
        Assert.Equal(bands.ToArray(), _apo.Writes.Last().AdvancedBands);
    }

    [Fact]
    public void TurningTheEqOff_LeavesTheBandsAlone()
    {
        Assert.True(Service().SetEq(false, null, null).Ok);

        var write = Assert.Single(_apo.Writes);
        Assert.Equal(LogitechSpeakerProtocol.EqOff, write.SelectedEq);
        Assert.Null(write.AdvancedBands);
    }

    [Fact]
    public void UnknownPresetOrWrongBandCount_ChangeNothing()
    {
        var service = Service();

        Assert.False(service.SetEq(null, null, "nope").Ok);
        Assert.False(service.SetEq(null, new float[] { 1, 2, 3 }, null).Ok);
        Assert.Empty(_apo.Writes);
    }

    [Fact]
    public void Surround_TurnsDtsOnInItsRoom()
    {
        var service = Service();

        Assert.True(service.SetSurround(true, "movie").Ok);
        Assert.Equal(LogitechSpeakerProtocol.SurroundDts, _apo.SelectedSurround);
        Assert.True(_apo.DtsOn);
        Assert.Equal(LogitechSpeakerProtocol.Rooms.Movie, _apo.DtsRoom);

        Assert.True(service.SetSurround(false, null).Ok);
        Assert.False(_apo.DtsOn);
        Assert.Null(_apo.Writes[^1].SelectedSurround);

        Assert.False(service.SetSurround(null, "concert").Ok);
    }

    [Fact]
    public void ChannelGain_ChangesOneChannel_AndResetPutsAllBack()
    {
        var service = Service();

        Assert.True(service.SetChannelGain(3, 1.5f).Ok);
        Assert.Equal(new[] { 1f, 1f, 1f, 1.5f, 1f, 1f, 1f, 1f }, _apo.Gains);

        Assert.True(service.SetChannelGain(0, 9f).Ok);
        Assert.Equal(2f, _apo.Gains![0]);

        Assert.True(service.SetChannelGain(null, 0f).Ok);
        Assert.Equal(Enumerable.Repeat(1f, 8), _apo.Gains);

        Assert.False(service.SetChannelGain(8, 1f).Ok);
    }

    [Fact]
    public void Subwoofer_IsRememberedAndSentAgainAfterTheSpeakerReconnects()
    {
        var service = Service();
        Assert.True(service.SetSubwoofer(60).Ok);
        Assert.Equal(60, _store.Settings.LogitechSpeaker.SubwooferLevel);
        Assert.Equal(new[] { 60 }, _bass.Sets);

        // Same connection: nothing to send again.
        service.Tick();
        Assert.Equal(new[] { 60 }, _bass.Sets);

        _bass.Generation++;
        _bass.Level = 70;
        service.Tick();
        service.Tick();
        Assert.Equal(new[] { 60, 60 }, _bass.Sets);
    }

    [Fact]
    public void Subwoofer_IsAskedOncePerConnection()
    {
        var service = Service();
        Assert.Equal(85, service.GetState().SubwooferLevel);

        _bass.Level = 40; // changed on the speaker's side, unseen until it reconnects
        Assert.Equal(85, service.GetState().SubwooferLevel);

        _bass.Generation++;
        Assert.Equal(40, service.GetState().SubwooferLevel);
    }

    [Fact]
    public void Subwoofer_NeverSetHere_IsLeftAlone()
    {
        var service = Service();
        service.Tick();
        _bass.Generation++;
        service.Tick();

        Assert.Empty(_bass.Sets);
    }

    [Fact]
    public void Subwoofer_WithoutTheSpeaker_IsNotSaved()
    {
        _bass.Present = false;

        Assert.False(Service().SetSubwoofer(50).Ok);
        Assert.Null(_store.Settings.LogitechSpeaker.SubwooferLevel);
    }

    [Fact]
    public void Presets_SaveReplaceAndDelete()
    {
        var service = Service();
        var bands = new float[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };

        Assert.False(service.SavePreset("Flat", bands).Ok);
        Assert.False(service.SavePreset("  ", bands).Ok);
        Assert.True(service.SavePreset(" Mine ", bands).Ok);
        Assert.True(service.SavePreset("mine", new float[10]).Ok);

        var mine = Assert.Single(_store.Settings.LogitechSpeaker.CustomPresets);
        Assert.Equal("mine", mine.Name);
        Assert.True(service.SetEq(null, null, "MINE").Ok);
        Assert.Equal("mine", _store.Settings.LogitechSpeaker.EqPreset);

        Assert.True(service.DeletePreset("Mine").Ok);
        Assert.Empty(_store.Settings.LogitechSpeaker.CustomPresets);
        Assert.Null(_store.Settings.LogitechSpeaker.EqPreset);
        Assert.False(service.DeletePreset("Mine").Ok);
    }

    [Fact]
    public void SavedPreset_IsClampedToTheSliderRange()
    {
        Assert.True(Service().SavePreset("Loud", new float[] { 12, 0, 0, 0, 0, 0, 0, 0, 0, -40 }).Ok);

        var bands = _store.Settings.LogitechSpeaker.CustomPresets[0].Bands;
        Assert.Equal(6f, bands[0]);
        Assert.Equal(-20f, bands[9]);
    }

    [Fact]
    public void VolumeAndTestSound_GoToTheSpeakersOutput()
    {
        var service = Service();

        Assert.True(service.SetVolume(1.4f).Ok);
        Assert.Equal(1f, _apo.Volume);
        Assert.True(service.TestChannel(2).Ok);
        Assert.Equal(new[] { 2 }, _apo.Tests);
    }
}
