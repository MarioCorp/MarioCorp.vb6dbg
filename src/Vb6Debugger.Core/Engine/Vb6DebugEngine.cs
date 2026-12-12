using System.Runtime.InteropServices;
using Vb6Debugger.Core.Evaluation;
using Vb6Debugger.Core.Interop;
using Vb6Debugger.Core.Memory;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Pefile;
using Vb6Debugger.Core.Stack;
using Vb6Debugger.Core.Symbols;

namespace Vb6Debugger.Core.Engine;

/// <summary>
/// Callbacks the engine raises while a debug session is alive. Implemented by
/// the DAP adapter and the MCP server so the outside world observes stops,
/// module loads and process exits without depending on Win32 details.
/// </summary>
public interface IDebugEngineSink
{
    void OnStopped(StopReason reason, uint threadId, IntPtr instructionPointer);
    void OnModuleLoaded(string modulePath, IntPtr baseAddress, int size);
    void OnProcessExited(int exitCode);
    void OnLog(string category, string message);

    /// <summary>
    /// Raised exactly once after the initial DebugActiveProcess / CreateProcess
    /// (DEBUG_PROCESS) debug-event replay has drained, so the host is now running
    /// real code and INT3 diagnostics are trustworthy. Callers must NOT infer
    /// readiness from a breakpoint event, a module poll, or the attach response.
    /// </summary>
    void OnReplayDrained();

    /// <summary>
    /// A logpoint fired: the formatted message is delivered and the target keeps running.
    /// Default no-op so existing sinks need not implement it.
    /// </summary>
    void OnLogpoint(string breakpointId, string message, uint threadId) { }

    /// <summary>
    /// The breakpoint that is about to stop the target has a condition that could not be evaluated, so it
    /// stopped regardless (fail-open). Raised on the engine thread immediately before <see cref="OnStopped"/>
    /// for the same hit. Default no-op so existing sinks need not implement it.
    /// </summary>
    void OnConditionError(string breakpointId, string condition, string error) { }
}

/// <summary>
/// Attaches to a live process (a COM+ dllhost.exe) as a native debugger and
/// drives the WaitForDebugEvent/ContinueDebugEvent loop.
///
/// Important COM+ detail: a VB6 component DLL is 32-bit, so its surrogate is a
/// WOW64 dllhost.exe. This engine therefore reads the 32-bit (WOW64) thread
/// context when the debugger process itself is 64-bit, so breakpoint EIP
/// adjustments are correct on either host architecture.
/// </summary>
public sealed class Vb6DebugEngine : IDisposable
{
    private readonly IDebugEngineSink _sink;
    private readonly Func<string, ISymbolProvider> _symbolProviderFactory;
    private PatchJournal? _journal;
    public IObjectLayoutProvider? ObjectLayoutProvider { get; set; }

    /// <summary>Resolves a declared type name to an Enum or a user-defined Type (from the project's source), so such variables decode.</summary>
    public IVb6TypeResolver? TypeResolver { get; set; }

    private NativeDebugEventReader? _events;
    private BreakpointPatcher? _patcher;
    private readonly BreakpointManager _breakpoints = new();
    private readonly Dictionary<IntPtr, string> _moduleByBase = new();
    private readonly HashSet<IntPtr> _reportedModuleBases = new();
    private readonly ManualResetEventSlim _resumeGate = new(initialState: true);
    private int _stepRequested;
    private int _stepAfterSingleStep;
    private int _pauseRequested;
    private StepMode _pendingStepMode;
    private uint _steppingThreadId;
    private readonly HashSet<IntPtr> _stepPatches = new();
    private IntPtr? _foreignStepRearmAddress;

    // Teardown must run on the thread that owns the debug session (WaitForDebugEvent /
    // DebugActiveProcessStop), so other threads only raise _stopRequested and wait.
    private volatile bool _stopRequested;
    private volatile bool _loopActive;
    private readonly ManualResetEventSlim _loopExited = new(initialState: true);
    private IntPtr _processHandle;
    private IntPtr _expectedComponentBase;
    private int _componentExportRva;
    private string _componentDllPath = string.Empty;
    private string _componentName = string.Empty;
    private long _nativeNtdllBase64;
    private uint _processId;
    private uint _componentThreadId;
    private CancellationToken _ct;
    private TimeSpan _modulePollInterval = TimeSpan.Zero;
    private DateTime _lastPollUtc = DateTime.UtcNow;

    // Module-poll console throttle: the poller ticks every ~200 ms, so its
    // diagnostic line is emitted only when the observed state actually changes
    // (count or component presence), never once per tick.
    private int _lastPolledModuleCount = -1;
    private bool _lastPolledComponentSeen;
    private DateTime _lastMarkLogUtc = DateTime.MinValue;
    private IntPtr _cachedWow64Peb = IntPtr.Zero;

    // -------- activation replay lifecycle --------
    // The session-open breakpoint Windows delivers for every DebugActiveProcess /
    // CreateProcess(DEBUG_PROCESS) is the first exception event. After it is
    // continued, the loader replays CREATE_THREAD/LOAD_DLL/EXIT_THREAD events;
    // once that queue stops flowing (two consecutive quiet waits, or a stable
    // module snapshot from the poller) the target runs real code. The adapter
    // learns this only through OnReplayDrained — it is never inferred client-side.
    private bool _sessionOpenBreakpointSeen;
    private int _quietWaitRounds;
    private int _stableModuleTicks;
    private int _lastModuleCount;
    private bool _replayDrained;

    /// <summary>True once the initial debug-event replay has drained (see <see cref="IDebugEngineSink.OnReplayDrained"/>).</summary>
    public bool IsReplayDrained => _replayDrained;

    // -------- diagnostic state used by the DAP status contract (5c) --------
    public uint? LastExceptionCode { get; private set; }
    public IntPtr? LastExceptionAddress { get; private set; }
    public (IntPtr BaseAddress, string Path)? ComponentModule { get; private set; }

    /// <summary>
    /// Non-null when the selected component failed the VB6-only gate. The engine
    /// refuses to install any breakpoint on such a module; the session reports
    /// this reason through vb6/status (fail-closed, VB6 components only).
    /// </summary>
    public string? ComponentRejectionReason { get; private set; }

    public BreakpointManager Breakpoints => _breakpoints;

    /// <summary>Maps (PDB source path, PDB function name) to the procedure's declared variables.</summary>
    public Func<string, string, IReadOnlyDictionary<string, DeclaredVariable>?>? DeclarationResolver { get; set; }
    public IReadOnlyDictionary<IntPtr, string> Modules => _moduleByBase;
    public bool IsAttached { get; private set; }
    public bool IsWow64Target { get; private set; }
    public uint ProcessId => _processId;

    public Vb6DebugEngine(
        IDebugEngineSink sink,
        Func<string, ISymbolProvider>? symbolProviderFactory = null,
        IObjectLayoutProvider? objectLayoutProvider = null)
    {
        _sink = sink;
        _symbolProviderFactory = symbolProviderFactory
            ?? (modulePath => throw new NotSupportedException("symbol provider not configured"));
        ObjectLayoutProvider = objectLayoutProvider;
    }

    /// <summary>
    /// Attach to <paramref name="pid"/> as debugger, then run the event loop
    /// until cancelled or the target exits.
    /// </summary>
    /// <param name="modulePollInterval">
    /// When non-zero, the event loop periodically re-enumerates the target's
    /// module list and raises <see cref="IDebugEngineSink.OnModuleLoaded"/> for
    /// modules that appear after attach. WOW64 dllhosts do not always deliver a
    /// post-attach LOAD_DLL debug event, so polling is the reliable way to learn
    /// that a component DLL was mapped during a client activation.
    /// </param>
    public Task AttachAndRunAsync(uint pid, CancellationToken cancellationToken, bool alreadyDebugged = false,
        TimeSpan? modulePollInterval = null)
    {
        // Surrogates run under NetworkService; attach + memory access need SeDebugPrivilege.
        TokenPrivileges.EnableDebugPrivilege();

        if (!alreadyDebugged)
        {
            if (!Kernel32.DebugActiveProcess(pid))
                throw new InvalidOperationException($"DebugActiveProcess({pid}) failed (Win32 {Kernel32.GetLastError()}).");

            // Attached (not spawned) processes are production surrogates: if this debugger
            // dies without detaching, Windows must not kill the COM+ application.
            Kernel32.DebugSetProcessKillOnExit(false);
        }
        // else: process was spawned under us via CreateProcess(DEBUG_PROCESS); do not
        // start debugging it a second time. Kill-on-exit stays at its default (true)
        // so an abnormal debugger exit does not orphan the debuggee.

        IsAttached = true;
        _processId = pid;
        _processHandle = Kernel32.OpenProcess(Kernel32.PROCESS_ALL_ACCESS, false, pid);
        if (_processHandle == IntPtr.Zero)
            throw new InvalidOperationException($"OpenProcess failed (Win32 {Kernel32.GetLastError()}).");

        IsWow64Target = IsWow64(pid);
        _events = new NativeDebugEventReader(wow64: IsWow64Target);
        // patches left behind by an adapter that died earlier are put back before this session adds its own
        try { PatchRepair.Run(); } catch (Exception ex) { _sink.OnLog("warn", $"patch repair skipped: {ex.Message}"); }
        _journal = PatchJournal.ForTarget(pid);
        _patcher = new BreakpointPatcher(_processHandle, _journal);
        _ct = cancellationToken;
        _modulePollInterval = modulePollInterval ?? TimeSpan.Zero;
        _lastPollUtc = DateTime.UtcNow;

        _sink.OnLog("info", $"attached to pid {pid} (wow64 fog: {IsWow64Target})");

        // Snapshot modules already loaded at attach time. Modules that were mapped
        // before DebugActiveProcess won't produce LOAD_DLL events, but the component's
        // DLL may already be present (e.g. activation raced our attach). Report them so
        // breakpoints on the component still get installed.
        try
        {
            foreach (var kv in RefreshModules())
            {
                _reportedModuleBases.Add(kv.Key);
                _sink.OnModuleLoaded(kv.Value, kv.Key, 0);
            }
        }
        catch { /* module snapshot is best-effort */ }

        _stopRequested = false;
        _loopExited.Reset();
        _loopActive = true;
        try
        {
            // DebugActiveProcess and WaitForDebugEvent must stay on this same
            // thread. Callers run this method on a dedicated worker thread.
            // The module poller runs on a separate timer task because the event
            // loop parks in WaitForDebugEvent (which does not return for a WOW64
            // target once the attach replay drains), so an in-loop poll would
            // never tick again after the replay.
            using (var poller = StartModulePoller(cancellationToken))
            {
                RunEventLoop(cancellationToken);
            }
        }
        finally
        {
            Detach();
            _loopActive = false;
            _loopExited.Set();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// CreateProcess a target under this debugger (DEBUG_PROCESS) and run the event
    /// loop until cancelled or the target exits. Because the loader delivers every
    /// LOAD_DLL before the target's code can run the COM activation, the component's
    /// module-load handler patches DllGetClassObject deterministically ahead of the
    /// first call — no surrogate/loader-hook timing races.
    /// </summary>
    public Task LaunchAndRunAsync(string exePath, string arguments, CancellationToken cancellationToken,
        TimeSpan? modulePollInterval = null)
    {
        TokenPrivileges.EnableDebugPrivilege();

        var si = new Kernel32.STARTUPINFO { cb = System.Runtime.InteropServices.Marshal.SizeOf<Kernel32.STARTUPINFO>() };
        var pi = new Kernel32.PROCESS_INFORMATION();
        var cmd = new System.Text.StringBuilder($"\"{exePath}\" {arguments}");
        const uint flags = Kernel32.DEBUG_PROCESS | Kernel32.DEBUG_ONLY_THIS_PROCESS;
        if (!Kernel32.CreateProcessW(exePath, cmd, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, null, ref si, out pi))
            throw new InvalidOperationException($"CreateProcess({exePath}) failed (Win32 {Kernel32.GetLastError()}).");
        _sink.OnLog("info", $"spawned pid {pi.dwProcessId} under debugger ({exePath})");
        return AttachAndRunAsync(pi.dwProcessId, cancellationToken, alreadyDebugged: true, modulePollInterval);
    }

    private IDisposable? StartModulePoller(CancellationToken ct)
    {
        if (_modulePollInterval <= TimeSpan.Zero) return null;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var t = Task.Run(async () =>
        {
            int ticks = 0;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_modulePollInterval, cts.Token).ConfigureAwait(false);
                    PollNewModules();
                    ticks++;
                    // Heartbeat is liveness only: keep it very rare (about every 5 minutes) so a long
                    // attached session does not fill the Debug Console.
                    if (ticks % 1500 == 0) _sink.OnLog("poll", $"heartbeat ticks={ticks}");
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { _sink.OnLog("error", $"poller: {ex.GetType().Name}: {ex.Message}"); }
            }
        }, cts.Token);

        return new PollerScope(t, cts);
    }

    private sealed class PollerScope : IDisposable
    {
        private readonly Task _task;
        private readonly CancellationTokenSource _cts;
        public PollerScope(Task task, CancellationTokenSource cts) { _task = task; _cts = cts; }
        public void Dispose()
        {
            try { _cts.Cancel(); _task.Wait(1000); } catch { }
            _cts.Dispose();
        }
    }

