using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lighting.Engine;
using Xunit;

namespace Nexus.Service.Tests.Lighting;

public sealed class LightingEngineBroadcastTests
{
    [Fact]
    public async Task ConcurrentBroadcastsNeverRunTheFrameHandlersTogether()
    {
        // A writer's per-frame scratch set, cleared and enumerated inside the handler as RgbBridge.OnFrame does.
        using var engine = new LightingEngine();
        engine.UpdateDevices(new[] { new DeviceFrame(0, "test-0", 4, x: 0, y: 100) });
        var scratch = new HashSet<int>();
        var failures = new List<System.Exception>();
        engine.OnFrame += frame =>
        {
            try
            {
                scratch.Clear();
                for (var i = 0; i < 8; i++)
                {
                    scratch.Add(i);
                }
                foreach (var item in scratch)
                {
                    Thread.SpinWait(50 + item);
                }
            }
            catch (System.InvalidOperationException ex)
            {
                lock (failures)
                {
                    failures.Add(ex);
                }
            }
        };

        var tick = Task.Run(() =>
        {
            for (var i = 0; i < 2000; i++)
            {
                engine.SerializeAndBroadcast();
            }
        });
        var stop = Task.Run(() =>
        {
            for (var i = 0; i < 2000; i++)
            {
                engine.SerializeAndBroadcast(final: true);
            }
        });
        await Task.WhenAll(tick, stop);

        Assert.Empty(failures);
    }
}
