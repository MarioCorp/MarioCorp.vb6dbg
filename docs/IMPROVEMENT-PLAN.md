# vb6dbg improvement plan

Status date: 2026-12-10, version 1.0.0. This file records what became of the review and live-test findings, and what is still open. It was rewritten on 2026-12-09: findings that are fixed keep one line each, with the release and the evidence; the long defect write-ups and code line references of the earlier drafts were dropped because the code moved. Scope, ledger, roadmap and acceptance gates: [VB6DEBUGGER-PLAN.md](../VB6DEBUGGER-PLAN.md). Per-release changes and their evidence: [CHANGELOG.md](../CHANGELOG.md); the live-test results are summarised in the plan's "Validated live" section.

The debugger is product-agnostic. Every item below is justified by general VB6 and COM+ behaviour, never by one component.

## Owner decisions that shape the code

1. **An AI client gets the full debug session by default** (decided 2026-12-09, after 0.9.4 hid data and was reversed in 0.9.5). All `Me` members, arguments, locals, array element values, every breakpoint and 64 frames come back unless the caller narrows them (`arrayPreview: bounds`, `summary`, `touchedOnly`, `maxMembers`, `meMembers`, `maxFrames`). No redaction or trimming default may be added.
2. **Arrays are a must-have** (2026-12-08): shipped in 0.9.1.
3. **Unbound line policy:** a line without code snaps forward inside its procedure and reports `bindKind: snapped`; a line outside a procedure, or a block keyword (`Else`, `Case`, `Next`, `Loop`, `Wend`, `End If/Select/With`), stays pending with a reason.
4. **Stop policy:** a stop is reported (`stopAgeSeconds`); automatic continue is an opt-in per session (`maxStopSeconds`), listed in `autoContinued`, so a silent continue cannot hide a hit.
5. **MCP server is kept** (2026-12-07); `vb6_debug_invoke` stays out of it because it runs real component code without a confirmation step.

## Done

