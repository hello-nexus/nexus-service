#if WINDOWS
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Win32;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Removes the per-user autostart value for every account, not just the uninstalling one. The
/// uninstall runs as one user, so its HKCU holds only that user's Run entry; the others would
/// keep launching a missing exe at sign-in. Every failure is skipped, never thrown.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class UserRunKeyCleanup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ProfileListPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
    private const string ValueName = "HelloNexus";
    private const string TempHivePrefix = "NexusUninstall_";

    public static void RemoveForAllUsers(Action<string> log)
    {
        string[] hkuNames;
        try { hkuNames = Registry.Users.GetSubKeyNames(); }
        catch (Exception ex) { log($"WARN could not enumerate loaded user hives: {ex.Message}"); return; }

        foreach (var sid in UserHiveFilter.LoadedUserSids(hkuNames))
        {
            RemoveValue(sid, log);
        }

        string[] profileSids;
        try
        {
            using var list = Registry.LocalMachine.OpenSubKey(ProfileListPath);
            profileSids = list?.GetSubKeyNames() ?? Array.Empty<string>();
        }
        catch (Exception ex) { log($"WARN could not read ProfileList: {ex.Message}"); return; }

        var unloaded = UserHiveFilter.UnloadedUserSids(profileSids, hkuNames);
        if (unloaded.Count == 0) return;
        if (!EnablePrivilege("SeBackupPrivilege") | !EnablePrivilege("SeRestorePrivilege"))
        {
            log("WARN backup/restore privilege unavailable; offline user hives skipped");
            return;
        }
        foreach (var sid in unloaded)
        {
            try { RemoveFromOfflineHive(sid, log); }
            catch (Exception ex) { log($"WARN offline hive {sid} skipped: {ex.Message}"); }
        }
    }

    private static void RemoveValue(string hiveName, Action<string> log)
    {
        try
        {
            using var run = Registry.Users.OpenSubKey($@"{hiveName}\{RunKey}", writable: true);
            if (run?.GetValue(ValueName) is null) return;
            run.DeleteValue(ValueName, throwOnMissingValue: false);
            log($"removed autostart for {hiveName}");
        }
        catch (Exception ex) { log($"WARN autostart delete failed for {hiveName}: {ex.Message}"); }
    }

    private static void RemoveFromOfflineHive(string sid, Action<string> log)
    {
        string? profilePath;
        using (var list = Registry.LocalMachine.OpenSubKey(ProfileListPath))
        using (var profile = list?.OpenSubKey(sid))
        {
            profilePath = profile?.GetValue("ProfileImagePath") as string;
        }
        if (string.IsNullOrEmpty(profilePath)) return;
        var dat = Path.Combine(Environment.ExpandEnvironmentVariables(profilePath), "NTUSER.DAT");
        if (!File.Exists(dat)) return;

        var tempName = TempHivePrefix + sid;
        var hku = new IntPtr(unchecked((int)0x80000003));
        var rc = RegLoadKeyW(hku, tempName, dat);
        if (rc != 0)
        {
            log($"WARN hive of {sid} could not be loaded (error {rc}); skipped");
            return;
        }
        try
        {
            RemoveValue(tempName, log);
        }
        finally
        {
            var rcUnload = RegUnLoadKeyW(hku, tempName);
            // RegUnLoadKey answers access denied or a sharing violation while a handle on the hive is still being
            // released; any other code will not clear by waiting.
            for (var attempt = 0; attempt < 2 && UserHiveFilter.IsHiveBusy(rcUnload); attempt++)
            {
                Thread.Sleep(100);
                rcUnload = RegUnLoadKeyW(hku, tempName);
            }
            if (rcUnload != 0)
            {
                log($"ERROR hive of {sid} stayed loaded after cleanup (error {rcUnload}); a reboot clears it");
            }
        }
    }

    private static bool EnablePrivilege(string name)
    {
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x20 | 0x08, out token)) return false;
            if (!LookupPrivilegeValueW(null, name, out var luid)) return false;
            var tp = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 0x2 };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero)) return false;
            // Success is reported even when the token does not hold the privilege.
            return Marshal.GetLastWin32Error() == 0;
        }
        catch { return false; }
        finally { if (token != IntPtr.Zero) CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges { public uint Count; public Luid Luid; public uint Attributes; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegLoadKeyW(IntPtr hKey, string subKey, string file);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegUnLoadKeyW(IntPtr hKey, string subKey);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, uint length, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
#endif