    private void RunEventLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_stopRequested)
        {
            if (_modulePollInterval > TimeSpan.Zero &&
                DateTime.UtcNow - _lastPollUtc >= _modulePollInterval)
            {
                _lastPollUtc = DateTime.UtcNow;
                try { PollNewModules(); }
                catch { /* polling is best-effort */ }
            }

            // Per-iteration diagnostics are throttled: this loop spins every
            // ~200 ms, and unthrottled marks drown real breakpoint/exception
            // output in the debug console. Real debug events keep their own
            // per-event logs (raw/diag) below.
            if ((DateTime.UtcNow - _lastMarkLogUtc).TotalSeconds >= 30)
            {
                _lastMarkLogUtc = DateTime.UtcNow;
                _sink.OnLog("mark", "loop-top");
            }
            if (!_events!.Wait(out var evt, timeoutMs: 200, _processId))
            {
                // No pending debug event right now. Before the session-open
                // breakpoint nothing attached/useful has happened; after it, a
                // quiet wait means the initial replay queue has drained.
                if (_sessionOpenBreakpointSeen && !_replayDrained &&
                    ++_quietWaitRounds >= 2)
                    MarkReplayDrained();

                if (!IsProcessAlive(_processId))
                {
                    _sink.OnProcessExited(-1);
                    break;
                }
                continue;
            }

            HandleEvent(evt!);
            _quietWaitRounds = 0;
        }
    }

    /// <summary>Raise the one-shot replay-drained readiness signal (see <see cref="IDebugEngineSink.OnReplayDrained"/>).</summary>
    private void MarkReplayDrained()
    {
        if (_replayDrained) return;
        _replayDrained = true;
        _sink.OnLog("diag", "replay-drained: initial debug-event queue consumed; target is runnable");
        _sink.OnReplayDrained();
    }

    private void HandleEvent(DebugEvent evt)
    {
        bool continued = false;
        try
        {
            _sink.OnLog("raw", $"evt {evt.Type} pid={evt.ProcessId} tid={evt.ThreadId} base=0x{(ulong)evt.ModuleBaseAddress.ToInt64():X} ex=0x{evt.ExceptionCode:X8}");
            switch (evt.Type)
            {
                case DebugEventType.EXCEPTION_DEBUG_EVENT:
                    HandleException(evt);
                    return; // Continue was called in the handler

                case DebugEventType.LOAD_DLL_DEBUG_EVENT when evt.ModuleBaseAddress != IntPtr.Zero:
                    {
                        string path = ModuleName(evt.ModuleBaseAddress);
                        // Attach/spawn replays deliver native (x64) modules first as
                        // sign-extended addresses; ntdll64 is the first/only native module
                        // resurfaced in a WOW64 session. GetModuleFileNameEx cannot read
                        // its name from a WOW64 target, so key on the address + MZ magic.
                        if (_nativeNtdllBase64 == 0 && evt.ModuleBaseAddress.ToInt64() < 0)
                        {
                            // The WOW64 debug replay sign-extends native x64 module bases
                            // to 32 bits (0xFFFFFFFF82C80000). Reconstruct the real base by
                            // OR-ing the low 32 bits into the native ASLR region (0x7FFx)
                            // and validating the MZ+image size in target memory.
                            uint low32 = (uint)evt.ModuleBaseAddress.ToInt64();
                            for (int h = 0; h < 5 && _nativeNtdllBase64 == 0; h++)
                            {
                                long cand = (long)((0x7FFBUL + (uint)h) << 32 | low32);
                                var buf = new byte[2];
                                if (!ReadProcessMemory(_processHandle, new IntPtr(cand), buf, 2)
                                    || buf[0] != 'M' || buf[1] != 'Z')
                                    continue;
                                uint size = PeExportReader.FindImageSize(_processHandle, new IntPtr(cand));
                                if (size >= 0x100000) // ntdll64 is multi-megabyte
                                {
                                    _nativeNtdllBase64 = cand;
                                    _sink.OnLog("info", $"native ntdll64 base = 0x{(ulong)_nativeNtdllBase64:X} size=0x{size:X}");
                                    // The 64-bit LdrLoadDll hook is the deterministic layer
                                    // for WOW64 component loads; arm it now that we know the
                                    // base (EnableFactoryArrest may have run before replay).
                                    ArmNativeLdrLoadDll64();
                                }
                            }
                            if (_nativeNtdllBase64 == 0)
                                _sink.OnLog("info", $"native LOAD_DLL 0x{(ulong)evt.ModuleBaseAddress.ToInt64():X} not ntdll64 (low32=0x{low32:X})");
                        }
                        _reportedModuleBases.Add(evt.ModuleBaseAddress);
                        if (IsUsableModulePath(path) || !_moduleByBase.ContainsKey(evt.ModuleBaseAddress))
                            _moduleByBase[evt.ModuleBaseAddress] = path;
                        _sink.OnModuleLoaded(path, evt.ModuleBaseAddress, 0);
                        break;
                    }

                case DebugEventType.EXIT_PROCESS_DEBUG_EVENT:
                    _sink.OnProcessExited(-1);
                    Detach(processExited: true);
                    return;
            }

            _sink.OnLog("mark", $"cont-try {evt.Type}");
            _events!.Continue(evt, handled: true);
            continued = true;
            _sink.OnLog("mark", $"cont-ok {evt.Type}");
        }
        catch (Exception ex)
        {
            _sink.OnLog("error", ex.ToString());
            if (!continued)
            {
                try { _events?.Continue(evt, handled: false); }
                catch (Exception continueError) { _sink.OnLog("error", continueError.ToString()); }
            }
        }
    }

    private void HandleException(DebugEvent evt)
    {
        LastExceptionCode = evt.ExceptionCode;
        LastExceptionAddress = evt.ExceptionAddress;

        // WOW64 x86 targets raise an INT3 through the debug-event translator as
        // STATUS_WX86_BREAKPOINT (0x4000001F), not STATUS_BREAKPOINT (0x80000003).
        if (evt.ExceptionCode == ExceptionCodes.EXCEPTION_BREAKPOINT ||
            evt.ExceptionCode == ExceptionCodes.WX86_BREAKPOINT)
        {
            // Every breakpoint on this address; the engine's own hook (if any) is the one the hook branches act on.
            var owners = _breakpoints.FindOwnersByAddress(evt.ExceptionAddress);
            var bp = owners.FirstOrDefault(o => o.Internal) ?? owners.FirstOrDefault();

            if (!_sessionOpenBreakpointSeen)
            {
                // Windows opens every debug session (DebugActiveProcess or
                // CreateProcess/DEBUG_PROCESS) with a session-open breakpoint for
                // the initial thread, delivered BEFORE any real code runs. Marking
                // it lets the loop count post-breakpoint quiet waits as "replay
                // drained" for the attach flow.
                _sessionOpenBreakpointSeen = true;
                _quietWaitRounds = 0;
                _sink.OnLog("diag", $"session-open breakpoint tid={evt.ThreadId} @0x{evt.ExceptionAddress.ToInt64():X}");
            }

            // Native event diagnostic (5c contract): every INT3/MBP stop records
            // pid, tid, exception code, exception address, the owning breakpoint
            // addresses and whether the address matched a registered breakpoint —
            // so a missed call can never be mistaken for an unrecognized INT3.
            bool matched = bp != null;
            _sink.OnLog("native",
                $"native pid={_processId} tid={evt.ThreadId} code=0x{evt.ExceptionCode:X8} " +
                $"addr=0x{evt.ExceptionAddress.ToInt64():X} matched={matched} " +
                $"bp={(matched ? $"{bp!.Id}@{string.Join("|", bp.Addresses.Select(a => $"0x{a.Address.ToInt64():X}"))}" : "-")}");

            if (bp != null && string.Equals(bp.FunctionName, "ldr-return", StringComparison.Ordinal))
            {
                // LdrLoadDll(component) returned: the component is fully mapped and
                // DllGetClassObject has NOT been called yet. Arrest the factory now.
                bool hasComponent = false;
                try { hasComponent = PeBModules().ContainsKey(_expectedComponentBase); } catch { }
                if (hasComponent)
                {
                    IntPtr target = new(_expectedComponentBase.ToInt64() + _componentExportRva);
                    bool ok = InstallAddressBreakpoint(target, "DllGetClassObject", internalHook: true);
                    _sink.OnLog("arrest", $"component base present; DllGetClassObject INT3 @0x{target.ToInt64():X} installed={ok}");
                    _breakpoints.RemoveByAddress(evt.ExceptionAddress);
                    _patcher?.Remove(evt.ExceptionAddress);
                }
                _events!.Continue(evt, handled: true);
                return;
            }

            if (bp != null && string.Equals(bp.FunctionName, "ldr-return64", StringComparison.Ordinal))
            {
                // 64-bit LdrLoadDll(component) returned: the WOW64 loader has mapped the
                // component into the 32-bit space. DllGetClassObject has NOT run yet.
                bool hasComponent = false;
                try { hasComponent = PeBModules().ContainsKey(_expectedComponentBase); } catch { }
                if (hasComponent)
                {
                    IntPtr target = new(_expectedComponentBase.ToInt64() + _componentExportRva);
                    bool ok = InstallAddressBreakpoint(target, "DllGetClassObject", internalHook: true);
                    _sink.OnLog("arrest", $"x64 loader returned; component base present; DllGetClassObject INT3 @0x{target.ToInt64():X} installed={ok}");
                    _breakpoints.RemoveByAddress(evt.ExceptionAddress);
                    _patcher?.Remove(evt.ExceptionAddress);
                }
                _events!.Continue(evt, handled: true);
                return;
            }

            if (bp != null && string.Equals(bp.FunctionName, "ldr-loaddll64", StringComparison.Ordinal))
            {
                // 64-bit ntdll!LdrLoadDll entry. A WOW64 dllhost loads the 32-bit
                // component through the NATIVE loader (comsvcs64 calls ntdll64), so the
                // 32-bit hook never fires. x64 args: r8=&UNICODE_STRING DllPath, [rsp]=ret.
                var ctx = ReadThreadContext64(evt.ThreadId);
                if (ctx != null && ctx.Rsp != 0)
                {
                    ulong ret = ReadU64(_processHandle, new IntPtr((long)ctx.Rsp));
                    if (ret != 0 && ctx.R8 != 0)
                    {
                        var us = new byte[16];
                        if (ReadProcessMemory(_processHandle, new IntPtr((long)ctx.R8), us, 16))
                        {
                            int len = BitConverter.ToUInt16(us, 0);
                            ulong buf = BitConverter.ToUInt64(us, 8);
                            if (buf != 0 && len > 0 && len <= 1040)
                            {
                                string name = ReadUnicode(_processHandle, new IntPtr((long)buf), len);
                                if (System.IO.Path.GetFileName(name).Equals(
                                    System.IO.Path.GetFileName(_componentDllPath),
                                    System.StringComparison.OrdinalIgnoreCase))
                                {
                                    InstallAddressBreakpoint(new IntPtr((long)ret), "ldr-return64", internalHook: true);
                                    _sink.OnLog("arrest", $"LdrLoadDll64({name}) ret=0x{ret:X} armed");
                                }
                            }
                        }
                    }
                }
                _events!.Continue(evt, handled: true);
                return;
            }

            if (bp != null && string.Equals(bp.FunctionName, "ldr-loaddll", StringComparison.Ordinal))
            {
                // LdrLoadDll entry. Inspect DllPath ([esp+12] -> UNICODE_STRING) so we arm
                // the one-shot return breakpoint ONLY for the component's own load, never a
                // shared loader caller path.
                var ctx = ReadThreadContext(evt.ThreadId);
                if (ctx != null && TryRead32(_processHandle, new IntPtr(ctx.Esp), out uint ret) && ret != 0)
                {
                    if (TryRead32(_processHandle, new IntPtr(ctx.Esp + 4 * 3), out uint dllPathPtr) && dllPathPtr != 0)
                    {
                        var us = new byte[8];
                        if (ReadProcessMemory(_processHandle, new IntPtr(dllPathPtr), us, 8))
                        {
                            int len = BitConverter.ToUInt16(us, 0);
                            uint buf = BitConverter.ToUInt32(us, 4);
                            if (buf != 0 && len > 0 && len <= 520)
                            {
                                string name = ReadUnicode(_processHandle, new IntPtr(buf), len);
                                if (System.IO.Path.GetFileName(name).Equals(
                                    System.IO.Path.GetFileName(_componentDllPath),
                                    System.StringComparison.OrdinalIgnoreCase))
                                {
                                    InstallAddressBreakpoint(new IntPtr(ret), "ldr-return", internalHook: true);
                                    _sink.OnLog("arrest", $"LdrLoadDll({name}) ret=0x{ret:X} armed");
                                }
                            }
                        }
                    }
                }
                _events!.Continue(evt, handled: true);
                return;
            }

            if (bp != null)
            {
                ClearStepPatches();
                _componentThreadId = evt.ThreadId;
                _sink.OnLog("bp", DescribeBreakpointHit(bp, evt));
                if (owners.Count > 1)
                    _sink.OnLog("bp", $"  {owners.Count} breakpoints share this address: {string.Join(", ", owners.Select(o => o.Id))}");

                // Decoding the top frame (symbols, Me, arguments, arrays) costs about 50 ms; a hit with a condition
                // and a logpoint, or several owners, must pay it once, not once per expression.
                StackFrame? hitFrame = null;
                bool hitFrameRead = false;
                StackFrame? HitFrame()
                {
                    if (hitFrameRead) return hitFrame;
                    hitFrameRead = true;
                    try
                    {
                        var stack = GetStackTrace(HitProvider, evt.ThreadId, evt.ExceptionAddress, maxFrames: 1, keepProviders: true);
                        hitFrame = stack.Count > 0 ? stack[0] : null;
                    }
                    catch (Exception ex)
                    {
                        _sink.OnLog("bp", $"  frame decode for condition/logpoint failed: {ex.Message}");
                    }
                    return hitFrame;
                }

                var decision = BreakpointHitPolicy.Decide(
                    owners,
                    owner =>
                    {
                        bool passes = EvaluateBreakpointCondition(owner.Condition!, HitFrame, out string? error);
                        if (!passes) _sink.OnLog("bp", $"  condition '{owner.Condition}' evaluated to False on {owner.Id}");
                        return (passes, error);
                    },
                    (owner, expr) => EvaluateForLogpoint(expr, HitFrame));

                foreach (var (logId, logMessage) in decision.Logs)
                    _sink.OnLogpoint(logId, logMessage, evt.ThreadId);

                if (!decision.Stop)
                {
                    RewindAndSingleStep(evt.ExceptionAddress, evt);
                    _events!.Continue(evt, handled: true);
                    return;
                }

                if (decision.ConditionError != null)
                    _sink.OnConditionError(decision.StopBreakpointId ?? bp.Id, decision.Condition ?? string.Empty, decision.ConditionError);
                _sink.OnStopped(StopReason.Breakpoint, evt.ThreadId, evt.ExceptionAddress);

                // Freeze the target here: do NOT continue until the client asks.
                _resumeGate.Reset();
                WaitForResume();

                if (_stopRequested)
                {
                    // Detaching while parked after the INT3: restore every original byte and
                    // re-execute the patched instruction instead of single-stepping.
                    ReleaseThreadFromBreakpoint(evt);
                    _events!.Continue(evt, handled: true);
                    return;
                }

                var mode = (StepMode)Interlocked.Exchange(ref _stepRequested, 0);
                if (mode != StepMode.None)
                {
                    _steppingThreadId = evt.ThreadId;
                    _pendingStepMode = mode;
                    if (mode == StepMode.Instruction || !ArmSourceStepTargets(evt.ThreadId, evt.ExceptionAddress, mode))
                        Interlocked.Exchange(ref _stepAfterSingleStep, 1);
                }
                RewindAndSingleStep(evt.ExceptionAddress, evt);
                _events!.Continue(evt, handled: true);
                return;
            }

            if (TryResolveStepPatch(evt.ExceptionAddress, out var stepTarget))
            {
                if (evt.ThreadId != _steppingThreadId)
                {
                    // Another thread hit our temporary step patch: restore the byte, rewind
                    // that thread, single-step it, and re-arm the step patch in SINGLE_STEP.
                    _patcher?.Remove(stepTarget);
                    _foreignStepRearmAddress = stepTarget;
                    var ctx = ReadThreadContext(evt.ThreadId);
                    if (ctx != null)
                        UpdateThreadContext(evt.ThreadId, eip: (uint)stepTarget.ToInt64(), eflags: ctx.EFlags | 0x100);
                    _events!.Continue(evt, handled: true);
                    return;
                }

                ClearStepPatches();
                var stepCtx = ReadThreadContext(evt.ThreadId);
                if (stepCtx != null)
                    UpdateThreadContext(evt.ThreadId, eip: (uint)stepTarget.ToInt64(), eflags: stepCtx.EFlags & ~0x100u);

                _sink.OnStopped(StopReason.Step, evt.ThreadId, stepTarget);
                _resumeGate.Reset();
                WaitForResume();

                if (_stopRequested)
                {
                    _patcher?.RemoveAll();
                    _events!.Continue(evt, handled: true);
                    return;
                }

                var nextMode = (StepMode)Interlocked.Exchange(ref _stepRequested, 0);
                if (nextMode != StepMode.None)
                {
                    _steppingThreadId = evt.ThreadId;
                    _pendingStepMode = nextMode;
                    if (nextMode == StepMode.Instruction || !ArmSourceStepTargets(evt.ThreadId, stepTarget, nextMode))
                    {
                        ArmSingleStep(evt.ThreadId);
                        Interlocked.Exchange(ref _stepAfterSingleStep, 1);
                    }
                }
                _events!.Continue(evt, handled: true);
                return;
            }

            if (Interlocked.Exchange(ref _pauseRequested, 0) != 0)
            {
                _sink.OnStopped(StopReason.Pause, evt.ThreadId, evt.ExceptionAddress);
                _resumeGate.Reset();
                WaitForResume();
                _events!.Continue(evt, handled: true);
                return;
            }

            // foreign INT3 (new thread / process start stub)
            _sink.OnLog("diag", $"foreign-INT3 0x{evt.ExceptionCode:X8} @0x{evt.ExceptionAddress.ToInt64():X} firstChance={evt.FirstChance}");
            _events!.Continue(evt, handled: true);
            return;
        }

        // WOW64 x86 targets deliver single-step completion as STATUS_WX86_SINGLE_STEP
        // (0x4000001E), not STATUS_SINGLE_STEP (0x80000004).
        if (evt.ExceptionCode == ExceptionCodes.EXCEPTION_SINGLE_STEP ||
            evt.ExceptionCode == ExceptionCodes.WX86_SINGLE_STEP)
        {
            if (!_stopRequested) ReapplyPatches();
            lock (_liftedForStep) _liftedForStep.Clear();
            if (!_stopRequested && _foreignStepRearmAddress is { } rearm && _stepPatches.Contains(rearm))
            {
                _foreignStepRearmAddress = null;
                if (_patcher != null && !_patcher.IsPatched(rearm))
                    _patcher.Install(rearm);
            }

            if (Interlocked.Exchange(ref _stepAfterSingleStep, 0) != 0)
            {
                ClearStepPatches();
                _sink.OnStopped(StopReason.Step, evt.ThreadId, evt.ExceptionAddress);
                _resumeGate.Reset();
                WaitForResume();

                var nextMode = !_stopRequested
                    ? (StepMode)Interlocked.Exchange(ref _stepRequested, 0)
                    : StepMode.None;
                if (nextMode != StepMode.None)
                {
                    _steppingThreadId = evt.ThreadId;
                    _pendingStepMode = nextMode;
                    if (nextMode == StepMode.Instruction || !ArmSourceStepTargets(evt.ThreadId, evt.ExceptionAddress, nextMode))
                    {
                        ArmSingleStep(evt.ThreadId);
                        Interlocked.Exchange(ref _stepAfterSingleStep, 1);
                    }
                }
            }

            if (_stopRequested) _patcher?.RemoveAll();
            _events!.Continue(evt, handled: true);
            return;
        }

        // First-chance exceptions other than ours: surface but let the program handle them.
        if (evt.FirstChance)
        {
            string? errName = Vb6RuntimeError.Describe(evt.ExceptionCode);
            _sink.OnLog(errName != null ? "comerr" : "warn",
                $"first-chance 0x{evt.ExceptionCode:X8} at 0x{evt.ExceptionAddress.ToInt64():X}{(errName is null ? "" : $" ({errName})")}");
        }
        _events!.Continue(evt, handled: false);
    }

    /// <summary>
    /// Install a breakpoint at a raw target address (no symbol resolution).
    /// Used by the E2E harness to patch an exported entry point the moment its
    /// module loads. Returns false if the address is already claimed.
    /// </summary>
    public bool InstallAddressBreakpoint(IntPtr address, string? tag = null, bool internalHook = false)
    {
        if (_patcher == null) return false;
        if (!internalHook && _breakpoints.FindByAddress(address) != null) return true;
        var bp = _breakpoints.AddFunctionBreakpoint(tag ?? $"0x{address.ToInt64():X}", internalHook: internalHook);
        if (!_breakpoints.ResolveAddress(bp.Id, address)) return false;
        return _patcher.Install(address);
    }

    /// <summary>Dump the full target module list (base=name) to the sink's log.</summary>
    public void DumpModuleSnapshot()
    {
        try
        {
            foreach (var kv in SnapshotModules())
                _sink.OnLog("mod", $"0x{kv.Key.ToInt64():X8}=>{kv.Value}");
        }
        catch (Exception ex)
        {
            _sink.OnLog("error", $"DumpModuleSnapshot: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Deterministic first-activation arrest. Installs a breakpoint at the target's
    /// ntdll!LdrLoadDll; when the call returns (module mapped, DllGetClassObject not
    /// yet called) and the expected fixed base is present in the PEB module list, the
    /// INT3 at base+rva is written. This catches the FIRST DllGetClassObject call
    /// without relying on poll timing.
    /// </summary>
    public bool EnableFactoryArrest(uint expectedComponentBase, string componentDllPath, int componentExportRva)
    {
        _expectedComponentBase = new IntPtr(expectedComponentBase);
        _componentDllPath = componentDllPath;
        _componentExportRva = componentExportRva;

        uint ntdllBase = 0;
        try
        {
            // PEB walk is authoritative for the 32-bit module set; ntdll is the
            // highest-address module in a WOW64 process (0x771C0000 on this box).
            var modules = PeBModules();
            if (modules.Keys.Count > 0)
                ntdllBase = (uint)modules.Keys.Max(k => k.ToInt64());
        }
        catch { }

        if (ntdllBase == 0 && _moduleByBase.Keys.Count > 0)
            ntdllBase = (uint)_moduleByBase.Keys.Max(k => k.ToInt64()); // best-effort

        string sysWow = System.Environment.GetFolderPath(System.Environment.SpecialFolder.SystemX86);
        uint rva = PeExportReader.FindExportRva(System.IO.Path.Combine(sysWow, "ntdll.dll"), "LdrLoadDll");
        IntPtr target = new(ntdllBase + rva);
        _sink.OnLog("arrest", $"ntdll base=0x{ntdllBase:X} LdrLoadDll rva=0x{rva:X} target=0x{target.ToInt64():X}");
        bool installed32 = ntdllBase != 0 && InstallAddressBreakpoint(target, "ldr-loaddll", internalHook: true);

        // WOW64 component loads run through the NATIVE (x64) ntdll!LdrLoadDll on the
        // 64-bit loader thread, so the 32-bit hook above rarely fires. Arm the x64 one
        // against ntdll64 (System32) — resolved from the debugger's native-module replay.
        bool installed64 = ArmNativeLdrLoadDll64();
        return installed32 || installed64;
    }

    private bool ArmNativeLdrLoadDll64()
    {
        if (_nativeNtdllBase64 == 0) return false;

        var mz = new byte[2];
        if (!ReadProcessMemory(_processHandle, new IntPtr(_nativeNtdllBase64), mz, 2) || mz[0] != 'M' || mz[1] != 'Z')
        {
            _sink.OnLog("arrest", $"ntdll64 base 0x{_nativeNtdllBase64:X} failed MZ check; skipping x64 hook");
            return false;
        }

        uint rva64 = PeExportReader.FindExportRva(System.IO.Path.Combine(System.Environment.SystemDirectory, "ntdll.dll"), "LdrLoadDll");
        if (rva64 == 0) { _sink.OnLog("arrest", "cannot resolve LdrLoadDll in System32 ntdll; skipping x64 hook"); return false; }

        IntPtr target64 = new(_nativeNtdllBase64 + rva64);
        bool ok = InstallAddressBreakpoint(target64, "ldr-loaddll64", internalHook: true);
        _sink.OnLog("arrest", $"ntdll64 base=0x{(ulong)_nativeNtdllBase64:X} LdrLoadDll rva=0x{rva64:X} target=0x{target64.ToInt64():X} installed={ok}");
        return ok;
    }

    /// <summary>Tight-poll hunter (fallback to the loader arrest): walk the target's PEB
    /// module list and install the INT3 at base+rva the moment the expected fixed base
    /// appears. Racy by nature; kept as a best-effort second layer.
    /// </summary>
    public bool TryInstallBreakpointOnModule(uint expectedBase, int exportRva, out IntPtr targetBase, out IntPtr targetAddress)
    {
        targetBase = new IntPtr(expectedBase);
        targetAddress = new IntPtr(expectedBase + (uint)exportRva);
        if (_patcher == null) return false;

        if (!PeBModules().ContainsKey(targetBase)) return false;

        bool ok = InstallAddressBreakpoint(targetAddress, "DllGetClassObject", internalHook: true);
        _sink.OnLog("hunter", $"base=0x{targetBase.ToInt64():X} present; target=0x{targetAddress.ToInt64():X} installed={ok}");
        return ok;
    }

    /// <summary>Read-only memory dump of the target, bounded to 4 KB.</summary>
    public byte[]? ReadTargetMemory(IntPtr address, int length)
    {
        if (_processHandle == IntPtr.Zero || length <= 0) return null;
        var buffer = new byte[Math.Min(length, 4096)];
        return Kernel32.ReadProcessMemory(_processHandle, address, buffer, (nuint)buffer.Length, out var read) && read > 0
            ? buffer[..(int)read]
            : null;
    }

    /// <summary>Tell the engine it may resume the frozen target.</summary>
    public void Resume()
    {
        Interlocked.Exchange(ref _stepRequested, 0);
        Interlocked.Exchange(ref _stepAfterSingleStep, 0);
        _pendingStepMode = StepMode.None;
        _resumeGate.Set();
    }

    public void Step() => Step(StepMode.Instruction);

    /// <summary>
    /// True when <paramref name="pc"/> lies inside the image of the debugged component. A stop outside it (the caller in a
    /// runtime or another component without symbols) has no source line to step from, and stepping from there would
    /// single-step through system code.
    /// </summary>
    public bool IsInComponentImage(IntPtr pc)
    {
        if (ComponentModule is not { } component || _processHandle == IntPtr.Zero) return false;
        uint size = PeExportReader.FindImageSize(_processHandle, component.BaseAddress);
        long start = component.BaseAddress.ToInt64(), at = pc.ToInt64();
        return size > 0 && at >= start && at < start + size;
    }

    public void Step(StepMode mode)
    {
        _pendingStepMode = mode;
        Interlocked.Exchange(ref _stepRequested, (int)mode);
        _resumeGate.Set();
    }

    public bool Pause()
    {
        if (_processHandle == IntPtr.Zero || _processId == 0)
            return false;

        Interlocked.Exchange(ref _pauseRequested, 1);
        if (Kernel32.DebugBreakProcess(_processHandle))
            return true;

        Interlocked.Exchange(ref _pauseRequested, 0);
        return false;
    }

    // Symbol providers kept across breakpoint hits (opening a PDB through DIA is most of the cost of a hit with a
    // condition or logpoint). Used only on the engine thread, released on rebase and on dispose.
    private readonly Dictionary<string, ISymbolProvider> _hitProviders = new(StringComparer.OrdinalIgnoreCase);

    private ISymbolProvider HitProvider(string path)
    {
        if (_hitProviders.TryGetValue(path, out var cached) && cached.IsLoaded) return cached;
        cached?.Dispose();
        var created = _symbolProviderFactory(path);
        _hitProviders[path] = created;
        return created;
    }

    private void DisposeHitProviders()
    {
        foreach (var provider in _hitProviders.Values)
        {
            try { provider.Dispose(); } catch { }
        }
        _hitProviders.Clear();
    }

    public IReadOnlyList<StackFrame> GetStackTrace(
        Func<string, ISymbolProvider> providerFactory,
        uint threadId,
        IntPtr instructionPointer,
        int maxFrames = 64,
        bool keepProviders = false)
    {
        if (_processHandle == IntPtr.Zero)
            return Array.Empty<StackFrame>();

        _sink.OnLog("trace", $"stack: reading context of thread {threadId}");
        var context = ReadThreadContext(threadId);
        _sink.OnLog("trace", $"stack: context {(context == null ? "unavailable" : "read")}");
        if (context == null)
        {
            return new[]
            {
                new StackFrame
                {
                    ReturnAddress = IntPtr.Zero,
                    FramePointer = IntPtr.Zero,
                    StackPointer = IntPtr.Zero,
                    FunctionName = $"0x{instructionPointer.ToInt64():X}",
                    UnavailableReason = "context-unavailable",
                }
            };
        }

        // The top stack PC is the stopped thread's EIP, NOT the exception address.
        // For an INT3 stop the exception is raised AT the patched instruction but
        // EIP already sits one byte past it (post-INT3); walking from the exception
        // address makes the top frame resolve to the function start and defeats
        // entry-break detection. The exception address stays for diagnostics.
        IntPtr stackPc = new((long)context.Eip);

        if (_moduleByBase.Count == 0)
        {
            try { RefreshModules(); } catch { }
        }

        if (ComponentModule is { } component && IsUsableModulePath(component.Path))
            _moduleByBase[component.BaseAddress] = component.Path;

        var providers = new Dictionary<string, ISymbolProvider?>(StringComparer.OrdinalIgnoreCase);
        bool resolutionDiagnosticWritten = false;
        StackFrameSymbol? Resolve(IntPtr address)
        {
            long value = address.ToInt64();
            bool matchedModule = false;
            // An address belongs to the nearest module at or below it. Walking every lower module (the old
            // behaviour) opened a symbol provider per loaded DLL for each frame outside the component:
            // 53 opens, minutes of work, with the target frozen. It also pushed non-VB6 images at DIA.
            foreach (var module in NearestModuleAtOrBelow(value))
            {
                long baseAddress = module.Key.ToInt64();
                long delta = value - baseAddress;
                if (delta < 0 || delta > uint.MaxValue)
                    continue;
                matchedModule = true;

                // VB6-only: the PDB is opened for a real VB6 image and nothing else.
                if (!IsSymbolCandidate(module.Value))
                {
                    if (!resolutionDiagnosticWritten)
                    {
                        _sink.OnLog("trace", $"stack: no symbols for {Path.GetFileName(module.Value)} (not a VB6 image on disk)");
                        resolutionDiagnosticWritten = true;
                    }
                    continue;
                }

                if (!providers.TryGetValue(module.Value, out var symbols))
                {
                    _sink.OnLog("trace", $"stack: opening symbols for {Path.GetFileName(module.Value)}");
                    try { symbols = providerFactory(module.Value); _sink.OnLog("trace", $"stack: symbols opened loaded={symbols?.IsLoaded}"); }
                    catch (Exception ex)
                    {
                        symbols = null;
                        if (!resolutionDiagnosticWritten)
                        {
                            _sink.OnLog("vars", $"symbol-provider-failed module={module.Value} rva=0x{delta:X} " +
                                $"error={ex.GetType().Name}: {ex.Message}");
                            resolutionDiagnosticWritten = true;
                        }
                    }
                    providers[module.Value] = symbols;
                }

                if (symbols?.IsLoaded != true && !IsUsableModulePath(module.Value))
                {
                    try
                    {
                        var retry = providerFactory(module.Value);
                        if (!ReferenceEquals(retry, symbols))
                            symbols?.Dispose();
                        symbols = retry;
                        providers[module.Value] = symbols;
                    }
                    catch (Exception ex)
                    {
                        if (!resolutionDiagnosticWritten)
                        {
                            _sink.OnLog("vars", $"symbol-provider-retry-failed module={module.Value} " +
                                $"rva=0x{delta:X} error={ex.GetType().Name}: {ex.Message}");
                            resolutionDiagnosticWritten = true;
                        }
                    }
                }

                if (symbols?.IsLoaded != true)
                {
                    if (!resolutionDiagnosticWritten)
                    {
                        _sink.OnLog("vars", $"symbol-provider-unloaded module={module.Value} rva=0x{delta:X}");
                        resolutionDiagnosticWritten = true;
                    }
                    continue;
                }

                try
                {
                    var function = symbols.FindFunctionByRva((ulong)delta);
                    if (function == null)
                    {
                        var knownBreakpoint = _breakpoints.FindOwnersByAddress(address).FirstOrDefault(b => b.Kind == BreakpointKind.Function);
                        if (knownBreakpoint?.Kind == BreakpointKind.Function &&
                            !string.IsNullOrWhiteSpace(knownBreakpoint.FunctionName) &&
                            ComponentModule is { } componentModule &&
                            componentModule.BaseAddress == module.Key &&
                            knownBreakpoint.Addresses.Count > 0)
                        {
                            var target = knownBreakpoint.Addresses
                                .OrderBy(candidate => Math.Abs(candidate.Address.ToInt64() - value))
                                .First();
                            ulong functionStartRva = (ulong)(target.Address.ToInt64() - baseAddress);
                            return new StackFrameSymbol(
                                knownBreakpoint.FunctionName!,
                                string.Empty,
                                0,
                                (ulong)delta,
                                functionStartRva,
                                symbols);
                        }

                        if (!resolutionDiagnosticWritten)
                        {
                            _sink.OnLog("vars", $"symbol-function-miss module={module.Value} rva=0x{delta:X}");
                            resolutionDiagnosticWritten = true;
                        }
                        continue;
                    }

                    var line = symbols.ResolveLineByRva((ulong)delta);
                    return new StackFrameSymbol(
                        function.Name,
                        line?.File ?? string.Empty,
                        line?.Line ?? 0,
                        (ulong)delta,
                        function.RelativeVirtualAddress,
                        symbols);
                }
                catch (Exception ex)
                {
                    if (!resolutionDiagnosticWritten)
                    {
                        _sink.OnLog("vars", $"symbol-function-error module={module.Value} rva=0x{delta:X} " +
                            $"error={ex.GetType().Name}: {ex.Message}");
                        resolutionDiagnosticWritten = true;
                    }
                    continue;
                }
            }

            if (!matchedModule && !resolutionDiagnosticWritten)
            {
                _sink.OnLog("vars", $"symbol-module-miss address=0x{value:X} " +
                    $"modules={string.Join(",", _moduleByBase.Select(pair => $"0x{pair.Key.ToInt64():X}:{Path.GetFileName(pair.Value)}"))}");
                resolutionDiagnosticWritten = true;
            }
            return null;
        }

        try
        {
            using var memory = new ProcessMemoryReader(
                _processHandle,
                targetPointerSize: IsWow64Target ? 4 : IntPtr.Size);
            _sink.OnLog("trace", $"stack: walking up to {maxFrames} frames from 0x{stackPc.ToInt64():X}");
            bool topAtEntry = false;
            if (Resolve(stackPc) is { FunctionStartRva: not 0 } topSymbol)
            {
                byte? byteBefore = null;
                try { byteBefore = memory.ReadBytes(new IntPtr(stackPc.ToInt64() - 1), 1)[0]; }
                catch { /* unreadable: treat as no INT3 */ }
                topAtEntry = EntryFrameDetector.IsAtEntry(topSymbol.Rva, topSymbol.FunctionStartRva, byteBefore);
            }
            var frames = new StackWalker(memory, Resolve).Walk(
                stackPc,
                new IntPtr((long)context.Ebp),
                new IntPtr((long)context.Esp),
                maxFrames,
                topAtEntry);
            _sink.OnLog("trace", $"stack: walked {frames.Count} frames");

            // Second pass: populate parameters/locals from the symbol tables and
            // live target memory. The providers are cached per module.
            bool isTop = true;
            foreach (var frame in frames)
            {
                var symbol = Resolve(frame.InstructionPointer);
                if (symbol?.Provider is { IsLoaded: true } provider && frame.FunctionStartRva != 0)
                {
                    try
                    {
                        _sink.OnLog("trace", $"stack: reading variables of {frame.FunctionName}");
                        var inspection = PopulateFrameVariables(frame, provider, memory, context, isTop);
                        _sink.OnLog("trace", $"stack: variables of {frame.FunctionName} read");
                        if (isTop && inspection is { } insp)
                        {
                            _sink.OnLog("vars",
                                $"pc=0x{instructionPointer.ToInt64():X} eip=0x{context.Eip:X} ebp=0x{context.Ebp:X} " +
                                $"esp=0x{context.Esp:X} ecx=0x{context.Ecx:X} edx=0x{context.Edx:X} " +
                                $"instrRva=0x{frame.Rva:X} fnStart=0x{frame.FunctionStartRva:X} " +
                                $"entryBreak={frame.IsEntryBreak} symbol={frame.FunctionName} " +
                                $"class={insp.Class ?? "none"} members={insp.MemberCount} " +
                                $"params={insp.ParsedParams}/{insp.DecodedParams} " +
                                $"locals={insp.ParsedLocals}/{insp.DecodedLocals} " +
                                $"me={insp.MeUnavailable ?? "ok"}");

                            if (frame.MeObject == null && frame.Parameters.Count == 0 && frame.Locals.Count == 0)
                                frame.UnavailableReason ??= insp.MeUnavailable ?? "no-locations";
                        }
                    }
                    catch (Exception ex)
                    {
                        if (isTop) frame.UnavailableReason ??= $"{ex.GetType().Name}: {ex.Message}";
                        _sink.OnLog("vars", $"{frame.FunctionName}: {ex.GetType().Name}: {ex.Message}");
                    }
                }
                else if (isTop)
                {
                    frame.UnavailableReason ??= "no-symbol";
                }
                isTop = false;
            }

            // module variables do not belong to a frame: every frame can evaluate them (conditions, evaluate on an outer frame)
            var moduleVariables = frames.Select(f => f.ModuleVariables).FirstOrDefault(v => v.Count > 0);
            if (moduleVariables != null)
                foreach (var frame in frames) frame.ModuleVariables = moduleVariables;

            return frames;
        }
        finally
        {
            if (!keepProviders)
            {
                foreach (var symbols in providers.Values)
                    symbols?.Dispose();
            }
        }
    }

    /// <summary>
    /// Decode parameters and locals for a stopped frame. On the top frame we may be
    /// stopped at the function entry (INT3 replaced the first byte): the prologue
    /// never ran, so EBP is still the CALLER's frame, EIP is one byte into the
    /// function, and stack parameters live at [ESP+4..] instead of [EBP+8..]. The
    /// `this`/Me pointer for a VB6/C++ method is a register parameter (ECX).
    /// </summary>
    private FrameInspection? PopulateFrameVariables(
        StackFrame frame,
        ISymbolProvider provider,
        ProcessMemoryReader memory,
        CpuContext ctx,
        bool isTop)
    {
        // Parameter/local/class-parent lookups are anchored to the CONTAINING
        // function start, never inferred from the stop PC (which is start+1 at an
        // entry break). frame.Rva stays the instruction RVA for source lines.
        ulong functionStartRva = frame.FunctionStartRva != 0 ? frame.FunctionStartRva : frame.Rva;
        var parameterSymbols = provider.FindParametersByRva(functionStartRva) ?? Array.Empty<ParameterSymbol>();
        var localSymbols = provider.FindLocalsByRva(functionStartRva) ?? Array.Empty<LocalSymbol>();

        // VB6 PDBs name locals but do not carry usable types; recover them from the source.
        IReadOnlyDictionary<string, DeclaredVariable>? declarations = null;
        if (DeclarationResolver != null && !string.IsNullOrWhiteSpace(frame.SourceFile))
        {
            try { declarations = DeclarationResolver(frame.SourceFile, frame.FunctionName); }
            catch (Exception ex) { _sink.OnLog("vars", $"declaration-resolver failed: {ex.Message}"); }
        }
        int classSeparator = frame.FunctionName.IndexOf("::", StringComparison.Ordinal);
        string? frameClassName = classSeparator > 0 ? frame.FunctionName[..classSeparator] : null;

        // Entry detection happens once, in GetStackTrace (EntryFrameDetector): an INT3 stop at
        // functionStart + 1, or a step stop exactly at functionStart. The walker flagged the frame.
        bool entryBreak = isTop && frame.IsEntryBreak;

        long ebp = frame.FramePointer.ToInt64();
        long esp = isTop ? ctx.Esp : frame.StackPointer.ToInt64();

        // The `this`/Me pointer: an explicit typed `this` parameter/local wins; for
        // an entry break ECX is provably the this pointer.
        IntPtr thisPointer = IntPtr.Zero;
        if (isTop && entryBreak && ctx.Ecx != 0)
            thisPointer = new IntPtr(ctx.Ecx);

        int decodedParamCount = 0;
        var decodedParams = new List<ParameterInfo>(parameterSymbols.Count);
        int stackParamIndex = 0;
        foreach (var symbol in parameterSymbols)
        {
            if (symbol.IsInRegister)
            {
                string? registerName = symbol.RegisterId == 1 ? "ecx" : symbol.RegisterId == 2 ? "edx" : null;
                Vb6Value? value = null;
                string? note = null;
                if (registerName == null)
                {
                    note = $"register symbol with unhandled RegisterId ({symbol.RegisterId})";
                }
                else if (!isTop)
                {
                    note = "register only valid on the top frame";
                }
                else
                {
                    uint registerValue = registerName == "ecx" ? ctx.Ecx : ctx.Edx;
                    value = registerValue == 0
                        ? null
                        : Vb6Value.Create(Vb6DataType.Object, new IntPtr(registerValue), BitConverter.GetBytes(registerValue));
                    if (value == null)
                        note = "register holds Nothing (0)";
                    else
                        decodedParamCount++;
                }

                if (isTop && registerName == "ecx" && value is { Raw: IntPtr thisPtr } && thisPtr != IntPtr.Zero &&
                    !string.IsNullOrWhiteSpace(symbol.TypeName))
                {
                    thisPointer = thisPtr;
                }

                decodedParams.Add(new ParameterInfo
                {
                    Name = symbol.Name,
                    DataType = symbol.DataType,
                    TypeName = symbol.TypeName,
                    Value = value,
                    Register = registerName,
                    IsByRef = symbol.DerefCount > 0,
                    Note = note,
                });
                continue;
            }

            IntPtr slot = isTop && entryBreak
                ? new IntPtr(esp + 4 + stackParamIndex * 4)
                : new IntPtr(ebp + symbol.Offset);
            stackParamIndex++;
            var (paramType, paramTypeName, paramDeref) = ApplyDeclaration(
                symbol.Name, symbol.DataType, symbol.TypeName, symbol.DerefCount, true, declarations, frameClassName);

            if (isTop && entryBreak && string.Equals(symbol.Name, "Me", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var stackObject = memory.ReadPointer(slot);
                    if (stackObject != IntPtr.Zero)
                        thisPointer = stackObject;
                }
                catch
                {
                    // Keep the register-derived candidate if the stack slot is unreadable.
                }
            }

            Vb6Value? decodedValue = memory.TryReadVb6Value(slot, paramType, paramDeref, out string? error);
            if (decodedValue is { Raw: IntPtr objP } && objP != IntPtr.Zero &&
                !string.IsNullOrWhiteSpace(symbol.TypeName) && symbol.DerefCount == 0)
            {
                thisPointer = objP;
            }
            if (decodedValue != null) decodedParamCount++;

            Vb6ObjectRef? paramMembers = decodedValue is { Raw: IntPtr paramObjPtr } && paramObjPtr != IntPtr.Zero &&
                !string.IsNullOrWhiteSpace(paramTypeName) &&
                !string.Equals(paramTypeName, "Object", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(paramTypeName, "Variant", StringComparison.OrdinalIgnoreCase)
                ? DecodeObjectMembers(provider, memory, paramObjPtr, paramTypeName)
                : (decodedValue?.Raw as Vb6ArrayInfo)?.AsObjectRef();

            decodedParams.Add(new ParameterInfo
            {
                Name = symbol.Name,
                DataType = paramType,
                TypeName = paramTypeName,
                Value = decodedValue,
                Address = slot,
                IsByRef = symbol.DerefCount > 0,
                Note = decodedValue == null ? error : null,
                ObjectMembers = paramMembers,
            });
        }
        frame.Parameters = decodedParams;

        int decodedLocalCount = 0;
        var decodedLocals = new List<LocalInfo>(localSymbols.Count);
        var argumentsFromLocals = new List<ParameterInfo>();
        foreach (var symbol in localSymbols)
        {
            // VB6 PDBs list procedure arguments as locals. A positive EBP offset is an argument by
            // construction ([EBP+4] is the return address); Me stays in Locals because it drives `this`.
            if (ArgumentSlotDecoder.IsArgumentSlot(symbol))
            {
                var argument = DecodeArgumentSlot(symbol, provider, memory, declarations, frameClassName, ebp, esp, isTop && entryBreak);
                argumentsFromLocals.Add(argument);
                if (argument.Value != null) decodedParamCount++;
                continue;
            }

            // At the entry the frame is not built, so locals are unavailable. Me is the first stack argument, which
            // is at [ESP+4] there (it is [EBP+8] afterwards), so it stays readable: a function breakpoint or a
            // Step Into stop shows the object it entered.
            bool isMeSlot = string.Equals(symbol.Name, "Me", StringComparison.OrdinalIgnoreCase);
            if (isTop && entryBreak && !isMeSlot)
            {
                decodedLocals.Add(new LocalInfo
                {
                    Name = symbol.Name,
                    DataType = symbol.DataType,
                    Note = "unavailable at the procedure entry (frame not built yet)",
                    IsByRef = symbol.DerefCount > 0,
                });
                continue;
            }

            IntPtr slot = isTop && entryBreak
                ? new IntPtr(esp + 4 + (symbol.Offset - 8))
                : new IntPtr(ebp + symbol.Offset);
            // A fixed-size array, a fixed-length string or a user-defined Type is stored inline in the frame; the PDB cannot say so.
            if (!isMeSlot && declarations != null && declarations.TryGetValue(symbol.Name, out var declaredLocal) &&
                Vb6SourceObjectLayoutProvider.DescribeInline(declaredLocal, TypeResolver) is { } inlineSymbol)
            {
                var inlineLocal = memory.DecodeInlineMember(slot, inlineSymbol);
                if (inlineLocal.Value != null) decodedLocalCount++;
                decodedLocals.Add(inlineLocal);
                continue;
            }
            var (localType, localTypeName, localDeref) = ApplyDeclaration(
                symbol.Name, symbol.DataType, symbol.TypeName, symbol.DerefCount, false, declarations, frameClassName);
            Vb6Value? decodedLocal = memory.TryReadVb6Value(slot, localType, localDeref, out string? error);
            if (decodedLocal?.Raw is Vb6ArrayInfo localArray && declarations != null && declarations.TryGetValue(symbol.Name, out var declaredArray) &&
                Vb6SourceObjectLayoutProvider.DescribeUdtElement(declaredArray, TypeResolver) is { } localElement)
                decodedLocal = Vb6Value.Create(Vb6DataType.Array, memory.DecodeUdtElements(localArray, localElement.Members, localElement.Size, declaredArray.TypeName), decodedLocal.SampleBytes);
            if (decodedLocal is { Raw: IntPtr localThis } && localThis != IntPtr.Zero &&
                (string.Equals(symbol.Name, "this", StringComparison.OrdinalIgnoreCase) ||
                 (isTop && string.Equals(symbol.Name, "Me", StringComparison.OrdinalIgnoreCase))))
            {
                thisPointer = localThis;
            }
            if (decodedLocal != null) decodedLocalCount++;

            Vb6ObjectRef? localMembers = decodedLocal is { Raw: IntPtr localObjPtr } && localObjPtr != IntPtr.Zero &&
                !string.IsNullOrWhiteSpace(localTypeName) &&
                !string.Equals(localTypeName, "Object", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(localTypeName, "Variant", StringComparison.OrdinalIgnoreCase)
                ? DecodeObjectMembers(provider, memory, localObjPtr, localTypeName)
                : (decodedLocal?.Raw as Vb6ArrayInfo)?.AsObjectRef();

            decodedLocals.Add(new LocalInfo
            {
                Name = symbol.Name,
                DataType = localType,
                TypeName = localTypeName,
                Value = decodedLocal,
                Address = slot,
                IsByRef = symbol.DerefCount > 0,
                Note = decodedLocal == null ? error : null,
                ObjectMembers = localMembers,
            });
        }
        // A Static local is not in the PDB (nowhere to read it from). Say so instead of leaving it out.
        if (declarations != null)
        {
            var known = new HashSet<string>(decodedLocals.Select(l => l.Name).Concat(decodedParams.Select(p => p.Name)).Concat(argumentsFromLocals.Select(p => p.Name)),
                StringComparer.OrdinalIgnoreCase);
            foreach (var declared in declarations.Values.Where(d => d.IsStatic && !known.Contains(d.Name)))
                decodedLocals.Add(new LocalInfo
                {
                    Name = declared.Name, DataType = declared.IsArray ? Vb6DataType.Array : declared.DataType, TypeName = declared.TypeName,
                    Note = "Static local: the PDB does not record where it is stored, so its value is not available", CheckLayout = false,
                });
        }
        if (isTop)
        {
            try { frame.ModuleVariables = DecodeModuleVariables(provider, memory); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException)
            {
                _sink.OnLog("vars", $"module variables unavailable: {ex.Message}");
            }
        }
        frame.Locals = RefineList(provider, memory, decodedLocals, 0, new HashSet<long>());
        if (argumentsFromLocals.Count > 0)
            frame.Parameters = decodedParams.Concat(argumentsFromLocals).ToList();
        frame.Parameters = RefineParameters(provider, memory, frame.Parameters);

        if (!isTop)
        {
            // An outer frame's Me comes from its own Me slot (read through the frame's EBP above); it needs no
            // entry-break or register evidence, and it makes Me, its scope and `Me.member` work on every frame.
            frame.MeObject = decodedLocals
                .FirstOrDefault(l => string.Equals(l.Name, "Me", StringComparison.OrdinalIgnoreCase))?.ObjectMembers;
            return null;
        }

        // Me inspection, gated on evidence. At an entry break ECX provably holds
        // `this`; elsewhere only an explicitly typed `this` symbol is trustworthy.
        string? meUnavailable = null;
        string? meType = GetClassOfMe(provider, functionStartRva, frame, out bool explicitSymbol);
        if (!(explicitSymbol || entryBreak))
        {
            meUnavailable = "Me unavailable: not an entry break and no typed 'this' symbol";
        }
        else if (thisPointer == IntPtr.Zero)
        {
            meUnavailable = "Me unavailable: 'this' pointer is zero (Nothing)";
        }
        else if (string.IsNullOrWhiteSpace(meType))
        {
            meUnavailable = "Me unavailable: no class parent for function from symbol";
        }

        if (meUnavailable == null)
            frame.MeObject = DecodeObjectMembers(provider, memory, thisPointer, meType!);

        int memberCount = frame.MeObject?.Members.Count ?? 0;
        if (frame.MeObject == null && meUnavailable == null)
            meUnavailable = $"Me unavailable: no data members found for class {meType}";

        return new FrameInspection(
            EntryBreak: entryBreak,
            Class: meType,
            MemberCount: memberCount,
            ParsedParams: parameterSymbols.Count,
            DecodedParams: decodedParamCount,
            ParsedLocals: localSymbols.Count,
            DecodedLocals: decodedLocalCount,
            MeUnavailable: meUnavailable);
    }

    private ParameterInfo DecodeArgumentSlot(
        LocalSymbol symbol, ISymbolProvider provider, ProcessMemoryReader memory,
        IReadOnlyDictionary<string, DeclaredVariable>? declarations, string? frameClassName,
        long ebp, long esp, bool atEntry) =>
        ArgumentSlotDecoder.Decode(
            symbol, memory, declarations, frameClassName, ebp, esp, atEntry,
            (objectPointer, typeName) => DecodeObjectMembers(provider, memory, objectPointer, typeName), TypeResolver);

    private static (Vb6DataType Type, string? TypeName, int Deref) ApplyDeclaration(
        string name, Vb6DataType pdbType, string? pdbTypeName, int pdbDeref, bool isParameter,
        IReadOnlyDictionary<string, DeclaredVariable>? declarations, string? frameClassName)
    {
        // A declared dynamic array is a SAFEARRAY pointer; the PDB types it as an object of type SAFEARRAY.
        if (declarations != null && declarations.TryGetValue(name, out var arrayDeclared) && arrayDeclared.IsArray &&
            arrayDeclared.FixedBounds == null && !string.Equals(name, "Me", StringComparison.OrdinalIgnoreCase))
            return (Vb6DataType.Array, arrayDeclared.TypeName, isParameter && !arrayDeclared.ByVal ? 1 : 0);

        if (pdbType != Vb6DataType.Unknown)
            return (pdbType, pdbTypeName, pdbDeref);

        // 'Me' is the by-value this pointer in the first stack argument slot.
        if (string.Equals(name, "Me", StringComparison.OrdinalIgnoreCase))
            return (Vb6DataType.Object, frameClassName, 0);

        if (declarations == null || !declarations.TryGetValue(name, out var declared))
            return (pdbType, pdbTypeName, pdbDeref);

        // A non-intrinsic type name is a class (pointer slot in the PDB) or an Enum (value slot).
        var type = declared.DataType == Vb6DataType.Unknown
            ? (pdbDeref > 0 ? Vb6DataType.Object : Vb6DataType.Long)
            : declared.DataType;
        return (type, declared.TypeName, isParameter && !declared.ByVal ? 1 : 0);
    }

    private string? GetClassOfMe(ISymbolProvider provider, ulong rva, StackFrame frame, out bool explicitSymbol)
    {
        foreach (string separator in new[] { "::", "." })
        {
            int separatorIndex = frame.FunctionName.IndexOf(separator, StringComparison.Ordinal);
            if (separatorIndex > 0)
            {
                explicitSymbol = true;
                return frame.FunctionName[..separatorIndex];
            }
        }

        foreach (var p in frame.Parameters)
        {
            if (!string.IsNullOrWhiteSpace(p.TypeName) &&
                !string.Equals(p.TypeName, "Variant", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(p.TypeName, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                explicitSymbol = true;
                return p.TypeName;
            }
        }
        explicitSymbol = false;
        return provider.FindClassOfFunctionByRva(rva);
    }

    private bool LooksLikeComponentObject(ProcessMemoryReader memory, IntPtr objectPtr)
    {
        if (ComponentModule is not { } component) return false;
        try
        {
            long vtable = memory.ReadPointer(objectPtr).ToInt64();
            uint imageSize = PeExportReader.FindImageSize(_processHandle, component.BaseAddress);
            long start = component.BaseAddress.ToInt64();
            return imageSize > 0 && vtable >= start && vtable < start + imageSize;
        }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>
    /// Supplies the source text of class <c>className</c> of the VB6 module at <c>modulePath</c> (found through that module's PDB),
    /// so an object that belongs to another module than the debugged component can still be shown. Null result: type and address only.
    /// </summary>
    public Func<string, string, string?>? ForeignClassSource { get; set; }

    private const int MaxObjectDepth = 2;

    private Vb6ObjectRef? DecodeObjectMembers(ISymbolProvider provider, ProcessMemoryReader memory, IntPtr objectPtr, string typeName,
        int depth = 0, HashSet<long>? visited = null)
    {
        visited ??= new HashSet<long>();
        if (!visited.Add(objectPtr.ToInt64())) return null;   // a cycle: this object is already being expanded
        if (ProcessMemoryReader.IsCollectionTypeName(typeName)) return memory.DecodeCollection(objectPtr);   // a VB6 runtime class, not one of the project's

        var pdbMembers = provider.FindDataMembersByName(typeName);
        var memberSymbols = ObjectLayoutResolver.Resolve(typeName, pdbMembers, ObjectLayoutProvider);
        // The class is not one of the component's, or the instance comes from another module that has a class of the same name:
        // the instance's own module (found by its vtable) decides where the layout comes from.
        if (memberSymbols.Count == 0 || (pdbMembers.Count == 0 && !LooksLikeComponentObject(memory, objectPtr)))
            return DecodeForeignObject(provider, memory, objectPtr, typeName, depth, visited);

        return DecodeResolvedObject(provider, memory, objectPtr, typeName, memberSymbols, pdbMembers.Count == 0, depth, visited);
    }

    private Vb6ObjectRef DecodeResolvedObject(ISymbolProvider provider, ProcessMemoryReader memory, IntPtr objectPtr, string typeName,
        IReadOnlyList<DataMemberSymbol> memberSymbols, bool sourceDerived, int depth, HashSet<long> visited)
    {
        var decoded = memory.DecodeMembers(objectPtr, memberSymbols);
        string? layoutWarning = null;
        // PDB offsets are exact. Offsets derived from source can drift (alignment, a type of another size): check what the
        // slots hold and stop showing values from the first implausible one, instead of printing numbers from the wrong place.
        if (sourceDerived)
            decoded = memory.VerifySourceLayout(decoded, out layoutWarning);

        // object-valued members of a class are expanded too (a limited number of levels, never the same object twice)
        if (depth < MaxObjectDepth)
        {
            var expanded = new List<LocalInfo>(decoded.Count);
            foreach (var member in decoded)
            {
                if (member is { DataType: Vb6DataType.Object, Value.Raw: IntPtr child } && child != IntPtr.Zero && member.ObjectMembers == null &&
                    !string.IsNullOrWhiteSpace(member.TypeName) &&
                    !string.Equals(member.TypeName, "Object", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(member.TypeName, "Variant", StringComparison.OrdinalIgnoreCase))
                {
                    var nested = DecodeObjectMembers(provider, memory, child, member.TypeName!, depth + 1, visited);
                    expanded.Add(nested == null ? member : new LocalInfo
                    {
                        Name = member.Name, DataType = member.DataType, TypeName = member.TypeName, Value = member.Value,
                        Address = member.Address, IsByRef = member.IsByRef, Note = member.Note, ObjectMembers = nested,
                    });
                }
                else expanded.Add(member);
            }
            decoded = expanded;
        }

        decoded = RefineList(provider, memory, decoded, depth, visited);
        return new Vb6ObjectRef { Address = objectPtr, TypeName = typeName, Members = decoded, LayoutWarning = layoutWarning };
    }

    // ---- class of a late-bound object ------------------------------------------------------------------------------------------

    private readonly Dictionary<long, string?> _classByVtable = new();

    /// <summary>
    /// The class of an object that is only known as <c>Object</c>/Variant: its vtable lies in the component image and its method
    /// entries are stubs that jump to the PDB functions named <c>Class::Method</c>. Null when the object is not one of the
    /// component's, or when the entries do not agree on one class (nothing is guessed).
    /// </summary>
    private string? ResolveClassOfObject(ISymbolProvider provider, ProcessMemoryReader memory, IntPtr objectPtr)
    {
        if (ComponentModule is not { } component) return null;
        try
        {
            long vtable = memory.ReadPointer(objectPtr).ToInt64();
            if (_classByVtable.TryGetValue(vtable, out var cached)) return cached;
            string? found = null;
            bool conflict = false;
            if (IsInComponentImage(new IntPtr(vtable)))
            {
                for (int i = 0; i < 64 && !conflict; i++)
                {
                    long entry = memory.ReadUInt32(new IntPtr(vtable + 4L * i));
                    if (!IsInComponentImage(new IntPtr(entry))) { if (i >= 7) break; continue; }
                    var code = memory.ReadBytes(new IntPtr(entry), 5);
                    if (code[0] != 0xE9) continue;                                  // a stub that jumps to the method
                    long target = entry + 5 + BitConverter.ToInt32(code, 1);
                    string? name = provider.FindFunctionByRva((ulong)(target - component.BaseAddress.ToInt64()))?.Name;
                    int separator = name?.IndexOf("::", StringComparison.Ordinal) ?? -1;
                    if (separator <= 0) continue;
                    string cls = name![..separator];
                    if (found == null) found = cls;
                    else if (!string.Equals(found, cls, StringComparison.Ordinal)) conflict = true;
                }
            }
            string? result = conflict ? null : found;
            _classByVtable[vtable] = result;
            return result;
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Supplies the source text of a standard module (<c>Name.bas</c>); null when it cannot be found (the PDB's types are then all that is known).</summary>
    public Func<string, string?>? ModuleSourceText { get; set; }

    private List<GlobalDataSymbol>? _moduleGlobals;

    /// <summary>
    /// Variables declared in the project's standard modules. The PDB records each module as a structure at a fixed address of the image,
    /// with exact member offsets but no member types; the module's source declarations supply the types.
    /// </summary>
    private IReadOnlyList<LocalInfo> DecodeModuleVariables(ISymbolProvider provider, ProcessMemoryReader memory)
    {
        if (ComponentModule is not { } component) return Array.Empty<LocalInfo>();
        _moduleGlobals ??= provider.EnumerateGlobalData()
            .Where(g => g.DataType == Vb6DataType.Udt && !string.IsNullOrEmpty(g.TypeName) && string.Equals(g.Name, g.TypeName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var result = new List<LocalInfo>();
        foreach (var module in _moduleGlobals)
        {
            var pdbMembers = provider.FindDataMembersByName(module.TypeName!);
            if (pdbMembers.Count == 0) continue;
            string? source = ModuleSourceText?.Invoke(module.TypeName!);
            var declared = new Dictionary<string, DeclaredVariable>(StringComparer.OrdinalIgnoreCase);
            IVb6TypeResolver? types = TypeResolver;
            if (source != null)
            {
                foreach (var field in Vb6SourceDeclarations.ParseModuleFields(source, TypeResolver?.Constants)) declared[field.Name] = field;
                types = Vb6SourceObjectLayoutProvider.TypesDeclaredIn(source, TypeResolver);
            }

            var symbols = new List<DataMemberSymbol>(pdbMembers.Count);
            foreach (var member in pdbMembers)
            {
                if (declared.TryGetValue(member.Name, out var field) && Vb6SourceObjectLayoutProvider.DescribeAt(field, types, member.Offset) is { } described)
                    symbols.Add(described);
                else
                    symbols.Add(member);          // no source declaration: the PDB's own type (often unknown, then shown with a note)
            }

            IntPtr address = IntPtr.Add(component.BaseAddress, (int)module.RelativeVirtualAddress);
            foreach (var decoded in memory.DecodeMembers(address, symbols))
                result.Add(new LocalInfo
                {
                    Name = $"{module.TypeName}.{decoded.Name}", DataType = decoded.DataType, TypeName = decoded.TypeName, Value = decoded.Value,
                    Address = decoded.Address, IsByRef = decoded.IsByRef,
                    Note = decoded.Value == null && decoded.Note == null && decoded.DataType == Vb6DataType.Unknown
                        ? "type unknown (the module's source was not found)" : decoded.Note,
                    ObjectMembers = decoded.ObjectMembers, CheckLayout = false,
                });
        }
        return RefineList(provider, memory, result, 0, new HashSet<long>());
    }

    private const int MaxRefineDepth = 4;

    /// <summary>
    /// For an object whose class is not declared (As Object, a Variant, an array element, a Collection item): names the class when the
    /// object is one of the component's and expands it. Also walks the children of arrays, Collections and user-defined Types.
    /// </summary>
    private (string? TypeName, Vb6ObjectRef? Members) RefineObject(ISymbolProvider provider, ProcessMemoryReader memory,
        Vb6Value? value, string? typeName, Vb6ObjectRef? members, int depth, HashSet<long> visited)
    {
        if (depth > MaxRefineDepth) return (typeName, members);
        bool undeclared = string.IsNullOrWhiteSpace(typeName) || string.Equals(typeName, "Object", StringComparison.OrdinalIgnoreCase);
        if (value is { DataType: Vb6DataType.Object, Raw: IntPtr pointer } && pointer != IntPtr.Zero && undeclared && members == null)
        {
            string? cls = ResolveClassOfObject(provider, memory, pointer);
            if (cls != null) return (cls, DecodeObjectMembers(provider, memory, pointer, cls, depth + 1, visited));
            return (typeName, members);
        }
        if (members != null && members.Members.Count > 0 && (value?.Raw is Vb6ArrayInfo || ProcessMemoryReader.IsCollectionTypeName(members.TypeName) || value?.DataType == Vb6DataType.Udt))
        {
            var refined = RefineList(provider, memory, members.Members, depth + 1, visited);
            if (!ReferenceEquals(refined, members.Members))
                members = new Vb6ObjectRef { Address = members.Address, TypeName = members.TypeName, Members = refined, LayoutWarning = members.LayoutWarning };
        }
        return (typeName, members);
    }

    private IReadOnlyList<LocalInfo> RefineList(ISymbolProvider provider, ProcessMemoryReader memory,
        IReadOnlyList<LocalInfo> list, int depth, HashSet<long> visited)
    {
        List<LocalInfo>? result = null;
        for (int i = 0; i < list.Count; i++)
        {
            var item = list[i];
            var (typeName, members) = RefineObject(provider, memory, item.Value, item.TypeName, item.ObjectMembers, depth, visited);
            if (ReferenceEquals(members, item.ObjectMembers) && typeName == item.TypeName) continue;
            result ??= new List<LocalInfo>(list);
            result[i] = new LocalInfo
            {
                Name = item.Name, DataType = item.DataType, TypeName = typeName, Value = item.Value, Address = item.Address, IsByRef = item.IsByRef,
                Note = item.Note, ObjectMembers = members, CheckLayout = item.CheckLayout, LayoutUnresolved = item.LayoutUnresolved,
            };
        }
        return result ?? list;
    }

    private IReadOnlyList<ParameterInfo> RefineParameters(ISymbolProvider provider, ProcessMemoryReader memory, IReadOnlyList<ParameterInfo> list)
    {
        var visited = new HashSet<long>();
        List<ParameterInfo>? result = null;
        for (int i = 0; i < list.Count; i++)
        {
            var item = list[i];
            var (typeName, members) = RefineObject(provider, memory, item.Value, item.TypeName, item.ObjectMembers, 0, visited);
            if (ReferenceEquals(members, item.ObjectMembers) && typeName == item.TypeName) continue;
            result ??= new List<ParameterInfo>(list);
            result[i] = new ParameterInfo
            {
                Name = item.Name, DataType = item.DataType, TypeName = typeName, Value = item.Value, Address = item.Address, Register = item.Register,
                IsByRef = item.IsByRef, Note = item.Note, ObjectMembers = members,
            };
        }
        return result ?? list;
    }

    private readonly Dictionary<long, uint> _imageSizeByBase = new();

    /// <summary>Path of the loaded module whose image contains <paramref name="address"/> (the component itself excluded), or null.</summary>
    private string? FindOtherModuleContaining(long address)
    {
        foreach (var (baseAddress, path) in _moduleByBase.ToArray())
        {
            long start = baseAddress.ToInt64();
            if (address < start || ComponentModule is { } c && c.BaseAddress == baseAddress || !IsUsableModulePath(path)) continue;
            if (!_imageSizeByBase.TryGetValue(start, out uint size))
                _imageSizeByBase[start] = size = PeExportReader.FindImageSize(_processHandle, baseAddress);
            if (size > 0 && address < start + size) return path;
        }
        return null;
    }

    /// <summary>
    /// An object of another VB6 module (a shared library, another component): its vtable lies in that module's image. If that module is a
    /// VB6 image and its PDB lists the class's source file, the members are laid out from that source and verified like any
    /// source-derived layout. Anything else keeps showing type and address.
    /// </summary>
    private Vb6ObjectRef? DecodeForeignObject(ISymbolProvider provider, ProcessMemoryReader memory, IntPtr objectPtr, string typeName,
        int depth, HashSet<long> visited)
    {
        if (ForeignClassSource == null) return null;
        long vtable;
        try { vtable = memory.ReadPointer(objectPtr).ToInt64(); } catch (InvalidOperationException) { return null; }
        if (FindOtherModuleContaining(vtable) is not { } modulePath) return null;
        if (!Vb6ModuleVerifier.IsVb6Component(modulePath, out _)) return null;     // never open the PDB of a non-VB6 image
        string? source = ForeignClassSource(modulePath, typeName);
        if (string.IsNullOrEmpty(source)) return null;
        var members = Vb6SourceObjectLayoutProvider.Layout(Vb6SourceDeclarations.ParseModuleFields(source, TypeResolver?.Constants),
            Vb6SourceObjectLayoutProvider.TypesDeclaredIn(source, TypeResolver));
        return members.Count == 0 ? null : DecodeResolvedObject(provider, memory, objectPtr, typeName, members, sourceDerived: true, depth, visited);
    }

    /// <summary>
    /// Replaces a file's source breakpoints without disturbing the ones that did not change (same id, address,
    /// hit count). Only dropped breakpoints lose their INT3, and only where no other breakpoint shares it.
    /// </summary>
    /// <summary>Optional: the text of a source line (PDB path, 1-based line), so block keywords are not snapped.</summary>
    public Func<string, int, string?>? SourceLineText { get; set; }

    public IReadOnlyList<Breakpoint> ReplaceSourceBreakpoints(string file, IReadOnlyList<SourceBreakpointRequest> requests)
    {
        var (breakpoints, dropped) = _breakpoints.ReplaceSourceBreakpoints(file, requests);
        RemoveBreakpointsAndOrphanedPatches(dropped);
        return breakpoints;
    }

    /// <summary>The function-breakpoint counterpart of <see cref="ReplaceSourceBreakpoints"/>.</summary>
    public IReadOnlyList<Breakpoint> ReplaceFunctionBreakpoints(IReadOnlyList<FunctionBreakpointRequest> requests)
    {
        var (breakpoints, dropped) = _breakpoints.ReplaceFunctionBreakpoints(requests);
        RemoveBreakpointsAndOrphanedPatches(dropped);
        return breakpoints;
    }

    public void RemoveSourceBreakpoints(string file) =>
        RemoveBreakpointsAndOrphanedPatches(_breakpoints.SourceBreakpointIds(file));

    public void RemoveFunctionBreakpoints() =>
        RemoveBreakpointsAndOrphanedPatches(_breakpoints.UserFunctionBreakpointIds());

    /// <summary>
    /// Removes breakpoints, lifting an INT3 only where no remaining breakpoint owns the address. The patch goes
    /// first (the only window then has an owner without a patch, which the next single step heals); the owners
    /// are re-checked afterwards because a breakpoint resolved on the engine thread in between must keep its INT3.
    /// </summary>
    private void RemoveBreakpointsAndOrphanedPatches(IReadOnlyList<string> ids)
    {
        var orphaned = _breakpoints.AddressesOrphanedByRemoving(ids);
        foreach (var address in orphaned)
            _patcher?.Remove(address);

        _breakpoints.RemoveBreakpoints(ids);

        foreach (var address in orphaned)
        {
            if (_breakpoints.HasOwners(address))
                _patcher?.Install(address);
        }
    }

    /// <summary>
    /// On an INT3 hit, EIP already points just past the patch. To resume
    /// transparently we (a) restore the original byte, (b) rewind EIP onto the
    /// patched address and set the TRAP flag (single step) in one context write,
    /// and (c) on the ensuing single-step exception re-install the patch.
    /// </summary>
    private void RewindAndSingleStep(IntPtr patched, DebugEvent evt)
    {
        // The INT3 is shared by every breakpoint on this address: lift it once, re-armed at the next single step.
        if (_patcher!.IsPatched(patched))
        {
            lock (_liftedForStep) _liftedForStep.Add(patched);
            _patcher.Remove(patched);
        }

        var ctx = ReadThreadContext(evt.ThreadId);
        if (ctx != null)
        {
            UpdateThreadContext(evt.ThreadId, eip: (uint)patched.ToInt64(), eflags: ctx.EFlags | 0x100);
        }
    }

    private void ArmSingleStep(uint threadId)
    {
        var context = ReadThreadContext(threadId);
        if (context != null)
            UpdateThreadContext(threadId, context.Eip, context.EFlags | 0x100);
    }

    // Addresses whose INT3 was lifted so a thread can step over them. A breakpoint resolved meanwhile (adapter
    // thread) must not write the INT3 back under that thread: it would execute it again and count the hit twice.
    // The owner is claimed at once and ReapplyPatches installs the byte at the next single step.
    private readonly HashSet<IntPtr> _liftedForStep = new();

    private void ReapplyPatches()
    {
        foreach (var bp in _breakpoints.GetBreakpointsToInstall())
        {
            foreach (var addr in bp.Addresses)
            {
                if (!_patcher!.IsPatched(addr.Address))
                    _patcher.Install(addr.Address);
            }
        }
    }

    private bool TryResolveStepPatch(IntPtr exceptionAddress, out IntPtr target)
    {
        if (_stepPatches.Contains(exceptionAddress))
        {
            target = exceptionAddress;
            return true;
        }
        if (_stepPatches.Contains(exceptionAddress - 1))
        {
            target = exceptionAddress - 1;
            return true;
        }
        target = IntPtr.Zero;
        return false;
    }

    private void ClearStepPatches()
    {
        _foreignStepRearmAddress = null;
        if (_stepPatches.Count == 0) return;
        foreach (var addr in _stepPatches.ToArray())
        {
            if (_breakpoints.FindByAddress(addr) == null)
                _patcher?.Remove(addr);
        }
        _stepPatches.Clear();
    }

    /// <summary>
    /// Installs temporary one-shot INT3 patches for source-level stepping:
    /// - Over: every other line RVA of the containing function + caller return address.
    /// - Into: same as Over + first post-prologue RVA of other functions in the component.
    /// - Out: caller return address ([EBP+4]) only.
    /// Returns true when at least one step patch was installed.
    /// </summary>
    private bool ArmSourceStepTargets(uint threadId, IntPtr currentPc, StepMode mode)
    {
        ClearStepPatches();
        if (_patcher == null || _processHandle == IntPtr.Zero) return false;

        var ctx = ReadThreadContext(threadId);
        if (ctx == null) return false;

        var candidateAddresses = new HashSet<IntPtr>();

        // 1. Caller return address: [EBP+4] once the prologue has run, [ESP] while stopped at the
        // procedure entry (EBP is still the caller's frame there, so [EBP+4] would be the caller's
        // own return address and Step Out would run past the real caller).
        bool preProlog = IsPreProloguePc(currentPc);
        if (preProlog)
        {
            if (ctx.Esp >= 0x10000 && TryRead32(_processHandle, new IntPtr(ctx.Esp), out uint entryRet) &&
                entryRet >= 0x10000)
                candidateAddresses.Add(new IntPtr(entryRet));
        }
        else if (ctx.Ebp >= 0x10000 && (ctx.Ebp & 3) == 0 &&
            TryRead32(_processHandle, new IntPtr(ctx.Ebp + 4), out uint retAddr) &&
            retAddr >= 0x10000)
        {
            candidateAddresses.Add(new IntPtr(retAddr));
        }

        // 2. Source-line RVAs of the containing function (and other component functions for Step Into).
        if (mode is StepMode.Over or StepMode.Into && ComponentModule is { } component)
        {
            long baseAddr = component.BaseAddress.ToInt64();
            long delta = currentPc.ToInt64() - baseAddr;
            if (delta >= 0 && delta <= uint.MaxValue)
            {
                try
                {
                    using var symbols = _symbolProviderFactory(component.Path);
                    if (symbols.IsLoaded)
                    {
                        ulong currentRva = (ulong)delta;
                        var currentFn = symbols.FindFunctionByRva(currentRva);
                        var currentLine = symbols.ResolveLineByRva(currentRva);
                        if (currentFn != null)
                        {
                            foreach (var line in currentFn.Lines)
                            {
                                ulong lineRva = (ulong)line.Address.ToInt64();
                                if (lineRva == 0 || lineRva == currentRva || lineRva + 1 == currentRva)
                                    continue;
                                if (currentLine is { } cl && line.Line == cl.Line &&
                                    string.Equals(line.File, cl.File, StringComparison.OrdinalIgnoreCase))
                                    continue;
                                candidateAddresses.Add(AddOffset(component.BaseAddress, lineRva));
                            }
                        }

                        if (mode == StepMode.Into)
                        {
                            foreach (var fn in symbols.EnumerateFunctions())
                            {
                                if (fn.RelativeVirtualAddress == 0 ||
                                    (currentFn != null && fn.RelativeVirtualAddress == currentFn.RelativeVirtualAddress))
                                    continue;
                                ulong entryRva = fn.Lines
                                    .Select(l => (ulong)l.Address.ToInt64())
                                    .Where(rva => rva >= fn.RelativeVirtualAddress &&
                                                  (fn.Size <= 0 || rva < fn.RelativeVirtualAddress + (ulong)fn.Size))
                                    .OrderBy(rva => rva)
                                    .FirstOrDefault();
                                if (entryRva == 0) entryRva = fn.RelativeVirtualAddress;
                                candidateAddresses.Add(AddOffset(component.BaseAddress, entryRva));
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _sink.OnLog("diag", $"source-step symbol query failed: {ex.Message}");
                }
            }
        }

        int installed = 0;
        foreach (var address in candidateAddresses)
        {
            if (address == currentPc || address == currentPc - 1)
                continue;
            if (_breakpoints.FindByAddress(address) != null)
            {
                installed++;
                continue;
            }
            if (_patcher.Install(address))
            {
                _stepPatches.Add(address);
                installed++;
            }
        }

        _sink.OnLog("diag", $"source-step mode={mode} tid={threadId} pc=0x{currentPc.ToInt64():X} armed={installed}");
        return installed > 0;
    }

    /// <summary>
    /// True when <paramref name="pc"/> is the first byte of a procedure of the component, i.e. the
    /// prologue has not run. Used at a stop that is about to step (INT3 address or step target).
    /// </summary>
    private bool IsPreProloguePc(IntPtr pc)
    {
        if (ComponentModule is not { } component) return false;
        long delta = pc.ToInt64() - component.BaseAddress.ToInt64();
        if (delta < 0 || delta > uint.MaxValue) return false;
        try
        {
            using var symbols = _symbolProviderFactory(component.Path);
            if (!symbols.IsLoaded) return false;
            var fn = symbols.FindFunctionByRva((ulong)delta);
            return fn != null && EntryFrameDetector.IsAtEntry((ulong)delta, fn.RelativeVirtualAddress, null);
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------ modules

    private static IntPtr AddOffset(IntPtr baseAddress, ulong offset) =>
        new IntPtr(baseAddress.ToInt64() + (long)offset);

    /// <summary>Snapshot module list of the target (base -> full path).</summary>
    public IReadOnlyDictionary<IntPtr, string> RefreshModules()
    {
        foreach (var kv in SnapshotModules())
        {
            // Never let an empty PEB-walk name clobber a good path (e.g. one read
            // via GetModuleFileNameEx during the LOAD_DLL replay).
            if (IsUsableModulePath(kv.Value))
                _moduleByBase[kv.Key] = kv.Value;
        }
        return _moduleByBase;
    }

    private Dictionary<IntPtr, string> SnapshotModules()
    {
        var result = PeBModules();
        foreach (var kv in ToolhelpModules())
        {
            if (!result.ContainsKey(kv.Key) || !IsUsableModulePath(result[kv.Key]))
                result[kv.Key] = kv.Value;
        }
        return result;
    }

    /// <summary>
    /// Enumerate the target's modules by walking its WOW64 PEB loader data with
    /// ReadProcessMemory. This is the reliable cross-bitness technique: a
    /// debugger attached to a 32-bit (WOW64) process does not reliably see the
    /// target's 32-bit modules via psapi (ERROR_PARTIAL_COPY) or Toolhelp32
    /// (incomplete view), but ReadProcessMemory works regardless of bitness.
    /// </summary>
    private Dictionary<IntPtr, string> PeBModules()
    {
        var result = new Dictionary<IntPtr, string>();
        if (_processHandle == IntPtr.Zero) return result;

        if (_cachedWow64Peb == IntPtr.Zero)
        {
            if (Kernel32.NtQueryInformationProcess(
                    _processHandle, Kernel32.ProcessWow64Information,
                    out IntPtr wow64Peb, (uint)IntPtr.Size, out _) < 0 || wow64Peb == IntPtr.Zero)
                return result;
            _cachedWow64Peb = wow64Peb;
        }

        // 32-bit PEB: PEB->Ldr at offset 0x0C; PEB_LDR_DATA.InMemoryOrderModuleList
        // LIST_ENTRY at ldr+0x14 (Flink@+0x14, Blink@+0x18).
        if (!TryRead32(_processHandle, _cachedWow64Peb + 0x0C, out uint ldr))
            return result;
        if (!TryRead32(_processHandle, new IntPtr(ldr) + 0x18, out uint tailLinks))
            return result;
        uint listHeadAddr = (uint)(ldr + 0x14); // head node's in-memory-order links

        // Newly loaded modules are APPENDED at the tail of InMemoryOrderModuleList, so
        // the requested module appears in the
        // last few entries the instant it maps. Walk backward from the tail, bounded to a
        // handful of entries, so a poll costs only ~K ReadProcessMemory calls (a full
        // 55-module forward walk takes ~6s on this attached WOW64 target and misses the
        // load->DllGetClassObject window).
        var entry = new byte[0x30]; // links@0x00.. holds InMemoryOrderLinks.Flink@0, Blink@4, DllBase@0x10, NameLen@0x1C, NameBuf@0x20
        uint links = tailLinks;
        for (int guard = 0; guard < 120; guard++)
        {
            if (links == 0 || links == listHeadAddr) break;
            if (!ReadProcessMemory(_processHandle, new IntPtr(links), entry, (uint)entry.Length)) break;

            uint dllBase = BitConverter.ToUInt32(entry, 0x10); // entryBase+0x18
            uint nameLen = BitConverter.ToUInt32(entry, 0x1C); // entryBase+0x24
            uint nameBuf = BitConverter.ToUInt32(entry, 0x20); // entryBase+0x28 = FullDllName.Buffer

            string name = (nameBuf != 0 && (nameLen & 0xFFFF) > 0)
                ? ReadUnicode(_processHandle, new IntPtr(nameBuf), Math.Min((int)(nameLen & 0xFFFF), 520))
                : string.Empty;

            if (dllBase != 0)
                result[new IntPtr(dllBase)] = name;

            uint prev = BitConverter.ToUInt32(entry, 0x04); // InMemoryOrderLinks.Blink -> previous entry's links
            if (prev == 0) break; // safety
            links = prev;
        }
        return result;
    }

    private static bool TryRead32(IntPtr hProcess, IntPtr address, out uint value)
    {
        value = 0;
        var buf = new byte[4];
        if (!Kernel32.ReadProcessMemory(hProcess, address, buf, 4, out _)) return false;
        value = BitConverter.ToUInt32(buf, 0);
        return true;
    }

    private static bool ReadProcessMemory(IntPtr hProcess, IntPtr address, byte[] buffer, uint size)
        => Kernel32.ReadProcessMemory(hProcess, address, buffer, size, out _);

    private static string ReadUnicode(IntPtr hProcess, IntPtr address, int byteCount)
    {
        var buf = new byte[byteCount];
        if (!Kernel32.ReadProcessMemory(hProcess, address, buf, (nuint)byteCount, out _)) return string.Empty;
        int end = 0;
        while (end + 1 < byteCount && (buf[end] != 0 || buf[end + 1] != 0))
            end += 2;
        return System.Text.Encoding.Unicode.GetString(buf, 0, end);
    }

    private IEnumerable<KeyValuePair<IntPtr, string>> NearestModuleAtOrBelow(long address)
    {
        if (ModuleLookup.NearestAtOrBelow(_moduleByBase, address) is { } owner)
            yield return owner;
    }

    private readonly Dictionary<string, bool> _vb6ImageGateCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when symbols may be opened for this module: a real path, and either the selected
    /// component or an image that passes the VB6 gate. Cached per path for the session.</summary>
    private bool IsSymbolCandidate(string? path)
    {
        if (!IsUsableModulePath(path) || !File.Exists(path)) return false;
        if (ComponentModule is { } component &&
            string.Equals(component.Path, path, StringComparison.OrdinalIgnoreCase))
            return true;
        lock (_vb6ImageGateCache)
        {
            if (!_vb6ImageGateCache.TryGetValue(path!, out bool vb6))
                _vb6ImageGateCache[path!] = vb6 = Vb6ModuleVerifier.IsVb6Component(path!, out _);
            return vb6;
        }
    }

    private static bool IsUsableModulePath(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        !string.Equals(path, "?", StringComparison.Ordinal) &&
        !path.StartsWith("0x", StringComparison.OrdinalIgnoreCase);

    /// <summary>Toolhelp32 module snapshot (fallback if the PEB walk yields nothing).</summary>
    private Dictionary<IntPtr, string> ToolhelpModules()
    {
        var result = new Dictionary<IntPtr, string>();
        if (_processId == 0) return result;

        IntPtr snap = Kernel32.CreateToolhelp32Snapshot(Kernel32.TH32CS_SNAPMODULE | Kernel32.TH32CS_SNAPMODULE32, _processId);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return result;
        try
        {
            var me = new Kernel32.MODULEENTRY32 { dwSize = (uint)Marshal.SizeOf<Kernel32.MODULEENTRY32>() };
            if (Kernel32.Module32First(snap, ref me))
            {
                do
                {
                    result[me.modBaseAddr] = me.szExePath;
                } while (Kernel32.Module32Next(snap, ref me));
            }
            return result;
        }
        finally
        {
            Kernel32.CloseHandle(snap);
        }
    }

    /// <summary>
    /// Enumerate the target's modules (PEB walk, Toolhelp fallback) and raise
    /// module-loaded for any that appeared since the last report.
    /// </summary>
    private void PollNewModules()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var modules = SnapshotModules();
        sw.Stop();
        bool sawComponent = modules.Any(kv => IsTargetComponent(kv.Value, kv.Key));

        // Diagnostics: log only on a state change (module count or component
        // appearance) so the 200 ms poll cadence cannot flood the debug console
        // while a stopped target is being inspected. Actionable transitions are
        // still reported through OnModuleLoaded; this line is liveness only.
        if (modules.Count != _lastPolledModuleCount || sawComponent != _lastPolledComponentSeen)
        {
            _lastPolledModuleCount = modules.Count;
            _lastPolledComponentSeen = sawComponent;
            _sink.OnLog("poll", $"{sw.ElapsedMilliseconds}ms n={modules.Count} comp={sawComponent} {string.Join("|", modules.Keys.Select(b => $"0x{b.ToInt64():X}").Take(12))}");
        }

        // Replay-drain fallback: an attached WOW64 target parks the event loop in
        // WaitForDebugEvent once its replay drains (so the quiet-wait path above
        // never ticks again); a stable module snapshot across consecutive polls is
        // the reliable signal for that flow.
        int count = modules.Count;
        if (count == _lastModuleCount) _stableModuleTicks++;
        else { _lastModuleCount = count; _stableModuleTicks = 0; }
        if (_stableModuleTicks >= 3)
        {
            _stableModuleTicks = 0;
            MarkReplayDrained();
        }

        foreach (var kv in modules)
        {
            if (!_reportedModuleBases.Add(kv.Key)) continue;
            if (IsUsableModulePath(kv.Value))
                _moduleByBase[kv.Key] = kv.Value;
            _sink.OnModuleLoaded(kv.Value, kv.Key, 0);
        }
    }

    /// <summary>Full path of the module whose base address is <paramref name="moduleBase"/>.</summary>
    private string ModuleName(IntPtr moduleBase)
    {
        var path = new System.Text.StringBuilder(1024);
        uint rv = Kernel32.GetModuleFileNameEx(_processHandle, moduleBase, path, (uint)path.Capacity);
        return rv > 0 ? path.ToString() : $"0x{moduleBase.ToInt64():X}";
    }

    // --------------------------------------------------------- breakpoints

    /// <summary>
    /// Tell the engine which module is the selected COM+ component. The VB6-only
    /// gate is applied only to this module (never to raw/controlled test targets
    /// or unrelated modules in the surrogate). <paramref name="componentDllPath"/>
    /// is optional; when omitted the gate matches on the component name.
    /// </summary>
    public void SetComponent(string componentName, string? componentDllPath = null)
    {
        _componentName = componentName;
        if (!string.IsNullOrWhiteSpace(componentDllPath))
            _componentDllPath = componentDllPath;

        // Fail closed as early as possible: if the image can be located on disk, prove it
        // is VB6 right now rather than waiting for module load. ResolveAndInstallBreakpoints
        // still re-checks at load time; this only moves the rejection earlier. An unresolvable
        // path is NOT accepted here — the load-time gate is authoritative for that case, because
        // the configured path and the actually-loaded module path can legitimately differ.
        if (_componentDllPath is { Length: > 0 } candidate && File.Exists(candidate) &&
            !Vb6ModuleVerifier.IsVb6Component(candidate, out string? reason))
        {
            ComponentRejectionReason = reason;
            _sink.OnLog("vb6gate",
                $"REJECT component {componentName} at SetComponent: {reason} — this debugger is VB6-only.");
        }
    }

    private bool IsTargetComponent(string moduleFullPath, IntPtr moduleBase)
    {
        if (_expectedComponentBase != IntPtr.Zero && moduleBase == _expectedComponentBase) return true;
        string fileName = Path.GetFileName(moduleFullPath) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(_componentDllPath) &&
            string.Equals(fileName, Path.GetFileName(_componentDllPath), StringComparison.OrdinalIgnoreCase))
            return true;
        return !string.IsNullOrWhiteSpace(_componentName) &&
               string.Equals(fileName, _componentName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Loader-hook/arrest breakpoints live in ntdll / the component export, not in
    /// the component's own code pages, so a component re-base must never drop them.
    /// </summary>
    private static bool IsLoaderHook(Breakpoint bp) => bp.Internal;

    /// <summary>Resolve symbol addresses for all pending breakpoints against a module's symbols.</summary>
    public void ResolveAndInstallBreakpoints(Func<string, ISymbolProvider> provider, string moduleFullPath, IntPtr moduleBase)
    {
        // Every unrelated LOAD_DLL re-enters here; reloading the PDB each time stalls the
        // debug-event loop for the whole attach replay. Nothing to do unless the module or
        // the breakpoint set/state changed since the last successful pass.
        if (ComponentRejectionReason == null &&
            BreakpointSignature(moduleFullPath, moduleBase) == _lastResolveSignature)
            return;

        if (IsTargetComponent(moduleFullPath, moduleBase) && File.Exists(moduleFullPath) &&
            !Vb6ModuleVerifier.IsVb6Component(moduleFullPath, out string? vb6Reason))
        {
            ComponentRejectionReason = vb6Reason;
            _sink.OnLog("vb6gate",
                $"REJECT component {moduleFullPath}: {vb6Reason} — no breakpoints installed (this debugger is VB6-only).");
            return;
        }

        var symbols = provider(moduleFullPath);
        try
        {
            if (!symbols.IsLoaded)
            {
                _sink.OnLog("bp", $"symbols not loaded for {moduleFullPath} — breakpoints stay pending.");
                return;
            }

            _sink.OnLog("bp", $"resolving breakpoints against {moduleFullPath} base=0x{(ulong)moduleBase.ToInt64():X} " +
                              $"provider={GetProviderInfo(symbols)}");

            // Loader activity can re-map the component at a NEW base (activation
            // recycled the surrogate, or a reload placed the image elsewhere). Any
            // breakpoint previously resolved against the OLD base points at the old,
            // now-unmapped image — drop those stale patches and reinstate the
            // breakpoints so this pass re-resolves them against the new base.
            if (ComponentModule is { BaseAddress: var prevBase } && prevBase != moduleBase &&
                IsTargetComponent(moduleFullPath, moduleBase))
            {
                _sink.OnLog("bp",
                    $"component rebased 0x{prevBase.ToInt64():X} -> 0x{moduleBase.ToInt64():X}; " +
                    "clearing stale component patches for re-resolution");
                DisposeHitProviders();
                foreach (var bp in _breakpoints.All.Where(bp => !IsLoaderHook(bp)))
                {
                    foreach (var stale in bp.Addresses)
                        _patcher?.Remove(stale.Address);
                    _breakpoints.ReinstatePending(bp.Id);
                }
            }

            ComponentModule = (moduleBase, moduleFullPath);

            foreach (var bp in _breakpoints.GetBreakpointsToInstall())
            {
                if (bp.State == BreakpointState.Enabled) continue;

                switch (bp.Kind)
                {
                    case BreakpointKind.Function when bp.FunctionName != null:
                    {
                        _sink.OnLog("bp", $"function bp '{bp.FunctionName}' resolving...");
                        var matches = MatchFunctionsByName(symbols, moduleFullPath, bp.FunctionName);
                        var usable = matches.Where(f => f.RelativeVirtualAddress != 0).ToArray();
                        if (usable.Length == 1)
                        {
                            var fn = usable[0];
                            // Prefer the function's first source-line RVA when present inside the
                            // function body so the stop occurs right after the VB6 stack prologue
                            // (making EBP, locals and Me valid immediately).
                            ulong targetRva = fn.RelativeVirtualAddress;
                            var firstLine = fn.Lines
                                .Select(l => (ulong)l.Address.ToInt64())
                                .Where(rva => rva >= fn.RelativeVirtualAddress &&
                                              (fn.Size <= 0 || rva < fn.RelativeVirtualAddress + (ulong)fn.Size))
                                .OrderBy(rva => rva)
                                .FirstOrDefault();
                            if (firstLine > fn.RelativeVirtualAddress)
                                targetRva = firstLine;

                            IntPtr address = AddOffset(moduleBase, targetRva);
                            _sink.OnLog("bp", $"  '{bp.FunctionName}' RVA=0x{targetRva:X} (fnStart=0x{fn.RelativeVirtualAddress:X}) -> 0x{address.ToInt64():X}");
                            InstallAtAddress(bp, address, fn.Name);
                        }
                        else if (matches.Length > 1)
                        {
                            string detail = string.Join("; ", matches.Select(f => f.Name));
                            _breakpoints.SetPendingReason(bp.Id,
                                $"ambiguous: {matches.Length} functions match '{bp.FunctionName}' ({detail}); qualify with Class.Member or Module!Member");
                            _sink.OnLog("bp", $"  AMBIGUOUS ({matches.Length}): {detail}");
                        }
                        else
                        {
                            _breakpoints.SetPendingReason(bp.Id, $"function '{bp.FunctionName}' not found in symbols");
                            _sink.OnLog("bp", $"  function '{bp.FunctionName}' NOT FOUND in symbols.");
                        }
                        break;
                    }
                    case BreakpointKind.Source when bp.SourceFile != null:
                    {
                        _sink.OnLog("bp", $"source bp {bp.SourceFile}:{bp.SourceLine} resolving...");
                        var candidates = symbols.FindLinesBySourceFile(bp.SourceFile);
                        _sink.OnLog("bp", $"  {candidates.Count} line record(s) for '{Path.GetFileName(bp.SourceFile)}'");

                        var line = SourceLineMatcher.Select(bp.SourceLine, bp.FunctionName, candidates,
                            out var selection, out var exact);
                        switch (selection)
                        {
                            case SourceLineMatcher.Selection.Single:
                            case SourceLineMatcher.Selection.FunctionContext:
                            {
                                _sink.OnLog("bp", $"  selected L{line!.LineNumber} RVA=0x{line.Rva:X} in {line.FunctionName}" +
                                                  (selection == SourceLineMatcher.Selection.FunctionContext ? " (function context)" : ""));
                                int installed = InstallAtAddress(bp, AddOffset(moduleBase, line.Rva),
                                    $"L{line.LineNumber} RVA=0x{line.Rva:X} ({line.FunctionName})");
                                // A failed install keeps its real reason (claimed / patch-write); it is never
                                // redirected to the procedure entry.
                                if (installed == 1)
                                {
                                    bp.BoundLine = line.LineNumber;
                                    bp.BindKind = "exact";
                                }
                                break;
                            }
                            case SourceLineMatcher.Selection.Ambiguous:
                            {
                                string detail = string.Join("; ", exact.Select(l => $"L{l.LineNumber} RVA=0x{l.Rva:X} in {l.FunctionName}"));
                                _breakpoints.SetPendingReason(bp.Id, $"ambiguous: {exact.Count} line records for {bp.SourceLine} ({detail})");
                                _sink.OnLog("bp", $"  REJECTED (stays pending): {detail}");
                                _sink.OnLog("bp", $"  hint: pass a function name to disambiguate, e.g. '{exact[0].FunctionName.Split("::").Last()}'");
                                break;
                            }
                            case SourceLineMatcher.Selection.Missing:
                            {
                                string? lineText = null;
                                try { lineText = SourceLineText?.Invoke(bp.SourceFile, bp.SourceLine); } catch { }
                                var snap = SourceLineMatcher.IsBlockKeywordLine(lineText)
                                    ? new SourceLineMatcher.SnapResult(null,
                                        $"line {bp.SourceLine} ('{lineText!.Trim()}') only closes or switches a block and has no code of its own; " +
                                        "put the breakpoint on the first line inside the block")
                                    : SourceLineMatcher.SnapForward(bp.SourceLine, bp.FunctionName, candidates);
                                if (snap.Bound is { } snapped)
                                {
                                    _sink.OnLog("bp", $"  line {bp.SourceLine} has no PDB record; snapped to L{snapped.LineNumber} " +
                                                      $"RVA=0x{snapped.Rva:X} in {snapped.FunctionName}");
                                    int installed = InstallAtAddress(bp, AddOffset(moduleBase, snapped.Rva),
                                        $"L{bp.SourceLine}->L{snapped.LineNumber} RVA=0x{snapped.Rva:X} ({snapped.FunctionName})");
                                    if (installed == 1)
                                    {
                                        bp.BoundLine = snapped.LineNumber;
                                        bp.BindKind = "snapped";
                                    }
                                }
                                else
                                {
                                    _breakpoints.SetPendingReason(bp.Id, snap.Refusal ?? $"no line record for {bp.SourceLine}");
                                    _sink.OnLog("bp", $"  line {bp.SourceLine} stays pending: {snap.Refusal}");
                                }
                                break;
                            }
                        }
                        break;
                    }
                }
            }
            _lastResolveSignature = BreakpointSignature(moduleFullPath, moduleBase);
        }
        finally
        {
            symbols.Dispose();
        }
    }

    private string? _lastResolveSignature;

    private string BreakpointSignature(string modulePath, IntPtr moduleBase) =>
        $"{modulePath}@{moduleBase.ToInt64():X}|" +
        string.Join(";", _breakpoints.All.Select(bp => $"{bp.Id}:{bp.State}:{bp.SourceFile}:{bp.SourceLine}:{bp.FunctionName}"));

    private static FunctionSymbol[] MatchFunctionsByName(
        ISymbolProvider symbols, string moduleFullPath, string requestedName)
    {
        string target = requestedName.Trim();
        int bang = target.IndexOf('!');
        if (bang >= 0)
        {
            string modulePrefix = target[..bang].Trim();
            string moduleBaseName = Path.GetFileNameWithoutExtension(moduleFullPath) ?? string.Empty;
            string moduleFileName = Path.GetFileName(moduleFullPath) ?? string.Empty;
            if (!string.Equals(modulePrefix, moduleBaseName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(modulePrefix, moduleFileName, StringComparison.OrdinalIgnoreCase))
            {
                return Array.Empty<FunctionSymbol>();
            }
            target = target[(bang + 1)..].Trim();
        }

        string normalizedTarget = target.Replace("::", ".");
        bool isQualified = normalizedTarget.Contains('.');
        var all = symbols.EnumerateFunctions();

        // Tier 1: exact normalized match (e.g. Class::Member or Class.Member).
        var exact = all
            .Where(f => string.Equals(f.Name.Replace("::", "."), normalizedTarget, StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToArray();
        if (exact.Length > 0 || isQualified)
            return exact;

        // Tier 2: unqualified member name (e.g. UpdateDetails -> Class::UpdateDetails);
        // returns all matching classes so the caller rejects >1 as ambiguous.
        return all
            .Where(f => SourceLineMatcher.FunctionMatches(f.Name, target))
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToArray();
    }

    /// <summary>
    /// Evaluates a breakpoint condition against the stopped top frame. Returns true when
    /// the condition evaluates to a truthy VB6 value OR when the expression cannot be
    /// evaluated (fail-open so a bad condition never silently suppresses a breakpoint).
    /// </summary>
    private bool EvaluateBreakpointCondition(string condition, Func<StackFrame?> frameOfHit, out string? error)
    {
        error = null;
        try
        {
            var frame = frameOfHit();
            if (frame == null)
            {
                error = "no stack frame to evaluate the condition in";
                return true;
            }
            var eval = new ExpressionEvaluator().Evaluate(condition, frame);
            if (!eval.Success || eval.Value == null)
            {
                error = eval.Error ?? "unknown";
                _sink.OnLog("bp", $"  condition '{condition}' could not be evaluated ({error}) — stopping");
                return true;
            }
            return IsTruthy(eval.Value);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _sink.OnLog("bp", $"  condition '{condition}' error ({ex.Message}) — stopping");
            return true;
        }
    }

    private string EvaluateForLogpoint(string expression, Func<StackFrame?> frameOfHit)
    {
        var frame = frameOfHit();
        if (frame == null) return "<no frame>";
        var eval = new ExpressionEvaluator().Evaluate(expression, frame);
        return eval.Success && eval.Value != null ? eval.Value.DisplayValue : $"<{eval.Error ?? "unavailable"}>";
    }

    public static bool IsTruthy(Vb6Value value) => value.Raw switch
    {
        null => false,
        bool b => b,
        byte by => by != 0,
        short s => s != 0,
        int i => i != 0,
        long l => l != 0,
        float f => f != 0f,
        double d => d != 0d,
        decimal dec => dec != 0m,
        string str => str.Length > 0,
        IntPtr ptr => ptr != IntPtr.Zero,
        _ => true,
    };

    /// <summary>
    /// Transactional patch install at an absolute address: claim without enabling,
    /// write + read-back the INT3, and only then mark the breakpoint enabled.
    /// On failure the claim is undone and the breakpoint reports a pending reason.
    /// </summary>
    private int InstallAtAddress(Breakpoint bp, IntPtr address, string? label)
    {
        if (!_breakpoints.TryClaimAddress(bp.Id, address))
        {
            _breakpoints.SetPendingReason(bp.Id, $"address 0x{address.ToInt64():X} already claimed by another breakpoint");
            _sink.OnLog("bp", $"  address 0x{address.ToInt64():X} already claimed by another breakpoint.");
            return 0;
        }

        bool liftedForStep;
        lock (_liftedForStep) liftedForStep = _liftedForStep.Contains(address);
        bool ok = liftedForStep || _patcher!.Install(address);
        if (ok)
        {
            _breakpoints.ConfirmAddress(bp.Id, address);
            _breakpoints.SetPendingReason(bp.Id, null);
            _sink.OnLog("bp", $"  INT3 install verified @0x{address.ToInt64():X} ({(string.IsNullOrWhiteSpace(label) ? "bp" : label)})");
            return 1;
        }

        _breakpoints.UndoAddress(bp.Id, address);
        _breakpoints.SetPendingReason(bp.Id, $"patch-write failed @0x{address.ToInt64():X} ({(string.IsNullOrWhiteSpace(label) ? "bp" : label)}) Win32 0x{_patcher!.LastInstallError:X}");
        _sink.OnLog("bp", $"  INT3 install FAILED @0x{address.ToInt64():X} ({(string.IsNullOrWhiteSpace(label) ? "bp" : label)}) Win32 0x{_patcher!.LastInstallError:X}");
        return 0;
    }

    /// <summary>Patch-verification diagnostic: current byte at an installed address.</summary>
    public string? ReadPatchVerification(IntPtr address)
    {
        if (_patcher == null) return null;
        return _patcher.TryReadByte(address, out byte value)
            ? $"0x{value:X2}"
            : $"unreadable(0x{_patcher.LastReadError:X})";
    }

    /// <summary>
    /// Full diagnostic for an INT3 hit: matched breakpoint ID, exception address,
    /// normalized patched address, saved original instruction byte, and module/RVA.
    /// </summary>
    private string DescribeBreakpointHit(Breakpoint bp, DebugEvent evt)
    {
        var sb = new System.Text.StringBuilder(
            $"INT3 hit bp={bp.Id} exceptAddr=0x{evt.ExceptionAddress.ToInt64():X} firstChance={evt.FirstChance}");

        IntPtr patched = IntPtr.Zero;
        foreach (var addr in bp.Addresses)
        {
            if (addr.Address == evt.ExceptionAddress ||
                addr.Address == evt.ExceptionAddress - 1 ||
                addr.Address == evt.ExceptionAddress + 1)
            {
                patched = addr.Address;
                break;
            }
        }

        if (patched != IntPtr.Zero)
        {
            sb.Append($" patched=0x{patched.ToInt64():X}");
            if (_patcher!.TryGetOriginalByte(patched, out byte original))
                sb.Append($" original=0x{original:X2}");
        }

        if (ComponentModule is { } c && evt.ExceptionAddress.ToInt64() >= c.BaseAddress.ToInt64())
        {
            sb.Append($" module={System.IO.Path.GetFileName(c.Path)} rva=0x{evt.ExceptionAddress.ToInt64() - c.BaseAddress.ToInt64():X}");
        }
        else if (_moduleByBase.TryGetValue(evt.ExceptionAddress, out var path))
        {
            sb.Append($" module={System.IO.Path.GetFileName(path)}");
        }

        return sb.ToString();
    }

    private static string GetProviderInfo(ISymbolProvider symbols)
    {
        var props = symbols.GetType().GetProperties()
            .Where(p => p.Name is "ProviderDll" or "PdbPath")
            .Select(p => $"{p.Name}={p.GetValue(symbols) ?? "-"}")
            .ToArray();
        return props.Length > 0 ? string.Join(", ", props) : symbols.GetType().Name;
    }

    // ------------------------------------------------------------- context

    private sealed record CpuContext(uint Eip, uint EFlags, uint Esp, uint Ebp, uint Ecx, uint Edx);

    /// <summary>Top-frame variable-inspection summary (drives the structured `vars` diagnostic).</summary>
    private sealed record FrameInspection(
        bool EntryBreak,
        string? Class,
        int MemberCount,
        int ParsedParams,
        int DecodedParams,
        int ParsedLocals,
        int DecodedLocals,
        string? MeUnavailable);

    private sealed record CpuContext64(ulong Rip, ulong Rsp, ulong R8);

    private CpuContext64? ReadThreadContext64(uint tid)
    {
        IntPtr hThread = OpenThread(Kernel32.THREAD_ALL_ACCESS, false, tid);
        if (hThread == IntPtr.Zero) return null;
        try
        {
            // Native x64 CONTEXT (CONTEXT_CONTROL | CONTEXT_INTEGER | CONTEXT_AMD64).
            // Rsp@0x88, R8@0xA8, Rip@0xE8. Works when the thread executes 64-bit code
            // (loader/worker threads of a WOW64 process), which is exactly our case.
            var buf = new byte[0x1000];
            BitConverter.GetBytes(0x00000003u | 0x00100000u).CopyTo(buf, 0);
            if (!GetThreadContext(hThread, buf)) return null;
            return new CpuContext64(
                BitConverter.ToUInt64(buf, 0xE8),
                BitConverter.ToUInt64(buf, 0x88),
                BitConverter.ToUInt64(buf, 0xA8));
        }
        finally
        {
            Kernel32.CloseHandle(hThread);
        }
    }

    private static ulong ReadU64(IntPtr hProcess, IntPtr address)
    {
        var b = new byte[8];
        return ReadProcessMemory(hProcess, address, b, 8) ? BitConverter.ToUInt64(b, 0) : 0;
    }

    /// <summary>Resolve the target's NATIVE ntdll base (System32\ntdll.dll, the 64-bit
    /// one) by walking the native (x64) PEB's loader list. For a WOW64 target the X86
    /// PEB walk only ever yields the 32-bit ntdll; the native one (which services 32-bit
    /// DLL loads through the WOW64 layer) must come from the 64-bit PEB. EnumProcessModulesEx
    /// is NOT usable here: it reports the 32-bit module bases for a WOW64 target.</summary>
    private long FindNativeNtdllBase64()
    {
        if (_processHandle == IntPtr.Zero || Environment.Is64BitProcess == false) return 0;
        if (IsWow64Target == false) return 0;

        // 1. Native PEB via NtQueryInformationProcess(ProcessBasicInformation).
        var pbi = new byte[48];
        if (Kernel32.NtQueryInformationProcess(_processHandle, Kernel32.ProcessBasicInformation, pbi, 48, out _) != 0)
            return 0;
        ulong peb = BitConverter.ToUInt64(pbi, 8);
        if (peb == 0) return 0;

        // 2. PEB->Ldr at +0x18 (x64).
        ulong ldr = ReadU64(_processHandle, new IntPtr((long)peb + 0x18));
        if (ldr == 0) return 0;

        // 3. Ldr->InLoadOrderModuleList head at +0x10; entries start at its Flink.
        //    LDR_DATA_TABLE_ENTRY64: InLoadOrderLinks@0, DllBase@0x30,
        //    FullDllName(+0x48): Length@0x48, Buffer(u64)@0x50.
        ulong head = ReadU64(_processHandle, new IntPtr((long)(ldr + 0x10)));
        if (head == 0) return 0;

        ulong cur = head;
        string sys32 = System.Environment.SystemDirectory;
        for (int i = 0; i < 128 && cur != ldr + 0x10; i++)
        {
            ulong dllBase = ReadU64(_processHandle, new IntPtr((long)(cur + 0x30)));
            if (dllBase != 0)
            {
                int len = (int)(ReadU16(_processHandle, new IntPtr((long)(cur + 0x48))) & 0xFFFF);
                ulong buf = ReadU64(_processHandle, new IntPtr((long)(cur + 0x50)));
                if (buf != 0 && len > 0 && len <= 1040)
                {
                    string name = ReadUnicode(_processHandle, new IntPtr((long)buf), len);
                    if (System.IO.Path.GetFileName(name).Equals("ntdll.dll", System.StringComparison.OrdinalIgnoreCase)
                        && name.StartsWith(sys32, System.StringComparison.OrdinalIgnoreCase))
                        return (long)dllBase;
                }
            }
            ulong flink = ReadU64(_processHandle, new IntPtr((long)cur));
            if (flink == cur || flink == ldr + 0x10) break;
            cur = flink;
        }
        return 0;
    }

    private static ushort ReadU16(IntPtr hProcess, IntPtr address)
    {
        var b = new byte[2];
        return ReadProcessMemory(hProcess, address, b, 2) ? BitConverter.ToUInt16(b, 0) : (ushort)0;
    }

    private CpuContext? ReadThreadContext(uint tid)
    {
        IntPtr hThread = OpenThread(Kernel32.THREAD_ALL_ACCESS, false, tid);
        if (hThread == IntPtr.Zero) return null;
        try
        {
            // 32-bit context layout (matches WOW64_CONTEXT). Ebp 0xB4, Eip 0xB8, EFlags 0xC0, Esp 0xC4,
            // Edx 0xA8, Ecx 0xAC.
            var buf = new byte[0x2CC];
            BitConverter.GetBytes(0x00010003u /*CONTEXT_CONTROL | CONTEXT_INTEGER*/).CopyTo(buf, 0);

            bool ok = IsWow64Target
                ? Wow64GetThreadContext(hThread, buf)
                : GetThreadContext(hThread, buf);
            if (!ok) return null;

            return new CpuContext(
                BitConverter.ToUInt32(buf, 0xB8),
                BitConverter.ToUInt32(buf, 0xC0),
                BitConverter.ToUInt32(buf, 0xC4),
                BitConverter.ToUInt32(buf, 0xB4),
                BitConverter.ToUInt32(buf, 0xAC),
                BitConverter.ToUInt32(buf, 0xA8));
        }
        finally
        {
            Kernel32.CloseHandle(hThread);
        }
    }

    private void UpdateThreadContext(uint tid, uint eip, uint eflags)
    {
        IntPtr hThread = OpenThread(Kernel32.THREAD_ALL_ACCESS, false, tid);
        if (hThread == IntPtr.Zero) return;
        try
        {
            var buf = new byte[0x2CC];
            BitConverter.GetBytes(0x00010003u).CopyTo(buf, 0);
            if (IsWow64Target ? Wow64GetThreadContext(hThread, buf) : GetThreadContext(hThread, buf))
            {
                BitConverter.GetBytes(eip).CopyTo(buf, 0xB8);
                BitConverter.GetBytes(eflags).CopyTo(buf, 0xC0);
                if (IsWow64Target) Wow64SetThreadContext(hThread, buf); else SetThreadContext(hThread, buf);
            }
        }
        finally
        {
            Kernel32.CloseHandle(hThread);
        }
    }

    private static bool IsWow64(uint pid)
    {
        IntPtr h = Kernel32.OpenProcess(Kernel32.PROCESS_QUERY_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            bool w = false;
            return Kernel32.IsWow64Process(h, out w) && w;
        }
        finally { Kernel32.CloseHandle(h); }
    }

    private static bool IsProcessAlive(uint pid)
    {
        IntPtr h = Kernel32.OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            return Kernel32.GetExitCodeProcess(h, out uint code) && code == Kernel32.STILL_ACTIVE;
        }
        finally { Kernel32.CloseHandle(h); }
    }

    /// <summary>Wake a parked stop and ask the owning thread to detach cleanly.</summary>
    public void RequestStop()
    {
        _stopRequested = true;
        _resumeGate.Set();
    }

    private void WaitForResume()
    {
        try { _resumeGate.Wait(_ct); }
        catch (OperationCanceledException) { _stopRequested = true; }
    }

    /// <summary>Remove all patches and put the thread back on the instruction its INT3 replaced.</summary>
    private void ReleaseThreadFromBreakpoint(DebugEvent evt)
    {
        _patcher?.RemoveAll();
        var ctx = ReadThreadContext(evt.ThreadId);
        if (ctx != null)
            UpdateThreadContext(evt.ThreadId, eip: (uint)evt.ExceptionAddress.ToInt64(), eflags: ctx.EFlags & ~0x100u);
    }

    /// <summary>
    /// Threads may already have queued an INT3 event for a patch we are about to remove;
    /// detaching with such an event pending resumes them past a byte that no longer exists.
    /// </summary>
    private void DrainBeforeDetach()
    {
        if (_patcher == null || _events == null) return;

        var formerPatches = new HashSet<IntPtr>(_patcher.PatchedAddresses);
        foreach (var bp in _breakpoints.All)
            foreach (var address in bp.Addresses)
                formerPatches.Add(address.Address);
        _patcher.RemoveAll();

        var deadline = DateTime.UtcNow.AddMilliseconds(500);
        while (DateTime.UtcNow < deadline)
        {
            if (!_events.Wait(out var evt, timeoutMs: 50, _processId) || evt == null) break;
            if (evt.Type == DebugEventType.EXIT_PROCESS_DEBUG_EVENT) return;

            bool handled = true;
            if (evt.Type == DebugEventType.EXCEPTION_DEBUG_EVENT)
            {
                bool isBreakpoint = evt.ExceptionCode == ExceptionCodes.EXCEPTION_BREAKPOINT ||
                                    evt.ExceptionCode == ExceptionCodes.WX86_BREAKPOINT;
                bool isStep = evt.ExceptionCode == ExceptionCodes.EXCEPTION_SINGLE_STEP ||
                              evt.ExceptionCode == ExceptionCodes.WX86_SINGLE_STEP;
                if (isBreakpoint && formerPatches.Contains(evt.ExceptionAddress))
                {
                    var ctx = ReadThreadContext(evt.ThreadId);
                    if (ctx != null)
                        UpdateThreadContext(evt.ThreadId, (uint)evt.ExceptionAddress.ToInt64(), ctx.EFlags & ~0x100u);
                }
                else if (!isBreakpoint && !isStep)
                {
                    handled = false;
                }
            }

            try { _events.Continue(evt, handled); }
            catch (Exception ex) { _sink.OnLog("warn", $"detach-drain continue failed: {ex.Message}"); break; }
        }
    }

    private void Detach(bool processExited = false)
    {
        if (!IsAttached) return;

        if (!processExited)
        {
            try { DrainBeforeDetach(); }
            catch (Exception ex) { _sink.OnLog("warn", $"detach-drain failed: {ex.Message}"); }
            Kernel32.DebugSetProcessKillOnExit(false);
            Kernel32.DebugActiveProcessStop(_processId);
        }
        IsAttached = false;
        _journal?.Dispose();         // removes the journal when every patch was taken out; keeps it when one could not be restored
    }

    public void Dispose()
    {
        if (_loopActive)
        {
            RequestStop();
            if (!_loopExited.Wait(TimeSpan.FromSeconds(5)))
            {
                _sink.OnLog("warn", "engine loop did not exit within 5s; detaching from the calling thread");
                Detach();
            }
        }
        else
        {
            Detach();
        }
        DisposeHitProviders();
        if (_processHandle != IntPtr.Zero) Kernel32.CloseHandle(_processHandle);
        _processHandle = IntPtr.Zero;
    }

    // ---------------------------------------------------------- P/Invoke

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint access, bool inherit, uint tid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetThreadContext(IntPtr hThread, byte[] lpContext);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadContext(IntPtr hThread, byte[] lpContext);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Wow64GetThreadContext(IntPtr hThread, byte[] lpContext);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Wow64SetThreadContext(IntPtr hThread, byte[] lpContext);
}