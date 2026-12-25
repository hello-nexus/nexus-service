using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Platform.Linux;
using Nexus.Service.Platform.Linux.DBus;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>The tray icon follows org.kde.StatusNotifierWatcher, against a private fake bus and never the user's.</summary>
public class LinuxTrayWatcherTests
{
    private const string WatcherName = "org.kde.StatusNotifierWatcher";

    [LinuxOnlyFact]
    public async Task A_watcher_that_appears_after_the_tray_started_gets_the_icon_once()
    {
        using var bus = new FakeBus();
        using var dbus = new DBusConnection(bus.SocketPath);
        await dbus.StartAsync();
        using var host = new LinuxTrayHost(dbus, "http://localhost", () => { });

        await host.StartAsync();
        Assert.Equal(new[] { "refused" }, bus.Registrations);

        bus.SetWatcher(":1.50");
        await bus.WaitForRegistrationsAsync(2);
        await SettleAsync(dbus);

        Assert.Equal(new[] { "refused", $":1.50 {dbus.UniqueName}" }, bus.Registrations);
    }

    [LinuxOnlyFact]
    public async Task A_restarted_watcher_gets_the_icon_again()
    {
        using var bus = new FakeBus();
        bus.SetWatcher(":1.50");
        using var dbus = new DBusConnection(bus.SocketPath);
        await dbus.StartAsync();
        using var host = new LinuxTrayHost(dbus, "http://localhost", () => { });

        await host.StartAsync();
        bus.SetWatcher("");
        await SettleAsync(dbus);
        Assert.Single(bus.Registrations);

        // Same owner again: a GNOME extension that is toggled keeps its shell's connection.
        bus.SetWatcher(":1.50");
        await bus.WaitForRegistrationsAsync(2);
        // Handed over without a gap.
        bus.SetWatcher(":1.51");
        await bus.WaitForRegistrationsAsync(3);
        await SettleAsync(dbus);

        var name = dbus.UniqueName;
        Assert.Equal(new[] { $":1.50 {name}", $":1.50 {name}", $":1.51 {name}" }, bus.Registrations);
    }

    [LinuxOnlyFact]
    public Task A_watcher_that_appears_just_before_the_first_attempt_gets_the_icon_once()
        => AppearsDuringFirstAttemptAsync(attemptReachesIt: true);

    [LinuxOnlyFact]
    public Task A_watcher_that_appears_just_after_the_first_attempt_failed_gets_the_icon_once()
        => AppearsDuringFirstAttemptAsync(attemptReachesIt: false);

    private static async Task AppearsDuringFirstAttemptAsync(bool attemptReachesIt)
    {
        using var bus = new FakeBus();
        var raced = 0;
        bus.BeforeRegister = () =>
        {
            if (Interlocked.Exchange(ref raced, 1) != 0)
                return null;
            bus.SetWatcher(":1.50");
            return attemptReachesIt ? ":1.50" : "";
        };
        using var dbus = new DBusConnection(bus.SocketPath);
        await dbus.StartAsync();
        using var host = new LinuxTrayHost(dbus, "http://localhost", () => { });

        await host.StartAsync();
        await bus.WaitForRegistrationsAsync(attemptReachesIt ? 1 : 2);
        await SettleAsync(dbus);

        Assert.Equal(new[] { $":1.50 {dbus.UniqueName}" }, bus.Registrations.Where(r => r != "refused"));
    }

    [LinuxOnlyFact]
    public async Task A_disposed_host_does_not_register()
    {
        using var bus = new FakeBus();
        using var dbus = new DBusConnection(bus.SocketPath);
        await dbus.StartAsync();
        var host = new LinuxTrayHost(dbus, "http://localhost", () => { });
        await host.StartAsync();

        host.Dispose();
        bus.SetWatcher(":1.50");
        await SettleAsync(dbus);

        Assert.Equal(new[] { "refused" }, bus.Registrations);
    }

    [LinuxOnlyFact]
    public async Task A_host_disposed_while_it_starts_does_not_register()
    {
        using var bus = new FakeBus();
        bus.SetWatcher(":1.50");
        using var dbus = new DBusConnection(bus.SocketPath);
        await dbus.StartAsync();
        var host = new LinuxTrayHost(dbus, "http://localhost", () => { });
        bus.BeforeAddMatch = host.Dispose;

        await host.StartAsync();

        Assert.Empty(bus.Registrations);
    }

    [LinuxOnlyFact]
    public async Task A_host_rebuilt_after_a_reconnect_registers_under_the_new_name()
    {
        using var bus = new FakeBus();
        using var dbus = new DBusConnection(bus.SocketPath);
        await dbus.StartAsync();
        var oldName = dbus.UniqueName;
        var first = new LinuxTrayHost(dbus, "http://localhost", () => { });
        await first.StartAsync();

        bus.DropConnection();
        await WaitUntilAsync(() => !dbus.Connected);
        await dbus.StartAsync();
        first.Dispose();
        using var second = new LinuxTrayHost(dbus, "http://localhost", () => { });
        await second.StartAsync();
        bus.SetWatcher(":1.50");
        await bus.WaitForRegistrationsAsync(3);
        await SettleAsync(dbus);

        Assert.NotEqual(oldName, dbus.UniqueName);
        Assert.Equal(new[] { "refused", "refused", $":1.50 {dbus.UniqueName}" }, bus.Registrations);
    }

