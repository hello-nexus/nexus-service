using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;

namespace Nexus.Service.Cooling;

/// <summary>
/// Radeon GPUs reachable through ADLX (amdadlx64.dll, from the AMD driver). LHM's only AMD
/// fan write is ADL Overdrive5, which RX 5000 series and newer ignore.
/// </summary>
/// <remarks>Vtable slots are from the ADLX SDK C headers; ADLX extends through new interfaces, so slots never move.</remarks>
internal sealed unsafe class AdlxGpuFans
{
    /// <summary>Serializes every ADLX call, LHM's AMD GPU polling, and the takeover file; the SDK documents no thread-safety guarantee.</summary>
    internal static readonly object Sync = AdlxSync.Gate;

    private sealed record Gpu(nint Ptr, string Name, string Pnp, bool FanTuning);

    private readonly nint _tuning;
    private readonly List<Gpu> _gpus;
    private readonly Action _blockChanged;
    private readonly Dictionary<nint, AdlxGpuFan> _opened = new();

    // The one initialized ADLX instance of this process; guarded by Sync. A second ADLXInitialize without a terminate can hand back the same orphaned system.
    private static AdlxGpuFans? _live;
    private static nint _terminateFn;
    private static bool _initialized;
    private static bool _latchWarned;

    /// <summary>True once the crash guard kept ADLX off for this run; no ADLX fan can be driven.</summary>
    internal static volatile bool LatchedOff;

    private AdlxGpuFans(nint tuning, List<Gpu> gpus, Action blockChanged)
    {
        _tuning = tuning;
        _gpus = gpus;
        _blockChanged = blockChanged;
    }

    /// <summary>Null when the AMD driver's ADLX is absent or fails to initialize. <paramref name="blockChanged"/> runs when a fan's <see cref="AdlxGpuFan.ControlBlocked"/> changes.</summary>
    public static AdlxGpuFans? TryCreate(Action blockChanged)
    {
        var path = Path.Combine(Environment.SystemDirectory, "amdadlx64.dll");
        if (!File.Exists(path)) return null;

        var dir = NexusDataPaths.NexusRoot();
        var key = InitGuardKey(path);
        var boot = GpuRenderSelect.BootStamp();
        // Under Sync so rediscovery cannot read a live scope's mark; the latch is read once per process.
        var waitStart = Stopwatch.GetTimestamp();
        lock (Sync)
        {
            AdlxSync.RecordWait(isLhm: false, waitStart);
            var latch = AdlxInitGuard.LatchedOnce(dir, key, boot);
            if (latch != AdlxInitGuard.Latch.None)
            {
                var until = latch == AdlxInitGuard.Latch.UntilDriverUpdate ? "until the driver is updated" : "for this boot";
                var why = key is null && latch == AdlxInitGuard.Latch.UntilDriverUpdate ? "the driver version is unreadable, so the persistent latch stays" : "a previous run died inside an ADLX call";
                var diag = AdlxInitGuard.CurrentDiagnostics();
                var details = new List<string> { key ?? "no driver key" };
                if (!string.IsNullOrEmpty(diag?.LastOperation))
                {
                    details.Add($"last op={diag.LastOperation}");
                }
                if (diag?.LhmGpuPollInFlight is bool pollInFlight)
                {
                    details.Add($"gpuPollInFlight={pollInFlight}");
                }
                if (diag?.LastOperationAgeMs is long ageMs)
                {
                    details.Add($"{AdlxBreadcrumb.FormatAge(ageMs)} ago");
                }
                LatchedOff = true;
                if (!_latchWarned)
                {
                    ServiceLog.Warn($"[amd-fan] ADLX off {until}: {why} ({string.Join(", ", details)})");
                }
                _latchWarned = true;
                return null;
            }
            AdlxInitGuard.Configure(dir, key, boot);
            using (AdlxInitGuard.Scope("Create")) return Create(path, blockChanged);
        }
    }

    // Null when the driver version cannot be read, which keeps the latch to one boot.
    private static string? InitGuardKey(string path)
    {
        string? version = null;
        try { version = FileVersionInfo.GetVersionInfo(path).FileVersion; }
        catch (Exception) { }
        try
        {
            var amd = GpuAdapterLuids.Enumerate().Where(a => a.VendorId == 0x1002).Select(a => a.UmdVersion);
            return AdlxInitGuard.BuildKey(version, amd);
        }
        catch (Exception) { return null; }
    }

