using System.Collections.Generic;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Models;
using Nexus.Service.Peripherals.LianLiTl;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Xunit;

namespace Nexus.Service.Tests.LianLiTl;

public class TlArgbSyncSizerTests
{
    private const string Header = "openrgb-s-123-1";

    private static DeviceStructure Structure(int ledCount, int max = 120, bool resizable = true) => new()
    {
        DeviceId = Header,
        Name = "Aura header",
        Segments = new List<StructureSegment>
        {
            new() { LedCount = ledCount, FrameLedCount = ledCount, Resizable = resizable, MaxLedCount = max },
        },
    };

    private static long _clock;

    private static TlArgbSyncSizer Sizer() => new(new TlFanHub(), null!, null!, () => _clock);

    private static NexusSettings Sync(bool on = true, string? source = Header, bool chained = false)
    {
        var settings = new NexusSettings();
        settings.Devices.TlLighting.ArgbSync = on;
        settings.Devices.TlLighting.ArgbSyncSource = source;
        if (chained)
        {
            settings.Devices.PortChains[ZoneResolution.ChainKey(Header, 0)] = new List<ChainEntry> { new() { Key = "product:x" } };
        }
        return settings;
    }

    private static (bool Raised, List<(string Id, int Count)> Calls) Run(TlArgbSyncSizer sizer, NexusSettings settings, int[] portFans, DeviceStructure? structure)
    {
        var calls = new List<(string, int)>();
        var raised = sizer.Ensure(settings, portFans, _ => structure, (id, n) => calls.Add((id, n)));
        return (raised, calls);
    }

    [Theory]
    [InlineData(60, 78, 120, 78)]
    [InlineData(120, 78, 120, 120)]
    [InlineData(78, 78, 120, 78)]
    [InlineData(60, 78, 0, 78)]
    [InlineData(60, 78, 70, 70)]
    [InlineData(60, 78, 50, 60)]
    public void TargetCount_raises_to_the_need_and_never_lowers(int current, int needed, int max, int expected)
        => Assert.Equal(expected, TlArgbSyncSizer.TargetCount(current, needed, max));

    [Theory]
    [InlineData(new[] { 1, 3, 0, 0 }, 3, 78)]
    [InlineData(new[] { 0, 0, 0, 0 }, 1, 26)]
    [InlineData(new[] { 2, 2, 4, 1 }, 4, 104)]
    public void Longest_port_sets_the_need(int[] portFans, int longest, int needed)
    {
        Assert.Equal(longest, TlArgbSyncSizer.LongestPortFans(portFans));
        Assert.Equal(needed, TlArgbSyncSizer.LedsNeeded(longest));
    }

    [Fact]
    public void Three_fans_on_a_default_header_raises_60_to_78()
    {
        var (raised, calls) = Run(Sizer(), Sync(), [1, 3, 0, 0], Structure(60));
        Assert.True(raised);
        Assert.Equal([(Header, 78)], calls);
    }

    [Fact]
    public void A_larger_user_count_is_left_alone()
    {
        var (raised, calls) = Run(Sizer(), Sync(), [1, 3, 0, 0], Structure(120));
        Assert.False(raised);
        Assert.Empty(calls);
    }

    [Fact]
    public void Persisted_sync_on_at_startup_raises_without_any_route_call()
    {
        var (raised, calls) = Run(new TlArgbSyncSizer(new TlFanHub(), new InMemoryConfigStore(), null!), Sync(), [1, 3, 0, 0], Structure(60));
        Assert.True(raised);
        Assert.Single(calls);
    }

    [Fact]
    public void A_raise_that_never_takes_is_retried_after_the_backoff_a_bounded_number_of_times()
    {
        _clock = 0;
        var sizer = Sizer();
        var raises = 0;
        for (var i = 0; i < 10; i++)
        {
            if (Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised)
            {
                raises++;
            }
            _clock += TlArgbSyncSizer.RetryAfterMs / 2;
        }
        Assert.Equal(TlArgbSyncSizer.MaxRaiseAttempts, raises);
    }

