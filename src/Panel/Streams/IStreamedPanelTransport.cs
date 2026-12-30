using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.BulkPanels;

namespace Nexus.Service.Panel.Streams;

/// <summary>
/// A display device a discovery implementation found attached and ready to
/// receive a panel stream.
/// </summary>
public sealed class StreamedPanelDeviceInfo
{
    public required string Serial { get; init; }
    public required StreamedPanelProfile Profile { get; init; }

    /// <summary>
    /// The device is the only one of its family and <see cref="Serial"/> is a fixed key, so a
    /// record stored under another serial for the same family is an earlier build's and is adopted.
    /// </summary>
    public bool AdoptsFamilyRecords { get; init; }
}

/// <summary>
/// Per-device-family discovery for streamed panel displays. Implementations
/// poll their own bus (adb, serial, WinUSB, ...) and hand back attached
/// devices plus a transport factory; the coordinator owns sessions and
/// pacing and never touches the bus directly.
/// </summary>
public interface IStreamedPanelDiscovery
{
    /// <summary>DeviceControlGate handler id gating this family.</summary>
    string HandlerId { get; }

    IReadOnlyList<StreamedPanelDeviceInfo> Discover();

    /// <summary>
    /// True while a present device's screen is handed to something other than Nexus, so its
    /// session closes at once instead of lingering as a detach.
    /// </summary>
    bool Withheld => false;

    /// <summary>A withheld panel stays listed, because its device page holds the switch that hands the screen back.</summary>
    bool ListedWhileWithheld => false;

    /// <summary>The serial <see cref="Discover"/> would report for the device whose screen is withheld, or null.</summary>
    string? WithheldSerial => null;

    IStreamedPanelTransport CreateTransport(StreamedPanelDeviceInfo info);
}

/// <summary>A discovery that knows when its device leaves and returns, so an unplugged panel is unlisted while its session lingers.</summary>
public interface IConnectionAwareDiscovery : IStreamedPanelDiscovery
{
    bool IsConnected { get; }

    /// <summary>The device left the bus; false across a reconnect the service makes itself.</summary>
    bool IsRemoved { get; }

    event Action? ConnectionChanged;
}

/// <summary>
/// Transport that may be able to dim its panel. Implementing it is not the capability test -
/// whether the attached model has a backlight command is, and an implementation that finds
/// it does not ignore the binding.
/// </summary>
public interface IBrightnessPanelTransport
{
    /// <summary>
    /// Supplies the panel record's backlight percent, or null when the record has none and
    /// the panel keeps whatever it powered up with. Polled while frames flow: unlike
    /// orientation this is a device command rather than a frame filter, so the transport
    /// writes only when the polled value changes. A caller may also force an immediate apply
    /// after a settings edit, even when no frames are currently flowing.
    /// </summary>
    void BindBrightness(Func<int?> source);

    /// <summary>Applies the currently bound backlight value immediately. True only when the panel now shows it (or already did); false when the write failed or there is nothing bound.</summary>
    bool ApplyBrightness();

    /// <summary>The backlight this transport last put on the panel, or null when it never knew one.</summary>
    int? CurrentBrightness => null;

    /// <summary>The backlight in effect before the most recent change this transport made, or null when it never knew one.</summary>
    int? PreviousBrightness => null;
}

/// <summary>One contact on a rendered panel: X and Y are fractions of the frame's width and height.</summary>
public readonly record struct PanelTouchContact(uint PointerId, TouchPhase Phase, double X, double Y);

/// <summary>Transport whose glass may report touch. Implementing it is not the capability test; the attached model is.</summary>
public interface ITouchPanelTransport
{
    /// <summary>Receives each contact while the glass shows the rendered page; a contact still down when that stops is released first.</summary>
    void BindTouch(Action<PanelTouchContact> sink);
}

/// <summary>Transport whose glass can be handed to Windows as a secondary monitor.</summary>
public interface ISecondaryMonitorTransport
{
    /// <summary>Supplies whether the panel record wants the monitor; re-read on every keepalive tick.</summary>
    void BindSecondaryMonitor(Func<bool> source);

    /// <summary>Supplies the panel record's frame cap (null = the driver's own rate), polled while the monitor runs.</summary>
    void BindFpsCap(Func<int?> source);

    /// <summary>Starts or stops the monitor to match the bound value now.</summary>
    void ApplySecondaryMonitor();

    /// <summary>A <see cref="SecondaryMonitorStates"/> value, or null while the monitor is off.</summary>
    string? SecondaryMonitorState { get; }

    event Action? SecondaryMonitorStateChanged;
}

/// <summary>
/// Byte sink for one streamed panel device: encoded H.264 Annex-B access
/// units in, glass on the other end. Implementations own device prep and
/// playback start so the coordinator stays device-agnostic.
/// </summary>
public interface IStreamedPanelTransport : IDisposable
{
    bool IsOpen { get; }
    string Serial { get; }

    /// <summary>Device prep + open the byte pipe. Throws on failure.</summary>
    void Open();

    /// <summary>Start device-side playback once the pipe is up. Throws on failure.</summary>
    void StartPlayer();

    /// <summary>
    /// Blocking write of one or more concatenated Annex-B access units (the
    /// paced writer batches per <see cref="StreamedPanelProfile.WriteBatchFrames"/>,
    /// so implementations must treat the payload as a byte stream, never as
    /// one framed unit). Must fail (throw) within a bounded time when the
    /// device stalls rather than block indefinitely; the paced writer treats
    /// any throw as transport loss.
    /// </summary>
    void Write(ReadOnlySpan<byte> annexBPayload);
}

/// <summary>Transport that re-sends its last frame while idle and must stop when the coordinator takes the panel off the render.</summary>
public interface IRepeatGatedPanelTransport
{
    /// <summary>Supplies whether the session is currently rendering for this panel; read before each repeat.</summary>
    void BindRepeatGate(Func<bool> allowed);
}
