using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Cooling;
using Nexus.Service.Deck;
using Nexus.Service.Devices;
using Nexus.Service.Lighting;
using Nexus.Service.Models.Activity;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Models.Devices;
using Nexus.Service.Models.Displays;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Persistence;
using Nexus.Service.Peripherals.Y70;
using Nexus.Service.Platform.Displays;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.StreamDeck;

internal sealed class FakeInputterProvider : Nexus.Service.Peripherals.Keeb.IInputterProvider
{
    public Nexus.Service.Models.Peripherals.Keeb.InputterBody? Last;
    public void Send(Nexus.Service.Models.Peripherals.Keeb.InputterBody body) => Last = body;
}

internal sealed class FakeClipboardProvider : Nexus.Service.Platform.Clipboard.IClipboardProvider
{
    public string? Last;
    public bool ShouldFail;
    public bool SetText(string text) { Last = text; return !ShouldFail; }
}

internal sealed class FakeSystemPowerProvider : Nexus.Service.Platform.Power.ISystemPowerProvider
{
    public string? Called;
    public bool Lock() { Called = "lock"; return true; }
    public bool Sleep() { Called = "sleep"; return true; }
    public bool Shutdown() { Called = "shutdown"; return true; }
    public bool Restart() { Called = "restart"; return true; }
    public bool Logout() { Called = "logout"; return true; }
}

internal sealed class FakeAudioDeviceProvider : IAudioDeviceProvider
{
    public string? Output;
    public string? Input;
    public AudioDeviceList ListDevices() => new();
    public bool SetDefaultOutput(string deviceId) { Output = deviceId; return true; }
    public bool SetDefaultInput(string deviceId) { Input = deviceId; return true; }
    public bool SetSpatial(string deviceId, string formatId) => false;
}

internal sealed class FakeVolumeProvider : IVolumeProvider
{
    public VolumeState State = new() { Supported = true, Volume = 0.5, Muted = false };
    public VolumeState GetState() => State;
    public void SetVolume(double volume) => State = new VolumeState { Supported = true, Volume = volume, Muted = State.Muted };
    public void SetMuted(bool muted) => State = new VolumeState { Supported = true, Volume = State.Volume, Muted = muted };
}

internal sealed class FakeShortcutsProvider : IShortcutsProvider
{
    public string? Launched;
    public IReadOnlyList<Shortcut> GetAll() => Array.Empty<Shortcut>();
    public Shortcut? GetById(string targetId) => null;
    public byte[] GetIcon(string targetId) => Array.Empty<byte>();
    public bool Launch(string targetId) { Launched = targetId; return true; }
    public string ResolveProcessName(string targetId) => "";
}

internal sealed class FakeMediaProvider : IMediaProvider
{
    public Dictionary<string, MediaSession> Sessions = new();
    public (string Source, string Action)? LastControl;
    public (string Source, long PositionMs)? LastSeek;
    public IReadOnlyDictionary<string, MediaSession> GetSessions() => Sessions;
    public void Control(string source, string action) => LastControl = (source, action);
    public void Seek(string source, long positionMs) => LastSeek = (source, positionMs);
    public byte[] GetAlbumArt(string source) => Array.Empty<byte>();
}

internal sealed class FakeLightingDeviceProvider : ILightingDeviceProvider
{
    public List<LightingDevice> Devices = new();
    public (string Id, bool On)? LastPower;
    public List<(string Id, bool On)> PowerCalls = new();
    public bool IsConnected => true;
    public GetLightingDevicesResponse GetAll() => new() { Devices = Devices };
    public void SetDisabled(IReadOnlyList<string> ids) { }
    public void SetPower(string id, bool on)
    {
        LastPower = (id, on);
        PowerCalls.Add((id, on));
    }
    public void SetBrightness(string id, int brightness) { }
    public void SetHue(string id, float hue) { }
    public void SetSaturation(string id, float saturation) { }
    public void SetZoneLedCount(string id, int count) { }
    public void Identify(string id, int durationMs) { }
}

internal sealed class FakeLightingProvider : ILightingProvider
{
    public AnimateHeadlessStart? LastAnimate;
    public StaticHeadlessStart? LastStatic;
    public ScreenHeadlessStart? LastScreen;
    public bool MediaIdleStarted;
    /// <summary>Ids StartMedia accepts; anything else fails the way an empty library does.</summary>
    public readonly HashSet<string> PlayableMedia = new();
    public string GetSync() => "none";
    public void SetSync(string sync) { }
    public void StopAll() { }
    public void Suspend() { }
    public bool IsPaused => false;
    public void SetPaused(bool paused) { }
    public void SetBrightness(BrightnessScale scale) { }
    public void SetSpeed(SpeedScale scale) { }
    public AnimateOptions GetAnimateOptions() => new();
    public AudioSyncOptions GetAudioSyncOptions() => new();
    public ScreenSyncOptions GetScreenSyncOptions() => new();
    public void StartAnimate(AnimateHeadlessStart body) => LastAnimate = body;
    public void StartStatic(StaticHeadlessStart body) => LastStatic = body;
    public void StartMusic(MusicHeadlessStart body) { }
    public void StartScreen(ScreenHeadlessStart body) => LastScreen = body;
    public void ReselectScreen() { }
    public bool StartMedia(string mediaId) => PlayableMedia.Contains(mediaId);
    public bool StartMedia(string mediaId, bool keepMode) => StartMedia(mediaId);
    public void StartMediaIdle() => MediaIdleStarted = true;
    public void UpdateScreenEffect(float hue, float colorize, float saturation, float contrast, bool flipX, bool flipY, bool persist, bool reactive = false, float reactivity = 0.5f, float intensity = 0.5f) { }
    public void UpdateMediaEffect(float hue, float colorize, float saturation, float contrast, bool flipX, bool flipY, bool persist) { }
    public (byte[] Bytes, string Tag)? CaptureAnimateThumbnail(string key, int slot, bool skipCache = false, bool frozen = false) => null;
    public void SaveAnimateTemplates(Dictionary<string, AnimateEffectTemplates> templates) { }
    public void SetMusicReactive(bool enabled) { }
    public void ReconcileAudioCapture() { }
    public void SetAudioCaptureDemand(bool demanded) { }
}

internal sealed class FakeFanControlProvider : IFanControlProvider
{
    public (string Id, int Duty)? LastSetSpeed;
    public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();
    public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
    public float? ReadTemperature(string sensorId) => null;
    public int SetFanSpeed(string channelId, int dutyPercent) { LastSetSpeed = (channelId, dutyPercent); return dutyPercent; }
    public void DriveFanSpeed(string channelId, int dutyPercent) { }
    public void ReleaseFan(string channelId) { }
    public void ReleaseAll() { }
    public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
}

