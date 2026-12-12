# vb6dbg design

How the debugger turns a VB6 source line in VS Code into a verified breakpoint inside a
COM+ surrogate, and a stopped frame into decoded values. This describes mechanisms, not
any particular application.

## Process model

```text
VS Code / Copilot
      | DAP + vb6/* custom requests
      v
Vb6DebugAdapter  (the sole owner of the engine)
      v
Vb6DebugEngine
   |- WaitForDebugEvent / ContinueDebugEvent loop (WOW64-aware)
   |- INT3 patcher, single-step and step-target patches
   |- thread context (Wow64GetThreadContext), stack walker
   |- process memory reader and value decoder
      v
Symbols: DIA + MSF 2.00 line index + CodeView identity
      v
32-bit COM+ dllhost.exe hosting the VB6 component
```

A VB6 component is a 32-bit DLL, so its COM+ surrogate is a WOW64 `dllhost.exe`. A 64-bit
debugger reads the **32-bit** thread context so `EIP` rewinds and frame walking are correct.
The extension and Copilot tools only forward requests through the active session; they never
start a second engine for the same surrogate.

## Session lifecycle

`inactive`, `waiting-for-source-target`, `waiting-for-activation`, `host-attached`,
`debug-replay-drained`, `attached-module-loaded`, `breakpoint-pending`, `breakpoint-enabled`,
`stopped`, `target-exited`, `component-rejected`. Each state is journaled once and exposed by
`vb6/status`. Readiness is never inferred from a breakpoint event or an attach response:
`OnReplayDrained` fires once, after the initial debug-event replay has drained.

### Finding the surrogate

1. A source breakpoint (or `component`) selects a DLL/PDB. Non-VB6 source files are ignored.
2. The COM+ catalog maps the application name to an AppID and confirms the registration.
3. The activation watcher snapshots surrogates that already host that AppID, polls, and binds to the one created by *this* activation (`PreferFreshHost`), so a stale host is never selected.
4. Host validation checks AppID, WOW64, liveness, loaded path, and DLL/PDB identity before attach. Attach is early: breakpoints are patched on `LOAD_DLL` of the component, not after.

## Symbols

VB6 emits NB10 CodeView and an MSF 2.00 ("JG") PDB. DIA reads symbols and types but often
returns no line records for these files, so lines come from a dedicated reader.

- **Only the built-in reader reads lines of a legacy VB6 PDB (0.9.9).** The native DIA call `findLinesByRVA` faults inside `msdia100.dll` for a procedure whose body is empty (9 bytes of code), an AccessViolation that no managed code can catch. The built-in reader gave exactly the same line records as DIA for all 54,785 functions compared across 279 PDBs, so DIA is used only for a PDB the reader cannot parse. `VB6DBG_LINE_SOURCE=dia|jg` overrides it for diagnostics; `VB6DBG_DIA_TRACE=1` logs every native line lookup.

- **MSF 2.00 reader** parses the container, finds per-module streams by signature and the
  object path, and reads CV5 line blocks (`{segment, count, offsets[], lines[]}`).
- **Segment base.** Each module stream lives under its own 32-bit segment base. Line lists for a function are read with the base that yields the most records in that function's `[start, start+size)` window. RVA-to-line resolution only trusts that window, and an exact RVA hit is authoritative; otherwise unrelated modules' streams can land on or below the address.
- **One source file per function.** A procedure lives in exactly one source file, so the records of one function come from one file only. The candidates are grouped by source file and one file's records are kept: the file named like the function's module (`Class::Proc` -> `Class.cls`) when it has records in the window, otherwise the file/base with the most records. Records of another file's stream that land in the window used to be mixed in, which made a line number of another class a second candidate for a breakpoint (`ambiguous: 2 line records`, the breakpoint stayed pending or was bound to a foreign address). Invariant test: `EveryFunction_TakesItsLineRecordsFromOneSourceFile` over every fixture PDB.
- **Identity.** The DLL's CodeView directory (name, signature, age) must match the PDB. A mismatch is a stale pair and is rejected.
- **Source matching** ranks candidates by tier (exact, mapped, basename, mapped basename), breaks ties by whether the requested line has code, and reports every examined candidate. Paths are normalized across drive-letter, forward-slash, and case differences, and `sourceFileMap` applies to PDB-recorded roots.
- **Function lookup** takes the narrowest function range covering an RVA, because the post-INT3 address is one past the function-relative start.

