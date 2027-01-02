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
    public void Native_user_present_wake_runs_galleon_handlers_once()
    {
        var gate = new GalleonResumeGate();
        var order = new List<string>();
        var suspends = 0;
        void Native(uint type) => PowerEventListener.HandleNativePowerEvent(type, gate, () => suspends++,
            () => order.Add("galleon"), () => order.Add("galleonDials"), work => work());

        Native(PowerEventListener.NativePbtApmSuspend);
        Native(PowerEventListener.NativePbtApmResumeAutomatic);
        Native(PowerEventListener.NativePbtApmResumeSuspend);
        Native(PowerEventListener.NativePbtApmResumeSuspend);

        Assert.Equal(1, suspends);
        Assert.Equal(new[] { "galleon", "galleonDials" }, order);
    }

    [Fact]
    public void Native_unattended_wake_does_not_run_galleon_handlers()
    {
        var gate = new GalleonResumeGate();
        var runs = 0;
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmSuspend, gate, null, () => runs++, () => runs++, work => work());

        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeAutomatic, gate, null, () => runs++, () => runs++, work => work());

        Assert.Equal(0, runs);
    }

    [Fact]
    public void SystemEvents_resume_runs_galleon_handlers_even_without_an_observed_suspend()
    {
        var gate = new GalleonResumeGate();
        var order = new List<string>();

        PowerEventListener.RunSystemEventsPeripheralResume(gate, () => order.Add("galleon"), () => order.Add("galleonDials"), null, null, null, dispatch: work => work());

        Assert.Equal(new[] { "galleon", "galleonDials" }, order);
    }

    [Fact]
    public void Native_path_does_not_run_galleon_handlers_again_after_the_systemevents_resume_of_the_same_wake()
    {
        var gate = new GalleonResumeGate();
        var nativeRuns = 0;
        var systemRuns = 0;
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmSuspend, gate, null, () => nativeRuns++, null, work => work());

        PowerEventListener.RunSystemEventsPeripheralResume(gate, () => systemRuns++, null, null, null, null, dispatch: work => work());
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeSuspend, gate, null, () => nativeRuns++, null, work => work());

        Assert.Equal(1, systemRuns);
        Assert.Equal(0, nativeRuns);
    }

    [Fact]
    public void Native_resume_without_a_suspend_and_unknown_events_run_nothing()
    {
        var gate = new GalleonResumeGate();
        var runs = 0;
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeSuspend, gate, null, () => runs++, () => runs++, work => work());
        gate.Arm();
        PowerEventListener.HandleNativePowerEvent(0x000A, gate, null, () => runs++, () => runs++, work => work());
        Assert.Equal(0, runs);
        Assert.True(gate.TryTakeNative());
    }

    [Fact]
    public void Display_on_after_an_unattended_native_wake_retakes_the_galleon_once()
    {
        var gate = new GalleonResumeGate();
        var order = new List<string>();
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmSuspend, gate, null, null, null, work => work());
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeAutomatic, gate, null, () => order.Add("galleon"), () => order.Add("galleonDials"), work => work());

        PowerEventListener.HandleNativeDisplayState(true, gate, () => order.Add("galleon"), () => order.Add("galleonDials"), work => work());
        Assert.Equal(new[] { "galleon", "galleonDials" }, order);
        PowerEventListener.HandleNativeDisplayState(true, gate, () => order.Add("galleon"), () => order.Add("galleonDials"), work => work());
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeSuspend, gate, null, () => order.Add("galleon"), () => order.Add("galleonDials"), work => work());

        Assert.Equal(new[] { "galleon", "galleonDials" }, order);
    }

    [Fact]
    public void Unattended_native_wake_with_the_display_staying_off_does_not_retake_the_galleon()
    {
        var gate = new GalleonResumeGate();
        var runs = 0;
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmSuspend, gate, null, null, null, work => work());
        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeAutomatic, gate, null, () => runs++, () => runs++, work => work());

        PowerEventListener.HandleNativeDisplayState(false, gate, () => runs++, () => runs++, work => work());

        Assert.Equal(0, runs);
    }

    [Fact]
    public void Display_on_without_a_suspend_does_not_retake_the_galleon()
    {
        var gate = new GalleonResumeGate();
        var runs = 0;

        PowerEventListener.HandleNativeDisplayState(true, gate, () => runs++, () => runs++, work => work());

        Assert.Equal(0, runs);
    }

    [Fact]
    public void A_native_user_present_wake_before_the_systemevents_resume_runs_the_galleon_handlers_once()
    {
        var gate = new GalleonResumeGate();
        var galleonRuns = 0;
        var curveRuns = 0;
        gate.Arm();

        PowerEventListener.HandleNativePowerEvent(PowerEventListener.NativePbtApmResumeSuspend, gate, null, () => galleonRuns++, null, work => work());
        PowerEventListener.RunSystemEventsPeripheralResume(gate, () => galleonRuns++, null, () => curveRuns++, null, null, dispatch: work => work());

        Assert.Equal(1, galleonRuns);
        Assert.Equal(1, curveRuns);

        // The next resume with no suspend before it (critical battery) runs the Galleon handlers again.
        PowerEventListener.RunSystemEventsPeripheralResume(gate, () => galleonRuns++, null, null, null, null, dispatch: work => work());
        Assert.Equal(2, galleonRuns);
    }

    [Fact]
    public void SystemEvents_resume_hands_the_galleon_handlers_to_the_dispatcher_after_the_other_handlers()
    {
        var gate = new GalleonResumeGate();
        var order = new List<string>();
        Action? dispatched = null;

        PowerEventListener.RunSystemEventsPeripheralResume(gate, () => order.Add("galleon"), () => order.Add("galleonDials"), () => order.Add("curve"), null, null, dispatch: work => dispatched = work, ibp: () => order.Add("ibp"));

        Assert.Equal(new[] { "curve", "ibp" }, order);
        dispatched!();
        Assert.Equal(new[] { "curve", "ibp", "galleon", "galleonDials" }, order);
    }
}
