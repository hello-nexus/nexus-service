using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nexus.Service.Peripherals.Hyte.Np50;

namespace Nexus.Service.Peripherals.Corsair.Galleon;

/// <summary>The 8-color still a user previews; <see cref="GalleonSdHub.SaveStill"/> writes these exact layers.</summary>
public sealed record GalleonStillCapture(string Token, RgbColor[] Frame, List<GalleonQuantLayer> Layers);

public enum GalleonStillCaptureError { None, NotConnected, NotLive, AllOff }

public enum GalleonStillSaveResult { Saved, Unchanged, Busy, NotConnected, Expired, NotLive, ForeignHost, WriteCap, WriteFailed }

// Saving on plus an animated look: the look streams live and the keyboard keeps a still written only on the user's confirm.
public sealed partial class GalleonSdHub
{
    // A live frame older than this is not what the keys show (blackout, no effect, writer stalled).
    private const double LiveFrameFreshMs = 1000;

    private RgbColor[]? _liveFrame;
    private long _liveChangedStamp;
    private long _liveSeenStamp;
    private GalleonStillCapture? _still;
    private int _stillBusy;

    /// <summary>True while a still is being written.</summary>
    internal bool StillSaveInProgress => Volatile.Read(ref _stillBusy) != 0;

    /// <summary>Enters the animated state at once for a look known to animate, before any frame has had time to change.</summary>
    public void MarkAnimated()
    {
        lock (_io)
        {
            // Saving can turn on straight into a live look; the cycle starts here so turning it off still undoes a saved still.
            if (_slot is { SavingCycle: false } slot)
            {
                slot.SavingCycle = true;
                slot.Ob.BeginSaved();
            }
        }
        SetBlocked(SavedBlockedAnimated, onlyIfClear: true);
    }

    /// <summary>Writer tick while an animated look streams live with saving on: holds the frame for a still. Unless <paramref name="lookAnimates"/>, a frame that holds still for the save debounce ends the animated state so saved mode resumes; a paused animated look never does.</summary>
    public void NoteLiveFrame(ReadOnlySpan<RgbColor> frame, bool lookAnimates)
    {
        lock (_io)
        {
            var now = _clock();
            if (_liveFrame is null || _liveFrame.Length != frame.Length)
            {
                _liveFrame = frame.ToArray();
                _liveChangedStamp = now;
            }
            else if (!frame.SequenceEqual(_liveFrame))
            {
                frame.CopyTo(_liveFrame);
                _liveChangedStamp = now;
            }
            _liveSeenStamp = now;
            if (!lookAnimates && StampsToMs(now - _liveChangedStamp) >= DebounceMs) ClearAnimatedBlock();
        }
    }

    /// <summary>Ends the animated state when there is no effect to stream; saved mode then holds whatever the keyboard has.</summary>
    public void EndAnimated()
    {
        lock (_io) _liveFrame = null;
        ClearAnimatedBlock();
    }

    /// <summary>Reduces the frame on the keys now to the layers a save would write. Replaces any earlier capture.</summary>
    public GalleonStillCapture? CaptureStill(out GalleonStillCaptureError error)
    {
        lock (_io)
        {
            error = GalleonStillCaptureError.None;
            if (_slot is null)
            {
                error = GalleonStillCaptureError.NotConnected;
                return null;
            }
            if (SavedBlockedReason != SavedBlockedAnimated || _liveFrame is null || StampsToMs(_clock() - _liveSeenStamp) > LiveFrameFreshMs)
            {
                error = GalleonStillCaptureError.NotLive;
                return null;
            }
            var frame = _liveFrame.ToArray();
            var layers = GalleonSdOnboardCodec.Quantize(frame, keepCommon: true);
            // Zero layers would delete every stored layer.
            if (layers.Count == 0)
            {
                error = GalleonStillCaptureError.AllOff;
                return null;
            }
            _still = new GalleonStillCapture(Guid.NewGuid().ToString("n"), frame, layers);
            return _still;
        }
    }

    /// <summary>Writes the capture named by <paramref name="token"/> in one onboard transaction. A second call while one runs returns <see cref="GalleonStillSaveResult.Busy"/>.</summary>
    public GalleonStillSaveResult SaveStill(string token)
    {
        if (Interlocked.CompareExchange(ref _stillBusy, 1, 0) != 0) return GalleonStillSaveResult.Busy;
        try
        {
            lock (_io)
            {
                var slot = _slot;
                if (slot is null) return GalleonStillSaveResult.NotConnected;
                var still = _still;
                if (still is null || still.Token != token) return GalleonStillSaveResult.Expired;
                // The look turned static after the preview: saved colors own the keyboard again.
                if (SavedBlockedReason != SavedBlockedAnimated) return GalleonStillSaveResult.NotLive;
                if (slot.NegotiationFailures > 0 || slot.ForeignHandle || IsAnotherAppActive) return GalleonStillSaveResult.ForeignHost;
                var ob = slot.Ob;
                if (ob.LastLayers is not null && SameLayers(still.Layers, ob.LastLayers))
                {
                    _still = null;
                    return GalleonStillSaveResult.Unchanged;
                }
                if (!CapAllows(ob, _clock(), record: true)) return GalleonStillSaveResult.WriteCap;

                // Same starting state as a saved-colors write: the board back in hardware mode, out of the live stream.
                // The switch waits for its own reply; the board answers in order, so nothing older is owed once it is in.
                if (slot.ModeTouched || slot.SoftwareMode)
                {
                    slot.HardwareHeld = ReleaseLocked(slot, SlowReplyMs);
                    if (!slot.HardwareHeld) return GalleonStillSaveResult.WriteFailed;
                    if (slot.ParsedReplyLength > 0) slot.TimedOutReplies.Clear();
                }
                // A still's steps wait out the slow window: a create or commit can take the board about half a second, and a fast reply ends the wait at once.
                var bodies = still.Layers.Select(GalleonSdOnboardCodec.BuildLayerBody).ToList();
                ob.ReRun = false;
                var ok = RunOnboardTx(slot, "still", () => UpdateTxBody(slot, bodies, freshLayers: true), StillTxBudgetMs, SlowReplyMs);
                // A profile switch undid the old layers first; the still goes onto the active profile now.
                if (ok && ob.ReRun)
                {
                    if (!CapAllows(ob, _clock(), record: true)) return GalleonStillSaveResult.WriteCap;
                    ob.ReRun = false;
                    ok = RunOnboardTx(slot, "still", () => UpdateTxBody(slot, bodies, freshLayers: true), StillTxBudgetMs, SlowReplyMs) && !ob.ReRun;
                }
                if (!ok) return GalleonStillSaveResult.WriteFailed;
                ob.LastLayers = still.Layers;
                _still = null;
                return GalleonStillSaveResult.Saved;
            }
        }
        finally
        {
            Volatile.Write(ref _stillBusy, 0);
        }
    }

    // Under _io as saved mode resumes from a live run: a frame that already held still keeps its age, so the debounce is unchanged.
    private void SeedFromLiveLocked(Slot slot, ReadOnlySpan<RgbColor> frame)
    {
        var live = _liveFrame;
        _liveFrame = null;
        if (live is null || frame.IsEmpty || !frame.SequenceEqual(live)) return;
        slot.Ob.LastFrame = live;
        slot.Ob.ChangedStamp = _liveChangedStamp;
        slot.Ob.FrameVersion++;
    }

    private void ForgetStillLocked()
    {
        _liveFrame = null;
        _still = null;
    }
}
