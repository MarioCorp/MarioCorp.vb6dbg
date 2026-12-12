param(
    [string]$Dll = (Join-Path $PSScriptRoot 'out\VB6DBGPROBE.dll'),
    [string]$AppName = 'VB6DBG_PROBE',
    # install this DLL (for example the optimized build) into the application that already exists
    [switch]$AddToExisting
)
# CHANGES THE COM+ CATALOG: creates one throwaway server application and installs the probe DLL into it.
# Needs an elevated shell and the owner's approval. Undo with Remove-Probe.ps1.
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Dll)) { throw "probe DLL not found: $Dll (run Build-Probe.ps1 first)" }
$Dll = (Resolve-Path $Dll).Path
$cat = New-Object -ComObject COMAdmin.COMAdminCatalog
$apps = $cat.GetCollection('Applications'); $apps.Populate()
$exists = @($apps | Where-Object { $_.Name -eq $AppName }).Count -gt 0
if ($exists -and -not $AddToExisting) { throw "a COM+ application named $AppName already exists; run Remove-Probe.ps1 first (or use -AddToExisting to add a component)" }
if (-not $exists) {
$app = $apps.Add()
$app.Value('Name') = $AppName
$app.Value('Activation') = 1          # server application (runs in dllhost.exe)
$app.Value('Description') = 'vb6dbg accuracy probe (throwaway)'
# a new application enforces role-based access checks and has no roles, so every activation is "Permission denied".
# This application holds only the probe (no data, no security boundary), so the checks are switched off.
$app.Value('ApplicationAccessChecksEnabled') = $false
$apps.SaveChanges() | Out-Null
}
$cat.InstallComponent($AppName, $Dll, '', '')
$apps.Populate()
foreach ($a in $apps) {
    if ($a.Name -eq $AppName) {
        "application $AppName created, id $($a.Key)"
        $comps = $apps.GetCollection('Components', $a.Key); $comps.Populate()
        foreach ($c in $comps) { "component: $($c.Name)" }
    }
}
