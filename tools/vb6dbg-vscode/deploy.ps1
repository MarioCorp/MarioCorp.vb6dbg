[CmdletBinding()]
param(
    # Use 'code-insiders' or the full path to a VS Code CLI when 'code' is not the target.
    [string]$CodeCli = 'code',
    # Build and package only; do not install into VS Code.
    [switch]$PackageOnly
)

# Packages the extension (compile + runtime publish + icon via vscode:prepublish / vsce)
# and installs the resulting VSIX into VS Code, replacing the installed version.
# Reload the VS Code window afterwards.

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $manifest = Get-Content package.json -Raw | ConvertFrom-Json
    if (-not $manifest.icon -or -not (Test-Path $manifest.icon -PathType Leaf)) {
        throw "Extension icon missing: '$($manifest.icon)'"
    }

    # One version source: Directory.Build.props (assemblies, MCP serverInfo) must match package.json.
    $props = Join-Path $PSScriptRoot '../../Directory.Build.props'
    if (Test-Path $props) {
        $propsVersion = ([xml](Get-Content $props -Raw)).Project.PropertyGroup.Version
        if ($propsVersion -ne $manifest.version) {
            throw "Version mismatch: Directory.Build.props $propsVersion, package.json $($manifest.version)"
        }
    }

    $vsix = "$($manifest.name)-$($manifest.version).vsix"

    # The extension page renders the README in a locked-down webview: a relative image path shows as a broken image, and vsce refuses
    # relative images when the manifest has no repository. Until a repository URL exists, the screenshots (images/screenshot-*.png,
    # which stay in the repository for GitHub) are inlined into the README that goes into the VSIX, as JPEG data URIs at 1500 px.
    # The repository README is restored afterwards, also when packaging fails.
    $readme = Join-Path $PSScriptRoot 'README.md'
    $readmeOriginal = [IO.File]::ReadAllText($readme)
    try {
        Add-Type -AssemblyName System.Drawing
        $jpeg = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
        $params = New-Object System.Drawing.Imaging.EncoderParameters 1
        $params.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter ([System.Drawing.Imaging.Encoder]::Quality), 80L
        $inlined = [regex]::Replace($readmeOriginal, '\]\((images/screenshot-[^)\s]+\.png)\)', {
            param($m)
            $file = Join-Path $PSScriptRoot $m.Groups[1].Value
            if (-not (Test-Path $file)) { throw "README references a missing screenshot: $($m.Groups[1].Value)" }
            $img = [System.Drawing.Image]::FromFile($file)
            $w = [Math]::Min(1500, $img.Width); $h = [int][Math]::Round($img.Height * $w / $img.Width)
            $bmp = New-Object System.Drawing.Bitmap $w, $h
            $g = [System.Drawing.Graphics]::FromImage($bmp); $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.DrawImage($img, 0, 0, $w, $h); $g.Dispose(); $img.Dispose()
            $ms = New-Object IO.MemoryStream; $bmp.Save($ms, $jpeg, $params); $bmp.Dispose()
            '](data:image/jpeg;base64,' + [Convert]::ToBase64String($ms.ToArray()) + ')'
        })
        [IO.File]::WriteAllText($readme, $inlined, (New-Object Text.UTF8Encoding $false))
        npm run package -- --out $vsix
        if ($LASTEXITCODE -ne 0) { throw "vsce package failed" }
    } finally {
        [IO.File]::WriteAllText($readme, $readmeOriginal, (New-Object Text.UTF8Encoding $false))
    }

    if ($PackageOnly) {
        Write-Host "Packaged $vsix (not installed)"
        return
    }

    & $CodeCli --install-extension (Join-Path $PSScriptRoot $vsix) --force
    if ($LASTEXITCODE -ne 0) { throw "VS Code install failed" }
    Write-Host "Installed $vsix. Reload the VS Code window."

    # VS Code deletes the old extension folder on every upgrade, so a client that registered the MCP server by that
    # path (MarioCorp.vb6dbg-<version>\bin\vb6dbg.exe) loses it. Keep a version-less copy to register instead.
    $stable = Join-Path $env:LOCALAPPDATA 'vb6dbg\current'
    try {
        New-Item -ItemType Directory -Force -Path $stable | Out-Null
        Copy-Item -Path (Join-Path $PSScriptRoot 'bin\*') -Destination $stable -Recurse -Force -ErrorAction Stop
        Write-Host "Stable copy for MCP clients: $stable\vb6dbg.exe"
    } catch {
        Write-Warning "Could not refresh the stable copy in $stable (a running MCP server holds it?): $($_.Exception.Message)"
    }
}
finally {
    Pop-Location
}
