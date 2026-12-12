param(
    [string]$Dll = (Join-Path $PSScriptRoot 'out\VB6DBGPROBE.dll'),
    [string]$AppName = 'VB6DBG_PROBE'
)
# Undo Install-Probe.ps1 and Build-Probe.ps1: stop and delete the COM+ application, unregister the DLL.
# Afterwards compare HKLM\SOFTWARE\Classes with a snapshot taken before the build (reg export) to prove the registry is clean.
$ErrorActionPreference = 'Stop'
$cat = New-Object -ComObject COMAdmin.COMAdminCatalog
$apps = $cat.GetCollection('Applications'); $apps.Populate()
for ($i = $apps.Count - 1; $i -ge 0; $i--) {
    if ($apps.Item($i).Name -eq $AppName) {
        try { $cat.ShutdownApplication($AppName) } catch {}
        Start-Sleep -Seconds 2
        $apps.Remove($i)
    }
}
$apps.SaveChanges() | Out-Null
if (Test-Path $Dll) { & "$env:SystemRoot\SysWOW64\regsvr32.exe" /u /s (Resolve-Path $Dll).Path }
$apps.Populate(); $left = @($apps | Where-Object { $_.Name -eq $AppName }).Count
"application $AppName remaining: $left"
