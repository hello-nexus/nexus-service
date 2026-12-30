using System;
using System.Runtime.InteropServices;

namespace Nexus.Service.Auth;

/// <summary>
/// Reads a Windows TCP table whose size changes between the size query and the read.
/// Kept off the platform gate so the growth cases run in tests on every OS.
/// </summary>
internal static class TcpTableBuffer
{
    internal const uint ErrorInsufficientBuffer = 122;
    internal const int MaxReads = 4;
    private const int SlackBytes = 4096;

    /// <summary>GetExtendedTcpTable with everything but the buffer and its size bound.</summary>
    internal delegate uint Fetch(IntPtr buffer, ref int size);

    /// <summary>
    /// Returns a filled table the caller frees with <see cref="Marshal.FreeHGlobal"/>, or zero when the
    /// table could not be read; a caller then treats the peer as unverified.
    /// </summary>
    internal static IntPtr Read(Fetch fetch, out int size)
    {
        size = 0;
        var err = fetch(IntPtr.Zero, ref size);
        for (var read = 0; read < MaxReads; read++)
        {
            if ((err != ErrorInsufficientBuffer && err != 0) || size <= 0) return IntPtr.Zero;

            // Connections opened since the last call fit in the slack; a larger burst reads again at the new size.
            size += SlackBytes;
            var buffer = Marshal.AllocHGlobal(size);
            err = fetch(buffer, ref size);
            if (err == 0) return buffer;
            Marshal.FreeHGlobal(buffer);
        }
        return IntPtr.Zero;
    }
}
