# vb6dbg: a native debugger for VB6 COM+ components

> **VB6 isn't dead. Sometimes it just needs a better debugger.**

`vb6dbg` is a Visual Studio Code extension and Debug Adapter Protocol (DAP) server
that debugs **Visual Basic 6 COM+ components** running inside a 32-bit `dllhost.exe`
surrogate. It works with any VB6 COM+ application: nothing in it is specific to one
product, project, or naming scheme.

You open a `.cls`/`.bas` file, set a breakpoint, start the debugger, trigger the
component from any client, and VS Code stops on your VB6 line with the call stack,
`Me`, arguments, locals, and watch expressions decoded from live process memory.
GitHub Copilot can drive the same session through language-model tools, and any MCP client can
drive it through `vb6dbg serve --mcp`.

> **Status (2026-12-10, version 1.0.0).** The engine, the DAP path and the MCP server run against real
> COM+ surrogates: breakpoints (exact, snapped, conditional, logpoint, function, several per address),
> Step Over/Into/Out, arguments, arrays, `Me` on every frame, trace, automatic continue, detach. An AI client
> gets the full session by default (every `Me` member, array values, every breakpoint, 64 frames). Seen in VS Code on 2026-12-10 against the probe component (screenshots below): F5 attach, breakpoints, the stop, Call Stack, `Me`/Arguments/Locals/Module variables, hover, Continue to the next stop, and Copilot Chat open beside the session. Not yet verified in the UI: Step Over/Into/Out, a second attach, Copilot calling the vb6dbg tools, the extension's MCP registration, and sharing one live session between VS Code and MCP. Changes per release: [CHANGELOG.md](CHANGELOG.md); status ledger:
> [VB6DEBUGGER-PLAN.md](VB6DEBUGGER-PLAN.md#status); open work: [docs/IMPROVEMENT-PLAN.md](docs/IMPROVEMENT-PLAN.md).

> **VB6 only.** Components written in any other language (C++/ATL/MFC, VB.NET,
> Delphi, ...) are rejected, never debugged or patched.

## What you can do

- **Breakpoints:** source-line, conditional, hit-count, function and logpoint breakpoints. A line without code of its own (a `Dim`, a blank line, the continuation of a statement) moves forward to the next executable line of the same procedure and tells you where it bound (`bindKind: snapped`).
- **Stepping:** source-level Step Over / Step Into / Step Out, Continue, Pause (best effort). Step Into stops at the entry of the called procedure with its `Me` and arguments already readable.
- **Inspection:** call stack, `Me` members, **Arguments**, Locals, Watch, hover and expandable objects, on every stack frame.
- **Arrays:** a Variant or typed array shows as `Variant(0 To 9, 0 To 2)` and expands into indexed children (`(0, 0)`, `(1, 0)`, ...). Typical case: the result of `Recordset.GetRows`.
- **Objects:** an object-valued variable or field expands to its own fields, also nested (two levels). Objects of the component itself work with the PDB you already have. Objects of **another VB6 DLL** that runs in the same COM+ process (a shared library, another component) expand too when that DLL has a PDB next to it or on `symbolSearchPath` and its source is on disk; without a PDB you see the type and address. The class of an object that is only declared `As Object` (or held in a Variant, an array or a Collection) is found from its vtable and the object expands. VB6 **`Collection`s** show their count, items and keys. COM objects without VB6 source (ADO `Recordset`, `Connection`, `Scripting.Dictionary`) show type and address only.
- **Types:** user-defined `Type`s (members, locals, arguments, arrays of them), fixed-length strings, fixed-size and dynamic arrays, Enums (from the source or from the referenced type libraries), `Currency`, `Date`, `Decimal` and Variants of every subtype decode; a `Date` is shown in ISO order and a `Currency` as a plain number, whatever the Windows regional settings. Variables of **standard modules** are the **Module variables** scope (`Module.name`). A `Static` local is listed with a note (the PDB does not record where it lives).
- **Expressions:** literals, operators, parameters, locals, module variables (`g_UserId`, `Module.name`), `Me.member`, `object.member`, array indexing `rows(0, 1)`, `LBound(a)` and `UBound(a, 2)`. Assignments are intentionally disabled.
- **Trace:** record expression values every time a line runs **without freezing** the COM+ process.
- **Preflight:** `vb6dbg doctor` tells you why a breakpoint will not bind, and where a line without code would snap to.
- **Safe exit:** detach without disturbing the surrogate, or terminate it so COM+ recycles it.

## See it working

Recorded in VS Code on 2026-12-10 against the **probe**, a generic VB6 test component (`tests/probe` in the repository) whose classes hold every kind of VB6 data in a known state. The values on screen are the ones the VB6 runtime itself reports for that component: its own text dump is the oracle the debugger is tested against. Nothing here is real data.

**1. Stop on a line.** `Me (ProbeTypes)` with scalars, `Currency`, `Date`, `Decimal`, Variants of every subtype (`Empty`, `Null`, `Error 2042`, an object, `Nothing`), Enums (value 0 shows as `0`, not `Nothing`), and the Call Stack (`Fill`, called from `RunAll`).

![Stop at a breakpoint: Me members and the Call Stack](tools/vb6dbg-vscode/images/screenshot-1-stop-me-call-stack.png)

**2. Arrays, a Collection, objects.** One- to three-dimensional arrays with odd lower bounds, an array of user-defined Types, a `Collection` (the row says `(4 item(s))`; it expands to its items and keys), and objects whose class is found even when declared `As Object`.

![Arrays, a Collection and objects under Me](tools/vb6dbg-vscode/images/screenshot-2-arrays-collection-objects.png)

**3. Types, fixed-length strings and arguments.** User-defined `Type`s (also nested), `String * N`, fixed-size arrays, and the **Arguments** of the stopped procedure (`ByRef`, `ByVal`, `Optional`, an Enum, an object).

![User-defined Types, fixed strings and the Arguments scope](tools/vb6dbg-vscode/images/screenshot-3-types-arguments.png)

**4. Locals and Module variables.** Every local, and the **Module variables** scope with the variables of the project's standard modules (usable in Watch and in conditions, for example `g_UserId = 5`). A `Static` local is listed with a note, because the PDB does not record where it lives.

![Locals and the Module variables scope](tools/vb6dbg-vscode/images/screenshot-4-locals-module-variables.png)

**5. Next to GitHub Copilot Chat.** The debug session and Copilot Chat (agent mode) work in the same window. In this recording Copilot is open and working beside the stopped session; to have Copilot read the stop through the vb6dbg tools, use the prompts in *Using it with GitHub Copilot* below.

![The DAP session with Copilot Chat open beside it](tools/vb6dbg-vscode/images/screenshot-5-with-copilot-chat.png)

### How accurate is it?

Against the probe, the debugger reproduces 230 of the 238 values the VB6 runtime reports (96.6%) on a normal build and 228 of 238 on an optimized build; every remaining difference is documented with its reason (`Scripting.Dictionary`, `WithEvents`, `Static` locals, optimized code). On real components, every one of 325 compared members matched the values the components themselves exported, including the cases that failed before. The probe, its oracle and the test that keeps this honest are in the repository (`tests/probe/README.md`).

## Known limits

- **Not decoded:** `Scripting.Dictionary` and other library objects (ADO `Recordset`, `Connection`) show their type and address; the value of a `WithEvents` variable; the value of a `Static` local (the PDB does not record it, the debugger says so).
- **Optimized builds** (`OptimizationType` other than 2) can keep locals in registers and move stores across lines; values may differ from the source line and the stop carries a `buildWarning`. Use *No Optimization* for exact values.
- **Step Over** across a call that does real work (creating an object, opening a connection) can run to the caller instead of stopping on the next line. Continue and breakpoints on later lines are not affected.
- One component DLL per session; no break on VB6 runtime errors; expressions are read-only (no assignment; no function calls except `LBound` and `UBound`).
- Only native-code VB6 builds with a PDB can be debugged (P-Code and other languages are rejected).

## Requirements

| Requirement | Notes |
| --- | --- |
| Windows x64 | The component runs as a 32-bit (WOW64) COM+ surrogate. |
| VS Code 1.101 or newer | Copilot tools and MCP registration need language-model tool support. |
| .NET 8 runtime (x64) | The bundled adapter is framework-dependent. |
| Administrator rights | Attaching to a surrogate that runs under another account needs the debug privilege. |
| A matching DLL and PDB | See below. |

### Build your VB6 project for debugging

In the VB6 IDE, open **Project Properties, Compile** and choose:

1. **Compile to Native Code** (P-Code has no native instructions to break on).
2. **Create Symbolic Debug Info** (writes the PDB; `.vbp`: `CodeViewDebugInfo=1`).
3. **No Optimization** is the most reliable setting (`.vbp`: `OptimizationType=2`).
   *Optimize for Fast Code* (`OptimizationType=0`) also works for typical code, but
   locals can live in registers, stores can move across lines and some line breakpoints may never fire. Measured on an optimized build: a local held outside its stack slot and a member whose last store had not happened yet showed wrong values. The stop says so (`buildWarning`) when the project file says the component is optimized.

Deploy the DLL **and its PDB together** and make sure the PDB matches the DLL: the
debugger verifies the CodeView identity and refuses a stale pair. A VB6 build also
re-registers the DLL it just produced; re-register your deployed copy afterwards if
you built into a scratch folder.

## Choose your way

| You want to | Use | AI needed? |
| --- | --- | --- |
| Stop on a VB6 line and look around, like in any debugger | Example 1: set a breakpoint, press **F5** | No |
| See values without freezing the application | Example 2: a **logpoint** (or the trace tools) | No |
| Know why a breakpoint will not bind | `vb6dbg doctor` in a terminal | No |
| Let an assistant set breakpoints, trigger the call and read the values | Example 3: Copilot Chat, or any MCP client | Yes |

Everything the AI can do, you can do by hand in the VS Code debugger, and the other way round. They are the same debugger.

## Example 1: stop on a line and look around (no AI, 6 steps)

The examples use a made-up component `MyApp.dll` with a class `Customer` in `C:\src\MyApp\Customer.cls`, deployed in the COM+ application **My COM+ Application**, with its PDB in `C:\deploy\MyApp`.

```vb
' Customer.cls
Public Function Retrieve(ByVal CustomerId As Long) As String
    Dim rs As ADODB.Recordset
    Dim rows As Variant

    Set rs = GetCustomerRows(CustomerId)      ' line 118
    rows = rs.GetRows                         ' line 120  <- we will stop here
    Retrieve = "rows=" & (UBound(rows, 2) + 1)
End Function
```

1. **Install and reload.** `code --install-extension vb6dbg-<version>.vsix`, then *Developer: Reload Window*. (From the repository: `cd tools\vb6dbg-vscode; npm run deploy`.)
2. **Check the file** (optional, 5 seconds). In a terminal:

   ```powershell
   vb6dbg doctor --source C:\src\MyApp\Customer.cls --line 120 `
                 --symbols C:\deploy\MyApp --app "My COM+ Application"
   ```

   The first line names the vb6dbg version (`vb6dbg 1.0.0 doctor`; quote it when you report a problem). Every check line should be `ok`. A warning tells you what to fix (stale PDB, wrong folder, optimized build). For a line without code it says, for example, `line 119 has no code of its own; a breakpoint there snaps forward to line 120`.
3. **Set a breakpoint.** Open `Customer.cls`, click in the gutter next to line 120 (or press F9).
4. **Start the debugger.** Press **F5** and pick *VB6: attach to COM+ application* (or add the configuration below to `.vscode/launch.json`). The first time, enter the COM+ application name; the extension remembers it. The debugger now waits for the application to activate; the gutter dot turns solid red once the breakpoint is bound.

   ```json
   {
     "name": "VB6: attach to COM+ application",
     "type": "vb6dbg",
     "request": "attach",
     "comPlusApplication": "My COM+ Application",
     "symbolSearchPath": "C:\\deploy\\MyApp",
     "timeoutSec": 600
   }
   ```

   Start the session **before** the application is activated: the debugger binds to the surrogate that COM+ creates after you press F5. If the application is already running, shut it down in *Component Services* first (or let the idle timeout recycle it).
5. **Call your component** from any client: a web page, a test script, another service. For a quick test from PowerShell (use the 32-bit host so a 32-bit component loads):

   ```powershell
   & "$env:SystemRoot\SysWOW64\WindowsPowerShell\v1.0\powershell.exe" -Command `
     '$c = New-Object -ComObject MyApp.Customer; $c.Retrieve(168)'
   ```

   VS Code stops on line 120. The **Call Stack**, **Variables** (Me, Arguments, Locals) and **Watch** panes fill in.
6. **Look around, then let it run.** Expand `rows` to see `Variant(0 To 9, 0 To 2)` and its 30 elements; add `UBound(rows, 2) + 1` to Watch to see the row count; press **F10** (Step Over), **F11** (Step Into), **Shift+F11** (Step Out), or **F5** (Continue). Press the disconnect button when done: the surrogate keeps running and the client call completes.

> **While stopped, the whole COM+ process is frozen.** Every other caller of that application waits, and a client with a timeout will fail. Continue or disconnect promptly. For long investigations prefer a trace (below).

### What you should see

When the call reaches line 120, VS Code comes to the front and the line is highlighted. The panes look like this (an illustration with made-up values):

```text
CALL STACK                           VARIABLES
  Customer::Retrieve   line 120      v Me (Customer)
  Caller::Run          line 41           m_lStatus   = 3
                                     v Arguments
WATCH                                    CustomerId  = 168
  UBound(rows, 2) + 1  =  3          v Locals
                                         rs    = ADODB.Recordset
                                         rows  = Variant(0 To 9, 0 To 2) {0, "A-100", ...}
```

Click a frame in the Call Stack to see that procedure's own `Me`, arguments and locals. Hover a variable in the editor to see its value. The yellow arrow is the line that runs next.

## Example 2: record values without stopping (no AI, 4 steps)

Use this when the application is shared or a client has a timeout: nothing is frozen, and the values appear in the **Debug Console**.

1. Do steps 1 to 4 of Example 1 (install, optional doctor, start with F5 and your COM+ application name).
2. In `Customer.cls`, right-click the gutter next to line 120 and choose **Add Logpoint...**.
3. Type the text to print; put expressions in braces: `Retrieve id={CustomerId} rows={UBound(rows, 2) + 1}`.
4. Call the component as in Example 1, step 5. The Debug Console shows `Retrieve id=168 rows=3` every time line 120 runs, and the call finishes normally.

A logpoint never stops the process, so it is the safe default for anything that other callers also use.

### Recipes

**Stop only for one case (conditional breakpoint).** Right-click the gutter dot, *Edit Breakpoint*, *Expression*:

```text
CustomerId = 168
Me.m_lStatus = 3 And Not bDone
UBound(rows, 2) > 100
```

An expression that cannot be parsed is shown as unverified with the reason (`condition error: ...`) and is not installed, instead of stopping on every pass. A name that does not exist stops anyway and the stop says so (`conditionError`).

**Stop on the 3rd call only (hit count).** *Edit Breakpoint*, *Hit Count*: `3`, `>=5` or `%10` (every 10th).

**Log without stopping (logpoint).** *Add Logpoint*, text with `{expression}`:

```text
Retrieve id={CustomerId} rows={UBound(rows, 2) + 1}
```

The text appears in the Debug Console; the process is never frozen.

**Break when a procedure is entered (function breakpoint).** In the *Breakpoints* pane choose *Add Function Breakpoint* and type `Customer::Retrieve` (class, two colons, member). The stop is at the procedure entry; `Me` and the arguments are readable there.

**Read an array.** Variables pane, *Me* or *Locals*: expand the array; or Watch `rows(0, 1)` (first field of the second row), `LBound(rows, 1)`, `UBound(rows, 2)`. The first index is the first declared dimension; for `GetRows` that is the field, the second is the row. Only the first 100 elements are decoded; the label tells you the total.

**Step into another procedure.** At a call line press **F11**: the debugger stops at the entry of the callee (`entryBreak` in the stack frame), with its arguments (ByRef ones are followed to the caller's variable). Locals are not available until the procedure's first line; step once to see them.

**Breakpoint on a line without code.** Put it on a `Dim`, a blank or comment line, or the second line of a statement continued with `_`: it moves forward to the next line that has code in the same procedure and the gutter shows where. A line between two procedures, or a lone `Else`, `Next` or `End If`, stays unverified with a message such as `put the breakpoint on the first line inside the block`.

**Several breakpoints on one line.** A condition, a hit count and a logpoint can share a line; each keeps its own counter.

**Keep editing.** Adding, moving or editing a breakpoint does not reset the others: breakpoints that did not change keep their identity and hit counts.

### What the panes show

| Pane | Contents |
| --- | --- |
| Call Stack | One frame per procedure, deepest first. Frames outside your component (runtime, COM) show as addresses. |
| Variables, **Me** | The members of the object the procedure runs on, decoded from memory. Objects expand. |
| Variables, **Arguments** | The procedure's arguments. ByRef ones show the caller's value. A Function's hidden return-value pointer is listed and marked as not decoded. |
| Variables, **Locals** | Local variables. At a procedure's entry they are unavailable (the frame is not built yet). |
| Watch / hover | The expression evaluator: names, `Me.member`, operators, `a(i, j)`, `LBound`, `UBound`. |

### If something does not work

| Symptom | Cause and fix |
| --- | --- |
| Gutter dot stays hollow, message `no executable line ... not inside one procedure` | The line is outside any procedure (module declarations, gap between procedures). Move it into a procedure. |
| Hollow dot, `puts the breakpoint on the first line inside the block` | The line is `Else`, `Case`, `Next`, `Loop`, `End If` ...: it has no code. Use the first statement inside the block. |
| Hollow dot, `no line records` / stale PDB | The PDB does not match the deployed DLL, or the project was not built with *Create Symbolic Debug Info*. Run `vb6dbg doctor`. |
| Never stops although the line runs | The surrogate was already running when you started. Recycle the COM+ application, start the session, then call again. |
| `condition error: ...` | The breakpoint expression has a syntax error (for example `n >`). Fix it; it was not installed. |
| The client call times out while stopped | The stop froze the process. Continue earlier, use a logpoint or trace, or set `maxStopSeconds` (setting `vb6dbg.maxStopSeconds`, or the start option of the Copilot and MCP tools): the adapter then continues a stop that is older than the limit. |
| Cannot attach | Run VS Code as administrator when the surrogate runs under another account. |
| Optimized build: locals show `unavailable` or a value that does not match the source line | Rebuild with *No Optimization*. |
| The surrogate crashes after the debugger was killed | The debugger's breakpoints stayed in it. `vb6dbg repair` puts the original bytes back (it also runs at the start of the next session); a recycle of the COM+ application works too. |

If the PDB records source paths from another machine, map them with `sourceFileMap`:

```json
"sourceFileMap": { "D:\\build\\MyApp": "C:\\src\\MyApp" }
```

### Launch configuration reference

| Property | Meaning |
| --- | --- |
| `comPlusApplication` / `applicationId` | COM+ application by name or GUID. One is required. |
| `component` | Component DLL name, e.g. `Customer.dll`. Optional for attach: when omitted, the first VB6 source breakpoint selects the DLL and PDB. Required for COM+ launch. |
| `symbolSearchPath` | Semicolon-separated folders holding deployed DLLs and PDBs. |
| `sourceFileMap` | Maps source roots recorded in the PDB to local roots. |
| `timeoutSec` | How long to wait for the application to activate (default 600 when started from VS Code, setting `vb6dbg.timeoutSec`). |

Workspace settings `vb6dbg.comPlusApplication`, `vb6dbg.symbolSearchPath`, `vb6dbg.timeoutSec` and `vb6dbg.maxStopSeconds` (seconds after which a forgotten stop is continued automatically, default 0 = off) supply defaults for F5 without a `launch.json`. Breakpoints in non-VB6 files (C++, C#, ...) are ignored.

`vb6dbg.arrayPreview` (`values` by default, or `bounds`) decides whether an array's one-line summary lists its first elements. With `bounds` the summary is only the type and bounds, for example `Variant(0 To 9, 0 To 2)`; the elements are still there when you expand the array. The Copilot tools and the MCP server use the same default (`values`): an AI reads the process's variables, which is the purpose of the debugger.

## Using it with GitHub Copilot

The extension registers language-model tools that act on the active `vb6dbg` debug session and never start a second engine. In Copilot Chat (agent mode) you can simply ask:

- *"Run the VB6 doctor for C:\src\MyApp\Customer.cls line 120."*
- *"Attach the debugger to My COM+ Application, trace `CustomerId` and `UBound(rows, 2)` on line 120 of Customer.cls, call `MyApp.Customer.Retrieve(168)` and tell me what was recorded."* (a trace never freezes the process)
- *"Set a breakpoint on line 120 when CustomerId = 168, wait for the stop and show me Me, the arguments and the first rows of `rows`."*

### Worked example: let an AI do Example 1 (steps)

Needs GitHub Copilot Chat in **agent mode** (VS Code 1.101 or newer) with this extension installed. The debugging tools are registered by the extension; open the tools picker in Copilot Chat and make sure the `vb6dbg` tools are ticked.

**1. Give the AI what it cannot guess.** Four facts: the absolute path of the source file and the line, the COM+ application name, the folder with the deployed DLL and PDB, and how the component is called. Paste something like:

```text
Use the vb6dbg tools. Run the doctor for C:\src\MyApp\Customer.cls line 120 (symbols in C:\deploy\MyApp,
COM+ application "My COM+ Application"). Then attach with maxStopSeconds 20, set a breakpoint on
line 120 when CustomerId = 168, call MyApp.Customer.Retrieve(168), wait for the stop and tell me the
value of Me.m_lStatus, the arguments, and the number of rows in `rows`. Continue and stop the session.
Do not copy values of members named *Account*, *Name* or *Phone* into your answer.
```

**2. What the AI does, tool by tool** (you see each call in the chat and can open it):

| Step | Tool | What happens |
| --- | --- | --- |
| 1 | `vb6_debug_doctor` | Read-only check of the file, DLL, PDB and registration. The AI stops and tells you if something is wrong. |
| 2 | `vb6_debug_set_breakpoints` | Line 120 with condition `CustomerId = 168`. It is unverified until the component loads. |
| 3 | `vb6_debug_start` | Attaches to the COM+ application with `maxStopSeconds: 20`; the breakpoint binds when the surrogate starts. |
| 4 | `vb6_debug_invoke` | Calls `MyApp.Customer.Retrieve(168)`. **VS Code asks you to confirm: it runs real component code.** |
| 5 | `vb6_debug_wait_for_stop` | Returns the stop with the stack, `Me`, arguments and locals. |
| 6 | `vb6_debug_evaluate` | `Me.m_lStatus`, `UBound(rows, 2) + 1`. |
| 7 | `vb6_debug_continue`, `vb6_debug_stop` | The call finishes and the session is detached. The COM+ application keeps running. |

**3. What you get back.** A short report such as: *stopped in `Customer::Retrieve` line 120; `Me.m_lStatus` = 3; `CustomerId` = 168; `rows` is `Variant(0 To 9, 0 To 2)`, so 3 rows; the call completed.*

**Rules worth knowing**
- **The AI can read every variable**, exactly as you can in the Variables pane. The debugger masks nothing. If your project has personal or confidential data, tell the AI what not to copy into its answers (as in the prompt above); what to protect differs per project.
- **A stop freezes the whole COM+ application** and every other caller waits. Always set `maxStopSeconds` for unattended runs: a stop older than the limit is continued automatically and listed in `autoContinued`. For anything shared, ask for a trace (`vb6_debug_trace`) instead of a breakpoint.
- A function breakpoint cannot carry a log message in VS Code (it would stop); use a line logpoint or `vb6_debug_trace`.
- The AI never edits your source; the debugger only reads the process.

**Any other MCP client** (Claude Code, Claude Desktop, Cursor, ...): the same tools without `vb6_debug_invoke`, so you trigger the call yourself. Register the server once, then use the same prompt minus the invoke step ("I will call the component myself; tell me when you are waiting"):

```powershell
claude mcp add vb6dbg -- "$env:LOCALAPPDATA\vb6dbg\current\vb6dbg.exe" serve --mcp
```

Tools the extension registers:

| Tool | Purpose |
| --- | --- |
| `vb6_debug_doctor` | Preflight: can this source/component be debugged, and what to fix. |
| `vb6_debug_start` | Attach to a COM+ application (by launch configuration or arguments). |
| `vb6_debug_set_breakpoints` / `vb6_debug_clear_breakpoints` | Line and function breakpoints with condition, hit condition and log message. The result lists every breakpoint (`touchedOnly: true` returns only the ones this call touched). Source paths must be absolute. |
| `vb6_debug_trace` / `vb6_debug_trace_read` | Non-stopping value recording and reading. |
| `vb6_debug_invoke` / `vb6_debug_invoke_result` | Call a COM method from a 32-bit script host to reach a breakpoint. Runs real code. |
| `vb6_debug_wait_for_stop` / `vb6_debug_snapshot` | Wait for a stop and read stack, `Me`, arguments, locals in one call. `Me` is returned with all its members (`meMembers` / `maxMembers` narrow it on request). |
| `vb6_debug_step`, `vb6_debug_continue`, `vb6_debug_stop` | Control execution. |
| `vb6_debug_status`, `_stack`, `_scopes`, `_variables`, `_evaluate` | Read-only inspection. `stopAgeSeconds` says how long the process has been frozen. |

A stopped target freezes the **whole** COM+ process, so always continue or stop afterwards.

## Using it from any MCP client

`vb6dbg serve --mcp` is a stdio MCP server with the same debugging tools (except `vb6_debug_invoke`, which runs real component code) plus read-only `vb6_list_surrogates`, `vb6_locate_component` and `vb6_resolve_pdb`. The VS Code extension registers it for you when the setting `vb6dbg.mcp.enable` is on (default off).

Safety net for unattended use: set `maxStopSeconds` (for example `30`; the setting `vb6dbg.maxStopSeconds` for F5 and Copilot, the `vb6_debug_start` option for MCP and Copilot tools). A stop that is still frozen after that many seconds is continued automatically, and every automatic continue is listed in `autoContinued` (status, wait_for_stop), so a skipped breakpoint is never silent. Details, safety stance and the detach contract: [src/Vb6Debugger.Mcp/README.md](src/Vb6Debugger.Mcp/README.md).

`vb6_debug_status` lists every breakpoint and the full session state (`summary: true` asks for the short form for a cheap poll), `vb6_debug_start` accepts `arrayPreview` (`values` by default, or `bounds`) and `maxStopSeconds`, and every stop snapshot carries its `stopSequence` to use as `afterStopSequence`. Nothing is hidden by default: all `Me` members, all arguments and locals, array element values, 64 stack frames. The filters (`meMembers`, `maxMembers`, `touchedOnly`, `summary`, `maxFrames`) only narrow a response when you ask. A function breakpoint cannot carry a log message in the VS Code tools (the DAP function breakpoint has no log message, so it would stop the process); use `vb6_debug_trace` for a non-stopping value recording.

Registering the server in an MCP client: use a path that survives upgrades. VS Code deletes the old extension folder on every upgrade, so do not point a client at `...\.vscode\extensions\MarioCorp.vb6dbg-<version>\bin`. `npm run deploy` also copies the runtime to `%LOCALAPPDATA%\vb6dbg\current`, so for example:

```powershell
claude mcp add vb6dbg -- "$env:LOCALAPPDATA\vb6dbg\current\vb6dbg.exe" serve --mcp
```

One debugger owns a surrogate at a time: an MCP session and a VS Code session cannot be attached to the same surrogate together yet.

## Command line

```text
vb6dbg doctor --source <file> [--line n] [--component dll] [--symbols dirs] [--app name] [--json]
vb6dbg apps                       list running COM+ surrogates
vb6dbg locate <component.dll>     find the surrogate hosting a component
vb6dbg pdb <pdb>                  summarize a VB6 PDB
vb6dbg pdb-lines <pdb> <file>     list line records for a source file
vb6dbg pdb-rva <pdb> <rva-hex>    resolve an RVA to file and line
vb6dbg pdb-symbols <pdb> <name>   list the arguments and locals the PDB records for a procedure
vb6dbg pdb-match <dll> <pdb>      verify a DLL/PDB pair
vb6dbg check-expression <expr>    check a condition / watch expression for syntax errors
vb6dbg serve --dap                run the DAP server on stdin/stdout
vb6dbg serve --mcp [--journal f]  run the MCP server on stdin/stdout
vb6dbg --version                  print the version
```

## Repository layout

```text
src/Vb6Debugger.Core       native engine, breakpoints, stack, memory, values, evaluator
src/Vb6Debugger.Symbols    DIA and legacy MSF 2.00 ("JG") PDB readers, CodeView identity
src/Vb6Debugger.Runtime    COM+ catalog and surrogate discovery
src/Vb6Debugger.Dap        DAP server, custom vb6/* requests, doctor
src/Vb6Debugger.Cli        the vb6dbg executable
src/Vb6Debugger.Mcp        MCP server (stdio), hosts the DAP adapter in-process
tests                      Core, Symbols, DAP, and MCP tests
tests/probe                the probe: a generic VB6 component with known values, the oracle comparison, screenshots
tools                      live verification scripts (verify-*.js / .ps1) and packaging
tools/vb6dbg-vscode        the VS Code extension and runtime packaging
Directory.Build.props      the single version source (must match tools/vb6dbg-vscode/package.json)
```

Tests: `dotnet test .\Vb6Debugger.sln` (1.0.0: Core 408, Symbols 17, DAP 51, MCP 50, all passing; the probe-based tests need the probe built, see `tests/probe/README.md`). Some tests need a real component and are reported as skipped, with the reason, without it: `VB6DBG_FIXTURES` (a folder with a VB6 DLL and its PDB; every line of every source file of the fixture PDB is bound and checked) and `VB6DBG_TEST_APP` plus `VB6DBG_TEST_COMPONENT` (a registered COM+ application and one of its DLLs, for the catalog tests).
Live checks against a real COM+ application are in `tools/verify-*.js`; see the Testing section of
[VB6DEBUGGER-PLAN.md](VB6DEBUGGER-PLAN.md#testing).

Diagnostics: set `VB6DBG_TRACE_FILE=<path>` for a timestamped adapter trace (requests with durations,
engine journal, slow-request watchdog, symbol load phases). `vb6dbg pdb-symbols <pdb> <name> [--lines]` and `vb6dbg pdb-globals <pdb>` print what a PDB records; `VB6DBG_LINE_SOURCE=jg|dia` and `VB6DBG_DIA_TRACE=1` are for diagnosing line lookups. `vb6dbg repair` restores breakpoints left in a process by a debugger that died.

Build, test and install the extension:

```powershell
dotnet build .\Vb6Debugger.sln
dotnet test  .\Vb6Debugger.sln
cd tools\vb6dbg-vscode
npm ci; npm run deploy          # compile, publish the runtime, package, install into VS Code
```

## Documentation

- [CHANGELOG.md](CHANGELOG.md): what changed in each version.
- [VB6DEBUGGER-PLAN.md](VB6DEBUGGER-PLAN.md): scope, status, known limits, roadmap, acceptance gates.
- [docs/DESIGN.md](docs/DESIGN.md): how breakpoints, symbols, stepping, and value decoding work.
- [docs/IMPROVEMENT-PLAN.md](docs/IMPROVEMENT-PLAN.md): implementation status, remaining work and open decisions.
- [src/Vb6Debugger.Mcp/README.md](src/Vb6Debugger.Mcp/README.md): registering and using the MCP server, its safety stance, and the detach contract.
- [tests/probe/README.md](tests/probe/README.md): the probe component that the debugger's values are checked against, how to run it, and the screenshots recorded with it.

## License

AGPL-3.0-only. See [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES).
