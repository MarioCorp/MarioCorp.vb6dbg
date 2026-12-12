# The probe component: ground truth for the debugger's values

A small, generic VB6 ActiveX DLL (`src/`) whose classes hold **every kind of VB6 data in a known state**: scalars (interleaved to expose packing), `Currency`, `Single`, `Date`, Variants of every subtype (including `Decimal`, `Error`, `Empty`, `Null`, an object, `Nothing`, an array), an Enum with value 0 and a large Enum, user-defined `Type`s (nested, with fixed arrays and fixed strings inside), fixed-length strings, fixed-size and dynamic arrays (1 to 3 dimensions, odd lower bounds, arrays of objects and of `Type`s), objects, a `Collection`, a Scripting.Dictionary, a `WithEvents` variable, an `Implements` clause, standard-module variables, Static locals, empty procedures, `ByRef`/`ByVal`/`Optional` arguments and locals of every type.

Its `Fill()` and `Calc(...)` methods return a text rendering of all of that, **produced by the VB6 runtime itself** (`name|TypeName|value`, one line per value). That text is the oracle: the debugger, stopped at the `MARKER_FILL` / `MARKER_CALC` lines, must show the same values.

Nothing in it is specific to any product, and it holds no real data.

## Quick start

All of this needs VB6 (`VB6.EXE`) and an elevated shell. **Installing changes the COM+ catalog and the registry; read "Safety and rollback" first.**

```powershell
.\Build-Probe.ps1                      # native, no optimization, symbolic debug info  -> out\VB6DBGPROBE.dll/.pdb
.\Build-Probe.ps1 -Optimized -OutDir out-opt   # the same sources optimized                 -> VB6DBGPROBEO.dll/.pdb
.\Install-Probe.ps1                    # creates the throwaway COM+ application VB6DBG_PROBE (access checks off) with the DLL
.\Install-Probe.ps1 -Dll out-opt\VB6DBGPROBEO.dll -AddToExisting   # adds the optimized component to it

node capture-probe.js capture          # runs the scenario under the debugger and saves everything it shows (+ the oracle)
node compare-probe.js capture          # compares, per VB6 type, and applies the guard rails below
```

`capture-probe.js` uses `%LOCALAPPDATA%\vb6dbg\current\vb6dbg.exe` unless `VB6DBG_EXE` is set, the probe folder from `VB6DBG_PROBE_DIR` (default `out`), and `VB6DBG_PROBE_NAME=VB6DBGPROBEO` for the optimized component. The call into the component is held until the debugger has armed its breakpoints (a quick call would otherwise finish before the debugger attaches to the freshly activated process).

## A manual session (VS Code F5, or the MCP tools)

1. Build and install the probe (above). Open the repository in VS Code with the vb6dbg extension, copy `vscode-launch.example.json` into `.vscode/launch.json` and replace the placeholder key of `sourceFileMap` with the folder `Build-Probe.ps1` printed ("PDB source folder": the PDB records the temporary folder the probe was built in, and VS Code needs the mapping to open `src/ProbeTypes.cls` at a stop).
2. Open `src/ProbeTypes.cls`, put breakpoints on the two lines that end with `' MARKER_FILL` and `' MARKER_CALC`, and press **F5** (the session waits for the application to activate).
3. In a terminal run `.\call-probe.ps1`. It activates the application, waits ten seconds for the debugger to attach, then calls the probe.
4. At the first stop, `Me (ProbeTypes)` holds every class member in a known state, **Module variables** holds the standard-module variables, and the Call Stack shows `RunAll` as the caller. Compare with the oracle text (`capture-probe.js` saves it as `oracle.txt`). The second stop is `Calc` with arguments and locals of every type.

## Screenshots and demos: DAP only, and DAP together with Copilot

Nothing in the probe is real data, so every pane can be shown as it is. Both variants use the same setup: probe built and installed, `vscode-launch.example.json` in `.vscode/launch.json`, the extension of the current release installed and the window reloaded.

### Variant 1: DAP only (F5, no AI)

Follow "A manual session" above. Suggested shots, in this order:

1. The **Run and Debug** view with the `VB6: attach to the probe application` configuration and the solid breakpoint on the `MARKER_FILL` line.
2. The first stop: **Call Stack** (`Fill` called from `RunAll`) and **Variables** with `Me (ProbeTypes)` expanded: scalars, Variants of every subtype, `m_udt` (a user-defined Type), `m_fixLong` (fixed array), `m_dyn2D` (two dimensions), `m_coll` (row says `(4 item(s))`; expand it for items and `Key(1)`), `m_late` (a late-bound object whose class is found), `m_udtArr` (array of Types).
3. The **Module variables** scope (`ProbeModule.g_long`, `g_str`, `g_dbl`, `g_arr`), and a **Watch** on `g_long + 1` or `Me.m_long * 2`.
4. Continue to the second stop (`Calc`): **Arguments** (ByRef and ByVal, an Enum, an object, an optional argument) and **Locals** (note `sCount`, `sStr`, `sDbl`: a Static local is listed with the note that the PDB does not record it).
5. Hover over a variable in the editor.

