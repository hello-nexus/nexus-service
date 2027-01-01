using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Service.Activity;
using Nexus.Service.FocusModes;
using Nexus.Service.Fps;
using Nexus.Service.Games;
using Nexus.Service.Models.Displays;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Platform;
using Nexus.Service.Platform.Displays;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.Games;

public class FpsSessionRecorderTests : IDisposable
{
    private const string GameDir = @"C:\Games\Cyberpunk";
    private const string GameExe = @"C:\Games\Cyberpunk\bin\game.exe";
    private const string OtherExe = @"C:\Windows\explorer.exe";
    private const int GamePid = 4242;
    private const int OtherPid = 99;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-fpsrec-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly BinaryFpsSessionStore _store;
    private readonly FakeFocus _details = new();
    private readonly FakeFps _fps = new();
    private readonly HashSet<int> _alive = new() { GamePid };
    private readonly FocusModeState _focus;
    private readonly FpsSessionRecorder _recorder;
    private readonly InMemoryConfigStore _config = new();
    private readonly List<string> _lines = new();
    private long _t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;

    public FpsSessionRecorderTests()
    {
        _store = new BinaryFpsSessionStore(_dir);
        var config = _config;
        ServiceLog.LineWritten += Collect;
        _focus = new FocusModeState(config, TimeSpan.Zero, g => _alive.Contains(g.Pid));
        var catalog = new GameCatalog(NullLogger<GameCatalog>.Instance, new List<(string, GameIdentity)>
        {
            (InstalledGameCollectors.CanonicalDirKey(GameDir), new GameIdentity("steam:1091500", "Cyberpunk 2077", "steam", "1091500")),
        });
        _recorder = new FpsSessionRecorder(_fps, _details, catalog, config, _store, new NoDisplays(), new StubSensorProvider(), _focus);
    }

    public void Dispose()
    {
        ServiceLog.LineWritten -= Collect;
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void Collect(string line)
    {
        if (line.StartsWith("[fps-session]", StringComparison.Ordinal)
            && (line.Contains("Cyberpunk 2077", StringComparison.Ordinal) || line.Contains("(pid 77)", StringComparison.Ordinal) || line.Contains("pid 78 ", StringComparison.Ordinal)
                || line.Contains("(pid 79)", StringComparison.Ordinal) || line.Contains("(pid 80)", StringComparison.Ordinal)))
        {
            lock (_lines) _lines.Add(line);
        }
    }

    private string[] Lines()
    {
        lock (_lines) return _lines.ToArray();
    }

    private void Tick(int count, bool focused, int pid = GamePid)
    {
        for (var i = 0; i < count; i++)
        {
            _details.Current = focused
                ? new FocusDetails(pid, "game", 0, GameExe, 0, 0, null)
                : new FocusDetails(OtherPid, "other", 0, OtherExe, 0, 0, null);
            _fps.Fps = focused ? 100 : 7;
            _focus.SweepForTests();
            _recorder.Tick(_t += 1000);
        }
    }

    private void Exit(int pid = GamePid)
    {
        _alive.Remove(pid);
        _focus.SweepForTests();
    }

    [Fact]
    public void Alt_tabbing_three_times_keeps_one_session_with_focused_time_and_stats_only()
    {
        Tick(1, focused: true);
        Tick(10, focused: true);
        for (var i = 0; i < 3; i++)
        {
            Tick(5, focused: false);
            Assert.NotNull(_recorder.SnapshotOpenSession());
            Tick(10, focused: true);
        }
        Assert.Empty(_store.QuerySessions("steam:1091500", 10));

        Exit();
        Tick(1, focused: false);

        var session = Assert.Single(_store.QuerySessions("steam:1091500", 10));
        Assert.Equal("steam:1091500", session.GameKey);
        Assert.Equal(40, session.FocusedSec);
        Assert.Equal(40, session.ValidSec);
        Assert.Equal(4000, session.Frames);
        Assert.Equal(100, session.MinFps);
        Assert.Equal(100, session.MaxFps);
        Assert.Equal(0, _fps.ReadsWhileUnfocused);
    }

    [Fact]
    public void A_long_alt_tab_keeps_the_session_open_and_the_game_exiting_while_away_ends_it()
    {
        Tick(1, focused: true);
        Tick(20, focused: true);
        Tick(600, focused: false);

        var open = _recorder.SnapshotOpenSession();
        Assert.NotNull(open);
        Assert.Equal(20, open.FocusedSec);

        Exit();
        Tick(1, focused: false);

        var session = Assert.Single(_store.QuerySessions("steam:1091500", 10));
        Assert.Equal(20, session.FocusedSec);
        Assert.Null(_recorder.SnapshotOpenSession());
    }

    [Fact]
    public void A_new_launch_after_the_game_exits_starts_a_new_session()
    {
        Tick(1, focused: true);
        Tick(10, focused: true);
        Exit();
        Tick(1, focused: true);

        _alive.Add(GamePid + 1);
        Tick(1, focused: true, pid: GamePid + 1);
        Tick(10, focused: true, pid: GamePid + 1);
        Exit(GamePid + 1);
        Tick(1, focused: false);

        var sessions = _store.QuerySessions("steam:1091500", 10);
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, s => Assert.Equal(10, s.FocusedSec));
        Assert.NotEqual(sessions[0].Id, sessions[1].Id);
    }

