using System.Diagnostics;
using System.Text.Json;
using Vb6Debugger.Dap;

namespace Vb6Debugger.Mcp;

/// <summary>
/// The vb6_debug_* tools. Names, inputs, result shapes and semantics follow the VS Code
/// extension's language-model tools; the DAP adapter underneath is the very same
/// <see cref="Vb6DebugAdapter"/>, hosted in-process (see <see cref="DapClient"/>).
///
/// Exactly one session exists at a time. Breakpoints live in a registry so they can be set
/// before a session starts. Recorded stops and trace lines of the last session stay
/// available after it ends.
///
/// Not provided on purpose: vb6_debug_invoke (it runs real component code and MCP has no
/// confirmation step).
/// </summary>
internal sealed class DebugTools
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollStatusTimeout = TimeSpan.FromSeconds(5);

    private const string StopNote =
        "no active vb6dbg session (a session may still be running if another debug session is focused)";

    private readonly string? _journalPath;
    private readonly BreakpointRegistry _breakpoints = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _pushLock = new();
    private volatile DebugSession? _session;
    private volatile SessionRecorder? _latestRecorder;

    /// <summary>
    /// Installs the recorder whose stops and traces answer after a session ends. The start path
    /// sets it; tests use it to simulate a finished session without a live target.
    /// </summary>
    internal void UseRecorder(SessionRecorder recorder) => _latestRecorder = recorder;

    public DebugTools(string? journalPath = null)
    {
        _journalPath = journalPath;
    }

    /// <summary>True for names this class handles.</summary>
    public static bool Handles(string name) => name.StartsWith("vb6_debug_", StringComparison.Ordinal);

    public async Task<object?> CallAsync(string name, JsonElement input, CancellationToken ct)
    {
        switch (name)
        {
            case "vb6_debug_doctor": return await DoctorAsync(input, ct).ConfigureAwait(false);
            case "vb6_debug_start": return await StartAsync(input, ct).ConfigureAwait(false);
            case "vb6_debug_status": return await StatusAsync(input, ct).ConfigureAwait(false);
            case "vb6_debug_set_breakpoints": return await SetBreakpointsAsync(input, ct).ConfigureAwait(false);
            case "vb6_debug_clear_breakpoints": return await ClearBreakpointsAsync(input, ct).ConfigureAwait(false);
            case "vb6_debug_trace": return await TraceAsync(input, ct).ConfigureAwait(false);
            case "vb6_debug_trace_read": return await TraceReadAsync(input, ct).ConfigureAwait(false);
            case "vb6_debug_wait_for_stop": return await WaitForStopToolAsync(input, ct).ConfigureAwait(false);
            case "vb6_debug_snapshot": return await SnapshotAsync(input, ct).ConfigureAwait(false);
            case "vb6_debug_step": return await StepAsync(input, ct).ConfigureAwait(false);
            case "vb6_debug_continue": return await LiveAsync("vb6/continue", new { }, ct).ConfigureAwait(false);
            case "vb6_debug_stop": return await StopAsync().ConfigureAwait(false);
            case "vb6_debug_stack": return await LiveAsync("vb6/stack", new { }, ct).ConfigureAwait(false);
            case "vb6_debug_scopes":
                return await LiveAsync("vb6/scopes", new { frameId = Args.RequireInt(input, "frameId") }, ct).ConfigureAwait(false);
            case "vb6_debug_variables":
                return await LiveAsync("vb6/variables", new { variablesReference = Args.RequireInt(input, "variablesReference") }, ct).ConfigureAwait(false);
            case "vb6_debug_evaluate":
            {
                string expression = Args.Str(input, "expression") ?? "";
                if (expression.Length == 0) throw new ToolException("'expression' is required");
                int frameId = Args.RequireInt(input, "frameId");
                return await LiveAsync("vb6/evaluate", new { expression, frameId }, ct).ConfigureAwait(false);
            }
            default:
                throw new ToolException($"unknown tool: {name}");
        }
    }

    /// <summary>Detaches and disposes a live session when the MCP server itself shuts down. Never throws.</summary>
    public async Task ShutdownAsync()
    {
        try
        {
            await _lifecycle.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch { }

        var session = _session;
        _session = null;
        if (session != null)
        {
            try { await session.StopAsync(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch { }
        }
    }

    // ------------------------------------------------------------------ doctor

    private static async Task<object> DoctorAsync(JsonElement input, CancellationToken ct)
    {
        string? sourceFile = Args.NonEmpty(input, "sourceFile");
        string? component = Args.NonEmpty(input, "component");
        if (sourceFile == null && component == null)
            throw new ToolException("provide sourceFile and/or component");

        var request = new DoctorRequest(
            sourceFile, component,
            Args.NonEmpty(input, "symbolSearchPath"),
            Args.NonEmpty(input, "comPlusApplication"),
            null,
            Args.Int(input, "line"));

        var report = await Task.Run(() => Vb6Doctor.Run(request), ct)
            .WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        return new
        {
            version = Vb6Debugger.Core.ProductVersion.Current,
            verdict = report.Verdict,
            checks = report.Checks.Select(c => new { name = c.Name, status = c.Status, detail = c.Detail }).ToList(),
            nextAction = report.NextAction,
        };
    }

    // ------------------------------------------------------------------- start

    private async Task<object> StartAsync(JsonElement input, CancellationToken ct)
    {
        DebugSession session;
        string? note;
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = _session;
            if (existing != null)
            {
                if (existing.IsAlive)
                    throw new ToolException("a vb6dbg debug session is already active; stop it first");
                // The adapter loop is gone (it crashed or was shut down): dispose and replace it.
                await existing.StopAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                _session = null;
            }

            if (Args.NonEmpty(input, "configurationName") != null)
                throw new ToolException(
                    "configurationName is not supported by the MCP server (there is no launch.json); " +
                    "pass comPlusApplication or applicationId, plus optional component, symbolSearchPath, sourceFileMap, timeoutSec");

            string? app = Args.NonEmpty(input, "comPlusApplication");
            string? appId = Args.NonEmpty(input, "applicationId");
            if (app == null && appId == null)
                throw new ToolException("provide configurationName (from launch.json) or comPlusApplication/applicationId");

            JsonElement? fileMap = input.ValueKind == JsonValueKind.Object
                && input.TryGetProperty("sourceFileMap", out var map) && map.ValueKind == JsonValueKind.Object
                    ? map.Clone()
                    : null;
            int timeoutSec = Math.Clamp(Args.Int(input, "timeoutSec") ?? 120, 1, 3600);
            int? maxStopSeconds = Args.Int(input, "maxStopSeconds") is { } stopLimit ? Math.Clamp(stopLimit, 1, 3600) : null;
            string? arrayPreview = Args.NonEmpty(input, "arrayPreview");
            if (arrayPreview != null && arrayPreview is not ("bounds" or "values"))
                throw new ToolException("arrayPreview must be 'bounds' or 'values'");

            var options = new AttachOptions(
                app, appId,
                Args.NonEmpty(input, "component"),
                Args.NonEmpty(input, "symbolSearchPath"),
                fileMap,
                timeoutSec,
                maxStopSeconds,
                arrayPreview);

            (session, note) = await DebugSession.StartAsync(options, _breakpoints, _journalPath, ct).ConfigureAwait(false);
            _session = session;
            _latestRecorder = session.Recorder;
        }
        finally
        {
            _lifecycle.Release();
        }

        await Task.Delay(500, ct).ConfigureAwait(false);
        var status = await TryStatusAsync(session, ct).ConfigureAwait(false);
        return note == null
            ? new Dictionary<string, object?> { ["started"] = true, ["status"] = status }
            : new Dictionary<string, object?> { ["started"] = true, ["status"] = status, ["note"] = note };
    }

    // ------------------------------------------------------------------ status

    private async Task<object> StatusAsync(JsonElement input, CancellationToken ct)
    {
        var session = RequireLive();
        try
        {
            // The whole status by default: every breakpoint, the full journal, the loaded modules. summary:true asks for less.
            bool summary = Args.Bool(input, "summary");
            var status = await session.Client.SendRequestAsync("vb6/status",
                new { compact = summary, breakpoints = summary ? "summary" : "full" }, StatusTimeout, ct).ConfigureAwait(false);
            if (session.AttachPending || session.AttachError != null)
                return Json.Merge(status, ("attachPending", session.AttachPending), ("attachError", session.AttachError));
            return status;
        }
        catch (DapException) when (session.AttachPending)
        {
            return AttachingStatus(session);
        }
    }

    private static JsonElement AttachingStatus(DebugSession session)
        => Json.ToElement(new
        {
            state = "attaching",
            attachPending = session.AttachPending,
            attachError = session.AttachError,
            note = "the adapter is still resolving the attach target; trigger the client call that activates the COM+ application",
        });

    /// <summary>The whole status (every breakpoint, journal, modules), never throwing: a busy or ended adapter yields a descriptive stand-in.</summary>
    private static async Task<JsonElement> TryStatusAsync(DebugSession session, CancellationToken ct)
    {
        try
        {
            return await session.Client.SendRequestAsync("vb6/status", new { compact = false, breakpoints = "full" }, StatusTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (session.AttachPending || session.AttachError != null) return AttachingStatus(session);
            return Json.ToElement(new { state = "unknown", note = ex.Message });
        }
    }

    // ------------------------------------------------------------- breakpoints

    private async Task<object> SetBreakpointsAsync(JsonElement input, CancellationToken ct)
    {
        string? file = CanonicalFile(Args.NonEmpty(input, "file"));
        var lines = Args.IntArray(input, "lines");
        var functionNames = Args.StringArray(input, "functionNames");
        string? condition = Args.NonEmpty(input, "condition");
        string? hitCondition = Args.NonEmpty(input, "hitCondition");
        string? logMessage = Args.NonEmpty(input, "logMessage");
        RejectBadCondition(condition);

        int added = 0;
        var touchedFiles = new List<string>();
        bool touchedFunctions = false;
        if (file != null && lines.Count > 0)
        {
            _breakpoints.AddSource(file, lines, condition, hitCondition, logMessage);
            touchedFiles.Add(file);
            added += lines.Count;
        }
        if (functionNames.Count > 0)
        {
            _breakpoints.AddFunctions(functionNames, condition, hitCondition, logMessage);
            touchedFunctions = true;
            added += functionNames.Count;
        }
        if (added == 0)
            throw new ToolException("provide file + lines and/or functionNames");

        var setResult = new Dictionary<string, object?> { ["added"] = added };
        if (condition != null) setResult["condition"] = condition;
        if (hitCondition != null) setResult["hitCondition"] = hitCondition;
        if (logMessage != null) setResult["logMessage"] = logMessage;
        return await FinishBreakpointChangeAsync(
            touchedFiles, touchedFunctions, ct, setResult,
            "no active session: registered, they bind when a vb6dbg session starts",
            lines, functionNames, !Args.Bool(input, "touchedOnly")).ConfigureAwait(false);
    }

    /// <summary>
    /// A condition that cannot be evaluated is refused when it is set. At run time the engine stops on an
    /// unevaluable condition (so a bad condition never hides a real hit), which would make the breakpoint
    /// stop on every pass and freeze the COM+ process each time.
    /// </summary>
    private static void RejectBadCondition(string? condition)
    {
        if (condition == null) return;
        string? problem = Vb6Debugger.Core.Evaluation.ExpressionEvaluator.Validate(condition);
        if (problem != null)
            throw new ToolException($"condition '{condition}' cannot be evaluated: {problem}");
    }

    /// <summary>A supplied source file becomes its canonical absolute spelling; a relative or invalid path is an error.</summary>
    private static string? CanonicalFile(string? file)
    {
        if (file == null) return null;
        if (!BreakpointRegistry.TryCanonicalize(file, out string canonical, out string error))
            throw new ToolException(error);
        return canonical;
    }

    private async Task<object> ClearBreakpointsAsync(JsonElement input, CancellationToken ct)
    {
        var (removed, files, functionsCleared) = _breakpoints.Clear(CanonicalFile(Args.NonEmpty(input, "file")));
        var session = LiveOrNull();
        if (session == null || (files.Count == 0 && !functionsCleared))
            return new { removed };

        string? warning = await PushAsync(session, files, functionsCleared, ct).ConfigureAwait(false);
        return warning == null
            ? new Dictionary<string, object?> { ["removed"] = removed }
            : new Dictionary<string, object?> { ["removed"] = removed, ["warning"] = warning };
    }

    private async Task<object> TraceAsync(JsonElement input, CancellationToken ct)
    {
        string? file = CanonicalFile(Args.NonEmpty(input, "file"));
        var lines = Args.IntArray(input, "lines");
        var expressions = Args.StringArray(input, "expressions");
        if (file == null || lines.Count == 0 || expressions.Count == 0)
            throw new ToolException("provide file, lines and at least one expression");

        RejectBadCondition(Args.NonEmpty(input, "condition"));
        foreach (string expression in expressions)
        {
            string? problem = Vb6Debugger.Core.Evaluation.ExpressionEvaluator.Validate(expression);
            if (problem != null)
                throw new ToolException($"trace expression '{expression}' cannot be evaluated: {problem}");
        }
        string logMessage = string.Join(" | ", expressions.Select(e => $"{e}={{{e}}}"));
        _breakpoints.AddSource(file, lines, Args.NonEmpty(input, "condition"), Args.NonEmpty(input, "hitCondition"), logMessage);

        var traceResult = new Dictionary<string, object?> { ["tracing"] = lines.Count, ["logMessage"] = logMessage };
        if (Args.NonEmpty(input, "condition") is { } traceCondition) traceResult["condition"] = traceCondition;
        if (Args.NonEmpty(input, "hitCondition") is { } traceHit) traceResult["hitCondition"] = traceHit;
        return await FinishBreakpointChangeAsync(
            new[] { file }, false, ct, traceResult,
            "no active session: they bind when a vb6dbg session starts",
            lines, Array.Empty<string>(), !Args.Bool(input, "touchedOnly")).ConfigureAwait(false);
    }

    /// <summary>Pushes the changed breakpoints to a live session, waits for binding and reads the state back.</summary>
    private async Task<object> FinishBreakpointChangeAsync(
        IReadOnlyList<string> files, bool functions, CancellationToken ct,
        Dictionary<string, object?> result, string noSessionText,
        IReadOnlyCollection<int> touchedLines, IReadOnlyCollection<string> touchedFunctionNames, bool listAll)
    {
        var session = LiveOrNull();
        if (session == null)
        {
            result["breakpoints"] = noSessionText;
            return result;
        }

        string? warning = await PushAsync(session, files, functions, ct).ConfigureAwait(false);
        await Task.Delay(800, ct).ConfigureAwait(false);
        var status = await TryStatusAsync(session, ct).ConfigureAwait(false);
        result["breakpoints"] = status.ValueKind == JsonValueKind.Object && status.TryGetProperty("breakpoints", out _)
            ? ResponseShaping.TouchedBreakpoints(status, files, touchedLines, touchedFunctionNames, listAll)
            : noSessionText;
        if (warning != null) result["warning"] = warning;
        return result;
    }

    /// <summary>
    /// Sends the full replacement for each file (and the function list) to the adapter. A failure is
    /// reported as a warning, not thrown: the registry already holds the breakpoints.
    /// </summary>
    private async Task<string?> PushAsync(DebugSession session, IEnumerable<string> files, bool functions, CancellationToken ct)
    {
        var tasks = new List<Task<JsonElement>>();
        lock (_pushLock)
        {
            foreach (string file in files)
                tasks.Add(session.Client.BeginRequest("setBreakpoints", BreakpointRegistry.SourceArguments(file, _breakpoints.ForFile(file))));
            if (functions)
                tasks.Add(session.Client.BeginRequest("setFunctionBreakpoints", BreakpointRegistry.FunctionArguments(_breakpoints.Functions())));
        }

        try
        {
            await Task.WhenAll(tasks).WaitAsync(RequestTimeout, ct).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException)
        {
            return "the adapter has not answered the breakpoint update yet (it may be busy attaching); it stays queued";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    // ------------------------------------------------------------ pass-through

    private async Task<object> LiveAsync(string command, object args, CancellationToken ct)
    {
        var session = RequireLive();
        return await session.Client.SendRequestAsync(command, args, RequestTimeout, ct).ConfigureAwait(false);
    }

    private async Task<object> StopAsync()
    {
        // Hold the lifecycle lock until the detach has finished, so a concurrent start cannot create a
        // second adapter while the first is still detaching (one session at a time).
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var session = _session ?? throw new ToolException("no active vb6dbg debug session");

            // vb6/stop detaches without terminating the COM+ process; closing the pipe then ends the adapter loop.
            var (detached, loopEnded, message) = await session.StopAsync(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            _session = null;
            var result = new Dictionary<string, object?>
            {
                ["stopped"] = true,
                ["detached"] = detached,
                ["adapterLoopEnded"] = loopEnded,
            };
            if (message != null) result["note"] = message;
            return result;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // ------------------------------------------------------ snapshot and traces

    private async Task<object> SnapshotAsync(JsonElement input, CancellationToken ct)
    {
        var session = LiveOrNull();
        if (session == null) return RecordedSnapshot(input);
        int maxFrames = Args.Int(input, "maxFrames") ?? 64;
        var snapshot = await session.Client.SendRequestAsync("vb6/snapshot", new { maxFrames }, RequestTimeout, ct).ConfigureAwait(false);
        return ShapeSnapshot(snapshot, input);
    }

    private async Task<object> TraceReadAsync(JsonElement input, CancellationToken ct)
    {
        int after = Args.Int(input, "afterSequence") ?? 0;
        bool clear = Args.Bool(input, "clear");
        var session = LiveOrNull();
        if (session == null) return RecordedTraces(after, clear);
        return await session.Client.SendRequestAsync("vb6/traces", new { afterSequence = after, clear }, RequestTimeout, ct).ConfigureAwait(false);
    }

    private static object ShapeSnapshot(JsonElement snapshot, JsonElement input)
        => ResponseShaping.ShapeSnapshot(snapshot, Args.StringArray(input, "meMembers"), Args.Int(input, "maxMembers"));

    private object RecordedSnapshot(JsonElement input)
    {
        var stop = _latestRecorder?.LatestSnapshot();
        if (stop?.Snapshot is not { } snapshot)
            return new { recorded = false, note = "no active vb6dbg session and no recorded snapshot" };
        return Json.Merge(Json.ToElement(ShapeSnapshot(snapshot, input)), ("recorded", true), ("stopSequence", stop.StopSequence), ("time", stop.Time));
    }

    private object RecordedTraces(int after, bool clear)
    {
        var recorder = _latestRecorder;
        if (recorder == null)
            return new
            {
                count = 0,
                lastSequence = 0,
                entries = Array.Empty<object>(),
                recorded = false,
                note = "no active vb6dbg session and no recorded trace lines",
            };

        var entries = recorder.TracesAfter(after)
            .Select(t => new { sequence = t.Sequence, breakpointId = t.BreakpointId, threadId = t.ThreadId, message = t.Message, time = t.Time })
            .ToList();
        var result = new Dictionary<string, object?>
        {
            ["count"] = entries.Count,
            ["lastSequence"] = recorder.LastTraceSequence,
            ["entries"] = entries,
            ["recorded"] = true,
        };
        if (clear) result["note"] = "clear applies only to the live adapter buffer; recorded lines are kept";
        return result;
    }

    // ------------------------------------------------------------ wait and step

    private async Task<object> WaitForStopToolAsync(JsonElement input, CancellationToken ct)
    {
        double timeoutSec = Args.Number(input, "timeoutSec") ?? 60;
        int? after = Args.Int(input, "afterStopSequence");

        var session = LiveOrNull();
        if (session == null) return RecordedWaitForStop(after, input);

        var (outcome, status) = await WaitForStopAsync(session, timeoutSec, after, ct).ConfigureAwait(false);
        switch (outcome)
        {
            case "session-ended":
                return RecordedWaitForStop(after, input);
            case "stopped":
            {
                var snapshot = await session.Client.SendRequestAsync("vb6/snapshot", new { maxFrames = Args.Int(input, "maxFrames") ?? 64 }, RequestTimeout, ct).ConfigureAwait(false);
                return new { outcome = "stopped", snapshot = ShapeSnapshot(snapshot, input) };
            }
            default:
            {
                // Not stopped (timeout, exit, rejection): the whole status explains why, including autoContinued.
                JsonElement? whole = status;
                try
                {
                    whole = await session.Client.SendRequestAsync("vb6/status", new { compact = false, breakpoints = "full" }, StatusTimeout, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DapException or TimeoutException) { }
                return new { outcome, status = whole };
            }
        }
    }

    /// <summary>
    /// Polls the compact status every 250 ms until a stop newer than <paramref name="after"/> (or the
    /// current stop when null), target exit, component rejection, a failed attach, cancellation or the
    /// deadline (clamped to 1..300 s).
    /// </summary>
    private static async Task<(string Outcome, JsonElement? Status)> WaitForStopAsync(
        DebugSession session, double timeoutSec, int? after, CancellationToken ct)
    {
        // NaN compares false with everything, so it would slip through Min/Max and never time out.
        double seconds = double.IsNaN(timeoutSec) ? 60 : Math.Min(Math.Max(timeoutSec, 1), 300);
        var clock = Stopwatch.StartNew();
        JsonElement? last = null;

        while (true)
        {
            if (ct.IsCancellationRequested) return ("cancelled", last);
            if (!session.IsAlive) return ("session-ended", last);

            try
            {
                var status = await session.Client.SendRequestAsync("vb6/status", new { compact = true, breakpoints = "summary" }, PollStatusTimeout, ct).ConfigureAwait(false);
                last = status;

                bool stopped = Json.IsTrue(status, "stopped");
                long stopSequence = Json.Long(status, "stopSequence") ?? 0;
                if (stopped && (after == null || stopSequence > after.Value))
                    return ("stopped", status);

                string? state = Json.String(status, "state");
                if (state is "target-exited" or "component-rejected")
                    return (state, status);
            }
            catch (OperationCanceledException) { return ("cancelled", last); }
            catch (DapException)
            {
                // Busy attaching or just ended: the next iteration re-checks IsAlive.
            }

            if (session.AttachError != null)
                return ("attach-failed", last ?? AttachingStatus(session));

            if (clock.Elapsed.TotalSeconds >= seconds)
                return ("timeout", last ?? (session.AttachPending ? AttachingStatus(session) : null));

            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return ("cancelled", last); }
        }
    }

    private async Task<object> StepAsync(JsonElement input, CancellationToken ct)
    {
        var session = RequireLive();
        var status = await session.Client.SendRequestAsync("vb6/status", new { compact = true }, StatusTimeout, ct).ConfigureAwait(false);
        if (!Json.IsTrue(status, "stopped"))
            throw new ToolException("the target is not stopped");

        string command = Args.Str(input, "kind") switch
        {
            "over" => "next",
            "into" => "stepIn",
            "out" => "stepOut",
            _ => throw new ToolException("kind must be 'over', 'into' or 'out'"),
        };

        long threadId = Json.Long(status, "stoppedThreadId") ?? 1;
        int afterSequence = (int)(Json.Long(status, "stopSequence") ?? 0);

        await session.Client.SendRequestAsync(command, new { threadId }, RequestTimeout, ct).ConfigureAwait(false);
        var (outcome, latest) = await WaitForStopAsync(session, 15, afterSequence, ct).ConfigureAwait(false);
        if (outcome == "stopped")
        {
            var snapshot = await session.Client.SendRequestAsync("vb6/snapshot", new { maxFrames = Args.Int(input, "maxFrames") ?? 64 }, RequestTimeout, ct).ConfigureAwait(false);
            return new { outcome = "stopped", snapshot = ShapeSnapshot(snapshot, input) };
        }
        return new { outcome, status = latest };
    }

    private object RecordedWaitForStop(int? after, JsonElement input)
    {
        var recorder = _latestRecorder;
        if (recorder == null)
            return new { outcome = "session-ended", recorded = false, note = $"{StopNote} and no recorded stops" };

        // Same meaning as the live path: without afterStopSequence the current (latest) stop counts.
        var stop = after == null ? recorder.LatestStop() : recorder.StopAfter(after.Value);
        if (stop != null)
            return new { outcome = "stopped", recorded = true, stop = PublicStop(stop), snapshot = stop.Snapshot is { } recordedSnapshot ? ShapeSnapshot(recordedSnapshot, input) : (object?)null };

        var last = recorder.LatestStop();
        return new
        {
            outcome = "session-ended",
            recorded = true,
            lastStop = last == null ? null : PublicStop(last),
            note = $"{StopNote}; no recorded stop after afterStopSequence",
        };
    }

    private static object PublicStop(RecordedStop stop)
        => new { stopSequence = stop.StopSequence, reason = stop.Reason, threadId = stop.ThreadId, time = stop.Time };

    // ----------------------------------------------------------------- helpers

    private DebugSession? LiveOrNull()
    {
        var s = _session;
        return s != null && s.IsAlive ? s : null;
    }

    private DebugSession RequireLive()
        => LiveOrNull() ?? throw new ToolException("no active vb6dbg debug session");
}
