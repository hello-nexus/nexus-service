using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Media;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// Keeps the Ryujin III Extreme open while its Nexus Control toggle is on, and runs Armoury
/// Crate's cycle: resend the duty, request status, send the sensor text slots for the built-in
/// hardware-monitor screen, request duty. This thread is the one writer, so cooling, sensor and
/// display reports never interleave. Nothing goes out while Nexus Control is off.
/// </summary>
public sealed class RyujinCoolingWorker : BackgroundService
{
    private const int ConnectPollMs = 5000;
    private const int MaxConsecutiveFailures = 3;

    private readonly IHidEnumerator _hid;
    private readonly RyujinCoolingHub _hub;
    private readonly RyujinCoolingProvider _cooling;
    private readonly DeviceControlGate _gate;
    private readonly HardwarePresence _presence;
    private readonly IConfigStore _store;
    private readonly ISensorProvider _sensors;
    private readonly IBulkUsbPipeFactory? _bulk;

    private int _appliedBrightness;
    private int _appliedRotation;
    private int _appliedCount = RyujinMonitorSensors.MaxCount;
    private string[] _appliedSlots = RyujinMonitorSensors.DefaultSlots;
    private string _appliedMode = ModeMonitor;

    public const string ModeMonitor = "monitor";
    public const string ModeImage = "image";

    /// <summary>The White Edition's counterpart of the monitor layout: Nexus has set nothing, or has put the built-in animation back.</summary>
    public const string ModeDefault = "default";
    public const string ReasonFailed = "failed";
    public const string ReasonControlOff = "controlOff";
    public const string ReasonBulkUnavailable = "bulkUnavailable";
    public const string ReasonBulkInUse = "bulkInUse";

    /// <summary>Where the encoded file of the picked media is kept: an AVI for the Extreme, a GIF for the White Edition.</summary>
    internal static string MediaPath(RyujinDisplayProfile profile) => Path.Combine(MediaLibrary.DeviceStoreDir("asus-ryujin-extreme"), profile.MediaFileName);

    /// <summary>Overrides <see cref="MediaPath"/>; a test points it at its own file.</summary>
    internal Func<string>? MediaFile { get; set; }

    /// <summary>Gate decisions made so far; a test waits on it instead of sleeping.</summary>
    internal int GateChecks => Volatile.Read(ref _gateChecks);

    private int _gateChecks;

    internal Func<DateTime> Now { get; set; } = () => DateTime.Now;

