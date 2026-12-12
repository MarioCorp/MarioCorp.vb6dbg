using System.Text.Json;

namespace Vb6Debugger.Mcp;

/// <summary>
/// Static tool catalog (MCP "tools/list"): each tool's name, description and JSON input schema.
///
/// The sixteen vb6_debug_* tools use the same names and input schemas as the language-model
/// tools of the VS Code extension (tools/vb6dbg-vscode/package.json), so an agent sees the same
/// operations in either client. vb6_list_surrogates, vb6_locate_component and vb6_resolve_pdb
/// are read-only helpers that exist only in the MCP server.
///
/// vb6_debug_invoke and vb6_debug_invoke_result are INTENTIONALLY ABSENT. They run real
/// component code (and may change data), the extension guards them with a confirmation prompt,
/// and MCP has no confirmation step. Trigger the VB6 code path from a client you control, then
/// use vb6_debug_wait_for_stop.
/// </summary>
internal static class ToolCatalog
{
    /// <summary>Names of the read-only helper tools that need no debug session.</summary>
    public static readonly string[] HelperToolNames =
    {
        "vb6_list_surrogates", "vb6_locate_component", "vb6_resolve_pdb",
    };

    private static readonly Lazy<IReadOnlyList<ToolDefinition>> Catalog = new(Build);

    public static IReadOnlyList<ToolDefinition> All() => Catalog.Value;

