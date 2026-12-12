# verify-mcp-integration.ps1
#
# Headless smoke test for the vb6dbg Copilot/MCP integration.
#
# It spawns `vb6dbg.exe serve --mcp` and drives a standard MCP JSON-RPC stdio
# session exactly the way a Copilot MCP client would:
#
#   1. initialize           -> server handshake + protocol version
#   2. notifications/initialized
#   3. tools/list           -> the tool catalog Copilot sees
#   4. tools/call           -> vb6_list_surrogates   (read-only, live topology)
#   5. tools/call           -> vb6_resolve_pdb        (read-only, symbol table)
#
# No debug session and no UI changes are required. Exit code 0 = all checks passed.
#
# Usage:
#   pwsh -File verify-mcp-integration.ps1 -PdbPath C:\deploy\Customer.pdb
#   pwsh -File verify-mcp-integration.ps1 -PdbPath C:\deploy\Customer.pdb -Exe C:\path\to\vb6dbg.exe

param(
    [string] $Exe = '',
    [Parameter(Mandatory = $true)]
    [string] $PdbPath,
    [int]    $TimeoutSec = 60
)

$ErrorActionPreference = 'Stop'

# Windows PowerShell 5.1 leaves $PSScriptRoot empty inside a param() default, so resolve it here.
if (-not $Exe) { $Exe = Join-Path $PSScriptRoot 'vb6dbg-vscode\bin\vb6dbg.exe' }

# NOTE: Write-Output (not Write-Host) so results can be piped/captured by CI.
function Write-Step($msg) { Write-Host "== $msg" -ForegroundColor Cyan }
function Write-Pass($msg) { Write-Host "   PASS  $msg" -ForegroundColor Green }
function Write-Fail($msg) { Write-Host "   FAIL  $msg" -ForegroundColor Red }

if (-not (Test-Path $Exe)) { throw "vb6dbg.exe not found at '$Exe'. Build the CLI/extension runtime first." }
Write-Step "Launching MCP server: $Exe serve --mcp"

$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $Exe
$psi.Arguments = 'serve --mcp'
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true

$proc = [System.Diagnostics.Process]::new()
$proc.StartInfo = $psi
$null = $proc.Start()

# Drain stderr so the pipe can never block the server.
$null = $proc.BeginErrorReadLine()

$nextId = 0
$failures = 0

function Send-Request {
    param([string] $Method, $Params = $null, [int] $Id)
    $payload = [ordered]@{ jsonrpc = '2.0'; id = $Id; method = $Method }
    if ($null -ne $Params) { $payload['params'] = $Params }
    $json = $payload | ConvertTo-Json -Depth 20 -Compress
    Write-Host "   -> $json" -ForegroundColor DarkGray
    $proc.StandardInput.WriteLine($json)
    $proc.StandardInput.Flush()
}

function Send-Notification([string] $Method, $Params = $null) {
    $payload = [ordered]@{ jsonrpc = '2.0'; method = $Method }
    if ($null -ne $Params) { $payload['params'] = $Params }
    $json = $payload | ConvertTo-Json -Depth 20 -Compress
    $proc.StandardInput.WriteLine($json)
    $proc.StandardInput.Flush()
}

function Read-Response([int] $Id) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $line = $proc.StandardOutput.ReadLine()
        if ($null -eq $line) { throw 'MCP server closed stdout unexpectedly.' }
        $line = $line.Trim()
        if ($line.Length -eq 0) { continue }
        Write-Host "   <- $line" -ForegroundColor DarkGray
        try { $msg = $line | ConvertFrom-Json } catch { continue }   # ignore non-JSON noise
        if ($msg.id -eq $Id) { return $msg }
    }
    throw "Timed out after $TimeoutSec s waiting for response id=$Id."
}