    [LinuxOnlyFact]
    public async Task Watcher_changes_do_not_use_up_a_one_shot_wait_for_another_name()
    {
        // KWin placement waits for NameOwnerChanged on the same shared connection.
        using var bus = new FakeBus();
        using var dbus = new DBusConnection(bus.SocketPath);
        await dbus.StartAsync();
        using var host = new LinuxTrayHost(dbus, "http://localhost", () => { });
        await host.StartAsync();
        var other = dbus.WaitForSignalAsync("/org/freedesktop/DBus", "NameOwnerChanged", 10_000);

        bus.SetWatcher(":1.50");
        await bus.WaitForRegistrationsAsync(2);
        Assert.False(other.IsCompleted);

        bus.EmitNameOwnerChanged("org.kde.KWin", "", ":1.60");
        Assert.Equal("org.kde.KWin", new DBusReader((await other).Body).ReadString());
    }

    // Everything the bus sent so far has been read, and what the host started because of it had time to arrive.
    private static async Task SettleAsync(DBusConnection dbus)
    {
        await dbus.RequestNameAsync("org.nexus.Test");
        await Task.Delay(200);
        await dbus.RequestNameAsync("org.nexus.Test");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "timed out");
            await Task.Delay(10);
        }
    }

    /// <summary>Just enough of a message bus for one client: auth, Hello, RequestName, AddMatch and a watcher name.</summary>
    private sealed class FakeBus : IDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly object _sendLock = new();
        private readonly ConcurrentQueue<string> _registrations = new();
        private NetworkStream? _client;
        private string _clientName = "";
        private volatile bool _watchesWatcher;
        private volatile string _watcher = "";
        private int _clients;
        private int _serial;

        public FakeBus()
        {
            _listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            _listener.Listen();
            _ = Task.Run(AcceptAsync);
        }

        public string SocketPath { get; } = Path.Combine(Path.GetTempPath(), $"nxbus-{Guid.NewGuid():N}");

        /// <summary>"watcher client" per accepted RegisterStatusNotifierItem, "refused" for one no watcher answered.</summary>
        public string[] Registrations => _registrations.ToArray();

        /// <summary>Runs as a registration arrives; returns the watcher that gets it ("" for none), or null for the current one.</summary>
        public Func<string?>? BeforeRegister { get; set; }

        public Action? BeforeAddMatch { get; set; }

        public Task WaitForRegistrationsAsync(int count) => WaitUntilAsync(() => _registrations.Count >= count);

        public void SetWatcher(string owner)
        {
            var old = _watcher;
            _watcher = owner;
            if (_watchesWatcher)
                EmitNameOwnerChanged(WatcherName, old, owner);
        }

        public void EmitNameOwnerChanged(string name, string oldOwner, string newOwner)
        {
            var w = new DBusWriter();
            w.WriteString(name);
            w.WriteString(oldOwner);
            w.WriteString(newOwner);
            Send(new DBusMessage
            {
                Type = DBusMessageType.Signal,
                Path = "/org/freedesktop/DBus",
                Interface = "org.freedesktop.DBus",
                Member = "NameOwnerChanged",
                Signature = "sss",
                Body = w.ToArray(),
            });
        }

        public void DropConnection() => _client?.Socket.Shutdown(SocketShutdown.Both);

        public void Dispose()
        {
            _listener.Dispose();
            _client?.Dispose();
            File.Delete(SocketPath);
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var stream = new NetworkStream(await _listener.AcceptAsync(), ownsSocket: true);
                    // Match rules belong to the connection that added them.
                    _watchesWatcher = false;
                    _clientName = $":1.{100 + ++_clients}";
                    _client = stream;
                    await ServeAsync(stream);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
            }
        }

        private async Task ServeAsync(NetworkStream stream)
        {
            await ReadLineAsync(stream);
            await stream.WriteAsync("OK 0123456789abcdef0123456789abcdef\r\n"u8.ToArray());
            await ReadLineAsync(stream);
            while (await DBusMessage.ReadAsync(stream, CancellationToken.None) is { } msg)
            {
                switch (msg.Member)
                {
                    case "Hello":
                        Reply(msg, "s", w => w.WriteString(_clientName));
                        break;
                    case "RequestName":
                        Reply(msg, "u", w => w.WriteUInt32(1));
                        break;
                    case "AddMatch":
                        BeforeAddMatch?.Invoke();
                        var rule = new DBusReader(msg.Body).ReadString();
                        if (rule.Contains("member='NameOwnerChanged'") && rule.Contains($"arg0='{WatcherName}'"))
                            _watchesWatcher = true;
                        Reply(msg, "", null);
                        break;
                    case "RegisterStatusNotifierItem":
                        var watcher = BeforeRegister?.Invoke() ?? _watcher;
                        _registrations.Enqueue(watcher.Length > 0 ? $"{watcher} {new DBusReader(msg.Body).ReadString()}" : "refused");
                        if (watcher.Length > 0)
                            Reply(msg, "", null);
                        else
                            Reply(msg, "s", w => w.WriteString("no such name"), "org.freedesktop.DBus.Error.ServiceUnknown");
                        break;
                }
            }
        }

        private static async Task ReadLineAsync(NetworkStream stream)
        {
            var b = new byte[1];
            while (await stream.ReadAsync(b) == 1 && b[0] != '\n')
            {
            }
        }

        private void Reply(DBusMessage call, string signature, Action<DBusWriter>? body, string? error = null)
        {
            var w = new DBusWriter();
            body?.Invoke(w);
            Send(new DBusMessage
            {
                Type = error is null ? DBusMessageType.MethodReturn : DBusMessageType.Error,
                ReplySerial = call.Serial,
                ErrorName = error,
                Signature = signature,
                Body = w.ToArray(),
            });
        }

        private void Send(DBusMessage msg)
        {
            msg.Sender = "org.freedesktop.DBus";
            msg.Serial = (uint)Interlocked.Increment(ref _serial);
            lock (_sendLock)
            {
                _client!.Write(msg.Encode());
            }
        }
    }
}