    private static IReadOnlyList<ToolDefinition> Build()
    {
        return new List<ToolDefinition>
        {
        new ToolDefinition("vb6_debug_doctor",
             "Read-only preflight BEFORE debugging: checks that a VB6 source file or component DLL can be debugged (source-to-DLL/PDB mapping, VB6 gate, PDB identity, native/no-optimization build settings from the .vbp, COM+ registration) and returns a verdict plus the exact next fix. Run this first when a breakpoint stays pending or no stop occurs. Needs no active debug session. MCP note: there are no settings defaults here, so pass symbolSearchPath and comPlusApplication explicitly.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "sourceFile": {
   "type": "string",
   "description": "Absolute path of a VB6 .cls/.bas source file."
  },
  "line": {
   "type": "integer",
   "description": "1-based line you intend to break on."
  },
  "component": {
   "type": "string",
   "description": "Component DLL name, e.g. MyComponent.dll (inferred from sourceFile when omitted)."
  },
  "symbolSearchPath": {
   "type": "string",
   "description": "Folders with the deployed DLLs and PDBs (defaults to the vb6dbg.symbolSearchPath setting)."
  },
  "comPlusApplication": {
   "type": "string",
   "description": "COM+ application name to verify registration (defaults to the vb6dbg.comPlusApplication setting)."
  }
 }
}
"""""")),
        new ToolDefinition("vb6_debug_start",
             "Attach the VB6 native debugger to a COM+ application's 32-bit dllhost.exe surrogate. Pass configurationName (a vb6dbg entry in launch.json) or comPlusApplication (plus optional component, symbolSearchPath, sourceFileMap). The session then waits for the application to activate; trigger the VB6 code path (a client call) after setting breakpoints, then use vb6_debug_wait_for_stop. Only VB6 components are supported. MCP note: configurationName is not supported because there is no launch.json; pass comPlusApplication or applicationId.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "configurationName": {
   "type": "string",
   "description": "Name of an existing vb6dbg configuration in launch.json."
  },
  "comPlusApplication": {
   "type": "string",
   "description": "COM+ application name, e.g. My COM+ Application."
  },
  "applicationId": {
   "type": "string",
   "description": "COM+ application GUID (alternative to comPlusApplication)."
  },
  "component": {
   "type": "string",
   "description": "Component DLL file name, e.g. MyComponent.dll. Optional: inferred from the first source breakpoint."
  },
  "symbolSearchPath": {
   "type": "string",
   "description": "Semicolon-separated folders with the deployed DLLs and matching PDBs."
  },
  "sourceFileMap": {
   "type": "object",
   "description": "Maps source roots recorded in the PDB to local roots."
  },
  "timeoutSec": {
   "type": "number",
   "description": "Seconds to wait for the application to activate (default 120)."
  },
  "arrayPreview": {
   "type": "string",
   "enum": ["bounds", "values"],
   "description": "How arrays are summarised in tool output: values (default: type, bounds and the first elements) or bounds (type and bounds only). The elements are always reachable as children."
  },
  "maxStopSeconds": {
   "type": "integer",
   "description": "Opt-in safety net: continue automatically any stop older than this many seconds (1-3600). A stopped COM+ process blocks every client call, so a forgotten stop makes callers time out. Each automatic continue is listed in autoContinued (status, wait_for_stop)."
  }
 }
}
"""""")),
        new ToolDefinition("vb6_debug_status",
             "Read the full status of the active VB6 COM+ debug session: process, stop location, every breakpoint with its state, the journal and the loaded modules. stopSequence is the number of the current stop (use it as afterStopSequence); stopAgeSeconds says how long the process has been frozen; maxStopSeconds and autoContinued show the stop safety net. Pass summary:true for a shorter answer.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "summary": {
   "type": "boolean",
   "description": "Shorter status: breakpoint counts and pending reasons, a trimmed journal, no module list."
  }
 }
}
"""""")),
        new ToolDefinition("vb6_debug_set_breakpoints",
             "Add VB6 source-line breakpoints (file + 1-based lines) and/or function breakpoints (e.g. MyClass::Update). Optional condition (a VB6 expression, e.g. Me.m_sCode = \"10000\"), hitCondition (e.g. \"3\", \">=5\", \"%2\") and logMessage (a logpoint: text with {expression} placeholders; the target does NOT stop, use vb6_debug_trace_read to read the output). Returns every breakpoint of the session (touchedOnly:true for just the ones this call touched): a line without code snaps forward to the next executable line of the same procedure (bindKind snapped, boundLine says where); a line outside any procedure, or one shared by several procedures, stays pending with a pendingReason. A condition that cannot be parsed is refused. A plain hit freezes the whole COM+ process until you continue or stop.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "file": {
   "type": "string",
   "description": "Absolute path of a .cls/.bas/.frm/.ctl source file."
  },
  "lines": {
   "type": "array",
   "items": {
    "type": "integer"
   },
   "description": "1-based line numbers in file."
  },
  "functionNames": {
   "type": "array",
   "items": {
    "type": "string"
   },
   "description": "Function breakpoints, qualified as Class::Member."
  },
  "condition": {
   "type": "string",
   "description": "VB6 expression; the breakpoint only triggers when it is true."
  },
  "hitCondition": {
   "type": "string",
   "description": "Hit count condition: N, ==N, >=N, >N, <=N, <N or %N."
  },
  "logMessage": {
   "type": "string",
   "description": "Logpoint text with {expression} placeholders; makes the breakpoint non-stopping."
  },
  "touchedOnly": {
   "type": "boolean",
   "description": "Return only the breakpoints this call touched instead of every breakpoint of the session."
  }
 }
}
"""""")),
        new ToolDefinition("vb6_debug_clear_breakpoints",
             "Remove VB6 source breakpoints (for one file, or all VB6 files) and, when no file is given, all function breakpoints.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "file": {
   "type": "string",
   "description": "Absolute path; omit to clear all VB6 breakpoints."
  }
 }
}
"""""")),
        new ToolDefinition("vb6_debug_trace",
             "Non-stopping trace: records the values of VB6 expressions every time a source line runs, without freezing the COM+ process. Preferred over stopping breakpoints for observing behaviour. Read the recorded values with vb6_debug_trace_read after triggering the code path.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "file": {
   "type": "string",
   "description": "Absolute path of the VB6 source file."
  },
  "lines": {
   "type": "array",
   "items": {
    "type": "integer"
   },
   "description": "1-based lines to trace."
  },
  "expressions": {
   "type": "array",
   "items": {
    "type": "string"
   },
   "description": "VB6 expressions to record, e.g. [\"Me.m_lId\", \"sSql\"]."
  },
  "condition": {
   "type": "string",
   "description": "Only record when this VB6 expression is true."
  },
  "hitCondition": {
   "type": "string",
   "description": "Only record for matching hit counts, e.g. \">=3\"."
  },
  "touchedOnly": {
   "type": "boolean",
   "description": "Return only the breakpoints this call touched instead of every breakpoint of the session."
  }
 },
 "required": [
  "file",
  "lines",
  "expressions"
 ]
}
"""""")),
        new ToolDefinition("vb6_debug_trace_read",
             "Read the values recorded by trace/logpoint breakpoints (up to the last 1000 entries). Pass afterSequence from the previous call's lastSequence to get only new entries.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "afterSequence": {
   "type": "integer",
   "description": "Only entries with a higher sequence number."
  },
  "clear": {
   "type": "boolean",
   "description": "Clear the buffer after reading."
  }
 }
}
"""""")),
        new ToolDefinition("vb6_debug_wait_for_stop",
             "Block until the VB6 target stops at a breakpoint, the target exits, the component is rejected, or the timeout elapses (default 60s, max 300s). On a stop it returns a snapshot: stack, Me (all members), arguments, locals and module variables (variables of the project's standard modules, as Module.name) of the top frame, and its stopSequence (pass it as afterStopSequence to wait for the next stop). If a breakpoint condition could not be evaluated the stop says so in conditionError. Trigger the VB6 code path from a client before or while waiting. Always continue or stop afterwards: the whole COM+ process is frozen while stopped.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "timeoutSec": {
   "type": "number",
   "description": "Maximum seconds to wait."
  },
  "afterStopSequence": {
   "type": "integer",
   "description": "Only report a stop newer than this stopSequence from vb6_debug_status."
  },
  "maxFrames": {
   "type": "integer",
   "description": "Maximum stack frames in the snapshot (default 64)."
  },
  "meMembers": {
   "type": "array",
   "items": { "type": "string" },
   "description": "Return only these Me members (names, or 'prefix*'). Default: every member."
  },
  "maxMembers": {
   "type": "integer",
   "description": "Return only the first N Me members (default: all of them). meMemberCount says how many exist."
  }
 }
}
"""""")),
        new ToolDefinition("vb6_debug_snapshot",
             "One-call view of the stopped target: call stack, and Me (all members), arguments, locals and module variables (variables of the project's standard modules, as Module.name) of the top frame. Prefer this over separate stack/scopes/variables calls. stopAgeSeconds says how long the process has been frozen: a stopped COM+ process blocks every client call until you continue.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "maxFrames": {
   "type": "integer",
   "description": "Maximum stack frames (default 64)."
  },
  "meMembers": {
   "type": "array",
   "items": { "type": "string" },
   "description": "Return only these Me members (names, or 'prefix*'). Default: every member."
  },
  "maxMembers": {
   "type": "integer",
   "description": "Return only the first N Me members (default: all of them). meMemberCount says how many exist."
  }
 }
}
"""""")),
        new ToolDefinition("vb6_debug_step",
             "Source-level step of the stopped VB6 target (over, into, or out) using PDB line RVAs and the caller return address, returning a snapshot at the next stop.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "kind": {
   "type": "string",
   "enum": [
    "over",
    "into",
    "out"
   ],
   "description": "Step kind."
  },
  "maxFrames": {
   "type": "integer",
   "description": "Maximum stack frames in the snapshot (default 64)."
  },
  "meMembers": {
   "type": "array",
   "items": { "type": "string" },
   "description": "Return only these Me members (names, or 'prefix*'). Default: every member."
  },
  "maxMembers": {
   "type": "integer",
   "description": "Return only the first N Me members (default: all of them). meMemberCount says how many exist."
  }
 },
 "required": [
  "kind"
 ]
}
"""""")),
        new ToolDefinition("vb6_debug_continue",
             "Resume the active VB6 COM+ debug session after it has stopped at a breakpoint. The result carries the stopSequence that was resumed; wait for the next stop with afterStopSequence set to it.",
             Parse(""""""
{
 "type": "object",
 "properties": {}
}
"""""")),
        new ToolDefinition("vb6_debug_stop",
             "Stop and detach the active VB6 COM+ debug session. This only detaches; the COM+ process keeps running.",
             Parse(""""""
{
 "type": "object",
 "properties": {}
}
"""""")),
        new ToolDefinition("vb6_debug_stack",
             "Read the stopped stack frames, source locations, RVAs, and the stop state of the active VB6 COM+ debug session.",
             Parse(""""""
{
 "type": "object",
 "properties": {}
}
"""""")),
        new ToolDefinition("vb6_debug_scopes",
             "List the Arguments, Locals, and Me scopes (with variable references) for a frame id from the stop snapshot (frames[].id) or vb6_debug_stack. Frame ids and variable references die when the target resumes.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "frameId": {
   "type": "integer",
   "description": "Frame id: frames[].id of the stop snapshot, or from vb6_debug_stack."
  }
 },
 "required": [
  "frameId"
 ]
}
"""""")),
        new ToolDefinition("vb6_debug_variables",
             "Read the decoded VB6 variables for a variablesReference returned by vb6_debug_scopes or by a snapshot (meVariablesReference, or a variable's own variablesReference). Objects and arrays expand: array elements come as children named (i) or (i, j), the first 100 elements.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "variablesReference": {
   "type": "integer",
   "description": "Variable reference from vb6_debug_scopes."
  }
 },
 "required": [
  "variablesReference"
 ]
}
"""""")),
        new ToolDefinition("vb6_debug_evaluate",
             "Evaluate a VB6 expression in a stopped frame: literals, parameters, locals, Me, Me.member, object.member, VB6 operators, array elements a(i) and a(i, j), and LBound(a[, n]) / UBound(a[, n]). Only the first 100 array elements are decoded; a subscript outside them is reported.",
             Parse(""""""
{
 "type": "object",
 "properties": {
  "expression": {
   "type": "string",
   "description": "VB6 expression to evaluate against the selected frame."
  },
  "frameId": {
   "type": "integer",
   "description": "Frame id: frames[].id of the stop snapshot, or from vb6_debug_stack."
  }
 },
 "required": [
  "expression",
  "frameId"
 ]
}
"""""")),
            new ToolDefinition("vb6_list_surrogates",
                "List every running COM+ surrogate (dllhost.exe) and which VB6 component DLLs " +
                "are loaded in each. Use before attaching to understand the live topology.",
                EmptySchema()),
            new ToolDefinition("vb6_locate_component",
                "Find the live dllhost.exe PID hosting a given VB6 COM+ component DLL. " +
                "PIDs are random (the surrogate spawns on activation), so this resolves the " +
                "right process the debugger attaches to. Optionally polls for timeoutSec seconds " +
                "while a client call activates the component.",
                Parse("""
                {
                  "type": "object",
                  "properties": {
                    "component": { "type": "string", "description": "Component DLL name, e.g. MyComponent.dll" },
                    "timeoutSec": { "type": "number", "description": "Seconds to wait for the component to activate (default 10, 0 = no wait)" }
                  },
                  "required": ["component"]
                }
                """)),
            new ToolDefinition("vb6_resolve_pdb",
                "Resolve a VB6 PDB path to its function symbol table " +
                "(procedure name -> RVA -> size), with the DIA provider used.",
                Parse("""
                {
                  "type": "object",
                  "properties": {
                    "pdb": { "type": "string", "description": "Full path to the component's PDB, e.g. C:/deploy/MyComponent.pdb" }
                  },
                  "required": ["pdb"]
                }
                """)),
        };
    }

    private static JsonElement EmptySchema() => Parse("""{ "type": "object", "properties": {} }""");

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}

/// <summary>One entry of tools/list.</summary>
internal sealed record ToolDefinition(string name, string description, JsonElement inputSchema);