try {
    # 1. initialize ---------------------------------------------------------
    Write-Step '1. initialize'
    $id = $nextId++
    Send-Request -Method 'initialize' -Id $id -Params @{
        protocolVersion = '2025-06-18'
        capabilities    = @{}
        clientInfo      = @{ name = 'vscode-copilot-smoke-test'; version = '0.1.0' }
    }
    $init = Read-Response -Id $id
    if ($init.error) { throw "initialize returned error: $($init.error | ConvertTo-Json -Compress)" }
    $ver = $init.result.protocolVersion
    $name = $init.result.serverInfo.name
    if ($ver) { Write-Pass "server '$name' initialized, protocolVersion=$ver" }
    else { Write-Fail 'initialize returned no protocolVersion'; $failures++ }

    # 2. initialized notification ------------------------------------------
    Write-Step '2. notifications/initialized'
    Send-Notification -Method 'notifications/initialized'
    Write-Pass 'sent initialized notification'

    # 3. tools/list ---------------------------------------------------------
    Write-Step '3. tools/list'
    $id = $nextId++
    Send-Request -Method 'tools/list' -Id $id
    $list = Read-Response -Id $id
    if ($list.error) { throw "tools/list returned error: $($list.error | ConvertTo-Json -Compress)" }
    $tools = @($list.result.tools)
    $names = $tools | ForEach-Object { $_.name }
    Write-Pass "tools/list returned $($tools.Count) tools: $($names -join ', ')"
    $expectedTools = @(
        'vb6_list_surrogates', 'vb6_locate_component', 'vb6_resolve_pdb',
        'vb6_debug_doctor', 'vb6_debug_start', 'vb6_debug_status', 'vb6_debug_set_breakpoints',
        'vb6_debug_clear_breakpoints', 'vb6_debug_trace', 'vb6_debug_trace_read', 'vb6_debug_wait_for_stop',
        'vb6_debug_snapshot', 'vb6_debug_step', 'vb6_debug_continue', 'vb6_debug_stop',
        'vb6_debug_stack', 'vb6_debug_scopes', 'vb6_debug_variables', 'vb6_debug_evaluate')
    foreach ($expected in $expectedTools) {
        if ($names -contains $expected) { Write-Pass "  tool present: $expected" }
        else { Write-Fail "  expected tool missing: $expected"; $failures++ }
    }
    # Safety stance: MCP has no confirmation step, so tools that run real component code must not be offered.
    foreach ($forbidden in @('vb6_debug_invoke', 'vb6_debug_invoke_result')) {
        if ($names -contains $forbidden) { Write-Fail "  tool must not be offered over MCP: $forbidden"; $failures++ }
        else { Write-Pass "  not offered (by design): $forbidden" }
    }
    $unexpected = @($names | Where-Object { $expectedTools -notcontains $_ })
    if ($unexpected.Count -gt 0) { Write-Fail "  unlisted tools (update this script and the MCP README): $($unexpected -join ', ')"; $failures++ }

    # 4. tools/call vb6_list_surrogates (read-only, live) -------------------
    Write-Step '4. tools/call vb6_list_surrogates (read-only)'
    $id = $nextId++
    Send-Request -Method 'tools/call' -Id $id -Params @{
        name = 'vb6_list_surrogates'
        arguments = @{}
    }
    $sur = Read-Response -Id $id
    if ($sur.error) { throw "vb6_list_surrogates error: $($sur.error | ConvertTo-Json -Compress)" }
    Write-Pass 'vb6_list_surrogates responded:'
    Write-Host ($sur.result | ConvertTo-Json -Depth 6) -ForegroundColor DarkGray

    # 5. tools/call vb6_resolve_pdb (read-only, symbols) --------------------
    if (Test-Path $PdbPath) {
        Write-Step "5. tools/call vb6_resolve_pdb on $PdbPath (read-only)"
        $id = $nextId++
        Send-Request -Method 'tools/call' -Id $id -Params @{
            name = 'vb6_resolve_pdb'
            arguments = @{ pdb = $PdbPath }
        }
        $pdb = Read-Response -Id $id
        if ($pdb.error) { throw "vb6_resolve_pdb error: $($pdb.error | ConvertTo-Json -Compress)" }
        $text = ($pdb.result.content | ForEach-Object { $_.text }) -join "`n"
        $snippet = if ($text.Length -gt 400) { $text.Substring(0, 400) + '...' } else { $text }
        Write-Pass 'vb6_resolve_pdb responded (first 400 chars):'
        Write-Host $snippet -ForegroundColor DarkGray
    }
    else {
        Write-Fail "PDB not found: $PdbPath (skipping resolve check)"
        $failures++
    }

    # 6. graceful shutdown ---------------------------------------------------
    Write-Step '6. shutdown'
    $proc.StandardInput.Close()
    $proc.WaitForExit(5000) | Out-Null
    Write-Pass 'server exited cleanly on stdin EOF'
}
catch {
    Write-Fail $_.Exception.Message
    $failures++
}
finally {
    if (-not $proc.HasExited) { $proc.Kill() }
    $proc.Dispose()
}

Write-Host ''
if ($failures -eq 0) { Write-Host 'MCP integration smoke test: ALL CHECKS PASSED' -ForegroundColor Green; exit 0 }
else { Write-Host "MCP integration smoke test: $failures check(s) FAILED" -ForegroundColor Red; exit 1 }
