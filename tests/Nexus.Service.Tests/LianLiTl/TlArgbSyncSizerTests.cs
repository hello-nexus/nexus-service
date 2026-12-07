using System.Collections.Generic;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Zones;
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

    private static TlArgbSyncSizer Sizer() => new TlArgbSyncSizer(new TlFanHub(), new InMemoryConfigStore(), null!);

    private static TlLightingSettings Sync(bool on = true, string? source = Header) => new() { ArgbSync = on, ArgbSyncSource = source };

    private static (bool Raised, List<(string Id, int Count)> Calls) Run(TlArgbSyncSizer sizer, TlLightingSettings ls, int[] portFans, DeviceStructure? structure)
    {
        var calls = new List<(string, int)>();
        var raised = sizer.Ensure(ls, portFans, _ => structure, (id, n) => calls.Add((id, n)));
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
    public void A_header_that_clamps_short_is_requested_once()
    {
        var sizer = Sizer();
        Assert.True(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60, max: 70)).Raised);
        Assert.False(Run(sizer, Sync(), [1, 3, 0, 0], Structure(60, max: 70)).Raised);
    }

    [Fact]
    public void Changing_the_chain_length_requests_again()
    {
        var sizer = Sizer();
        Assert.True(Run(sizer, Sync(), [3, 0, 0, 0], Structure(60)).Raised);
        Assert.True(Run(sizer, Sync(), [4, 0, 0, 0], Structure(78)).Raised);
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
        // Three fans: 78 LEDs, so a 50 LED header cannot feed them.
        Assert.Equal(listed, DevicesRoutes.IsArgbHeaderSource(structure, "", TlFanProtocol.LedsPerFan, 3));
    }
}