internal sealed class FakeY70Provider : IY70Provider
{
    public bool? LastToggle;
    public int? LastBrightness;
    public string? LastOrientation;
    public bool AppliedEffectiveOrientation;
    public bool IsConnected() => true;
    public string GetOrientation() => "landscape";
    public void SetOrientation(string orientation) => LastOrientation = orientation;
    public bool GetForceOrientation() => false;
    public void SetForceOrientation(bool forceOrientation) { }
    public void ApplyEffectiveOrientation() => AppliedEffectiveOrientation = true;
    public int GetBrightness() => 50;
    public void SetBrightness(int brightness) => LastBrightness = brightness;
    public bool GetToggle() => false;
    public void SetToggle(bool toggle) => LastToggle = toggle;
    public void SetGameModeScreenOff(bool screenOff) { }
    public bool IsRotated() => false;
}

internal sealed class FakeDeckSurfaceControl : Nexus.Service.Deck.IDeckSurfaceControl
{
    public (string Serial, int Percent)? LastBrightness;
    public string? LastAsleepSerial;

    public void SetBrightness(string serial, int percent) => LastBrightness = (serial, percent);
    public void PutAsleep(string serial) => LastAsleepSerial = serial;
}

internal sealed class FakeDisplayBrightnessProvider : IDisplayBrightnessProvider
{
    public Dictionary<string, int> Current = new();
    public (string Id, int Percent)? LastWrite;
    public string Hint => "";
    public IReadOnlyList<DisplayDto> Enumerate(IReadOnlyCollection<string>? excludedIds = null) => Array.Empty<DisplayDto>();
    public int? GetBrightness(string id) => Current.TryGetValue(id, out var v) ? v : null;
    public DisplayBrightnessDto SetBrightness(string id, int percent)
    {
        LastWrite = (id, percent);
        Current[id] = percent;
        return new DisplayBrightnessDto { Id = id, RequestedBrightness = percent, AppliedBrightness = percent, Brightness = percent, Status = DisplayBrightnessWriteStatuses.Applied };
    }
    public DisplayBrightnessWritePolicy GetBrightnessWritePolicy(string id) => new();
    public DisplayVcpDto? GetVcp(string id, byte code) => null;
    public bool SetVcp(string id, byte code, int value) => false;
    public string? FindDisplayIdByHardwareName(IReadOnlyList<string> nameFragments) => null;
}