    public RyujinCoolingWorker(
        IHidEnumerator hid, RyujinCoolingHub hub, RyujinCoolingProvider cooling, DeviceControlGate gate, HardwarePresence presence,
        IConfigStore store, ISensorProvider sensors, IBulkUsbPipeFactory? bulk = null)
    {
        _bulk = bulk;
        _hid = hid;
        _hub = hub;
        _cooling = cooling;
        _gate = gate;
        _presence = presence;
        _store = store;
        _sensors = sensors;
        // A control change stops the writes at once instead of on the next keepalive.
        _gate.Changed += (handler, _) =>
        {
            if (string.Equals(handler, RyujinCoolingProtocol.HandlerId, StringComparison.OrdinalIgnoreCase))
            {
                _hub.Wake.Release();
            }
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Interlocked.Increment(ref _gateChecks);
                if (!_gate.IsEnabled(RyujinCoolingProtocol.HandlerId)
                    || !RyujinCoolingProtocol.ProductIds.Any(pid => _presence.UsbPresent(RyujinCoolingProtocol.VendorId, pid)))
                {
                    await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                var device = FindAndOpen(out int productId);
                if (device is null)
                {
                    await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                _hub.Attach(device, productId);
                try
                {
                    await RunSessionAsync(stoppingToken).ConfigureAwait(false);
                }
                finally
                {
                    // Best effort: a pump Nexus drove goes back to the safe duty before the handle closes.
                    try
                    {
                        _cooling.ReleaseForDisconnect();
                        _hub.Flush();
                    }
                    catch (Exception ex) { ServiceLog.Warn($"[asus-ryujin-cooling] release on disconnect failed: {ex.Message}"); }
                    _hub.Detach();
                    ServiceLog.Info("[asus-ryujin-cooling] disconnected");
                }
                // A session that ends (a failed first exchange, a cooler that stopped answering) waits one poll
                // interval like every other path back to this loop, instead of reopening the handle at once.
                await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[asus-ryujin-cooling] worker error: {ex.Message}");
                await Task.Delay(ConnectPollMs, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RunSessionAsync(CancellationToken ct)
    {
        var display = _store.Load().Devices.RyujinDisplay;
        _appliedBrightness = display.Brightness;
        _appliedRotation = display.Rotation;
        _appliedCount = RyujinMonitorSensors.NormalizeCount(display.SensorCount);
        _appliedSlots = RyujinMonitorSensors.NormalizeSlots(display.Slots);
        var profile = RyujinDisplayProfile.For(_hub.ProductId);
        if (profile.IsWhite)
        {
            if (!StartWhiteSession(display))
            {
                return;
            }
        }
        else
        {
            if (!_hub.Send(RyujinMonitorProtocol.EncodeStartup(Now(), display.Rotation, display.Brightness, _appliedCount)))
            {
                ServiceLog.Warn($"[asus-ryujin-cooling] startup sequence write failed (Win32 error {_hub.Device?.LastWriteError ?? 0})");
                return;
            }
            ServiceLog.Info($"[asus-ryujin-cooling] connected model=\"{RyujinCoolingProtocol.ModelName(_hub.ProductId)}\" pid=0x{_hub.ProductId:X4}");
            ServiceLog.Info("[asus-ryujin-cooling] hardware-monitor layout selected");
            _appliedMode = ModeMonitor;
        }

        int failures = 0;
        long nextCycle = 0;
        while (!ct.IsCancellationRequested && _gate.IsEnabled(RyujinCoolingProtocol.HandlerId))
        {
            if (ApplyScreenMode(ct) | ApplyDisplayChange())
            {
                nextCycle = 0;
            }
            if (Environment.TickCount64 >= nextCycle)
            {
                _cooling.ReassertControl();
                nextCycle = Environment.TickCount64 + RyujinCoolingProtocol.KeepaliveMs;
                if (_hub.Flush() && _hub.Poll(BuildSensorFrames))
                {
                    failures = 0;
                }
                else if (++failures >= MaxConsecutiveFailures)
                {
                    return;
                }
            }
            else if (!_hub.Flush() && ++failures >= MaxConsecutiveFailures)
            {
                return;
            }
            int wait = (int)Math.Max(1, nextCycle - Environment.TickCount64);
            await _hub.Wake.WaitAsync(wait, ct).ConfigureAwait(false);
        }
    }

    private RyujinWhiteDisplay? _whiteHid;

    // Targets that failed this session; each is tried again only for a different request or a new session.
    private string _failedPlay = "";
    private int? _failedBrightness;

    /// <summary>
    /// The White Edition's first exchange: read its display status, mode and firmware, and change none of them.
    /// The session counts as connected only once the cooler has answered, so a handle that opens but does not
    /// talk (the cooler re-enumerating) ends here instead of looping through the connect log.
    /// </summary>
    private bool StartWhiteSession(RyujinDisplaySettings stored)
    {
        var device = _hub.Device;
        if (device is null)
        {
            return false;
        }
        _appliedMode = ModeDefault;
        _failedPlay = "";
        _failedBrightness = null;
        var white = _whiteHid = new RyujinWhiteDisplay(new RyujinHidBulkLink(device, null), ServiceLog.Info, ServiceLog.Warn);
        var status = white.ReadStatus();
        if (status is null)
        {
            ServiceLog.Warn($"[asus-ryujin-cooling] the cooler did not answer its display status read; not treating it as connected (HID write error {device.LastWriteError})");
            return false;
        }
        ServiceLog.Info($"[asus-ryujin-cooling] connected model=\"{RyujinCoolingProtocol.ModelName(_hub.ProductId)}\" pid=0x{_hub.ProductId:X4}, display status {Convert.ToHexString(status)}");
        // What the screen is playing decides whether Nexus has anything to send: already showing the wanted slot needs no mode change.
        if (white.ReadMode() is { } mode
            && stored.ScreenMode == ModeImage && stored.MediaSha.Length > 0
            && RyujinWhiteProtocol.IsPlayingStored(mode.Mode, mode.Arg1, mode.Arg2, PlaySlot()))
        {
            _appliedMode = ModeImage;
        }
        if (white.ReadFirmware() is { } firmware)
        {
            _hub.SetFirmware(firmware);
            ServiceLog.Info($"[asus-ryujin-cooling] firmware {firmware}");
        }
        int onScreen = RyujinWhiteProtocol.Brightness(status);
        if (onScreen is >= RyujinMonitorProtocol.MinBrightness and <= RyujinMonitorProtocol.MaxBrightness)
        {
            // The screen's own setting is the truth; nothing is written at connect.
            _appliedBrightness = onScreen;
            if (onScreen != stored.Brightness)
            {
                _store.Update(s => s.Devices.RyujinDisplay.Brightness = onScreen);
            }
        }
        else
        {
            ServiceLog.Warn($"[asus-ryujin-cooling] the screen reports brightness {onScreen}; left as found until the user sets one");
        }
        return true;
    }

    /// <summary>
    /// White Edition: plays the stored GIF when the user picked one, and puts the built-in animation back only
    /// when Nexus had changed it. Nothing is sent otherwise, so a screen set up in the vendor app is left alone.
    /// Returns true when an upload ran, so the next cycle polls and flushes duty at once.
    /// </summary>
    private bool ApplyWhiteScreenMode(RyujinDisplaySettings wanted, CancellationToken ct)
    {
        var white = _whiteHid;
        if (white is null)
        {
            return false;
        }
        if (wanted.ScreenMode == ModeImage && wanted.MediaSha.Length > 0)
        {
            bool uploaded = false;
            bool uploadRan = false;
            if (wanted.UploadedSha != wanted.MediaSha)
            {
                if (wanted.MediaSha == wanted.UploadFailedSha)
                {
                    return false;
                }
                wanted = EnsureEncodedForModel(wanted, ct);
                uploadRan = true;
                if (wanted.MediaSha == wanted.UploadFailedSha || !UploadMedia(wanted.MediaSha, ct))
                {
                    return true;
                }
                uploaded = true;
                _failedPlay = "";
            }
            string target = $"stored:{PlaySlot()}:{wanted.MediaSha}";
            if ((uploaded || _appliedMode != ModeImage) && _failedPlay != target)
            {
                if (white.PlayStored(PlaySlot()))
                {
                    _appliedMode = ModeImage;
                    ServiceLog.Info($"[asus-ryujin-cooling] stored-media slot {PlaySlot()} playing, held={(uploaded ? "after upload" : "from an earlier upload")}");
                }
                else
                {
                    _failedPlay = target;
                }
            }
            return uploadRan;
        }
        if (_appliedMode == ModeImage && _failedPlay != ModeDefault)
        {
            if (white.PlayDefault())
            {
                _appliedMode = ModeDefault;
            }
            else
            {
                _failedPlay = ModeDefault;
            }
        }
        return false;
    }

    /// <summary>White Edition: a brightness change is a read, one write of the changed bytes, and a read-back.</summary>
    private void ApplyWhiteBrightness(RyujinDisplaySettings wanted)
    {
        if (_whiteHid is not { } white || wanted.Brightness == _appliedBrightness || wanted.Brightness == _failedBrightness)
        {
            return;
        }
        switch (white.SetBrightness(wanted.Brightness, out int actual))
        {
            case RyujinWhiteWrite.Failed:
                _failedBrightness = wanted.Brightness;
                break;
            case RyujinWhiteWrite.Mismatch:
                // Not retried (the cooler took the write), but the state shows what the screen reports.
                _appliedBrightness = wanted.Brightness;
                _hub.ReadBackBrightness = actual;
                break;
            default:
                _appliedBrightness = wanted.Brightness;
                _failedBrightness = null;
                _hub.ReadBackBrightness = null;
                break;
        }
    }

    /// <summary>Where the picked file's source is kept, so it can be encoded again for whichever model is attached.</summary>
    internal static string SourcePath(string extension) => Path.Combine(MediaLibrary.DeviceStoreDir("asus-ryujin-extreme"), "source" + extension);

    internal static string? FindSource()
    {
        var dir = MediaLibrary.DeviceStoreDir("asus-ryujin-extreme");
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "source.*").FirstOrDefault() : null;
    }

    /// <summary>
    /// The picked file was encoded for the model attached at pick time. When the file for the attached model is
    /// missing or is not the picked one, it is encoded here from the kept source and becomes the pick.
    /// </summary>
    private RyujinDisplaySettings EnsureEncodedForModel(RyujinDisplaySettings wanted, CancellationToken ct)
    {
        var profile = RyujinDisplayProfile.For(_hub.ProductId);
        var path = MediaFile?.Invoke() ?? MediaPath(profile);
        if (File.Exists(path)
            && string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))), wanted.MediaSha, StringComparison.OrdinalIgnoreCase))
        {
            return wanted;
        }
        if (FindSource() is not { } source)
        {
            return wanted;
        }
        try
        {
            var bytes = File.ReadAllBytes(source);
            var ext = Path.GetExtension(source);
            var encoded = (profile.IsWhite
                ? RyujinGifEncoder.EncodeAsync(bytes, ext, ct)
                : RyujinMediaEncoder.EncodeAsync(bytes, ext, ct)).GetAwaiter().GetResult();
            if (!encoded.Ok)
            {
                RecordFailure(wanted.MediaSha, encoded.Error ?? "conversion failed");
                return _store.Load().Devices.RyujinDisplay;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, encoded.Media!);
            File.Move(tmp, path, overwrite: true);
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(encoded.Media!));
            _store.Update(s =>
            {
                s.Devices.RyujinDisplay.MediaSha = sha;
                s.Devices.RyujinDisplay.UploadedSha = "";
                s.Devices.RyujinDisplay.UploadFailedSha = "";
            });
            ServiceLog.Info($"[ryujin-upload] encoded the picked file again for the {profile.Key} screen, {encoded.Media!.Length} bytes");
            return _store.Load().Devices.RyujinDisplay;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordFailure(wanted.MediaSha, $"{ex.GetType().Name}: {ex.Message}");
            return _store.Load().Devices.RyujinDisplay;
        }
    }

    /// <summary>
    /// Switches between the monitor layout and the stored picture. Flash is written only when the picked file
    /// differs from what the last successful upload left there; a failed upload is not retried until a new pick.
    /// Returns true after the monitor layout is selected again, so the next cycle sends the sensor frames at once.
    /// </summary>
    private bool ApplyScreenMode(CancellationToken ct)
    {
        var wanted = _store.Load().Devices.RyujinDisplay;
        if (RyujinDisplayProfile.For(_hub.ProductId).IsWhite)
        {
            return ApplyWhiteScreenMode(wanted, ct);
        }
        if (wanted.ScreenMode == ModeImage && wanted.MediaSha.Length > 0)
        {
            bool uploaded = false;
            if (wanted.UploadedSha != wanted.MediaSha)
            {
                if (wanted.MediaSha == wanted.UploadFailedSha)
                {
                    return _appliedMode == ModeImage && SelectMonitor(wanted);
                }
                wanted = EnsureEncodedForModel(wanted, ct);
                // A new pick starts from the monitor layout so the screen is not playing a file while it is rewritten.
                if (_appliedMode == ModeImage)
                {
                    SelectMonitor(wanted);
                }
                if (!UploadMedia(wanted.MediaSha, ct))
                {
                    return _appliedMode == ModeImage && _gate.IsEnabled(RyujinCoolingProtocol.HandlerId) && SelectMonitor(wanted);
                }
                uploaded = true;
            }
            if (uploaded || _appliedMode != ModeImage)
            {
                if (SelectStoredMedia(PlaySlot()))
                {
                    _appliedMode = ModeImage;
                    ServiceLog.Info($"[asus-ryujin-cooling] stored-media layout selected, held={(uploaded ? "after upload" : "from an earlier upload")}");
                }
            }
            return false;
        }
        return _appliedMode == ModeImage && SelectMonitor(wanted);
    }

    private bool SelectStoredMedia(int slot)
    {
        ServiceLog.Info($"[ryujin-upload] selecting the stored media, slot {slot}");
        return _hub.Send(RyujinUploadProtocol.EncodeSelectStoredMedia(slot));
    }

    private int PlaySlot()
    {
        int? stored = _store.Load().Devices.RyujinDisplay.StoredSlot;
        return RyujinDisplayProfile.For(_hub.ProductId).IsWhite
            ? Math.Clamp(stored ?? RyujinWhiteProtocol.DefaultSlot, 0, RyujinWhiteProtocol.StoredSlots - 1)
            : Math.Clamp(stored ?? RyujinUploadProtocol.DefaultSlot, 0, 9);
    }

    private IRyujinUploadLink WhiteUploadLink(Nexus.Service.Peripherals.Hid.IHidDevice device, Nexus.Service.Peripherals.BulkPanels.IBulkUsbPipe pipe, RyujinDisplayProfile profile) =>
        new RyujinHidBulkLink(device, pipe, null, profile.BulkWritePipe);

    private bool SelectMonitor(RyujinDisplaySettings wanted)
    {
        if (!_hub.Send(RyujinMonitorProtocol.EncodeRotationChange(Now(), wanted.Rotation, wanted.Brightness, _appliedCount)))
        {
            return false;
        }
        _appliedMode = ModeMonitor;
        ServiceLog.Info("[asus-ryujin-cooling] hardware-monitor layout selected again");
        return true;
    }

    private bool UploadMedia(string sha, CancellationToken ct)
    {
        try
        {
            return UploadMediaCore(sha, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordFailure(sha, $"{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void RecordFailure(string sha, string message, string reason = ReasonFailed)
    {
        _hub.Upload = new RyujinUploadState("failed", 0, 0, message, reason);
        ServiceLog.Warn($"[ryujin-upload] not uploaded: {message}");
        try
        {
            _store.Update(s => s.Devices.RyujinDisplay.UploadFailedSha = sha);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[ryujin-upload] failed upload not recorded: {ex.Message}");
        }
    }

    private bool UploadMediaCore(string sha, CancellationToken ct)
    {
        var profile = RyujinDisplayProfile.For(_hub.ProductId);
        var path = MediaFile?.Invoke() ?? MediaPath(profile);
        if (!File.Exists(path))
        {
            RecordFailure(sha, "the encoded file is missing");
            return false;
        }
        var avi = File.ReadAllBytes(path);
        if (!string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(avi)), sha, StringComparison.OrdinalIgnoreCase))
        {
            RecordFailure(sha, "the encoded file does not match the picked one");
            return false;
        }
        bool denied = false;
        using var pipe = _bulk?.Open(RyujinCoolingProtocol.VendorId, _hub.ProductId, profile.BulkWritePipe, profile.BulkReadPipe, out denied);
        var device = _hub.Device;
        if (device is null || pipe is null)
        {
            if (denied)
            {
                RecordFailure(sha, "another program has the cooler's bulk interface open (close Armoury Crate and try again)", ReasonBulkInUse);
            }
            else
            {
                RecordFailure(sha, "the cooler's bulk interface cannot be opened (WinUSB is not bound to it)", ReasonBulkUnavailable);
            }
            return false;
        }
        int total = RyujinUploadProtocol.ChunkCount(avi.Length);
        ServiceLog.Info(profile.IsWhite
            ? $"[ryujin-upload] target model=\"{RyujinCoolingProtocol.ModelName(_hub.ProductId)}\" pid=0x{_hub.ProductId:X4} frame={profile.Width}x{profile.Height} bulk out 0x{profile.BulkWritePipe:X2} in 0x{profile.BulkReadPipe:X2} bytes={avi.Length}"
            : $"[ryujin-upload] target model=\"{RyujinCoolingProtocol.ModelName(_hub.ProductId)}\" pid=0x{_hub.ProductId:X4} frame={profile.Width}x{profile.Height} (assumed, the device does not report it) bytes={avi.Length}");
        _hub.Upload = new RyujinUploadState("uploading", 0, total, "");
        RyujinUploadResult result;
        Func<RyujinUploadAbort> abortCheck = () => _gate.IsEnabled(RyujinCoolingProtocol.HandlerId) ? RyujinUploadAbort.None : RyujinUploadAbort.ControlOff;
        Action<int, int> progress = (sent, count) => _hub.Upload = new RyujinUploadState("uploading", sent, count, "");
        if (profile.IsWhite)
        {
            // Nothing else is written to the cooler for the length of the transfer: no keepalive, no polls.
            // The silence is expected, so the last status keeps counting as live for its length.
            var white = new RyujinWhiteDisplay(WhiteUploadLink(device, pipe, profile), ServiceLog.Info, ServiceLog.Warn) { AbortCheck = abortCheck };
            var window = System.Diagnostics.Stopwatch.StartNew();
            _hub.HoldStatus(true);
            try
            {
                result = white.Upload(avi, PlaySlot(), progress, ct);
            }
            finally
            {
                _hub.HoldStatus(false);
                ServiceLog.Info($"[ryujin-upload] HID was silent for {window.Elapsed.TotalSeconds:0.0} s while the file transferred");
            }
        }
        else
        {
            // The stored-media layout is selected after the upload: the screen must not be playing the file being rewritten, and a fresh select opens the new one.
            var uploader = new RyujinUploader(new RyujinHidBulkLink(device, pipe, _hub.TakeStashedAck), ServiceLog.Info, ServiceLog.Warn)
            {
                Keepalive = KeepaliveDuringUpload,
                AbortCheck = abortCheck,
            };
            _hub.BeginAckCapture();
            try
            {
                result = uploader.Upload(avi, progress, ct);
            }
            finally
            {
                _hub.EndAckCapture();
            }
        }
        if (!result.Ok)
        {
            switch (result.Abort)
            {
                case RyujinUploadAbort.ControlOff:
                    _hub.Upload = new RyujinUploadState("failed", 0, 0, "Nexus control was turned off during the upload", ReasonControlOff);
                    ServiceLog.Warn("[ryujin-upload] stopped: Nexus control was turned off during the upload");
                    break;
                case RyujinUploadAbort.Cancelled:
                    _hub.Upload = RyujinUploadState.Idle;
                    ServiceLog.Info("[ryujin-upload] stopped: the service is shutting down");
                    break;
                default:
                    RecordFailure(sha, result.Message);
                    break;
            }
            return false;
        }
        _store.Update(s =>
        {
            s.Devices.RyujinDisplay.UploadedSha = sha;
            s.Devices.RyujinDisplay.UploadFailedSha = "";
        });
        _hub.Upload = new RyujinUploadState("done", total, total, result.Message);
        return true;
    }

    private void KeepaliveDuringUpload()
    {
        try
        {
            _cooling.ReassertControl();
            _hub.Flush();
            _hub.Poll();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[ryujin-upload] keepalive during the upload failed: {ex.Message}");
        }
    }

    /// <summary>Sends the settings the user changed since the last send: a rotation or sensor selection change re-selects the layout (and returns true so the next cycle sends the new sensor frames at once), a brightness change is the burst of three settings reports, each behind a DC.</summary>
    private bool ApplyDisplayChange()
    {
        var wanted = _store.Load().Devices.RyujinDisplay;
        if (RyujinDisplayProfile.For(_hub.ProductId).IsWhite)
        {
            ApplyWhiteBrightness(wanted);
            return false;
        }
        int wantedCount = RyujinMonitorSensors.NormalizeCount(wanted.SensorCount);
        var wantedSlots = RyujinMonitorSensors.NormalizeSlots(wanted.Slots);
        bool sensorsChanged = wantedCount != _appliedCount || !wantedSlots.AsSpan().SequenceEqual(_appliedSlots);
        if (wanted.Rotation != _appliedRotation || sensorsChanged)
        {
            if (_hub.Send(RyujinMonitorProtocol.EncodeRotationChange(Now(), wanted.Rotation, wanted.Brightness, wantedCount)))
            {
                ServiceLog.Info($"[asus-ryujin-cooling] display rotation {_appliedRotation} -> {wanted.Rotation}, brightness {_appliedBrightness} -> {wanted.Brightness}, sensors {_appliedCount} [{string.Join(",", _appliedSlots)}] -> {wantedCount} [{string.Join(",", wantedSlots)}]");
                _appliedRotation = wanted.Rotation;
                _appliedBrightness = wanted.Brightness;
                _appliedCount = wantedCount;
                _appliedSlots = wantedSlots;
                if (_appliedMode == ModeImage)
                {
                    _hub.Send(RyujinUploadProtocol.EncodeSelectStoredMedia(PlaySlot()));
                }
                return sensorsChanged;
            }
        }
        else if (wanted.Brightness != _appliedBrightness)
        {
            if (_hub.Send(RyujinMonitorProtocol.EncodeBrightnessBurst(_appliedRotation, _appliedBrightness, wanted.Brightness)))
            {
                ServiceLog.Info($"[asus-ryujin-cooling] display brightness {_appliedBrightness} -> {wanted.Brightness}");
                _appliedBrightness = wanted.Brightness;
            }
        }

        return false;
    }

    private IReadOnlyList<byte[]> BuildSensorFrames()
    {
        if (_appliedMode == ModeImage || !RyujinDisplayProfile.For(_hub.ProductId).HasHardwareMonitor)
        {
            return Array.Empty<byte[]>();
        }
        var snap = _hub.Snapshot;
        bool fresh = _hub.StatusFresh;
        return RyujinMonitorFrames.Build(
            _appliedCount,
            _appliedSlots,
            new RyujinReadings(
                ReadSummary(SummarySensorKind.CpuTemp),
                ReadSummary(SummarySensorKind.GpuTemp),
                fresh ? (float)snap.LiquidTempC : null,
                fresh ? snap.PumpRpm : null,
                fresh ? snap.FanRpm : null));
    }

    private float? ReadSummary(SummarySensorKind kind)
    {
        try
        {
            return SummarySensors.Value(_sensors, kind);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[asus-ryujin-cooling] sensor read failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private bool _skippedLogged;

    private IHidDevice? FindAndOpen(out int productId)
    {
        productId = RyujinCoolingProtocol.ProductId;
        IHidDevice? opened = null;
        foreach (int pid in RyujinCoolingProtocol.ProductIds)
        {
            HidDeviceInfo? best = null;
            foreach (var info in _hid.Find(RyujinCoolingProtocol.VendorId, pid))
            {
                if (info.OutputReportByteLength < RyujinCoolingProtocol.ReportLength || info.InputReportByteLength <= 0)
                {
                    continue;
                }
                if (best is null || info.OutputReportByteLength > best.OutputReportByteLength)
                {
                    best = info;
                }
            }
            if (best is null)
            {
                continue;
            }
            if (opened is not null)
            {
                if (!_skippedLogged)
                {
                    _skippedLogged = true;
                    ServiceLog.Warn($"[asus-ryujin-cooling] a second cooler (pid=0x{pid:X4}) is present and left alone; only one is driven");
                }
                break;
            }
            // Overlapped so Read honors its timeout on Windows.
            opened = _hid.Open(best.Path, forInput: true);
            if (opened is not null)
            {
                productId = pid;
            }
        }
        return opened;
    }
}
