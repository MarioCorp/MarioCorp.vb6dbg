param(
    [int]$DelaySeconds = 10,                       # time to let the debugger attach after the application activates
    [string]$ProgId = 'VB6DBGPROBE.ProbeTypes'     # VB6DBGPROBEO.ProbeTypes for the optimized build
)
# Manual client for the probe, for a VS Code (F5) or MCP session:
#   1. Start the debug session first (attach to the COM+ application VB6DBG_PROBE, breakpoint on the MARKER_FILL / MARKER_CALC lines
#      of tests\probe\src\ProbeTypes.cls). The session waits for the application to activate.
#   2. Run this script. It creates the object (this activates the application), waits, then calls RunAll(), which runs Fill() and Calc().
# A 32-bit host is required: the probe is a 32-bit component.
if ([IntPtr]::Size -ne 4) {
    & "$env:SystemRoot\SysWOW64\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -File $PSCommandPath -DelaySeconds $DelaySeconds -ProgId $ProgId
    exit $LASTEXITCODE
}
$o = New-Object -ComObject $ProgId
"object created: the application is active. Waiting $DelaySeconds s for the debugger..."
Start-Sleep -Seconds $DelaySeconds
$text = $o.RunAll()
"RunAll returned $($text.Split("`n").Count) lines (the VB6 runtime's own dump of every value)"
