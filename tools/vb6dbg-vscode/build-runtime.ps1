[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$extensionRoot = $PSScriptRoot
$repositoryRoot = (Resolve-Path (Join-Path $extensionRoot '../..')).Path
$project = Join-Path $repositoryRoot 'src/Vb6Debugger.Cli/Vb6Debugger.Cli.csproj'
$output = Join-Path $extensionRoot 'bin'
$diaSource = Join-Path $extensionRoot 'diag/dia/msdia100.dll'
$diaOutput = Join-Path $output 'diag/dia/msdia100.dll'

if (-not (Test-Path $project)) {
    throw "Debugger project not found: $project"
}
if (-not (Test-Path $diaSource -PathType Leaf)) {
    throw "Signed x64 DIA provider not found: $diaSource"
}

if (Test-Path $output) {
    Remove-Item $output -Recurse -Force
}

dotnet publish $project `
    --configuration $Configuration `
    --runtime win-x64 `
    --self-contained false `
    --output $output

$executable = Join-Path $output 'vb6dbg.exe'
if (-not (Test-Path $executable)) {
    throw "dotnet publish did not produce $executable"
}

New-Item -ItemType Directory -Path (Split-Path $diaOutput -Parent) -Force | Out-Null
Copy-Item -LiteralPath $diaSource -Destination $diaOutput -Force

Write-Host "Published $executable"
Write-Host "Bundled $diaOutput"