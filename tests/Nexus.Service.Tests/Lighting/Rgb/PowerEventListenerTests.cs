using System;
using System.Collections.Generic;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Platform;
using Xunit;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class PowerEventListenerTests
{
    [Fact]
    public void Throwing_galleon_resume_does_not_stop_other_resume_handlers_and_is_logged()
    {
        var marker = $"galleon-resume-err-{Guid.NewGuid():N}";
        var dialsRan = false;
        var curveRan = false;
        var aioRan = false;

        PowerEventListener.RunPeripheralResume(
            galleon: () => throw new InvalidOperationException(marker),
            galleonDials: () => dialsRan = true,
            curve: () => curveRan = true,
            aio: () => aioRan = true);

        Assert.True(dialsRan);
        Assert.True(curveRan);
        Assert.True(aioRan);
        Assert.Contains($"[power-events] Galleon resume failed: {marker}", ServiceLog.RecentLines());
    }

    [Fact]
    public void Throwing_galleon_dials_resume_does_not_stop_other_resume_handlers_and_is_logged()
    {
        var marker = $"galleon-dials-resume-err-{Guid.NewGuid():N}";
        var galleonRan = false;
        var curveRan = false;
        var aioRan = false;

        PowerEventListener.RunPeripheralResume(
            galleon: () => galleonRan = true,
            galleonDials: () => throw new InvalidOperationException(marker),
            curve: () => curveRan = true,
            aio: () => aioRan = true);

        Assert.True(galleonRan);
        Assert.True(curveRan);
        Assert.True(aioRan);
        Assert.Contains($"[power-events] Galleon dials resume failed: {marker}", ServiceLog.RecentLines());
    }

    [Fact]
    public void HydroShift_resume_handlers_run_before_galleon_handlers()
    {
        var order = new List<string>();

        PowerEventListener.RunPeripheralResume(
            galleon: () => order.Add("galleon"),
            galleonDials: () => order.Add("galleonDials"),
            curve: () => order.Add("curve"),
            aio: () => order.Add("aio"),
            ryujin: () => order.Add("ryujin"));

        Assert.Equal(new[] { "curve", "aio", "ryujin", "galleon", "galleonDials" }, order);
    }
}
