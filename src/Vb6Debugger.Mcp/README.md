# vb6dbg MCP server

`vb6dbg serve --mcp` runs a Model Context Protocol server on stdin/stdout that lets an AI agent
drive a VB6 COM+ debug session: set breakpoints and traces, wait for a stop, read the stack and
variables, evaluate expressions, step, continue and detach.

The server hosts the same DAP debug adapter as the VS Code extension, in-process, so the
operations, tool names and input schemas match the extension's language-model tools.

Transport: newline-delimited JSON-RPC 2.0 over stdio, protocol version `2025-06-18`. stdout carries
MCP messages only; diagnostics go to stderr.

## Registering the server

Any MCP client that can start a stdio server works. Use a path that survives upgrades: VS Code deletes
the old extension folder on every upgrade, so do not point a client at `...\.vscode\extensions\MarioCorp.vb6dbg-<version>\bin`.
`npm run deploy` copies the runtime to `%LOCALAPPDATA%\vb6dbg\current\vb6dbg.exe`; register that (Claude Code:
`claude mcp add vb6dbg -- "$env:LOCALAPPDATA\vb6dbg\current\vb6dbg.exe" serve --mcp`). Sample configuration (use the real path of
`vb6dbg.exe`):

```json
{
  "mcpServers": {
    "vb6dbg": {
      "command": "C:\\tools\\vb6dbg\\vb6dbg.exe",
      "args": ["serve", "--mcp"]
    }
  }
}
```

Optional: add `"--journal", "C:\\temp\\vb6dbg-journal.txt"` to archive the adapter journal. Set the environment variable
`VB6DBG_TRACE_FILE` to a path for a timestamped trace of every request with its duration, a watchdog that
reports a request running longer than 5 s, and symbol load phases (use it first when a call seems stuck).

In VS Code, the extension registers this server itself when the setting `vb6dbg.mcp.enable` is on
(default off; it needs VS Code 1.101 or newer).

## Tools

Session tools (same names and schemas as the extension):