    private static AdlxGpuFans? Create(string path, Action blockChanged)
    {
        if (!NativeLibrary.TryLoad(path, out var lib)
            || !NativeLibrary.TryGetExport(lib, "ADLXQueryFullVersion", out var query)
            || !NativeLibrary.TryGetExport(lib, "ADLXInitialize", out var init))
        {
            ServiceLog.Warn("[amd-fan] amdadlx64.dll found but its ADLX exports are not loadable");
            return null;
        }

        lock (Sync)
        {
            if (NativeLibrary.TryGetExport(lib, "ADLXTerminate", out var terminate)) _terminateFn = terminate;
            // Whatever instance is live is orphaned or about to be replaced, so its fans must not be called again.
            TerminateLive();

            ulong version = 0;
            AdlxInitGuard.Mark("ADLXQueryFullVersion");
            var rc = ((delegate* unmanaged[Cdecl]<ulong*, int>)query)(&version);
            if (!Adlx.Succeeded(rc))
            {
                ServiceLog.Warn($"[amd-fan] ADLXQueryFullVersion failed ({Adlx.Name(rc)})");
                return null;
            }
            var versionText = $"{version >> 48}.{(version >> 32) & 0xFFFF}.{(version >> 16) & 0xFFFF}.{version & 0xFFFF}";

            // The installed version is always one the driver accepts.
            nint system = 0;
            AdlxInitGuard.Mark("ADLXInitialize");
            rc = ((delegate* unmanaged[Cdecl]<ulong, nint*, int>)init)(version, &system);
            if (!Adlx.Succeeded(rc) || system == 0)
            {
                ServiceLog.Warn($"[amd-fan] ADLXInitialize {versionText} failed ({Adlx.Name(rc)})");
                return null;
            }

            _initialized = true;

            nint tuning = 0;
            AdlxInitGuard.Mark("GetGPUTuningServices");
            rc = Adlx.GetOut(system, 8, &tuning); // IADLXSystem::GetGPUTuningServices
            if (!Adlx.Succeeded(rc) || tuning == 0)
            {
                ServiceLog.Warn($"[amd-fan] ADLX {versionText}: GetGPUTuningServices failed ({Adlx.Name(rc)})");
                TerminateLive();
                return null;
            }

            nint list = 0;
            AdlxInitGuard.Mark("GetGPUs");
            rc = Adlx.GetOut(system, 1, &list); // IADLXSystem::GetGPUs
            if (!Adlx.Succeeded(rc) || list == 0)
            {
                ServiceLog.Warn($"[amd-fan] ADLX {versionText}: GetGPUs failed ({Adlx.Name(rc)})");
                Adlx.Release(tuning);
                TerminateLive();
                return null;
            }

            var gpus = new List<Gpu>();
            AdlxInitGuard.Mark("IsSupportedManualFanTuning");
            var count = ((delegate* unmanaged[Stdcall]<nint, uint>)Adlx.Slot(list, 3))(list); // Size
            for (uint i = 0; i < count; i++)
            {
                nint gpu = 0;
                rc = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Adlx.Slot(list, 11))(list, i, &gpu); // At_GPUList
                if (!Adlx.Succeeded(rc) || gpu == 0) continue;
                byte supported = 0;
                rc = ((delegate* unmanaged[Stdcall]<nint, nint, byte*, int>)Adlx.Slot(tuning, 10))(tuning, gpu, &supported); // IsSupportedManualFanTuning
                gpus.Add(new Gpu(gpu, Adlx.GetString(gpu, 7), Adlx.GetString(gpu, 9), Adlx.Succeeded(rc) && supported != 0)); // Name, PNPString
            }
            Adlx.Release(list);

            ServiceLog.Info($"[amd-fan] ADLX {versionText}: {string.Join("; ", gpus.Select(g => $"'{g.Name}' pnp={g.Pnp} manualFanTuning={g.FanTuning}"))}");
            return _live = new AdlxGpuFans(tuning, gpus, blockChanged);
        }
    }

    /// <summary>Retires every fan of the live instance and terminates ADLX, so the next <see cref="TryCreate"/> starts from a clean system. Caller holds <see cref="Sync"/>.</summary>
    private static void TerminateLive()
    {
        _live?.RetireAll();
        _live = null;
        if (!_initialized) return;
        _initialized = false;
        if (_terminateFn == 0) return;
        AdlxInitGuard.Mark("ADLXTerminate");
        var rc = ((delegate* unmanaged[Cdecl]<int>)_terminateFn)();
        // ORPHAN_OBJECTS is the normal answer: the interfaces taken from the system are never released.
        if (!Adlx.Succeeded(rc) && !Adlx.IsDead(rc)) ServiceLog.Warn($"[amd-fan] ADLXTerminate failed ({Adlx.Name(rc)})");
    }

    /// <summary>Drops this instance and terminates ADLX under the crash guard; open fans refuse writes from here on.</summary>
    public void Shutdown()
    {
        var waitStart = Stopwatch.GetTimestamp();
        lock (Sync)
        {
            AdlxSync.RecordWait(isLhm: false, waitStart);
            using (AdlxInitGuard.Scope("Shutdown"))
            {
                RetireAll();
                if (ReferenceEquals(_live, this)) TerminateLive();
            }
        }
    }

    private void RetireAll()
    {
        foreach (var fan in _opened.Values) fan.Retire();
        _opened.Clear();
    }

    /// <summary>The fan writer for the GPU whose PNP id LibreHardwareMonitor reports, or null when ADLX cannot tune its fan.</summary>
    public AdlxGpuFan? Find(string lhmPnp, out bool pnpMatched, out bool tunable)
    {
        var waitStart = Stopwatch.GetTimestamp();
        lock (Sync)
        {
            AdlxSync.RecordWait(isLhm: false, waitStart);
            using (AdlxInitGuard.Scope("Find"))
            {
                var gpu = _gpus.FirstOrDefault(g => PnpMatches(g.Pnp, lhmPnp));
                pnpMatched = gpu is not null;
                tunable = gpu is { FanTuning: true };
                if (gpu is null || !gpu.FanTuning)
                {
                    ServiceLog.Info($"[amd-fan] no ADLX fan tuning for {lhmPnp} ({(gpu is null ? "no PNP match" : $"'{gpu.Name}' unsupported")}); keeping the Overdrive5 path");
                    return null;
                }

                if (_opened.TryGetValue(gpu.Ptr, out var opened)) return opened;
                var fan = AdlxGpuFan.TryOpen(_tuning, gpu.Ptr, gpu.Name, gpu.Pnp, _blockChanged);
                if (fan is not null) _opened[gpu.Ptr] = fan;
                return fan;
            }
        }
    }

    private static bool PnpMatches(string a, string b) =>
        a.Length > 0 && b.Length > 0
        && (a.Contains(b, StringComparison.OrdinalIgnoreCase) || b.Contains(a, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// One card's fan through IADLXManualFanTuning. A duty is written as a fail-safe curve; the
/// curve and Zero RPM state found at takeover are persisted until they are handed back.
/// </summary>
internal sealed unsafe class AdlxGpuFan
{
    private readonly nint _fan;  // IADLXManualFanTuning*
    private readonly nint _fan1; // IADLXManualFanTuning1*, 0 when the driver predates it
    private readonly string _name;
    private readonly string _pnp;
    private readonly AdlxFanCurve.Range _speed;
    private readonly AdlxFanCurve.Range _temp;
    private readonly bool _zeroRpmSupported;
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private readonly AdlxFanWritePolicy _writePolicy = new();

    private bool _takenOver;
    private (int Speed, int Temp)[] _saved = Array.Empty<(int, int)>();
    private bool? _savedZeroRpm;
    private int? _duty;
    private long? _releaseRetryAtMs;
    private volatile bool _releaseRequested; // set without Sync by a TryRelease that timed out
    private volatile bool _retired;

    private AdlxGpuFan(nint fan, nint fan1, string name, string pnp, AdlxFanCurve.Range speed, AdlxFanCurve.Range temp, bool zeroRpmSupported, Action blockChanged)
    {
        _block = new FanControlBlock(blockChanged);
        _fan = fan;
        _fan1 = fan1;
        _name = name;
        _pnp = pnp;
        _speed = speed;
        _temp = temp;
        _zeroRpmSupported = zeroRpmSupported;
    }

    /// <summary>A <see cref="FanControlBlocks"/> value while the driver refuses writes; cleared by the next accepted curve or a release.</summary>
    public string? ControlBlocked => _block.Value;

    private readonly FanControlBlock _block;
    private long _blockedRetryAtMs;

    /// <summary>True once its ADLX instance was terminated; the object never calls ADLX again and the takeover file is left for the reopened card.</summary>
    public bool Retired => _retired;

    /// <summary>Caller holds <see cref="AdlxGpuFans.Sync"/>.</summary>
    internal void Retire()
    {
        _retired = true;
        Dead = true;
        _writePolicy.Reset();
        _block.Set(FanControlBlocks.AmdDriverUnavailable);
    }

    /// <summary>The duty Nexus last commanded, or null while the driver's own curve is in charge.</summary>
    public int? Duty
    {
        get { lock (AdlxGpuFans.Sync) return _takenOver ? _duty : null; }
    }

    /// <summary>Caller holds <see cref="AdlxGpuFans.Sync"/>.</summary>
    internal static AdlxGpuFan? TryOpen(nint tuning, nint gpu, string name, string pnp, Action blockChanged)
    {
        nint ifc = 0;
        AdlxInitGuard.Mark("GetManualFanTuning");
        var rc = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Adlx.Slot(tuning, 16))(tuning, gpu, &ifc); // GetManualFanTuning
        if (!Adlx.Succeeded(rc) || ifc == 0)
        {
            ServiceLog.Warn($"[amd-fan] '{name}': GetManualFanTuning failed ({Adlx.Name(rc)})");
            return null;
        }
        var fan = Adlx.Query(ifc, "IADLXManualFanTuning");
        var fan1 = Adlx.Query(ifc, "IADLXManualFanTuning1");
        Adlx.Release(ifc);

        Adlx.IntRange speed = default, temp = default;
        AdlxInitGuard.Mark("GetFanTuningRanges");
        rc = fan == 0 ? -1 : ((delegate* unmanaged[Stdcall]<nint, Adlx.IntRange*, Adlx.IntRange*, int>)Adlx.Slot(fan, 3))(fan, &speed, &temp); // GetFanTuningRanges
        if (!Adlx.Succeeded(rc))
        {
            ServiceLog.Warn($"[amd-fan] '{name}': {(fan == 0 ? "IADLXManualFanTuning unavailable" : $"GetFanTuningRanges failed ({Adlx.Name(rc)})")}");
            if (fan != 0) Adlx.Release(fan);
            if (fan1 != 0) Adlx.Release(fan1);
            return null;
        }
        byte zeroSupported = 0;
        AdlxInitGuard.Mark("IsSupportedZeroRPM");
        rc = ((delegate* unmanaged[Stdcall]<nint, byte*, int>)Adlx.Slot(fan, 8))(fan, &zeroSupported); // IsSupportedZeroRPM

        var result = new AdlxGpuFan(fan, fan1, name, pnp,
            new AdlxFanCurve.Range(speed.Min, speed.Max, speed.Step),
            new AdlxFanCurve.Range(temp.Min, temp.Max, temp.Step),
            Adlx.Succeeded(rc) && zeroSupported != 0, blockChanged);
        AdlxInitGuard.Mark("TryOpen:ReadCurve");
        ServiceLog.Info($"[amd-fan] '{name}': speed {speed.Min}-{speed.Max}% step {speed.Step}, temp {temp.Min}-{temp.Max}C step {temp.Step}, zeroRpm supported={result._zeroRpmSupported} on={ReadZeroRpm(fan, 9)}, curve {Describe(result.ReadCurve(fan, 4))}");
        result.RecoverLeftover();
        return result;
    }

    /// <summary>Hands back a curve a previous run took and never released (crash, kill, power loss).</summary>
    private void RecoverLeftover()
    {
        var saved = AdlxTakeovers.Load(_pnp, out var zeroRpm);
        if (saved is null) return;
        _takenOver = true;
        _saved = saved;
        _savedZeroRpm = zeroRpm;
        ServiceLog.Info($"[amd-fan] '{_name}': a previous run left the fan taken over; restoring {Describe(saved)}");
        Release();
    }

    /// <summary>False when ADLX refused the write; the fan is never taken unless its curve could be saved first.</summary>
    public bool SetDuty(int duty)
    {
        var waitStart = Stopwatch.GetTimestamp();
        lock (AdlxGpuFans.Sync)
        {
            AdlxSync.RecordWait(isLhm: false, waitStart);
            if (_retired)
            {
                return false;
            }
            var snappedSpeed = AdlxFanCurve.Speed(duty, _speed);
            var wantZero = duty == 0;
            var now = Environment.TickCount64;
            if (_takenOver)
            {
                var decision = _writePolicy.DecideSetDuty(snappedSpeed, wantZero, _zeroRpmSupported, _block.Value is not null, now);
                if (decision == AdlxFanWritePolicy.SteadyAction.Skip)
                {
                    _duty = duty;
                    _releaseRetryAtMs = null;
                    _releaseRequested = false;
                    return true;
                }
                if (decision == AdlxFanWritePolicy.SteadyAction.DriftCheck)
                {
                    using (AdlxInitGuard.Scope("DriftCheck"))
                    {
                        if (!HasDrifted(now))
                        {
                            _duty = duty;
                            _releaseRetryAtMs = null;
                            _releaseRequested = false;
                            return true;
                        }
                    }
                }
            }
            using (AdlxInitGuard.Scope("SetDuty"))
            {
                if (!_takenOver)
                {
                    AdlxInitGuard.Mark("SetDuty:TakeOver");
                    if (!TakeOver())
                    {
                        return false;
                    }
                }
                _duty = duty;
                _releaseRetryAtMs = null;
                _releaseRequested = false;

                // Zero RPM stops the fan below the driver's threshold whatever the curve says.
                var zeroOk = true;
                if (_writePolicy.ShouldWriteZeroRpm(wantZero, _zeroRpmSupported))
                {
                    zeroOk = WriteZeroRpm(wantZero);
                    if (zeroOk)
                    {
                        _writePolicy.RecordZeroRpmWritten(wantZero);
                    }
                    else
                    {
                        _writePolicy.RecordZeroRpmFailed();
                    }
                }
                var writeResult = WriteCurve("set", null, snappedSpeed, markSubOps: false, out var pointCount);
                if (writeResult == Write.Ok)
                {
                    if (zeroOk)
                    {
                        _writePolicy.RecordWriteSucceeded("set", snappedSpeed, pointCount, now);
                    }
                    else
                    {
                        _writePolicy.RecordCurveFailed();
                    }
                    return zeroOk;
                }
                _writePolicy.RecordCurveFailed();
                return false;
            }
        }
    }

    private bool HasDrifted(long now)
    {
        AdlxBreadcrumb.WriteOp("drift:ReadCurve");
        var currentCurve = ReadCurve(_fan, 4);
        bool? currentZero = null;
        if (_zeroRpmSupported)
        {
            AdlxBreadcrumb.WriteOp("drift:ReadZeroRPM");
            currentZero = ReadZeroRpm(_fan, 9);
        }
        if (!_writePolicy.HasDrifted(currentCurve, currentZero, _zeroRpmSupported, _speed, _temp))
        {
            _writePolicy.RecordDriftCheckOk(now);
            return false;
        }
        _writePolicy.Invalidate();
        ServiceLog.Info($"[amd-fan] '{_name}': driver fan state drifted (curve {Describe(currentCurve)}, zeroRpm={currentZero?.ToString() ?? "n/a"}); re-asserting");
        return true;
    }

    private bool TakeOver()
    {
        AdlxBreadcrumb.WriteOp("takeover:ReadCurve");
        var saved = ReadCurve(_fan, 4); // GetFanTuningStates
        if (saved is null)
        {
            WarnOnce("takeover", "current curve unreadable; not taking the fan");
            return false;
        }
        bool? zeroRpm = null;
        if (_zeroRpmSupported)
        {
            AdlxBreadcrumb.WriteOp("takeover:ReadZeroRPM");
            zeroRpm = ReadZeroRpm(_fan, 9); // GetZeroRPMState
        }
        if (!AdlxTakeovers.Save(_pnp, saved, zeroRpm))
        {
            WarnOnce("takeover:save", "saving the current curve failed; not taking the fan");
            return false;
        }
        _saved = saved;
        _savedZeroRpm = zeroRpm;
        _takenOver = true;
        _writePolicy.OnTakeOver(zeroRpm);
        ServiceLog.Info($"[amd-fan] '{_name}': taking over the fan, saved curve {Describe(_saved)} zeroRpm={_savedZeroRpm?.ToString() ?? "n/a"}");
        return true;
    }

    /// <summary>Restores the saved curve. False keeps the fan taken over and schedules <see cref="RetryPending"/>.</summary>
    public bool Release()
    {
        var waitStart = Stopwatch.GetTimestamp();
        lock (AdlxGpuFans.Sync)
        {
            AdlxSync.RecordWait(isLhm: false, waitStart);
            using (AdlxInitGuard.Scope("Release"))
            {
                if (!_takenOver || _retired) return true;
                // Released from here on, whatever the driver does: a calibration lease must not re-take the old duty.
                _duty = null;
                var zeroRpm = _savedZeroRpm;
                var result = WriteCurve("restore", _saved, 0, markSubOps: true, out _);
                // A driver update can change the point count or ranges, so the snapshot never fits again.
                if (result == Write.Unfit && _fan1 != 0)
                {
                    AdlxInitGuard.Mark("Release:GetDefaultFanTuningStates");
                    if (ReadCurve(_fan1, 23) is { } defaults) // GetDefaultFanTuningStates
                    {
                        WarnOnce("restore:defaults", "saved curve no longer fits the driver; restoring the driver's default curve");
                        result = WriteCurve("restore-defaults", defaults, 0, markSubOps: true, out _);
                        AdlxBreadcrumb.WriteOp("restore:GetDefaultZeroRPMState");
                        zeroRpm = ReadZeroRpm(_fan1, 27) ?? zeroRpm; // GetDefaultZeroRPMState
                    }
                }
                if (result == Write.Unfit)
                {
                    ServiceLog.Warn($"[amd-fan] '{_name}': no curve the driver accepts is left to restore; reset fan tuning in Radeon Software");
                    if (_zeroRpmSupported && zeroRpm is bool restore)
                    {
                        AdlxInitGuard.Mark("Release:SetZeroRPMState");
                        WriteZeroRpm(restore);
                    }
                    AdlxTakeovers.Clear(_pnp);
                    Forget();
                    return false;
                }
                if (result != Write.Ok)
                {
                    _releaseRetryAtMs = Environment.TickCount64 + RetryMs;
                    return false;
                }
                if (_zeroRpmSupported && zeroRpm is bool z)
                {
                    AdlxInitGuard.Mark("Release:SetZeroRPMState");
                    if (!WriteZeroRpm(z))
                    {
                        _releaseRetryAtMs = Environment.TickCount64 + RetryMs;
                        return false;
                    }
                }

                AdlxTakeovers.Clear(_pnp);
                ServiceLog.Info($"[amd-fan] '{_name}': released, curve {Describe(_saved)} zeroRpm={_savedZeroRpm?.ToString() ?? "n/a"}");
                Forget();
                return true;
            }
        }
    }

    /// <summary>
    /// Service stop, for a card whose <see cref="Release"/> did not land: the retry that would finish it dies with the
    /// process, so the curve is set to <paramref name="duty"/> rather than left on a lower one. True when the card was already released or the write landed; false when the lock stayed busy for <paramref name="wait"/> or the write was refused.
    /// </summary>
    public bool TryHoldSafeDuty(int duty, TimeSpan wait)
    {
        if (!Monitor.TryEnter(AdlxGpuFans.Sync, wait)) return false;
        try { return !_takenOver || SetDuty(duty); }
        finally { Monitor.Exit(AdlxGpuFans.Sync); }
    }

    /// <summary><see cref="Release"/> that gives up after <paramref name="wait"/> when another ADLX call holds the lock, leaving it to <see cref="RetryPending"/>.</summary>
    public bool TryRelease(TimeSpan wait)
    {
        if (!Monitor.TryEnter(AdlxGpuFans.Sync, wait))
        {
            _releaseRequested = true;
            AdlxInitGuard.NoteSkippedRelease();
            return false;
        }
        try { return Release(); }
        finally { Monitor.Exit(AdlxGpuFans.Sync); }
    }

    private void Forget()
    {
        _takenOver = false;
        _duty = null;
        _saved = Array.Empty<(int, int)>();
        _savedZeroRpm = null;
        _releaseRetryAtMs = null;
        _writePolicy.Reset();
        _block.Set(null);
    }

    private const int RetryMs = 10_000;

    /// <summary>
    /// Retries a release that failed, so a fan handed back by the guard or the user does not stay
    /// on Nexus's curve, and re-applies the last duty while the driver refuses writes: a Manual
    /// fan has no engine tick to retry it once the user fixes AMD Software.
    /// </summary>
    public void RetryPending()
    {
        // Every fan-channel read lands here; a busy ADLX skips this round instead of stalling the read.
        if (!Monitor.TryEnter(AdlxGpuFans.Sync)) return;
        try
        {
            if (_retired) return;
            var now = Environment.TickCount64;
            if (_releaseRequested || (_releaseRetryAtMs is long at && now >= at))
            {
                _releaseRequested = false;
                Release();
            }
            else if (_block.Value is not null && _takenOver && _duty is int duty && now >= _blockedRetryAtMs)
            {
                _blockedRetryAtMs = now + RetryMs;
                SetDuty(duty);
            }
            else if (_block.Value is null && _takenOver && _duty is int steadyDuty && _writePolicy.IsDriftCheckDue(blocked: false, now))
            {
                bool drifted;
                using (AdlxInitGuard.Scope("DriftCheck"))
                {
                    drifted = HasDrifted(now);
                }
                if (drifted)
                {
                    SetDuty(steadyDuty);
                }
            }
        }
        finally
        {
            Monitor.Exit(AdlxGpuFans.Sync);
        }
    }

    private enum Write { Ok, Refused, Unfit }

    /// <summary>Writes <paramref name="points"/>, or a fail-safe curve at <paramref name="flatSpeed"/> when null.</summary>
    private Write WriteCurve(string op, (int Speed, int Temp)[]? points, int flatSpeed, bool markSubOps, out int pointCount)
    {
        pointCount = 0;
        // The empty list is the ADLX sample's path; the current-states list is the fallback when its setters do not stick.
        foreach (var source in new[] { 5, 4 }) // GetEmptyFanTuningStates, GetFanTuningStates
        {
            nint list = 0;
            AdlxBreadcrumb.WriteOp($"{op}:GetStates");
            if (markSubOps) { AdlxInitGuard.Mark($"{op}:GetStates"); }
            var rc = Adlx.GetOut(_fan, source, &list);
            if (!Check(rc) || list == 0)
            {
                WarnOnce($"{op}:list:{source}:{rc}", $"{op}: fan tuning state list (slot {source}) unavailable ({Adlx.Name(rc)})");
                return Write.Refused;
            }
            try
            {
                var count = (int)((delegate* unmanaged[Stdcall]<nint, uint>)Adlx.Slot(list, 3))(list); // Size
                points ??= AdlxFanCurve.FailSafe(flatSpeed, _speed, _temp, count);
                if (points.Length != count)
                {
                    WarnOnce($"{op}:count", $"{op}: curve has {points.Length} points, driver expects {count}");
                    return Write.Unfit;
                }
                AdlxBreadcrumb.WriteOp($"{op}:Fill");
                if (markSubOps) { AdlxInitGuard.Mark($"{op}:Fill"); }
                if (!Fill(op, source, list, points)) continue;

                // IsValidFanTuningStates reports index 0 for the driver's own curve on an RX 9070 XT (ADLX 1.5),
                // so only its result code gates; SetFanTuningStates validates again.
                var invalidIndex = -1;
                AdlxBreadcrumb.WriteOp($"{op}:IsValidFanTuningStates");
                if (markSubOps) { AdlxInitGuard.Mark($"{op}:IsValidFanTuningStates"); }
                rc = ((delegate* unmanaged[Stdcall]<nint, nint, int*, int>)Adlx.Slot(_fan, 6))(_fan, list, &invalidIndex); // IsValidFanTuningStates
                if (!Check(rc))
                {
                    WarnOnce($"{op}:valid:{rc}", $"{op}: IsValidFanTuningStates failed ({Adlx.Name(rc)})");
                    return Write.Refused;
                }
                if (invalidIndex != -1) InfoOnce($"{op}:index:{invalidIndex}", $"{op}: IsValidFanTuningStates reports index {invalidIndex} for {Describe(points)}; applying");

                AdlxBreadcrumb.WriteOp($"{op}:SetFanTuningStates");
                if (markSubOps) { AdlxInitGuard.Mark($"{op}:SetFanTuningStates"); }
                rc = ((delegate* unmanaged[Stdcall]<nint, nint, int>)Adlx.Slot(_fan, 7))(_fan, list); // SetFanTuningStates
                if (!Check(rc))
                {
                    NoteAutoTuning(rc);
                    WarnOnce($"{op}:set:{rc}", rc == Adlx.ResetNeeded
                        ? $"{op}: refused while AMD Software's automatic GPU tuning is on; set its GPU tuning to Custom"
                        : $"{op}: SetFanTuningStates {Describe(points)} failed ({Adlx.Name(rc)})");
                    return rc == Adlx.InvalidArgs ? Write.Unfit : Write.Refused;
                }
                _block.Set(null);
                pointCount = count;
                if (_writePolicy.ShouldVerifyReadBack(op, markSubOps))
                {
                    AdlxBreadcrumb.WriteOp($"{op}:ReadBack");
                    if (markSubOps) { AdlxInitGuard.Mark($"{op}:ReadBack"); }
                    var applied = ReadCurve(_fan, 4); // GetFanTuningStates
                    InfoOnce($"{op}:applied", $"{op}: wrote {Describe(points)} via list {source}, driver reports {Describe(applied)}");
                    if (applied is not null && !applied.SequenceEqual(points))
                        WarnOnce($"{op}:mismatch", $"{op}: wrote {Describe(points)}, driver reports {Describe(applied)}");
                }
                return Write.Ok;
            }
            finally
            {
                Adlx.Release(list);
            }
        }
        WarnOnce($"{op}:setters", $"{op}: fan tuning states ignore SetFanSpeed/SetTemperature on both lists");
        return Write.Refused;
    }

    /// <summary>Sets every state and reads it back; false when a setter fails or its value does not stick.</summary>
    private bool Fill(string op, int source, nint list, (int Speed, int Temp)[] points)
    {
        for (var i = 0; i < points.Length; i++)
        {
            nint state = 0;
            var rc = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Adlx.Slot(list, 11))(list, (uint)i, &state); // At_ManualFanTuningStateList
            if (!Check(rc) || state == 0)
            {
                WarnOnce($"{op}:at:{source}:{rc}", $"{op}: state {i} of list {source} unavailable ({Adlx.Name(rc)})");
                return false;
            }
            var speedRc = ((delegate* unmanaged[Stdcall]<nint, int, int>)Adlx.Slot(state, 4))(state, points[i].Speed); // SetFanSpeed
            var tempRc = ((delegate* unmanaged[Stdcall]<nint, int, int>)Adlx.Slot(state, 6))(state, points[i].Temp); // SetTemperature
            int speed = 0, temp = 0;
            ((delegate* unmanaged[Stdcall]<nint, int*, int>)Adlx.Slot(state, 3))(state, &speed); // GetFanSpeed
            ((delegate* unmanaged[Stdcall]<nint, int*, int>)Adlx.Slot(state, 5))(state, &temp); // GetTemperature
            Adlx.Release(state);
            if (!Adlx.Succeeded(speedRc) || !Adlx.Succeeded(tempRc) || speed != points[i].Speed || temp != points[i].Temp)
            {
                WarnOnce($"{op}:fill:{source}", $"{op}: list {source} state {i}: SetFanSpeed {Adlx.Name(speedRc)}, SetTemperature {Adlx.Name(tempRc)}, wrote {points[i].Speed}%@{points[i].Temp}C, reads {speed}%@{temp}C");
                return false;
            }
        }
        return true;
    }

    private bool WriteZeroRpm(bool on)
    {
        AdlxBreadcrumb.WriteOp(on ? "SetZeroRPMState:on" : "SetZeroRPMState:off");
        var rc = ((delegate* unmanaged[Stdcall]<nint, byte, int>)Adlx.Slot(_fan, 10))(_fan, on ? (byte)1 : (byte)0); // SetZeroRPMState
        if (Check(rc)) return true;
        WarnOnce($"zero:{on}:{rc}", $"SetZeroRPMState({on}) failed ({Adlx.Name(rc)})");
        return false;
    }

    // RESET_NEEDED is ADLX's answer while AMD Software's one-click automatic tuning is on. Only a
    // refused curve sets the block: the curve is what the fan follows.
    private void NoteAutoTuning(int rc)
    {
        if (rc != Adlx.ResetNeeded) return;
        _block.Set(FanControlBlocks.AmdAutoTuning);
        _blockedRetryAtMs = Environment.TickCount64 + RetryMs;
    }

    /// <summary>True when ADLX was torn down under this object (OS shutdown, driver reset); the provider then reopens the card.</summary>
    public bool Dead { get; private set; }

    private bool Check(int rc)
    {
        if (Adlx.IsDead(rc)) Dead = true;
        return Adlx.Succeeded(rc);
    }

    private (int Speed, int Temp)[]? ReadCurve(nint obj, int slot)
    {
        nint list = 0;
        var rc = Adlx.GetOut(obj, slot, &list);
        if (!Check(rc) || list == 0)
        {
            WarnOnce($"read:{slot}:{rc}", $"reading fan curve (slot {slot}) failed ({Adlx.Name(rc)})");
            return null;
        }
        try
        {
            var count = (int)((delegate* unmanaged[Stdcall]<nint, uint>)Adlx.Slot(list, 3))(list); // Size
            var points = new (int Speed, int Temp)[count];
            for (var i = 0; i < count; i++)
            {
                nint state = 0;
                rc = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Adlx.Slot(list, 11))(list, (uint)i, &state); // At_ManualFanTuningStateList
                if (!Adlx.Succeeded(rc) || state == 0) return null;
                int speed = 0, temp = 0;
                ((delegate* unmanaged[Stdcall]<nint, int*, int>)Adlx.Slot(state, 3))(state, &speed); // GetFanSpeed
                ((delegate* unmanaged[Stdcall]<nint, int*, int>)Adlx.Slot(state, 5))(state, &temp); // GetTemperature
                Adlx.Release(state);
                points[i] = (speed, temp);
            }
            return points.Length > 0 ? points : null;
        }
        finally
        {
            Adlx.Release(list);
        }
    }

    private static bool? ReadZeroRpm(nint obj, int slot)
    {
        byte on = 0;
        var rc = ((delegate* unmanaged[Stdcall]<nint, byte*, int>)Adlx.Slot(obj, slot))(obj, &on);
        return Adlx.Succeeded(rc) ? on != 0 : null;
    }

    private void WarnOnce(string key, string message)
    {
        if (_warned.Add(key)) ServiceLog.Warn($"[amd-fan] '{_name}': {message}");
    }

    private void InfoOnce(string key, string message)
    {
        if (_warned.Add(key)) ServiceLog.Info($"[amd-fan] '{_name}': {message}");
    }

    private static string Describe((int Speed, int Temp)[]? points) =>
        points is null ? "unreadable" : string.Join(" ", points.Select(p => $"{p.Speed}%@{p.Temp}C"));
}

