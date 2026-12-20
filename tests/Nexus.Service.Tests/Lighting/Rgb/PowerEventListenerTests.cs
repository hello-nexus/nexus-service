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

    [Fact]
    public void Modern_standby_wake_runs_galleon_handlers_from_the_native_notification_once()
    {
        var gate = new GalleonResumeGate();
        var order = new List<string>();
        var suspends = 0;
        void Native(uint type) => PowerEventListener.HandleNativePowerEvent(type, gate, () => suspends++,
            () => order.Add("galleon"), () => order.Add("galleonDials"), work => work());

        Native(PowerEventListener.NativePbtApmSuspend);
        Native(PowerEventListener.NativePbtApmResumeAutomatic);
        Native(PowerEventListener.NativePbtApmResumeSuspend);

        Assert.Equal(1, suspends);
        Assert.Equal(new[] { "galleon", "galleonDials" }, order);
        Assert.False(gate.TryTake());
    }

    [Fact]
    public void A_wake_reported_by_both_paths_runs_galleon_handlers_once_whichever_arrives_first()
    {
        // S3: SystemEvents resume first, then the native notifications.
        var gate = new GalleonResumeGate();
        var nativeRuns = 0;
        gate.Arm();
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmSuspend, gate, null, () => nativeRuns++, null, work => work());
        Assert.True(gate.TryTake());
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeAutomatic, gate, null, () => nativeRuns++, null, work => work());
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeSuspend, gate, null, () => nativeRuns++, null, work => work());
        Assert.Equal(0, nativeRuns);

        // Native first: the SystemEvents resume that follows skips the Galleon handlers.
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmSuspend, gate, null, () => nativeRuns++, null, work => work());
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeAutomatic, gate, null, () => nativeRuns++, null, work => work());
        Assert.Equal(1, nativeRuns);
        Assert.False(gate.TryTake());
    }

    [Fact]
    public void Native_resume_without_a_suspend_and_unknown_events_run_nothing()
    {
        var gate = new GalleonResumeGate();
        var runs = 0;
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeAutomatic, gate, null, () => runs++, () => runs++, work => work());
        gate.Arm();
        PowerEventListener.HandleNativePowerEvent(0x000A, gate, null, () => runs++, () => runs++, work => work());
        Assert.Equal(0, runs);
        Assert.True(gate.TryTake());
    }
}
