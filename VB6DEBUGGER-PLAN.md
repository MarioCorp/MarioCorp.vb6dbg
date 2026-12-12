# vb6dbg: plan, status, and roadmap

`vb6dbg` debugs **any** VB6 COM+ component running in a 32-bit `dllhost.exe`
surrogate, from the VS Code debugger UI and from GitHub Copilot. It is product-agnostic:
no application, component, class, table, or naming convention is part of its contract.
Anything specific to a customer system is, at most, an example fixture and must never
become a dependency of the shipping code.

COM+ build, registration, and deployment are owned by whatever tooling the user already
has. The debugger consumes the deployed DLL, its matching PDB, the COM+ catalog
registration, and an activated surrogate. See [README.md](README.md) for usage and
[docs/DESIGN.md](docs/DESIGN.md) for how it works.

## Goal and non-goals

A developer must be able to:

1. Open any VB6 source file and set a source, conditional, hit-count, function, or log breakpoint.
2. Start a `vb6dbg` attach session (the component is inferred from the source file).
3. Have the debugger resolve the DLL/PDB, find the COM+ application, and wait for activation of the matching surrogate.
4. Stop on the VB6 line and inspect frames, arguments, locals, `Me`, and expressions in VS Code.
5. Continue, step, or detach without corrupting the COM+ process.

Non-goals: modifying business code, public COM signatures, or COM+ registration to make a
breakpoint work; guessing symbols, layouts, or values (unknown means *unavailable*);
debugging non-VB6 images; writing variables (disabled until it can be made safe).

### Language boundary: VB6 only

This is a VB6-only debugger. A COM+ component written in any other language (C++/ATL/MFC,
VB.NET including mixed mode, Delphi, any other native or managed COM image) is **rejected,
not debugged**, and the rejection happens before attach and before any byte is patched.

The gate is `Vb6ModuleVerifier.IsVb6Component`. It requires all of: a 32-bit (x86, PE32)
image, an import of `MSVBVM60.DLL`, and a `DllGetClassObject` export. It is enforced at four
independent points: adapter source-driven selection, `SetComponent`, `ValidateComPlusHost`,
and `ValidateExplicitPid`. A rejection is never downgraded to a warning, and the gate is never
relaxed to make a case work: if a legitimate VB6 component is rejected, that is a gate bug
to fix with a test. Rejections surface as `componentRejectionReason` in `vb6/status` with a
`component-rejected` session state.

## Status

### Status ledger (updated 2026-12-10, version 1.0.0; per-release changes are in `CHANGELOG.md`)

The tables started as the 2026-12-07 baseline and were updated with every release; an item changed by a later release says which one. Current test state: see Testing, item 2.

Evidence key: **live** = run against a real COM+ surrogate on a development machine (production-shaped VB6
components, and since 0.9.9 the probe, a generic component whose every value is known, see `tests/probe`; all built
native with symbolic debug info and deployed with their PDB); **test** = automated test only;
**none** = written but not exercised.

**Achieved and verified**

| Capability | Evidence |
| --- | --- |
| Source-driven attach to a fresh surrogate; breakpoint set before the session is replayed into it, installed (`0xCC` read back) and hit | live |
| Stop shows the VB6 frame, `Me` members, locals, strings; `evaluate Me.member` | live |
| Source-level **Step Over** (line 93 to 95) | live (first time 2026-12-07) |
| False condition never stops the target and never freezes the call; true condition stops | live |
| Continue releases the call, and the **same breakpoint re-arms** for a second call | live |
| Non-stopping logpoint trace records values; the call is never frozen | live |
| Detach reports `detached: true`; the frozen call completes with its real result; the surrogate stays usable | live (6 runs) |
| MCP server: 19 tools (16 `vb6_debug_*`, 3 read-only helpers), `vb6_debug_invoke` absent; full flow in about 4 s | live (`tools/verify-mcp-live.js`, 4 consecutive passes) |
| Raw DAP path (initialize, attach, breakpoints, stop, stack, scopes, variables, evaluate, continue, disconnect) | live (`tools/verify-complus-dap.js`, after the 2026-12-07 changes) |
| Breakpoint ids: the `setBreakpoints` response id equals the later `breakpoint` "verified" event id | live, on the wire; solid breakpoints seen in the VS Code UI on 2026-12-10 |
| Abrupt adapter death while a breakpoint is armed: the patch journal and `vb6dbg repair` (0.9.9); with the repair the call completes, without it the surrogate crashes | live (`tests/probe/kill-adapter-test.js`, plus a control run without the repair); unit tests of the journal and the repair |
| Values: every VB6 data kind against the VB6 runtime's own dump (scalars, Currency, Date, Decimal, Variants of every subtype, Enums, Types, fixed strings, fixed and dynamic arrays, objects, Collection, module variables, ByRef arguments, locals) | live (`tests/probe`: 230 of 238 values on the no-optimization build, 228 of 238 on an optimized build; every gap listed with a reason) |
| VB6-only gate, DLL/PDB identity, MSF 2.00 line reader, source matching, evaluator (including null BSTR as `""`), breakpoint policy | test |
| VSIX builds, contains the icon, MCP provider and setting; VS Code 1.149 installs it in an isolated profile | test (manifest and install only) |
| `verify-mcp-integration.ps1` runs again (19 tools, invoke absent) | live (read-only) |

