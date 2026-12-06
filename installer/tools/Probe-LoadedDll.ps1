# Standalone check for the UnlockTarget probe in Nexus.iss. Not part of the product or the
# installer; run by hand on a disposable Windows machine, never on a lab PC in use.
#
# One process LoadLibrary-loads a DLL (image-mapped, no open handle), and a second process
# runs the candidate probe flags against the same file and prints what each one returned. The
# question it answers: which open fails for a loaded image, the way Inno's DeleteFile does
# (error 5), so the probe can predict a delete Inno would not survive.
#
#   powershell -File Probe-LoadedDll.ps1                  # uses a temp copy of a system DLL
#   powershell -File Probe-LoadedDll.ps1 -Dll C:\path\x.dll   # probe a specific DLL as loaded
#
# Variants printed: READ and share none (the first, rejected probe), READ|WRITE and share
# none (the shipped probe), DELETE access and share none, and a real DeleteFile on the file
# (only for the default temp copy; with -Dll the real file is never deleted).
param(
    [string]$Dll = "",
    [ValidateSet("Auto", "Holder")][string]$Mode = "Auto",
    [string]$HoldPath = ""
)

$ErrorActionPreference = "Stop"

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class NxProbe {
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadLibraryW(string name);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool DeleteFileW(string name);
}
"@

if ($Mode -eq "Holder") {
    $h = [NxProbe]::LoadLibraryW($HoldPath)
    if ($h -eq [IntPtr]::Zero) { exit 2 }
    Write-Host "holder: loaded $HoldPath"
    Start-Sleep -Seconds 120
    exit 0
}

$cleanup = $false
if (-not $Dll) {
    $Dll = Join-Path ([System.IO.Path]::GetTempPath()) ("nx-probe-" + [guid]::NewGuid().ToString("N") + ".dll")
    Copy-Item (Join-Path $env:SystemRoot "System32\version.dll") $Dll
    $cleanup = $true
}

$holder = Start-Process -FilePath "powershell.exe" -PassThru -WindowStyle Hidden -ArgumentList @(
    "-NoProfile", "-File", "`"$PSCommandPath`"", "-Mode", "Holder", "-HoldPath", "`"$Dll`"")
try {
    Start-Sleep -Seconds 3
    if ($holder.HasExited) { throw "holder exited early (exit $($holder.ExitCode)); the DLL did not load" }

    $INVALID = [IntPtr]::new(-1)
    function Probe([string]$label, [uint32]$access, [uint32]$share) {
        $h = [NxProbe]::CreateFileW($Dll, $access, $share, [IntPtr]::Zero, 3, 0x80, [IntPtr]::Zero)
        if ($h -eq $INVALID) {
            $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
            Write-Host ("{0,-32} FAILED  (error {1})" -f $label, $err)
        } else {
            [void][NxProbe]::CloseHandle($h)
            Write-Host ("{0,-32} succeeded" -f $label)
        }
    }

    Write-Host "target (loaded in pid $($holder.Id)): $Dll"
    Probe "GENERIC_READ, share none" 0x80000000 0
    Probe "GENERIC_READ|WRITE, share none" 0xC0000000 0
    Probe "DELETE, share none" 0x00010000 0
    if ($cleanup) {
        if ([NxProbe]::DeleteFileW($Dll)) {
            Write-Host ("{0,-32} succeeded" -f "DeleteFile (temp copy)")
        } else {
            $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
            Write-Host ("{0,-32} FAILED  (error {1})" -f "DeleteFile (temp copy)", $err)
        }
    }
    Write-Host "Expected for the shipped probe to be right: READ|WRITE fails whenever DeleteFile fails."
} finally {
    if (-not $holder.HasExited) { $holder.Kill() }
    $holder.WaitForExit()
    if ($cleanup) { Remove-Item $Dll -Force -ErrorAction SilentlyContinue }
}