### Recorded DAP run (2026-12-10)

A live VS Code DAP session (F5, attach configuration `VB6: attach to the probe application`) with breakpoints on `MARKER_FILL` (line 403) and `MARKER_CALC` (line 462) of `src/ProbeTypes.cls`, against the installed probe application (no build, install or catalog change was needed). `.\call-probe.ps1 -DelaySeconds 8` completed and returned 243 lines; spot checks of `m_long`, `m_cur`, `m_date` and `pLong` matched the oracle. The session was detached afterwards and the surrogate was left active and unblocked.

| Screenshot | What it shows |
| --- | --- |
| [01-dap-attached-breakpoints.png](screenshots/01-dap-attached-breakpoints.png) | Run and Debug view with the probe attach configuration and the breakpoints |
| [02-dap-fill-stop.png](screenshots/02-dap-fill-stop.png) | First stop at `Fill`: `Me (ProbeTypes)` members with their values |
| [03-dap-calc-stop.png](screenshots/03-dap-calc-stop.png) | Second stop at `Calc`: arrays, a Collection (`(4 item(s))`), objects, an array of Types |
| [04-dap-calc-arguments-locals.png](screenshots/04-dap-calc-arguments-locals.png) | `Calc` arguments and locals, including the note on Static locals |

More views of the same session (cropped to the debug views and the editor):

| Screenshot | What it shows |
| --- | --- |
| [05-dap-fill-stop-call-stack.png](screenshots/05-dap-fill-stop-call-stack.png) | Stop at `Fill` with `Me` and the Call Stack (`Fill` called from `RunAll`) |
| [06-dap-hover-user-defined-type.png](screenshots/06-dap-hover-user-defined-type.png) | Hover over a user-defined Type member (`tNested {5 member(s)}`; the tooltip was captured while fading in) |
| [07-dap-calc-stop-arrays-collection.png](screenshots/07-dap-calc-stop-arrays-collection.png) | Stop at `Calc`: fixed and dynamic arrays, an array of Types, a Collection (`(4 item(s))`), objects |
| [08-dap-calc-me-tail-arguments.png](screenshots/08-dap-calc-me-tail-arguments.png) | The end of `Me` (fixed strings, Types, fixed arrays) and the Arguments |
| [09-dap-calc-arguments-locals.png](screenshots/09-dap-calc-arguments-locals.png) | Arguments and Locals expanded, with the Static locals note |
| [10-dap-locals-module-variables.png](screenshots/10-dap-locals-module-variables.png) | Locals and the **Module variables** scope (`ProbeModule.g_long`, `g_str`, `g_dbl`, `g_arr`) |

With Copilot Chat open next to the same session (full window, not cropped):

| Screenshot | What it shows |
| --- | --- |
| [11-dap-with-copilot-chat-fill-stop.png](screenshots/11-dap-with-copilot-chat-fill-stop.png) | The DAP session stopped at `Fill` (Variables, Call Stack, Breakpoints, Debug Console) while Copilot Chat in agent mode works in the same window |
| [12-dap-with-copilot-chat-module-variables.png](screenshots/12-dap-with-copilot-chat-module-variables.png) | The stop at `Calc` with Locals and Module variables, Copilot Chat still working beside it |

These two show that the DAP session and Copilot Chat coexist in one window. In these particular sessions Copilot was driving the screen capture, not calling the vb6dbg tools: for Copilot reading the stop through the tools, use the prompts of Variant 2 below and capture that conversation.

![First stop at Fill: Me (ProbeTypes) members](screenshots/02-dap-fill-stop.png)

![Second stop at Calc: arrays, Collection, objects](screenshots/03-dap-calc-stop.png)

### Variant 2: DAP together with Copilot

The extension's language-model tools act on the **active `vb6dbg` debug session and never start a second engine**, so Copilot and the DAP views look at the same stop. Order matters:

1. Press **F5** first (the session waits for the application to activate), with the breakpoints from step 2 above.
2. Open **Copilot Chat in agent mode** and tick the `vb6dbg` tools in the tools picker (VS Code 1.101 or newer, GitHub Copilot Chat).
3. Trigger the call either with `.\call-probe.ps1`, or let Copilot do it (the `Invoke COM Method` tool asks for your confirmation before it runs component code).
4. Ask, for example:

```text
Use the vb6dbg tools on the session that is already running (do not start another one).
Wait for the stop, then tell me from the snapshot: the value of Me.m_long, Me.m_cur and Me.m_date,
the number of items in Me.m_coll and the class of its third item, the elements of Me.m_fixLong,
and the Type of Me.m_udtArr. Then continue to the next stop and list the arguments and locals of Calc,
saying which locals have no value and why. Continue when done.
```

For a Copilot-only run (no F5), give it the four facts it cannot guess instead and let it start the session:

