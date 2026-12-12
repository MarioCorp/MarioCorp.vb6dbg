param(
    [string]$OutDir = (Join-Path $PSScriptRoot 'out'),
    # build the same sources optimized (fast code, advanced optimizations on) as VB6DBGPROBEO.dll / ProgIDs VB6DBGPROBEO.*:
    # the question it answers is whether the debugger reads values correctly from code the optimizer rearranged
    [switch]$Optimized,
    [string]$Vb6 = 'C:\Program Files (x86)\Microsoft Visual Studio\VB98\VB6.EXE',
    [int]$TimeoutMin = 5
)
# Builds the probe component (native, no optimization, symbolic debug info) from tests\probe\src.
# The sources are copied to a temp folder and converted to CRLF first (the repository keeps them with LF).
# NOTE: VB6 /MAKE registers the DLL it builds (HKLM\SOFTWARE\Classes). Run Remove-Probe.ps1 when finished.
$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot 'src'
$work = Join-Path ([IO.Path]::GetTempPath()) ('vb6dbgprobe-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $work, $OutDir -Force | Out-Null
$enc = [Text.Encoding]::GetEncoding(1252)
foreach ($f in Get-ChildItem $src -File) {
    $t = $enc.GetString([IO.File]::ReadAllBytes($f.FullName)) -replace "`r?`n", "`r`n"
    [IO.File]::WriteAllBytes((Join-Path $work $f.Name), $enc.GetBytes($t))
}
$dllName = 'VB6DBGPROBE'
if ($Optimized) {
    $dllName = 'VB6DBGPROBEO'
    $vbpFile = Join-Path $work 'VB6DBGPROBE.vbp'
    $t = $enc.GetString([IO.File]::ReadAllBytes($vbpFile))
    $t = $t.Replace('ExeName32="VB6DBGPROBE.dll"', 'ExeName32="VB6DBGPROBEO.dll"').Replace('Name="VB6DBGPROBE"', 'Name="VB6DBGPROBEO"').Replace('Title="VB6DBGPROBE"', 'Title="VB6DBGPROBEO"')
    $t = $t.Replace('OptimizationType=2', 'OptimizationType=0').Replace('FavorPentiumPro(tm)=0', 'FavorPentiumPro(tm)=-1').Replace('NoAliasing=0', 'NoAliasing=-1')
    [IO.File]::WriteAllBytes($vbpFile, $enc.GetBytes($t))
    Rename-Item $vbpFile (Join-Path $work 'VB6DBGPROBEO.vbp')
}
# Rebuilds keep the CLSIDs (and therefore the COM+ registration) by using the previous DLL as the compatibility reference.
$previous = Join-Path $OutDir "$dllName.dll"
if (Test-Path $previous) {
    $compat = Join-Path $work 'compat'; New-Item -ItemType Directory -Path $compat | Out-Null
    Copy-Item $previous (Join-Path $compat "$dllName.dll")
    $vbp = Join-Path $work "$dllName.vbp"
    $t = $enc.GetString([IO.File]::ReadAllBytes($vbp)).Replace('CompatibleMode="0"', "CompatibleMode=`"2`"`r`nCompatibleEXE32=`"$(Join-Path $compat "$dllName.dll")`"")
    [IO.File]::WriteAllBytes($vbp, $enc.GetBytes($t))
    'binary compatibility with the previous build'
}
$log = Join-Path $work 'build.log'
$p = Start-Process -FilePath $Vb6 -ArgumentList ('/MAKE "{0}" /outdir "{1}" /out "{2}"' -f (Join-Path $work "$dllName.vbp"), $OutDir, $log) -PassThru -WindowStyle Hidden
if (-not $p.WaitForExit($TimeoutMin * 60 * 1000)) { $p.Kill(); throw 'VB6 build timed out' }
"VB6 exit code $($p.ExitCode)"
if (Test-Path $log) { Get-Content $log }
Get-ChildItem $OutDir | Select-Object Name, Length
# the PDB records the sources under this (temporary) folder; VS Code needs it in sourceFileMap to open the source
"PDB source folder (map it in launch.json sourceFileMap to tests\probe\src): $work"
Set-Content -Path (Join-Path $OutDir "$dllName.pdb-source-folder.txt") -Value $work
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
