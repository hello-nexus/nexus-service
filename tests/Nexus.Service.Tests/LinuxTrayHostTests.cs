using System.Net.Sockets;
using Nexus.Service.Platform.Linux;
using Nexus.Service.Platform.Linux.DBus;

namespace Nexus.Service.Tests;

[CollectionDefinition("Private session bus", DisableParallelization = true)]
public sealed class PrivateBusCollection { }

[Collection("Private session bus")]
public class LinuxTrayHostTests
{
    private const string Bus = "org.freedesktop.DBus";
    private const string BusPath = "/org/freedesktop/DBus";
    private const string Watcher = "org.kde.StatusNotifierWatcher";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_tray_registers_when_a_watcher_appears_or_replaces_one_during_startup(bool replacing)
    {
        if (OperatingSystem.IsWindows()) return;
        using var peer = new PrivateBus();
        using var bus = new DBusConnection();
        await peer.ConnectAsync(bus);
        using var tray = new LinuxTrayHost(bus, "", () => { });
        var starting = tray.StartAsync();
        await peer.ReplyAsync(await peer.NextAsync("RequestName"), "u", w => w.WriteUInt32(1));
        var match = await peer.NextAsync("AddMatch");
        Assert.Contains($"arg0='{Watcher}'", new DBusReader(match.Body).ReadString());
        await peer.ReplyAsync(match);
        var initial = await peer.NextAsync("RegisterStatusNotifierItem");
        Assert.Equal(bus.UniqueName, new DBusReader(initial.Body).ReadString());

        if (replacing)
        {
            await peer.OwnerAsync(Watcher, ":1.2", ":1.3");
            await peer.ReplyAsync(initial, sender: ":1.2");
        }
        else
        {
            await peer.ReplyAsync(initial, error: "org.freedesktop.DBus.Error.ServiceUnknown");
            await starting;
            await peer.OwnerAsync(Watcher, "", ":1.3");
        }
        var late = await peer.NextAsync("RegisterStatusNotifierItem");
        Assert.Equal(Watcher, late.Destination);
        await peer.ReplyAsync(late, sender: ":1.3");
        await starting;

        var kwin = bus.WaitForSignalAsync(BusPath, "NameOwnerChanged");
        await peer.OwnerAsync(Watcher, "", ":1.9", sender: ":1.9");
        await peer.OwnerAsync(Watcher, ":1.3", "");
        await peer.OwnerAsync(Watcher, "", ":1.4");
        await peer.OwnerAsync("org.kde.KWin", "", ":1.5");
        var signal = await kwin.WaitAsync(peer.Token);
        Assert.Equal("org.kde.KWin", new DBusReader(signal.Body).ReadString());
        await peer.ReplyAsync(await peer.NextAsync("RegisterStatusNotifierItem"), sender: ":1.4");

        tray.Dispose();
        var unhandled = bus.WaitForSignalAsync(BusPath, "NameOwnerChanged");
        await peer.OwnerAsync(Watcher, ":1.4", ":1.6");
        Assert.Equal(Watcher, new DBusReader((await unhandled.WaitAsync(peer.Token)).Body).ReadString());
    }

    [Fact]
    public async Task A_rejected_match_still_allows_the_initial_registration()
    {
        if (OperatingSystem.IsWindows()) return;
        using var peer = new PrivateBus();
        using var bus = new DBusConnection();
        await peer.ConnectAsync(bus);
        using var tray = new LinuxTrayHost(bus, "", () => { });
        var starting = tray.StartAsync();
        await peer.ReplyAsync(await peer.NextAsync("RequestName"), "u", w => w.WriteUInt32(1));
        await peer.ReplyAsync(await peer.NextAsync("AddMatch"), error: "org.freedesktop.DBus.Error.AccessDenied");
        await peer.ReplyAsync(await peer.NextAsync("RegisterStatusNotifierItem"), sender: ":1.2");
        await starting;
    }

    private sealed class PrivateBus : IDisposable
    {
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(10));
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private NetworkStream _stream = null!;
        private uint _serial;
        public CancellationToken Token => _stop.Token;

        public async Task ConnectAsync(DBusConnection bus)
        {
            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            _listener.Bind(new UnixDomainSocketEndPoint(path));
            _listener.Listen(1);
            var old = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
            Task connect;
            try
            {
                Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", $"unix:path={path}");
                connect = bus.StartAsync();
            }
            finally { Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", old); }
            _stream = new NetworkStream(await _listener.AcceptAsync(Token), ownsSocket: true);
            await ReadLineAsync();
            await _stream.WriteAsync("OK 0123456789abcdef0123456789abcdef\r\n"u8.ToArray(), Token);
            await ReadLineAsync();
            await ReplyAsync(await NextAsync("Hello"), "s", w => w.WriteString(":1.1"));
            await connect;
        }

        private async Task ReadLineAsync()
        {
            var b = new byte[1];
            do { await _stream.ReadExactlyAsync(b, Token); } while (b[0] != '\n');
        }

        public async Task<DBusMessage> NextAsync(string member)
        {
            var msg = await DBusMessage.ReadAsync(_stream, Token);
            Assert.NotNull(msg);
            Assert.Equal(member, msg.Member);
            return msg;
        }

        public ValueTask ReplyAsync(DBusMessage call, string signature = "", Action<DBusWriter>? body = null,
            string sender = Bus, string? error = null)
        {
            var w = new DBusWriter();
            body?.Invoke(w);
            return _stream.WriteAsync(new DBusMessage
            {
                Type = error is null ? DBusMessageType.MethodReturn : DBusMessageType.Error,
                Serial = ++_serial, ReplySerial = call.Serial, Sender = sender,
                ErrorName = error, Signature = signature, Body = w.ToArray(),
            }.Encode(), Token);
        }

        public ValueTask OwnerAsync(string name, string previous, string owner, string sender = Bus)
        {
            var w = new DBusWriter();
            w.WriteString(name);
            w.WriteString(previous);
            w.WriteString(owner);
            return _stream.WriteAsync(new DBusMessage
            {
                Type = DBusMessageType.Signal, Serial = ++_serial, Sender = sender,
                Interface = Bus, Path = BusPath, Member = "NameOwnerChanged", Signature = "sss", Body = w.ToArray(),
            }.Encode(), Token);
        }

        public void Dispose()
        {
            _stream?.Dispose();
            _listener.Dispose();
            _stop.Dispose();
        }
    }
}