## Breakpoints

- A breakpoint resolves to one or more addresses (`ImageBase + RVA`). Installation is
  **transactional**: claim the address, write `0xCC`, read it back, and only then mark the
  breakpoint enabled. A failed write releases the claim and records a pending reason.
  Installation is also **thread-safe**: the adapter thread (set breakpoints, configurationDone)
  and the engine thread (module load, re-apply) can install the same address at once, so the
  patcher serializes installs. It refuses a `0xCC` it does not own, because recording that byte as
  the "original" instruction would make the breakpoint impossible to restore (a source-level step
  would then hit the same line again forever).
- On an INT3, the engine matches the address (the reported address is one past the patch),
  restores the original byte, rewinds `EIP`, single-steps, and re-arms the patch.
- Evaluation order at a hit: condition, then hit condition, then logpoint. A logpoint
  formats `{expression}` placeholders, delivers the text to the Debug Console and the
  `vb6/traces` buffer, and resumes without stopping. A condition that cannot be evaluated
  fails open (the breakpoint stops) so a typo never hides a stop.
- **Line binding.** A requested line with a PDB record binds exactly. A line without code of its own
  (a `Dim`, a blank or comment line, the continuation of a statement) **snaps forward** to the next
  record of the *same procedure* and is reported (`requestedLine`, `boundLine`, `bindKind`). A line
  outside every procedure, after the last record of its procedure, or a block keyword (`Else`, `Case`,
  `Next`, `Loop`, `Wend`, `End If/Select/With`) stays *pending* with a reason. Nothing falls back to the
  procedure entry. `SourceLineMatcher` decides; the engine reads the source line text (Latin-1) for the
  block-keyword check.
- **Several breakpoints on one address.** `BreakpointManager` keeps an owner list per address with one
  INT3 per address. At a hit every owner applies its own condition, hit count, hit condition and
  logpoint with no short-circuit (`BreakpointHitPolicy.Decide`); the target stops if any owner wants to.
  The patch is lifted only when the last owner goes, with a re-check after removal.
- **Replace by difference.** `setBreakpoints` / `setFunctionBreakpoints` compare the new list with the
  installed one: an unchanged breakpoint (same line, condition, hit condition, log message) keeps its id,
  address, state and hit count; only dropped breakpoints lose their INT3, and only where no other owner
  shares the address. Engine-internal hooks are flagged `Internal` and are never replaced or reported.
- **Condition validation.** The evaluator's parser (`ExpressionEvaluator.Validate`, syntax only) runs when
  a condition or logpoint is set: an unparseable one is reported unverified (`condition error: ...`) and
  not installed, in MCP and in the raw DAP path. A condition that parses but fails at run time stays
  fail-open and the stop carries `conditionError`.
- Function breakpoints stop at the procedure **entry** (INT3 at the function's start RVA), where the
  frame is not built yet: `Me` and the arguments are readable, locals are not (`entryBreak: true`).
  Names may be `Member`, `Class.Member`, `Class::Member`, or `Module!Class.Member`; ambiguous unqualified
  names across candidate images are rejected. The DAP function breakpoint carries no `logMessage`, so a
  function breakpoint cannot be a logpoint through VS Code (it would stop); use a line logpoint or a trace.
- Re-mapping of the image at a new base returns breakpoints to *pending* and re-resolves them.

## Stepping

Step Over/Into/Out place temporary INT3 patches, filtered to the stepping thread, on the
line RVAs of the current function and on the caller's return address (`[EBP+4]`, or `[ESP]` at an
entry stop). Foreign threads that hit a step patch are single-stepped past it and the patch is
re-armed. Instruction stepping remains available as a fallback when no line targets exist (it
enters callees and has no frame-depth check yet).

**Entry frames.** A stop exactly at a procedure's first byte (a Step Into, or a function breakpoint) is
detected by `EntryFrameDetector`. Before the prologue `EBP` is still the caller's, so the stack walk
lists the real caller as frame 1, the return address is at `[ESP]` and the stack arguments start at
`[ESP+4]`; `Me` is the first stack argument. Locals are reported unavailable until the first line.
Step Out from an entry stop returns to the caller via `[ESP]`.