| Item | Release | What changed | Evidence |
|---|---|---|---|
| P0-3 entry frame | 0.9.1 | A stop exactly at a procedure's first byte is an entry (`EntryFrameDetector`); the real caller is frame 1; Step Out from an entry uses `[ESP]`; `Me` and arguments read at the entry (`Me` is the first stack argument, 0.9.3). | Live (MCP, raw DAP) |
| P0-4 missing line | 0.9.1, 0.9.3 | No fallback to the procedure entry; snap forward inside the procedure; `requestedLine`, `boundLine`, `bindKind`, `pendingReason` everywhere; block keywords stay pending with a hint. | Live sweep of two real files (3,206 exact, 2,498 snapped forward, 566 pending with a reason, 0 violations), plus a fixture test over every line of every file (`VB6DBG_FIXTURES`) |
| P1-8 several breakpoints per address | 0.9.1, 0.9.3 | Owner list per address, per-owner hit decision without short-circuit, patch lifted only when no owner remains; a breakpoint claimed while a thread steps over the address no longer writes the INT3 under it. | Live |
| P1-9 canonical paths | 0.9.1 | One canonical spelling per source file in MCP and the adapter; relative paths refused with a message. | Live |
| P1-10 internal breakpoints, stable ids | 0.9.1, 0.9.3 | `Breakpoint.Internal` hooks survive client replacement; `setBreakpoints` / `setFunctionBreakpoints` replace by difference, so unchanged breakpoints keep id, address, state and hit count. | Live (MCP and raw DAP, including an edit while stopped) |
| P1-11 arrays | 0.9.1 | SAFEARRAY reader (header, bounds, first 100 elements, read-only, every size validated), declaration-order dimensions, expandable children, evaluator `a(i)`, `a(i, j)`, `m(2)(3, 1)`, `LBound`, `UBound`. | Live (a real `GetRows` result, row count equal to the database); oleaut32 as oracle in a test |
| P1-12 declarations, arguments | 0.9.1 | Arguments are their own scope, decoded from the declared type and ByVal/ByRef; a declared `Variant` decodes as a Variant; hidden return pointer labelled `[out, retval]` (0.9.4); `vb6dbg pdb-symbols`. | Live |
| P1-13 outer-frame `Me` | 0.9.1 | The evaluator uses the frame's own `Me`; outer frames carry it. | Live |
| P1-14 condition errors | 0.9.1, 0.9.3 | Unparseable conditions and logpoint expressions are refused at set time in MCP, and (0.9.3) reported unverified and not installed in raw DAP/F5; a runtime failure stays fail-open and the stop reports `conditionError`. | Live |
| P1-15 response size | 0.9.1, reversed 0.9.5 | Built as defaults, then made opt-in only: the defaults show everything (owner decision 1). | Live (0.9.5 defaults, array values in the default summary) |
| P1-16 stop age | 0.9.1, 0.9.3, 0.9.5 | `stopAgeSeconds`; `maxStopSeconds` auto-continue, in the adapter since 0.9.5 (F5, Copilot, raw DAP, MCP), `autoContinued` list, Debug Console line, setting `vb6dbg.maxStopSeconds`. | Live on raw DAP in 0.9.5 (two forgotten stops released after 6 s, client call completed); MCP path live in 0.9.3/0.9.4 before the move into the adapter, not re-run |
| P1-4 MCP status | 0.9.0 | Supported server: opt-in registration, detach contract, trace file. | Four live passes |
| P1-6 one version source | 0.9.3 | `Directory.Build.props`, checked by `deploy.ps1`; MCP `serverInfo` reports it. | Installed binary and MCP `serverInfo` report 1.0.0 |
| P2-2 DIA deep scan | 0.9.0 | Lazy search, cached DLL, nearest-module stack resolution. | Symbol load about 6 s to 25 ms |
| Function logpoint stop | 0.9.5 | The DAP function breakpoint has no `logMessage`, so VS Code dropped it and the breakpoint stopped the process. The extension now refuses the combination and points to `vb6_debug_trace`; the engine was already correct. | Root cause live (MCP function logpoint did not stop); refusal not exercised in the UI |
| `vb6dbg --version`, doctor version, `launch.json` schema fields, worked-example extension page | 0.9.6 | Also in 0.9.6: breakpoints requested before the application activates are listed by status as `Registered` (F13), and the start/set/trace results carry the full status instead of a summary (F12). `--version` prints the single-source version (one `ProductVersion` helper also serves the MCP `serverInfo`); the doctor report carries it (CLI first line and JSON, `vb6/doctor`, `vb6_debug_doctor`); `maxStopSeconds` and `arrayPreview` are in the attach/launch schema; the README (the extension page) has a choose-your-way table and three worked examples (stop on a line, logpoint, AI-driven). | CLI run; JSON validated; not seen in the VS Code UI |
| 1.0.0 release | 1.0.0 | No engine change: documentation, the extension page with screenshots, known limits, version 1.0.0 | Screenshots of a live VS Code session (`tests/probe/screenshots`) |
| Probe-measured layout and types; Collection; late-bound classes; module variables; native DIA crash; patch journal | 0.9.9 | A probe component (`tests/probe`, generic, the VB6 runtime's own dump as oracle) reproduced 16.7% of 192 values on 0.9.8. Fixes: Public variables first and `WithEvents` no slot in the `Me` layout, inline fixed strings / fixed arrays / user-defined Types with measured alignment, constants and Enums from the project and its type libraries, arrays of Types, `Collection` (validated chain), the class of late-bound objects (vtable stubs to PDB names), Module variables (scope, snapshot, expressions), Static locals listed with a note, Error/Date/Currency display; line records of legacy VB6 PDBs only from the built-in reader (DIA faults natively on an empty procedure); INT3 patch journal and `vb6dbg repair`; `buildWarning` for optimized builds | Live probe: 230 of 238 values (no-optimization build), 228 of 238 (optimized build), every gap listed with a reason; DIA and built-in reader identical on 54,785 functions in 279 PDBs; adapter kill with a breakpoint armed, repair, call completes (and crashes without the repair) |
| Decimal Variants misread (F20), line records of other files mixed into a function (F21), Enum slot withheld members (F22), no-source step hang (F23), object fields not expandable / other-module objects (F25), `maxFrames` on wait/step | 0.9.8 | Win32 DECIMAL byte order; one source file per function in the legacy PDB reader; object slot below 64 KB is a Long; adapter refuses to step outside the component; object fields expand (2 levels, cycle guard) and objects of other VB6 modules are laid out from their PDB-located class source | Live sweep of three large components rebuilt as debug builds (44 runs, 1,720 of 1,721 compared members equal before the fixes, every failure re-run clean after); unit tests; invariant test over every fixture PDB |
| Wrong `Me` values after the first `Double` (F17), no layout check (F18), raw error for a bad string (F19) | 0.9.7 | VB6 packs `Double`/`Currency`/`Date` to 4 bytes (the provider padded to 8, shifting every later member by 4); source-derived layouts are verified slot by slot and withheld from the first implausible member (`layout unverified`, `meLayoutWarning`); a bad string pointer says so. | Live: a 64-member class compared member by member with the component's own exported values; `SourceLayoutAccuracyTests` |
| Schema drift | 0.9.5 | `ExtensionSchemaSyncTests` compares `package.json` and `ToolCatalog.cs` (property names, required lists). | Test |
| Doctor | 0.9.2 | Uses the line binder: "snaps forward to line N" or the pending reason. | Test, CLI |

Cost of a hit (0.9.3): about 61 ms to 26 ms for a traced hit and 111 ms to 28 ms for a conditional-plus-trace hit, by decoding the frame once per hit and keeping the PDB provider.

## Open work (ordered)

0. **Step Over across a call that does real work (F24, open, high).** From the stop on a line such as `Set x = New <class of another module>` or a database-connect line, Step Over runs to the caller (the return-address patch fires) and no line patch of the procedure does, although a plain Continue from the same stop hits a breakpoint on the following line, and arming a single next line behaves the same. Not caused by the line-record bug, by stale step patches (all patches were still installed when it fired) or by Step Into history. Reproduced three ways on real components (the reproduction scripts were not kept). Next: instrument the resume path (trap flag, thread suspension counts, which thread executes the call) and compare with the Continue path.
0a. **Full live sweep of the real components.** Done in part: 0.9.8 had two runs (44 and 98), the 0.9.9 sample was 28 runs with 325 of 325 compared members equal, and the 4 runs that had differences are exact. The sweep over every class of every component (about 900 methods) was not completed, and its tooling was removed (it was specific to the system under test). Rebuilding it means: debug builds of the components (native, No Optimization, symbolic info), a driver that activates the object, holds the call until the debugger has armed its breakpoints, and compares `Me` with the values the class exports; only classes listed in the project and registered can be driven.
0b. **Remaining value gaps (each with a reason in `tests/probe/known-gaps*.json`):** `Scripting.Dictionary` contents and class name; `WithEvents` variable values; `Static` locals (the PDB does not record them); values in optimized builds are approximate by nature.
0c. **Keep the probe current.** Any change to the probe source needs the offsets in `ProbeLayoutTests` re-measured (a fingerprint test says so); a layout rule not covered by the probe stays an assumption.

1. **VS Code UI check: largely done on 2026-12-10** (screenshots in `tests/probe/screenshots`): F5 attach, solid breakpoints, the stop, Call Stack, `Me`/Arguments/Locals/Module variables, array and Collection children, hover, Continue to the second stop, Copilot Chat open beside the session. Still to check by a person: Step Over/Into/Out, a second attach, F5 with `vb6dbg.maxStopSeconds`, a Copilot tool call that sets a function breakpoint with a log message (must be refused with the trace hint) and Copilot reading a stop through the tools (Variant 2 in `tests/probe/README.md`). **Finding:** the Debug Console shows the adapter's diagnostic lines (`native ... INT3 hit ...`, `vb6/status state ...`, `symbols loaded ...`) at every stop; it is not quiet. Cosmetic, open.
2. **P0-1. Select ntdll by module name before arming INT3 (32-bit path).** Effort M. The engine still picks the highest-address module of the PEB as ntdll with a hard-coded guess in a comment; a wrong guess writes into a live process. Choose by file name (SysWOW64 for 32-bit), check the export lies in an executable section, fail closed, and unit-test a pure selector with synthetic module maps. Not touched since the review.
3. **Abrupt adapter exit leaves INT3 patches: done in 0.9.9** (journal, `vb6dbg repair`, repair at the next session start). Remaining: also restore on `ProcessExit` and unhandled exceptions where the process still runs.
4. **Array and type coverage: done in 0.9.9 for the probe's types** (`Currency`, `Date`, `Single`, Decimal, fixed-size arrays, arrays of Types, Collection, user-defined Types, Enums, Byte arrays, Unicode strings: see `tests/probe`). Not covered: `Dictionary`, `WithEvents`, `Static` locals. Evaluator indexing is still limited to the first 100 decoded elements, and a Collection is indexed through Variables, not the evaluator.
5. **Probe fixture: built in 0.9.9** (`tests/probe`, approved by the owner on 2026-12-10). It is built into the git-ignored `tests/probe/out`; installing it (a throwaway COM+ application, `VB6DBG_PROBE`) needs approval each time and it is removed after the live check (`Remove-Probe.ps1`, `Cleanup-ProbeRegistry.py`).
6. **P1-7. Extension tests.** `extension.ts` has no unit tests and `package.json` no test script: recorder, path guard, expression check, `summary`/`touchedOnly`/`meMembers` shaping, the function-logpoint refusal. Move `SessionRecorder` and the helpers into a module without a `vscode` import and cover them with `node:test`.
7. **P1-1. Real call in the Copilot invoke confirmation.** The confirmation text is fixed and does not show `progId`, `method`, `args` or `properties`; the temporary script is written without exclusive create and not always cleaned up. Show the real values (keep the confirmation mandatory), `fs.mkdtemp` per run with try/finally.
8. **P1-2. Step Over frame-depth check.** When the source-step targets cannot be armed the engine falls back to instruction stepping (which enters callees) and stops on address and thread only. Record ESP/EBP at the start and stop only at or above that depth; refuse or log the fallback. Not reproduced (needs a recursive fixture, which needs approval).
9. **P1-3. Bound DAP header reads** (`DapFraming.cs`): cap line length (8 KB) and header count (64); a malformed frame must not look like end of stream. Robustness only (local stdio peer). Not touched since the review.
10. **P1-5. Harden `build-runtime.ps1`**: check the `dotnet publish` exit code, publish to a temp folder and swap on success, verify the bundled `msdia100.dll` signature and a pinned hash. Not touched since the review.
11. **P1-6 remainder:** `repository` in `package.json` (packaging still uses `--allow-missing-repository`; there is no git remote to point at yet; waiting for the owner).
12. **Cosmetic, from the Copilot run:** collapse repeated first-chance exception lines into one with a count; label frames from non-VB6 modules by module name instead of "Unknown Source".
13. **Automated end-to-end test** of a stopping breakpoint (with auto-continue) and of a trace-only run against a real client flow, asserting the stop limit and the response outcome instead of elapsed time.
14. **Engine edge cases (S each):** stops inside the prologue (after `push ebp`, before `mov ebp, esp`) are not recognised as entry stops (unreachable from DAP/MCP); decode only what an expression references if a hot loop matters (about 26 ms per hit remains).
15. **Live coverage still open:** several threads in one surrogate; a stopping breakpoint in a request path with a long-running caller other than the one tried; Pause; `%N` hit conditions; reconnect after detach; COM+ recycle while attached; `On Error` paths; two concurrent calls. (Optimized builds: measured on the probe in 0.9.9, 228 of 238 values, with a `buildWarning`.)
16. **Phase B:** one session shared by VS Code and MCP (the engine owner serves DAP on a named pipe).

### P2 polish and debt

- **P2-1.** Parse JG PDB headers defensively (bounds checks, `long` block offsets) and surface a JG parse failure in the doctor; today it silently disables the fallback.
- **P2-3.** Test seams for `ParseAppId`, `NativeProcess` and the COM+ catalog (`ICatalogSource` with fakes).
- **P2-4.** Log swallowed exceptions with throttling (several empty catches in the engine).
- **P2-5.** `IDebugEngine` so DAP tests can run against a scripted fake in default CI (M-L).
- **P2-7.** Package contents: decide on shipping PDBs; move stale `.vsix` files out of the tool folder.
- **P2-8.** Doctor text: the continuation warning says breakpoints "will not bind", which overstates the verified behaviour (use "may never fire"); drop the duplicated redeploy text in the PDB-not-deployed message.
- **Known limits** that stay: no break on VB6 runtime errors, one fake thread, one module per session, no `supportsSetVariable`, expressions limited to operators, members, indexing, `LBound`, `UBound`. See the plan.

## Test plan

**Offline (no live COM+ contact):**

```powershell
dotnet build .\Vb6Debugger.sln                       # 0 warnings, 0 errors
$env:VB6DBG_FIXTURES = "<folder with a VB6 DLL and its PDB>"   # searched recursively
$env:VB6DBG_PROBE_DIR = "<tests\probe\out after Build-Probe.ps1>"   # the probe-based tests
$env:VB6DBG_TEST_APP = "<COM+ application name>"               # the 3 catalog tests
$env:VB6DBG_TEST_COMPONENT = "<component DLL file name>"
dotnet test  .\Vb6Debugger.sln
cd tools\vb6dbg-vscode; npx tsc --noEmit -p .        # extension typecheck
```

Result on 2026-12-10 (1.0.0) with all four variables set: Core 408, Symbols 17, DAP 51, MCP 50, 0 failures, 0 skipped, 0 warnings. Without the variables the dependent tests are reported as skipped with the reason. The three engine/DAP harness tests that failed on 2026-12-07 pass now; their earlier cause was never established. The MCP tests run the real server over in-memory pipes and never touch a live target.

**Live (needs explicit confirmation, see below).** The scripts in `tools/` (`verify-complus-dap.js`, `verify-mcp-live.js`, `verify-live-scenarios.js`) and the commands in the plan's Testing section. Conditions for any live run: a non-production COM+ application, no active client calls, a native debug build with symbols, a known `vb6dbg.exe`, backups of the runtime DLL and the catalog entry, a stated rollback path. Recycle the application first, start the session before the component activates, and keep a client call held (a stopped COM+ process freezes every caller).

**Needs your explicit confirmation before any action:** any COM+ deployment, registration, recycle or catalog change; `vb6dbg start`, `invoke`, `test-attach-dllhost` and `test-launch` against a live target; Copilot invoke on a real component; recursive-fixture stepping (P1-2).

## Open decisions

1. **P0-1 priority:** keep at P0 (a wrong write lands in a live surrogate) or lower it? Should `test-attach-dllhost` stay in the shipped binary?
2. **Pinned DIA reference:** where does the SHA-256 or expected publisher live and who updates it (P1-5)?
3. **PDBs in the VSIX:** ship for symbol debugging or exclude to reduce size (P2-7)?
4. **Engine seam:** is `IDebugEngine` (P2-5) worth the effort now?
5. **Recorder retention:** the recorder is kept after a session ends and replaced when the next one starts. Confirm this rule.
6. **Step Into landing point:** today a step into stops at the callee's entry with `Me` and arguments readable and locals unavailable. The alternative is to run on to the first instruction after the prologue so locals are readable too. Keep as is?
7. **Probe component: approved, built and kept in the repository (`tests/probe`).** It is installed only into a throwaway COM+ application (`VB6DBG_PROBE`) for a live check, after the owner's approval each time, and removed afterwards (`tests/probe/Remove-Probe.ps1`).

## Not verified

- VS Code UI behaviour beyond the flows seen on 2026-12-10 (open item 1); the extension's MCP registration inside VS Code; the extension-side code paths added in 0.9.2 and 0.9.5 (path guard, expression check, `touchedOnly`, `summary`, function-logpoint refusal, `maxStopSeconds` setting).
- Auto-continue through MCP after it moved into the adapter (raw DAP re-verified).
- Copilot calling the vb6dbg tools (a run on 2026-12-09 covered doctor, session start, trace and a function breakpoint; `invoke` and `step` were not run); the full live sweep over every class of every component (open item 0a).
- Copilot invoke path since the 2026-11-30 fixes; reconnect after detach; recycle while attached; multi-thread behaviour.
- The step-over recursion defect (P1-2) was reasoned from code, not reproduced.
- Clean-machine VSIX install (needs the .NET 8 runtime).
- Doctor reads `Path32`; an `ExeName32` containing a directory is not handled, and the two PDB checks may derive the PDB name differently.
- Only a build with symbolic debug info (`CodeViewDebugInfo=1`, native code) can be debugged, and a build from drifted source needs No Compatibility, which changes CLSIDs and needs the COM+ registration redone.
