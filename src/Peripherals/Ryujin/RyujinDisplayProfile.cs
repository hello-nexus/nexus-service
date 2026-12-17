using Nexus.Service.Devices.Detection;
using Nexus.Service.Persistence;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// Per-model capabilities and wire parameters: frame size, stored-file container, bulk pipes,
/// hardware-monitor support, brightness support, and whether USB pump/fan cooling is present.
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
    bool HasCooling = true,
    bool HasBrightness = true,
    bool HasRotation = false)
{
    public static readonly RyujinDisplayProfile Extreme = new(
        "extreme", RyujinMediaAvi.Width, RyujinMediaAvi.Height, "avi", RyujinUploadProtocol.BulkWritePipe, RyujinUploadProtocol.BulkReadPipe, HasHardwareMonitor: true, HasRotation: true);

    public static readonly RyujinDisplayProfile White = new(
        "white", RyujinWhiteProtocol.Width, RyujinWhiteProtocol.Height, "gif", RyujinWhiteProtocol.BulkWritePipe, RyujinWhiteProtocol.BulkReadPipe, HasHardwareMonitor: false);

    public static readonly RyujinDisplayProfile Ryujin2 = new(
        "ryujin2", 0, 0, "", 0, 0, HasHardwareMonitor: false, HasDisplay: false);

    public static readonly RyujinDisplayProfile StrixLc3 = new(
        "strix-lc3", StrixLc3Protocol.Width, StrixLc3Protocol.Height, "jpg", StrixLc3Protocol.BulkWritePipe, StrixLc3Protocol.BulkReadPipe, HasHardwareMonitor: false, HasDisplay: true, HasCooling: false, HasBrightness: true, HasRotation: true);

    public bool IsWhite => ReferenceEquals(this, White);

    public bool IsStrixLc3 => ReferenceEquals(this, StrixLc3);

    public bool UsesStoredDisplay => IsWhite || IsStrixLc3;

    public bool IsValidRotation(int degrees) =>
        HasRotation && (IsStrixLc3 ? StrixLc3Protocol.IsValidRotation(degrees) : degrees is 0 or 90);

    public int NormalizeRotation(int degrees) => IsValidRotation(degrees) ? degrees : 0;

    public string MediaFileName => "media." + Container;

    public static RyujinDisplayProfile For(int productId) => productId switch
    {
        RyujinCoolingProtocol.ProductIdWhite => White,
        RyujinCoolingProtocol.ProductIdRyujin2 => Ryujin2,
        RyujinCoolingProtocol.ProductIdStrixLc3 => StrixLc3,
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
