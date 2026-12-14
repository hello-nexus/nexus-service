using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanSpeedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-scan-speed-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Signer_cache_reads_a_file_once_while_its_stamp_is_unchanged_and_again_after_it_changes()
    {
        var cache = new ScanSignerCache();
        var reads = 0;
        ScanSignerCache.Stamp? stamp = new ScanSignerCache.Stamp(100, 5);
        ScanSignerInfo Read(string path)
        {
            reads++;
            return new ScanSignerInfo(ScanSignStates.Signed, "Vendor");
        }

        Assert.Equal("Vendor", cache.Get(@"C:\a.exe", _ => stamp, Read).Signer);
        Assert.Equal("Vendor", cache.Get(@"C:\A.EXE", _ => stamp, Read).Signer);
        Assert.Equal(1, reads);

        stamp = new ScanSignerCache.Stamp(100, 6);
        cache.Get(@"C:\a.exe", _ => stamp, Read);
        Assert.Equal(2, reads);
        stamp = new ScanSignerCache.Stamp(101, 6);
        cache.Get(@"C:\a.exe", _ => stamp, Read);
        Assert.Equal(3, reads);
    }

    [Fact]
    public void Signer_cache_never_remembers_an_unknown_result_or_a_missing_file()
    {
        var cache = new ScanSignerCache();
        var reads = 0;
        ScanSignerInfo Unknown(string path)
        {
            reads++;
            return ScanSignerInfo.Unknown;
        }

        cache.Get(@"C:\a.exe", _ => new ScanSignerCache.Stamp(1, 1), Unknown);
        cache.Get(@"C:\a.exe", _ => new ScanSignerCache.Stamp(1, 1), Unknown);
        cache.Get(@"C:\gone.exe", _ => null, p => new ScanSignerInfo(ScanSignStates.Signed, "X"));
        cache.Get(@"C:\gone.exe", _ => null, p => new ScanSignerInfo(ScanSignStates.Signed, "X"));

        Assert.Equal(2, reads);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void A_full_signer_cache_drops_its_least_recently_used_entries_and_keeps_the_rest()
    {
        var cache = new ScanSignerCache();
        var signed = new ScanSignerInfo(ScanSignStates.Signed, "V");
        for (var i = 0; i < ScanSignerCache.MaxEntries; i++)
        {
            cache.Get("C:\\f" + i + ".exe", _ => new ScanSignerCache.Stamp(1, 1), _ => signed);
        }
        cache.Get("C:\\f0.exe", _ => new ScanSignerCache.Stamp(1, 1), _ => signed);
        cache.Get("C:\\new.exe", _ => new ScanSignerCache.Stamp(1, 1), _ => signed);

        var reads = 0;
        cache.Get("C:\\f0.exe", _ => new ScanSignerCache.Stamp(1, 1), p => { reads++; return signed; });
        cache.Get("C:\\f1.exe", _ => new ScanSignerCache.Stamp(1, 1), p => { reads++; return signed; });
        cache.Get("C:\\f" + (ScanSignerCache.MaxEntries - 1) + ".exe", _ => new ScanSignerCache.Stamp(1, 1), p => { reads++; return signed; });

        Assert.Equal(1, reads);
        Assert.True(cache.Count > ScanSignerCache.MaxEntries / 2);
    }

    [Fact]
    public void Signer_cache_stays_bounded()
    {
        var cache = new ScanSignerCache();
        for (var i = 0; i < ScanSignerCache.MaxEntries + 10; i++)
        {
            cache.Get("C:\\f" + i + ".exe", _ => new ScanSignerCache.Stamp(1, 1), _ => new ScanSignerInfo(ScanSignStates.Unsigned, null));
        }

        Assert.True(cache.Count <= ScanSignerCache.MaxEntries);
    }

    [Fact]
    public void Timings_accumulate_repeated_spans_and_counters_and_prefix_merged_ones()
    {
        var timings = new ScanTimings();
        timings.Add("signer", 0);
        timings.Add("signer", 0);
        timings.Count("sent", 80);
        timings.Count("sent", 45);
        var inner = new ScanTimings();
        inner.Add("tasks", 0);
        timings.Merge("inv.", inner);

        Assert.Equal("signer=0ms/2 sent=125 inv.tasks=0ms", timings.ToString());
    }

    [Fact]
    public async Task One_explain_request_carries_up_to_the_api_limit_and_a_larger_inventory_takes_a_second()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            for (var i = 0; i < 350; i++)
            {
                inv.Programs.Add(new ScanProgram("Tool " + i, "Vendor " + i, null, null, null, false));
            }
            return inv;
        };
        var transport = new FakeTransport { Respond = items => FakeTransport.Answer(items) };
        var service = ScanFixtures.NewService(platform, new ScanFindingsStore(Path.Combine(_dir, "f.json")), transport);

        Assert.True(service.Start().Started);
        await service.Current!;

        Assert.Equal(2, transport.Requests.Count);
        Assert.Equal(ScanService.ExplainBatchSize, transport.Requests[0].Count);
        Assert.True(transport.Requests.Sum(r => r.Count) > ScanService.ExplainBatchSize);
        Assert.Equal(0, service.Status().UnexplainedCount);
    }
}
