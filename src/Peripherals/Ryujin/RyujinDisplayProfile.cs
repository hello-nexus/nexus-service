using Nexus.Service.Devices.Detection;
using Nexus.Service.Persistence;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// What differs per model on the screen side: frame size, stored-file container, the bulk pipes the
/// upload uses and whether the Extreme's hardware-monitor frames apply. Pump, fan and sensors are
/// shared, so only display code reads this.
/// </summary>
internal sealed record RyujinDisplayProfile(
    string Key,
    int Width,
    int Height,
    string Container,
    byte BulkWritePipe,
    byte BulkReadPipe,
    bool HasHardwareMonitor,
    bool HasDisplay = true,
    bool IsS750 = false,
    bool PadLastChunk = false,
    bool HasBrightness = true)
{
    public static readonly RyujinDisplayProfile Extreme = new(
        "extreme", RyujinMediaAvi.Width, RyujinMediaAvi.Height, "avi", RyujinUploadProtocol.BulkWritePipe, RyujinUploadProtocol.BulkReadPipe, HasHardwareMonitor: true);

    public static readonly RyujinDisplayProfile White = new(
        "white", RyujinWhiteProtocol.Width, RyujinWhiteProtocol.Height, "gif", RyujinWhiteProtocol.BulkWritePipe, RyujinWhiteProtocol.BulkReadPipe, HasHardwareMonitor: false, IsS750: true);

    public static readonly RyujinDisplayProfile Ryujin2 = new(
        "ryujin2", RyujinWhiteProtocol.Width, RyujinWhiteProtocol.Height, "gif", RyujinWhiteProtocol.BulkWritePipe, RyujinWhiteProtocol.BulkReadPipe, HasHardwareMonitor: true, HasDisplay: true, IsS750: true, PadLastChunk: true, HasBrightness: false);

    public bool IsWhite => ReferenceEquals(this, White);

    public bool IsRyujin2 => ReferenceEquals(this, Ryujin2);

    public bool IsExtreme => ReferenceEquals(this, Extreme);

    public string MediaFileName => "media." + Container;

    public static RyujinDisplayProfile For(int productId) => productId switch
    {
        RyujinCoolingProtocol.ProductIdWhite => White,
        RyujinCoolingProtocol.ProductIdRyujin2 => Ryujin2,
        _ => Extreme,
    };

    /// <summary>The product id the picked file was encoded for; a pick made before it was recorded was for the Extreme.</summary>
    public static int MediaPid(RyujinDisplaySettings settings) => settings.MediaPid == 0 ? RyujinCoolingProtocol.ProductId : settings.MediaPid;

    /// <summary>
    /// The model in use: the attached one, else the one the bus shows (in probe order).
    /// Read from the bus rather than remembered, so it is right before the first attach and after any restart.
    /// </summary>
    public static int ProductIdInUse(RyujinCoolingHub hub, HardwarePresence presence)
    {
        if (hub.IsConnected)
        {
            return hub.ProductId;
        }
        foreach (int pid in RyujinCoolingProtocol.ProductIds)
        {
            if (presence.UsbPresent(RyujinCoolingProtocol.VendorId, pid))
            {
                return pid;
            }
        }
        return RyujinCoolingProtocol.ProductId;
    }
}
