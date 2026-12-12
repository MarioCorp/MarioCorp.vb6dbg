using System.Text.Json;
using Vb6Debugger.Core.Evaluation;
using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Pefile;
using Vb6Debugger.Core.Symbols;
using Vb6Debugger.Runtime.ComPlus;
using Vb6Debugger.Symbols;
using Vb6Debugger.Symbols.Dia;

namespace Vb6Debugger.Dap;

/// <summary>
/// The DAP debug adapter session for vb6dbg.
///
/// Speaks the Debug Adapter Protocol (Content-Length framing) over a pair of
/// streams (VS Code supplies stdin/stdout). Turns DAP requests into engine
/// operations. The highlight for COM+ is `attach`:
///   attach { "component": "Customer.dll", "timeoutSec": 60 }
/// identifies the *currently activating* dllhost.exe by scanning WOW64-aware
/// process metadata (see ComPlusProcessLocator), so the user never types a PID.
/// </summary>
public sealed class Vb6DebugAdapter
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly CancellationToken _ct;
    private readonly object _writeLock = new();

    private long _seq;
    private ComPlusProcess? _target;
    private string? _componentName;
    private Guid? _applicationId;
    private string? _symbolSearchPath;

    /// <summary>
    /// "bounds" prints arrays as type and bounds only (nothing from the target's data); "values" (the default
    /// for a person at the editor) also lists the first elements. Read from the attach/launch arguments.
    /// </summary>
    private static void ApplyArrayPreview(JsonElement? args)
        => Vb6ArrayInfo.ShowValuesInPreview = !string.Equals(ReadArg(args, "arrayPreview"), "bounds", StringComparison.OrdinalIgnoreCase);

    // Opt-in safety net: a stop still frozen after this many seconds is continued (see ArmAutoContinue).
    private int? _maxStopSeconds;
    private readonly List<object> _autoContinued = new();

    private void ApplySessionOptions(JsonElement? args)
    {
        ApplyArrayPreview(args);
        _maxStopSeconds = int.TryParse(ReadArg(args, "maxStopSeconds"), out int limit) && limit > 0 ? Math.Min(limit, 3600) : null;
    }

    /// <summary>
    /// After <c>maxStopSeconds</c> the stop that is still frozen (same stop sequence) is continued and recorded in
    /// <c>autoContinued</c>. It lives in the adapter, so every client gets it: VS Code F5, the Copilot tools and MCP.
    /// A stopped COM+ process blocks every caller, so a forgotten stop makes them time out.
    /// </summary>
    private void ArmAutoContinue(int stopSequence)
    {
        if (_maxStopSeconds is not { } limit) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(limit)).ConfigureAwait(false);
                if (_stopped == null || Volatile.Read(ref _stopSequence) != stopSequence || _engine == null) return;

                double age = StopAgeSeconds() ?? limit;
                uint threadId = _stopped?.ThreadId ?? 1;
                _engine.Resume();
                _stopped = null;
                InvalidateStopCaches();
                lock (_autoContinued)
                    _autoContinued.Add(new { stopSequence, afterSeconds = Math.Round(age, 1), limit, time = DateTimeOffset.UtcNow });
                Journal($"auto-continued stop {stopSequence} after {age:0.#}s (maxStopSeconds {limit})");
                SendOutput("info", $"stop {stopSequence} continued automatically after {limit}s (maxStopSeconds)");
                SendEvent(Dap.Continued, new { threadId = (int)threadId, allThreadsContinued = true });
            }
            catch (Exception ex)
            {
                Journal($"auto-continue failed: {ex.Message}");
            }
        });
    }
    private readonly Dictionary<string, string> _sourceFileMap = new(StringComparer.OrdinalIgnoreCase);
    private Vb6DebugEngine? _engine;
    private (uint ThreadId, IntPtr Pc, string? BreakpointId)? _stopped;

    // A breakpoint whose condition could not be evaluated stops anyway (fail-open). The engine reports the
    // error just before the stop; it belongs to that one stop and is cleared by the next.
    private DateTime _stopTimeUtc;
    private string? _pendingConditionError;
    private string? _stopConditionError;
    private int _stopSequence;
    private static readonly bool Verbose = Environment.GetEnvironmentVariable("VB6DBG_VERBOSE") == "1";
    private Task? _activationTask;
    private readonly Dictionary<int, StackFrame> _stackFrames = new();
    private readonly Dictionary<int, IReadOnlyList<object>> _variablesByReference = new();
    private int _nextFrameId = 1000;

    /// <summary>Ordered (frameId, model) pairs captured for the CURRENT stop.
    /// Built once and shared by DAP stackTrace and vb6/stack so interleaved
    /// stack requests keep the same frame ids and variablesReferences; cleared
    /// only on a new stop, on resume, or on teardown.</summary>
    private readonly List<(int FrameId, StackFrame Frame)> _stopStack = new();
    private int _stopStackLevels;

    /// <summary>Scope references (Arguments/Locals/Me) allocated for each frame
    /// of the CURRENT stop. Allocated once per frame so repeated scopes calls
    /// return the same references; cleared with the stop caches.</summary>
    private readonly Dictionary<int, (int Arguments, int Locals, int Me)> _scopeRefsByFrame = new();
    private readonly Dictionary<IntPtr, int> _objectRefCache = new();
    private int _nextVariablesReference = 10_000;

    private int NextVariablesReference() => _nextVariablesReference++;

    private sealed record SourceBpSpec(int Line, string? Condition, string? FunctionName, string? HitCondition, string? LogMessage);
    private sealed record FunctionBpSpec(string Name, string? Condition, string? HitCondition, string? LogMessage);

    private readonly Dictionary<string, List<SourceBpSpec>> _breakpointsByFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FunctionBpSpec> _functionBreakpoints = new();
    private sealed record TraceEntry(int Sequence, string BreakpointId, uint ThreadId, string Message, string Time);
    private readonly List<TraceEntry> _traceLog = new();
    private int _traceSequence;
    private readonly List<string> _journal = new();
    private string? _selectedPdbPath;
    private string? _selectedProviderDll;
    private string? _sourceResolvedPdbPath;
    private string? _sourceResolvedComponentDllPath;
    private string? _sourceResolutionDiagnostic;
    private int _timeoutSec;
    private string? _applicationName;
    private bool _activationStarted;
    private readonly string? _journalPath;
    private bool _sessionInitialized;

    // ---- Diagnostics (VB6DBG_TRACE_FILE) -------------------------------------------------
    // A live, flushed-per-line, timestamped trace that survives a hang (the --journal archive is
    // only written at a few points). Off unless the environment variable names a file.
    private static readonly string? TraceFilePath = Environment.GetEnvironmentVariable("VB6DBG_TRACE_FILE");
    private readonly object _traceGate = new();
    private StreamWriter? _traceWriter;
    private volatile string? _currentRequest;
    private long _currentRequestStartTick;
    private Timer? _watchdog;

    /// <summary>Serializes writes of the --journal archive. Deliberately NOT the protocol write lock:
    /// a slow disk (security software) must never block DAP responses or the engine thread.</summary>
    private readonly object _archiveGate = new();
    private int _archiveQueued;

    /// <summary>Stable DAP breakpoint ids, allocated by the adapter the first time a breakpoint is
    /// requested (before the engine knows it) and reused in later "changed" events. The engine's own
    /// ids (bp1, bp2) appear only after resolution, so VS Code could not match the two.</summary>
    private readonly Dictionary<string, int> _dapBreakpointIds = new(StringComparer.OrdinalIgnoreCase);
    private int _nextDapBreakpointId;
    private ulong _announcedComponentBase;

    /// <summary>The PID the activation watcher binds to for THIS activation
    /// (set only when the selected surrogate was created under its watch).</summary>
    private uint? _ownedSurrogatePid;

    /// <summary>Per-breakpoint observable-state signature; suppresses duplicate
    /// DAP breakpoint events produced by repeated module polling.</summary>
    private readonly Dictionary<string, string> _lastBreakpointSignatures = new();

    public Vb6DebugAdapter(Stream input, Stream output, CancellationToken ct, string? journalPath = null)
    {
        _input = input;
        _output = output;
        _ct = ct;
        _journalPath = journalPath;
    }

    public void InitializeSession()
    {
        if (_sessionInitialized) return;
        _sessionInitialized = true;

        SendOutput("console", "=============================================================\n" +
            " VB6 COM+ Debugger (vb6dbg) - Core Engine Initialized\n" +
            " Copyright (C) 2026 Marios Michailidis.\n" +
            " Licensed under GNU AGPLv3 (see LICENSE; third-party\n" +
            " components in THIRD-PARTY-NOTICES).\n" +
            "=============================================================\n" +
            " AGPLv3 applies to vb6dbg itself. It does not require you\n" +
            " to disclose the VB6 COM+ components, host application, or\n" +
            " browser/web code that vb6dbg debugs. Modified versions of\n" +
            " vb6dbg made available as a network service must offer their\n" +
            " Corresponding Source to users (AGPL section 13).\n" +
            " For a Commercial Waiver/License, contact:\n" +
            " ma.michailidis@gmail.com\n" +
            "=============================================================");
    }

    /// <summary>A handler that has run this long is treated as stuck: new inspection requests are refused
    /// immediately instead of queueing behind it, and the client is told how to recover.</summary>
    private const double StuckRequestSeconds = 20;

    /// <summary>How long a control request (detach, terminate, status) may take before it is reported failed.</summary>
    private static readonly TimeSpan ControlRequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Requests that must stay answerable even when another handler is stuck. Detach is the important one:
    /// a stopped COM+ process is frozen, so being unable to detach means a frozen application.
    /// </summary>
    private static bool IsControlRequest(string command) =>
        command is Dap.Disconnect or Dap.Vb6Stop or Dap.Vb6Terminate or "terminate" or Dap.Vb6Status;

    public async Task RunAsync()
    {
        if (!string.IsNullOrWhiteSpace(TraceFilePath))
        {
            Trace("adapter started");
            _watchdog = new Timer(_ => WatchdogTick(), null, 5000, 5000);
        }

        // Ordinary requests run one at a time, in arrival order (DAP clients depend on that). Control
        // requests do not wait in that queue.
        var queue = System.Threading.Channels.Channel.CreateUnbounded<(string Command, JsonElement? Args, long Seq)>();
        var worker = Task.Run(async () =>
        {
            await foreach (var item in queue.Reader.ReadAllAsync().ConfigureAwait(false))
                await ProcessRequestAsync(item.Command, item.Args, item.Seq, control: false).ConfigureAwait(false);
        });

        while (!_ct.IsCancellationRequested)
        {
            string? raw;
            try { raw = DapFraming.ReadMessage(_input); }
            catch (Exception ex)
            {
                SendErrorEvent(ex.Message);
                break;
            }

            if (raw == null) break; // client closed the stream

            DapMessage? msg = null;
            try
            {
                msg = JsonSerializer.Deserialize<DapMessage>(raw)!;
                if (msg.type == "request")
                {
                    if (msg.command == null) continue;
                    // A request without "arguments" must reach handlers as null, never as an
                    // undefined JsonElement (any TryGetProperty on that throws).
                    JsonElement? arguments = msg.arguments is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } given
                        ? given
                        : null;
                    long seq = msg.seq ?? 0;
                    string command = msg.command;

                    if (IsControlRequest(command))
                    {
                        var control = Task.Run(() => ProcessRequestAsync(command, arguments, seq, control: true));
                        try { await control.WaitAsync(ControlRequestTimeout).ConfigureAwait(false); }
                        catch (TimeoutException)
                        {
                            Trace($"control request '{command}' did not finish within {ControlRequestTimeout.TotalSeconds:0}s");
                            SendResponse(seq, command, new { }, success: false,
                                message: $"'{command}' did not finish within {ControlRequestTimeout.TotalSeconds:0}s. " +
                                         "If this was a detach, end the adapter process: Windows then detaches the target and restores it.");
                        }
                    }
                    else if (_currentRequest is { } running &&
                             (Environment.TickCount64 - Interlocked.Read(ref _currentRequestStartTick)) / 1000.0 >= StuckRequestSeconds)
                    {
                        double age = (Environment.TickCount64 - Interlocked.Read(ref _currentRequestStartTick)) / 1000.0;
                        Trace($"refusing '{command}': '{running}' has been running for {age:0}s");
                        SendResponse(seq, command, new { }, success: false,
                            message: $"the adapter is busy: '{running}' has been running for {age:0}s. " +
                                     "Send vb6/stop to detach; the target process is not modified by this refusal.");
                    }
                    else
                    {
                        queue.Writer.TryWrite((command, arguments, seq));
                    }
                }
                // responses and events from the client are ignored by a server adapter
            }
            catch (Exception ex)
            {
                SendErrorEvent($"adapter error: {ex.GetType().Name}: {ex.Message}");
                Journal($"adapter-error {msg?.command} {ex}");
                // Always answer the failed request, otherwise the client waits for it forever.
                if (msg is { type: "request", command: not null })
                    SendResponse(msg.seq ?? 0, msg.command, new { }, success: false, message: $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        // Let queued requests finish, but never let a stuck handler keep the adapter (and a debuggee) alive.
        queue.Writer.Complete();
        await Task.WhenAny(worker, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        if (!worker.IsCompleted) Trace("a request handler is still running at shutdown; abandoning it");

        SendEvent(Dap.Terminated, null, forced: true);
        Trace("adapter loop ended");
        _watchdog?.Dispose();
    }

    private async Task ProcessRequestAsync(string command, JsonElement? args, long seq, bool control)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        if (!control)
        {
            _currentRequest = command;
            Interlocked.Exchange(ref _currentRequestStartTick, Environment.TickCount64);
        }
        Trace($"req> {command} seq={seq}{(control ? " (control)" : "")}");
        try
        {
            await HandleRequestAsync(command, args, seq).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SendErrorEvent($"adapter error: {ex.GetType().Name}: {ex.Message}");
            Journal($"adapter-error {command} {ex}");
            // Always answer the failed request, otherwise the client waits for it forever.
            SendResponse(seq, command, new { }, success: false, message: $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (!control) _currentRequest = null;
            Trace($"req< {command} seq={seq} {timer.ElapsedMilliseconds}ms");
        }
    }

    private async Task HandleRequestAsync(string command, JsonElement? args, long seq)
    {
        switch (command)
        {
            case Dap.Initialize:
                InitializeSession();
                SendResponse(seq, command, new
                {
                    supportsConfigurationDoneRequest = true,
                    supportsTerminateRequest = true,
                    supportsFunctionBreakpoints = true,
                    supportsConditionalBreakpoints = true,
                    supportsHitConditionalBreakpoints = true,
                    supportsLogPoints = true,
                    supportsSetVariable = false,
                    supportsEvaluateForHovers = true,
                    exceptionBreakpointFilters = Array.Empty<object>(),
                });
                break;

            case Dap.Launch:
                await LaunchAsync(seq, args).ConfigureAwait(false);
                break;

            case Dap.Attach:
                await AttachAsync(seq, args).ConfigureAwait(false);
                break;

            case Dap.ConfigurationDone:
                InstallBreakpoints();
                SendResponse(seq, command, new { });
                break;

            case Dap.SetBreakPoints when args is { } a:
                SetBreakPoints(seq, a);
                break;

            case Dap.SetFunctionBreakpoints when args is { } a:
                SetFunctionBreakpoints(seq, a);
                break;

            case Dap.SetExceptionBreakpoints:
                // No exception filters are advertised yet; acknowledge so clients never see a failure.
                SendResponse(seq, command, new { breakpoints = Array.Empty<object>() });
                break;

            case Dap.Vb6Doctor:
            {
                var report = RunDoctor(args);
                SendResponse(seq, command, new { version = Vb6Debugger.Core.ProductVersion.Current, verdict = report.Verdict, checks = report.Checks.Select(c => new { name = c.Name, status = c.Status, detail = c.Detail }), nextAction = report.NextAction });
                break;
            }

            case Dap.Vb6Traces:
            {
                int after = args is { } traceArgs ? ReadIntArg(traceArgs, "afterSequence") : 0;
                bool clear = args is { } clearArgs && clearArgs.TryGetProperty("clear", out var clearValue) && clearValue.ValueKind == JsonValueKind.True;
                object[] entries;
                lock (_traceLog)
                {
                    entries = _traceLog.Where(e => e.Sequence > after)
                        .Select(e => (object)new { sequence = e.Sequence, breakpointId = e.BreakpointId, threadId = e.ThreadId, message = e.Message, time = e.Time })
                        .ToArray();
                    if (clear) _traceLog.Clear();
                }
                SendResponse(seq, command, new { count = entries.Length, lastSequence = _traceSequence, entries });
                break;
            }

            case Dap.Threads:
            {
                var threads = new List<object> { new { id = 1, name = "main" } };
                if (_stopped is { } s)
                    threads[0] = new { id = (int)s.ThreadId, name = $"thread {s.ThreadId}" };
                SendResponse(seq, command, new { threads });
                break;
            }

            case Dap.StackTrace:
            {
                int levels = args is { } stackArgs ? ReadIntArg(stackArgs, "levels") : 0;
                var frames = BuildStackFrames(levels);
                SendResponse(seq, command, new { stackFrames = frames, totalFrames = frames.Count });
                break;
            }

            case Dap.Scopes when args is { } scopeArgs:
            {
                int frameId = ReadIntArg(scopeArgs, "frameId");
                var (scopes, error) = BuildScopes(frameId);
                if (error != null)
                {
                    SendResponse(seq, command, new { scopes = Array.Empty<object>() }, success: false, message: error);
                    break;
                }
                SendResponse(seq, command, new { scopes });
                break;
            }

            case Dap.Variables when args is { } variableArgs:
            {
                int variablesReference = ReadIntArg(variableArgs, "variablesReference");
                _variablesByReference.TryGetValue(variablesReference, out var variables);
                SendResponse(seq, command, new { variables = variables ?? Array.Empty<object>() });
                break;
            }

            case Dap.Evaluate when args is { } evaluateArgs:
            {
                int frameId = ReadIntArg(evaluateArgs, "frameId");
                string expression = ReadArg(evaluateArgs, "expression") ?? string.Empty;
                if (!_stackFrames.TryGetValue(frameId, out var frame))
                {
                    SendResponse(seq, command, new { }, success: false, message: "frame is no longer available");
                    break;
                }

                var result = new ExpressionEvaluator().Evaluate(expression, frame);
                if (!result.Success || result.Value == null)
                {
                    SendResponse(seq, command, new { }, success: false, message: result.Error);
                    break;
                }

                SendResponse(seq, command, new
                {
                    result = result.Value.DisplayValue,
                    type = result.Value.TypeName,
                    variablesReference = ExpandableReferenceFor(expression, frame),
                });
                break;
            }

            case Dap.ContinueValue:
                uint continuedThreadId = _stopped?.ThreadId ?? 1;
                _engine?.Resume();
                _stopped = null;
                InvalidateStopCaches();
                SendEvent(Dap.Continued, new { threadId = (int)continuedThreadId, allThreadsContinued = true });
                SendResponse(seq, command, new { allThreadsContinued = true, stopSequence = Volatile.Read(ref _stopSequence) });
                break;

            case Dap.Next or Dap.StepIn or Dap.StepOut:
                // A stop outside the debugged component (for example in the caller, after the procedure returned) has no source
                // line to step from; stepping would single-step through system code and never return. Say so at once.
                if (_engine != null && _stopped is { } stoppedHere && !_engine.IsInComponentImage(stoppedHere.Pc))
                {
                    SendResponse(seq, command, new { }, success: false,
                        message: $"cannot step: the target is stopped at 0x{stoppedHere.Pc.ToInt64():X}, outside the debugged component, so there is no source line to step from. Use Continue.");
                    break;
                }
                uint steppedThreadId = _stopped?.ThreadId ?? 1;
                var stepMode = command switch
                {
                    Dap.Next => StepMode.Over,
                    Dap.StepIn => StepMode.Into,
                    Dap.StepOut => StepMode.Out,
                    _ => StepMode.Instruction,
                };
                _engine?.Step(stepMode);
                _stopped = null;
                InvalidateStopCaches();
                SendEvent(Dap.Continued, new { threadId = (int)steppedThreadId, allThreadsContinued = true });
                SendResponse(seq, command, new { allThreadsContinued = true });
                break;

            case Dap.Pause:
                if (_engine?.Pause() == true)
                    SendResponse(seq, command, new { });
                else
                    SendResponse(seq, command, new { }, success: false, message: "no active running VB6 debug engine");
                break;

            case Dap.Vb6Status:
                SendResponse(seq, command, BuildStatus(
                    compact: args is { } statusArgs && statusArgs.TryGetProperty("compact", out var compactValue) && compactValue.ValueKind == JsonValueKind.True,
                    summaryBreakpoints: args is { } listArgs && listArgs.TryGetProperty("breakpoints", out var listMode) &&
                                        listMode.ValueKind == JsonValueKind.String && listMode.GetString() == "summary"));
                break;

            case Dap.Vb6ReadMemory when args is { } memoryArgs:
            {
                string? addressText = ReadArg(memoryArgs, "address");
                int length = ReadIntArg(memoryArgs, "length");
                if (_stopped == null || _engine == null || string.IsNullOrWhiteSpace(addressText) ||
                    !long.TryParse(addressText.Replace("0x", "", StringComparison.OrdinalIgnoreCase),
                        System.Globalization.NumberStyles.HexNumber, null, out long memoryAddress))
                {
                    SendResponse(seq, command, new { }, success: false, message: "requires a stopped target and a hex 'address'");
                    break;
                }

                var bytes = _engine.ReadTargetMemory(new IntPtr(memoryAddress), length > 0 ? length : 64);
                if (bytes == null)
                {
                    SendResponse(seq, command, new { }, success: false, message: $"memory at 0x{memoryAddress:X} is not readable");
                    break;
                }
                SendResponse(seq, command, new
                {
                    address = $"0x{memoryAddress:X}",
                    length = bytes.Length,
                    hex = Convert.ToHexString(bytes),
                });
                break;
            }

            case Dap.Vb6Snapshot:
            {
                if (_stopped is not { } snapshotStop)
                {
                    SendResponse(seq, command, new { state = SessionStateName(), stopped = false, status = BuildStatus(compact: true) });
                    break;
                }

                int maxFrames = args is { } snapshotArgs && ReadIntArg(snapshotArgs, "maxFrames") is > 0 and var requested ? requested : 64;
                Trace($"snapshot: building up to {maxFrames} frames");
                var snapshotFrames = BuildStackFrames(maxFrames);
                Trace($"snapshot: {snapshotFrames.Count} frames built");
                if (_stopStack.Count == 0)
                {
                    SendResponse(seq, command, new { state = SessionStateName(), stopped = true, threadId = snapshotStop.ThreadId, frames = snapshotFrames });
                    break;
                }

                var (topFrameId, topFrame) = _stopStack[0];
                var (_, snapshotScopeError) = BuildScopes(topFrameId);
                Trace("snapshot: scopes built");
                var refs = _scopeRefsByFrame[topFrameId];
                object? Variables(int reference) => _variablesByReference.TryGetValue(reference, out var found) ? found : null;
                SendResponse(seq, command, new
                {
                    state = SessionStateName(),
                    stopped = true,
                    threadId = snapshotStop.ThreadId,
                    instructionPointer = $"0x{snapshotStop.Pc.ToInt64():X}",
                    frames = snapshotFrames,
                    topFrameId,
                    entryBreak = topFrame.IsEntryBreak,
                    conditionError = _stopConditionError,
                    stopSequence = Volatile.Read(ref _stopSequence),
                    stopAgeSeconds = StopAgeSeconds(),
                    unavailableReason = topFrame.UnavailableReason ?? snapshotScopeError,
                    meType = topFrame.MeObject?.TypeName,
                    meVariablesReference = refs.Me,
                    meLayoutWarning = topFrame.MeObject?.LayoutWarning,
                    me = Variables(refs.Me),
                    arguments = Variables(refs.Arguments),
                    locals = Variables(refs.Locals),
                    moduleVariables = _moduleRefByFrame.TryGetValue(topFrameId, out int moduleRef) ? Variables(moduleRef) : null,
                    buildWarning = OptimizationWarning(topFrame),
                });
                break;
            }

            case Dap.Vb6Stack:
            {
                var frames = BuildStackFrames(0);
                SendResponse(seq, command, new
                {
                    state = SessionStateName(),
                    stopped = _stopped != null,
                    threadId = _stopped?.ThreadId,
                    instructionPointer = _stopped is { } value ? $"0x{value.Pc.ToInt64():X}" : null,
                    frames,
                });
                break;
            }

            case Dap.Vb6Scopes when args is { } scopeArgs:
            {
                int frameId = ReadIntArg(scopeArgs, "frameId");
                var (scopes, scopeError) = BuildScopes(frameId);
                if (scopeError != null)
                {
                    SendResponse(seq, command, new { }, success: false, message: scopeError);
                    break;
                }
                SendResponse(seq, command, new { frameId, scopes });
                break;
            }

            case Dap.Vb6Variables when args is { } variableArgs:
            {
                int variablesReference = ReadIntArg(variableArgs, "variablesReference");
                if (!_variablesByReference.TryGetValue(variablesReference, out var variables))
                {
                    SendResponse(seq, command, new { }, success: false,
                        message: $"variablesReference {variablesReference} is not available; re-request vb6/scopes for the current frames");
                    break;
                }
                SendResponse(seq, command, new { variablesReference, count = variables.Count, variables });
                break;
            }

            case Dap.Vb6Evaluate when args is { } evaluateArgs:
            {
                int frameId = ReadIntArg(evaluateArgs, "frameId");
                string expression = ReadArg(evaluateArgs, "expression") ?? string.Empty;
                if (!_stackFrames.TryGetValue(frameId, out var frame))
                {
                    SendResponse(seq, command, new { }, success: false,
                        message: $"frame {frameId} is not available; re-request vb6/stack");
                    break;
                }

                var result = new ExpressionEvaluator().Evaluate(expression, frame);
                if (!result.Success || result.Value == null)
                {
                    SendResponse(seq, command, new { expression, frameId, success = false },
                        success: false, message: result.Error);
                    break;
                }

                SendResponse(seq, command, new
                {
                    expression,
                    frameId,
                    success = true,
                    result = result.Value.DisplayValue,
                    type = result.Value.TypeName,
                    variablesReference = ExpandableReferenceFor(expression, frame),
                });
                break;
            }

            case Dap.SetAddressBreakpoints when args is { } a:
                SetAddressBreakpoints(seq, a);
                break;

            case Dap.Vb6Continue:
                if (_engine == null)
                {
                    SendResponse(seq, command, new { }, success: false, message: "no active VB6 debug engine");
                    break;
                }
                _engine.Resume();
                _stopped = null;
                InvalidateStopCaches();
                SendEvent(Dap.Continued, new { threadId = 1, allThreadsContinued = true });
                SendResponse(seq, command, new { allThreadsContinued = true, stopSequence = Volatile.Read(ref _stopSequence) });
                break;

            case Dap.Vb6Stop:
                StopEngine();
                SendResponse(seq, command, new { });
                SendEvent(Dap.Exited, new { exitCode = 0 });
                SendEvent(Dap.Terminated, null);
                break;

            case Dap.Disconnect:
                // Explicit detach: leave the COM+ surrogate running and usable.
                DetachOrTerminate(terminate: false);
                SendResponse(seq, command, new { detach = true });
                break;

            case Dap.Vb6Terminate or "terminate":
                // Explicit terminate: unlike detach, the surrogate is killed so the
                // COM+ app recycles it. Always logged/distinguished in vb6/status.
                DetachOrTerminate(terminate: true);
                SendResponse(seq, command, new { terminate = true });
                break;

            default:
                SendResponse(seq, command, new { }, success: false, message: $"unsupported command '{command}'");
                break;
        }
    }

    private Task LaunchAsync(long seq, JsonElement? args)
    {
        // Raw-program launch (controlled target / DAP harness): spawn any executable
        // under the debugger via DEBUG_PROCESS. The engine's launch flow is the only
        // reliable event-delivery path for a WOW64 x86 target on this box (see the
        // engine comments), and it exercises the identical breakpoint pipeline a COM+
        // surrogate would.
        string? program = ReadArg(args, "program");
        if (!string.IsNullOrWhiteSpace(program))
            return LaunchProgramAsync(seq, program, args);

        string? component = ReadArg(args, "component") ?? ReadComponentFromAttach(args);
        if (string.IsNullOrWhiteSpace(component))
        {
            SendResponse(seq, Dap.Launch, new { }, success: false,
                message: "launch requires a \"component\" (e.g. \"Customer.dll\") or a raw \"program\" path.");
            return Task.CompletedTask;
        }

        _componentName = Path.GetFileName(component);
        _symbolSearchPath = ReadArg(args, "symbolSearchPath");
        ApplySessionOptions(args);
        ReadSourceFileMap(args);

        Guid? applicationId = ParseGuid(ReadArg(args, "applicationId") ?? ReadArg(args, "comPlusApplicationId"));
        string? applicationName = ReadArg(args, "comPlusApplication") ?? ReadArg(args, "application");
        if (applicationId == null && !string.IsNullOrWhiteSpace(applicationName))
            applicationId = new ComPlusApplicationCatalog().FindApplicationId(applicationName);

        if (applicationId == null)
        {
            SendResponse(seq, Dap.Launch, new { }, success: false,
                message: "launch requires a COM+ application name or applicationId.");
            return Task.CompletedTask;
        }

        _applicationId = applicationId;
        string dllHost = ResolveDllHostPath();

        // VB6-only gate, fail-closed, BEFORE the surrogate is started. COM+ launch always
        // requires an explicit component (source-driven selection is attach-only), so the
        // image must be resolvable and provably VB6 here. Previously an unresolvable path
        // only warned and let the engine re-check at load time, after dllhost was running.
        if (string.IsNullOrWhiteSpace(_componentName))
        {
            SendResponse(seq, Dap.Launch, new { }, success: false,
                message: "COM+ launch requires an explicit \"component\" (e.g. \"Customer.dll\"). " +
                         "Source-driven component selection is supported for attach only.");
            return Task.CompletedTask;
        }

        string? componentDllPath = ResolveComponentDllPath(_componentName, applicationName);
        if (componentDllPath is null)
        {
            SendResponse(seq, Dap.Launch, new { }, success: false,
                message: $"could not resolve a local image path for '{_componentName}'. Add its directory to " +
                         "\"symbolSearchPath\" or register the component so the VB6-only gate can validate it before launch.");
            return Task.CompletedTask;
        }

        if (!Vb6ModuleVerifier.IsVb6Component(componentDllPath, out string? launchVb6Reason))
        {
            UpdateSessionState(SessionState.ComponentRejected);
            SendResponse(seq, Dap.Launch, new { }, success: false,
                message: $"refusing to launch: '{_componentName}' is not a VB6 component ({launchVb6Reason}). " +
                         "This debugger supports VB6 COM+ components only.");
            return Task.CompletedTask;
        }

        SendOutput("info", $"selected component image: {componentDllPath} (VB6 gate: passed)");
        SendOutput("info", $"launching COM+ surrogate under debugger: {dllHost} /ProcessID:{applicationId:B}");

        var engine = CreateEngine();
        engine.SetComponent(_componentName, componentDllPath);
        _engine = engine;
        ApplyPendingBreakpoints(engine);
        InstallBreakpoints();

        SendEvent(Dap.Initialized, null);
        SendResponse(seq, Dap.Launch, new { });
        SendEvent(Dap.Thread, new { threadId = 1, reason = "started" });

        _ = Task.Run(async () =>
        {
            try
            {
                await engine.LaunchAndRunAsync(
                    dllHost,
                    $"/ProcessID:{applicationId:B}",
                    _ct,
                    modulePollInterval: TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            }
            catch (Exception ex) { SendOutput("stderr", $"debug launch failed: {ex.Message}"); }
        });

        return Task.CompletedTask;
    }

    private Task LaunchProgramAsync(long seq, string program, JsonElement? args)
    {
        string arguments = ReadArg(args, "args") ?? ReadArg(args, "arguments") ?? string.Empty;
        _componentName = Path.GetFileName(program);
        _symbolSearchPath = ReadArg(args, "symbolSearchPath");
        ApplySessionOptions(args);
        ReadSourceFileMap(args);

        SendOutput("info", $"launching raw target under debugger: {program} {arguments}");

        var engine = CreateEngine();
        _engine = engine;
        ApplyPendingBreakpoints(engine);
        InstallBreakpoints();

        SendEvent(Dap.Initialized, null);
        SendResponse(seq, Dap.Launch, new { });
        SendEvent(Dap.Thread, new { threadId = 1, reason = "started" });

        _ = Task.Run(async () =>
        {
            try
            {
                await engine.LaunchAndRunAsync(
                    program, arguments, _ct,
                    modulePollInterval: TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
            }
            catch (Exception ex) { SendOutput("stderr", $"debug launch failed: {ex.Message}"); }
        });

        return Task.CompletedTask;
    }

    private async Task AttachAsync(long seq, JsonElement? args)
    {
        string? component = ReadArg(args, "component") ?? ReadComponentFromAttach(args);
        _timeoutSec = int.TryParse(ReadArg(args, "timeoutSec"), out var t) ? t : 60;
        _symbolSearchPath = ReadArg(args, "symbolSearchPath");
        ApplySessionOptions(args);
        ReadSourceFileMap(args);

        if (!string.IsNullOrWhiteSpace(component))
            _componentName = Path.GetFileName(component);

        uint explicitPid = args is { } attachArgs && attachArgs.TryGetProperty("pid", out var pidElement)
            && pidElement.TryGetUInt32(out var pidValue) ? pidValue : 0;

        Guid? applicationId = ParseGuid(ReadArg(args, "applicationId") ?? ReadArg(args, "comPlusApplicationId"));
        _applicationName = ReadArg(args, "comPlusApplication") ?? ReadArg(args, "application");
        if (applicationId == null && !string.IsNullOrWhiteSpace(_applicationName))
            applicationId = new ComPlusApplicationCatalog().FindApplicationId(_applicationName);

        if (explicitPid != 0)
        {
            // Explicit-PID attach is kept for diagnostics/post-mortems, but when a
            // component or AppID was also requested the PID must actually host it;
            // a mismatch is rejected instead of attaching blind.
            _componentName ??= "pid-attached";
            if (!ValidateExplicitPid(explicitPid, applicationId, _componentName))
            {
                SendResponse(seq, Dap.Attach, new { pid = (long)explicitPid }, success: false,
                    message: $"pid {explicitPid} rejected — it does not host the requested component/AppID (see console diagnostics).");
                return;
            }
            SendOutput("info", $"attaching directly to pid {explicitPid} ({_componentName})");
            StartEngine(explicitPid, _componentName);
            SendEvent(Dap.Initialized, null);
            SendResponse(seq, Dap.Attach, new { });
            return;
        }

        if (_componentName == null)
        {
            // Source-driven attach: no "component" in launch.json. The component is
            // inferred from the first source breakpoint; comPlusApplication / applicationId
            // is optional (when omitted, the catalog is searched across all COM+ applications).
            _applicationId = applicationId;
            SendOutput("info",
                _applicationId != null
                    ? $"waiting for a source breakpoint to select the COM+ component in application '{_applicationName ?? _applicationId.Value.ToString()}' ..."
                    : "waiting for a source breakpoint to infer the COM+ component and application ...");
            SendEvent(Dap.Initialized, null);
            SendResponse(seq, Dap.Attach, new { });
            UpdateSessionState(SessionState.WaitingForSourceTarget);
            TryResolveComponentFromSource();   // resolves from breakpoints already buffered before attach
            return;
        }

        if (applicationId == null)
        {
            var matches = new ComPlusApplicationCatalog().FindAllComponentRegistrations(_componentName);
            if (matches.Count == 1)
            {
                applicationId = matches[0].ApplicationId;
                _applicationName ??= matches[0].ApplicationName;
                _sourceResolvedComponentDllPath ??= matches[0].DllPath;
                SendOutput("info",
                    $"vb6: discovered COM+ application '{_applicationName}' ({applicationId}) for component '{_componentName}'.");
            }
            else if (matches.Count > 1)
            {
                string names = string.Join(", ", matches.Select(m => $"{m.ApplicationName} ({m.ApplicationId})"));
                SendResponse(seq, Dap.Attach, new { }, success: false,
                    message: $"ambiguous COM+ registration for '{_componentName}': found in {matches.Count} applications ({names}). Specify \"comPlusApplication\" or \"applicationId\".");
                return;
            }
        }

        if (applicationId != null)
        {
            _applicationId = applicationId;
            SendOutput("info", $"waiting for COM+ application '{_applicationName ?? applicationId.Value.ToString()}' activation ...");
            SendEvent(Dap.Initialized, null);
            SendResponse(seq, Dap.Attach, new { });
            _activationStarted = true;
            _activationTask = Task.Run(() => WatchForActivationAsync(applicationId.Value, _timeoutSec), _ct);
            return;
        }

        SendOutput("info", $"locating already-loaded COM+ host for '{_componentName}' ...");

        var resolver = new ComPlusTargetResolver();
        ComPlusTarget? target = _timeoutSec <= 0
            ? resolver.Resolve(component!)
            : await resolver.ResolveWithRetryAsync(component!, TimeSpan.FromSeconds(_timeoutSec), _ct).ConfigureAwait(false);

        if (target == null)
        {
            SendResponse(seq, Dap.Attach, new { }, success: false,
                message: $"no live dllhost.exe has '{component}' loaded.\n" +
                         "COM+ surrogates get a random PID at activation time.\n" +
                         "Trigger a client call that activates the component, then retry " +
                         $"(currently waiting up to {_timeoutSec}s each attempt).");
            return;
        }

        AttachToTarget(target);

        SendEvent(Dap.Initialized, null);
        SendResponse(seq, Dap.Attach, new { });
    }

    /// <summary>
    /// Source-driven attach: infer the COM+ component from the first buffered
    /// source breakpoint, validate it is registered under the named application,
    /// then start the activation watch. Safe to re-run — it no-ops once the
    /// component has been resolved or the activation poll is already running.
    /// </summary>
    private void TryResolveComponentFromSource()
    {
        if (_componentName != null || _activationStarted)
            return;

        string? mappedPath = _breakpointsByFile.Keys.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(mappedPath))
            return; // no source breakpoint yet; SetBreakPoints will call back in

        var requestedLines = _breakpointsByFile[mappedPath];
        int? requestedLine = requestedLines.Count > 0 ? requestedLines[0].Line : null;

        var result = ResolveSourceTarget(mappedPath, requestedLine);
        if (!result.Resolved || result.Selected is not { } selected)
        {
            _sourceResolutionDiagnostic = result.Reason;
            SendOutput("stderr", $"vb6: source target resolution failed for '{mappedPath}': {result.Reason}");
            return;
        }

        string componentName = selected.ComponentName;
        var catalog = new ComPlusApplicationCatalog();
        if (_applicationId != null || !string.IsNullOrWhiteSpace(_applicationName))
        {
            var registration = catalog.FindComponentRegistration(
                _applicationName ?? _applicationId!.Value.ToString(), componentName);
            if (registration == null)
            {
                SendOutput("stderr",
                    $"vb6: component '{componentName}' selected from '{mappedPath}' is not registered in " +
                    $"COM+ application '{_applicationName ?? _applicationId!.Value.ToString()}'.");
                _sourceResolutionDiagnostic = $"component '{componentName}' is not registered in the selected COM+ application";
                return;
            }
            _applicationId ??= registration.ApplicationId;
            if (string.IsNullOrWhiteSpace(_applicationName))
                _applicationName = registration.ApplicationName;
        }
        else
        {
            var matches = catalog.FindAllComponentRegistrations(componentName);
            if (matches.Count == 0)
            {
                _sourceResolutionDiagnostic = $"component '{componentName}' is not registered in any COM+ application";
                SendOutput("stderr", $"vb6: {_sourceResolutionDiagnostic}.");
                return;
            }
            if (matches.Count > 1)
            {
                string names = string.Join(", ", matches.Select(m => $"{m.ApplicationName} ({m.ApplicationId})"));
                _sourceResolutionDiagnostic = $"ambiguous COM+ registration for '{componentName}': {matches.Count} applications match ({names})";
                SendOutput("stderr", $"vb6: {_sourceResolutionDiagnostic}; set \"comPlusApplication\" or \"applicationId\".");
                return;
            }
            _applicationId = matches[0].ApplicationId;
            _applicationName = matches[0].ApplicationName;
        }

        _componentName = componentName;
        _sourceResolutionDiagnostic = null;
        _sourceResolvedPdbPath = selected.PdbPath;
        _sourceResolvedComponentDllPath = selected.ComponentDllPath;
        SendOutput("info",
            $"vb6: source target resolved: component={componentName} dll={selected.ComponentDllPath} " +
            $"pdb={selected.PdbPath} match={selected.MatchTier} validated={selected.IdentityValidated}");

        // VB6-only gate (early, fail-closed): never watch/attach/patch a component
        // that is not a 32-bit VB6 image. The engine enforces the same rule again
        // at module-load time; this fails before a surrogate is even selected.
        if (!string.IsNullOrWhiteSpace(selected.ComponentDllPath) && File.Exists(selected.ComponentDllPath))
        {
            if (!Vb6ModuleVerifier.IsVb6Component(selected.ComponentDllPath, out string? vb6Reason))
            {
                _sourceResolutionDiagnostic = $"REJECT '{componentName}' (VB6-only): {vb6Reason}";
                SendOutput("stderr",
                    $"vb6: refusing to debug '{componentName}' from '{mappedPath}': {vb6Reason} — " +
                    "this debugger attaches only to VB6 COM+ components.");
                return;
            }
        }

        SendOutput("info", $"vb6: waiting for COM+ application '{_applicationName}' activation ...");

        _activationStarted = true;
        _activationTask = Task.Run(() => WatchForActivationAsync(_applicationId!.Value, _timeoutSec), _ct);
    }

    private SourceTargetResult ResolveSourceTarget(string sourcePath, int? requestedLine)
    {
        return Vb6Doctor.CreateResolver().Resolve(sourcePath, ScopedSymbolSearchPaths(), _sourceFileMap, requestedLine);
    }

    private DoctorReport RunDoctor(JsonElement? args)
    {
        Dictionary<string, string>? map = _sourceFileMap.Count > 0 ? new(_sourceFileMap, StringComparer.OrdinalIgnoreCase) : null;
        if (args is { } a && a.TryGetProperty("sourceFileMap", out var mapElement) && mapElement.ValueKind == JsonValueKind.Object)
        {
            map = new(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in mapElement.EnumerateObject())
                if (entry.Value.ValueKind == JsonValueKind.String) map[entry.Name] = entry.Value.GetString()!;
        }

        string? sourceFile = ReadArg(args, "sourceFile");
        int line = args is { } l ? ReadIntArg(l, "line") : 0;
        return Vb6Doctor.Run(new DoctorRequest(
            sourceFile,
            ReadArg(args, "component") ?? _componentName,
            ReadArg(args, "symbolSearchPath") ?? _symbolSearchPath,
            ReadArg(args, "comPlusApplication") ?? _applicationName,
            map,
            line > 0 ? line : null));
    }

    private IReadOnlyList<string> ScopedSymbolSearchPaths()
    {
        var paths = new List<string>();
        if (string.IsNullOrWhiteSpace(_symbolSearchPath)) return paths;
        foreach (string entry in _symbolSearchPath.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { paths.Add(Path.GetFullPath(entry.Trim())); }
            catch { /* keep as-is */ }
        }
        return paths;
    }

    private async Task WatchForActivationAsync(Guid applicationId, int timeoutSec)
    {
        UpdateSessionState(SessionState.WaitingForActivation);
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1, timeoutSec));
        var locator = new ComPlusProcessLocator();
        var resolver = new ComPlusTargetResolver(locator);
        string appId = applicationId.ToString().ToUpperInvariant();

        // Snapshot the surrogates hosting this AppID BEFORE activation so the
        // watcher binds only to the PID that THIS activation creates — never a
        // stale pre-existing host left over from an earlier run.
        var preExisting = locator.GetRunningDllHosts()
            .Where(p => string.Equals(p.AppId, appId, StringComparison.Ordinal))
            .Select(p => p.ProcessId)
            .ToHashSet();

        while (!_ct.IsCancellationRequested && DateTime.UtcNow < deadline)
        {
            var hosts = locator.GetRunningDllHosts()
                .Where(p => string.Equals(p.AppId, appId, StringComparison.Ordinal))
                .ToList();

            ComPlusProcess? selected = ComPlusTargetResolver.PreferFreshHost(
                hosts, preExisting, _componentName!, requireComponentLoaded: false);
            if (selected != null)
            {
                bool isFresh = !preExisting.Contains(selected.ProcessId);
                bool hasComponent = selected.LoadedModules.Any(m =>
                    string.Equals(Path.GetFileName(m), _componentName, StringComparison.OrdinalIgnoreCase));
                // Do not attach inside the first 500 ms of a brand-new surrogate that has not
                // yet mapped the component: let the SCM surrogate startup handshake finish first.
                long ageMs = (DateTime.UtcNow.Ticks - selected.StartTimeUtcTicks) / TimeSpan.TicksPerMillisecond;
                if (isFresh && !hasComponent && ageMs >= 0 && ageMs < 500)
                {
                    try { await Task.Delay(50, _ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }

                _ownedSurrogatePid = selected.ProcessId;
                Journal($"activation-owned pid={selected.ProcessId} appid={appId} component={_componentName} fresh={isFresh}");
                SendOutput("info",
                    (isFresh ? "activation-owned surrogate pid " : "using pre-existing surrogate pid ") +
                    $"{selected.ProcessId} (appid={appId}, component={_componentName})");
                if (!ValidateComPlusHost(selected, applicationId))
                {
                    SendOutput("stderr", $"vb6: rejected host pid {selected.ProcessId} — see validation diagnostics; retrying.");
                    _ownedSurrogatePid = null;
                    try { await Task.Delay(250, _ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }
                AttachToTarget(new ComPlusTarget { Process = selected, ComponentDll = Path.GetFileName(_componentName!) });
                return;
            }

            try { await Task.Delay(25, _ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }

        if (!_ct.IsCancellationRequested)
        {
            _sourceResolutionDiagnostic = $"COM+ application {{{applicationId}}} did not activate within {timeoutSec}s";
            SendOutput("stderr", _sourceResolutionDiagnostic);
        }
    }

    private void AttachToTarget(ComPlusTarget target)
    {
        if (_engine != null || _componentName == null) return;

        _target = target.Process;
        _ownedSurrogatePid ??= target.Process.ProcessId;
        Journal($"attach-host pid={target.Process.ProcessId} appid={target.Process.AppId ?? "-"} " +
                $"wow64={target.Process.IsWow64} component={_componentName}");
        SendOutput("info", $"attaching to pid {target.Process.ProcessId} " +
                           $"({target.Process.ProcessName}, wow64={target.Process.IsWow64}) " +
                           $"appid={target.Process.AppId ?? "-"}");

        StartEngine(target.Process.ProcessId, _componentName);
        if (_engine != null)
            ApplyPendingBreakpoints(_engine);

        InstallBreakpoints();
        SendEvent(Dap.Thread, new { threadId = 1, reason = "started" });
    }

    /// <summary>
    /// Fail-closed host validation performed BEFORE any attach: the selected
    /// surrogate must run the requested COM+ AppID, be a 32-bit (WOW64) process
    /// (VB6 components are 32-bit), still be alive, and have the component loaded.
    /// A matching CodeView/PDB identity is required for source-driven attach; a
    /// mismatch is surfaced loudly (verified line numbers would be wrong) but does
    /// not block attach when the deployed PDB is legitimately absent.
    /// </summary>
    private bool ValidateComPlusHost(ComPlusProcess host, Guid applicationId)
    {
        string appId = applicationId.ToString().ToUpperInvariant();

        if (!string.Equals(host.AppId, appId, StringComparison.Ordinal))
        {
            Journal($"host-rejected pid={host.ProcessId} reason=appid-mismatch host={host.AppId ?? "<unknown>"} requested={appId}");
            SendOutput("stderr",
                $"vb6: host pid {host.ProcessId} runs COM+ application '{host.AppId ?? "<unknown>"}' but we requested '{appId}' — refusing to attach.");
            return false;
        }

        if (Environment.Is64BitOperatingSystem && !host.IsWow64)
        {
            Journal($"host-rejected pid={host.ProcessId} reason=not-wow64");
            SendOutput("stderr",
                $"vb6: host pid {host.ProcessId} is not a 32-bit (WOW64) surrogate; VB6 components are 32-bit — refusing to attach.");
            return false;
        }

        try
        {
            using var probe = System.Diagnostics.Process.GetProcessById((int)host.ProcessId);
            if (probe.HasExited)
                throw new System.ComponentModel.Win32Exception(0, "process exited");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                     or ArgumentException or InvalidOperationException)
        {
            Journal($"host-rejected pid={host.ProcessId} reason=not-alive ({ex.GetType().Name})");
            SendOutput("stderr", $"vb6: surrogate pid {host.ProcessId} is no longer running — refusing to attach.");
            return false;
        }

        string? componentPath = host.LoadedModules.FirstOrDefault(m =>
            string.Equals(Path.GetFileName(m), _componentName, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(componentPath))
        {
            // Early-attach path: the surrogate for this AppID is alive and 32-bit, but
            // the component DLL has not been mapped yet. Resolve its registered/deployed
            // image path on disk so the VB6-only gate still runs BEFORE we attach.
            componentPath = ResolveComponentDllPath(_componentName!, _applicationName ?? applicationId.ToString());
            if (string.IsNullOrWhiteSpace(componentPath))
            {
                Journal($"host-rejected pid={host.ProcessId} reason=component-not-loaded {_componentName}");
                SendOutput("stderr", $"vb6: pid {host.ProcessId} does not have '{_componentName}' loaded and its disk path could not be resolved — refusing to attach.");
                return false;
            }
            _sourceResolvedComponentDllPath ??= componentPath;
            SendOutput("info", $"vb6: early-attaching to surrogate pid {host.ProcessId} before '{_componentName}' loads (validated disk image: {componentPath}).");
        }

        // VB6-only gate, fail-closed, BEFORE we attach. The engine re-checks the same
        // image at module load (before any INT3 is patched), but by then the debugger is
        // already bound to the surrogate. A C++/ATL/MFC, VB.NET, or Delphi COM+ component
        // must be refused here so a non-VB6 surrogate is never attached or modified.
        if (!Vb6ModuleVerifier.IsVb6Component(componentPath, out string? vb6Reason))
        {
            Journal($"host-rejected pid={host.ProcessId} reason=not-vb6 {_componentName} ({vb6Reason})");
            SendOutput("stderr",
                $"vb6: refusing to attach to pid {host.ProcessId} — '{Path.GetFileName(componentPath)}' is not a VB6 component: " +
                $"{vb6Reason}. This debugger supports VB6 COM+ components only.");
            return false;
        }
        Journal($"host-validated pid={host.ProcessId} vb6-gate=passed {Path.GetFileName(componentPath)}");

        if (!string.IsNullOrWhiteSpace(_sourceResolvedPdbPath))
        {
            try
            {
                if (CodeViewIdentity.ValidatePair(_sourceResolvedPdbPath, componentPath).Valid)
                {
                    Journal($"host-validated pid={host.ProcessId} dll={Path.GetFileName(componentPath)} pdb-identity=matched");
                }
                else
                {
                    Journal($"host-warning pid={host.ProcessId} pdb-identity=mismatch dll={Path.GetFileName(componentPath)} pdb={Path.GetFileName(_sourceResolvedPdbPath)}");
                    SendOutput("stderr",
                        $"vb6: warning — deployed DLL '{Path.GetFileName(componentPath)}' and its PDB '{Path.GetFileName(_sourceResolvedPdbPath)}' " +
                        "do not share a CodeView identity; verified line numbers would be wrong.");
                }
            }
            catch (Exception ex)
            {
                Journal($"host-warning pid={host.ProcessId} pdb-identity-check-failed {ex.GetType().Name}: {ex.Message}");
            }
        }
        else
        {
            Journal($"host-validated pid={host.ProcessId} dll={Path.GetFileName(componentPath)} pdb-identity=n/a");
        }
        return true;
    }

    private void ApplyPendingBreakpoints(Vb6DebugEngine engine)
    {
        foreach (var (file, entries) in _breakpointsByFile)
        {
            SendOutput("info", $"applying {entries.Count} breakpoint(s) in {file}");
            foreach (var spec in entries)
                engine.Breakpoints.AddSourceBreakpoint(file, spec.Line, spec.Condition, spec.FunctionName, spec.HitCondition, spec.LogMessage);
        }
        foreach (var spec in _functionBreakpoints)
            engine.Breakpoints.AddFunctionBreakpoint(spec.Name, spec.Condition, spec.HitCondition, spec.LogMessage);
    }

    /// <summary>Enum and Type blocks of every source directory met so far (project modules and other modules' sources).</summary>
    private readonly Vb6DirectoryTypeIndex _projectTypes = new();

    private Vb6DebugEngine CreateEngine() =>
        new(new AdapterSink(this), CreateSymbolProvider, new Vb6SourceObjectLayoutProvider(ReadClassSource, _projectTypes))
        {
            DeclarationResolver = ResolveDeclarations,
            SourceLineText = ReadSourceLine,
            TypeResolver = _projectTypes,
            ModuleSourceText = ReadModuleSource,
        };

    private readonly Dictionary<string, string[]?> _sourceLinesCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One line of a local source file for a PDB-side path; null when the file cannot be read.</summary>
    private string? ReadSourceLine(string pdbSourcePath, int line)
    {
        string localPath = MapPdbSourceToLocal(pdbSourcePath);
        lock (_sourceLinesCache)
        {
            if (!_sourceLinesCache.TryGetValue(localPath, out var lines))
            {
                try { lines = File.Exists(localPath) ? File.ReadAllLines(localPath, System.Text.Encoding.Latin1) : null; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { lines = null; }
                _sourceLinesCache[localPath] = lines;
            }
            return lines != null && line >= 1 && line <= lines.Length ? lines[line - 1] : null;
        }
    }

    private void StartEngine(uint pid, string component)
    {
        var engine = CreateEngine();
        engine.SetComponent(component, _sourceResolvedComponentDllPath);
        _engine = engine;
        // Long-running event pump; must outlive this method on its own thread.
        _ = Task.Run(async () =>
        {
            try
            {
                await engine.AttachAndRunAsync(
                    pid,
                    _ct,
                    modulePollInterval: TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            }
            catch (Exception ex) { SendOutput("stderr", $"debug attach failed: {ex.Message}"); }
        });

        // Wait until DebugActiveProcess took effect so module table is readable.
        for (int i = 0; i < 50 && !_engine.IsAttached; i++)
            Thread.Sleep(20);
        if (_engine is { IsAttached: true })
            UpdateSessionState(SessionState.HostAttached);
    }

    /// <summary>
    /// Reject-or-warn for explicit-PID attach when AppID/component constraints were
    /// also requested: the PID must actually belong to the requested COM+ app and
    /// host the requested component. Returns true to allow the attach.
    /// </summary>
    private bool ValidateExplicitPid(uint pid, Guid? applicationId, string? component)
    {
        bool hasConstraint =
            applicationId != null ||
            (!string.IsNullOrWhiteSpace(component) && component != "pid-attached");
        if (!hasConstraint) return true;

        var locator = new ComPlusProcessLocator();
        var host = locator.GetRunningDllHosts().FirstOrDefault(p => p.ProcessId == pid);
        if (host == null)
        {
            Journal($"explicit-pid pid={pid} reason=not-a-dllhost");
            SendOutput("stderr",
                $"vb6: pid {pid} is not a COM+ dllhost.exe, so the requested component/AppID cannot be validated against it.");
            return false;
        }

        if (applicationId is { } requestedAppId &&
            !string.Equals(host.AppId, requestedAppId.ToString().ToUpperInvariant(), StringComparison.Ordinal))
        {
            Journal($"explicit-pid pid={pid} reason=appid-mismatch host={host.AppId ?? "<unknown>"} requested={requestedAppId}");
            SendOutput("stderr",
                $"vb6: REJECTED — pid {pid} runs COM+ application '{host.AppId ?? "<unknown>"}' but you requested {{{requestedAppId}}}.");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(component) && component != "pid-attached")
        {
            string? componentPath = host.LoadedModules.FirstOrDefault(m =>
                string.Equals(Path.GetFileName(m), component, StringComparison.OrdinalIgnoreCase));
            if (componentPath is null)
            {
                Journal($"explicit-pid pid={pid} reason=component-not-loaded {component}");
                SendOutput("stderr",
                    $"vb6: REJECTED — pid {pid} does not have '{component}' loaded; it does not host the requested component.");
                return false;
            }

            // VB6-only gate, fail-closed, BEFORE attach. Mirrors ValidateComPlusHost so an
            // explicit-PID diagnostic attach cannot reach a C++/VB.NET/Delphi COM image.
            if (!Vb6ModuleVerifier.IsVb6Component(componentPath, out string? vb6Reason))
            {
                Journal($"explicit-pid pid={pid} reason=not-vb6 {component} ({vb6Reason})");
                SendOutput("stderr",
                    $"vb6: REJECTED — pid {pid} hosts '{Path.GetFileName(componentPath)}', which is not a VB6 component: " +
                    $"{vb6Reason}. This debugger supports VB6 COM+ components only.");
                return false;
            }
        }

        // No component and no AppID was requested: we are attaching to a bare PID with no
        // way to prove the image is VB6. This debugger is VB6-only, so that blind case is
        // refused rather than patched optimistically. Name a VB6 component in launch.json.
        if (string.IsNullOrWhiteSpace(component) || component == "pid-attached")
        {
            Journal($"explicit-pid pid={pid} reason=no-vb6-component-identified");
            SendOutput("stderr",
                $"vb6: REJECTED — attaching to pid {pid} with no component specified cannot prove the image is VB6. " +
                "This debugger supports VB6 COM+ components only; set \"component\" (and \"comPlusApplication\") in launch.json.");
            return false;
        }

        Journal($"explicit-pid pid={pid} validated(appid={host.AppId ?? "-"}, component={component})");
        return true;
    }

    private ISymbolProvider CreateSymbolProvider(string imagePath)
    {
        if (IsUnusableImagePath(imagePath) && !string.IsNullOrWhiteSpace(_componentName) &&
            !string.IsNullOrWhiteSpace(_symbolSearchPath))
        {
            foreach (var root in _symbolSearchPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string candidate = Path.Combine(root, _componentName);
                if (File.Exists(candidate))
                {
                    imagePath = candidate;
                    SendOutput("info", $"resolved unusable target image path to '{imagePath}'");
                    break;
                }
            }
        }

        var provider = new DiaSymbolProvider();
        var pdbCandidates = new List<string>();

        // Source-driven attach: the resolver-selected PDB is authoritative.
        if (!string.IsNullOrWhiteSpace(_sourceResolvedPdbPath) &&
            string.Equals(Path.GetFileNameWithoutExtension(_sourceResolvedPdbPath),
                Path.GetFileNameWithoutExtension(imagePath), StringComparison.OrdinalIgnoreCase))
        {
            pdbCandidates.Add(_sourceResolvedPdbPath);
        }

        if (!string.IsNullOrWhiteSpace(_symbolSearchPath))
        {
            foreach (var root in _symbolSearchPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                pdbCandidates.Add(Path.Combine(root, Path.GetFileNameWithoutExtension(imagePath) + ".pdb"));
        }
        pdbCandidates.Add(Path.ChangeExtension(imagePath, ".pdb"));

        foreach (var pdbPath in pdbCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(pdbPath)) continue;
            try
            {
                provider.Load(imagePath, pdbPath);
                _selectedPdbPath = provider.PdbPath ?? pdbPath;
                _selectedProviderDll = provider.ProviderDll;
                SendOutput("info", $"symbols loaded image='{imagePath}' pdb='{pdbPath}' " +
                    $"provider='{provider.ProviderDll ?? "unknown"}' loaded={provider.IsLoaded}");
                Trace($"symbols load timings: {provider.LoadTimings}");
                return provider;
            }
            catch (Exception ex)
            {
                SendOutput("stderr", $"could not load symbols '{pdbPath}': {ex.Message}");
            }
        }

        SendOutput("stderr", $"no usable symbols for image '{imagePath}'");
        return provider;
    }

    private static bool IsUnusableImagePath(string path) =>
        string.IsNullOrWhiteSpace(path) ||
        string.Equals(path, "?", StringComparison.Ordinal) ||
        path.StartsWith("0x", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolve source breakpoints already registered against the component
    /// module found in the target, then ask the engine to patch them in.
    /// Emits structured diagnostics at every step so a hollow breakpoint can
    /// never be mistaken for a bound one.
    /// </summary>
    private void InstallBreakpoints()
    {
        var engine = _engine;
        if (engine == null || _componentName == null) return;

        try
        {
            var modules = engine.RefreshModules();
            var found = modules.FirstOrDefault(m =>
                string.Equals(Path.GetFileName(m.Value), _componentName, StringComparison.OrdinalIgnoreCase));
            if (found.Key == IntPtr.Zero)
            {
                SendOutput("info", $"component '{_componentName}' not loaded in target yet — breakpoints stay pending.");
                SendOutput("info", $"requested source breakpoints: {string.Join(", ", _breakpointsByFile.Select(kv => $"{kv.Key}@{string.Join(",", kv.Value.Select(e => e.Line))}"))}");
                return;
            }

            if (_announcedComponentBase != (ulong)found.Key.ToInt64())
            {
                _announcedComponentBase = (ulong)found.Key.ToInt64();
                SendOutput("info", $"component '{_componentName}' loaded at 0x{_announcedComponentBase:X} ({found.Value})");
            }
            // Never move the session backwards: every later module load used to flip
            // breakpoint-enabled back to attached-module-loaded and print both again.
            if (_sessionState < SessionState.AttachedModuleLoaded)
                UpdateSessionState(SessionState.AttachedModuleLoaded);
            engine.ResolveAndInstallBreakpoints(CreateSymbolProvider, found.Value, found.Key);
            SendBreakpointUpdates(engine);
            CheckComponentRejection();
        }
        catch (Exception ex)
        {
            SendOutput("stderr", $"breakpoint install failed: {ex.Message}");
        }
    }

    /// <summary>Surface a VB6-only gate rejection and mark the session rejected
    /// (fail-closed: the engine installed nothing on a non-VB6 module).</summary>
    private void CheckComponentRejection()
    {
        if (_engine?.ComponentRejectionReason is not { } reason) return;
        UpdateSessionState(SessionState.ComponentRejected);
        SendOutput("stderr", $"vb6: component rejected (VB6-only): {reason}");
    }

    private static string ResolveDllHostPath()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("COM+ debugging requires Windows.");

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string systemDirectory = Environment.Is64BitOperatingSystem
            ? Path.Combine(windows, "SysWOW64")
            : Environment.GetFolderPath(Environment.SpecialFolder.System);
        return Path.Combine(systemDirectory, "dllhost.exe");
    }

    private string? ResolveComponentDllPath(string componentName, string? applicationName)
    {
        if (!string.IsNullOrWhiteSpace(_sourceResolvedComponentDllPath) &&
            string.Equals(Path.GetFileName(_sourceResolvedComponentDllPath), componentName, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(_sourceResolvedComponentDllPath))
            return Path.GetFullPath(_sourceResolvedComponentDllPath);

        if (!string.IsNullOrWhiteSpace(applicationName))
        {
            try
            {
                var registration = new ComPlusApplicationCatalog()
                    .FindComponentRegistration(applicationName, componentName);
                if (registration != null && File.Exists(registration.DllPath))
                    return Path.GetFullPath(registration.DllPath);
            }
            catch (Exception ex)
            {
                SendOutput("stderr", $"could not resolve COM+ registration path for '{componentName}': {ex.Message}");
            }
        }

        foreach (string root in ScopedSymbolSearchPaths())
        {
            string candidate = Path.Combine(root, componentName);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    private string SymbolHint(IntPtr pc)
    {
        return _target == null || _componentName == null ? $"0x{pc.ToInt64():X}" : $"0x{pc.ToInt64():X} ({_componentName})";
    }

    private void SendBreakpointUpdates(Vb6DebugEngine engine)
    {
        bool moduleLoaded = engine.RefreshModules().Values.Any(m =>
            string.Equals(Path.GetFileName(m), _componentName, StringComparison.OrdinalIgnoreCase));

        bool anyPending = false;
        bool anyEnabled = false;

        foreach (var breakpoint in engine.Breakpoints.All)
        {
            if (breakpoint.Kind is not (BreakpointKind.Source or BreakpointKind.Function) || breakpoint.Internal)
                continue;

            int id = DapBreakpointId(breakpoint.Kind == BreakpointKind.Function
                ? FunctionBreakpointKey(breakpoint.FunctionName)
                : SourceBreakpointKey(breakpoint.SourceFile, breakpoint.SourceLine));
            bool enabled = breakpoint.State == BreakpointState.Enabled;
            string reason;
            if (enabled)
            {
                anyEnabled = true;
                reason = "verified";
            }
            else
            {
                anyPending = true;
                reason = breakpoint.PendingReason
                    ?? (moduleLoaded
                        ? "pending: no matching PDB line record for source file+line"
                        : "pending: component module not loaded in surrogate yet");
            }

            string? instructionReference = breakpoint.Addresses.FirstOrDefault() is { } target
                ? $"0x{target.Address.ToInt64():X}"
                : null;
            IntPtr firstAddress = breakpoint.Addresses.FirstOrDefault() is { } first
                ? first.Address
                : IntPtr.Zero;

            // Debounced, idempotent notification: module polling can re-assess the
            // same breakpoints many times; a DAP breakpoint event is only emitted
            // when the observable state (verified, reason, address, patch byte)
            // actually changed.
            string signature = $"{enabled}|{reason}|{instructionReference}|{engine.ReadPatchVerification(firstAddress) ?? "-"}|{breakpoint.BoundLine}|{breakpoint.BindKind}";
            if (_lastBreakpointSignatures.TryGetValue(breakpoint.Id, out var previous) && previous == signature)
                continue;
            _lastBreakpointSignatures[breakpoint.Id] = signature;

            SendEvent(Dap.Breakpoint, new
            {
                reason = "changed",
                breakpoint = new
                {
                    id,
                    verified = enabled,
                    source = breakpoint.SourceFile == null
                        ? null
                        : new { path = MapPdbSourceToLocal(breakpoint.SourceFile) },
                    line = breakpoint.BoundLine ?? breakpoint.SourceLine,
                    requestedLine = breakpoint.SourceLine,
                    boundLine = breakpoint.BoundLine,
                    bindKind = breakpoint.BindKind,
                    message = enabled ? null : reason,
                    instructionReference,
                },
            });
        }

        // First-class pending/enabled aggregation: the session reports
        // "breakpoint-enabled" only when EVERY registered source/function
        // breakpoint is verified; while any request is unmet it stays
        // "breakpoint-pending". Never silently enabled.
        var registered = engine.Breakpoints.All
            .Where(bp => bp.Kind is BreakpointKind.Source or BreakpointKind.Function && !bp.Internal)
            .ToList();
        if (registered.Count > 0)
            UpdateSessionState(anyEnabled && !anyPending
                ? SessionState.BreakpointEnabled
                : SessionState.BreakpointPending);
    }

    private static int ReadIntArg(JsonElement args, string name)
        => args.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : 0;

    private static string DisplayValue(Vb6Value? value, string? typeName, string? note, Vb6ObjectRef? members = null)
    {
        if (value == null) return note ?? "<unavailable>";
        string text = value.DataType == Vb6DataType.Object && !string.IsNullOrWhiteSpace(typeName)
            ? $"{typeName} {value.DisplayValue}"
            : value.DisplayValue;
        // a Collection says how many items it holds, so the row is useful before it is expanded
        if (members != null && Vb6Debugger.Core.Memory.ProcessMemoryReader.IsCollectionTypeName(members.TypeName) &&
            members.Members.FirstOrDefault(m => m.Name == "Count")?.Value is { } count)
            text += $" ({count.DisplayValue} item(s))";
        return text;
    }

    private int RegisterObjectMembers(Vb6ObjectRef? objectRef)
    {
        if (objectRef == null || objectRef.Address == IntPtr.Zero || objectRef.Members.Count == 0)
            return 0;
        if (_objectRefCache.TryGetValue(objectRef.Address, out int existing))
            return existing;

        int reference = NextVariablesReference();
        _objectRefCache[objectRef.Address] = reference;
        _variablesByReference[reference] = objectRef.Members
            .Select(ToDapVariable)
            .Cast<object>()
            .ToArray();
        return reference;
    }

    private int ExpandableReferenceFor(string expression, StackFrame frame)
    {
        string name = expression.Trim();
        if (name.Equals("Me", StringComparison.OrdinalIgnoreCase))
            return RegisterObjectMembers(frame.MeObject);
        var local = frame.Locals.FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (local != null) return RegisterObjectMembers(local.ObjectMembers);
        var parameter = frame.Parameters.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return parameter != null ? RegisterObjectMembers(parameter.ObjectMembers) : 0;
    }

    private object ToDapVariable(ParameterInfo parameter)
        => new
        {
            name = parameter.Name,
            value = DisplayValue(parameter.Value, parameter.TypeName, parameter.Note, parameter.ObjectMembers),
            type = parameter.Value?.TypeName ?? parameter.DataType.ToVbTypeName(),
            variablesReference = RegisterObjectMembers(parameter.ObjectMembers),
            isByRef = parameter.IsByRef,
            register = parameter.Register,
            address = parameter.Address == IntPtr.Zero ? null : $"0x{parameter.Address.ToInt64():X}",
            rawBytes = parameter.Value?.SampleBytes is { Length: > 0 } bytes
                ? string.Join(" ", bytes.Select(b => $"{b:X2}"))
                : null,
        };

    private object ToDapVariable(LocalInfo local)
        => new
        {
            name = local.Name,
            value = DisplayValue(local.Value, local.TypeName, local.Note, local.ObjectMembers),
            type = local.Value?.TypeName ?? local.DataType.ToVbTypeName(),
            variablesReference = RegisterObjectMembers(local.ObjectMembers),
            address = local.Address == IntPtr.Zero ? null : $"0x{local.Address.ToInt64():X}",
            rawBytes = local.Value?.SampleBytes is { Length: > 0 } bytes
                ? string.Join(" ", bytes.Select(b => $"{b:X2}"))
                : null,
        };

    /// <summary>Builds the DAP stack frames for the current stop, assigning
    /// frame ids consumed by both DAP stackTrace and vb6/stack. The frame list
    /// is built ONCE per stop and reused: repeated or interleaved stack requests
    /// return the same frame ids so scope/variable references held by the
    /// client stay valid. Ids are invalidated only by <see cref="InvalidateStopCaches"/>.</summary>
    private List<object> BuildStackFrames(int levels)
    {
        var frames = new List<object>();
        if (_stopped is not { } s)
            return frames;

        int wanted = levels > 0 ? levels : 64;
        if (_stopStack.Count == 0 || wanted > _stopStackLevels)
        {
            if (_engine != null)
            {
                _engine.DeclarationResolver ??= ResolveDeclarations;
                _engine.ObjectLayoutProvider ??= new Vb6SourceObjectLayoutProvider(ReadClassSource, _projectTypes);
                _engine.TypeResolver ??= _projectTypes;
                _engine.ModuleSourceText ??= ReadModuleSource;
                _engine.ForeignClassSource ??= ResolveForeignClassSource;
            }
            var stack = _engine?.GetStackTrace(
                    CreateSymbolProvider,
                    s.ThreadId,
                    s.Pc,
                    Math.Max(wanted, _stopStackLevels))
                ?? Array.Empty<StackFrame>();

            // Keep ids already issued for this stop; only append frames a
            // deeper request introduced (the thread is frozen, so the stack
            // prefix is identical across requests).
            for (int i = _stopStack.Count; i < stack.Count; i++)
            {
                int frameId = _nextFrameId++;
                _stackFrames[frameId] = stack[i];
                _stopStack.Add((frameId, stack[i]));
            }

            _stopStackLevels = Math.Max(_stopStackLevels, wanted);
        }

        int limit = levels > 0 ? Math.Min(levels, _stopStack.Count) : _stopStack.Count;
        for (int i = 0; i < limit; i++)
        {
            var (frameId, frame) = _stopStack[i];
            frames.Add(new
            {
                id = frameId,
                name = frame.FunctionName,
                source = string.IsNullOrWhiteSpace(frame.SourceFile)
                    ? null
                    : new
                    {
                        path = MapPdbSourceToLocal(frame.SourceFile),
                        name = Path.GetFileName(frame.SourceFile),
                    },
                line = frame.SourceLine,
                column = frame.SourceLine > 0 ? 1 : 0,
                instructionPointerReference = frame.ReturnAddress == IntPtr.Zero
                    ? $"0x{s.Pc.ToInt64():X}"
                    : $"0x{frame.ReturnAddress.ToInt64():X}",
                rva = frame.Rva,
                functionStartRva = frame.FunctionStartRva,
                entryBreak = frame.IsEntryBreak,
                unavailableReason = frame.UnavailableReason,
            });
        }
        return frames;
    }

    private readonly Dictionary<string, string?> _sourceTextCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sourceDirectories = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, List<string>> _foreignSourceFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The source text of class <paramref name="className"/> of another VB6 module loaded in the target (a shared library, another
    /// component). That module's PDB (next to its DLL or on the symbol search path) lists the source files it was built from; the
    /// class is the file of the same name. No PDB, no source on disk, or a PDB that does not match the DLL: null, and the object
    /// keeps showing only its type and address.
    /// </summary>
    private string? ResolveForeignClassSource(string modulePath, string className)
    {
        if (!_foreignSourceFiles.TryGetValue(modulePath, out var files))
        {
            files = new List<string>();
            var pdbCandidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(_symbolSearchPath))
                foreach (var root in _symbolSearchPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    pdbCandidates.Add(Path.Combine(root, Path.GetFileNameWithoutExtension(modulePath) + ".pdb"));
            pdbCandidates.Add(Path.ChangeExtension(modulePath, ".pdb"));
            foreach (var pdbPath in pdbCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(pdbPath)) continue;
                try
                {
                    using var provider = new DiaSymbolProvider();
                    provider.Load(modulePath, pdbPath);      // validates that the PDB belongs to this DLL (CodeView identity)
                    if (!provider.IsLoaded) continue;
                    files.AddRange(provider.EnumerateSourceFiles().Select(MapPdbSourceToLocal));
                    foreach (string? foreignDirectory in files.Select(f => Path.GetDirectoryName(f)).Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase))
                        _projectTypes.AddDirectory(foreignDirectory);
                    Trace($"foreign module '{Path.GetFileName(modulePath)}': {files.Count} source file(s) from '{pdbPath}'");
                    break;
                }
                catch (Exception ex) { Trace($"foreign module symbols '{pdbPath}': {ex.Message}"); }
            }
            _foreignSourceFiles[modulePath] = files;
        }
        string wanted = className + ".cls";
        foreach (string file in files)
            if (string.Equals(Path.GetFileName(file), wanted, StringComparison.OrdinalIgnoreCase) && File.Exists(file))
                return File.ReadAllText(file);
        return null;
    }

    /// <summary>Source of a standard module (<c>Name.bas</c>) from the source directories met so far.</summary>
    private string? ReadModuleSource(string moduleName)
    {
        foreach (string directory in _sourceDirectories.ToArray())
        {
            string candidate = Path.Combine(directory, moduleName + ".bas");
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        return null;
    }

    private string? ReadClassSource(string className)
    {
        foreach (string directory in _sourceDirectories.ToArray())
        {
            string candidate = Path.Combine(directory, className + ".cls");
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        return null;
    }

    private IReadOnlyDictionary<string, DeclaredVariable>? ResolveDeclarations(string pdbSourcePath, string functionName)
    {
        string localPath = MapPdbSourceToLocal(pdbSourcePath);
        if (Path.GetDirectoryName(localPath) is { Length: > 0 } sourceDirectory)
        {
            _sourceDirectories.Add(sourceDirectory);
            _projectTypes.AddDirectory(sourceDirectory);
        }
        if (!_sourceTextCache.TryGetValue(localPath, out var text))
        {
            text = File.Exists(localPath) ? File.ReadAllText(localPath) : null;
            _sourceTextCache[localPath] = text;
        }
        return text == null ? null : Vb6SourceDeclarations.Parse(text, functionName, _projectTypes.Constants);
    }

    /// <summary>Drops every frame id and variablesReference issued for the
    /// finished stop. Called only on a new stop, on resume (continue/step), or
    /// on session teardown — never from a stack request.</summary>
    private void InvalidateStopCaches()
    {
        _stackFrames.Clear();
        _variablesByReference.Clear();
        // The object -> reference map points into _variablesByReference; a stale entry would hand a
        // later stop a reference id that no longer exists (children came back empty).
        _objectRefCache.Clear();
        _stopStack.Clear();
        _stopStackLevels = 0;
        _scopeRefsByFrame.Clear();
        _moduleRefByFrame.Clear();
    }

    private readonly Dictionary<int, int> _moduleRefByFrame = new();

    private readonly Dictionary<string, string?> _optimizationWarnings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Values of an optimized build are not trustworthy line by line (measured on the probe: a local held outside its stack slot, a store
    /// moved past the line). The project file says how the component was built; when it says optimized, every stop says so.
    /// </summary>
    private string? OptimizationWarning(StackFrame frame)
    {
        if (string.IsNullOrWhiteSpace(frame.SourceFile)) return null;
        string local = MapPdbSourceToLocal(frame.SourceFile);
        if (_optimizationWarnings.TryGetValue(local, out var cached)) return cached;
        string? warning = null;
        try
        {
            var project = File.Exists(local) ? Vb6ProjectInfo.FindFor(local) : null;
            if (project is { IsUnoptimized: false })
                warning = $"{Path.GetFileName(project.Path)} builds this component with optimization (OptimizationType={project.OptimizationType}): the optimizer can keep " +
                          "locals and arguments in registers and move stores across lines, so some values here may not be the values of the source line. " +
                          "Rebuild with No Optimization (OptimizationType=2) and Create Symbolic Debug Info for exact values.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _optimizationWarnings[local] = warning;
        return warning;
    }

    /// <summary>Builds (and caches) the DAP scopes + variable references for a frame.
    /// References are allocated once per frame per stop from a monotonic counter
    /// (never derived from the frame id — derived values collide across adjacent
    /// frames), so repeated scopes calls for a frame return the same references
    /// and the client can re-read the same values.</summary>
    private (List<object> Scopes, string? Error) BuildScopes(int frameId)
    {
        if (!_stackFrames.TryGetValue(frameId, out var frame))
            return (new List<object>(), $"frame {frameId} is not available; re-request vb6/stack");

        if (!_scopeRefsByFrame.TryGetValue(frameId, out var refs))
        {
            refs = (NextVariablesReference(), NextVariablesReference(), NextVariablesReference());
            _scopeRefsByFrame[frameId] = refs;
        }
        int argumentsReference = refs.Arguments;
        int localsReference = refs.Locals;
        int meReference = refs.Me;

        _variablesByReference[argumentsReference] = frame.Parameters
            .Select(ToDapVariable)
            .Cast<object>()
            .ToArray();
        _variablesByReference[localsReference] = frame.Locals
            .Where(local => !local.Name.StartsWith("unnamed_var", StringComparison.OrdinalIgnoreCase))
            .Select(ToDapVariable)
            .Cast<object>()
            .ToArray();

        if (frame.Parameters.Count == 0 && frame.Locals.Count == 0 && frame.MeObject == null)
        {
            // Keep an empty inspection honest: an empty Arguments/Locals list
            // must not look like a successful inspection. Surface the reason
            // as a synthetic variable until a dedicated diagnostics scope exists.
            string reason = frame.UnavailableReason ?? "no-symbol";
            var note = new { name = "(inspection)", value = reason, variablesReference = 0 };
            _variablesByReference[argumentsReference] =
                new object[] { note }.Concat(_variablesByReference[argumentsReference]).ToArray();
        }

        var scopes = new List<object>
        {
            new { name = "Arguments", variablesReference = argumentsReference, expensive = false },
            new { name = "Locals", variablesReference = localsReference, expensive = false },
        };

        var moduleVariables = _stopStack.Count > 0 ? _stopStack[0].Frame.ModuleVariables : frame.ModuleVariables;
        if (moduleVariables.Count > 0)
        {
            if (!_moduleRefByFrame.TryGetValue(frameId, out int moduleReference))
                _moduleRefByFrame[frameId] = moduleReference = NextVariablesReference();
            _variablesByReference[moduleReference] = moduleVariables.Select(ToDapVariable).Cast<object>().ToArray();
            scopes.Add(new { name = "Module variables", variablesReference = moduleReference, expensive = false });
        }

        if (frame.MeObject is { } me)
        {
            _variablesByReference[meReference] = me.Members
                .Select(ToDapVariable)
                .Cast<object>()
                .ToArray();
            scopes.Insert(0, new
            {
                name = $"Me ({me.TypeName})",
                variablesReference = meReference,
                expensive = false,
            });
        }

        return (scopes, null);
    }

    /// <summary>Seconds the target has been frozen at the current stop; null when it is running. A stopped
    /// COM+ process blocks every client call, so a long age explains client timeouts.</summary>
    private double? StopAgeSeconds()
        => _stopped == null ? null : Math.Round((DateTime.UtcNow - _stopTimeUtc).TotalSeconds, 1);

    private object[] AutoContinuedSnapshot()
    {
        lock (_autoContinued) return _autoContinued.ToArray();
    }

    /// <summary>
    /// Breakpoints the client has requested that no engine holds yet (the session is waiting for the application
    /// to activate). Same shape as the engine entries, state <c>Registered</c>, no address.
    /// </summary>
    private object[] RegisteredBreakpoints()
    {
        const string reason = "registered; it binds when the COM+ application activates and the component loads";
        var list = new List<object>();
        try
        {
            foreach (var (file, specs) in _breakpointsByFile.ToArray())
                foreach (var spec in specs.ToArray())
                    list.Add(new
                    {
                        id = (string?)null,
                        kind = "Source",
                        state = "Registered",
                        verified = false,
                        pendingReason = reason,
                        sourceFile = file,
                        sourceLine = spec.Line,
                        requestedLine = (int?)spec.Line,
                        boundLine = (int?)null,
                        bindKind = (string?)null,
                        functionName = (string?)null,
                        addresses = Array.Empty<string>(),
                        rva = (string?)null,
                        patchByte = (string?)null,
                        condition = spec.Condition,
                        hitCondition = spec.HitCondition,
                        logMessage = spec.LogMessage,
                    });
            foreach (var spec in _functionBreakpoints.ToArray())
                list.Add(new
                {
                    id = (string?)null,
                    kind = "Function",
                    state = "Registered",
                    verified = false,
                    pendingReason = reason,
                    sourceFile = (string?)null,
                    sourceLine = 0,
                    requestedLine = (int?)null,
                    boundLine = (int?)null,
                    bindKind = (string?)null,
                    functionName = (string?)spec.Name,
                    addresses = Array.Empty<string>(),
                    rva = (string?)null,
                    patchByte = (string?)null,
                    condition = spec.Condition,
                    hitCondition = spec.HitCondition,
                    logMessage = spec.LogMessage,
                });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // The adapter thread changed the collections while this (control-lane) status read them; the next poll has them.
        }
        return list.ToArray();
    }

    private object BuildStatus(bool compact = false, bool summaryBreakpoints = false)
    {
        var engine = _engine;
        var stopped = _stopped;
        long? componentBase = engine?.ComponentModule is { } component ? component.BaseAddress.ToInt64() : null;
        string? lastNativeException = engine is { LastExceptionCode: { } code } e
            ? $"0x{code:X8}@0x{(e.LastExceptionAddress ?? IntPtr.Zero).ToInt64():X}"
            : null;
        object[] journal;
        lock (_journal) journal = _journal.ToArray();
        if (compact && journal.Length > 15) journal = journal[^15..];
        object[] breakpoints = engine?.Breakpoints.All
            .Where(bp => !bp.Internal)
            .Select(bp => (object)new
            {
                id = bp.Id,
                kind = bp.Kind.ToString(),
                state = bp.State.ToString(),
                verified = bp.State == BreakpointState.Enabled,
                pendingReason = bp.PendingReason,
                sourceFile = bp.SourceFile,
                sourceLine = bp.SourceLine,
                requestedLine = bp.Kind == BreakpointKind.Source ? bp.SourceLine : (int?)null,
                boundLine = bp.BoundLine,
                bindKind = bp.BindKind,
                functionName = bp.FunctionName,
                addresses = bp.Addresses.Select(address => $"0x{address.Address.ToInt64():X}").ToArray(),
                // Only a breakpoint that has an address has an RVA and a patch byte (a pending one has neither).
                rva = componentBase is { } baseAddress && bp.Addresses.Count > 0
                    ? $"0x{bp.Addresses[0].Address.ToInt64() - baseAddress:X}"
                    : null,
                patchByte = bp.Addresses.Count > 0
                    ? engine.ReadPatchVerification(bp.Addresses[0].Address)
                    : null,
            })
            .ToArray() ?? Array.Empty<object>();

        // Before the engine exists (waiting for the application to activate) the requested breakpoints are only held
        // by the adapter. List them, so a caller sees what is registered and why it is not bound yet.
        object[] registered = engine == null ? RegisteredBreakpoints() : Array.Empty<object>();
        if (registered.Length > 0) breakpoints = breakpoints.Concat(registered).ToArray();

        // A poll does not need every breakpoint: count, how many are pending and why.
        var breakpointSummary = summaryBreakpoints
            ? new
            {
                count = breakpoints.Length,
                pending = (engine?.Breakpoints.All.Count(bp => !bp.Internal && bp.State != BreakpointState.Enabled) ?? 0) + registered.Length,
                pendingReasons = engine?.Breakpoints.All
                    .Where(bp => !bp.Internal && bp.State != BreakpointState.Enabled && !string.IsNullOrEmpty(bp.PendingReason))
                    .Select(bp => $"{(bp.Kind == BreakpointKind.Source ? "line " + bp.SourceLine : bp.FunctionName)}: {bp.PendingReason}")
                    .Take(5).Concat(registered.Length > 0 ? new[] { $"{registered.Length} registered, waiting for the application to activate" } : Array.Empty<string>())
                    .ToArray() ?? Array.Empty<string>(),
                note = "summary was requested (status summary:true); the default status lists every breakpoint",
            }
            : null;

        return new
        {
            state = SessionStateName(),
            attached = engine?.IsAttached == true,
            replayDrained = engine?.IsReplayDrained == true,
            pid = _target?.ProcessId,
            ownedSurrogatePid = _ownedSurrogatePid,
            wow64 = engine?.IsWow64Target,
            component = _componentName,
            selectedDll = engine?.ComponentModule?.Path,
            applicationName = _applicationName,
            applicationId = _applicationId,
            imageBase = componentBase != null ? $"0x{componentBase:X}" : null,
            pdbPath = _selectedPdbPath,
            resolvedPdbPath = _sourceResolvedPdbPath ?? _selectedPdbPath,
            sourceResolutionDiagnostic = _sourceResolutionDiagnostic,
            componentRejectionReason = engine?.ComponentRejectionReason,
            providerDll = _selectedProviderDll,
            lastNativeException,
            stoppedThreadId = stopped?.ThreadId,
            stopped = stopped != null,
            stopSequence = Volatile.Read(ref _stopSequence),
            stopConditionError = _stopped != null ? _stopConditionError : null,
            stopAgeSeconds = StopAgeSeconds(),
            maxStopSeconds = _maxStopSeconds,
            autoContinued = _maxStopSeconds == null ? null : (object)AutoContinuedSnapshot(),
            instructionPointer = stopped is { } value ? $"0x{value.Pc.ToInt64():X}" : null,
            breakpoints = summaryBreakpoints ? null : breakpoints,
            breakpointSummary,
            modules = compact
                ? Array.Empty<object>()
                : engine?.Modules
                .OrderBy(pair => pair.Key.ToInt64())
                .Select(pair => (object)new
                {
                    baseAddress = $"0x{pair.Key.ToInt64():X}",
                    path = pair.Value,
                })
                .ToArray() ?? Array.Empty<object>(),
            journal,
        };
    }

    private enum SessionState
    {
        Inactive,
        WaitingForSourceTarget,
        WaitingForActivation,
        HostAttached,
        DebugReplayDrained,
        AttachedModuleLoaded,
        BreakpointPending,
        BreakpointEnabled,
        Stopped,
        TargetExited,
        ComponentRejected,
    }

    private SessionState _sessionState;

    private bool _hostAttachedAnnounced;

    /// <summary>Lifecycle milestones already announced (each is emitted once).</summary>
    private readonly HashSet<SessionState> _milestones = new();

    private string SessionStateName() => SessionStateName(_sessionState);

    private static string SessionStateName(SessionState state) => state switch
    {
        SessionState.WaitingForSourceTarget => "waiting-for-source-target",
        SessionState.WaitingForActivation => "waiting-for-activation",
        SessionState.HostAttached => "host-attached",
        SessionState.DebugReplayDrained => "debug-replay-drained",
        SessionState.AttachedModuleLoaded => "attached-module-loaded",
        SessionState.BreakpointPending => "breakpoint-pending",
        SessionState.BreakpointEnabled => "breakpoint-enabled",
        SessionState.Stopped => "stopped",
        SessionState.TargetExited => "target-exited",
        SessionState.ComponentRejected => "component-rejected",
        _ => "inactive",
    };

    private void UpdateSessionState(SessionState state)
    {
        if (_sessionState == state) return;
        _sessionState = state;
        Journal($"state={SessionStateName()}");
        SendEvent(Dap.Output, new { category = "info", output = $"vb6/status state: {SessionStateName()}\n" });
    }

    /// <summary>Report a lifecycle milestone exactly once.</summary>
    private void AnnounceMilestone(SessionState state)
    {
        if (!_milestones.Add(state)) return;
        if (state > _sessionState)
        {
            UpdateSessionState(state);
        }
        else
        {
            string name = SessionStateName(state);
            Journal($"state={name}");
            SendEvent(Dap.Output, new { category = "info", output = $"vb6/status state: {name}\n" });
        }
    }

    /// <summary>Host attached is the first observable engine state; announce it
    /// once (module-loaded callbacks arrive in a burst right after attach).</summary>
    private void EnsureHostAttached()
    {
        if (_hostAttachedAnnounced || _sessionState >= SessionState.HostAttached) return;
        _hostAttachedAnnounced = true;
        UpdateSessionState(SessionState.HostAttached);
    }

    /// <summary>
    /// Ordered, bounded log of engine transitions (module load, patch write,
    /// native exception, stopped, exit) surfaced through vb6/status so a live run
    /// can distinguish "never installed" from "installed but not hit".
    /// </summary>
    private void Journal(string entry)
    {
        lock (_journal)
        {
            _journal.Add(entry);
            if (_journal.Count > 200) _journal.RemoveRange(0, _journal.Count - 200);
        }
        Trace("journal " + entry);
    }

    /// <summary>Appends one timestamped line to the VB6DBG_TRACE_FILE trace. Never throws.</summary>
    private void Trace(string message)
    {
        if (string.IsNullOrWhiteSpace(TraceFilePath)) return;
        try
        {
            lock (_traceGate)
            {
                if (_traceWriter == null)
                {
                    var dir = Path.GetDirectoryName(Path.GetFullPath(TraceFilePath));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    _traceWriter = new StreamWriter(new FileStream(TraceFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                }
                _traceWriter.WriteLine($"{DateTime.Now:HH:mm:ss.fff} t{Environment.CurrentManagedThreadId,-3} {message}");
            }
        }
        catch
        {
            // Diagnostics must never take the session down.
        }
    }

    /// <summary>Every 5 s, reports a request that is still running and whether the protocol write lock is stuck.</summary>
    private void WatchdogTick()
    {
        string? request = _currentRequest;
        if (request != null)
        {
            double age = (Environment.TickCount64 - Interlocked.Read(ref _currentRequestStartTick)) / 1000.0;
            if (age >= 5) Trace($"WATCHDOG request '{request}' running for {age:0.0}s, state={SessionStateName()}");
        }
        if (Monitor.TryEnter(_writeLock)) Monitor.Exit(_writeLock);
        else Trace("WATCHDOG protocol write lock is held");
    }

    private int DapBreakpointId(string key)
    {
        lock (_dapBreakpointIds)
        {
            if (!_dapBreakpointIds.TryGetValue(key, out int id))
                _dapBreakpointIds[key] = id = ++_nextDapBreakpointId;
            return id;
        }
    }

    private static string SourceBreakpointKey(string? mappedPath, int line) => $"src|{mappedPath}|{line}";
    private static string FunctionBreakpointKey(string? name) => $"fn|{name}";

    /// <summary>
    /// Best-effort archival of the full vb6/status snapshot (state, engine diag,
    /// per-breakpoint rva/patchByte/pending reason, and the ordered journal) to the
    /// --journal file. Written on every breakpoint stop, on target exit, and on
    /// session end so a live run can be reconstructed without visual inspection.
    /// </summary>
    private void ArchiveJournal()
    {
        var path = _journalPath;
        if (path == null) return;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(
                new
                {
                    app = "vb6dbg",
                    capturedAt = DateTimeOffset.UtcNow,
                    status = BuildStatus(),
                },
                new JsonSerializerOptions { WriteIndented = true });
            lock (_archiveGate)
                File.WriteAllText(path, json);
        }
        catch
        {
            // Archival must never take the session down.
        }
    }

    /// <summary>Archives from a pool thread. Used on the engine thread at a stop, where the whole COM+
    /// process is frozen and nothing may wait on disk. Requests made while one is queued coalesce into it.</summary>
    private void ArchiveJournalSoon()
    {
        if (_journalPath == null) return;
        if (Interlocked.Exchange(ref _archiveQueued, 1) == 1) return;
        _ = Task.Run(() =>
        {
            Interlocked.Exchange(ref _archiveQueued, 0);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            ArchiveJournal();
            Trace($"journal archive took {timer.ElapsedMilliseconds}ms");
        });
    }

    private void StopEngine()
    {
        ArchiveJournal();
        var engine = _engine;
        _engine = null;
        _stopped = null;
        InvalidateStopCaches();
        _target = null;
        engine?.Resume();
        engine?.Dispose();
    }

    /// <summary>
    /// End of session: detach leaves the COM+ surrogate usable, terminate first
    /// kills the surrogate so COM+ recycles it. Both are journaled distinctly.
    /// </summary>
    private void DetachOrTerminate(bool terminate)
    {
        if (terminate && _engine is { IsAttached: true } and { ProcessId: > 0 } t)
        {
            uint pid = t.ProcessId;
            Journal($"terminate: killing surrogate pid {pid} (COM+ will recycle the application)");
            SendOutput("info", $"vb6: terminate requested — killing surrogate pid {pid} (COM+ will recycle the application).");
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                Journal($"terminate: kill failed for pid {pid}: {ex.Message}");
            }
        }
        else
        {
            Journal("detach: leaving COM+ surrogate running; application remains usable");
            SendOutput("info", "vb6: detach requested — COM+ surrogate left running and usable.");
        }
        StopEngine();
        SendOutput("info", "vb6dbg session ended.");
        SendEvent(Dap.Exited, new { exitCode = terminate ? 1 : 0 });
        SendEvent(Dap.Terminated, null);
    }

    /// <summary>Translates engine callbacks into DAP events on the adapter thread.</summary>
    private sealed class AdapterSink : IDebugEngineSink
    {
        private readonly Vb6DebugAdapter _a;

        public AdapterSink(Vb6DebugAdapter a) => _a = a;

        public void OnStopped(StopReason reason, uint threadId, IntPtr instructionPointer)
        {
            // A NEW stop supersedes the previous one: this is the only place a
            // fresh stop invalidates frame ids (resume/teardown paths do the same).
            _a._stopped = (threadId, instructionPointer, null);
            _a._stopTimeUtc = DateTime.UtcNow;
            _a._stopConditionError = _a._pendingConditionError;
            _a._pendingConditionError = null;
            int newSequence = Interlocked.Increment(ref _a._stopSequence);
            _a.ArmAutoContinue(newSequence);
            _a.InvalidateStopCaches();
            _a.UpdateSessionState(SessionState.Stopped);
            string stopReason = reason switch
            {
                StopReason.Step => Dap.ReasonStep,
                StopReason.Pause => Dap.ReasonPause,
                StopReason.Exception => "exception",
                _ => Dap.ReasonBreakpoint,
            };
            _a.Journal($"stopped reason={stopReason} tid={threadId} pc=0x{instructionPointer.ToInt64():X}");
            string? conditionError = _a._stopConditionError;
            _a.SendEvent(Dap.Stopped, new
            {
                reason = stopReason,
                threadId = (int)threadId,
                allThreadsStopped = true,
                description = conditionError == null ? null : $"stopped because the breakpoint condition could not be evaluated: {conditionError}",
                conditionError,
            });
            _a.ArchiveJournalSoon();
        }

        public void OnConditionError(string breakpointId, string condition, string error)
        {
            _a._pendingConditionError = $"'{condition}': {error}";
            _a.Journal($"condition-error bp={breakpointId} condition={condition} error={error}");
        }

        public void OnModuleLoaded(string modulePath, IntPtr baseAddress, int size)
        {
            _a.EnsureHostAttached();
            _a.Journal($"module-loaded PATH={modulePath} base=0x{baseAddress.ToInt64():X}");
            if (Verbose) _a.SendOutput("info", $"module loaded {modulePath}");

            if (_a._engine != null && _a._componentName != null &&
                string.Equals(Path.GetFileName(modulePath), _a._componentName, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    _a._engine.ResolveAndInstallBreakpoints(_a.CreateSymbolProvider, modulePath, baseAddress);
                    _a.SendBreakpointUpdates(_a._engine);
                    _a.CheckComponentRejection();
                }
                catch (Exception ex)
                {
                    _a.SendOutput("stderr", $"breakpoint install failed: {ex}");
                }
                return;
            }

            _a.InstallBreakpoints();
        }

        public void OnProcessExited(int exitCode)
        {
            _a.EnsureHostAttached();
            _a.UpdateSessionState(SessionState.TargetExited);
            _a.Journal($"target-exited code={exitCode}");
            _a.SendOutput("info", $"target exited (code {exitCode})");
            _a.ArchiveJournal();
            _a.SendEvent(Dap.Exited, new { exitCode });
            _a.SendEvent(Dap.Terminated, null);
        }

        public void OnReplayDrained()
        {
            _a.AnnounceMilestone(SessionState.DebugReplayDrained);
        }

        public void OnLogpoint(string breakpointId, string message, uint threadId)
        {
            int sequence = Interlocked.Increment(ref _a._traceSequence);
            string time = DateTime.UtcNow.ToString("O");
            lock (_a._traceLog)
            {
                _a._traceLog.Add(new TraceEntry(sequence, breakpointId, threadId, message, time));
                if (_a._traceLog.Count > 1000) _a._traceLog.RemoveAt(0);
            }
            // The structured payload lets a client keep trace lines after the session has ended.
            _a.SendEvent(Dap.Output, new
            {
                category = "console",
                output = message + "\n",
                data = new { vb6Trace = new { sequence, breakpointId, threadId, time } },
            });
        }

        public void OnLog(string category, string message)
        {
            // raw/mark fire several times per debug event; forwarding them stalls the event loop.
            if (category == "trace") { _a.Trace(message); return; }
            if (!Verbose && category is "raw" or "mark") return;
            if (category is "bp" or "mod" or "poll" or "diag" or "warn" or "arrest" or "vb6gate" or "native" or "comerr")
                _a.Journal($"{category} {message}");
            _a.SendOutput(category == "error" ? "stderr" : category, message);
        }
    }

    private static readonly string[] Vb6SourceExtensions = { ".cls", ".bas", ".frm", ".ctl", ".dob", ".pag", ".dsr" };

    internal static bool IsVb6SourcePath(string path) =>
        Vb6SourceExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private void SetBreakPoints(long seq, JsonElement args)
    {
        string? path = args.TryGetProperty("source", out var src)
            ? src.TryGetProperty("path", out var p) ? p.GetString() : null
            : null;
        var all = new List<SourceBpSpec>();
        if (args.TryGetProperty("breakpoints", out var bps) && bps.ValueKind == JsonValueKind.Array)
        {
            foreach (var bp in bps.EnumerateArray())
            {
                if (!bp.TryGetProperty("line", out var line)) continue;
                string? condition = bp.TryGetProperty("condition", out var cond) ? cond.GetString() : null;
                string? functionName = bp.TryGetProperty("functionName", out var fn) ? fn.GetString() : null;
                string? hitCondition = bp.TryGetProperty("hitCondition", out var hit) ? hit.GetString() : null;
                string? logMessage = bp.TryGetProperty("logMessage", out var log) ? log.GetString() : null;
                all.Add(new SourceBpSpec(line.GetInt32(), condition, functionName, hitCondition, logMessage));
            }
        }

        // A condition or logpoint expression that cannot be parsed is never installed: at run time it would stop
        // on every pass (fail-open) and freeze the process each time. It is reported unverified with the reason.
        var conditionErrors = new Dictionary<SourceBpSpec, string>();
        foreach (var spec in all)
            if (ConditionProblem(spec.Condition, spec.LogMessage) is { } problem)
                conditionErrors[spec] = problem;
        var requested = all.Where(s => !conditionErrors.ContainsKey(s)).ToList();

        var result = new List<object>();
        if (path != null && !IsVb6SourcePath(path))
        {
            // VS Code sends every breakpoint in the workspace (C++, C#, ...). A VB6 debugger must never
            // use them for component inference or patch anything for them.
            foreach (var spec in requested)
                result.Add(new { verified = false, line = spec.Line, source = new { path }, message = "not a VB6 source file; ignored by vb6dbg" });
        }
        else if (path != null)
        {
            string mappedPath = MapLocalSourceToPdb(path);
            _breakpointsByFile[mappedPath] = requested;
            IReadOnlyList<Breakpoint>? placed = null;
            if (_engine != null)
            {
                // Unchanged breakpoints keep their id, address and hit count across editor changes.
                placed = _engine.ReplaceSourceBreakpoints(mappedPath,
                    requested.Select(s => new SourceBreakpointRequest(s.Line, s.Condition, s.FunctionName, s.HitCondition, s.LogMessage)).ToList());
                InstallBreakpoints();
            }
            else if (_componentName == null)
            {
                // Source-driven attach: no component yet, and no engine. Kick off
                // inference; SetBreakPoints arriving before attach (VS Code) lands
                // the component before the attach request resolves.
                TryResolveComponentFromSource();
            }
            foreach (var spec in all)
            {
                int line = spec.Line;
                if (conditionErrors.TryGetValue(spec, out var conditionProblem))
                {
                    result.Add(new
                    {
                        id = DapBreakpointId(SourceBreakpointKey(mappedPath, line)),
                        verified = false,
                        line,
                        requestedLine = line,
                        boundLine = (int?)null,
                        bindKind = (string?)null,
                        source = new { path },
                        message = $"condition error: {conditionProblem}",
                    });
                    continue;
                }
                var bp = placed != null ? placed[requested.IndexOf(spec)] : null;
                bool verified = bp?.State == BreakpointState.Enabled;
                int id = DapBreakpointId(SourceBreakpointKey(mappedPath, line));
                result.Add(new
                {
                    id,
                    verified,
                    line = verified ? bp?.BoundLine ?? line : line,
                    requestedLine = line,
                    boundLine = verified ? bp?.BoundLine : null,
                    bindKind = verified ? bp?.BindKind : null,
                    source = new { path },
                    message = verified ? null : (bp?.PendingReason ?? "pending symbol or module resolution")
                });
            }
        }

        SendResponse(seq, Dap.SetBreakPoints, new { breakpoints = result });
    }

    /// <summary>The first syntax problem in a breakpoint's condition or logpoint expressions, or null.</summary>
    private static string? ConditionProblem(string? condition, string? logMessage)
    {
        if (!string.IsNullOrWhiteSpace(condition) && ExpressionEvaluator.Validate(condition) is { } conditionError)
            return $"'{condition}': {conditionError}";
        if (!string.IsNullOrWhiteSpace(logMessage))
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(logMessage, @"\{(?<expr>[^{}]+)\}"))
            {
                string expression = m.Groups["expr"].Value.Trim();
                if (ExpressionEvaluator.Validate(expression) is { } logError)
                    return $"logpoint expression '{expression}': {logError}";
            }
        }
        return null;
    }

    private void SetFunctionBreakpoints(long seq, JsonElement args)
    {
        _functionBreakpoints.Clear();
        var all = new List<FunctionBpSpec>();
        if (args.TryGetProperty("breakpoints", out var bps) && bps.ValueKind == JsonValueKind.Array)
        {
            foreach (var bp in bps.EnumerateArray())
            {
                if (!bp.TryGetProperty("name", out var nameElement)) continue;
                string? name = nameElement.GetString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                string? condition = bp.TryGetProperty("condition", out var cond) ? cond.GetString() : null;
                string? hitCondition = bp.TryGetProperty("hitCondition", out var hit) ? hit.GetString() : null;
                string? logMessage = bp.TryGetProperty("logMessage", out var log) ? log.GetString() : null;
                all.Add(new FunctionBpSpec(name, condition, hitCondition, logMessage));
            }
        }
        var conditionErrors = new Dictionary<FunctionBpSpec, string>();
        foreach (var spec in all)
            if (ConditionProblem(spec.Condition, spec.LogMessage) is { } problem)
                conditionErrors[spec] = problem;
        var entries = all.Where(s => !conditionErrors.ContainsKey(s)).ToList();
        _functionBreakpoints.AddRange(entries);
        IReadOnlyList<Breakpoint>? placed = null;
        if (_engine != null)
        {
            placed = _engine.ReplaceFunctionBreakpoints(
                entries.Select(s => new FunctionBreakpointRequest(s.Name, s.Condition, s.HitCondition, s.LogMessage)).ToList());
            InstallBreakpoints();
        }

        var result = all.Select(entry =>
        {
            if (conditionErrors.TryGetValue(entry, out var conditionProblem))
                return (object)new
                {
                    id = DapBreakpointId(FunctionBreakpointKey(entry.Name)),
                    verified = false,
                    name = entry.Name,
                    message = $"condition error: {conditionProblem}",
                };
            var installed = placed != null ? placed[entries.IndexOf(entry)] : null;
            bool verified = installed?.State == BreakpointState.Enabled;
            return (object)new
            {
                id = DapBreakpointId(FunctionBreakpointKey(entry.Name)),
                verified,
                name = entry.Name,
                message = verified ? null : (installed?.PendingReason ?? "pending symbol or module resolution"),
            };
        }).ToList();

        SendResponse(seq, Dap.SetFunctionBreakpoints, new { breakpoints = result });
    }

    /// <summary>
    /// Controlled-target primitive: install a breakpoint at a raw absolute address
    /// without any symbol resolution. Used by the DAP client harness (verified ->
    /// stopped -> stack -> continue) and COM+ post-mortems to patch an export the
    /// moment it is known to be loaded.
    /// </summary>
    private void SetAddressBreakpoints(long seq, JsonElement args)
    {
        var result = new List<object>();
        if (args.TryGetProperty("breakpoints", out var bps) && bps.ValueKind == JsonValueKind.Array)
        {
            foreach (var bp in bps.EnumerateArray())
            {
                IntPtr address = ParseAddressArg(bp);
                if (address == IntPtr.Zero)
                {
                    result.Add(new { address = "0x0", installed = false, reason = "invalid address (expected \"0x...\" or integer)" });
                    continue;
                }

                string? tag = bp.TryGetProperty("tag", out var tagElement) ? tagElement.GetString() : null;
                bool installed = false;
                string reason;
                if (_engine == null)
                {
                    reason = "no active debug engine";
                }
                else
                {
                    _engine.InstallAddressBreakpoint(address, tag ?? $"0x{address.ToInt64():X}");
                    var match = _engine.Breakpoints.FindByAddress(address);
                    installed = match?.State == BreakpointState.Enabled;
                    reason = installed
                        ? "installed"
                        : (match?.PendingReason ?? "install did not verify (read-back failed)");
                    SendBreakpointUpdates(_engine);
                }

                result.Add(new { address = $"0x{address.ToInt64():X}", installed, reason });
            }
        }

        SendResponse(seq, Dap.SetAddressBreakpoints, new { breakpoints = result });
    }

    private static IntPtr ParseAddressArg(JsonElement element)
    {
        if (element.TryGetProperty("address", out var address))
        {
            if (address.ValueKind == JsonValueKind.String)
            {
                string raw = address.GetString() ?? string.Empty;
                raw = raw.Trim().TrimStart('0', 'x', 'X').Trim();
                var span = raw.AsSpan();
                if (span.Length == 0) span = "0".AsSpan();
                if (ulong.TryParse(span, System.Globalization.NumberStyles.HexNumber, null, out var value))
                    return new IntPtr((long)value);
            }
            else if (address.TryGetInt64(out var number))
            {
                return new IntPtr(number);
            }
        }

        return IntPtr.Zero;
    }

    // ------------------------------------------------------------------ helpers

    private static string? ReadArg(JsonElement? args, string name)
    {
        if (args is not { } a) return null;
        if (!a.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => prop.ToString(),
        };
    }

    /// <summary>accepts "component" or reuses "program" style hint if present.</summary>
    private static string? ReadComponentFromAttach(JsonElement? args)
    {
        // "program" is the DAP-idiomatic hint; accept it as an alias.
        return ReadArg(args, "program");
    }

    private static Guid? ParseGuid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Guid.TryParse(value.Trim().Trim('{', '}'), out var id) ? id : null;
    }

    private void ReadSourceFileMap(JsonElement? args)
    {
        _sourceFileMap.Clear();
        if (args is not { } value || !value.TryGetProperty("sourceFileMap", out var map) ||
            map.ValueKind != JsonValueKind.Object) return;

        foreach (var entry in map.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.Value.GetString()))
                _sourceFileMap[entry.Name] = entry.Value.GetString()!;
        }
    }

    private string MapLocalSourceToPdb(string localPath)
    {
        // Canonical spelling first: 'C:/src/A.cls' and 'C:\src\A.cls' must be one breakpoint key, otherwise
        // a later clear/replace misses the earlier registration and leaves its INT3 patched. Never throws.
        string fullPath;
        try { fullPath = Path.GetFullPath(localPath.Trim().Replace('/', '\\')); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return localPath; }

        foreach (var mapping in _sourceFileMap.OrderByDescending(pair => pair.Value.Length))
        {
            string localRoot = Path.GetFullPath(mapping.Value)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!fullPath.Equals(localRoot, StringComparison.OrdinalIgnoreCase) &&
                !fullPath.StartsWith(localRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;

            string suffix = fullPath[localRoot.Length..]
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.Combine(mapping.Key, suffix);
        }
        return fullPath;
    }

    private string MapPdbSourceToLocal(string pdbPath)
    {
        if (string.IsNullOrWhiteSpace(pdbPath)) return pdbPath;

        string fullPath;
        try { fullPath = Path.GetFullPath(pdbPath); }
        catch { return pdbPath; }

        foreach (var mapping in _sourceFileMap.OrderByDescending(pair => pair.Key.Length))
        {
            string pdbRoot;
            try
            {
                pdbRoot = Path.GetFullPath(mapping.Key)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                continue;
            }

            if (!fullPath.Equals(pdbRoot, StringComparison.OrdinalIgnoreCase) &&
                !fullPath.StartsWith(pdbRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;

            string suffix = fullPath[pdbRoot.Length..]
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.Combine(mapping.Value, suffix);
        }

        return pdbPath;
    }

    private void SendResponse(long seq, string command, object body, bool success = true, string? message = null)
    {
        var payload = new
        {
            seq = NextSeq(),
            type = "response",
            request_seq = (int)seq,
            success,
            message,
            command,
            body,
        };
        Trace($"resp {command} seq={seq} ok={success}");
        WriteSilently(payload);
    }

    private void SendEvent(string name, object? body, bool forced = false)
    {
        if (_catastrophic) return;
        var payload = new
        {
            seq = NextSeq(),
            type = "event",
            @event = name,
            body = body ?? new { },
        };
        if (name != Dap.Output) Trace($"event {name}");
        WriteSilently(payload);
    }

    private void SendOutput(string category, string text)
        => SendEvent(Dap.Output, new { category, output = text + "\n" });

    private void SendErrorEvent(string message)
        => SendOutput("stderr", message);

    private long NextSeq() => Interlocked.Increment(ref _seq);

    private bool _catastrophic;

    private void WriteSilently(object payload)
    {
        try
        {
            string json = JsonSerializer.Serialize(payload);
            long waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_writeLock)
            {
                double waitedMs = System.Diagnostics.Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
                if (waitedMs > 200) Trace($"slow-write: waited {waitedMs:0}ms for the protocol write lock");
                DapFraming.WriteMessage(_output, json);
            }
        }
        catch
        {
            _catastrophic = true;
        }
    }
}