/// <summary>
/// Curves Nexus has taken over, one line per card (PNP id, Zero RPM, points), kept on disk
/// until handed back: a driver keeps a curve set through ADLX after the process dies.
/// Callers hold <see cref="AdlxGpuFans.Sync"/>.
/// </summary>
internal static class AdlxTakeovers
{
    private static string FilePath => Path.Combine(NexusDataPaths.NexusRoot(), "amd-gpu-fan-takeover.txt");

    public static (int Speed, int Temp)[]? Load(string pnp, out bool? zeroRpm)
    {
        zeroRpm = null;
        foreach (var line in ReadLines() ?? Array.Empty<string>())
        {
            var parts = line.Split('\t');
            if (parts.Length != 3 || parts[0] != pnp) continue;
            var points = new List<(int, int)>();
            foreach (var point in parts[2].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = point.Split('@');
                if (pair.Length != 2 || !int.TryParse(pair[0], out var speed) || !int.TryParse(pair[1], out var temp)) return null;
                points.Add((speed, temp));
            }
            zeroRpm = parts[1] switch { "1" => true, "0" => false, _ => null };
            return points.Count > 0 ? points.ToArray() : null;
        }
        return null;
    }

    public static bool Save(string pnp, (int Speed, int Temp)[] curve, bool? zeroRpm)
    {
        var zero = zeroRpm switch { true => "1", false => "0", null => "-" };
        return ReadLines() is { } lines
            && Write(lines.Where(l => !l.StartsWith(pnp + "\t", StringComparison.Ordinal))
                .Append($"{pnp}\t{zero}\t{string.Join(" ", curve.Select(p => $"{p.Speed}@{p.Temp}"))}"));
    }

