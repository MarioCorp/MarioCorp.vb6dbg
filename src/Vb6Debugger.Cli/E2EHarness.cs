using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Pefile;
using Vb6Debugger.Runtime.ComPlus;

namespace Vb6Debugger.Cli;

/// <summary>
/// Address-based end-to-end test for the whole native-debug stack (no symbols):
///
///   vb6dbg test-attach-dllhost &lt;appId&gt; &lt;component-dll&gt; [export] [--stops N]
///       [--timeout-sec N] [--log &lt;file&gt;]
///
/// Polls for the SCM-spawned COM+ surrogate (dllhost.exe /Processid:{appId}),
/// attaches inside its startup window, then patches the component's export
/// (e.g. DllGetClassObject) the instant its module loads during a client
/// activation, and reports each INT3 stop.
///
///   vb6dbg test-launch &lt;client-exe&gt; &lt;component-dll&gt; [export] [--args &lt;string&gt;]
///       [--stops N] [--timeout-sec N] [--log &lt;file&gt;]
///
/// Spawns the client UNDER the debugger (DEBUG_PROCESS). Every LOAD_DLL is then
/// deterministically delivered before the target's code can run the COM
/// activation, so the module-load handler patches the export ahead of the first
/// call — no surrogate, loader hook, or polling race.
///
/// Win32 constraint honored here: WaitForDebugEvent must be called from the
/// same thread that called DebugActiveProcess, so the attach+loop runs on one
/// dedicated thread.
/// </summary>
public static class E2EHarness
{
    public static async Task<int> RunAsync(string[] args)
    {
        var parsed = Parse(args);
        if (parsed == null) { PrintUsage(); return 2; }

        var (appId, componentDll, export, stops, timeoutSec, logPath) = parsed.Value;

        StreamWriter? sw = null;
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            var fs = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            sw = new StreamWriter(fs) { AutoFlush = true };
        }
        void Log(string s)
        {
            Console.WriteLine(s);
            sw?.WriteLine(s);
        }

        string fullPath = Path.GetFullPath(componentDll);
        if (!File.Exists(fullPath)) { Log($"component DLL not found: {fullPath}"); return 2; }

        uint rva;
        ulong imageBase;
        try
        {
            rva = PeExportReader.FindExportRva(fullPath, export);
            imageBase = PeExportReader.FindImageBase(fullPath);
        }
        catch (Exception ex)
        {
            Log($"cannot resolve '{export}' in {fullPath}: {ex.Message}");
            return 2;
        }
        Log($"export {export} RVA = 0x{rva:X} ImageBase = 0x{imageBase:X} ({fullPath})");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var sink = new E2ESink(Path.GetFileName(fullPath), Log);
        using var engine = new Vb6DebugEngine(sink);
        sink.ModuleLoadedAction = (moduleBase, modulePath) =>
        {
            if (!string.Equals(Path.GetFileName(modulePath), Path.GetFileName(fullPath), StringComparison.OrdinalIgnoreCase))
                return;
            IntPtr target = new(moduleBase.ToInt64() + rva);
            Log($"MODULE 0x{(ulong)moduleBase.ToInt64():X} {modulePath}");
            bool ok = engine.InstallAddressBreakpoint(target, tag: $"{export}+0x{rva:X}");
            Log($"PATCH {(ok ? "installed" : "skipped")} @0x{(ulong)target.ToInt64():X}");
            sink.PatchInstalled.Set();
        };