```text
Use the vb6dbg tools. Run the doctor for X:\vb6dbg\tests\probe\src\ProbeTypes.cls on the line that ends with
' MARKER_FILL (symbols in X:\vb6dbg\tests\probe\out, COM+ application "VB6DBG_PROBE", component VB6DBGPROBE.dll).
Then attach with maxStopSeconds 60, set breakpoints on the MARKER_FILL and MARKER_CALC lines,
invoke VB6DBGPROBE.ProbeTypes.RunAll, wait for the stop and report the values of Me.m_byte, Me.m_double,
Me.m_vDec and Me.m_enumZero. Continue, wait for the second stop and report the arguments of Calc.
Continue and stop the session.
```

Suggested shots: the chat with the tool calls expanded, and the debug views and the chat side by side at the same stop. Compare what Copilot reports with the oracle text (`capture-probe.js` saves it as `oracle.txt`, or run `.\call-probe.ps1` once without a debugger and read the returned dump): the values must be identical, which is the point of the picture.

Two cautions: a stopped COM+ process freezes every caller, so the launch example sets `maxStopSeconds` (300) and a Copilot-started session should say `maxStopSeconds` too; and if VS Code or Copilot is closed with a stop pending, `vb6dbg repair` puts the breakpoints back.

## How a failure is classified (so a red result tells you what to check)

| Failure | Meaning | What to do |
|---|---|---|
| `ProbeLayoutTests.ProbeSource_IsTheOneTheOffsetsWereMeasuredOn` fails | `ProbeTypes.cls` changed after the member offsets in the unit tests were measured in live memory. The offset tests are **outdated**, not necessarily failing. | Re-measure (below), update the offsets and the hash. |
| An offset test fails and the fingerprint test passes | The layout rules in `Vb6SourceObjectLayoutProvider` **regressed**. | Fix the code. |
| `compare-probe.js`: `PROBE SOURCE CHANGED` | `known-gaps.json` was recorded for another version of the probe. | Review the result, then `--update-gaps`. |
| `compare-probe.js`: `NEW FAILURES` | A value that used to match no longer does (or the probe/oracle changed). | Treat as a regression until proven otherwise. |
| `compare-probe.js`: `STALE GAPS` | A listed gap is now reproduced exactly. | Good news: remove it (`--update-gaps`) so a later regression is visible. |
| `NativeLineLookupTests` crashes the test host | The native DIA call became reachable for a legacy PDB (see `DiaSymbolProvider.UseBuiltInLineReaderOnly`). | Fix the code; do not skip the test. |

`known-gaps.json` (no-optimization build) and `known-gaps-optimized.json` list what the debugger does not reproduce yet, **each with the reason**. An entry without a reason is not acceptable.

## Re-measuring the layout after changing the probe

```powershell
$env:VB6DBG_PROBE_MEMDUMP = 1     # also reads the instance memory (4 KB) at the stop -> capture\instance.bin
node capture-probe.js capture
```

Each `After...` member holds a unique sentinel Long (4001, 4002, ...). Search `instance.bin` for the sentinels and for the known values; the offsets of the sentinels are the section ends the tests assert. `explore-object.py <pid> <address> <depth>` follows the pointers inside an object (this is how the `Collection` structure was measured); `read-memory.py` dumps raw bytes.

## Safety and rollback

Building registers the DLL (`VB6.EXE /MAKE` does that); installing creates one COM+ application. Nothing here touches any other application or component.

Before the first build, export the registry so the result can be proven clean afterwards:

```powershell
reg export "HKLM\SOFTWARE\Classes" before.reg /y
```

To undo: `.\Remove-Probe.ps1` (stops and deletes the application, unregisters the DLL; run it once per DLL, `-Dll out-opt\VB6DBGPROBEO.dll` for the optimized one), then export again (`now.reg`) and remove whatever is left of the probe's registrations with

```powershell
python Cleanup-ProbeRegistry.py before.reg now.reg cleanup.reg   # lists nothing but keys added since before.reg; add --list to see them
reg import cleanup.reg
```

and export once more: an export equal to `before.reg` means the machine is as it was (apart from keys Windows changed by itself in between, which the script leaves alone). A build registers the DLL even without an install, so run `Remove-Probe.ps1` also after a build you do not install.

## Files

| File | Purpose |
|---|---|
| `src/*.cls`, `*.bas`, `VB6DBGPROBE.vbp` | the probe (LF line endings; `Build-Probe.ps1` converts to CRLF in a temp folder) |
| `Build-Probe.ps1`, `Install-Probe.ps1`, `Remove-Probe.ps1`, `Cleanup-ProbeRegistry.py` | build, install into a throwaway COM+ application, remove, and clean the registry leftovers |
| `capture-probe.js` | runs the scenario under the debugger, saves what it shows and the oracle |
| `compare-probe.js` | per-type comparison and the guard rails |
| `known-gaps*.json` | the gaps that are expected today, each with a reason, plus the probe fingerprint |
| `read-memory.py`, `explore-object.py` | measuring tools for undocumented runtime structures |