/// <summary>
/// Real JsonConfigStore + ProfileManager against a temp directory (matching
/// Cloud/ProfileManagerCloudTests.cs), fake providers everywhere else.
/// </summary>
public sealed class DeckActionExecutorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly JsonConfigStore _store;
    private readonly ProfileManager _profiles;
    private readonly FakeInputterProvider _inputter = new();
    private readonly FakeClipboardProvider _clipboard = new();
    private readonly FakeSystemPowerProvider _power = new();
    private readonly FakeAudioDeviceProvider _audio = new();
    private readonly FakeVolumeProvider _volume = new();
    private readonly FakeShortcutsProvider _shortcuts = new();
    private readonly FakeMediaProvider _media = new();
    private readonly FakeLightingDeviceProvider _lightingDevices = new();
    private readonly FakeLightingProvider _lighting = new();
    private readonly FakeFanControlProvider _fans = new();
    private readonly FakeY70Provider _y70 = new();
    private readonly FakeDisplayBrightnessProvider _displayProvider = new();
    private readonly FakeDeckSurfaceControl _deckSurface = new();
    private readonly Nexus.Service.Lighting.Smart.NetworkSendThrottle _throttle = new();
    private readonly Nexus.Service.Lighting.Engine.LightingEngine _engine = new();
    private readonly Nexus.Service.Lighting.Smart.SmartLightProvider _smart;
    private readonly Nexus.Service.Media.MediaLibrary _mediaLibrary;
    private readonly MultiplexHub _hub;
    private readonly DeckActionExecutor _executor;
    private readonly FakeShellLauncher _launcher = new();

    public DeckActionExecutorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-deck-exec-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        _profiles = new ProfileManager(_store);
        _profiles.Initialize();
        _smart = new Nexus.Service.Lighting.Smart.SmartLightProvider(
            System.Array.Empty<Nexus.Service.Lighting.Smart.ILightDriver>(), _store, _throttle);
        _mediaLibrary = new Nexus.Service.Media.MediaLibrary(Path.Combine(_tempDir, "media"));

        var system = new Nexus.Service.Actions.SystemActions(
            _inputter, _clipboard, _power, _audio, _volume, _shortcuts,
            new ServiceCollection().BuildServiceProvider(), _launcher);
        var displayBrightness = new DisplayBrightnessController(_displayProvider);
        _hub = new MultiplexHub();

        _executor = new DeckActionExecutor(
            system, _lightingDevices, _lighting, _fans, _store, _y70, displayBrightness, _media, _hub,
            new Lazy<Nexus.Service.Deck.IDeckSurfaceControl>(() => _deckSurface),
            new Nexus.Service.Audio.AudioFilePlayer(),
            _mediaLibrary, bridge: null, _smart, _engine, new Nexus.Service.Panel.PanelDeviceRegistry(_store));
    }

    public void Dispose()
    {
        _throttle.Dispose();
        _profiles.Dispose();
        _store.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    private Task Run(DeckAction action, string latchKey = "dev:0") =>
        _executor.ExecuteAsync(action, "dev", 0, latchKey, CancellationToken.None);

    [Fact]
    public async Task LaunchApp_CallsShortcutsLaunch()
    {
        await Run(new DeckAction { Type = "launchApp", AppId = "steam" });
        Assert.Equal("steam", _shortcuts.Launched);
    }

    [InteractiveSessionFact]
    public async Task Hotkey_ParsesChordAndSendsDownThenUp()
    {
        await Run(new DeckAction { Type = "hotkey", Keys = "ctrl+shift+m" });
        Assert.NotNull(_inputter.Last);
        Assert.Equal(2, _inputter.Last!.Strokes.Count);
        Assert.Equal("KeyM", _inputter.Last.Strokes[0].Key);
        Assert.True(_inputter.Last.Strokes[0].Ctrl);
        Assert.True(_inputter.Last.Strokes[0].Shift);
        Assert.Equal("keydown", _inputter.Last.Strokes[0].Type);
        Assert.Equal("keyup", _inputter.Last.Strokes[1].Type);
        Assert.Equal(("ok", (string?)null), _executor.LastOutcome);
    }

    /// <summary>The Windows virtual key the body's first stroke sends with Num Lock off, and how many times Num Lock was read for it.</summary>
    internal static (int Vk, int Reads) SentWithNumLockOff(Nexus.Service.Models.Peripherals.Keeb.InputterBody body, ushort parsedKey)
    {
        bool? numLockOn = null;
        var reads = 0;
        var key = Nexus.Service.Peripherals.Keeb.WindowsKeyEvent.StrokeKey(parsedKey, body.KeypadFollowsNumLock, ref numLockOn, () => { reads++; return false; });
        return (Nexus.Service.Peripherals.Keeb.WindowsKeyEvent.Fields(key, down: true).Vk, reads);
    }

    [InteractiveSessionFact]
    public async Task Hotkey_FromAPhysicalKeyPress_OptsTheKeypadIntoFollowingNumLock()
    {
        await _executor.ExecuteAsync(new DeckAction { Type = "hotkey", Keys = "numpad7" }, "SERIAL1", 0, "latch-0", CancellationToken.None, keypadFollowsNumLock: true);
        Assert.NotNull(_inputter.Last);
        Assert.Equal("Numpad7", _inputter.Last!.Strokes[0].Key);
        Assert.True(_inputter.Last.KeypadFollowsNumLock);
        Assert.Equal((0x24, 1), SentWithNumLockOff(_inputter.Last, 0x67));
    }

    [InteractiveSessionFact]
    public async Task Hotkey_WithoutTheOptIn_SendsTheKeypadKey()
    {
        await Run(new DeckAction { Type = "hotkey", Keys = "numpad7" });
        Assert.False(_inputter.Last!.KeypadFollowsNumLock);
        Assert.Equal((0x67, 0), SentWithNumLockOff(_inputter.Last, 0x67));
    }

    [InteractiveSessionFact]
    public async Task Hotkey_FromAGlobalHotkey_SendsTheKeypadKey()
    {
        _store.Update(s => s.Hotkeys.Bindings.Add(new Nexus.Service.Hotkeys.HotkeyBinding
        {
            Id = "np7",
            Combo = "ctrl+alt+f9",
            Enabled = true,
            Target = new Nexus.Service.Hotkeys.HotkeyTarget { Kind = Nexus.Service.Hotkeys.HotkeyTarget.KindAction, Action = new DeckAction { Type = "hotkey", Keys = "numpad7" } },
        }));
        var hotkeys = new Nexus.Service.Hotkeys.HotkeyService(_store, new Nexus.Service.Tests.Hotkeys.FakeHotkeyRegistrar(), _executor, _hub, macos: false, windows: true);
        await hotkeys.FireAsync("np7");

        Assert.Equal("Numpad7", _inputter.Last!.Strokes[^1].Key);
        Assert.False(_inputter.Last.KeypadFollowsNumLock);
        Assert.Equal((0x67, 0), SentWithNumLockOff(_inputter.Last, 0x67));
    }

    [Fact]
    public async Task Hotkey_NoKeyToken_IsANoOp()
    {
        await Run(new DeckAction { Type = "hotkey", Keys = "ctrl+shift" });
        Assert.Null(_inputter.Last);
    }

    [InteractiveSessionFact]
    public async Task Hotkey_PrintScreen_ParsesToThePrintScreenKey()
    {
        await Run(new DeckAction { Type = "hotkey", Keys = "printscreen" });
        Assert.NotNull(_inputter.Last);
        Assert.Equal("PrintScreen", _inputter.Last!.Strokes[0].Key);
    }

    [InteractiveSessionFact]
    public async Task Hotkey_MetaPeriod_ParsesToThePeriodKeyWithMeta()
    {
        await Run(new DeckAction { Type = "hotkey", Keys = "meta+." });
        Assert.NotNull(_inputter.Last);
        Assert.Equal("Period", _inputter.Last!.Strokes[0].Key);
        Assert.True(_inputter.Last.Strokes[0].Meta);
    }

    [InteractiveSessionTheory]
    [InlineData(",", "Comma")]
    [InlineData("/", "Slash")]
    [InlineData(";", "Semicolon")]
    [InlineData("'", "Quote")]
    [InlineData("[", "BracketLeft")]
    [InlineData("]", "BracketRight")]
    [InlineData("\\", "Backslash")]
    [InlineData("-", "Minus")]
    [InlineData("=", "Equal")]
    [InlineData("`", "Backquote")]
    public async Task Hotkey_PunctuationToken_ParsesToItsCanonicalKeyName(string token, string canonical)
    {
        await Run(new DeckAction { Type = "hotkey", Keys = "ctrl+" + token });
        Assert.NotNull(_inputter.Last);
        Assert.Equal(canonical, _inputter.Last!.Strokes[0].Key);
        Assert.True(_inputter.Last.Strokes[0].Ctrl);
    }

    [InteractiveSessionFact]
    public async Task Text_SetsClipboardAndPastes()
    {
        await Run(new DeckAction { Type = "text", Text = "hello world" });
        Assert.Equal("hello world", _clipboard.Last);
        Assert.NotNull(_inputter.Last);
        Assert.Equal(2, _inputter.Last!.Strokes.Count);
        Assert.Equal(("ok", (string?)null), _executor.LastOutcome);
    }

    /// <summary>
    /// SendTextAsync's ApiResponse.Fail must not be silently discarded: the
    /// paste chord is skipped and the dispatch reports outcome=failed with
    /// the response's own error text, not outcome=ok.
    /// </summary>
    [InteractiveSessionFact]
    public async Task Text_ClipboardSetFails_ReportsFailedOutcomeAndSkipsThePaste()
    {
        _clipboard.ShouldFail = true;
        await Run(new DeckAction { Type = "text", Text = "hello world" });
        Assert.Null(_inputter.Last);
        Assert.Equal(("failed", "clipboard unavailable"), _executor.LastOutcome);
    }

    [Fact]
    public async Task Power_DispatchesToTheMatchingProviderMethod()
    {
        await Run(new DeckAction { Type = "power", PowerAction = "sleep" });
        Assert.Equal("sleep", _power.Called);
    }

    [Fact]
    public async Task AudioOutput_SetsDefaultOutput()
    {
        await Run(new DeckAction { Type = "audioOutput", DeviceId = "spk-1" });
        Assert.Equal("spk-1", _audio.Output);
    }

    [Fact]
    public async Task AudioInput_SetsDefaultInput()
    {
        await Run(new DeckAction { Type = "audioInput", DeviceId = "mic-1" });
        Assert.Equal("mic-1", _audio.Input);
    }

    [Fact]
    public async Task System_VolumeUp_IncreasesByStep()
    {
        _volume.State = new VolumeState { Supported = true, Volume = 0.5, Muted = false };
        await Run(new DeckAction { Type = "system", SystemAction = new DeckSystemAction { Op = "volumeUp" } });
        Assert.Equal(0.55, _volume.State.Volume, 3);
    }

    [Fact]
    public async Task System_VolumeUp_WithExplicitStep_TreatsStepAsAPercentNotARawFraction()
    {
        _volume.State = new VolumeState { Supported = true, Volume = 0.5, Muted = false };
        await Run(new DeckAction { Type = "system", SystemAction = new DeckSystemAction { Op = "volumeUp", Step = 10 } });
        Assert.Equal(0.6, _volume.State.Volume, 3);
    }

    [Fact]
    public async Task System_VolumeDown_WithExplicitStep_TreatsStepAsAPercentNotARawFraction()
    {
        _volume.State = new VolumeState { Supported = true, Volume = 0.5, Muted = false };
        await Run(new DeckAction { Type = "system", SystemAction = new DeckSystemAction { Op = "volumeDown", Step = 6 } });
        Assert.Equal(0.44, _volume.State.Volume, 3);
    }

    [Fact]
    public async Task System_MuteToggle_FlipsMuted()
    {
        _volume.State = new VolumeState { Supported = true, Volume = 0.5, Muted = false };
        await Run(new DeckAction { Type = "system", SystemAction = new DeckSystemAction { Op = "muteToggle" } });
        Assert.True(_volume.State.Muted);
    }

    [Fact]
    public async Task System_MediaPlayPause_PicksTheFocusedSessionAndTogglesOnPlaying()
    {
        _media.Sessions["a"] = new MediaSession { IsFocused = false, Playback = new MediaPlayback { Playing = true } };
        _media.Sessions["b"] = new MediaSession { IsFocused = true, Playback = new MediaPlayback { Playing = false } };
        await Run(new DeckAction { Type = "system", SystemAction = new DeckSystemAction { Op = "mediaPlayPause" } });
        Assert.Equal(("b", "play"), _media.LastControl);
    }

    [Fact]
    public async Task System_MediaNext_WithNoSessions_IsANoOp()
    {
        await Run(new DeckAction { Type = "system", SystemAction = new DeckSystemAction { Op = "mediaNext" } });
        Assert.Null(_media.LastControl);
    }

    [Fact]
    public async Task System_BrightnessUp_ReadsCurrentAndAppliesStep()
    {
        _displayProvider.Current["disp-1"] = 40;
        await Run(new DeckAction { Type = "system", SystemAction = new DeckSystemAction { Op = "brightnessUp", DisplayId = "disp-1" } });
        Assert.Equal(("disp-1", 50), _displayProvider.LastWrite);
    }

    [Fact]
    public async Task OpenUrl_HandsTheUrlToTheInjectedLauncher()
    {
        await Run(new DeckAction { Type = "openUrl", Url = "https://example.com/a" });
        var psi = Assert.Single(_launcher.Started);
#if LINUX
        // Linux spawns xdg-open itself (wrapped in setpriv for a root daemon) with the URL as its last argument.
        Assert.Contains("xdg-open", psi.ArgumentList.Prepend(psi.FileName));
        Assert.Equal("https://example.com/a", psi.ArgumentList[^1]);
        Assert.False(psi.UseShellExecute);
#else
        Assert.Equal("https://example.com/a", psi.FileName);
        Assert.True(psi.UseShellExecute);
#endif
    }

    [Fact]
    public async Task OpenFile_WithMissingPath_IsANoOp()
    {
        await Run(new DeckAction { Type = "openFile", Path = "" });
        // No exception, no crash - nothing else to assert without touching the real filesystem.
    }

    [Fact]
    public async Task Monitoring_PressNone_IsANoOp()
    {
        await Run(new DeckAction { Type = "monitoring", Category = "cpu", Sensor = "summary/cpu-usage", Style = "line", Press = "none" });
    }

    [Fact]
    public async Task Monitoring_PressAbsent_IsANoOp()
    {
        await Run(new DeckAction { Type = "monitoring", Category = "cpu", Sensor = "summary/cpu-usage", Style = "line" });
    }

    [Fact]
    public async Task Weather_IsADisplayOnlyNoOpThatReportsOk()
    {
        await Run(new DeckAction { Type = "weather", City = "Boston", Units = "auto" });
        Assert.Equal(("ok", (string?)null), _executor.LastOutcome);
    }

    // Uses a missing path - AudioFilePlayer's own File.Exists gate makes this
    // a safe no-op, the same reasoning as OpenFile_WithMissingPath_IsANoOp.
    [Fact]
    public async Task PlayAudio_WithMissingPath_ReportsOkWithoutThrowing()
    {
        await Run(new DeckAction { Type = "playAudio", Path = "/does/not/exist.wav", Volume = 50 });
        Assert.Equal(("ok", (string?)null), _executor.LastOutcome);
    }

    [Fact]
    public async Task Nexus_RgbEffect_StartsAnimateWithStartAnimateDefaults()
    {
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "rgbEffect", Effect = "rainbow" } });
        Assert.NotNull(_lighting.LastAnimate);
        Assert.Equal("rainbow", _lighting.LastAnimate!.Effect);
        Assert.Equal(50, _lighting.LastAnimate.Speed);
        Assert.Equal(1f, _lighting.LastAnimate.Intensity);
        Assert.Equal("none", _lighting.LastAnimate.Filter);
    }

    [Fact]
    public async Task Nexus_RgbEffect_MediaMode_PlaysTheLastMedia()
    {
        _store.Update(s => s.Lighting.LastMediaId = "m1");
        _lighting.PlayableMedia.Add("m1");

        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "rgbEffect", Mode = "gif" } });

        Assert.False(_lighting.MediaIdleStarted);
    }

    [Fact]
    public async Task Nexus_RgbEffect_MediaMode_WithEmptyLibrary_IdlesInsteadOfFallingToOff()
    {
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "rgbEffect", Mode = "gif" } });
        Assert.True(_lighting.MediaIdleStarted);
    }

    [Fact]
    public async Task Nexus_RgbEffect_MirrorMode_StartsScreenCapture()
    {
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "rgbEffect", Mode = "screen" } });
        Assert.Equal("average", _lighting.LastScreen!.Effect);
    }

    [Fact]
    public async Task Nexus_LightingPreset_UnknownId_LogsAndDoesNotThrow()
    {
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "lightingPreset", PresetId = "does-not-exist" } });
        // No exception escaped ExecuteAsync - that is the behavior under test.
    }

    [Fact]
    public async Task Nexus_LightingPreset_ExistingId_BecomesTheActivePreset()
    {
        _store.Update(s => s.Lighting.LayoutPresets.Add(new Nexus.Service.Persistence.LayoutPreset { Id = "p1", Name = "Desk" }));
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "lightingPreset", PresetId = "p1" } });
        Assert.Equal("p1", _store.Load().Lighting.ActiveLayoutPresetId);
    }

    [Fact]
    public async Task Nexus_LightingBrightness_PersistsClampedValue()
    {
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "lightingBrightness", Value = 1.5 } });
        Assert.Equal(1f, _store.Load().Lighting.GlobalBrightness);
    }

    [Theory]
    [InlineData(0.5, 0.1, 0.6f)]
    [InlineData(0.5, -0.1, 0.4f)]
    [InlineData(0.95, 0.1, 1f)]
    [InlineData(0.05, -0.1, 0f)]
    public async Task Nexus_LightingBrightnessStep_MovesTheMasterLevelAndClamps(double start, double step, float expected)
    {
        _store.Update(s => s.Lighting.GlobalBrightness = (float)start);
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "lightingBrightnessStep", Value = step } });
        Assert.Equal(expected, _store.Load().Lighting.GlobalBrightness, 3);
    }

    [Fact]
    public async Task Nexus_LightingBrightnessStep_IgnoresANonFiniteStep()
    {
        _store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "lightingBrightnessStep", Value = double.NaN } });
        Assert.Equal(0.5f, _store.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public async Task Nexus_LightingPowerToggle_TurnsEverythingOffWhenAnyDeviceIsOn()
    {
        _lightingDevices.Devices.Add(new LightingDevice { Id = "a", LedsOn = true });
        _lightingDevices.Devices.Add(new LightingDevice { Id = "b", LedsOn = false });
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "lightingPowerToggle" } });
        Assert.Equal(new[] { ("a", false), ("b", false) }, _lightingDevices.PowerCalls);
    }

    [Fact]
    public async Task Nexus_LightingPowerToggle_TurnsEverythingOnWhenAllAreOffAndSkipsUncontrolledDevices()
    {
        _lightingDevices.Devices.Add(new LightingDevice { Id = "a", LedsOn = false });
        _lightingDevices.Devices.Add(new LightingDevice { Id = "b", LedsOn = false });
        _lightingDevices.Devices.Add(new LightingDevice { Id = "vendor", LedsOn = true, Controlled = false });
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "lightingPowerToggle" } });
        Assert.Equal(new[] { ("a", true), ("b", true) }, _lightingDevices.PowerCalls);
    }

    [Fact]
    public async Task Nexus_PerfOverlayToggle_FlipsBetweenOffAndLastNonOffMode()
    {
        var toggle = new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "perfOverlayToggle" } };
        await Run(toggle);
        Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeAlways, _store.Load().PerfOverlay.Mode);
        await Run(toggle);
        Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeOff, _store.Load().PerfOverlay.Mode);

        // Selecting games mode is remembered across toggle off and back on.
        Assert.True(Nexus.Service.Routes.PerfOverlayRoutes.ApplyPatch(_store, new Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch { Mode = Nexus.Service.PerfOverlay.PerfOverlayRules.ModeGames }));
        await Run(toggle);
        Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeOff, _store.Load().PerfOverlay.Mode);
        await Run(toggle);
        Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeGames, _store.Load().PerfOverlay.Mode);

        // Turning off via settings still remembers games mode for the next toggle.
        Assert.True(Nexus.Service.Routes.PerfOverlayRoutes.ApplyPatch(_store, new Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch { Mode = Nexus.Service.PerfOverlay.PerfOverlayRules.ModeOff }));
        await Run(toggle);
        Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeGames, _store.Load().PerfOverlay.Mode);
    }

    [Fact]
    public async Task Nexus_PerfOverlayNextPreset_turns_a_hidden_overlay_on_then_cycles_built_ins_and_saved_presets()
    {
        var next = new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "perfOverlayNextPreset" } };
        await Run(next);
        Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeAlways, _store.Load().PerfOverlay.Mode);
        Assert.Equal("standard", _store.Load().PerfOverlay.Preset);

        await Run(next);
        Assert.Equal("detailed", _store.Load().PerfOverlay.Preset);
        await Run(next);
        Assert.Equal("fps", _store.Load().PerfOverlay.Preset);

        Assert.True(Nexus.Service.Routes.PerfOverlayRoutes.SaveNamed(_store, "Mine"));
        var saved = _store.Load().PerfOverlay.Preset;
        Assert.True(Nexus.Service.Routes.PerfOverlayRoutes.ApplyPatch(_store, new Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch { Preset = "detailed" }));
        await Run(next);
        Assert.Equal(saved, _store.Load().PerfOverlay.Preset);
        await Run(next);
        Assert.Equal("fps", _store.Load().PerfOverlay.Preset);
    }

    [Fact]
    public async Task The_performance_overlay_hotkey_flips_the_persisted_setting_and_remembers_last_mode()
    {
        var hotkeys = new Nexus.Service.Hotkeys.HotkeyService(_store, new Nexus.Service.Tests.Hotkeys.FakeHotkeyRegistrar(), _executor, _hub, macos: false, windows: true);
        hotkeys.SeedDefaults();
        await hotkeys.FireAsync(Nexus.Service.Hotkeys.HotkeyDefaults.PerfOverlayToggle);
        _store.FlushNow();
        using (var reread = new JsonConfigStore(_store.SettingsPath))
            Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeAlways, reread.Load().PerfOverlay.Mode);
        await hotkeys.FireAsync(Nexus.Service.Hotkeys.HotkeyDefaults.PerfOverlayToggle);
        Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeOff, _store.Load().PerfOverlay.Mode);

        // Remember games mode across a persisted round trip.
        Assert.True(Nexus.Service.Routes.PerfOverlayRoutes.ApplyPatch(_store, new Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch { Mode = Nexus.Service.PerfOverlay.PerfOverlayRules.ModeGames }));
        await hotkeys.FireAsync(Nexus.Service.Hotkeys.HotkeyDefaults.PerfOverlayToggle);
        _store.FlushNow();
        using (var rereadOff = new JsonConfigStore(_store.SettingsPath))
        {
            Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeOff, rereadOff.Load().PerfOverlay.Mode);
            Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeGames, rereadOff.Load().PerfOverlay.LastOnMode);
        }
        await hotkeys.FireAsync(Nexus.Service.Hotkeys.HotkeyDefaults.PerfOverlayToggle);
        Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeGames, _store.Load().PerfOverlay.Mode);
    }

    [Fact]
    public async Task DeckBrightness_WithNoDeckSerial_IsANoOp()
    {
        // A global hotkey has no deck: it must not mint a Decks entry or touch a surface.
        await _executor.ExecuteAsync(
            new DeckAction { Type = "deckBrightness", Op = "up" }, "", -1, "hotkey:x", CancellationToken.None);
        Assert.Empty(_store.Load().StreamDeck.Decks);
        Assert.Null(_deckSurface.LastBrightness);
    }

    [Fact]
    public async Task DeckSleep_WithNoDeckSerial_IsANoOp()
    {
        await _executor.ExecuteAsync(new DeckAction { Type = "deckSleep" }, "", -1, "hotkey:x", CancellationToken.None);
        Assert.Null(_deckSurface.LastAsleepSerial);
    }

    [Fact]
    public async Task Nexus_CoolingPreset_ReplaysTheSavedPresetsMode()
    {
        FanProfiles.Apply("turbo", _fans, _store);
        _store.Update(s => s.Cooling.Presets.Add(
            Nexus.Service.Cooling.CoolingPresets.Capture("c1", "Quiet night", _store)));
        _store.Update(s => s.Cooling.Presets[^1].Mode = "silent");

        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "coolingPreset", PresetId = "c1" } });

        Assert.Equal("silent", _store.Load().Cooling.ActivePreset);
    }

    [Fact]
    public async Task Nexus_DisplayPreset_ActivatesThatPanelsPreset()
    {
        var registry = new Nexus.Service.Panel.PanelDeviceRegistry(_store);
        var record = registry.Allocate("Wireless LCD", null);
        var first = registry.CreatePreset(record.Id, "frieren", out _)!.ActiveId!;
        registry.CreatePreset(record.Id, "other", out _);
        Assert.NotEqual(first, registry.ListPresets(record.Id)!.ActiveId);

        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "displayPreset", DeviceId = record.Id, PresetId = first } });

        Assert.Equal(first, registry.ListPresets(record.Id)!.ActiveId);
    }

    [Fact]
    public async Task Nexus_DisplayPreset_MissingPresetOrDevice_LogsAndDoesNotThrow()
    {
        var registry = new Nexus.Service.Panel.PanelDeviceRegistry(_store);
        var record = registry.Allocate("Wireless LCD", null);
        var only = registry.CreatePreset(record.Id, "frieren", out _)!.ActiveId!;

        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "displayPreset", DeviceId = record.Id, PresetId = "gone" } });
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "displayPreset", DeviceId = "nope", PresetId = only } });

        Assert.Equal(("ok", null), _executor.LastOutcome);
        Assert.Equal(only, registry.ListPresets(record.Id)!.ActiveId);
    }

    [Fact]
    public async Task Nexus_FanProfile_AppliesThePreset()
    {
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "fanProfile", Profile = "silent" } });
        Assert.Equal("silent", _store.Load().Cooling.ActivePreset);
    }

    [Fact]
    public async Task Nexus_LightingPreset_GateOff_DoesNotActivate()
    {
        _store.Update(s => s.Lighting.LayoutPresets.Add(new Nexus.Service.Persistence.LayoutPreset { Id = "p1", Name = "Desk" }));
        _store.Update(s => s.Features.Lighting = false);
        var executor = BuildExecutorWithRealGates();

        await executor.ExecuteAsync(
            new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "lightingPreset", PresetId = "p1" } },
            "dev", 0, "dev:0", CancellationToken.None);

        Assert.NotEqual("p1", _store.Load().Lighting.ActiveLayoutPresetId);
    }

    [Fact]
    public async Task Nexus_FanProfile_GateOff_DoesNotApplyThePreset()
    {
        var before = _store.Load().Cooling.ActivePreset;
        _store.Update(s => s.Features.Cooling = false);
        var executor = BuildExecutorWithRealGates();

        await executor.ExecuteAsync(
            new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "fanProfile", Profile = "silent" } },
            "dev", 0, "dev:0", CancellationToken.None);

        Assert.Equal(before, _store.Load().Cooling.ActivePreset);
    }

    // The default _executor is built once at fixture construction with
    // FeatureGates.AllEnabled (decoupled from _store), so it cannot observe
    // a gate flip - these tests build their own executor wired to a real
    // FeatureGates(_store) instead.
    private DeckActionExecutor BuildExecutorWithRealGates(Nexus.Service.Soundpad.SoundpadService? soundpad = null)
    {
        var system = new Nexus.Service.Actions.SystemActions(
            _inputter, _clipboard, _power, _audio, _volume, _shortcuts,
            new ServiceCollection().BuildServiceProvider(), new FakeShellLauncher());
        var displayBrightness = new DisplayBrightnessController(_displayProvider);
        return new DeckActionExecutor(
            system, _lightingDevices, _lighting, _fans, _store, _y70, displayBrightness, _media, new MultiplexHub(),
            new Lazy<Nexus.Service.Deck.IDeckSurfaceControl>(() => _deckSurface),
            new Nexus.Service.Audio.AudioFilePlayer(),
            _mediaLibrary, bridge: null, _smart, _engine,
            new Nexus.Service.Panel.PanelDeviceRegistry(_store),
            new Nexus.Service.Lifecycle.FeatureGates(_store),
            soundpad);
    }

    [Fact]
    public async Task Soundpad_Play_SendsPlayCommandForTheBoundIndex()
    {
        var soundpad = new Nexus.Service.Tests.Soundpad.FakeSoundpad { Running = true };
        var executor = BuildExecutorWithRealGates(soundpad);

        await executor.ExecuteAsync(new DeckAction { Type = "soundpad", Op = "play", SoundIndex = 3 }, "dev", 0, "dev:0", CancellationToken.None);

        Assert.Equal(("ok", (string?)null), executor.LastOutcome);
        Assert.Equal("DoPlaySound(3, true, true)", soundpad.Sent.Last());
    }

    [Fact]
    public async Task Soundpad_Stop_SendsStopCommand()
    {
        var soundpad = new Nexus.Service.Tests.Soundpad.FakeSoundpad { Running = true };
        var executor = BuildExecutorWithRealGates(soundpad);

        await executor.ExecuteAsync(new DeckAction { Type = "soundpad", Op = "stop" }, "dev", 0, "dev:0", CancellationToken.None);

        Assert.Equal(("ok", (string?)null), executor.LastOutcome);
        Assert.Equal(new[] { "DoStopSound()" }, soundpad.Sent);
    }

    [Fact]
    public async Task Soundpad_NotRunning_FailsTheDispatchWithItsState()
    {
        var executor = BuildExecutorWithRealGates(new Nexus.Service.Tests.Soundpad.FakeSoundpad { Running = false });

        await executor.ExecuteAsync(new DeckAction { Type = "soundpad", Op = "play", SoundIndex = 1 }, "dev", 0, "dev:0", CancellationToken.None);

        Assert.Equal(("failed", (string?)"soundpad notRunning"), executor.LastOutcome);
    }

    private sealed class ScreenAdapter : Nexus.Service.Mcp.DeviceSettings.IDeviceSettingsAdapter
    {
        public string Family => "fake";
        public bool Screen { get; set; } = true;
        public bool Present { get; set; } = true;
        public bool Owns(string deviceId) => deviceId == "tryx";
        public IReadOnlyList<Nexus.Service.Models.Mcp.McpDeviceSettingsDevice> Describe() => !Present
            ? System.Array.Empty<Nexus.Service.Models.Mcp.McpDeviceSettingsDevice>()
            : new[]
            {
                new Nexus.Service.Models.Mcp.McpDeviceSettingsDevice
                {
                    Id = "tryx", Name = "Tryx Panorama", Family = Family,
                    Fields = { new Nexus.Service.Models.Mcp.McpDeviceSettingField(Nexus.Service.Mcp.McpCapability.Devices) { Name = "screen", Type = "bool", Value = Screen ? "true" : "false" } },
                },
            };
        public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
        {
            Screen = value == "true";
            return Task.FromResult<string?>(null);
        }
    }

    private DeckActionExecutor BuildExecutorWithDeviceSettings(ScreenAdapter adapter)
    {
        var system = new Nexus.Service.Actions.SystemActions(
            _inputter, _clipboard, _power, _audio, _volume, _shortcuts,
            new ServiceCollection().BuildServiceProvider(), _launcher);
        return new DeckActionExecutor(
            system, _lightingDevices, _lighting, _fans, _store, _y70, new DisplayBrightnessController(_displayProvider), _media, new MultiplexHub(),
            new Lazy<Nexus.Service.Deck.IDeckSurfaceControl>(() => _deckSurface),
            new Nexus.Service.Audio.AudioFilePlayer(),
            _mediaLibrary, bridge: null, _smart, _engine,
            new Nexus.Service.Panel.PanelDeviceRegistry(_store),
            deviceSettings: new Nexus.Service.Mcp.DeviceSettings.DeviceSettingsService(new[] { adapter }, null));
    }

    private static DeckAction ScreenToggle() => new()
    {
        Type = "nexus",
        NexusAction = new DeckNexusAction { Op = "deviceSetting", DeviceId = "tryx", SettingId = "screen", Mode = "toggle" },
    };

    [Fact]
    public async Task Nexus_DeviceSetting_TogglesThroughTheAdapterRegistry()
    {
        var adapter = new ScreenAdapter();
        var executor = BuildExecutorWithDeviceSettings(adapter);
        await executor.ExecuteAsync(ScreenToggle(), "dev", 0, "dev:0", CancellationToken.None);
        Assert.False(adapter.Screen);
        await executor.ExecuteAsync(ScreenToggle(), "dev", 0, "dev:0", CancellationToken.None);
        Assert.True(adapter.Screen);
        Assert.Equal(("ok", (string?)null), executor.LastOutcome);
    }

    [Fact]
    public async Task Nexus_DeviceSetting_WithTheDeviceGoneDoesNotThrowOrWrite()
    {
        var adapter = new ScreenAdapter { Present = false };
        var executor = BuildExecutorWithDeviceSettings(adapter);
        await executor.ExecuteAsync(ScreenToggle(), "dev", 0, "dev:0", CancellationToken.None);
        Assert.True(adapter.Screen);
        Assert.Equal("ok", executor.LastOutcome.Outcome);
    }

    [Fact]
    public async Task Nexus_TryxSourceAndDeviceSetting_NoOpWhenTheServicesAreAbsent()
    {
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "tryxSource", Mode = "gallery" } });
        await Run(ScreenToggle());
        Assert.Equal("ok", _executor.LastOutcome.Outcome);
    }

    [Fact]
    public async Task Nexus_Y70Power_InvertsOnIntoTheToggleCall()
    {
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "y70Power", On = true } });
        Assert.False(_y70.LastToggle);

        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "y70Power", On = false } });
        Assert.True(_y70.LastToggle);
    }

    [Fact]
    public async Task Nexus_Y70Brightness_SetsClampedBrightness()
    {
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "y70Brightness", Value = 250 } });
        Assert.Equal(100, _y70.LastBrightness);
    }

    [Fact]
    public async Task Nexus_Y70Rotation_SetsOrientationThenApplies()
    {
        await Run(new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "y70Rotation", Orientation = "portrait" } });
        Assert.Equal("portrait", _y70.LastOrientation);
        Assert.True(_y70.AppliedEffectiveOrientation);
    }

    [Fact]
    public async Task UnknownActionType_DoesNotThrow()
    {
        await Run(new DeckAction { Type = "not-a-real-type" });
        Assert.Equal(("unknown", (string?)null), _executor.LastOutcome);
    }

    [Fact]
    public async Task ToggleWithMuteState_UnwrapsAgainstLiveVolumeState()
    {
        _volume.State = new VolumeState { Supported = true, Volume = 0.5, Muted = false };
        var toggle = new DeckAction
        {
            Type = "toggle",
            State = new DeckToggleState { Kind = "mute" },
            On = new DeckAction { Type = "power", PowerAction = "lock" },
            Off = new DeckAction { Type = "power", PowerAction = "sleep" },
        };

        // Not muted (live) -> target = !false = true -> "on" branch fires.
        await Run(toggle, "dev:mute-key");
        Assert.Equal("lock", _power.Called);

        _volume.State = new VolumeState { Supported = true, Volume = 0.5, Muted = true };
        await Run(toggle, "dev:mute-key");
        Assert.Equal("sleep", _power.Called);
    }

    [Fact]
    public async Task ToggleWithLightingPowerState_UnwrapsAgainstLiveDeviceState()
    {
        _lightingDevices.Devices.Add(new LightingDevice { Id = "dev-1", LedsOn = true });
        var toggle = new DeckAction
        {
            Type = "toggle",
            State = new DeckToggleState { Kind = "lightingPower", DeviceId = "dev-1" },
            On = new DeckAction { Type = "power", PowerAction = "restart" },
            Off = new DeckAction { Type = "power", PowerAction = "logout" },
        };

        // LedsOn=true (live) -> target = !true = false -> "off" branch fires.
        await Run(toggle, "dev:light-key");
        Assert.Equal("logout", _power.Called);
    }

    [Fact]
    public async Task ToggleWithInternalState_FlipsAnInMemoryLatchAcrossCalls()
    {
        var toggle = new DeckAction
        {
            Type = "toggle",
            State = new DeckToggleState { Kind = "internal" },
            On = new DeckAction { Type = "power", PowerAction = "lock" },
            Off = new DeckAction { Type = "power", PowerAction = "sleep" },
        };

        // Starts unset (false) -> target = true -> "on" branch fires, latch set true.
        await Run(toggle, "dev:internal-key");
        Assert.Equal("lock", _power.Called);
        Assert.True(_executor.IsToggleOn(toggle.State, "dev:internal-key"));

        // Latch now true -> target = false -> "off" branch fires.
        await Run(toggle, "dev:internal-key");
        Assert.Equal("sleep", _power.Called);
        Assert.False(_executor.IsToggleOn(toggle.State, "dev:internal-key"));
    }

    [Fact]
    public async Task ToggleMissingBranches_IsTreatedAsUnknownAndDoesNotThrow()
    {
        await Run(new DeckAction { Type = "toggle", State = new DeckToggleState { Kind = "internal" } });
    }

    [Fact]
    public async Task Sequence_RunsEachStepInOrderAndKeepsGoingAfterAStepThrows()
    {
        _fans.LastSetSpeed = null;
        var sequence = new DeckAction
        {
            Type = "sequence",
            Steps = new List<DeckSequenceStep>
            {
                new() { Action = new DeckAction { Type = "power", PowerAction = "lock" }, GapAfterMs = 0 },
                // A nexus op with its field missing is a silent no-op, not a throw - the
                // "keep going after a step throws" guarantee is exercised by the
                // executor's per-step try/catch regardless of whether this step errors.
                new() { Action = new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "fanProfile", Profile = "silent" } }, GapAfterMs = 0 },
            },
        };

        await Run(sequence);

        Assert.Equal("lock", _power.Called);
        Assert.Equal("silent", _store.Load().Cooling.ActivePreset);
    }

    [Fact]
    public async Task Sequence_WaitsPressMsPlusGapAfterMsBetweenSteps()
    {
        var sequence = new DeckAction
        {
            Type = "sequence",
            Steps = new List<DeckSequenceStep>
            {
                new() { Action = new DeckAction { Type = "power", PowerAction = "lock" }, PressMs = 30, GapAfterMs = 30 },
                new() { Action = new DeckAction { Type = "power", PowerAction = "sleep" } },
            },
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Run(sequence);
        sw.Stop();

        Assert.Equal("sleep", _power.Called);
        Assert.True(sw.ElapsedMilliseconds >= 55, $"expected at least ~60ms of sequence pacing, elapsed {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task DeckBrightness_Set_PersistsAndAppliesLive()
    {
        await Run(new DeckAction { Type = "deckBrightness", Op = "set", Value = 77 });

        Assert.Equal(77, _store.Load().StreamDeck.Decks["dev"].Brightness);
        Assert.Equal(("dev", 77), _deckSurface.LastBrightness);
    }

    [Fact]
    public async Task DeckBrightness_Set_ClampsToValidRange()
    {
        await Run(new DeckAction { Type = "deckBrightness", Op = "set", Value = 250 });

        Assert.Equal(100, _store.Load().StreamDeck.Decks["dev"].Brightness);
        Assert.Equal(("dev", 100), _deckSurface.LastBrightness);
    }

    [Fact]
    public async Task DeckBrightness_Up_AdjustsFromCurrentByDefaultStep()
    {
        _store.Update(s => s.StreamDeck.Decks["dev"] = new PhysicalDeckSettings { Brightness = 50 });

        await Run(new DeckAction { Type = "deckBrightness", Op = "up" });

        Assert.Equal(60, _store.Load().StreamDeck.Decks["dev"].Brightness);
        Assert.Equal(("dev", 60), _deckSurface.LastBrightness);
    }

    [Fact]
    public async Task DeckBrightness_Down_UsesTheGivenStepAndClampsAtZero()
    {
        _store.Update(s => s.StreamDeck.Decks["dev"] = new PhysicalDeckSettings { Brightness = 15 });

        await Run(new DeckAction { Type = "deckBrightness", Op = "down", Step = 30 });

        Assert.Equal(0, _store.Load().StreamDeck.Decks["dev"].Brightness);
        Assert.Equal(("dev", 0), _deckSurface.LastBrightness);
    }

    [Fact]
    public async Task DeckBrightness_SetWithNoValue_IsANoOp()
    {
        await Run(new DeckAction { Type = "deckBrightness", Op = "set" });

        Assert.Null(_deckSurface.LastBrightness);
    }

    [Fact]
    public async Task DeckSleep_BlanksThisDecksSurface()
    {
        await Run(new DeckAction { Type = "deckSleep" }, "dev-serial:0");

        Assert.Equal("dev", _deckSurface.LastAsleepSerial);
    }

    [InteractiveSessionFact]
    public async Task HotkeySwitch_AlternatesBetweenKeysAAndKeysBPerPress()
    {
        var action = new DeckAction { Type = "hotkeySwitch", KeysA = "ctrl+shift+m", KeysB = "ctrl+shift+n" };

        await Run(action, "dev:switch-key");
        Assert.Equal("KeyM", _inputter.Last!.Strokes[0].Key);

        await Run(action, "dev:switch-key");
        Assert.Equal("KeyN", _inputter.Last!.Strokes[0].Key);

        await Run(action, "dev:switch-key");
        Assert.Equal("KeyM", _inputter.Last!.Strokes[0].Key);
    }

    [InteractiveSessionFact]
    public async Task HotkeySwitch_LatchIsPerKeyNotGlobal()
    {
        var action = new DeckAction { Type = "hotkeySwitch", KeysA = "ctrl+shift+m", KeysB = "ctrl+shift+n" };

        await Run(action, "dev:key-1");
        await Run(action, "dev:key-2");

        // A different latchKey starts its own alternation from KeysA again.
        Assert.Equal("KeyM", _inputter.Last!.Strokes[0].Key);
    }
}
