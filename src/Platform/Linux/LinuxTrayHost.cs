using System;
using System.Threading.Tasks;
using Nexus.Service.Localization;
using Nexus.Service.Platform.Linux.DBus;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// KDE/Plasma system tray icon via D-Bus StatusNotifierItem + com.canonical.dbusmenu.
/// Consumes the shared <see cref="DBusConnection"/>. Menu items spawn xdg-open /
/// Firefox Flatpak to open the dashboard.
/// </summary>
public sealed class LinuxTrayHost : IDisposable
{
    private readonly DBusConnection _dbus;
    private readonly string _url;
    private readonly Action _onQuit;
    private readonly int _pid = Environment.ProcessId;
    // dbusmenu layout revision: hosts cache the layout until this moves and a LayoutUpdated signal arrives.
    private uint _layoutRevision = 1;

    private const string Watcher = "org.kde.StatusNotifierWatcher";
    private readonly object _watcherLock = new();
    private bool _registering = true;
    private bool _disposed;
    private string? _nextOwner;

    private const int MenuRoot = 0;
    private const int MenuOpenDashboard = 1;
    private const int MenuSettings = 2;
    private const int MenuDevices = 3;
    private const int MenuSeparator = 4;
    private const int MenuQuit = 5;

    public LinuxTrayHost(DBusConnection dbus, string url, Action onQuit)
    {
        _dbus = dbus;
        _url = url;
        _onQuit = onQuit;
    }