    public static void Clear(string pnp)
    {
        if (ReadLines() is { } lines) Write(lines.Where(l => !l.StartsWith(pnp + "\t", StringComparison.Ordinal)));
    }

    /// <summary>Null when the file exists but cannot be read, so no caller rewrites it from nothing.</summary>
    private static string[]? ReadLines()
    {
        try { return File.Exists(FilePath) ? File.ReadAllLines(FilePath) : Array.Empty<string>(); }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[amd-fan] reading {FilePath} failed: {ex.Message}");
            return null;
        }
    }

    private static bool Write(IEnumerable<string> lines)
    {
        try
        {
            var content = string.Join("\n", lines);
            if (content.Length == 0)
            {
                File.Delete(FilePath);
                return true;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            AtomicJsonFile.Write(FilePath, content + "\n");
            return true;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[amd-fan] writing {FilePath} failed: {ex.Message}");
            return false;
        }
    }
}

internal static unsafe class Adlx
{
    // ADLX_RESULT (ADLXDefines.h).
    internal const int InvalidArgs = 4;
    internal const int ResetNeeded = 18;

    private static readonly string[] Names =
    {
        "OK", "ALREADY_ENABLED", "ALREADY_INITIALIZED", "FAIL", "INVALID_ARGS", "BAD_VER",
        "UNKNOWN_INTERFACE", "TERMINATED", "ADL_INIT_ERROR", "NOT_FOUND", "INVALID_OBJECT",
        "ORPHAN_OBJECTS", "NOT_SUPPORTED", "PENDING_OPERATION", "GPU_INACTIVE", "GPU_IN_USE",
        "TIMEOUT_OPERATION", "NOT_ACTIVE", "RESET_NEEDED",
    };

