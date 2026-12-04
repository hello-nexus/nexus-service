using Nexus.Service.Devices.Detection;
using Nexus.Service.Persistence;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// What differs per model on the screen side: frame size, stored-file container, the bulk pipes the
/// upload uses and whether the Extreme's hardware-monitor frames apply. Pump, fan and sensors are
/// shared, so only display code reads this.
/// </summary>
internal sealed record RyujinDisplayProfile(string Key, int Width, int Height, string Container, byte BulkWritePipe, byte BulkReadPipe, bool HasHardwareMonitor)
{
    public static readonly RyujinDisplayProfile Extreme = new(
        "extreme", RyujinMediaAvi.Width, RyujinMediaAvi.Height, "avi", RyujinUploadProtocol.BulkWritePipe, RyujinUploadProtocol.BulkReadPipe, HasHardwareMonitor: true);

    public static readonly RyujinDisplayProfile White = new(
        "white", RyujinWhiteProtocol.Width, RyujinWhiteProtocol.Height, "gif", RyujinWhiteProtocol.BulkWritePipe, RyujinWhiteProtocol.BulkReadPipe, HasHardwareMonitor: false);

    public bool IsWhite => ReferenceEquals(this, White);

    public string MediaFileName => "media." + Container;

    public static RyujinDisplayProfile For(int productId) => productId == RyujinCoolingProtocol.ProductIdWhite ? White : Extreme;

    /// <summary>The product id the picked file was encoded for; a pick made before it was recorded was for the Extreme.</summary>
    public static int MediaPid(RyujinDisplaySettings settings) => settings.MediaPid == 0 ? RyujinCoolingProtocol.ProductId : settings.MediaPid;

    /// <summary>
    /// The model in use: the attached one, else the one the bus shows (the Extreme first, as the worker probes).
    /// Read from the bus rather than remembered, so it is right before the first attach and after any restart.
    /// </summary>
    public static int ProductIdInUse(RyujinCoolingHub hub, HardwarePresence presence)
    {
        if (hub.IsConnected)
        {
            return hub.ProductId;
        }
        return !presence.UsbPresent(RyujinCoolingProtocol.VendorId, RyujinCoolingProtocol.ProductId)
            && presence.UsbPresent(RyujinCoolingProtocol.VendorId, RyujinCoolingProtocol.ProductIdWhite)
            ? RyujinCoolingProtocol.ProductIdWhite
            : RyujinCoolingProtocol.ProductId;
    }
}
