using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Displays;
using Nexus.Service.Platform.Displays;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// The touch-mapping guard's X11 backend, through <c>xinput</c>. X11 spreads a
/// touchscreen over the whole desktop until its transformation matrix targets one
/// output, and an attached touchscreen drags the desktop cursor to every touch.
/// So while a Chromium Y70 kiosk is up the digitizer is also floated: it then
/// moves no cursor, and Chromium still reads its touches. A second master pointer
/// is not an option, it draws its own cursor and adds a second keyboard focus.
/// </summary>
internal sealed class LinuxX11TouchMap : ITouchMapSnapshotSource, IDigimonRegistryWriter
{
    /// <summary>Runs a tool in the user's X session; null when it is missing, failed or timed out.</summary>
    internal delegate string? ToolRunner(string file, params string[] args);

    internal readonly record struct ListedDevice(int Id, string Name, bool Floating);

    private const string CorePointer = "Virtual core pointer";
    private const string PathPrefix = "X11#";
    private const double MatrixTolerance = 0.001;

    private readonly Func<string> _y70DisplayId;
    private readonly Func<IReadOnlyList<LinuxInputDevices.TouchNode>> _y70Nodes;
    private readonly Func<bool> _isX11;
    private readonly ToolRunner _run;
    // Orders a repair in flight against the kiosk closing, so a late write never re-floats a released device.
    private readonly object _gate = new();
    private bool _float;
    private bool _noXinputLogged;

    public LinuxX11TouchMap(DisplayTopologyService topology)
        : this(topology.Y70DisplayId, () => LinuxInputDevices.ReadY70TouchNodes(), () => LinuxX11Outputs.IsX11Session, LinuxX11Outputs.Run)
    {
    }

    internal LinuxX11TouchMap(
        Func<string> y70DisplayId, Func<IReadOnlyList<LinuxInputDevices.TouchNode>> y70Nodes, Func<bool> isX11, ToolRunner run)
    {
        _y70DisplayId = y70DisplayId;
        _y70Nodes = y70Nodes;
        _isX11 = isX11;
        _run = run;
    }

    public Task<TouchMapSnapshot?> GetSnapshotAsync(CancellationToken ct = default) => Task.FromResult(GetSnapshot());

    private TouchMapSnapshot? GetSnapshot()
    {
        if (!_isX11())
            return null;
        if (_run("xinput", "list", "--short") is not { } list)
        {
            if (!_noXinputLogged)
            {
                _noXinputLogged = true;
                Console.Error.WriteLine("[touch-map] xinput is not available; install it to map the Y70 touchscreen on X11");
            }
            return null;
        }
        if (_run("xrandr", "--query") is not { } query)
            return null;

        var snapshot = new TouchMapSnapshot();
        var displayId = _y70DisplayId();
        double[]? expected = null;
        if (displayId.Length > 0 && FindPanel(query, displayId) is { } panel)
        {
            expected = ExpectedMatrix(query, panel);
            snapshot.Displays.Add(new TouchMapDisplayInfo { Id = displayId, MonitorInterfacePath = displayId });
        }

        bool wantFloat;
        lock (_gate)
            wantFloat = _float;
        foreach (var (device, node, matrix) in Y70Devices(list))
        {
            var mapped = expected is not null && Matches(matrix, expected) && (device.Floating || !wantFloat);
            snapshot.Digitizers.Add(new TouchMapDigitizerInfo
            {
                InterfacePath = $"{PathPrefix}VID_{node.VendorId:X4}&PID_{node.ProductId:X4}#{device.Id.ToString(CultureInfo.InvariantCulture)}",
                ProductString = device.Name,
                AssociatedDisplayId = mapped ? displayId : "",
                IsUsbAttached = true,
                UsbDeviceInstanceId = node.UsbDevice,
            });
        }
        return snapshot;
    }

    /// <summary>Maps one digitizer to the Y70 output. The guard's paths are the ones <see cref="GetSnapshotAsync"/> reported.</summary>
    public void Write(string digitizerInterfacePath, string monitorInterfacePath)
    {
        var id = digitizerInterfacePath[(digitizerInterfacePath.LastIndexOf('#') + 1)..];
        if (_run("xrandr", "--query") is not { } query || FindPanel(query, monitorInterfacePath) is not { } panel)
            return;
        lock (_gate)
        {
            _run("xinput", "map-to-output", id, panel.Name);
            if (_float)
                _run("xinput", "float", id);
        }
    }

    /// <summary>A Y70 kiosk is starting. Only Chromium is known to read a floating touchscreen; any other browser gets the mapping alone.</summary>
    internal void KioskStarting(bool chromium)
    {
        lock (_gate)
            _float = chromium;
    }

    /// <summary>The kiosk is gone: hand the digitizer back to the desktop, or it stays dead for every other window.</summary>
    internal void KioskStopped()
    {
        lock (_gate)
        {
            if (!_float)
                return;
            _float = false;
            if (!_isX11() || _run("xinput", "list", "--short") is not { } list)
                return;
            foreach (var (device, _, _) in Y70Devices(list))
            {
                if (device.Floating)
                    _run("xinput", "reattach", device.Id.ToString(CultureInfo.InvariantCulture), CorePointer);
            }
        }
    }