**Stops outside the component.** A stop whose PC is outside the debugged component's image (for example in the caller, after the procedure returned, in a runtime or another component without symbols) has no source line to step from; the adapter answers a Step Over/Into/Out request at once with `cannot step: ... Use Continue` instead of single-stepping through system code (which never returned). Known defect (open): a Step Over across a call that does real work can run to the caller instead of the next line; see the findings.

## Values

- Frame context comes from the 32-bit thread context. Parameters and locals use PDB
  symbols (`DataKind`, offsets, dereference counts). When the PDB leaves types unresolved,
  declarations are parsed from the procedure's source text.
- `Me` is read from its by-value stack slot; compiler temporaries (`unnamed_var*`) are hidden.
- **Object layout.** Member offsets come from PDB symbols when present (a class has none; a standard module's variables do). Otherwise a
  source-derived provider (`Vb6SourceObjectLayoutProvider`) lays out the class's module-level fields. **The rules were measured, not
  assumed**, on the probe component (`tests/probe`: a class whose every member holds a known value; its instance memory was read and each
  member located by its value, and the unit tests assert those offsets): instance data starts at +0x34; **Public variables come first**
  (declaration order), then the private ones; a **`WithEvents` variable takes no slot**; data is packed to **4 bytes**: Byte 1,
  Integer/Boolean 2, Long/Single/String/Object/Enum 4, Double/Currency/Date 8 bytes aligned to 4 (padding them to 8 shifted every later
  member), Variant 16; **`String * N`** is stored inline (2N bytes, aligned to 2); a **class-level fixed-size array** is a 4-byte element
  VARTYPE plus a SAFEARRAY descriptor (16 bytes + 8 per dimension; the data pointer leads to the elements elsewhere), a dynamic array a
  pointer; a **user-defined `Type`** is stored inline, its members aligned naturally (at most 4; a Double and a Currency inside it are
  4-aligned too), a fixed-size array inside it as raw elements, its size rounded up to its largest alignment (a Type of three Bytes is 3
  bytes). The layout is trusted only when the instance's first dword (the vtable) lies inside the component image. A size that cannot be
  determined (an array bound written as a constant that no module of the project declares) makes that member and every later one
  *unresolved*: shown with the reason, never guessed. Array bounds and string lengths may use constants declared in any module of the
  project (indexed from the source directories). **Enums** are recognised from `Enum` blocks in the project and from the type libraries
  the `.vbp` references (`Reference=` lines, read with `LoadTypeLibEx`), so an Enum is a Long and not an object pointer.
- **Standard-module variables.** The PDB records each standard module as a structure at a fixed address of the image (`image base + RVA`)
  with exact member offsets but no member types; the module's `.bas` source supplies the types. They are the **Module variables** scope.
  For a fixed-size array the PDB offset is the descriptor's, 4 bytes after the element VARTYPE.
- **`Static` locals** are not in the PDB. They are listed in Locals with a note.
- **Optimized builds.** Measured on the probe's optimized build (228 of 238 values): a local can be held outside its stack slot and a store can happen after the line the optimizer attributes to a breakpoint. The `.vbp` states how a component was built; when it says optimized (`OptimizationType` other than 2) the stop snapshot carries `buildWarning` and the doctor warns.
- **Layout plausibility check.** The vtable test cannot see a drifted layout, so a source-derived
  layout is verified slot by slot after decoding (`ProcessMemoryReader.VerifySourceLayout`): a
  String slot must be 0 or a real BSTR (4-byte aligned, even length prefix of at most 16 MB, zero
  terminator), an object slot 0 or a pointer with a readable vtable, a Boolean 0 or -1, a
  Double/Single finite and not subnormal garbage, a Variant a known VARTYPE. From the first slot
  that fails, that member and every later one is shown as `layout unverified: <why>` and the
  snapshot carries `meLayoutWarning`; earlier members stay. PDB offsets are exact and not checked.
- **Decimal.** A Windows `DECIMAL` is `wReserved/VARTYPE(2) scale(1) sign(1) Hi32(4) Lo32(8) Mid32(12)`, and a Variant of subtype Decimal is that struct overlaying all 16 bytes (the VARTYPE sits where `wReserved` is). It is not .NET's `decimal.GetBits` order; reading it that way showed the VARTYPE/scale dword as the value.
- **Enums and other library types.** A field declared with a type from a referenced library (an Enum) has no source in the component. Its slot holds a number; since no object pointer lies below 64 KB, an object-typed slot holding 1..0xFFFF is decoded as a Long, and the plausibility check does not treat it as drift.
- **Object-valued fields.** Fields of a class that hold an object are expanded too (two levels, never the same object twice), so a nested object is an expandable DAP variable (`variablesReference`) in VS Code and in the MCP `variables` result. An object of the component itself, or of another VB6 module, is laid out from its class source.
- **Objects of other modules.** The instance's vtable decides which loaded module owns it (the module whose image contains the vtable). If that module is a VB6 image (the VB6 gate runs first, so no PDB of a non-VB6 DLL is ever opened) and its PDB (next to its DLL or on the symbol search path, identity-checked) lists the class's source file, the fields are laid out from that source and verified like any source-derived layout. No PDB, no source on disk, or a PDB that does not match: type and address only. VB6 runtime classes (`Collection`) and COM objects without a VB6 source (ADO) are not expanded.
- Decoding is bounds- and read-checked. Every failure is an explicit state, never a plausible guess.
- **Arguments.** The PDB lists a procedure's arguments as locals at positive frame offsets. They are
  presented as Arguments and decoded from the source declaration's type and ByVal/ByRef (a ByRef slot
  holds the address of the caller's variable and is followed once). A declared `Variant` decodes as a
  Variant even when the PDB says a 16-byte UDT. A Function's hidden return-value pointer is listed as
  `[out, retval]` and not decoded.
- **Arrays.** `ReadVariant` tests the flag bits before the type (`VT_ARRAY` 0x2000 with an element
  type, `VT_BYREF` 0x4000, bounded wrapper depth). `ReadSafeArray` reads the descriptor (layout follows
  the target pointer size), validates every size, and decodes at most the first 100 elements read-only.
  The descriptor stores bounds right to left; VB's first dimension varies fastest, so the reader reports
  dimensions in declaration order (`Variant(0 To 9, 0 To 2)`). Elements are expandable children of
  locals, arguments and `Me` members. A fixed-size array (class level or local) is read through its inline descriptor, an
  **array of user-defined Types** through `data pointer + i * element size` with the fields laid out from the Type declaration (the descriptor's
  element size must equal the declared Type's size, otherwise nothing is decoded and the array says so).
- **Collection.** The VB6 `Collection` (an msvbvm60 class) is decoded from its runtime structure, measured on the probe: header `+0x10` count,
  `+0x18` first node, `+0x1C` last node; node `+0x00` the item as a 16-byte Variant, `+0x10` the key BSTR, `+0x14` previous, `+0x18` next. The
  whole chain is validated on every read (links in both directions, node count equal to the count, last node equal to the header's); a
  structure that does not fit shows no items and says why. Items are decoded like Variants, so an object item gets its class name.
- **Class of a late-bound object.** An object that is only `Object`/Variant has no declared class. If its vtable lies in the component image,
  the vtable's method entries are stubs that `jmp` to the real methods; the PDB names those `Class::Method`, so the class is the prefix when all
  entries agree (nothing is guessed otherwise). Objects of the runtime or of libraries (`Scripting.Dictionary`) keep type and address.
- **Outer frames.** Every stack frame carries its own `Me`; the evaluator falls back to the frame's
  `Me` local, so `Me.member` evaluates in any frame.
- Evaluation is read-only: literals, operators with VB6 precedence and numeric promotion,
  string concatenation, comparisons, Boolean operators, parameters, locals, `Me`, bare members,
  `object.member`, array indexing (`a(i)`, `a(i, j)`, `m(2)(3, 1)` inside the decoded window),
  `LBound(a[, n])` and `UBound(a[, n])`. No other function calls, no assignment. A null string
  compares equal to `""`, as in VB6.
- **Nothing is hidden by default.** A response to an AI client carries every `Me` member, all arguments
  and locals, array element values in the summary and up to 64 frames. Narrowing is opt-in
  (`arrayPreview: bounds`, `maxMembers`, `meMembers`, `maxFrames`, status `summary`, set/trace
  `touchedOnly`) and a narrowed response says what was left out.

## DAP surface

Every request is answered. A request without `arguments` reaches handlers as null, and a handler
exception is turned into a failure response (with the full exception in the journal) instead of
being swallowed; otherwise a client such as a Copilot tool waits until its host cancels the call.
Logpoint output is also sent as an `output` event carrying a structured `vb6Trace` payload so a
client can keep trace lines after the session ends.

Custom requests: `vb6/status`, `vb6/snapshot` (stack, `Me`, arguments and locals of a stop in one
reply, up to 64 frames by default, with `stopSequence`, `stopAgeSeconds` and `conditionError`),
`vb6/continue`, `vb6/stop`, `vb6/terminate`, `vb6/stack`, `vb6/scopes`, `vb6/variables`,
`vb6/evaluate`, `vb6/readMemory`, `vb6/traces`, `vb6/doctor`. `vb6/status` lists every breakpoint
unless `breakpoints: "summary"` is asked for.

Frame and `variablesReference` ids are allocated once per stop from a monotonic counter and
cached until the next stop or resume, so a client may repeat `stackTrace`, `scopes`, and
`variables`, interleaved with `vb6/stack`, and keep valid ids. Evaluate returns an
expandable reference for `Me` and object locals. Module-poll output is state-change-only
with a slow heartbeat so a paused target never floods the console.

### Request lanes, stuck handlers, stable ids

Requests run one at a time on a worker so state stays consistent. `disconnect`, `terminate` and
`vb6/status` use a **control lane** that does not wait for that worker (the answer is bounded to 10 s); if
the worker is late, a detach reports `detached: false` with the reason instead of claiming success. A handler
that has run for 20 s or more makes new session requests fail fast with the name of the stuck request.
Breakpoint ids are allocated by the adapter, so the id returned from `setBreakpoints` is the id carried by
later `breakpoint` events; a client that matches them by id (VS Code) keeps its breakpoint solid.
Set `VB6DBG_TRACE_FILE` for a flushed, timestamped trace of requests, engine journal, a 5 s watchdog and
symbol load phases.

### Symbol discovery cost

Locating `msdia` used to scan Program Files deeply every time a provider was created, and stack resolution
opened a provider for every lower module. Now the cheap candidates (bundled copy, known paths) are tried
first and the deep scan runs last, a working module is cached, and an address is resolved by looking only at
the nearest module at or below it that is a symbol candidate (`ModuleLookup`), with the VB6 image gate cached
per image.

### Stop limit (auto-continue)

A stopped COM+ process freezes every caller. The attach argument `maxStopSeconds` (VS Code setting
`vb6dbg.maxStopSeconds`, default off) arms a timer in the **adapter** at every stop; if the same stop
(identified by its sequence number) is still current when it fires, the adapter resumes the engine,
invalidates the stop caches, appends the event to `autoContinued`, writes a Debug Console line and sends
`continued`. Being in the adapter it covers F5, Copilot, MCP and raw DAP clients alike.

## Safety rules

- Detach is non-destructive: patches are removed, parked threads are rewound, queued INT3
  events are drained, and `DebugActiveProcessStop` runs on the engine thread. Terminate is a
  separate, explicit request that kills only the owned surrogate PID.
- **Abrupt exit.** (0.9.9) Every patch is journaled (`PatchJournal`, append-only, in `%LOCALAPPDATA%\vb6dbg\patches`, tagged with the owning adapter's pid and start time and the target's). The next session start and `vb6dbg repair [--pid N]` restore the original bytes of every journal whose owner is gone (a byte that is no longer an INT3 is left alone; a target whose pid was reused is never touched). Before 0.9.9, nothing restored
  them and a call through a patched line crashed the surrogate until the COM+ application was recycled. Verified live: the adapter killed with a breakpoint armed, `vb6dbg repair`, then the call completes (without the repair the surrogate crashes).
- The VB6 gate (see the plan) runs before any patch. The PDB is never opened for an image
  that is not a VB6 NB10 pair.
- A stopped target freezes the whole COM+ process; Copilot tools state this and prompt for
  confirmation on stop and on invoking component code.
- Unknown symbols, layouts, and values are reported as unavailable.

## Preflight (`vb6/doctor`, `vb6dbg doctor`)

Read-only: symbol folder, source file, source-to-component mapping, requested line has code,
`.vbp` build settings (native code, optimization, symbolic info), deployed DLL, VB6 gate,
PDB identity, and COM+ registration. It returns `ready`, `ready-with-warnings`, or
`not-ready` with the first fix to apply. It never attaches to or patches a process.