        // Spawn + attach + drive the debug loop on ONE thread (Win32 debug rule).
        // The COM+ app runs under NetworkService, so SCM spawns the surrogate
        // itself at activation time; we poll for that fresh dllhost and attach
        // inside its startup window (before the component DLL is requested).
        var driver = Task.Run(async () =>
        {
            Log("AWAITING_ACTIVATION");
            Log("Call the component from a 32-bit client now (e.g. CreateObject).");

            uint? pid = null;
            var pollDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSec);
            string wantAppId = appId.ToString().ToUpperInvariant();
            string componentBase = Path.GetFileName(fullPath);
            // Track module-set stability so we attach only to a surrogate that has
            // finished its SCM ready-handshake. Attaching mid-handshake freezes the
            // process long enough that SCM aborts it and spawns a replacement the
            // client actually lands on.
            var stability = new Dictionary<uint, (string Sig, int Count)>();

            while (DateTime.UtcNow < pollDeadline)
            {
                var candidates = new ComPlusProcessLocator().GetRunningDllHosts()
                    .Where(h => string.Equals(h.AppId, wantAppId, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(h => h.StartTimeUtcTicks)
                    .ToList();

                // Prefer a host that already has the component loaded (activation already happened).
                var match = candidates.FirstOrDefault(h =>
                    h.LoadedModules.Any(m => string.Equals(Path.GetFileName(m), componentBase, StringComparison.OrdinalIgnoreCase)));
                if (match != null) { pid = match.ProcessId; Log($"surrogate pid {pid} already has {componentBase}"); break; }

                var fresh = candidates.FirstOrDefault();
                if (fresh != null)
                {
                    string sig = string.Join("\u001f", fresh.LoadedModules
                        .Select(m => Path.GetFileName(m)).OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                    bool isStable = stability.TryGetValue(fresh.ProcessId, out var st) && st.Sig == sig;
                    int count = isStable ? st.Count + 1 : 1;
                    stability[fresh.ProcessId] = (sig, count);
                    long ageMs = (DateTime.UtcNow.Ticks - fresh.StartTimeUtcTicks) / TimeSpan.TicksPerMillisecond;
                    if (count >= 6 && ageMs >= 1500) // ~1s stable + 1.5s old → handshake done
                    {
                        pid = fresh.ProcessId;
                        Log($"surrogate pid {pid} ready-idle (mods={fresh.LoadedModules.Count} stable={count} age={ageMs}ms); attaching before component load");
                        break;
                    }
                }

                if (DateTime.UtcNow > pollDeadline - TimeSpan.FromSeconds(5))
                {
                    var latest = candidates.FirstOrDefault();
                    if (latest != null)
                    {
                        pid = latest.ProcessId;
                        Log($"surrogate pid {pid} attach-last-resort (deadline near)");
                        break;
                    }
                }

                try { await Task.Delay(150, cts.Token); }
                catch (OperationCanceledException) { return; }
            }

            if (pid == null)
            {
                Log($"no surrogate appeared for AppID {{{appId}}} within {timeoutSec}s");
                return;
            }

            Log($"SURROGATE pid {pid} appeared; attaching (DebugActiveProcess)");
            sink.SurrogatePid = pid.Value;
            // Poll the module list while the loop runs: a WOW64 dllhost does not
            // deliver a post-attach LOAD_DLL for the component, but the poll picks
            // it up as soon as it is mapped during the client's activation.
            await engine.AttachAndRunAsync(pid.Value, cts.Token, alreadyDebugged: false,
                modulePollInterval: TimeSpan.FromMilliseconds(50));
        });

        // Tight PEB hunter on a dedicated thread: the moment the component module
        // is mapped, install the INT3 at base+rva before COM calls DllGetClassObject.
        // (Alternative to the poller's module-loaded callback, which loses the race.)
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSec);
        var hunter = new Thread(() =>
        {
            string mod = Path.GetFileName(fullPath);
            uint expectedBase = (uint)imageBase;

            // Deterministic layer: arm the LdrLoadDll arrest once the engine is attached.
            while (!engine.IsAttached && DateTime.UtcNow < deadline && !sink.ProcessExited)
                Thread.Sleep(20);
            if (engine.IsAttached)
            {
                try
                {
                    bool armed = engine.EnableFactoryArrest(expectedBase, fullPath, (int)rva);
                    Log($"ARREST {(armed ? "armed" : "NOT-ARMED")}");
                }
                catch (Exception ex)
                {
                    Log($"ARREST error: {ex.GetType().Name}: {ex.Message}");
                }
            }

            // Best-effort tight PEB hunt on top.
            while (!sink.PatchInstalled.IsSet && DateTime.UtcNow < deadline && !sink.ProcessExited)
            {
                try
                {
                    if (engine.TryInstallBreakpointOnModule(expectedBase, (int)rva, out _,
                        out IntPtr tgt))
                    {
                        Log($"HUNTER installed @0x{(ulong)tgt.ToInt64():X}");
                        sink.PatchInstalled.Set();
                        break;
                    }
                }
                catch { }
                Thread.Sleep(10);
            }
        }) { IsBackground = true, Name = "hunter" };
        hunter.Start();

        bool patchInstalled = false;
        while (DateTime.UtcNow < deadline && !sink.ProcessExited)
        {
            if (sink.PatchInstalled.Wait(100)) { patchInstalled = true; break; }
        }

        if (!patchInstalled)
        {
            Log($"--- result: no module load observed for {Path.GetFileName(fullPath)} within {timeoutSec}s " +
                $"(surrogate pid {sink.SurrogatePid}) processExited={sink.ProcessExited}");
            Log("=== live dllhost processes ===");
            foreach (var h in new ComPlusProcessLocator().GetRunningDllHosts().OrderBy(h => h.StartTimeUtcTicks))
                Log($"  pid {h.ProcessId} appid {{{h.AppId}}} started={h.StartTimeUtcTicks} mods={h.LoadedModules.Count}");
            Log("=== target module snapshot (pid " + sink.SurrogatePid + ") ===");
            engine.DumpModuleSnapshot();
            cts.Cancel();
            try { await driver; } catch { }
            sw?.Dispose();
            return 1;
        }

        int hits = 0;
        while (hits < stops && DateTime.UtcNow < deadline && !sink.ProcessExited)
        {
            if (sink.Hit.Wait(100))
            {
                sink.Hit.Reset();
                hits++;
                Log($"HIT#{hits} eip=0x{(ulong)sink.LastEip.ToInt64():X} tid={sink.LastTid}");
                engine.Resume();
            }
        }

        Log($"--- result: hits={hits} requested={stops} timeout={timeoutSec}s " +
            $"processExited={sink.ProcessExited}");

        if (hits == 0)
        {
            Log("=== live dllhost processes ===");
            foreach (var h in new ComPlusProcessLocator().GetRunningDllHosts().OrderBy(h => h.StartTimeUtcTicks))
                Log($"  pid {h.ProcessId} appid {{{h.AppId}}} started={h.StartTimeUtcTicks} mods={h.LoadedModules.Count}");
        }

        cts.Cancel();
        try { engine.Resume(); } catch { }
        try { await driver; } catch { }
        sw?.Dispose();
        return hits > 0 ? 0 : 1;
    }