    /// <summary>Listed pointers backed by a Y70 digitizer event node. Matched by node, since another touchscreen can carry the same name.</summary>
    private IEnumerable<(ListedDevice Device, LinuxInputDevices.TouchNode Node, double[] Matrix)> Y70Devices(string list)
    {
        var nodes = _y70Nodes();
        foreach (var device in ParseDevices(list))
        {
            if (!nodes.Any(n => string.Equals(n.Name, device.Name, StringComparison.Ordinal)))
                continue;
            var props = _run("xinput", "list-props", device.Id.ToString(CultureInfo.InvariantCulture)) ?? "";
            var path = PropertyValue(props, "Device Node")?.Trim('"');
            if (ParseMatrix(props) is not { } matrix)
                continue;
            foreach (var node in nodes)
            {
                if (string.Equals(path, "/dev/input/" + node.EventName, StringComparison.Ordinal))
                    yield return (device, node, matrix);
            }
        }
    }

    /// <summary>
    /// The Y70's X11 output. The portrait strip wins over the connector name: the id
    /// carries the kernel's name, and NVIDIA numbers its X11 outputs differently, so
    /// the name can belong to a desktop monitor.
    /// </summary>
    internal static LinuxX11Outputs.Output? FindPanel(string xrandrQuery, string displayId)
    {
        var outputs = LinuxX11Outputs.Parse(xrandrQuery);
        if (LinuxX11Outputs.Select(outputs, "", allowPortraitFallback: true) is { } strip)
            return strip;
        return LinuxX11Outputs.Select(outputs, LinuxX11Outputs.ConnectorFromDisplayId(displayId), allowPortraitFallback: false) is { } named
            && LinuxX11Outputs.IsStrip(named) ? named : null;
    }

    /// <summary>Pointer devices from <c>xinput list --short</c>, attached or floating.</summary>
    internal static List<ListedDevice> ParseDevices(string list)
    {
        var devices = new List<ListedDevice>();
        foreach (var line in list.Split('\n'))
        {
            var fields = line.Split('\t');
            if (fields.Length < 3 || !fields[1].StartsWith("id=", StringComparison.Ordinal)
                || !int.TryParse(fields[1].AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                continue;
            }
            var floating = fields[2].StartsWith("[floating", StringComparison.Ordinal);
            if (!floating && !(fields[2].StartsWith("[slave", StringComparison.Ordinal) && fields[2].Contains("pointer", StringComparison.Ordinal)))
                continue;
            // The name follows tree art: "⎜   ↳ name" when attached, "∼ name" when floating.
            var start = 0;
            while (start < fields[0].Length && (fields[0][start] > 0x7F || fields[0][start] == ' '))
                start++;
            devices.Add(new ListedDevice(id, fields[0][start..].TrimEnd(), floating));
        }
        return devices;
    }

    /// <summary>Value of a <c>xinput list-props</c> line, <c>Name (123):\tvalue</c>.</summary>
    private static string? PropertyValue(string props, string name)
    {
        foreach (var raw in props.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(name + " (", StringComparison.Ordinal))
                continue;
            var colon = line.IndexOf("):", StringComparison.Ordinal);
            if (colon > 0)
                return line[(colon + 2)..].Trim();
        }
        return null;
    }

    internal static double[]? ParseMatrix(string props)
    {
        var parts = PropertyValue(props, "Coordinate Transformation Matrix")?.Split(',');
        if (parts is not { Length: 9 })
            return null;
        var matrix = new double[9];
        for (var i = 0; i < 9; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out matrix[i]))
                return null;
        }
        return matrix;
    }

    /// <summary>The matrix <c>xinput map-to-output</c> sets for this output, or null without a screen size.</summary>
    internal static double[]? ExpectedMatrix(string xrandrQuery, LinuxX11Outputs.Output output)
    {
        if (LinuxX11Outputs.ParseScreenSize(xrandrQuery) is not { } screen)
            return null;
        var x = (double)output.X / screen.Width;
        var y = (double)output.Y / screen.Height;
        var w = (double)output.Width / screen.Width;
        var h = (double)output.Height / screen.Height;
        return LinuxX11Outputs.ParseRotation(xrandrQuery, output.Name) switch
        {
            "left" => [0, -w, x + w, h, 0, y, 0, 0, 1],
            "right" => [0, w, x, -h, 0, y + h, 0, 0, 1],
            "inverted" => [-w, 0, x + w, 0, -h, y + h, 0, 0, 1],
            _ => [w, 0, x, 0, h, y, 0, 0, 1],
        };
    }

    private static bool Matches(double[] actual, double[] expected)
    {
        for (var i = 0; i < expected.Length; i++)
        {
            if (Math.Abs(actual[i] - expected[i]) > MatrixTolerance)
                return false;
        }
        return true;
    }
}

/// <summary>X11 applies a mapping as it is written, so there is no device to restart.</summary>
internal sealed class LinuxX11TouchRestarter : ITouchDigitizerDevnodeRestarter
{
    public bool Restart(string digitizerInterfacePath) => true;
}
