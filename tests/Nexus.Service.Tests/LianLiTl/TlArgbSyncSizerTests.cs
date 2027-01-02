using System.Collections.Generic;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Models;
using Nexus.Service.Peripherals.LianLiTl;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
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
        Assert.False(Run(sizer, Sync(), [1, 3, 0, 0], Structure(78)).Raised);
        Run(sizer, Sync(on: false), [1, 3, 0, 0], Structure(78));
        Assert.True(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
    }

    [Fact]
    public void A_manual_lowering_after_the_target_was_reached_sticks_while_sync_stays_on()
    {
        _clock = 0;
        var sizer = Sizer();
        Assert.True(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
        Assert.False(Run(sizer, Sync(), [1, 3, 0, 0], Structure(78)).Raised);
        _clock += TlArgbSyncSizer.RetryAfterMs * 4;
        Assert.False(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60)).Raised);
    }

    [Fact]
    public void A_longer_chain_after_the_target_was_reached_raises_again()
    {
        _clock = 0;
        var sizer = Sizer();
        Assert.False(Run(sizer, Sync(), [3, 0, 0, 0], Structure(120, max: 0)).Raised);
        Assert.True(Run(sizer, Sync(), [5, 0, 0, 0], Structure(120, max: 0)).Raised);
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
    [InlineData("openrgb-1", null, true)]
    [InlineData("gone", null, false)]
    [InlineData(null, "gone", true)]
    [InlineData(null, "openrgb-1", true)]
    [InlineData("", "gone", true)]
    [InlineData("gone", "gone", true)]
    public void Only_a_source_the_request_sets_must_be_listed(string? patch, string? stored, bool ok)
    {
        var listed = new[] { new LianLiArgbSourceDto { Id = "openrgb-1", Name = "Header 1" } };
        var error = DevicesRoutes.ValidateSyncSource(patch, stored, () => listed);
        Assert.Equal(ok, error is null);
    }

    private static List<ChainEntry> TlChain(int fans)
    {
        var chain = new List<ChainEntry>();
        for (var i = 0; i < fans; i++)
        {
            chain.Add(new ChainEntry { Key = TlArgbSyncSizer.TlFanProduct, LedCount = TlFanProtocol.LedsPerFan });
        }
        return chain;
    }

    private static NexusSettings Wired(string? stored, params (string Id, List<ChainEntry> Chain)[] chains)
    {
        var settings = Sync(source: stored);
        foreach (var (id, chain) in chains)
        {
            settings.Devices.PortChains[ZoneResolution.ChainKey(id, 0)] = chain;
        }
        return settings;
    }

    [Fact]
    public void A_saved_source_on_a_header_with_another_chain_is_kept()
    {
        var settings = Wired("hdr-1", ("hdr-1", [new ChainEntry { Key = "generic:fan", LedCount = 8 }]), ("hdr-2", TlChain(3)));
        Assert.Null(Sizer().PickSource(settings, ["hdr-0", "hdr-1", "hdr-2"]));
    }

    [Fact]
    public void An_explicit_pick_onto_a_header_with_another_chain_is_saved_and_kept()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Devices.TlLighting.ArgbSync = true;
            s.Devices.PortChains[ZoneResolution.ChainKey("hdr-1", 0)] = [new ChainEntry { Key = "generic:fan", LedCount = 8 }];
            s.Devices.PortChains[ZoneResolution.ChainKey("hdr-2", 0)] = TlChain(3);
        });
        var listed = new[] { new LianLiArgbSourceDto { Id = "hdr-1", Name = "Header 1" }, new LianLiArgbSourceDto { Id = "hdr-2", Name = "Header 2" } };
        Assert.Null(DevicesRoutes.ValidateSyncSource("hdr-1", null, () => listed));
        store.Update(s => s.Devices.TlLighting.ArgbSyncSource = "hdr-1");

        var sizer = new TlArgbSyncSizer(new TlFanHub(), store, null!);
        Assert.Null(sizer.PickSource(store.Load(), ["hdr-1", "hdr-2"]));
        // A pick made from an older read (source unset) does not replace the user's save.
        Assert.False(sizer.SavePick(null, "hdr-2"));
        Assert.Equal("hdr-1", store.Load().Devices.TlLighting.ArgbSyncSource);
    }

    [Fact]
    public void An_auto_pick_is_saved_over_the_source_it_was_made_from()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.TlLighting.ArgbSyncSource = "gone");
        Assert.True(new TlArgbSyncSizer(new TlFanHub(), store, null!).SavePick("gone", "hdr-2"));
        Assert.Equal("hdr-2", store.Load().Devices.TlLighting.ArgbSyncSource);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gone")]
    public void A_missing_or_unlisted_source_takes_the_only_tl_chain_header(string? stored)
    {
        var settings = Wired(stored, ("hdr-2", TlChain(3)));
        Assert.Equal("hdr-2", Sizer().PickSource(settings, ["hdr-1", "hdr-2"]));
    }

    [Theory]
    [InlineData("hdr-1")]
    [InlineData("hdr-2")]
    public void A_listed_source_without_a_chain_or_with_the_tl_chain_is_kept(string stored)
    {
        var settings = Wired(stored, ("hdr-2", TlChain(3)));
        Assert.Null(Sizer().PickSource(settings, ["hdr-1", "hdr-2"]));
    }

    [Fact]
    public void Several_tl_chain_headers_leave_the_source_and_warn_once()
    {
        var settings = Wired("gone", ("amb-hdr-1", TlChain(2)), ("amb-hdr-2", TlChain(3)));
        var warnings = 0;
        void Count(string line)
        {
            if (line.Contains("amb-hdr-1,amb-hdr-2"))
            {
                System.Threading.Interlocked.Increment(ref warnings);
            }
        }
        ServiceLog.LineWritten += Count;
        try
        {
            var sizer = Sizer();
            Assert.Null(sizer.PickSource(settings, ["amb-hdr-1", "amb-hdr-2"]));
            Assert.Null(sizer.PickSource(settings, ["amb-hdr-1", "amb-hdr-2"]));
        }
        finally
        {
            ServiceLog.LineWritten -= Count;
        }
        Assert.Equal(1, warnings);
    }

    [Fact]
    public void No_tl_chain_header_leaves_the_source()
    {
        var settings = Wired("gone", ("hdr-1", [new ChainEntry { Key = "product:lianli-lian-li-sl120-infinity" }]));
        Assert.Null(Sizer().PickSource(settings, ["hdr-1"]));
        Assert.Null(Sizer().PickSource(Wired(null), ["hdr-1"]));
    }

    [Fact]
    public void A_source_whose_chain_shares_the_line_with_tl_fans_is_kept()
    {
        var shared = TlChain(2);
        shared.Add(new ChainEntry { Key = "generic:fan", LedCount = 8 });
        var settings = Wired("hdr-1", ("hdr-1", shared), ("hdr-2", TlChain(3)));
        Assert.Null(Sizer().PickSource(settings, ["hdr-1", "hdr-2"]));
    }

    [Fact]
    public void A_mixed_chain_is_not_a_tl_chain()
    {
        var chain = TlChain(2);
        chain.Add(new ChainEntry { Key = "generic:fan", LedCount = 8 });
        Assert.False(TlArgbSyncSizer.IsTlChain(chain));
        Assert.False(TlArgbSyncSizer.IsTlChain([]));
        Assert.True(TlArgbSyncSizer.IsTlChain(TlChain(1)));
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
