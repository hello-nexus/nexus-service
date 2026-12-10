#if WINDOWS
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Nexus.Service.Diagnostics.Storage;

/// <summary>
/// Reads Storage Spaces membership from the Storage WMI namespace: each non-primordial pool's physical disks and the
/// disks of its spaces. COM is called through raw vtable slots, as elsewhere in the service, since ComImport is not
/// available under native AOT.
/// </summary>
internal static unsafe class StorageSpacesWmi
{
    private static readonly Guid ClsidWbemLocator = new("4590F811-1D3A-11D0-891F-00AA004B2E24");
    private static readonly Guid IidWbemLocator = new("DC12A687-737F-11CF-884D-00AA004B2E24");
    private const int CoinitMultithreaded = 0x0;
    private const int ClsctxInprocServer = 0x1;
    private const int WbemFlagForwardOnlyReturnImmediately = 0x20 | 0x10;
    private const int NextTimeoutMs = 5000;
    private const int WbemSTimedout = 0x40004;
    private const int VariantSize = 24;
    private const ushort VtI4 = 3, VtBstr = 8, VtUi4 = 19;

    public static List<StorageSpaceMembers> Read()
    {
        var init = CoInitializeEx(IntPtr.Zero, CoinitMultithreaded);
        IntPtr locator = IntPtr.Zero, services = IntPtr.Zero;
        try
        {
            Check(CoCreateInstance(ClsidWbemLocator, IntPtr.Zero, ClsctxInprocServer, IidWbemLocator, out locator), "CoCreateInstance(WbemLocator)");
            var ns = Marshal.StringToBSTR(@"ROOT\Microsoft\Windows\Storage");
            try
            {
                // IWbemLocator::ConnectServer
                var connect = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr, out IntPtr, int>)Slot(locator, 3);
                Check(connect(locator, ns, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out services), "ConnectServer");
            }
            finally
            {
                Marshal.FreeBSTR(ns);
            }
            SetBlanket(services);

            var result = new List<StorageSpaceMembers>();
            foreach (var pool in Query(services, "SELECT ObjectId FROM MSFT_StoragePool WHERE IsPrimordial = FALSE", "ObjectId"))
            {
                var poolPath = "MSFT_StoragePool.ObjectId=" + StorageSpaceLayout.WqlKey(pool);
                var members = new List<uint>();
                foreach (var id in Query(services, $"ASSOCIATORS OF {{{poolPath}}} WHERE AssocClass = MSFT_StoragePoolToPhysicalDisk", "DeviceId"))
                {
                    if (uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) members.Add(n);
                }
                foreach (var space in Query(services, $"ASSOCIATORS OF {{{poolPath}}} WHERE AssocClass = MSFT_StoragePoolToVirtualDisk", "ObjectId"))
                {
                    var spacePath = "MSFT_VirtualDisk.ObjectId=" + StorageSpaceLayout.WqlKey(space);
                    foreach (var number in Query(services, $"ASSOCIATORS OF {{{spacePath}}} WHERE AssocClass = MSFT_VirtualDiskToDisk", "Number"))
                    {
                        if (uint.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) result.Add(new StorageSpaceMembers(n, members));
                    }
                }
            }
            return result;
        }
        finally
        {
            Release(services);
            Release(locator);
            if (init >= 0) CoUninitialize();
        }
    }

    /// <summary>"ok", or the Win32 error of opening the disk for read with read/write sharing, as DiskInfoToolkit's Storage Spaces fallback opens it.</summary>
    public static string TryOpen(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return "ok";
        }
        catch (Exception ex)
        {
            return $"error {ex.HResult & 0xFFFF}";
        }
    }

    // One property of every object the query returns, as text; objects without it are skipped.
    private static List<string> Query(IntPtr services, string wql, string property)
    {
        var values = new List<string>();
        IntPtr language = Marshal.StringToBSTR("WQL"), query = Marshal.StringToBSTR(wql), enumerator = IntPtr.Zero;
        try
        {
            // IWbemServices::ExecQuery
            var exec = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int, IntPtr, out IntPtr, int>)Slot(services, 20);
            Check(exec(services, language, query, WbemFlagForwardOnlyReturnImmediately, IntPtr.Zero, out enumerator), "ExecQuery");
            SetBlanket(enumerator);
            // IEnumWbemClassObject::Next
            var next = (delegate* unmanaged[Stdcall]<IntPtr, int, uint, out IntPtr, out uint, int>)Slot(enumerator, 4);
            while (true)
            {
                var hr = next(enumerator, NextTimeoutMs, 1, out var obj, out var returned);
                // A timeout is a success code with nothing returned; it must not read as the end of the list.
                if (hr == WbemSTimedout) throw new TimeoutException("IEnumWbemClassObject::Next timed out");
                Check(hr, "IEnumWbemClassObject::Next");
                if (returned == 0) break;
                try
                {
                    if (GetText(obj, property) is { } value) values.Add(value);
                }
                finally
                {
                    Release(obj);
                }
            }
        }
        finally
        {
            Release(enumerator);
            Marshal.FreeBSTR(query);
            Marshal.FreeBSTR(language);
        }
        return values;
    }

    private static string? GetText(IntPtr obj, string property)
    {
        var variant = stackalloc byte[VariantSize];
        // IWbemClassObject::Get
        var get = (delegate* unmanaged[Stdcall]<IntPtr, char*, int, byte*, IntPtr, IntPtr, int>)Slot(obj, 4);
        fixed (char* name = property)
        {
            if (get(obj, name, 0, variant, IntPtr.Zero, IntPtr.Zero) < 0) return null;
        }
        try
        {
            var payload = variant + 8;
            return *(ushort*)variant switch
            {
                VtBstr => *(IntPtr*)payload == IntPtr.Zero ? null : Marshal.PtrToStringBSTR(*(IntPtr*)payload),
                VtI4 => (*(int*)payload).ToString(CultureInfo.InvariantCulture),
                VtUi4 => (*(uint*)payload).ToString(CultureInfo.InvariantCulture),
                _ => null,
            };
        }
        finally
        {
            VariantClear(variant);
        }
    }

    private static void SetBlanket(IntPtr proxy)
    {
        // WinNT authentication at call level with impersonation: what the Storage provider needs from a caller that never set CoInitializeSecurity.
        Check(CoSetProxyBlanket(proxy, 10, 0, IntPtr.Zero, 3, 3, IntPtr.Zero, 0), "CoSetProxyBlanket");
    }

    private static IntPtr Slot(IntPtr com, int index) => (*(IntPtr**)com)[index];

    private static void Release(IntPtr com)
    {
        if (com != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(com, 2))(com);
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"{what} failed: 0x{hr:X8}");
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, int coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid rclsid, IntPtr pUnkOuter, int ctx, in Guid riid, out IntPtr ppv);

    [DllImport("ole32.dll")]
    private static extern int CoSetProxyBlanket(IntPtr proxy, uint authnSvc, uint authzSvc, IntPtr serverPrincName, uint authnLevel, uint impLevel, IntPtr authInfo, uint capabilities);

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(byte* variant);
}
#endif