    [Fact]
    public void A_raise_is_not_repeated_inside_the_backoff()
    {
        _clock = 0;
        var sizer = Sizer();
        Assert.True(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
        Assert.False(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
    }

    [Fact]
    public void Turning_sync_off_and_on_raises_again_after_the_user_lowered_the_header()
    {
        _clock = 0;
        var sizer = Sizer();
        Assert.True(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
        Assert.False(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
        Run(sizer, Sync(on: false), [1, 3, 0, 0], Structure(60));
        Assert.True(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
    }

    [Fact]
    public void A_header_that_reached_the_target_clears_the_memo()
    {
        _clock = 0;
        var sizer = Sizer();
        Assert.True(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
        Assert.False(Run(sizer, Sync(), [1, 3, 0, 0], Structure(78)).Raised);
        Assert.True(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
    }

    [Fact]
    public void Switching_the_header_requests_the_new_one_at_once()
    {
        _clock = 0;
        var sizer = Sizer();
        Assert.True(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
        var other = Structure(60);
        other.DeviceId = "openrgb-s-123-2";
        var calls = new List<(string, int)>();
        Assert.True(sizer.Ensure(Sync(source: "openrgb-s-123-2"), [1, 3, 0, 0], _ => other, (id, n) => calls.Add((id, n))));
        Assert.Equal([("openrgb-s-123-2", 78)], calls);
    }

    [Fact]
    public void A_header_with_a_chain_is_never_resized_by_the_background_pass()
    {
        var (raised, calls) = Run(Sizer(), Sync(chained: true), [1, 3, 0, 0], Structure(60));
        Assert.False(raised);
        Assert.Empty(calls);
    }

    [Fact]
    public void A_header_too_short_to_ever_carry_the_chain_is_refused()
    {
        var (raised, calls) = Run(Sizer(), Sync(), [1, 3, 0, 0], Structure(60, max: 70));
        Assert.False(raised);
        Assert.Empty(calls);
    }

    [Fact]
    public void Concurrent_passes_request_a_raise_once()
    {
        _clock = 0;
        var sizer = Sizer();
        var count = 0;
        System.Threading.Tasks.Parallel.For(0, 64, _ =>
            sizer.Ensure(Sync(), [1, 3, 0, 0], _ => Structure(60), (_, _) => System.Threading.Interlocked.Increment(ref count)));
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData(false, Header)]
    [InlineData(true, null)]
    [InlineData(true, "")]
    public void Nothing_is_sized_without_sync_and_a_source(bool on, string? source)
    {
        var (raised, calls) = Run(Sizer(), Sync(on, source), [1, 3, 0, 0], Structure(60));
        Assert.False(raised);
        Assert.Empty(calls);
    }

    [Fact]
    public void A_missing_or_fixed_header_is_skipped()
    {
        Assert.False(Run(Sizer(), Sync(), [3, 0, 0, 0], null).Raised);
        Assert.False(Run(Sizer(), Sync(), [3, 0, 0, 0], Structure(60, resizable: false)).Raised);
    }

    [Theory]
    [InlineData(120, true, true, true)]
    [InlineData(0, true, true, true)]
    [InlineData(50, true, true, false)]
    [InlineData(120, false, true, false)]
    [InlineData(120, true, false, false)]
    public void Source_list_for_tl_needs_a_resizable_partitionable_header_that_fits(int max, bool resizable, bool partitionable, bool listed)
    {
        var structure = Structure(60, max, resizable);
        structure.Partitionable = partitionable;
        // A header below the three-fan need cannot feed the chain.
        Assert.Equal(listed, DevicesRoutes.IsArgbHeaderSource(structure, "", TlFanProtocol.LedsPerFan, 3));
    }

    [Theory]
    [InlineData(null, "openrgb-1", null, true)]
    [InlineData(null, "gone", null, false)]
    [InlineData(false, "gone", null, false)]
    [InlineData(true, "gone", null, false)]
    [InlineData(true, null, "gone", false)]
    [InlineData(true, null, "openrgb-1", true)]
    [InlineData(false, null, "gone", true)]
    [InlineData(null, "", "gone", true)]
    [InlineData(true, "", "gone", true)]
    [InlineData(null, "gone", "gone", true)]
    public void Source_validation_covers_storing_and_turning_sync_on(bool? sync, string? patch, string? stored, bool ok)
    {
        var listed = new[] { new LianLiArgbSourceDto { Id = "openrgb-1", Name = "Header 1" } };
        var error = DevicesRoutes.ValidateSyncSource(sync, patch, stored, () => listed);
        Assert.Equal(ok, error is null);
    }

    private sealed class CountingSizer : TlArgbSyncSizer
    {
        public int Calls;
        public bool Throw;

        public CountingSizer(TlFanHub hub) : base(hub, null!, null!) { }

        public override bool Ensure()
        {
            Calls++;
            if (Throw)
            {
                throw new System.InvalidOperationException("boom");
            }
            return false;
        }
    }

    private static (TlLightingFrameWriter Writer, CountingSizer Sizer, TlDeviceFake Device, InMemoryConfigStore Store) Tick(bool syncOn)
    {
        var reply = new byte[Nexus.Service.Peripherals.LianLiCp.CommandPacket.Length];
        reply[0] = Nexus.Service.Peripherals.LianLiCp.CommandPacket.ReportId;
        reply[1] = 0xA1;
        reply[Nexus.Service.Peripherals.LianLiCp.CommandPacket.PayloadOffset - 1] = 3;
        reply[Nexus.Service.Peripherals.LianLiCp.CommandPacket.PayloadOffset] = 0x80 | (1 << 4);
        var device = new TlDeviceFake(reply);
        var hub = new TlFanHub();
        hub.Attach(device);
        Assert.True(hub.DiscoverFans());
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Devices.TlLighting.ArgbSync = syncOn;
            s.Devices.TlLighting.ArgbSyncSource = Header;
        });
        var sizer = new CountingSizer(hub);
        return (new TlLightingFrameWriter(hub, store, null, sizer), sizer, device, store);
    }

    [Fact]
    public void Tick_sizes_the_header_on_the_first_pass_then_every_tenth()
    {
        var (writer, sizer, _, _) = Tick(syncOn: true);
        for (var i = 0; i < 21; i++)
        {
            writer.Tick();
        }
        Assert.Equal(3, sizer.Calls);
    }

    [Fact]
    public void Tick_never_sizes_with_sync_off()
    {
        var (writer, sizer, _, _) = Tick(syncOn: false);
        for (var i = 0; i < 12; i++)
        {
            writer.Tick();
        }
        Assert.Equal(0, sizer.Calls);
    }

    [Fact]
    public void A_failing_resize_does_not_cost_the_lighting_commit_or_throw()
    {
        var (writer, sizer, device, _) = Tick(syncOn: true);
        sizer.Throw = true;
        writer.Tick();
        Assert.Equal(1, sizer.Calls);
        Assert.NotEmpty(device.Writes);
    }
}
