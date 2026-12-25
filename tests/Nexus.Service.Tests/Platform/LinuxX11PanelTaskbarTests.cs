using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Nexus.Service.Platform.Linux;
using Xunit;

namespace Nexus.Service.Tests.Platform;

public class LinuxX11PanelTaskbarTests
{
    // Kiosk 100 runs a sandboxed browser: 100 > 200 > 300. 900 is the user's own browser.
    private static readonly Dictionary<int, int> Parents = new() { [300] = 200, [200] = 100, [100] = 50, [50] = 1, [900] = 1 };

    private static nint? Find(params (nint Window, int Pid)[] windows)
        => LinuxX11PanelTaskbar.FindKiosk(
            windows.Select(w => w.Window).ToList(),
            w => windows.First(x => x.Window == w).Pid,
            100,
            pid => Parents.TryGetValue(pid, out var parent) ? parent : null);

    [Fact]
    public void FindKiosk_TakesTheOldestWindowOfTheKioskProcessTree()
    {
        Assert.Equal(2, Find((1, 900), (2, 100), (3, 100)));
        Assert.Equal(2, Find((1, 900), (2, 300)));
    }

    [Fact]
    public void FindKiosk_LeavesWindowsOfOtherProcessesAlone()
    {
        Assert.Null(Find());
        // 0 is a window whose process the X server does not know; 50 is the kiosk's own parent.
        Assert.Null(Find((1, 900), (2, 0), (3, 50)));
    }

    // Offsets of XClientMessageEvent in a 64-bit Xlib; XSendEvent reads a whole 192-byte XEvent.
    [Fact]
    public void AddStates_HasTheLayoutXlibReads()
    {
        if (!Environment.Is64BitProcess)
            return;
        Assert.Equal(192, Marshal.SizeOf<LinuxX11PanelTaskbar.ClientMessage>());
        var buffer = Marshal.AllocHGlobal(192);
        try
        {
            Marshal.StructureToPtr(LinuxX11PanelTaskbar.AddStates(0x3400001, 11, 12, 13), buffer, false);

            Assert.Equal(33, Marshal.ReadInt32(buffer, 0));
            Assert.Equal(0x3400001, Marshal.ReadInt64(buffer, 32));
            Assert.Equal(11, Marshal.ReadInt64(buffer, 40));
            Assert.Equal(32, Marshal.ReadInt32(buffer, 48));
            Assert.Equal(new long[] { 1, 12, 13, 1, 0 }, Enumerable.Range(0, 5).Select(i => Marshal.ReadInt64(buffer, 56 + i * 8)));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Theory]
    [InlineData(null, ":0", null, true)]
    [InlineData(null, null, ":0", true)]
    [InlineData("wayland-0", null, ":0", false)]
    [InlineData("wayland-0", ":0", null, false)]
    [InlineData(null, null, null, false)]
    [InlineData("", "", "", false)]
    public void IsX11_NeedsADisplayAndNoWaylandSession(string? wayland, string? session, string? display, bool expected)
        => Assert.Equal(expected, LinuxX11PanelTaskbar.IsX11(wayland, session, display));

    [Fact]
    public void Arguments_AreWhatTheOneShotParses()
        => Assert.Equal(new[] { LinuxX11PanelTaskbar.Flag, "1234" }, LinuxX11PanelTaskbar.Arguments(1234));

    [Fact]
    public void HasBoth_NeedsBothStates()
    {
        Assert.True(LinuxX11PanelTaskbar.HasBoth([7, 12, 13], 12, 13));
        Assert.False(LinuxX11PanelTaskbar.HasBoth([12], 12, 13));
        Assert.False(LinuxX11PanelTaskbar.HasBoth([13], 12, 13));
        Assert.False(LinuxX11PanelTaskbar.HasBoth([], 12, 13));
    }

    [Fact]
    public void Launch_RelaysStderrOnly()
    {
        if (OperatingSystem.IsWindows())
            return;
        var lines = new BlockingCollection<string>();
        var psi = new ProcessStartInfo("sh") { ArgumentList = { "-c", "echo boot; head -c 200000 /dev/zero; echo done >&2" } };

        // More on stdout than a pipe holds, so it has to be drained.
        using var handle = LinuxX11PanelTaskbar.Launch(psi, lines.Add);

        Assert.True(lines.TryTake(out var line, TimeSpan.FromSeconds(10)));
        Assert.Equal("done", line);
    }

    [Fact]
    public void Launch_DisposeEndsTheProcess()
    {
        if (OperatingSystem.IsWindows())
            return;
        var lines = new BlockingCollection<string>();
        var psi = new ProcessStartInfo("sh") { ArgumentList = { "-c", "echo $$ >&2; exec sleep 60" } };
        using var handle = LinuxX11PanelTaskbar.Launch(psi, lines.Add);
        Assert.True(lines.TryTake(out var pid, TimeSpan.FromSeconds(10)));

        handle!.Dispose();

        Assert.True(SpinWait.SpinUntil(() => !Alive(int.Parse(pid)), TimeSpan.FromSeconds(10)));
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var probe = Process.GetProcessById(pid);
            return !probe.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