    public async Task StartAsync()
    {
        _dbus.RegisterHandler("/StatusNotifierItem", HandleSni);
        _dbus.RegisterHandler("/MenuBar", HandleMenu);

        var sniName = $"org.kde.StatusNotifierItem-{_pid}-1";
        _ = await _dbus.RequestNameAsync(sniName);

        lock (_watcherLock)
        {
            if (_disposed) return;
            _dbus.SetOwnerListener(Watcher, WatcherChanged);
        }
        try
        {
            await _dbus.AddMatchAsync($"type='signal',sender='org.freedesktop.DBus',interface='org.freedesktop.DBus',member='NameOwnerChanged',arg0='{Watcher}'");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tray] watcher subscription failed: {ex.Message}");
        }
        await RegisterAsync();
    }

    private void WatcherChanged(string owner)
    {
        lock (_watcherLock)
        {
            if (_disposed) return;
            _nextOwner = owner;
            if (_registering || owner.Length == 0) return;
            _registering = true;
        }
        _ = Task.Run(RegisterAsync);
    }

    private async Task RegisterAsync()
    {
        while (true)
        {
            string? registered = null;
            try
            {
                Task<DBusMessage> call;
                lock (_watcherLock)
                {
                    if (_disposed) return;
                    _nextOwner = null;
                    call = _dbus.CallAsync(Watcher, "/StatusNotifierWatcher", Watcher, "RegisterStatusNotifierItem", "s",
                        w => w.WriteString(_dbus.UniqueName));
                }
                registered = (await call).Sender;
                Console.Error.WriteLine($"[tray] SNI registered at {_dbus.UniqueName}/StatusNotifierItem");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[tray] watcher registration failed: {ex.Message}");
            }
            lock (_watcherLock)
            {
                // The watcher can change while a registration is in flight, or start because of that very call.
                if (string.IsNullOrEmpty(_nextOwner) || registered == _nextOwner)
                {
                    _registering = false;
                    return;
                }
            }
        }
    }

    /// <summary>The UI language changed: bump the layout revision and tell the host to fetch the menu again.</summary>
    public void NotifyLanguageChanged()
    {
        var revision = System.Threading.Interlocked.Increment(ref _layoutRevision);
        try
        {
            var msg = new DBusMessage
            {
                Type = DBusMessageType.Signal,
                Flags = 1,
                Serial = _dbus.NextSerial(),
                Path = "/MenuBar",
                Interface = "com.canonical.dbusmenu",
                Member = "LayoutUpdated",
                Signature = "ui",
            };
            var w = new DBusWriter();
            w.WriteUInt32(revision);
            w.WriteInt32(MenuRoot);
            msg.Body = w.ToArray();
            _dbus.SendMessage(msg);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tray] layout update signal failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_watcherLock)
        {
            if (_disposed) return;
            _disposed = true;
            _dbus.SetOwnerListener(Watcher, null);
        }
        _dbus.UnregisterHandler("/StatusNotifierItem");
        _dbus.UnregisterHandler("/MenuBar");
    }

    private DBusMessage? HandleSni(DBusMessage msg)
    {
        var iface = msg.Interface ?? "";
        var member = msg.Member ?? "";

        if (iface == "org.freedesktop.DBus.Introspectable" && member == "Introspect")
        {
            return _dbus.MakeReply(msg, "s", w => w.WriteString(SniIntrospection));
        }

        if (iface == "org.freedesktop.DBus.Properties")
        {
            return HandleSniProperties(msg, member);
        }

        if (iface == "org.kde.StatusNotifierItem")
        {
            switch (member)
            {
                case "Activate":
                case "SecondaryActivate":
                    OpenUrl(_url);
                    return _dbus.MakeReply(msg, "", null);
                case "Scroll":
                case "ContextMenu":
                case "ProvideXdgActivationToken":
                    return _dbus.MakeReply(msg, "", null);
            }
        }

        return _dbus.MakeErrorReply(msg, "org.freedesktop.DBus.Error.UnknownMethod",
            $"{iface}.{member}");
    }

    private DBusMessage HandleSniProperties(DBusMessage msg, string member)
    {
        if (member == "GetAll")
        {
            return _dbus.MakeReply(msg, "a{sv}", w =>
            {
                w.OpenArray(alignment: 8);
                WriteSniProperties(w);
                w.CloseArray();
            });
        }
        if (member == "Get")
        {
            var r = new DBusReader(msg.Body);
            _ = r.ReadString();
            var prop = r.ReadString();
            return _dbus.MakeReply(msg, "v", w => WriteSniProperty(w, prop));
        }
        return _dbus.MakeErrorReply(msg, "org.freedesktop.DBus.Error.UnknownMethod", member);
    }

    private void WriteSniProperties(DBusWriter w)
    {
        WriteDictEntry(w, "Category", "s", ww => ww.WriteString("ApplicationStatus"));
        WriteDictEntry(w, "Id", "s", ww => ww.WriteString("nexus-service"));
        WriteDictEntry(w, "Title", "s", ww => ww.WriteString("Nexus"));
        WriteDictEntry(w, "Status", "s", ww => ww.WriteString("Active"));
        WriteDictEntry(w, "IconName", "s", ww => ww.WriteString("nexus"));
        WriteDictEntry(w, "ItemIsMenu", "b", ww => ww.WriteBool(false));
        WriteDictEntry(w, "Menu", "o", ww => ww.WriteObjectPath("/MenuBar"));
        WriteDictEntry(w, "IconThemePath", "s", ww => ww.WriteString(""));
        WriteDictEntry(w, "AttentionIconName", "s", ww => ww.WriteString(""));
        WriteDictEntry(w, "OverlayIconName", "s", ww => ww.WriteString(""));
    }

    private static void WriteSniProperty(DBusWriter w, string prop)
    {
        switch (prop)
        {
            case "Category":
                w.WriteVariant("s", ww => ww.WriteString("ApplicationStatus"));
                return;
            case "Id":
                w.WriteVariant("s", ww => ww.WriteString("nexus-service"));
                return;
            case "Title":
                w.WriteVariant("s", ww => ww.WriteString("Nexus"));
                return;
            case "Status":
                w.WriteVariant("s", ww => ww.WriteString("Active"));
                return;
            case "IconName":
                w.WriteVariant("s", ww => ww.WriteString("nexus"));
                return;
            case "ItemIsMenu":
                w.WriteVariant("b", ww => ww.WriteBool(false));
                return;
            case "Menu":
                w.WriteVariant("o", ww => ww.WriteObjectPath("/MenuBar"));
                return;
        }
        w.WriteVariant("s", ww => ww.WriteString(""));
    }

    private DBusMessage? HandleMenu(DBusMessage msg)
    {
        var iface = msg.Interface ?? "";
        var member = msg.Member ?? "";

        if (iface == "org.freedesktop.DBus.Introspectable" && member == "Introspect")
        {
            return _dbus.MakeReply(msg, "s", w => w.WriteString(MenuIntrospection));
        }

        if (iface == "org.freedesktop.DBus.Properties" && member == "GetAll")
        {
            return _dbus.MakeReply(msg, "a{sv}", w =>
            {
                w.OpenArray(alignment: 8);
                WriteDictEntry(w, "Version", "u", ww => ww.WriteUInt32(3u));
                WriteDictEntry(w, "Status", "s", ww => ww.WriteString("normal"));
                WriteDictEntry(w, "TextDirection", "s", ww => ww.WriteString("ltr"));
                w.CloseArray();
            });
        }

        if (iface == "com.canonical.dbusmenu")
        {
            switch (member)
            {
                case "GetLayout":
                    return _dbus.MakeReply(msg, "u(ia{sv}av)", w =>
                    {
                        w.WriteUInt32(System.Threading.Volatile.Read(ref _layoutRevision));
                        w.AlignTo(8);
                        w.WriteInt32(MenuRoot);
                        w.OpenArray(alignment: 8);
                        WriteDictEntry(w, "children-display", "s", ww => ww.WriteString("submenu"));
                        w.CloseArray();
                        w.OpenArray(alignment: 1);
                        WriteMenuItemVariant(w, MenuOpenDashboard, ServiceText.Get("tray.openDashboard"), false);
                        WriteMenuItemVariant(w, MenuSettings, ServiceText.Get("tray.settings"), false);
                        WriteMenuItemVariant(w, MenuDevices, ServiceText.Get("tray.devices"), false);
                        WriteMenuItemVariant(w, MenuSeparator, "", true);
                        WriteMenuItemVariant(w, MenuQuit, ServiceText.Get("tray.quit"), false);
                        w.CloseArray();
                    });
                case "GetGroupProperties":
                    return _dbus.MakeReply(msg, "a(ia{sv})", w =>
                    {
                        w.OpenArray(alignment: 8);
                        WriteMenuItemStruct(w, MenuOpenDashboard, ServiceText.Get("tray.openDashboard"), false);
                        WriteMenuItemStruct(w, MenuSettings, ServiceText.Get("tray.settings"), false);
                        WriteMenuItemStruct(w, MenuDevices, ServiceText.Get("tray.devices"), false);
                        WriteMenuItemStruct(w, MenuSeparator, "", true);
                        WriteMenuItemStruct(w, MenuQuit, ServiceText.Get("tray.quit"), false);
                        w.CloseArray();
                    });
                case "AboutToShow":
                    return _dbus.MakeReply(msg, "b", w => w.WriteBool(false));
                case "Event":
                    HandleMenuEvent(msg);
                    return _dbus.MakeReply(msg, "", null);
                case "EventGroup":
                    HandleMenuEventGroup(msg);
                    return _dbus.MakeReply(msg, "ai", w => { w.OpenArray(alignment: 4); w.CloseArray(); });
            }
        }

        return _dbus.MakeErrorReply(msg, "org.freedesktop.DBus.Error.UnknownMethod", $"{iface}.{member}");
    }

    private void HandleMenuEvent(DBusMessage msg)
    {
        try
        {
            var r = new DBusReader(msg.Body);
            var id = r.ReadInt32();
            var eventId = r.ReadString();
            if (eventId == "clicked")
            {
                DispatchMenuAction(id);
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"[tray] menu event: {ex.Message}"); }
    }

    private void HandleMenuEventGroup(DBusMessage msg)
    {
        try
        {
            var r = new DBusReader(msg.Body);
            var len = (int)r.ReadUInt32();
            var end = r.Position + len;
            while (r.Position < end)
            {
                r.AlignTo(8);
                if (r.Position >= end)
                    break;
                var id = r.ReadInt32();
                var eventId = r.ReadString();
                r.SkipVariant();
                _ = r.ReadUInt32();
                if (eventId == "clicked")
                {
                    DispatchMenuAction(id);
                }
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"[tray] menu eventgroup: {ex.Message}"); }
    }

    private void DispatchMenuAction(int id)
    {
        switch (id)
        {
            case MenuOpenDashboard:
                OpenUrl(_url);
                break;
            // The SPA router parses location.pathname; a hash route lands on the dashboard.
            case MenuSettings:
                OpenUrl($"{_url}/system/settings");
                break;
            case MenuDevices:
                OpenUrl($"{_url}/system/hardware");
                break;
            case MenuQuit:
                _onQuit();
                break;
        }
    }

    private static void WriteMenuItemVariant(DBusWriter w, int id, string label, bool separator)
    {
        w.WriteVariant("(ia{sv}av)", ww =>
        {
            ww.AlignTo(8);
            ww.WriteInt32(id);
            ww.OpenArray(alignment: 8);
            if (separator)
            {
                WriteDictEntry(ww, "type", "s", x => x.WriteString("separator"));
            }
            else
            {
                WriteDictEntry(ww, "label", "s", x => x.WriteString(label));
                WriteDictEntry(ww, "enabled", "b", x => x.WriteBool(true));
                WriteDictEntry(ww, "visible", "b", x => x.WriteBool(true));
            }
            ww.CloseArray();
            ww.OpenArray(alignment: 1);
            ww.CloseArray();
        });
    }

    private static void WriteMenuItemStruct(DBusWriter w, int id, string label, bool separator)
    {
        w.AlignTo(8);
        w.WriteInt32(id);
        w.OpenArray(alignment: 8);
        if (separator)
        {
            WriteDictEntry(w, "type", "s", x => x.WriteString("separator"));
        }
        else
        {
            WriteDictEntry(w, "label", "s", x => x.WriteString(label));
            WriteDictEntry(w, "enabled", "b", x => x.WriteBool(true));
            WriteDictEntry(w, "visible", "b", x => x.WriteBool(true));
        }
        w.CloseArray();
    }

    private static void WriteDictEntry(DBusWriter w, string key, string valueSignature, Action<DBusWriter> writeValue)
    {
        w.AlignTo(8);
        w.WriteString(key);
        w.WriteVariant(valueSignature, writeValue);
    }

    private static void OpenUrl(string url) => LinuxBrowsers.OpenUrl(url);

    private const string SniIntrospection = @"<!DOCTYPE node PUBLIC ""-//freedesktop//DTD D-BUS Object Introspection 1.0//EN""
 ""http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd"">