    [Fact]
    public void Another_catalog_process_taking_focus_gets_its_own_session()
    {
        const int secondPid = GamePid + 7;
        _alive.Add(secondPid);
        Tick(1, focused: true);
        Tick(10, focused: true);
        Tick(1, focused: true, pid: secondPid);
        Tick(10, focused: true, pid: secondPid);
        Exit();
        Exit(secondPid);
        Tick(1, focused: false);

        var sessions = _store.QuerySessions("steam:1091500", 10);
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, s => Assert.Equal(10, s.FocusedSec));
    }

    [Fact]
    public void A_saved_run_logs_its_open_and_its_save_with_seconds()
    {
        Tick(1, focused: true);
        Tick(10, focused: true);
        Exit();
        Tick(1, focused: false);

        Assert.Equal(
            [
                "[fps-session] opened «r1:game|Cyberpunk 2077» (pid 4242, steam)",
                "[fps-session] saved «r1:game|Cyberpunk 2077» (pid 4242), game exited: 10 s with fps of 10 s focused",
            ],
            Lines());
    }

    [Fact]
    public void A_run_with_no_fps_logs_the_discard_and_why()
    {
        _fps.Available = false;
        Tick(1, focused: true);
        Tick(6, focused: true);
        _fps.Available = true;
        _fps.Forced = 5000;
        Tick(4, focused: true);
        Exit();
        Tick(1, focused: false);

        Assert.Empty(_store.QuerySessions("steam:1091500", 10));
        Assert.Equal(
            "[fps-session] discarded «r1:game|Cyberpunk 2077» (pid 4242), game exited: 0 s with fps of 10 s focused (no fps reading 6 s, out of range 4 s)",
            Lines()[^1]);
    }

    [Fact]
    public void Turning_tracking_off_mid_run_logs_one_discard()
    {
        Tick(1, focused: true);
        Tick(5, focused: true);
        _config.Update(s => s.Fps.TrackingEnabled = false);
        Tick(3, focused: true);

        Assert.Equal(
            [
                "[fps-session] opened «r1:game|Cyberpunk 2077» (pid 4242, steam)",
                "[fps-session] discarded «r1:game|Cyberpunk 2077» (pid 4242): tracking turned off",
            ],
            Lines());
    }

    [Fact]
    public void A_presenting_process_outside_the_catalog_logs_once_per_pid_with_only_its_file_name()
    {
        _fps.Fps = 120;
        for (var i = 0; i < 4; i++)
        {
            _details.Current = new FocusDetails(77, "fn", 0, @"C:\Users\alice\Games\Fortnite\FortniteClient-Win64-Shipping.exe", 0, 0, null);
            _recorder.Tick(_t += 1000);
        }
        for (var i = 0; i < 4; i++)
        {
            _details.Current = new FocusDetails(78, "unknown", 0, null, 0, 0, null);
            _recorder.Tick(_t += 1000);
        }

        Assert.Equal(
            [
                "[fps-session] focused «r1:process|FortniteClient-Win64-Shipping.exe» (pid 77) presents frames but is in no installed game folder; not recorded",
                "[fps-session] focused pid 78 presents frames but has no exe path; not recorded",
            ],
            Lines());
        Assert.DoesNotContain(Lines(), l => l.Contains("alice", StringComparison.Ordinal));
        Assert.Null(_recorder.SnapshotOpenSession());
    }

    [Fact]
    public void One_tick_on_a_newly_focused_process_logs_nothing_since_the_fps_may_still_be_the_previous_ones()
    {
        _fps.Fps = 120;
        _details.Current = new FocusDetails(80, "app", 0, @"C:\Apps\app.exe", 0, 0, null);
        _recorder.Tick(_t += 1000);
        _details.Current = new FocusDetails(OtherPid, "other", 0, OtherExe, 0, 0, null);
        _recorder.Tick(_t += 1000);
        _details.Current = new FocusDetails(80, "app", 0, @"C:\Apps\app.exe", 0, 0, null);
        _recorder.Tick(_t += 1000);
        _details.Current = null;
        _recorder.Tick(_t += 1000);
        _details.Current = new FocusDetails(80, "app", 0, @"C:\Apps\app.exe", 0, 0, null);
        _recorder.Tick(_t += 1000);

        Assert.Empty(Lines());
    }

    [Fact]
    public void A_focused_process_outside_the_catalog_with_no_frames_logs_nothing()
    {
        _fps.Available = false;
        _details.Current = new FocusDetails(79, "app", 0, @"C:\Apps\app.exe", 0, 0, null);
        _recorder.Tick(_t += 1000);
        _recorder.Tick(_t += 1000);

        Assert.Empty(Lines());
    }

    private sealed class FakeFocus : IFocusDetailsProvider
    {
        public FocusDetails? Current;
        public FocusDetails? GetCurrentFocusDetails() => Current;
        public event Action<FocusSessionEnded>? SessionEnded { add { } remove { } }
    }

    private sealed class FakeFps : IFpsProvider
    {
        public double Fps;
        public bool Available = true;
        public double? Forced;
        public int ReadsWhileUnfocused;
        public void SetDemand(string source, bool wanted) { }
        public HardwareComponent GetComponent() => new();
        public bool TryReadCurrentFps(out double fps)
        {
            if (Fps == 7)
            {
                ReadsWhileUnfocused++;
            }
            fps = Forced ?? Fps;
            return Available;
        }
        public void Dispose() { }
    }

    private sealed class NoDisplays : IDisplayTopologyProvider
    {
        public bool PositionsAvailable => true;
        public IReadOnlyList<RawDisplayInfo>? Enumerate() => null;
    }
}