    private static (Guid AppId, string ComponentDll, string Export, int Stops, int TimeoutSec, string? LogPath)? Parse(string[] args)
    {
        string? appIdRaw = null, dll = null, export = "DllGetClassObject", logPath = null;
        int stops = 1, timeoutSec = 90;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--stops" when i + 1 < args.Length && int.TryParse(args[i + 1], out var v): stops = Math.Max(1, v); i++; break;
                case "--timeout-sec" when i + 1 < args.Length && int.TryParse(args[i + 1], out var v): timeoutSec = Math.Max(10, v); i++; break;
                case "--log" when i + 1 < args.Length: logPath = args[i + 1]; i++; break;
                default:
                    if (appIdRaw == null) appIdRaw = args[i];
                    else if (dll == null) dll = args[i];
                    else if (export == "DllGetClassObject" && !args[i].StartsWith('-')) export = args[i];
                    else return null;
                    break;
            }
        }

        if (appIdRaw == null || dll == null) return null;
        if (!Guid.TryParse(appIdRaw.Replace("{", "").Replace("}", ""), out var appId)) return null;
        return (appId, dll, export, stops, timeoutSec, logPath);
    }

    public static async Task<int> RunLaunchAsync(string[] args)
    {
        var parsed = ParseLaunch(args);
        if (parsed == null) { PrintUsage(); return 2; }
        var (exe, componentDll, export, clientArgs, stops, timeoutSec, logPath) = parsed.Value;

        StreamWriter? sw = null;
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            var fs = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            sw = new StreamWriter(fs) { AutoFlush = true };
        }
        void Log(string s)
        {
            Console.WriteLine(s);
            sw?.WriteLine(s);
        }

        string fullPath = Path.GetFullPath(componentDll);
        if (!File.Exists(exe)) { Log($"client not found: {exe}"); return 2; }
        if (!File.Exists(fullPath)) { Log($"component DLL not found: {fullPath}"); return 2; }

        uint rva;
        ulong imageBase;
        try
        {
            rva = PeExportReader.FindExportRva(fullPath, export);
            imageBase = PeExportReader.FindImageBase(fullPath);
        }
        catch (Exception ex)
        {
            Log($"cannot resolve '{export}' in {fullPath}: {ex.Message}");
            return 2;
        }
        Log($"export {export} RVA = 0x{rva:X} ImageBase = 0x{imageBase:X} ({fullPath})");
        Log($"launching {exe} {clientArgs}");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var sink = new E2ESink(Path.GetFileName(fullPath), Log);
        using var engine = new Vb6DebugEngine(sink);
        sink.ModuleLoadedAction = (moduleBase, modulePath) =>
        {
            IntPtr target = new(moduleBase.ToInt64() + rva);
            Log($"MODULE 0x{(ulong)moduleBase.ToInt64():X} {modulePath}");
            bool ok = engine.InstallAddressBreakpoint(target, tag: $"{export}+0x{rva:X}");
            Log($"PATCH {(ok ? "installed" : "skipped")} @0x{(ulong)target.ToInt64():X}");
            sink.PatchInstalled.Set();
        };

        var driver = Task.Run(async () =>
        {
            Log("AWAITING_ACTIVATION (client runs its first CreateObject right after start)");
            await engine.LaunchAndRunAsync(exe, clientArgs, cts.Token,
                modulePollInterval: TimeSpan.FromMilliseconds(50));
        });

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSec);

        bool patchInstalled = false;
        while (DateTime.UtcNow < deadline && !sink.ProcessExited)
        {
            if (sink.PatchInstalled.Wait(100)) { patchInstalled = true; break; }
        }

        if (!patchInstalled)
        {
            Log($"--- result: no module load observed for {Path.GetFileName(fullPath)} within {timeoutSec}s " +
                $"processExited={sink.ProcessExited}");
            cts.Cancel();
            try { await driver; } catch { }
            sw?.Dispose();
            return 1;
        }

        int hits = 0;
        while (hits < stops && DateTime.UtcNow < deadline && !sink.ProcessExited)
        {
            if (sink.Hit.Wait(100))
            {
                sink.Hit.Reset();
                hits++;
                Log($"HIT#{hits} eip=0x{(ulong)sink.LastEip.ToInt64():X} tid={sink.LastTid}");
                engine.Resume();
            }
        }

        Log($"--- result: hits={hits} requested={stops} timeout={timeoutSec}s processExited={sink.ProcessExited}");

        cts.Cancel();
        try { engine.Resume(); } catch { }
        try { await driver; } catch { }
        sw?.Dispose();
        return hits > 0 ? 0 : 1;
    }

    private static (string Exe, string ComponentDll, string Export, string Args, int Stops, int TimeoutSec, string? LogPath)?
        ParseLaunch(string[] args)
    {
        string? exe = null, dll = null, export = "DllGetClassObject", logPath = null, argsText = "";
        int stops = 1, timeoutSec = 90;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--stops" when i + 1 < args.Length && int.TryParse(args[i + 1], out var v): stops = Math.Max(1, v); i++; break;
                case "--timeout-sec" when i + 1 < args.Length && int.TryParse(args[i + 1], out var v): timeoutSec = Math.Max(10, v); i++; break;
                case "--log" when i + 1 < args.Length: logPath = args[i + 1]; i++; break;
                case "--args" when i + 1 < args.Length: argsText = args[i + 1]; i++; break;
                default:
                    if (exe == null) exe = args[i];
                    else if (dll == null) dll = args[i];
                    else if (export == "DllGetClassObject" && !args[i].StartsWith('-')) export = args[i];
                    else return null;
                    break;
            }
        }

        if (exe == null || dll == null) return null;
        return (exe, dll, export, argsText, stops, timeoutSec, logPath);
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("""
            Usage: vb6dbg test-attach-dllhost <appId> <component-dll> [export] [--stops N] [--timeout-sec N] [--log <file>]
              export        export to patch (default: DllGetClassObject)

            Usage: vb6dbg test-launch <client-exe> <component-dll> [export] [--args <string>] [--stops N]
                   [--timeout-sec N] [--log <file>]
              client-exe    a 32-bit activator to spawn UNDER the debugger (DEBUG_PROCESS)
              --args        single verbatim string passed to the client (default: none)
            """);
    }

    private sealed class E2ESink : IDebugEngineSink
    {
        private readonly string _componentFileName;
        private readonly Action<string> _log;

        public E2ESink(string componentFileName, Action<string> log)
        {
            _componentFileName = componentFileName;
            _log = log;
        }

        public Action<IntPtr, string>? ModuleLoadedAction { get; set; }
        public ManualResetEventSlim PatchInstalled { get; } = new(false);
        public ManualResetEventSlim Hit { get; } = new(false);
        public bool ProcessExited { get; private set; }
        public IntPtr LastEip { get; private set; }
        public uint LastTid { get; private set; }
        public uint SurrogatePid { get; set; }

        public void OnStopped(StopReason reason, uint threadId, IntPtr instructionPointer)
        {
            LastEip = instructionPointer;
            LastTid = threadId;
            _log($"DEBUG-STOP {reason} tid={threadId} eip=0x{(ulong)instructionPointer.ToInt64():X}");
            if (reason == StopReason.Breakpoint) Hit.Set();
        }

        public void OnModuleLoaded(string modulePath, IntPtr baseAddress, int size)
        {
            if (!string.Equals(Path.GetFileName(modulePath), _componentFileName, StringComparison.OrdinalIgnoreCase))
                return;
            ModuleLoadedAction?.Invoke(baseAddress, modulePath);
        }

        public void OnProcessExited(int exitCode)
        {
            _log($"TARGET EXITED code={exitCode}");
            ProcessExited = true;
        }

        public void OnReplayDrained()
            => _log("REPLAY-DRAINED target runnable");

        public void OnLog(string category, string message) => _log($"[{category}] {message}");
    }
}