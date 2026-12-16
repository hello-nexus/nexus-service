using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Persistence;
using Nexus.Service.Peripherals.Battery;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

public class PeripheralBatteryServiceTests
{
    private sealed class CountingReader : IBatteryReader
    {
        public int Steps;
        public int Shutdowns;
        public Action? OnStep { get; set; }

        public TimeSpan Step()
        {
            Interlocked.Increment(ref Steps);
            OnStep?.Invoke();
            return TimeSpan.FromMilliseconds(5);
        }

        public void Shutdown() => Interlocked.Increment(ref Shutdowns);
    }

    private static TestableConfigStore NewStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-battery-svc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return new TestableConfigStore(Path.Combine(dir, "settings.json"));
    }

    private static bool WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }
            Thread.Sleep(10);
        }
        return condition();
    }

    [Fact]
    public void The_switch_defaults_on()
    {
        Assert.True(new MonitoringSettings().PeripheralBatteries);
        Assert.True(PeripheralBatteryService.IsEnabled(NewStore()));
    }

    [Fact]
    public async Task Turning_the_switch_off_shuts_the_readers_and_clears_their_readings()
    {
        var config = NewStore();
        var store = new PeripheralBatteryStore();
        store.Update(PeripheralBatteryStore.SourceCorsair, "k", "Name", percent: 61f);
        var reader = new CountingReader();
        var service = new PeripheralBatteryService(config, store, BatteryTestLog.Create(out _), new List<IBatteryReader> { reader }, new List<IBatteryReader>());
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => service.Run(new List<IBatteryReader> { reader }, PeripheralBatteryStore.SourceCorsair, cts.Token));
        Assert.True(WaitFor(() => Volatile.Read(ref reader.Steps) > 0));

        config.Update(s => s.Monitoring.PeripheralBatteries = false);

        Assert.True(WaitFor(() => Volatile.Read(ref reader.Shutdowns) > 0));
        Assert.Empty(store.Components());
        var stepsWhileOff = Volatile.Read(ref reader.Steps);
        Thread.Sleep(100);
        Assert.Equal(stepsWhileOff, Volatile.Read(ref reader.Steps));

        config.Update(s => s.Monitoring.PeripheralBatteries = true);
        Assert.True(WaitFor(() => Volatile.Read(ref reader.Steps) > stepsWhileOff));

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_reader_that_throws_is_logged_and_does_not_stop_the_loop()
    {
        var config = NewStore();
        var store = new PeripheralBatteryStore();
        var reader = new CountingReader { OnStep = () => throw new InvalidOperationException("boom") };
        var log = BatteryTestLog.Create(out var dir);
        var service = new PeripheralBatteryService(config, store, log, new List<IBatteryReader>(), new List<IBatteryReader>());
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => service.Run(new List<IBatteryReader> { reader }, PeripheralBatteryStore.SourceLogitech, cts.Token));

        Assert.True(WaitFor(() => BatteryTestLog.Read(dir).Contains("reader failed")));

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(reader.Shutdowns > 0);
    }

    [Fact]
    public async Task An_empty_reader_list_waits_cleanly_without_crashing_or_busy_looping()
    {
        var inner = NewStore();
        var loads = 0;
        var config = new CountingConfigStore(inner, () => Interlocked.Increment(ref loads));
        var store = new PeripheralBatteryStore();
        var service = new PeripheralBatteryService(config, store, BatteryTestLog.Create(out _), new List<IBatteryReader>(), new List<IBatteryReader>());
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => service.Run(new List<IBatteryReader>(), PeripheralBatteryStore.SourceCorsair, cts.Token));

        Assert.True(WaitFor(() => Volatile.Read(ref loads) >= 1));
        Thread.Sleep(250);
        var countAfterWait = Volatile.Read(ref loads);

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(countAfterWait, 1, 3);
    }

    private sealed class CountingConfigStore : IConfigStore
    {
        private readonly IConfigStore _inner;
        private readonly Action _onLoad;

        public CountingConfigStore(IConfigStore inner, Action onLoad)
        {
            _inner = inner;
            _onLoad = onLoad;
        }

        public NexusSettings Load()
        {
            _onLoad();
            return _inner.Load();
        }

        public string SettingsPath => _inner.SettingsPath;
        public event Action? OnChanged { add => _inner.OnChanged += value; remove => _inner.OnChanged -= value; }
        public void Update(Action<NexusSettings> mutate) => _inner.Update(mutate);
        public void FlushNow() => _inner.FlushNow();
        public void Reload() => _inner.Reload();
    }

    [Fact]
    public void The_log_goes_to_the_named_file_and_keeps_to_its_size_cap()
    {
        var log = BatteryTestLog.Create(out var dir);
        var line = new string('x', 10_000);

        for (var i = 0; i < 250; i++)
        {
            log.Write("t", line);
        }

        var file = Path.Combine(dir, PeripheralBatteryLog.FileName);
        Assert.True(File.Exists(file));
        Assert.True(new FileInfo(file).Length < PeripheralBatteryLog.MaxFileBytes + 16_384);
        Assert.Contains("2026-12-06 12:00:00Z [t]", File.ReadAllText(file));
    }
}