**Test state, 2026-12-10 (1.0.0): 0 warnings, 526 pass, 0 fail, 0 skipped** with `VB6DBG_FIXTURES`, `VB6DBG_PROBE_DIR`, `VB6DBG_TEST_APP` and `VB6DBG_TEST_COMPONENT` set: Core 408, Symbols 17, DAP 51, MCP 50. Without the variables the fixture and probe tests are reported as skipped, with the reason. The three engine/DAP harness tests that failed on 2026-12-07 (a spawned 32-bit PowerShell not reporting its kernel32 base on Windows 11 build 26300) have passed since 0.9.5; the cause of the earlier failures was never established.

**Implemented but not verified**

| Item | Why it matters |
| --- | --- |
| VS Code UI with the packaged build | Seen 2026-12-10 (screenshots, `tests/probe/screenshots`): F5 attach, solid breakpoints, the stop, Call Stack, `Me`/Arguments/Locals/Module variables, hover, Continue between two stops, Copilot Chat open beside the session. **Not yet seen:** Step Over/Into/Out and a second attach in the UI; Copilot calling the vb6dbg tools; a quiet Debug Console (it shows the adapter's diagnostic lines at every stop) |
| Extension MCP registration (`vb6dbg.mcp.enable`) inside VS Code | Only type-checked, packaged and installed in an isolated profile |
| Copilot language-model tools end to end, recorder, `vb6_debug_invoke` warm-up | Partly run on 2026-12-09 (doctor, session start, trace, a function breakpoint with an entry stop and values); `invoke` and `step` not run; the prompts to capture the tool run are in `tests/probe/README.md` |
| Step Into, Step Out, Pause, function breakpoints, hit-count conditions | **(0.9.1 to 0.9.5: Step Into/Out and function breakpoints live-verified through MCP and raw DAP; Pause and hit-count conditions still no live run)** |
| Control lane and the "stuck handler" refusal | Seen live once; no automated test (needs a handler that can be made to hang) |
| Non-VB6 image rejection against a live surrogate | Unit tests only (a C++ PDB walked by the diagnostic CLI crashes DIA, which is why the gate runs before any PDB is opened) |
| Reconnect after detach; COM+ recycle while attached | Never run |
| Clean-machine install from the VSIX alone | Never run (needs the .NET 8 runtime) |

**Missing or open defects**

| Item | Detail |
| --- | --- |
| Patches survive an adapter that dies abruptly | Verified; since 0.9.9 each patch is journaled and `vb6dbg repair` (also run at the next session start) restores it. Without the repair a call through the patched line crashes the surrogate |
| Internal breakpoints reach the client **(0.9.1: engine hooks are flagged internal and hidden from status, events and the pending/enabled aggregation; the ntdll loader-arrest event to the client is still to be re-checked)** | The loader-arrest breakpoint (an ntdll address) is sent to VS Code as a `breakpoint` event with no source (seen live; predates today) |
| Shared session | VS Code and MCP cannot both own one surrogate; design chosen below |
| Function return slot shown twice in Locals | **(0.9.4: the hidden return-value pointer is labelled `[out, retval]` and the function-named local is explained; the duplicate itself is still listed)** |
| ntdll chosen as the highest-address module (`EnableFactoryArrest`) | A wrong guess writes into a live process; also a hard-coded address in a comment |
| Step Over has no frame-depth check and can silently fall back to single-stepping | Reasoned from code, not reproduced |
| Step Over across a call that does real work can run to the caller (F24) | Reproduced on real components in 0.9.8, cause not found; Continue and later-line breakpoints are fine. Deferred by the owner in favour of value accuracy |
| The Debug Console shows the adapter's diagnostic lines at every stop | Seen in the 2026-12-10 screenshots; cosmetic |
| VSIX contents | **(0.9.3: one copy of the DIA provider)**; whether to ship PDBs is still a decision |
| No CI, `build-runtime.ps1` does not verify the bundled DIA DLL | The single version source exists since 0.9.3 (`Directory.Build.props`, checked by `deploy.ps1`); `vb6dbg --version` and the doctor version since 0.9.6. See roadmap phase C |
| Arrays, `a(i, j)`, `LBound`, `UBound` and ByRef arguments **work since 0.9.1**. UDTs, fixed-length strings, fixed-size arrays, arrays of UDTs, `Collection`, module variables and enums decode since 0.9.9 (measured on the probe). Still open: other function calls and nested chains, `Scripting.Dictionary`, `WithEvents` values, the values of `Static` locals (not in the PDB); no break on runtime errors; one fake thread | Limits |

### Implemented

**Engine**
- Native attach/launch with WOW64 x86 context, module tracking, safe detach (`DebugSetProcessKillOnExit(false)`; teardown restores patched bytes and rewinds parked threads on the engine thread).
- Software INT3 breakpoints with transactional install (claim, write, read-back, then enable), restore, single-step re-arm, and re-resolution when the image is re-mapped at a new base.
- Source, function (prologue-safe, qualified `Module!Class.Member`), address, conditional, **hit-count**, and **logpoint** breakpoints. A logpoint never stops the target.
- Source-level Step Over/Into/Out using temporary thread-filtered patches on the function's line RVAs and the caller return address.
- VB6 runtime-error code mapping (`0x800Axxxx` to `Err.n name`) in the journal.

**Symbols**
- DIA for symbols and types, plus a from-scratch reader for legacy MSF 2.00 ("JG") PDB line tables, with the segment base chosen per function window. Since 0.9.9 the built-in reader is the only line source for a legacy VB6 PDB: the native DIA line call faults for a procedure with an empty body (found on a real PDB and reproduced on the probe), and both sources gave identical records for all 54,785 functions compared across 279 PDBs.
- RVA-to-line resolution constrained to the containing function; exact matches are authoritative.
- CodeView (NB10) identity validation of DLL against PDB, rejecting stale pairs.
- Deterministic source-to-DLL/PDB matching (exact, mapped, controlled-basename tiers) with ambiguity diagnostics; VB6 gate and identity checks run before the PDB is opened, because non-VB6 PDBs can crash `msdia100`.

**Values**
- Scalars, `BSTR`, `Variant` of every subtype, `Decimal`, `Currency`, `Date`, Enums, object references (class found from the vtable for `As Object`/Variant-held objects), arrays of any dimension (fixed, dynamic, of Types), user-defined Types, fixed-length strings, `Collection` contents, variables of standard modules; explicit read-failure states.
- PDB parameters and locals, with types recovered from the procedure's source when the PDB leaves them unresolved; `Me` read from its stack slot.
- `Me` members from PDB symbols, or from a **source-derived layout** whose rules were measured on the probe (public variables first, `WithEvents` no slot, 4-byte packing, inline fixed strings and Types; see `docs/DESIGN.md`), trusted only when the object's vtable lies inside the component image and verified slot by slot.
- Expandable component objects, `object.member`, and bare member names in expressions.

**COM+ runtime**
- Application lookup by name or GUID, component registration lookup, automatic application discovery.
- Activation watcher that snapshots pre-existing surrogates and binds only to the one this activation creates; early attach before the component DLL maps.
- Host validation before attach (AppID, WOW64, liveness, loaded path, DLL/PDB identity).

**DAP and VS Code**
- Standard requests: initialize, launch, attach, breakpoints (line/function/exception acknowledgement), threads, stackTrace, scopes, variables, evaluate, continue, next/stepIn/stepOut, pause, disconnect, terminate.
- Capabilities advertised: conditional, hit-conditional, log points, function breakpoints, evaluate for hovers.
- Custom requests: `vb6/status`, `vb6/continue`, `vb6/stop`, `vb6/terminate`, `vb6/stack`, `vb6/scopes`, `vb6/variables`, `vb6/evaluate`, `vb6/snapshot`, `vb6/readMemory`, `vb6/traces`, `vb6/doctor`.
- Stable frame and variable ids for the duration of one stop; invalidated only by a new stop or a resume.
- Extension: `vb6` language, gutter breakpoints, debug configuration provider (F5 without a `launch.json`), `vb6dbg.*` settings, 18 Copilot tools.
- Breakpoints in non-VB6 files are ignored and never used for component inference.
- Extension recorder: stops and logpoint output are recorded per session (bounded), so `vb6_debug_wait_for_stop`, `vb6_debug_snapshot`, and `vb6_debug_trace_read` can answer after the session ends. `vb6_debug_invoke` waits for `replayDrained` (bounded) before calling.

**Doctor**
- Read-only preflight (`vb6dbg doctor`): source-to-DLL/PDB mapping, VB6 gate, PDB identity, build settings, COM+ registration. It reads `CodeViewDebugInfo` and the project's `Path32` output folder to tell "no PDB built" from "PDB not deployed", and it lists the continuation lines that may never fire on a Fast Code build.

**MCP server (optional)**
- `vb6dbg serve --mcp` hosts the same DAP adapter in-process and exposes the 16 `vb6_debug_*` tools (names and schemas match the extension) plus three read-only helpers. `vb6_debug_invoke` is intentionally absent: it runs real component code and MCP has no confirmation step. See `src/Vb6Debugger.Mcp/README.md`.

### Validated live

On 2026-11-30 a small production VB6 COM+ component (two classes, ADO data access, built
native with symbolic debug info) was debugged end to end from VS Code:

- Source-driven attach with no `component` named; the DLL and PDB were inferred from the open `.cls`. A breakpoint in an unrelated C++ file in the same workspace was correctly ignored.
- Three breakpoints verified (`0xCC` read back), then hit in the 32-bit surrogate when a client called the component.
- `Me` decoded with all 13 members, including strings loaded from the database after the statements ran; typed object locals; the fully built SQL string; `Me.member` arithmetic in `evaluate`.
- Source-level Step Over; Continue from the VS Code UI (F5); clean detach with the surrogate left running.
- Two defects found and fixed during the run: wrong line numbers on stops whose RVA is shared with another module's line stream, and breakpoint inference picking a non-VB6 file.

An earlier run on a different component covered conditional breakpoints, stepping, and
typed locals. Both used a debug build created by the project owner's normal build tooling.

On 2026-12-01 a small VB6 COM+ component with a read-only method (built as a Fast Code
native build with symbolic debug info, then redeployed with its PDB) was debugged from the
VS Code UI through an attach configuration that names the application and the component:

- The breakpoint stayed unverified (hollow) until the first client call loaded the DLL, then became verified (`INT3 install verified`, line RVA read back) and was hit.
- Call Stack named the VB6 frame (`Class::Method`, line 95); Variables decoded `Me` members and object locals; Continue returned the call, and the client received the method's result.
- Observed: a client call that only creates the object is enough to activate the surrogate and let the debugger attach; a later call then hit the breakpoint.
- Defects seen and handled: a null `BSTR` was shown as `Nothing` (now shown as `""`), and the function return slot still appears twice in Locals (open, see Known limits). The helper client script could not call methods because VBScript has no `CallByName` (fixed).
- Not exercised that day: Step Over, conditions, logpoints, the Copilot tools, and the MCP attach path (Step Over, conditions, logpoints and the MCP path were exercised on 2026-12-07, see below).

On 2026-12-07 the MCP server (`vb6dbg serve --mcp`) was driven end to end against a production-shaped
VB6 COM+ component on a local development machine (`tools/verify-mcp-live.js`, four consecutive passes):
breakpoint set before the session, source-driven attach, `wait_for_stop` with a snapshot, **first live
Source Step Over** (line 93 to 95), `evaluate`, `continue`, detach, and the frozen client call completing
with its result afterwards. A whole run takes about 4 seconds.

- Root cause of the earlier "adapter stops answering after a stop" failure, found with the new trace:
  `DiaSymbolProvider.FindMsDiaDlls` built its candidate list eagerly, so **every** provider creation ran a
  recursive scan of both Program Files trees (about 6 s with endpoint security). A stack walk created a
  provider per loaded module, so one snapshot took minutes with the target frozen. Fixed: lazy search, cache
  of the DLL that worked, frame resolution against the owning module only, symbols opened only for a real
  VB6-gated image. Symbol load went from about 6000 ms to about 25 ms; attach replay from 31 s to 3 s; doctor
  from 19 s to 0.3 s.
- VS Code UI path: seen on 2026-12-10 for F5 attach, breakpoints, stop, Call Stack, Variables, hover and Continue (screenshots in `tests/probe/screenshots`). Not yet verified: stepping and a second attach in the UI, and the extension's own MCP registration.

On 2026-12-09 and 2026-12-10 the accuracy work was run live (details per release in `CHANGELOG.md`):

- **Probe component** (`tests/probe`, generic): the debugger reproduced 16.7% of the probe's values on 0.9.8 and 230 of 238 on 1.0.0 (228 of 238 on an optimized build); each remaining gap is listed with its reason in `tests/probe/known-gaps*.json`. This found the layout rules, the missing types, the native DIA crash and the abrupt-exit problem.
- **Real components** (debug builds of many production components, each class's `Me` members compared with the values the component itself exports): 0.9.8 first sweep 44 runs, 2,084 members read, 1,721 compared, 1,720 equal (the one difference was the Decimal decode, fixed). A second run with 0.9.8 (98 runs) had 4 runs with differences or withheld members, all from user-defined Type members; with 0.9.9 those 4 runs are exact, and a 28-run sample reproduced 325 of 325 compared members. The full run over every class (about 900 methods) was not completed.
- **VS Code UI** (2026-12-10, against the probe): F5 attach, solid breakpoints, the stop, Call Stack, `Me`/Arguments/Locals/Module variables, array/Collection/object children, hover, Continue to the second stop, Copilot Chat open beside the session (screenshots in `tests/probe/screenshots`).

### Known limits and open issues

- **Multi-line expressions.** With *Fast Code*, a breakpoint on a continuation statement inside a long concatenation block may never fire (the optimizer folds it). Break on the statement after the block, or build with No Optimization.
- **Locals presentation.** A function's return slot still appears twice in Locals (seen live: once as an empty string, once as `Nothing`). `isByRef` is no longer sent for locals. A null `BSTR` is shown as `""`.
- **Optimization value.** In a `.vbp`, `OptimizationType=2` is No Optimization and `0` is Fast Code. Some build tooling writes `0` and calls it No Optimization. The doctor warns when a project is not at 2; check the Compile tab in the VB6 IDE if in doubt.
- **Expressions.** No function calls except `LBound` / `UBound`, no nested object chains beyond one hop, no assignment. Array indexing `a(i)` / `a(i,j)` works for the first 100 decoded elements (0.9.1).
- **Threads.** `threads` reports a single thread; Pause uses `DebugBreakProcess`, which can land on a foreign thread.
- **Runtime errors.** There is no break on a VB6 runtime error; `On Error Resume Next` hides them.
- **Multiple modules.** One component DLL is debugged per session; library DLLs loaded into the same surrogate are not stepped into. Objects of other VB6 modules are shown (fields from their PDB-located class source, 0.9.8), but their code cannot be stepped.
- **Step Over across a call that does real work** can run to the caller instead of stopping on the next line (open since 0.9.8 testing; Continue and breakpoints are unaffected).
- **Layouts.** A source-derived `Me` layout follows rules measured on the probe (public variables first, `WithEvents` no slot, 4-byte packing, inline fixed strings/Types, 28-byte fixed-array blocks; see `docs/DESIGN.md`) and is verified slot by slot (0.9.7); it is withheld from the first implausible member, and from the first member whose size cannot be determined. Fixed-length strings, user-defined Types, fixed-size arrays, arrays of Types, Enums and `Collection` decode since 0.9.9. Not decoded: `Scripting.Dictionary` and other library objects, `WithEvents` values, `Static` locals.
- **P-Code and unoptimized-vs-optimized.** P-Code components have no native code to patch. Optimized builds can place locals outside their stack slot and move stores across lines; measured on the probe's optimized build (228 of 238 values), the stop carries a `buildWarning` when the `.vbp` says the component is optimized.
- **Debug Console.** It shows the adapter's diagnostic lines (`native ... INT3 hit ...`, `vb6/status state ...`, `symbols loaded ...`) at every stop; cosmetic.
- **Distribution.** The adapter needs the .NET 8 runtime installed.
- Stopped targets freeze the whole COM+ process; long stops can hit transaction or call timeouts. `maxStopSeconds` (setting `vb6dbg.maxStopSeconds`, default off) continues a stop automatically after the limit on every client path.

### Detach and surrogate lifecycle contract

What "detach leaves the surrogate usable" means, and what it does not:

| Situation | Contract | Evidence |
| --- | --- | --- |
| Normal detach (stopped or running) | Patches are removed, parked threads rewound, queued INT3 events drained, then the debugger lets go. The surrogate keeps running and stays usable. | Live, 4 runs: `detached: true`, loop ended, surrogate alive |
| Call frozen at a breakpoint when detach arrives | The call is released and completes normally with its real result. Detach never cancels or fails an in-flight COM call. | Live: client received the method result after detach |
| Another request is stuck | `vb6/stop`, `disconnect`, `terminate` and `vb6/status` run on a control lane and never wait behind it. A new inspection request is refused at once (with the reason) once a handler has run 20 s. | Live (stuck-handler run); no unit test, a handler that can be made to hang is needed |
| Detach cannot finish within 10 s | Reported as a failure, never as success. The message says to end the adapter process. | Live |
| Adapter process ends abruptly (kill, crash) | Windows detaches the target (`DebugSetProcessKillOnExit(false)`). The adapter's INT3 patches stay, but each was journaled (`%LOCALAPPDATA%\vb6dbg\patches`): `vb6dbg repair [--pid N]` puts the original bytes back, and the next session start does it for every journal whose debugger is gone. Without the repair a later hit of a patched line raises an unhandled breakpoint exception in the surrogate. | Live (0.9.9, `tests/probe/kill-adapter-test.js`): adapter killed with a breakpoint armed, `vb6dbg repair`, the call completes; the control run without the repair fails (the surrogate crashes). Unit tests of the journal and the repair |
| Timeouts and pending I/O while stopped | Stopping freezes every thread, so client-side or transaction timeouts can expire while stopped; the component may then fail the call after continue. This is business behaviour, not a debugger fault. | **Unverified** |
| Reconnect after detach; COM+ recycle while attached | Not defined yet. | Untested |

Open work for the contract: a test hook for the stuck-handler path. The abrupt-exit row was verified live in 0.9.9 (`tests/probe/kill-adapter-test.js`).

Diagnostics: set `VB6DBG_TRACE_FILE` to a path for a flushed, timestamped trace (requests with durations, engine
journal, watchdog every 5 s for a request still running or a held protocol write lock, symbol load phases).

## Roadmap

Agreed order, with the exit criterion that closes each phase. Phases A and B are what the next VSIX waits on.

### Phase A: the first stable release (done: 1.0.0, 2026-12-10)

1.0.0 is the engine of 0.9.9 with the documentation and the proof that go with it (extension page with screenshots, known limits). The path to it: 0.9.1 arrays, line snapping, entry frames, arguments, shared addresses, canonical paths, condition errors; 0.9.3 stable breakpoint ids, F5 condition validation, opt-in auto-continue, `Me` at procedure entry; 0.9.4 findings of the MCP verification; 0.9.5 the AI gets the full session, auto-continue in the adapter; 0.9.6 `vb6dbg --version`, the version in the doctor report, the worked-example extension page; 0.9.7 the `Me` layout check; 0.9.8 Decimal Variants, one source file per function, object expansion; 0.9.9 the probe-driven accuracy release (measured layout rules, Types, fixed arrays, Collection, module variables, late-bound class names, the native-crash fix, the patch journal and `vb6dbg repair`). Per-release detail: `CHANGELOG.md`.

What remains of Phase A:

1. **Finish the VS Code UI check.** The main flow was seen on 2026-12-10 against the probe (screenshots in `tests/probe/screenshots`). Still to see: Step Over/Into/Out in the UI, the same on a second attach, Copilot calling the vb6dbg tools (prompts in `tests/probe/README.md`), and a quiet Debug Console.
2. **Make an abrupt adapter exit recoverable. Done in 0.9.9** (patch journal, `vb6dbg repair`, repair at the next session start; verified live). Remaining: also restore on `ProcessExit` and unhandled exceptions where the process still runs.
3. **Stop sending internal breakpoints to the client.** Exit: only breakpoints the user set produce `breakpoint` events.
4. **Triage the 3 failing engine tests. Done:** they pass since 0.9.5.
5. **Release hygiene.** Done: a refreshed description, `npm run deploy`, one copy of `msdia100.dll`, `CHANGELOG.md`, a version-less runtime copy for MCP clients, the screenshots inlined into the packaged README (`deploy.ps1`). Still open: decide on shipping PDBs; `repository` in `package.json` (no git remote yet; with it the inlining step can go).

### Phase B: one session for VS Code and MCP

The process that owns the engine also serves DAP over a per-user named pipe; VS Code attaches as a DAP client
(`DebugAdapterNamedPipeServer`) and the MCP server is a second client of the same adapter. This is simpler
than relaying every tool and event through the extension. Needed: the adapter serves several clients (events
fan out, responses route back), a client disconnect detaches only that client, and the engine ends only on an
explicit stop. `vb6_debug_invoke` stays out of MCP. Exit: press F5 in VS Code and see the stop; an MCP client
reads the same stop with `vb6_debug_wait_for_stop` and steps it; F5 in the UI releases the MCP wait.

### Phase C: hardening

- Choose ntdll by module name (SysWOW64 for 32-bit), check the export is executable, fail closed; add a frame-depth check to Step Over and stop silently falling back to instruction stepping.
- Bound DAP header reads and tell a malformed frame from end of stream.
- `build-runtime.ps1`: publish to a temp folder and swap on success, verify the DIA DLL signature and a pinned hash.
- Defensive JG header parsing; log swallowed exceptions with throttling.
- The version source exists (`Directory.Build.props`, MCP `serverInfo`); `vb6dbg --version` and the version in the doctor report exist since 0.9.6; still to add: `repository` in `package.json` (no git remote yet).
- CI that builds and runs the offline tests on every commit.
- A test seam so the stuck-handler refusal and the control lane are covered by default tests (`IDebugEngine` or a request-handler hook).
- Move the extension recorder into a module without a `vscode` import and add `node:test` tests.

### Phase D: coverage and distribution

- Live evidence for a component with `Declare` (`Implements` and user-defined Types are covered by the probe); reconnect after detach; COM+ recycle while attached; hit counts and Pause; the Copilot loop unattended.
- Self-contained publish option and a clean-machine install test.
- Hide the duplicate return-slot local; real thread list and a non-injecting Pause; break on VB6 runtime errors.

### Later

- Multi-module sessions; expression functions and nested or indexed access (only with confirmed layout and bounds); `Scripting.Dictionary`, `WithEvents` values; `supportsSetVariable` with safe writes; Copilot recipes (preflight, trace, invoke, read, fix in one loop).

## Testing

Run in this order and stop at the first failed gate.

1. **Build:** `dotnet build .\Vb6Debugger.sln` (0 warnings, 0 errors expected).
2. **Automated tests:** `dotnet test .\Vb6Debugger.sln` (Core, Symbols, DAP, MCP). Expected today (1.0.0, with `VB6DBG_FIXTURES`, `VB6DBG_PROBE_DIR`, `VB6DBG_TEST_APP` and `VB6DBG_TEST_COMPONENT` set): Core 408, Symbols 17, DAP 51, MCP 50, 0 failures, 0 skipped; without the variables the fixture and probe tests are reported as skipped. The MCP tests run the real server over in-memory pipes and never touch a live target. Tests that need a deployed DLL/PDB pair read them from the folder named by the `VB6DBG_FIXTURES` environment variable and are reported as skipped, not silently passed, when it is unset.
3. **Raw DAP smoke test:** `tools/verify-complus-dap.js` drives initialize, attach, breakpoints, stop, `vb6/stack -> scopes -> variables -> evaluate`, continue, and disconnect against a live surrogate. It is fully parameterized through environment variables: `VB6_VERIFY_SOURCE`, `VB6_VERIFY_LINE`, `VB6_VERIFY_METHOD`, `VB6_VERIFY_APP`, `VB6_VERIFY_SYMBOLS` (all required), plus optional `VB6_VERIFY_COMPONENT`, `VB6_VERIFY_LOCALS`, `VB6_VERIFY_SOURCE_MAP` (JSON), and `VB6_VERIFY_SOURCE_DRIVEN=1`. It starts `tools/hold-com-client.vbs` in the 32-bit script host to call the component; set `VB6_HOLD_PROGID`, `VB6_HOLD_METHOD`, and optionally `VB6_HOLD_PROPS` (`Name=Value;...`) for it, and `VB6_HOLD_SECONDS` to hold the object for a fixed time when stdin is closed (for example from a background job). The helper uses `Execute` because VBScript has no `CallByName`; method and property names are validated as plain identifiers first.
4. **MCP live check:** `tools/verify-mcp-live.js` runs the MCP server through preflight, a breakpoint set before the session, start, `wait_for_stop`, Step Over, `evaluate`, `continue`, `stop`, and checks that the frozen client call completes. It takes the same `VB6_VERIFY_*` and `VB6_HOLD_*` variables (plus optional `VB6_VERIFY_EVAL`) and exits non-zero on any failed check. The COM+ application must have **no running surrogate** when it starts, because the debugger binds only to a surrogate created after the session starts.
5. **Live scenarios:** `tools/verify-live-scenarios.js` runs `trace`, `conditionFalse` and `twoHits` (and, only when named, the destructive `abruptKill`). It recycles the COM+ application before each scenario, so point it at a development application only.
6. **Diagnostics:** set `VB6DBG_TRACE_FILE` for a flushed, timestamped adapter trace (requests with durations, the engine journal, a 5 s watchdog for a request still running or a held protocol lock, symbol load phases). `vb6dbg pdb <pdb>` prints how long the DIA data source and PDB took to load.
7. **Probe ground truth (0.9.9):** build the probe (`tests/probe/Build-Probe.ps1`), install it (asks for approval: it creates a throwaway COM+ application), then `node capture-probe.js capture` and `node compare-probe.js capture`: every value the debugger shows is compared with the VB6 runtime's own dump, per type, and the run fails on a new failure, a stale known gap or a changed probe. `kill-adapter-test.js` proves the abrupt-exit repair. Remove the probe afterwards (`Remove-Probe.ps1`, `Cleanup-ProbeRegistry.py`). Details: `tests/probe/README.md`.
8. **VS Code UI test:** install the VSIX, attach, stop, and confirm Call Stack, Variables (`Me`, Arguments, Locals), Watch, hover, stepping, Continue, and detach/reconnect.

### Failure classification

| First missing evidence | Investigate |
| --- | --- |
| VS Code cannot start the adapter | VSIX contents, .NET 8 runtime, bundled DIA provider, extension activation |
| Attach finds no AppID or PID | COM+ catalog, application name/GUID, elevation, activation timing |
| Breakpoint stays pending | `vb6dbg doctor`: source map, DLL/PDB identity, module load, function match, line has code |
| Named frame, empty values | Optimization level, function-start RVA, symbol locations, memory decode, layout evidence |
| DAP has values, UI is empty | DAP framing, frame ids, variable references, extension runtime |
| Stop and Continue work, client fails | Component or application business logic, separate from debugger correctness |

Preserve the raw DAP journal (`vb6/status`) for every failed run, and never fix a later layer by changing an earlier product component.

## Acceptance gates

The debugger is complete when all of these hold (status of 2026-12-10, version 1.0.0):

- [x] Solution builds; tests pass with no unexplained skips (1.0.0: 0 warnings, 526 pass, 0 fail, 0 skipped with `VB6DBG_FIXTURES`, `VB6DBG_PROBE_DIR`, `VB6DBG_TEST_APP` and `VB6DBG_TEST_COMPONENT` set: Core 408, Symbols 17, DAP 51, MCP 50; each fixture test is reported as skipped, with the reason, when its variable is missing).
- [x] A source breakpoint selects a DLL/PDB without a manually entered PID or component.
- [x] A real 32-bit surrogate loads the component and the breakpoint becomes verified.
- [x] VS Code Call Stack and Variables show the stopped VB6 frame with decoded values (2026-12-10: `Me`, Arguments, Locals, Module variables, hover; screenshots in `tests/probe/screenshots`).
- [x] Continue works from the VS Code UI (between two stops, 2026-12-10) and detach leaves the surrogate usable.
- [ ] Source-level Step Over/Into/Out work from the VS Code UI (live through MCP and raw DAP since 0.9.1; not yet seen in the UI).
- [x] The VB6-only gate rejects a non-VB6 image before any breakpoint is installed.
- [x] No component-specific layout or name fallback exists in the shipping path (the repository contains no product names; layouts follow rules measured on the generic probe).
- [x] Values are checked against ground truth: the probe reproduces 230 of 238 values on a normal build and 228 of 238 on an optimized build, every gap listed with its reason (`tests/probe/known-gaps*.json`); the probe tests and `compare-probe.js` fail on a regression, a stale gap or a changed probe.
- [x] A live sweep compared what the debugger reads from real components with what the components export themselves: 0.9.8 first run 44 runs, 2,084 members read, 1,721 compared, 1,720 equal (the one difference, the Decimal decode, was fixed); second 0.9.8 run 98 runs, 4 with differences or withheld members, all from user-defined Type members, exact with 0.9.9; a 28-run sample with 0.9.9: 325 of 325 equal.
- [ ] The full live sweep over every class of every component (about 900 methods) completes with no difference (not completed: the tooling for it was removed after the partial run).
- [ ] Step Over lands on the next line across any call (open: see the known limits).
- [ ] Copilot tools verified end to end in a live session (doctor, trace, invoke, snapshot, step). Partly: a live Copilot run on 2026-12-09 covered doctor, session start, trace and a function breakpoint with an entry stop and values, and Copilot Chat was seen running beside a live DAP session on 2026-12-10; `invoke` and `step` were not part of it, and the extension code added since 0.9.5 (function-logpoint refusal, `maxStopSeconds`, `touchedOnly`) has not been run in VS Code. The MCP path covers the same adapter. The prompts to capture the tool run are in `tests/probe/README.md`.
- [x] MCP server drives a full live session (preflight, breakpoint before start, stop, Step Over, evaluate, continue, stop) and the frozen client call completes (2026-12-07, 4 consecutive passes); in 0.9.9 and 1.0.0 the probe harness drives the real server through start, breakpoints, stop, snapshot, variables, continue and stop, and the installed 1.0.0 answers the handshake and the doctor.
- [~] VS Code UI shows solid breakpoints and Call Stack/Variables with the packaged build: seen 2026-12-10 (screenshots). Open: a quiet Debug Console (the diagnostic lines are shown at every stop), stepping and a second attach in the UI.
- [x] Arrays, line snapping, entry frames, Step Into/Out, stable breakpoint ids, shared addresses and condition errors work on a real component through MCP and raw DAP (0.9.1 to 0.9.3, live evidence in `docs/IMPROVEMENT-PLAN.md`).
- [x] The AI client gets the full debug session by default: all `Me` members, element values, every breakpoint, 64 frames; filters are opt-in only (0.9.5; owner decision).
- [x] A forgotten stop cannot freeze a COM+ process for ever when `maxStopSeconds` is set, on every client path (MCP, F5, raw DAP; 0.9.5). Verified live on raw DAP after the move into the adapter; the MCP path was verified live before the move (0.9.3/0.9.4) and not re-run since; F5 in the VS Code UI is not run.
- [x] An abrupt adapter exit can be repaired without recycling the COM+ application (0.9.9, `vb6dbg repair`; verified live with the probe, with a control run that fails without the repair).
- [x] A VB6 PDB cannot trigger a native fault in the line lookup: line records of legacy PDBs never go through the DIA call that faults on an empty procedure (0.9.9; identical to DIA on 54,785 functions in 279 PDBs; regression test on the probe).
- [ ] VS Code and MCP share one live session.
- [~] Three unrelated VB6 components, including one that uses `Implements`, one with a user-defined type, and one with `Declare`, each have separate live evidence. Covered: many production components, `Implements` and user-defined Types (the probe; user-defined Type members also on real components). Not covered: `Declare`.
- [ ] Reconnect after detach, and COM+ recycle while attached, are tested.
- [ ] Clean-machine install from the VSIX alone.

## Licensing and distribution

AGPL-3.0-only. Keep source, build, architecture, elevation, COM+, DIA, and deployment
prerequisites documented. Do not add generated binaries, logs, or machine-specific
artifacts to the repository. `Vb6Debugger.Mcp` is optional and is not required for the VS
Code debugger or the Copilot integration.
