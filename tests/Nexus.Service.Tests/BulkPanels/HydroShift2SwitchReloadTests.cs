using System;
using System.Collections.Generic;
using System.IO;
using Nexus.Service.Peripherals.BulkPanels;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class HydroShift2SwitchReloadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hs2-switches-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = new();
    private HydroShift2Switches _applied;
    private string? _source;

    public HydroShift2SwitchReloadTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private HydroShift2SwitchWatcher Watch() => new(() => _dir, (switches, source) => { _applied = switches; _source = source; }, _log.Add);

    private string Write(string name, string text, int stamp)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(stamp));
        return path;
    }

    [Fact]
    public void An_unchanged_or_absent_file_applies_and_logs_nothing()
    {
        var watcher = Watch();
        watcher.Poll();
        watcher.Poll();

        Assert.Empty(_log);
        Assert.Equal(default, _applied);
    }

    [Fact]
    public void A_created_rewritten_and_removed_file_is_applied_and_logged_each_time()
    {
        var watcher = Watch();

        var path = Write(HydroShift2Switches.FileName, "E", 1);
        watcher.Poll();
        Assert.Equal(new HydroShift2Switches(false, false, false, false, true), _applied);
        Assert.Equal(path, _source);

        watcher.Poll();
        Assert.Single(_log);

        Write(HydroShift2Switches.FileName, "D", 2);
        watcher.Poll();
        Assert.Equal(new HydroShift2Switches(false, false, false, true, false), _applied);

        File.Delete(path);
        watcher.Poll();
        Assert.Equal(default, _applied);
        Assert.Null(_source);

        Assert.Equal(3, _log.Count);
        Assert.Contains($"upload experiments: A=off B=off C=off D=on E=off F=off (file: {path})", _log[1]);
        Assert.Contains("(file: none)", _log[2]);
    }

    [Theory]
    [InlineData("F", false, true)]
    [InlineData("DF", false, false)]
    [InlineData("FD", false, false)]
    [InlineData("D,F", true, true)]
    [InlineData("D F", true, true)]
    [InlineData("face", false, false)]
    [InlineData("f", false, true)]
    [InlineData("D", true, false)]
    [InlineData("Dog", false, false)]
    public void Switch_F_parses_alone_and_with_D(string text, bool d, bool f)
    {
        var parsed = HydroShift2Switches.Parse(text);
        Assert.Equal(d, parsed.StillRepeatSpacing);
        Assert.Equal(f, parsed.LcdStreamOff);
    }

    [Fact]
    public void A_file_with_F_is_applied_and_the_log_line_shows_F()
    {
        var watcher = Watch();
        var path = Write(HydroShift2Switches.FileName, "F", 1);
        watcher.Poll();

        Assert.True(_applied.LcdStreamOff);
        Assert.Contains($"E=off F=on (file: {path})", _log.Single());
    }

    [Fact]
    public void The_file_present_when_the_watcher_starts_is_the_baseline_and_a_doubled_name_is_followed()
    {
        Write(HydroShift2Switches.FileName, "E", 1);
        var watcher = Watch();
        watcher.Poll();
        Assert.Empty(_log);

        File.Delete(Path.Combine(_dir, HydroShift2Switches.FileName));
        var doubled = Write(HydroShift2Switches.FileName + ".txt", "d, e", 2);
        watcher.Poll();

        Assert.Equal(new HydroShift2Switches(false, false, false, true, true), _applied);
        Assert.Equal(doubled, _source);

        Write(HydroShift2Switches.FileName, "A", 3);
        watcher.Poll();
        Assert.Equal(default, _applied);
        Assert.Null(_source);
    }

    [Fact]
    public void A_file_that_cannot_be_read_keeps_the_switches_and_is_retried_on_the_next_poll()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var watcher = Watch();
        var path = Write(HydroShift2Switches.FileName, "E", 1);
        watcher.Poll();
        Assert.Equal(new HydroShift2Switches(false, false, false, false, true), _applied);
        _log.Clear();

        Write(HydroShift2Switches.FileName, "D", 2);
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            watcher.Poll();
            watcher.Poll();
            Assert.Equal(new HydroShift2Switches(false, false, false, false, true), _applied);
            Assert.Single(_log);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        watcher.Poll();
        Assert.Equal(new HydroShift2Switches(false, false, false, true, false), _applied);
        Assert.Equal(2, _log.Count);
    }

    [Fact]
    public void A_file_that_could_not_be_read_at_startup_is_read_on_the_first_poll_without_waiting_for_a_change()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var path = Write(HydroShift2Switches.FileName, "E", 1);
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            var watcher = new HydroShift2SwitchWatcher(() => _dir, (switches, source) => { _applied = switches; _source = source; }, _log.Add, startupApplied: false);
            watcher.Poll();
            watcher.Poll();
            Assert.Equal(default, _applied);
            Assert.Single(_log);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var retry = new HydroShift2SwitchWatcher(() => _dir, (switches, source) => { _applied = switches; _source = source; }, _log.Add, startupApplied: false);
        retry.Poll();
        Assert.Equal(new HydroShift2Switches(false, false, false, false, true), _applied);
        Assert.Equal(path, _source);
    }

    [Fact]
    public void A_startup_read_that_failed_does_not_record_the_stamp_so_the_unchanged_file_is_applied_once_readable()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var path = Write(HydroShift2Switches.FileName, "E", 1);
        File.SetUnixFileMode(path, UnixFileMode.None);
        var watcher = new HydroShift2SwitchWatcher(() => _dir, (switches, source) => { _applied = switches; _source = source; }, _log.Add, startupApplied: false);
        watcher.Poll();
        Assert.Equal(default, _applied);

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        watcher.Poll();

        Assert.Equal(new HydroShift2Switches(false, false, false, false, true), _applied);
    }

    [Fact]
    public void Aio_reads_its_switch_source_each_time_unless_pinned()
    {
        var driver = new HydroShift2LcdDriver();
        var aio = new HydroShift2Aio(new BulkPanelHub(driver), driver, _ => false);
        var source = new HydroShift2Switches(false, false, false, true, false);
        aio.SwitchSource = () => source;
        Assert.True(aio.Switches.StillRepeatSpacing);
        source = new HydroShift2Switches(false, false, false, false, true);
        Assert.True(aio.Switches.LcdPacing);
        Assert.False(aio.Switches.StillRepeatSpacing);
        aio.Switches = default;
        source = new HydroShift2Switches(true, true, true);
        Assert.Equal(default, aio.Switches);
    }
}