| Tool | Purpose |
|---|---|
| `vb6_debug_doctor` | Read-only preflight (no session needed): can this source file or component be debugged, and what to fix |
| `vb6_debug_start` | Attach to a COM+ application's surrogate (`comPlusApplication` or `applicationId`; `configurationName` is not supported, there is no launch.json). Options: `maxStopSeconds` (auto-continue a stop older than the limit, listed in `autoContinued`), `arrayPreview` (`values` default, or `bounds`), `symbolSearchPath`, `component`, `timeoutSec` |
| `vb6_debug_status` | Full session state: stop location, `stopSequence`, `stopAgeSeconds`, `autoContinued`, every breakpoint with its bind result (a breakpoint requested before the application activates is listed as `Registered` and binds when the component loads). `summary: true` returns the short form (count, pending and why) for a cheap poll |
| `vb6_debug_set_breakpoints` | Source-line (absolute file path + 1-based lines) and function breakpoints, with condition, hitCondition, logMessage. Returns every breakpoint with `requestedLine`, `boundLine`, `bindKind` (`exact`, `snapped`) or the pending reason; `touchedOnly: true` returns only the ones this call touched. An unparseable condition is refused |
| `vb6_debug_clear_breakpoints` | Remove breakpoints for one file, or all |
| `vb6_debug_trace` | Non-stopping trace (logpoints) of expressions at lines; unparseable expressions are refused |
| `vb6_debug_trace_read` | Read recorded trace lines |
| `vb6_debug_wait_for_stop` | Block until a stop, target exit, component rejection or timeout (default 60 s, max 300 s); returns a snapshot (`maxFrames`, `meMembers`, `maxMembers` narrow it on request). `afterStopSequence` waits for a stop newer than a known one |
| `vb6_debug_snapshot` | Stack (up to 64 frames; `maxFrames`) plus `Me` with all its members, the arguments, the locals, `moduleVariables` (variables of the project's standard modules as `Module.name`) and `buildWarning` (when the project file says the component is optimized: values may not match the source line) (`meLayoutWarning` when a source-derived layout failed its plausibility check and members were withheld), arguments and locals of the top frame, `stopSequence`, `stopAgeSeconds`, `conditionError`. `meMembers` / `maxMembers` narrow `Me` only on request |
| `vb6_debug_step` | `over`, `into` or `out`; returns a snapshot at the next stop. When the target is stopped outside the debugged component (for example in the caller after the procedure returned) it answers at once that there is no source line to step from; use `vb6_debug_continue` |
| `vb6_debug_continue` | Resume the stopped target |
| `vb6_debug_stop` | Detach and end the session (the COM+ process keeps running) |
| `vb6_debug_stack`, `vb6_debug_scopes`, `vb6_debug_variables`, `vb6_debug_evaluate` | Fine-grained inspection of a stopped target. Frame ids come from the snapshot. `evaluate` handles literals, operators, locals, arguments, `Me.member`, `a(i, j)`, `LBound`, `UBound` |

Read-only helpers (MCP only, no session): `vb6_list_surrogates`, `vb6_locate_component`,
`vb6_resolve_pdb`.

**Nothing is hidden from the client by default.** The AI reads the same data a person sees in the VS Code
panes: every `Me` member, arguments, locals, array element values, every breakpoint, 64 frames. The
`summary`, `touchedOnly`, `maxMembers`, `meMembers`, `maxFrames` and `arrayPreview: bounds` options
only narrow a response when asked, and a narrowed response says what was left out.

Results are one text content part holding indented JSON. A failure is an MCP result with
`isError: true` and a plain message; the server never throws out of its loop.

Typical flow: `vb6_debug_doctor`, `vb6_debug_set_breakpoints` (or `vb6_debug_trace`),
`vb6_debug_start`, trigger the VB6 code path from a client you control, `vb6_debug_wait_for_stop`,
inspect, `vb6_debug_continue`, finally `vb6_debug_stop`.

Breakpoints may be set before a session exists; they are kept by the server and replayed into
each new session. The stops and trace lines of the last session stay readable after it ends
(`vb6_debug_wait_for_stop`, `vb6_debug_snapshot` and `vb6_debug_trace_read` answer from the
recording, marked `recorded: true`); the next session replaces them.

## Detach and surrogate lifecycle contract

| Situation | Behaviour |
|---|---|
| `vb6_debug_stop` while the target is stopped | Breakpoint patches are restored, the frozen call resumes and returns its real result, the surrogate stays usable. Result says `detached: true`. |
| Stop while a call is in flight and the target is running | Same; patches restored first, then detach. |
| The adapter is busy in a long request | detach, terminate and status use a separate control lane (bounded to 10 s) so they are not queued behind it. If the answer is late the result says `detached: false` with the reason instead of claiming success. |
| A handler has been running 20 s or more | New session requests are refused with a message naming the stuck request, instead of piling up behind it. |
| MCP client disconnects | A live session is detached as for `vb6_debug_stop`. |
| **The server process is killed abruptly while stopped** | The `0xCC` patches stay in the surrogate (a call through a patched line then crashes it) but each patch was journaled in `%LOCALAPPDATA%\vb6dbg\patches`: `vb6dbg repair [--pid N]` puts the original bytes back, and the next session does it automatically (a journal of a debugger that is still running is never touched). Verified live: killed with a breakpoint armed, the call completed after the repair and crashed the surrogate without it. |

## Verification

Run live against real VB6 COM+ components on a development machine (2026-12-07 to 2026-12-10, versions
0.9.0 to 1.0.0), through the MCP tools and through raw DAP:

- Breakpoints (exact, snapped, pending with a reason, conditional, hit count, logpoint, function, several on one address, stable ids across edits), Step Over / Into / Out, entry frames, arguments, arrays, `Me` on outer frames, condition errors, trace, `maxStopSeconds` auto-continue (raw DAP re-run after it moved into the adapter in 0.9.5; the MCP path was run in 0.9.3/0.9.4), detach with the frozen call completing. Evidence and scripts: `docs/IMPROVEMENT-PLAN.md`, `CHANGELOG.md`.
- `tools/verify-mcp-live.js` drives the full flow through MCP (four consecutive passes on 2026-12-07, about 4 s each).
  It needs the `VB6_VERIFY_*` and `VB6_HOLD_*` variables listed in its header and a COM+ application with
  no running surrogate.
- `tools/verify-live-scenarios.js` covers trace, false condition and two hits; `abruptKill` is opt-in because
  it leaves the component needing a recycle.
- `tools/verify-mcp-integration.ps1` is a read-only check of the tool list.
- **Values against ground truth (0.9.9, 1.0.0):** `tests/probe` drives the real MCP server (`capture-probe.js`) against a generic probe component whose values are known, and compares every value the snapshot returns with the VB6 runtime's own dump (230 of 238 equal; each remaining gap listed with its reason). `tests/probe/kill-adapter-test.js` kills the server with a breakpoint armed and proves that `vb6dbg repair` restores the process.

Not verified yet: reconnect after detach, COM+ recycle while attached, several threads in one surrogate, sharing a session with VS Code, the 0.9.5 defaults in a long-lived MCP client session after a reconnect.

## Safety stance

- **No `vb6_debug_invoke`.** The extension has a tool that calls a COM method to trigger
  breakpoints. It runs real component code and may change data, and MCP has no confirmation step,
  so it is intentionally not offered (nor `vb6_debug_invoke_result`). Trigger the code path
  yourself, then use `vb6_debug_wait_for_stop`.
- **One session at a time.** `vb6_debug_start` fails while a session is active. `vb6_debug_stop`
  detaches the debugger, closes the in-process adapter and waits a bounded time for it to finish.
  When the MCP client disconnects, a live session is detached the same way.
- **Attaching freezes the target while stopped.** A plain breakpoint hit freezes the whole COM+
  process until you continue or stop, and every caller of that application waits. Prefer
  `vb6_debug_trace` for observation, and always continue or stop after a stop. For unattended use start
  with `maxStopSeconds` (for example 30): a stop older than the limit is continued by the adapter and
  listed in `autoContinued`, so a skipped breakpoint is never silent. Stop only detaches; it never
  terminates the process.
- **A function breakpoint cannot be a logpoint.** The DAP function breakpoint has no log message, so a
  function breakpoint with `logMessage` would stop the process. The VS Code tools refuse it; use
  `vb6_debug_trace` (line logpoints) for non-stopping recording.
- Attaching still needs the same rights and target conditions as the CLI and the extension
  (32-bit VB6 component, native code, PDB with CodeView info; see `vb6_debug_doctor`).
