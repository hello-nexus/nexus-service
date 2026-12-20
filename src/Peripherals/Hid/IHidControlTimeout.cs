namespace Nexus.Service.Peripherals.Hid;

/// <summary>Optional capability of an <see cref="IHidDevice"/>: a time bound on control transfers (feature, output and get-input reports). Only the Windows device implements it.</summary>
public interface IHidControlTimeout
{
    /// <summary>From now on a control transfer that has not completed within <paramref name="timeoutMs"/> is cancelled and fails with ERROR_TIMEOUT; false when the handle was not opened <c>forInput</c> (overlapped), which leaves it unbounded.</summary>
    bool BoundControlTransfers(int timeoutMs);

    /// <summary>Win32 error of the last failed control transfer: zero after a success, -1 when the handle was closed or closing.</summary>
    int LastControlError { get; }
}