    [StructLayout(LayoutKind.Sequential)]
    internal struct IntRange
    {
        public int Min;
        public int Max;
        public int Step;
    }

    /// <summary>ADLX_SUCCEEDED: OK, ALREADY_ENABLED and ALREADY_INITIALIZED all count as success.</summary>
    internal static bool Succeeded(int rc) => rc is 0 or 1 or 2;

    /// <summary>TERMINATED, INVALID_OBJECT, ORPHAN_OBJECTS: every interface from this ADLX instance is unusable.</summary>
    internal static bool IsDead(int rc) => rc is 7 or 10 or 11;

    internal static string Name(int rc) => rc >= 0 && rc < Names.Length ? Names[rc] : rc.ToString();

    internal static nint Slot(nint obj, int index) => (*(nint**)obj)[index];

    internal static int GetOut(nint obj, int slot, nint* result) =>
        ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(obj, slot))(obj, result);

    /// <summary>IADLXInterface::Release (slot 1).</summary>
    internal static void Release(nint obj) => ((delegate* unmanaged[Stdcall]<nint, int>)Slot(obj, 1))(obj);

    /// <summary>IADLXInterface::QueryInterface (slot 2); 0 when the object does not implement <paramref name="iid"/>.</summary>
    internal static nint Query(nint obj, string iid)
    {
        nint result = 0;
        fixed (char* id = iid)
        {
            var rc = ((delegate* unmanaged[Stdcall]<nint, char*, nint*, int>)Slot(obj, 2))(obj, id, &result);
            return Succeeded(rc) ? result : 0;
        }
    }

    internal static string GetString(nint obj, int slot)
    {
        byte* value = null;
        var rc = ((delegate* unmanaged[Stdcall]<nint, byte**, int>)Slot(obj, slot))(obj, &value);
        return Succeeded(rc) && value != null ? Marshal.PtrToStringUTF8((nint)value) ?? "" : "";
    }
}