<node>
  <interface name=""org.kde.StatusNotifierItem"">
    <method name=""Activate""><arg type=""i""/><arg type=""i""/></method>
    <method name=""SecondaryActivate""><arg type=""i""/><arg type=""i""/></method>
    <method name=""Scroll""><arg type=""i""/><arg type=""s""/></method>
    <method name=""ContextMenu""><arg type=""i""/><arg type=""i""/></method>
  </interface>
  <interface name=""org.freedesktop.DBus.Properties"">
    <method name=""Get""><arg type=""s"" direction=""in""/><arg type=""s"" direction=""in""/><arg type=""v"" direction=""out""/></method>
    <method name=""GetAll""><arg type=""s"" direction=""in""/><arg type=""a{sv}"" direction=""out""/></method>
  </interface>
</node>";

    private const string MenuIntrospection = @"<!DOCTYPE node PUBLIC ""-//freedesktop//DTD D-BUS Object Introspection 1.0//EN""
 ""http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd"">
<node>
  <interface name=""com.canonical.dbusmenu"">
    <method name=""GetLayout""><arg type=""i"" direction=""in""/><arg type=""i"" direction=""in""/><arg type=""as"" direction=""in""/><arg type=""u"" direction=""out""/><arg type=""(ia{sv}av)"" direction=""out""/></method>
    <method name=""Event""><arg type=""i"" direction=""in""/><arg type=""s"" direction=""in""/><arg type=""v"" direction=""in""/><arg type=""u"" direction=""in""/></method>
    <method name=""AboutToShow""><arg type=""i"" direction=""in""/><arg type=""b"" direction=""out""/></method>
  </interface>
</node>";
}
